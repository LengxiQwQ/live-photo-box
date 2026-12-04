using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace LivePhotoBox.ViewModels;

public partial class EditViewModel
{
    private readonly EditHistoryStack _historyStack = new(maxCapacity: 50);
    private bool _isSyncingDraftSelectors;
    private string? _lastDraftDocumentPath;
    private ImageSource? _replacedCoverThumbnail;
    private string? _replacedCoverThumbnailPath;
    private readonly List<OutputMediaFormat> _availableTargetFormats = new();
    private CancellationTokenSource? _waveformCts;
    private CancellationTokenSource? _videoTimelineReloadCts;
    private string? _loadedTimelineVideoPath;
    private long? _replacedVideoDurationUs;
    private VideoFacts? _replacedVideoFacts;

    [ObservableProperty]
    private string? _suggestedCompanionPath;

    partial void OnSuggestedCompanionPathChanged(string? value)
    {
        OnPropertyChanged(nameof(HasSuggestedVideoCompanion));
        OnPropertyChanged(nameof(HasSuggestedPhotoCompanion));
        OnPropertyChanged(nameof(SuggestedCompanionBannerText));
    }

    private bool _isLoopPlaybackEnabled = AppSettingsService.GetValue("IsLivePhotoLoopPlayback", true);

    [ObservableProperty]
    private bool _isTimelinePlaying;

    [ObservableProperty]
    private bool _isComparingOriginalCover;

    [ObservableProperty]
    private double _playbackCurrentSeconds;

    [ObservableProperty]
    private double _playbackDurationSeconds;

    /// <summary>当前文档提取的归一化音频峰值序列（0..1），无音轨为空。</summary>
    public IReadOnlyList<float> AudioWaveformPeaks { get; private set; } = Array.Empty<float>();

    /// <summary>音频波形数据更新事件（UI 层据此重绘波形底纹）。</summary>
    public event Action? AudioWaveformUpdated;

    /// <summary>时间轴循环播放开关（持久化至 AppSettings）。</summary>
    public bool IsLoopPlaybackEnabled
    {
        get => _isLoopPlaybackEnabled;
        set
        {
            if (SetProperty(ref _isLoopPlaybackEnabled, value))
            {
                AppSettingsService.SetValue("IsLivePhotoLoopPlayback", value);
            }
        }
    }

    partial void OnIsTimelinePlayingChanged(bool value)
    {
        RefreshTimelineAndCanvasBindings();
    }

    partial void OnIsComparingOriginalCoverChanged(bool value)
    {
        RefreshTimelineAndCanvasBindings();
    }

    public bool CanCompareOriginalCover =>
        HasDocument && !IsSelectedFileVideo && HasEffectiveLivePhoto && !IsSelectedPairIncomplete;

    /// <summary>
    /// 仅在有真实画布上下文提示（如按住对比原图、或查看已替换的外部静图封面）时显示左上角浮标；
    /// 常规浏览视频帧序号已交由底部时间轴展示，避免在画面左上角产生多余遮挡。
    /// </summary>
    public bool ShowCanvasPreviewBadge =>
        HasDocument &&
        (IsComparingOriginalCover ||
         (!string.IsNullOrWhiteSpace(CurrentDraft.ReplacedCoverPath) &&
          (IsSelectedFileVideo || SelectedTimelineFrame == null || SelectedTimelineFrame.IsStillPhoto)));

    public bool IsCanvasResolutionDiffActive
    {
        get
        {
            if (!HasDocument || IsSelectedFileVideo || IsComparingOriginalCover || IsTimelinePlaying)
                return false;

            if (SelectedTimelineFrame == null ||
                (SelectedTimelineFrame.IsSourceStillFrame && !DraftEvaluation.HasCoverChange) ||
                !string.IsNullOrWhiteSpace(CurrentDraft.ReplacedCoverPath))
            {
                return false;
            }

            if (CurrentDocument == null)
                return false;

            return EditTimelineMetrics.BuildResolutionComparisonHint(
                checked((int)CurrentDocument.Width),
                checked((int)CurrentDocument.Height),
                checked((int)CurrentDocument.VideoWidth),
                checked((int)CurrentDocument.VideoHeight)).HasMeaningfulDifference;
        }
    }

    public string CanvasPreviewBadgeText
    {
        get
        {
            if (!HasDocument || CurrentDocument == null)
                return string.Empty;

            if (!string.IsNullOrWhiteSpace(CurrentDraft.ReplacedCoverPath) &&
                (IsSelectedFileVideo || SelectedTimelineFrame == null || SelectedTimelineFrame.IsStillPhoto))
            {
                return ResourceService.Format(
                    "EditPage_CanvasBadgeReplacedCover",
                    Path.GetFileName(CurrentDraft.ReplacedCoverPath));
            }

            if (IsSelectedFileVideo)
                return string.Empty;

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
                    : Math.Max(0, CurrentDocument.DurationUs / 1_000_000.0);
                return ResourceService.Format(
                    "EditPage_CanvasBadgePlaying",
                    $"{PlaybackCurrentSeconds:F2}s",
                    $"{totalSec:F2}s");
            }

            var frame = SelectedTimelineFrame;
            if (frame == null || (frame.IsSourceStillFrame && !DraftEvaluation.HasCoverChange))
            {
                return ResourceService.Format(
                    "EditPage_CanvasBadgeOriginalStill",
                    FormatResolutionWithHdr(CurrentDocument.Width, CurrentDocument.Height, CurrentDocument.HasGainMap));
            }

            int displayIndex = Math.Max(1, frame.FrameIndex + 1);
            var diffHint = EditTimelineMetrics.BuildResolutionComparisonHint(
                checked((int)CurrentDocument.Width),
                checked((int)CurrentDocument.Height),
                checked((int)CurrentDocument.VideoWidth),
                checked((int)CurrentDocument.VideoHeight));

            if (diffHint.HasMeaningfulDifference)
            {
                return ResourceService.Format(
                    "EditPage_CanvasBadgeVideoFrameDiff",
                    displayIndex,
                    $"{diffHint.VideoWidth}×{diffHint.VideoHeight}",
                    $"{diffHint.StillWidth}×{diffHint.StillHeight}");
            }

            string resText = CurrentDocument.VideoWidth > 0 && CurrentDocument.VideoHeight > 0
                ? $"{CurrentDocument.VideoWidth}×{CurrentDocument.VideoHeight}"
                : FormatResolutionWithHdr(CurrentDocument.Width, CurrentDocument.Height, false);

            return ResourceService.Format(
                "EditPage_CanvasBadgeVideoFrame",
                displayIndex,
                resText);
        }
    }

    public int SelectedTimelineFrameIndex =>
        SelectedTimelineFrame != null ? Math.Max(0, TimelineFrames.IndexOf(SelectedTimelineFrame)) : 0;

    public double TimelineScrubberMaximum => Math.Max(1.0, TimelineFrames.Count - 1);

    public bool IsScrubberEnabled => HasTimelineFrames && TimelineFrames.Count > 1;

    public int CurrentCoverFrameIndex
    {
        get
        {
            for (int i = 0; i < TimelineFrames.Count; i++)
            {
                if (TimelineFrames[i].IsStillPhoto)
                    return i;
            }
            return -1;
        }
    }

    public int OriginalCoverFrameIndex
    {
        get
        {
            for (int i = 0; i < TimelineFrames.Count; i++)
            {
                if (TimelineFrames[i].IsOriginalPhoto)
                    return i;
            }
            for (int i = 0; i < TimelineFrames.Count; i++)
            {
                if (TimelineFrames[i].IsSourceStillFrame)
                    return i;
            }
            return -1;
        }
    }

    public bool ShowCurrentCoverMarker => HasTimelineFrames && CurrentCoverFrameIndex >= 0;

    public bool ShowOriginalCoverMarker =>
        HasTimelineFrames &&
        OriginalCoverFrameIndex >= 0 &&
        OriginalCoverFrameIndex != CurrentCoverFrameIndex;

    public string OriginalCoverMarkerLabel =>
        OriginalCoverFrameIndex >= 0
            ? ResourceService.Format("EditPage_TimelineMarkerOriginalFmt", OriginalCoverFrameIndex + 1)
            : string.Empty;

    public string CurrentCoverMarkerLabel =>
        CurrentCoverFrameIndex >= 0
            ? ResourceService.Format("EditPage_TimelineMarkerCurrentFmt", CurrentCoverFrameIndex + 1)
            : string.Empty;

    private static string FormatResolutionWithHdr(uint width, uint height, bool hasGainMap)
    {
        if (width == 0 || height == 0)
            return hasGainMap ? "HDR" : string.Empty;
        return hasGainMap ? $"{width}×{height} · HDR" : $"{width}×{height}";
    }

    public void UpdatePlaybackClock(TimeSpan position, TimeSpan duration)
    {
        PlaybackCurrentSeconds = Math.Max(0, position.TotalSeconds);
        PlaybackDurationSeconds = Math.Max(0, duration.TotalSeconds);
        if (IsTimelinePlaying)
        {
            OnPropertyChanged(nameof(CanvasPreviewBadgeText));
            OnPropertyChanged(nameof(FormattedCurrentTimecode));
            NotifyTimelineVisualChanged();
        }
    }

    public int FindNearestTimelineFrameIndex(TimeSpan position)
    {
        if (TimelineFrames.Count == 0)
            return -1;

        long targetUs = Math.Max(0L, position.Ticks / 10L);
        var ptsList = new long[TimelineFrames.Count];
        for (int i = 0; i < TimelineFrames.Count; i++)
        {
            ptsList[i] = Math.Max(0L, TimelineFrames[i].Timestamp.Ticks / 10L);
        }

        return EditTimelineMetrics.FindNearestFrameIndex(ptsList, targetUs);
    }

    public void SelectTimelineFrameFromPlaybackPause(TimeSpan position)
    {
        if (TimelineFrames.Count == 0)
            return;

        int nearestIndex = FindNearestTimelineFrameIndex(position);
        if (nearestIndex < 0 || nearestIndex >= TimelineFrames.Count)
            return;

        var targetFrame = TimelineFrames[nearestIndex];
        SelectTimelineFrameProgrammatically(targetFrame);
        _ = UpdatePreviewForTimelineFrameAsync(targetFrame);
    }

    public async Task BeginCompareOriginalCoverAsync()
    {
        if (!CanCompareOriginalCover || CurrentDocument == null)
            return;

        IsComparingOriginalCover = true;
        if (!string.IsNullOrEmpty(CurrentDocument.PrimaryPath) && File.Exists(CurrentDocument.PrimaryPath))
        {
            await LoadPreviewAsync(CurrentDocument.PrimaryPath);
        }
    }

    public async Task EndCompareOriginalCoverAsync()
    {
        if (!IsComparingOriginalCover)
            return;

        IsComparingOriginalCover = false;

        if (!string.IsNullOrWhiteSpace(CurrentDraft.ReplacedCoverPath) &&
            File.Exists(CurrentDraft.ReplacedCoverPath) &&
            (SelectedTimelineFrame == null || SelectedTimelineFrame.IsStillPhoto))
        {
            await LoadPreviewAsync(CurrentDraft.ReplacedCoverPath);
            return;
        }

        if (SelectedTimelineFrame != null)
        {
            await UpdatePreviewForTimelineFrameAsync(SelectedTimelineFrame);
        }
        else if (!string.IsNullOrEmpty(CurrentDocument?.PrimaryPath) && File.Exists(CurrentDocument.PrimaryPath))
        {
            await LoadPreviewAsync(CurrentDocument.PrimaryPath);
        }
    }

    private void RefreshTimelineAndCanvasBindings()
    {
        OnPropertyChanged(nameof(CanCompareOriginalCover));
        OnPropertyChanged(nameof(ShowCanvasPreviewBadge));
        OnPropertyChanged(nameof(IsCanvasResolutionDiffActive));
        OnPropertyChanged(nameof(CanvasPreviewBadgeText));
        OnPropertyChanged(nameof(SelectedTimelineFrameIndex));
        OnPropertyChanged(nameof(TimelineScrubberMaximum));
        OnPropertyChanged(nameof(IsScrubberEnabled));
        OnPropertyChanged(nameof(CurrentCoverFrameIndex));
        OnPropertyChanged(nameof(OriginalCoverFrameIndex));
        OnPropertyChanged(nameof(ShowCurrentCoverMarker));
        OnPropertyChanged(nameof(ShowOriginalCoverMarker));
        OnPropertyChanged(nameof(OriginalCoverMarkerLabel));
        OnPropertyChanged(nameof(CurrentCoverMarkerLabel));
        OnPropertyChanged(nameof(HasOriginalPhotoFrame));
        OnPropertyChanged(nameof(IsGoToOriginalPhotoEnabled));
        OnPropertyChanged(nameof(CanvasRotationAngle));
        OnPropertyChanged(nameof(CanvasScaleX));
        OnPropertyChanged(nameof(TotalDurationUs));
        OnPropertyChanged(nameof(EffectiveTrimStartUs));
        OnPropertyChanged(nameof(EffectiveTrimEndUs));
        OnPropertyChanged(nameof(HasTrimDraft));
        OnPropertyChanged(nameof(CanEditTrim));
        OnPropertyChanged(nameof(TrimSummaryText));
        OnPropertyChanged(nameof(TrimDurationText));
        OnPropertyChanged(nameof(FormattedCurrentTimecode));
        OnPropertyChanged(nameof(FormattedTotalDuration));
        OnPropertyChanged(nameof(CanEditTimelineFrames));
        OnPropertyChanged(nameof(IsSelectedFrameDeleted));
        OnPropertyChanged(nameof(CanDeleteSelectedFrame));
        OnPropertyChanged(nameof(DeleteSelectedFrameButtonLabel));
        OnPropertyChanged(nameof(IsSelectedFrameExternallyEdited));
        OnPropertyChanged(nameof(HasSelectedFrameInsertedFrames));
        OnPropertyChanged(nameof(CanEditSelectedFrameExternal));
        UpdateTimelineFrameTrimStates();
        SyncTimelineFrameEditsFromDraft();
        NotifyTimelineVisualChanged();
    }

    private void ResetAudioWaveform()
    {
        _waveformCts?.Cancel();
        _waveformCts?.Dispose();
        _waveformCts = null;
        AudioWaveformPeaks = Array.Empty<float>();
        AudioWaveformUpdated?.Invoke();
    }

    private void ResetPlaybackAndCompareStateOnClose()
    {
        IsTimelinePlaying = false;
        IsComparingOriginalCover = false;
        PlaybackCurrentSeconds = 0;
        PlaybackDurationSeconds = 0;
        ResetAudioWaveform();
        RefreshTimelineAndCanvasBindings();
    }

    private async Task LoadAudioWaveformForCurrentDocumentAsync()
    {
        var doc = CurrentDocument;
        if (doc == null || !HasEffectiveMotionVideo || (!HasAudioTrack && string.IsNullOrWhiteSpace(CurrentDraft.ReplacedVideoPath)))
        {
            ResetAudioWaveform();
            return;
        }

        _waveformCts?.Cancel();
        _waveformCts?.Dispose();
        _waveformCts = new CancellationTokenSource();
        var ct = _waveformCts.Token;
        string expectedPrimary = doc.PrimaryPath;

        try
        {
            string? videoPath = await GetPlayableMotionVideoAsync(ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested || string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath))
                return;

            float[] peaks = await NativeMediaService.TryExtractAudioWaveformAsync(videoPath, bucketCount: 80, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested)
                return;

            var dispatcher = App.MainWindow?.DispatcherQueue;
            void ApplyPeaks()
            {
                if (ct.IsCancellationRequested ||
                    !string.Equals(CurrentDocument?.PrimaryPath, expectedPrimary, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
                AudioWaveformPeaks = peaks;
                AudioWaveformUpdated?.Invoke();
            }

            if (dispatcher != null && !dispatcher.HasThreadAccess)
                dispatcher.TryEnqueue(ApplyPeaks);
            else
                ApplyPeaks();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            LogService.Debug($"LoadAudioWaveformForCurrentDocumentAsync skipped: {ex.Message}", LogSource.UI);
        }
    }

    /// <summary>当前草稿状态</summary>
    public EditDraftState CurrentDraft => _historyStack.Current;

    /// <summary>当前草稿相对于文档的评估结果</summary>
    public EditDraftEvaluation DraftEvaluation => _historyStack.Current.Evaluate(CurrentDocument);

    public bool CanUndo => HasDocument && _historyStack.CanUndo && !IsExportInProgress;
    public bool CanRedo => HasDocument && _historyStack.CanRedo && !IsExportInProgress;
    public bool IsDraftDirty => HasDocument && DraftEvaluation.IsDirty;

    public bool CanSaveCopy =>
        HasEffectiveLivePhoto && !IsExportInProgress;

    public bool CanMarkSelectedFrameAsCover =>
        HasDocument &&
        HasEffectiveMotionVideo &&
        SelectedTimelineFrame != null &&
        (!SelectedTimelineFrame.IsStillPhoto ||
         !string.IsNullOrWhiteSpace(CurrentDraft.ReplacedCoverPath) ||
         (IsSelectedFileVideo && !CurrentDraft.SelectedCoverFrameIndex.HasValue && !CurrentDraft.SelectedCoverTimestampUs.HasValue));

    public string HeaderDraftBadgeText =>
        IsDraftDirty
            ? ResourceService.Format("EditPage_DraftPendingCount", DraftEvaluation.ChangeKinds.Count)
            : string.Empty;

    public ObservableCollection<string> DraftChangePills { get; } = new();
    public bool HasDraftChangePills => DraftChangePills.Count > 0;

    public bool IsVideoReencodeRequired => DraftEvaluation.RequiresVideoReencode;
    public bool ShowHdrSdrCoverWarning => DraftEvaluation.WillDegradeHdrCoverToSdr;

    public string EncodingStrategyText
    {
        get
        {
            if (CurrentDocument == null)
                return string.Empty;

            var eval = DraftEvaluation;
            if (!eval.RequiresVideoReencode)
            {
                return GetLocalizedOrFallback("EditPage_EncodingRemuxCopyShort", "无损直通");
            }

            var reasons = new List<string>();
            if (eval.HasTrimChange) reasons.Add(GetLocalizedOrFallback("EditPage_ReencodeReasonTrim", "裁剪"));
            if (eval.HasTransformChange) reasons.Add(GetLocalizedOrFallback("EditPage_ReencodeReasonTransform", "方向"));
            if (eval.HasAudioChange) reasons.Add(GetLocalizedOrFallback("EditPage_ReencodeReasonAudio", "音频"));
            if (eval.HasFrameEdits) reasons.Add(GetLocalizedOrFallback("EditPage_ReencodeReasonFrames", "帧编辑"));
            if (eval.HasProtocolOrFormatChange) reasons.Add(GetLocalizedOrFallback("EditPage_ReencodeReasonFormat", "格式"));

            string baseText = GetLocalizedOrFallback("EditPage_EncodingReencodeShort", "重新编码");
            if (reasons.Count == 0)
                return baseText;

            string sep = GetLocalizedOrFallback("EditPage_ReencodeReasonSep", "、");
            string fmt = GetLocalizedOrFallback("EditPage_EncodingReencodeWithReasonsFmt", "{0}（{1}）");
            return string.Format(fmt, baseText, string.Join(sep, reasons));
        }
    }

    public ImageSource? CurrentCoverThumbnail
    {
        get
        {
            if (!HasEffectiveCoverPhoto)
                return null;

            if (!string.IsNullOrWhiteSpace(CurrentDraft.ReplacedCoverPath) && _replacedCoverThumbnail != null)
                return _replacedCoverThumbnail;

            var coverFrame = TimelineFrames.FirstOrDefault(f => f.IsStillPhoto);
            if (coverFrame != null && (!coverFrame.IsSourceStillFrame || IsUsingVideoFrameAsCover) && coverFrame.Thumbnail != null)
                return coverFrame.Thumbnail;

            return SelectedFileThumbnail ?? coverFrame?.Thumbnail;
        }
    }

    public Visibility CurrentCoverThumbnailPlaceholderVisibility =>
        CurrentCoverThumbnail == null ? Visibility.Visible : Visibility.Collapsed;

    public ImageSource? OriginalCoverThumbnail =>
        TimelineFrames.FirstOrDefault(f => f.IsOriginalPhoto)?.Thumbnail ?? SelectedFileThumbnail;

    public Visibility OriginalCoverThumbnailPlaceholderVisibility =>
        OriginalCoverThumbnail == null ? Visibility.Visible : Visibility.Collapsed;

    public ImageSource? CurrentVideoThumbnail
    {
        get
        {
            if (!HasEffectiveMotionVideo)
                return null;

            if (TimelineFrames.Count > 0)
            {
                int mid = TimelineFrames.Count / 2;
                return TimelineFrames[mid].Thumbnail
                    ?? TimelineFrames.FirstOrDefault(f => f.Thumbnail != null)?.Thumbnail;
            }

            return IsSelectedFileVideo ? SelectedFileThumbnail : null;
        }
    }

    public Visibility CurrentVideoThumbnailPlaceholderVisibility =>
        CurrentVideoThumbnail == null ? Visibility.Visible : Visibility.Collapsed;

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
            {
                return ResourceService.Format("EditPage_CoverDraftFrameStatus", idx + 1);
            }
            string baseStatus = ResourceService.GetString("EditPage_CoverOriginalStillStatus");
            if (CurrentDocument != null && CurrentDocument.Width > 0 && CurrentDocument.Height > 0)
            {
                return $"{baseStatus} · {CurrentDocument.Width}×{CurrentDocument.Height}";
            }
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
            if (!string.IsNullOrEmpty(VideoInfoLine))
                return VideoInfoLine;
            return ResourceService.GetString("EditPage_VideoUnchangedStatus");
        }
    }

    public bool ShowCoverSlotResetButton =>
        HasDocument && (DraftEvaluation.HasCoverChange || (!HasEffectiveMotionVideo && HasExplicitCoverImage));

    public bool ShowVideoSlotResetButton =>
        HasDocument && (DraftEvaluation.HasVideoAssetChange || (!HasEffectiveCoverPhoto && IsSelectedFileVideo));

    public string CoverSlotResetLabel =>
        DraftEvaluation.HasCoverChange
            ? GetLocalizedOrFallback("EditPage_InspectorRestoreAction", "还原")
            : GetLocalizedOrFallback("EditPage_InspectorRemoveAction", "移除");

    public string VideoSlotResetLabel =>
        DraftEvaluation.HasVideoAssetChange
            ? GetLocalizedOrFallback("EditPage_InspectorRestoreAction", "还原")
            : GetLocalizedOrFallback("EditPage_InspectorRemoveAction", "移除");

    public bool HasSuggestedVideoCompanion =>
        HasDocument && !HasEffectiveMotionVideo &&
        !string.IsNullOrWhiteSpace(SuggestedCompanionPath) && File.Exists(SuggestedCompanionPath);

    public bool HasSuggestedPhotoCompanion =>
        HasDocument && !HasEffectiveCoverPhoto &&
        !string.IsNullOrWhiteSpace(SuggestedCompanionPath) && File.Exists(SuggestedCompanionPath);

    public string SuggestedCompanionBannerText
    {
        get
        {
            if (string.IsNullOrWhiteSpace(SuggestedCompanionPath))
                return string.Empty;
            string name = Path.GetFileName(SuggestedCompanionPath);
            return HasSuggestedVideoCompanion
                ? string.Format(GetLocalizedOrFallback("EditPage_SuggestedCompanionVideoFmt", "同目录发现同名视频：{0}"), name)
                : string.Format(GetLocalizedOrFallback("EditPage_SuggestedCompanionPhotoFmt", "同目录发现同名照片：{0}"), name);
        }
    }

    public string HdrBadgeText =>
        CurrentDocument?.HasGainMap == true
            ? ResourceService.GetString("EditPage_BadgeHdrGainMap")
            : ResourceService.GetString("EditPage_BadgeSdr");

    public string AudioBadgeText =>
        CurrentDocument?.HasAudio == true
            ? ResourceService.GetString("EditPage_BadgeHasAudio")
            : ResourceService.GetString("EditPage_BadgeNoAudio");

    public bool IsDualFileDocument =>
        CurrentDocument?.LivePhotoType == LivePhotoType.DualFile &&
        !string.IsNullOrEmpty(CurrentDocument.MotionPath);

    public string PairingSpecLine
    {
        get
        {
            if (CurrentDocument == null || SessionState != EditSessionState.Ready)
                return string.Empty;

            if (IsDualFileDocument)
            {
                return !string.IsNullOrEmpty(CurrentDocument.PairingIdentifier)
                    ? ResourceService.Format("EditPage_PairingDualUuid", CurrentDocument.PairingIdentifier)
                    : ResourceService.GetString("EditPage_PairingDualFile");
            }

            if (CurrentDocument.HasEmbeddedMotionVideo)
            {
                return ResourceService.GetString("EditPage_PairingSingleEmbedded");
            }

            return string.Empty;
        }
    }

    public ObservableCollection<string> TargetProtocolDisplayNames { get; } = new();
    public ObservableCollection<string> TargetFormatDisplayNames { get; } = new();

    [ObservableProperty]
    private int _selectedTargetProtocolIndex;

    [ObservableProperty]
    private int _selectedTargetFormatIndex;

    partial void OnSelectedTargetProtocolIndexChanged(int value)
    {
        if (_isSyncingDraftSelectors) return;

        TargetProtocol? selectedProtocol = value > 0 && value <= EditSavePipeline.SupportedTargetProtocols.Count
            ? EditSavePipeline.SupportedTargetProtocols[value - 1]
            : null;

        RefreshAvailableTargetFormats(selectedProtocol, CurrentDraft.TargetMediaFormat);
        CommitTargetOutputFromSelectors();
    }

    partial void OnSelectedTargetFormatIndexChanged(int value)
    {
        if (_isSyncingDraftSelectors) return;
        CommitTargetOutputFromSelectors();
    }

    private void InitializeDraftSupport()
    {
        TargetProtocolDisplayNames.Clear();
        TargetProtocolDisplayNames.Add(ResourceService.GetString("EditPage_TargetProtocolKeep"));
        foreach (TargetProtocol proto in EditSavePipeline.SupportedTargetProtocols)
        {
            TargetProtocolDisplayNames.Add(GetTargetProtocolDisplayName(proto));
        }

        RefreshAvailableTargetFormats(null, null);
        _historyStack.StateChanged += (_, _) => OnDraftStateChanged();
        _externalEditService.SessionRevisionCommitted += OnExternalEditRevisionCommitted;
        ExternalEditSessionService.CleanupStaleSessions(TimeSpan.FromHours(12));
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
            _replacedCoverThumbnail = null;
            _replacedCoverThumbnailPath = null;
            _editedFrameThumbnailCache.Clear();
            _historyStack.Reset(EditDraftState.CreateInitial(doc));
        }

        SyncTargetProtocolKeepVsCreateLabel(doc);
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
        _replacedCoverThumbnail = null;
        _replacedCoverThumbnailPath = null;
        SuggestedCompanionPath = null;
        _editedFrameThumbnailCache.Clear();
        _historyStack.Reset(EditDraftState.CreateInitial());
        SyncTargetProtocolKeepVsCreateLabel(null);
        SyncSelectorsFromDraft();
        RefreshAllDraftBindings();
    }

    private void SyncTargetProtocolKeepVsCreateLabel(EditDocument? doc)
    {
        if (TargetProtocolDisplayNames.Count == 0)
            return;

        string expectedZero = doc?.IsLivePhoto == true
            ? ResourceService.GetString("EditPage_TargetProtocolKeep")
            : GetLocalizedOrFallback("EditPage_TargetProtocolDefaultCreate", "默认 (Google Motion Photo v2)");

        if (string.Equals(TargetProtocolDisplayNames[0], expectedZero, StringComparison.Ordinal))
            return;

        bool prevSync = _isSyncingDraftSelectors;
        _isSyncingDraftSelectors = true;
        try
        {
            int prevIdx = SelectedTargetProtocolIndex;
            TargetProtocolDisplayNames[0] = expectedZero;
            SelectedTargetProtocolIndex = prevIdx;
        }
        finally
        {
            _isSyncingDraftSelectors = prevSync;
        }
    }

    private void OnDraftStateChanged()
    {
        SyncSelectorsFromDraft();
        SyncTimelineCoverMarkersFromDraft();
        RefreshAllDraftBindings();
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
                int found = -1;
                for (int i = 0; i < EditSavePipeline.SupportedTargetProtocols.Count; i++)
                {
                    if (EditSavePipeline.SupportedTargetProtocols[i] == targetProto)
                    {
                        found = i;
                        break;
                    }
                }
                protoIdx = found >= 0 ? found + 1 : 0;
            }

            SelectedTargetProtocolIndex = protoIdx;
            RefreshAvailableTargetFormats(CurrentDraft.TargetProtocol, CurrentDraft.TargetMediaFormat);

            _previewVolumePercent = null;
            _isTrimPreviewing = false;
            DraftRemoveAudio = CurrentDraft.RemoveAudioTrack;
            StripGpsLocation = CurrentDraft.StripGpsLocation;
            StripCameraModel = CurrentDraft.StripCameraModel;

            DateTime? displayDate = CurrentDraft.CaptureDateTimeOverride ?? CurrentDocument?.Metadata.DateTaken;
            if (displayDate is DateTime dt)
            {
                EditCaptureDate = new DateTimeOffset(dt.Date);
                EditCaptureTime = new TimeSpan(dt.Hour, dt.Minute, dt.Second);
            }
            else if (CurrentDocument != null && !string.IsNullOrEmpty(CurrentDocument.PrimaryPath) && File.Exists(CurrentDocument.PrimaryPath))
            {
                try
                {
                    DateTime ct = File.GetCreationTime(CurrentDocument.PrimaryPath);
                    EditCaptureDate = new DateTimeOffset(ct.Date);
                    EditCaptureTime = new TimeSpan(ct.Hour, ct.Minute, ct.Second);
                }
                catch { }
            }
        }
        finally
        {
            _isSyncingDraftSelectors = false;
        }
    }

    private void RefreshAvailableTargetFormats(TargetProtocol? requestedProtocol, OutputMediaFormat? currentFormat)
    {
        bool prevSync = _isSyncingDraftSelectors;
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
        finally
        {
            _isSyncingDraftSelectors = prevSync;
        }
    }

    private TargetProtocol ResolveFallbackTargetProtocol()
    {
        if (CurrentDocument == null)
            return TargetProtocol.GoogleMotionPhotoV2;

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

    private void RefreshAllDraftBindings()
    {
        var eval = DraftEvaluation;

        DraftChangePills.Clear();
        foreach (var kind in eval.ChangeKinds)
        {
            DraftChangePills.Add(FormatDraftChangePill(kind));
        }

        OnPropertyChanged(nameof(CurrentDraft));
        OnPropertyChanged(nameof(DraftEvaluation));
        OnPropertyChanged(nameof(HasExplicitCoverImage));
        OnPropertyChanged(nameof(IsUsingVideoFrameAsCover));
        OnPropertyChanged(nameof(HasEffectiveCoverPhoto));
        OnPropertyChanged(nameof(HasEffectiveMotionVideo));
        OnPropertyChanged(nameof(HasEffectiveLivePhoto));
        OnPropertyChanged(nameof(IsComposingLivePhoto));
        OnPropertyChanged(nameof(CanUseVideoFrameAsCover));
        OnPropertyChanged(nameof(IsExportMenuEnabled));
        OnPropertyChanged(nameof(IsPhotoRowVisible));
        OnPropertyChanged(nameof(IsVideoRowVisible));
        OnPropertyChanged(nameof(CanPlayLivePhoto));
        OnPropertyChanged(nameof(CanExportCurrentFrame));
        OnPropertyChanged(nameof(CanExportMultiFrame));
        OnPropertyChanged(nameof(ProtocolIconBrush));
        OnPropertyChanged(nameof(ShortProtocolBadgeText));
        OnPropertyChanged(nameof(ProtocolMorphologyBadgeText));
        OnPropertyChanged(nameof(ProtocolLine));
        OnPropertyChanged(nameof(ShowCoverSlotResetButton));
        OnPropertyChanged(nameof(ShowVideoSlotResetButton));
        OnPropertyChanged(nameof(CoverSlotResetLabel));
        OnPropertyChanged(nameof(VideoSlotResetLabel));
        OnPropertyChanged(nameof(HasSuggestedVideoCompanion));
        OnPropertyChanged(nameof(HasSuggestedPhotoCompanion));
        OnPropertyChanged(nameof(SuggestedCompanionBannerText));
        OnPropertyChanged(nameof(PhotoResolutionDetail));
        OnPropertyChanged(nameof(PhotoFormatAndSizeDetail));
        OnPropertyChanged(nameof(PhotoDynamicRangeDetail));
        OnPropertyChanged(nameof(PhotoInfoLine));
        OnPropertyChanged(nameof(VideoInfoLine));
        OnPropertyChanged(nameof(VideoResolutionAndCodecDetail));
        OnPropertyChanged(nameof(VideoSizeAndBitrateDetail));
        OnPropertyChanged(nameof(VideoOrientationAndAudioDetail));
        OnPropertyChanged(nameof(TimelineInfo));
        OnPropertyChanged(nameof(FpsDisplayText));
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));
        OnPropertyChanged(nameof(IsDraftDirty));
        OnPropertyChanged(nameof(CanSaveCopy));
        OnPropertyChanged(nameof(CanMarkSelectedFrameAsCover));
        OnPropertyChanged(nameof(HeaderDraftBadgeText));
        OnPropertyChanged(nameof(HasDraftChangePills));
        OnPropertyChanged(nameof(IsVideoReencodeRequired));
        OnPropertyChanged(nameof(ShowHdrSdrCoverWarning));
        OnPropertyChanged(nameof(EncodingStrategyText));
        OnPropertyChanged(nameof(OutputFormSummaryText));
        OnPropertyChanged(nameof(OutputFileNamePreviewText));
        OnPropertyChanged(nameof(ExifCaptureDateDisplay));
        OnPropertyChanged(nameof(HasExifInfo));
        OnPropertyChanged(nameof(EditCaptureDateTimeSummaryText));
        OnPropertyChanged(nameof(HasCaptureDateTimeDraft));
        OnPropertyChanged(nameof(VideoTimingAndRateDetail));
        OnPropertyChanged(nameof(HasAudioTrack));
        OnPropertyChanged(nameof(HasNoAudioNotice));
        OnPropertyChanged(nameof(TotalFileSizeDisplay));
        OnPropertyChanged(nameof(PhotoDynamicRangeDetail));
        OnPropertyChanged(nameof(HasContainerTechnicalDetails));
        OnPropertyChanged(nameof(CurrentCoverThumbnail));
        OnPropertyChanged(nameof(CurrentCoverThumbnailPlaceholderVisibility));
        OnPropertyChanged(nameof(OriginalCoverThumbnail));
        OnPropertyChanged(nameof(OriginalCoverThumbnailPlaceholderVisibility));
        OnPropertyChanged(nameof(CurrentVideoThumbnail));
        OnPropertyChanged(nameof(CurrentVideoThumbnailPlaceholderVisibility));
        OnPropertyChanged(nameof(CurrentCoverStatusText));
        OnPropertyChanged(nameof(CurrentVideoStatusText));
        OnPropertyChanged(nameof(HdrBadgeText));
        OnPropertyChanged(nameof(AudioBadgeText));
        OnPropertyChanged(nameof(IsDualFileDocument));
        OnPropertyChanged(nameof(PairingSpecLine));
        OnPropertyChanged(nameof(DraftRotationDegrees));
        OnPropertyChanged(nameof(DraftFlipHorizontal));
        OnPropertyChanged(nameof(HasTransformDraft));
        OnPropertyChanged(nameof(CanEditTransform));
        OnPropertyChanged(nameof(DraftTransformSummaryText));
        OnPropertyChanged(nameof(CanvasRotationAngle));
        OnPropertyChanged(nameof(CanvasScaleX));
        OnPropertyChanged(nameof(TotalDurationUs));
        OnPropertyChanged(nameof(EffectiveTrimStartUs));
        OnPropertyChanged(nameof(EffectiveTrimEndUs));
        OnPropertyChanged(nameof(HasTrimDraft));
        OnPropertyChanged(nameof(CanEditTrim));
        OnPropertyChanged(nameof(TrimSummaryText));
        OnPropertyChanged(nameof(CanEditExportAudio));
        OnPropertyChanged(nameof(CanAdjustExportVolume));
        OnPropertyChanged(nameof(DraftVolumePercent));
        OnPropertyChanged(nameof(DraftVolumePercentText));
        OnPropertyChanged(nameof(ExifCamera));
        OnPropertyChanged(nameof(ExifCameraDateSuffix));
        OnPropertyChanged(nameof(ExifPlaceName));
        OnPropertyChanged(nameof(CanEditCoverExternal));
        OnPropertyChanged(nameof(CanEditVideoExternal));
        OnPropertyChanged(nameof(CanEditTimelineFrames));
        OnPropertyChanged(nameof(IsSelectedFrameDeleted));
        OnPropertyChanged(nameof(CanDeleteSelectedFrame));
        OnPropertyChanged(nameof(DeleteSelectedFrameButtonLabel));
        OnPropertyChanged(nameof(IsSelectedFrameExternallyEdited));
        OnPropertyChanged(nameof(HasSelectedFrameInsertedFrames));
        OnPropertyChanged(nameof(CanEditSelectedFrameExternal));
        UpdateTimelineFrameTrimStates();
        SyncTimelineFrameEditsFromDraft();
    }

    private void SyncTimelineCoverMarkersFromDraft()
    {
        if (TimelineFrames.Count == 0) return;

        TimelineFrame? targetCover = null;
        if (CurrentDraft.SelectedCoverFrameIndex is int idx)
        {
            targetCover = TimelineFrames.FirstOrDefault(f => f.FrameIndex == idx);
        }
        targetCover ??= TimelineFrames.FirstOrDefault(f => f.IsSourceStillFrame)
            ?? (IsSelectedFileVideo ? null : TimelineFrames.FirstOrDefault());

        foreach (var frame in TimelineFrames)
        {
            frame.IsStillPhoto = ReferenceEquals(frame, targetCover);
        }

        OnPropertyChanged(nameof(CanMarkSelectedFrameAsCover));
        OnPropertyChanged(nameof(CurrentCoverThumbnail));
        OnPropertyChanged(nameof(CurrentCoverThumbnailPlaceholderVisibility));
        OnPropertyChanged(nameof(CurrentVideoThumbnail));
        OnPropertyChanged(nameof(CurrentVideoThumbnailPlaceholderVisibility));
        OnPropertyChanged(nameof(OriginalCoverThumbnail));
        OnPropertyChanged(nameof(OriginalCoverThumbnailPlaceholderVisibility));
        RefreshTimelineAndCanvasBindings();
    }

    [RelayCommand]
    private void Undo()
    {
        if (!_historyStack.Undo()) return;
        RefreshPreviewAfterHistoryOrDraftChange();
    }

    [RelayCommand]
    private void Redo()
    {
        if (!_historyStack.Redo()) return;
        RefreshPreviewAfterHistoryOrDraftChange();
    }

    private void RefreshPreviewAfterHistoryOrDraftChange()
    {
        if (!string.IsNullOrWhiteSpace(CurrentDraft.ReplacedCoverPath) && File.Exists(CurrentDraft.ReplacedCoverPath))
        {
            if (SelectedTimelineFrame == null || SelectedTimelineFrame.IsStillPhoto)
                _ = RefreshReplacedCoverPreviewAsync(CurrentDraft.ReplacedCoverPath);
            else
            {
                _ = GetOrLoadReplacedCoverThumbnail(CurrentDraft.ReplacedCoverPath);
                OnPropertyChanged(nameof(CurrentCoverThumbnail));
                OnPropertyChanged(nameof(CurrentCoverThumbnailPlaceholderVisibility));
                _ = UpdatePreviewForTimelineFrameAsync(SelectedTimelineFrame);
            }
            return;
        }

        _replacedCoverThumbnail = null;
        _replacedCoverThumbnailPath = null;
        OnPropertyChanged(nameof(CurrentCoverThumbnail));
        OnPropertyChanged(nameof(CurrentCoverThumbnailPlaceholderVisibility));
        if (SelectedTimelineFrame != null)
            _ = UpdatePreviewForTimelineFrameAsync(SelectedTimelineFrame);
        else if (!string.IsNullOrEmpty(CurrentDocument?.PrimaryPath))
            _ = LoadPreviewAsync(CurrentDocument.PrimaryPath);
    }

    [RelayCommand]
    private void MarkSelectedFrameAsCover()
    {
        var frame = SelectedTimelineFrame;
        if (frame == null || !HasDocument) return;

        if (frame.IsSourceStillFrame)
        {
            _replacedCoverThumbnail = null;
            _replacedCoverThumbnailPath = null;
            _historyStack.Commit(CurrentDraft.WithOriginalCover());
        }
        else
        {
            _replacedCoverThumbnail = null;
            _replacedCoverThumbnailPath = null;
            long ptsUs = frame.Timestamp.Ticks / 10L;
            _historyStack.Commit(CurrentDraft.WithCoverFrame(Math.Max(0, frame.FrameIndex), Math.Max(0L, ptsUs)));
        }
    }

    [RelayCommand]
    private void RestoreOriginalCoverInDraft()
    {
        StopExternalCoverEdit();
        _replacedCoverThumbnail = null;
        _replacedCoverThumbnailPath = null;
        _historyStack.Commit(CurrentDraft.WithOriginalCover());
        var sourceFrame = TimelineFrames.FirstOrDefault(f => f.IsSourceStillFrame);
        if (sourceFrame != null)
            SelectTimelineFrameProgrammatically(sourceFrame);
        else if (IsSelectedFileVideo && SelectedTimelineFrame != null)
            _ = UpdatePreviewForTimelineFrameAsync(SelectedTimelineFrame);
        else if (!IsSelectedFileVideo && !string.IsNullOrEmpty(CurrentDocument?.PrimaryPath))
            _ = LoadPreviewAsync(CurrentDocument.PrimaryPath);
    }

    [RelayCommand]
    private void ResetAllDraftChanges()
    {
        StopExternalCoverEdit();
        StopExternalVideoEdit();
        StopExternalFrameEdit();
        _replacedCoverThumbnail = null;
        _replacedCoverThumbnailPath = null;
        _editedFrameThumbnailCache.Clear();
        _historyStack.ResetToBaseline();
        var sourceFrame = TimelineFrames.FirstOrDefault(f => f.IsSourceStillFrame);
        if (sourceFrame != null)
            SelectTimelineFrameProgrammatically(sourceFrame);
        else if (IsSelectedFileVideo && SelectedTimelineFrame != null)
            _ = UpdatePreviewForTimelineFrameAsync(SelectedTimelineFrame);
        else if (!IsSelectedFileVideo && !string.IsNullOrEmpty(CurrentDocument?.PrimaryPath))
            _ = LoadPreviewAsync(CurrentDocument.PrimaryPath);
    }

    [RelayCommand]
    private async Task SelectCoverPhotoSlotAsync()
    {
        string? picked = await FilePickerService.PickSingleImageFileAsync();
        if (string.IsNullOrWhiteSpace(picked) || !File.Exists(picked))
            return;

        await SetCoverPhotoFromSlotAsync(picked);
    }

    [RelayCommand]
    private async Task SelectMotionVideoSlotAsync()
    {
        string? picked = await FilePickerService.PickSingleVideoFileAsync();
        if (string.IsNullOrWhiteSpace(picked) || !File.Exists(picked))
            return;

        await SetMotionVideoFromSlotAsync(picked);
    }

    /// <summary>
    /// 从右侧“封面照片”专用槽位直接装入或替换静图。
    /// 若当前尚未打开文档，则直接打开该照片（不触发同目录自动配对）；否则作为非破坏性制作/替换草稿提交。
    /// </summary>
    public async Task<bool> SetCoverPhotoFromSlotAsync(string imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath) ||
            !File.Exists(imagePath) ||
            !IsSupportedImageExtension(Path.GetExtension(imagePath)))
        {
            return false;
        }

        SuggestedCompanionPath = null;

        if (!HasDocument)
        {
            return await OpenMediaAsync(new EditOpenRequest(imagePath));
        }

        _historyStack.Commit(CurrentDraft.WithReplacedCover(imagePath, externallyEdited: false));
        var coverFrame = TimelineFrames.FirstOrDefault(f => f.IsStillPhoto);
        if (coverFrame != null && !ReferenceEquals(SelectedTimelineFrame, coverFrame))
            SelectTimelineFrameProgrammatically(coverFrame);
        await RefreshReplacedCoverPreviewAsync(imagePath);
        return true;
    }

    /// <summary>
    /// 从右侧“动态视频”专用槽位直接装入或替换视频。
    /// 若当前尚未打开文档，则直接打开该视频（不触发同目录自动配对）；否则作为非破坏性制作/替换草稿提交。
    /// </summary>
    public async Task<bool> SetMotionVideoFromSlotAsync(string videoPath)
    {
        if (string.IsNullOrWhiteSpace(videoPath) ||
            !File.Exists(videoPath) ||
            !SupportedVideoExtensions.Contains(Path.GetExtension(videoPath)))
        {
            return false;
        }

        SuggestedCompanionPath = null;

        if (!HasDocument)
        {
            return await OpenMediaAsync(new EditOpenRequest(videoPath));
        }

        _historyStack.Commit(CurrentDraft.WithReplacedVideo(videoPath, externallyEdited: false));
        _ = LoadAudioWaveformForCurrentDocumentAsync();
        return true;
    }

    [RelayCommand]
    private void UseCurrentVideoFrameAsCover()
    {
        var frame = SelectedTimelineFrame;
        if (!CanUseVideoFrameAsCover || frame == null)
            return;

        StopExternalCoverEdit();
        _replacedCoverThumbnail = null;
        _replacedCoverThumbnailPath = null;
        long ptsUs = Math.Max(0L, frame.Timestamp.Ticks / 10L);
        _historyStack.Commit(CurrentDraft.WithCoverFrame(Math.Max(0, frame.FrameIndex), ptsUs));
    }

    [RelayCommand]
    private void ClearOrRestoreCoverSlot()
    {
        if (!HasDocument) return;
        if (DraftEvaluation.HasCoverChange)
            RestoreOriginalCoverInDraft();
        else if (!HasEffectiveMotionVideo)
            CloseMedia();
    }

    [RelayCommand]
    private void ClearOrRestoreVideoSlot()
    {
        if (!HasDocument) return;
        if (DraftEvaluation.HasVideoAssetChange)
            RestoreOriginalVideoInDraft();
        else if (!HasEffectiveCoverPhoto)
            CloseMedia();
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

        if (HasSuggestedVideoCompanion)
            await SetMotionVideoFromSlotAsync(companion);
        else if (HasSuggestedPhotoCompanion)
            await SetCoverPhotoFromSlotAsync(companion);
    }

    [RelayCommand]
    private void DismissSuggestedCompanion()
    {
        SuggestedCompanionPath = null;
    }

    [RelayCommand]
    private async Task ReplaceCoverImageAsync()
    {
        await SelectCoverPhotoSlotAsync();
    }

    [RelayCommand]
    private async Task ReplaceMotionVideoAsync()
    {
        await SelectMotionVideoSlotAsync();
    }

    [RelayCommand]
    private void LocateVideoInExplorer()
    {
        if (CurrentDocument == null) return;
        string? path = !string.IsNullOrEmpty(CurrentDocument.MotionPath) && File.Exists(CurrentDocument.MotionPath)
            ? CurrentDocument.MotionPath
            : CurrentDocument.PrimaryPath;

        if (!string.IsNullOrEmpty(path) && File.Exists(path))
        {
            try { FilePickerService.RevealInExplorer(path); }
            catch (Exception ex) { LogService.FileOp($"LocateVideoInExplorer failed: {ex.Message}", LogLevel.Warning, ex); }
        }
    }

    private BitmapImage? GetOrLoadReplacedCoverThumbnail(string? imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
        {
            _replacedCoverThumbnail = null;
            _replacedCoverThumbnailPath = null;
            return null;
        }

        if (_replacedCoverThumbnail is BitmapImage cached &&
            string.Equals(_replacedCoverThumbnailPath, imagePath, StringComparison.OrdinalIgnoreCase))
        {
            return cached;
        }

        try
        {
            var bmp = new BitmapImage(new Uri(imagePath)) { DecodePixelWidth = 160 };
            _replacedCoverThumbnail = bmp;
            _replacedCoverThumbnailPath = imagePath;
            return bmp;
        }
        catch (Exception ex)
        {
            LogService.Debug($"Failed to load replaced cover thumbnail '{Path.GetFileName(imagePath)}': {ex.Message}", LogSource.UI);
            _replacedCoverThumbnail = null;
            _replacedCoverThumbnailPath = null;
            return null;
        }
    }

    private async Task RefreshReplacedCoverPreviewAsync(string imagePath)
    {
        _ = GetOrLoadReplacedCoverThumbnail(imagePath);
        OnPropertyChanged(nameof(CurrentCoverThumbnail));
        OnPropertyChanged(nameof(CurrentCoverThumbnailPlaceholderVisibility));
        SyncTimelineFrameEditsFromDraft();
        await LoadPreviewAsync(imagePath);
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
        EditDraftChangeKind.StripGps => ResourceService.GetString("EditPage_DraftPillStripGps"),
        EditDraftChangeKind.StripCameraModel => ResourceService.GetString("EditPage_DraftPillStripCamera"),
        EditDraftChangeKind.CaptureDateTime => ResourceService.GetString("EditPage_DraftPillDateTime"),
        EditDraftChangeKind.DeletedFrames => ResourceService.Format("EditPage_DraftPillDeletedFramesFmt", CurrentDraft.DeletedFrameIndices.Count),
        EditDraftChangeKind.InsertedFrames => ResourceService.Format("EditPage_DraftPillInsertedFramesFmt", CurrentDraft.InsertedFrames.Count),
        EditDraftChangeKind.ExternalFrameEdits => ResourceService.Format("EditPage_DraftPillExternalFramesFmt", CurrentDraft.ExternallyEditedFrames.Count),
        _ => kind.ToString()
    };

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

    // ══════════════════════════════════════════════════════════════
    //  第 3 步：画面旋转/镜像、视频裁切、导出音轨音量 & 条件诊断 InfoBar
    // ══════════════════════════════════════════════════════════════

    private bool _isTrimPreviewing;
    private long _previewTrimStartUs;
    private long _previewTrimEndUs;
    private int? _previewVolumePercent;
    private CancellationTokenSource? _diagnosticCts;
    private RepairAnalysisResult? _latestDiagnosticAnalysis;

    [ObservableProperty]
    private bool _draftRemoveAudio;

    partial void OnDraftRemoveAudioChanged(bool value)
    {
        if (!_isSyncingDraftSelectors)
        {
            _historyStack.Commit(CurrentDraft.WithAudio(CurrentDraft.VolumePercent, value));
        }
        OnPropertyChanged(nameof(CanAdjustExportVolume));
        NotifyTimelineVisualChanged();
    }

    [ObservableProperty]
    private bool _isDiagnosticInfoBarVisible;

    [ObservableProperty]
    private string _diagnosticInfoBarTitle = string.Empty;

    [ObservableProperty]
    private string _diagnosticInfoBarMessage = string.Empty;

    [ObservableProperty]
    private InfoBarSeverity _diagnosticInfoBarSeverity = InfoBarSeverity.Warning;

    [ObservableProperty]
    private bool _canQuickDiagnosticRepair;

    [ObservableProperty]
    private bool _isQuickDiagnosticRepairRunning;

    partial void OnIsDiagnosticInfoBarVisibleChanged(bool value) => NotifyDiagnosticBadgeChanged();
    partial void OnDiagnosticInfoBarSeverityChanged(InfoBarSeverity value) => NotifyDiagnosticBadgeChanged();
    partial void OnDiagnosticInfoBarTitleChanged(string value) => OnPropertyChanged(nameof(DiagnosticNoticeTitle));
    partial void OnDiagnosticInfoBarMessageChanged(string value) => OnPropertyChanged(nameof(DiagnosticNoticeMessage));

    private void NotifyDiagnosticBadgeChanged()
    {
        OnPropertyChanged(nameof(HasDiagnosticNotice));
        OnPropertyChanged(nameof(IsDiagnosticWarning));
        OnPropertyChanged(nameof(IsDiagnosticSuccess));
        OnPropertyChanged(nameof(IsDiagnosticError));
        OnPropertyChanged(nameof(DiagnosticBadgeShortLabel));
    }

    /// <summary>顶栏静默诊断小徽标是否显示（替代原压在画布上的大黄条 InfoBar）</summary>
    public bool HasDiagnosticNotice => HasDocument && IsDiagnosticInfoBarVisible;
    public bool IsDiagnosticWarning => HasDiagnosticNotice && DiagnosticInfoBarSeverity == InfoBarSeverity.Warning;
    public bool IsDiagnosticSuccess => HasDiagnosticNotice && DiagnosticInfoBarSeverity == InfoBarSeverity.Success;
    public bool IsDiagnosticError => HasDiagnosticNotice && DiagnosticInfoBarSeverity == InfoBarSeverity.Error;
    public string DiagnosticNoticeTitle => DiagnosticInfoBarTitle;
    public string DiagnosticNoticeMessage => DiagnosticInfoBarMessage;

    /// <summary>顶栏静默诊断小徽标简短文案（4 字左右，不喧宾夺主）</summary>
    public string DiagnosticBadgeShortLabel => DiagnosticInfoBarSeverity switch
    {
        InfoBarSeverity.Success => GetLocalizedOrFallback("EditPage_DiagnosticBadgeRepaired", "已修复"),
        InfoBarSeverity.Error => GetLocalizedOrFallback("EditPage_DiagnosticBadgeFailed", "修复失败"),
        _ => GetLocalizedOrFallback("EditPage_DiagnosticBadgeNotice", "兼容提示")
    };

    private static string GetLocalizedOrFallback(string key, string fallback)
    {
        string text = ResourceService.GetString(key);
        return string.IsNullOrWhiteSpace(text) || string.Equals(text, key, StringComparison.Ordinal)
            ? fallback
            : text;
    }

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
            if (!HasTransformDraft)
                return ResourceService.GetString("EditPage_TransformNone");

            string rotPart = DraftRotationDegrees != 0 ? $"{DraftRotationDegrees}°" : string.Empty;
            string flipPart = DraftFlipHorizontal ? ResourceService.GetString("EditPage_TransformFlipLabel") : string.Empty;
            if (!string.IsNullOrEmpty(rotPart) && !string.IsNullOrEmpty(flipPart))
                return $"{rotPart} · {flipPart}";
            return !string.IsNullOrEmpty(rotPart) ? rotPart : flipPart;
        }
    }

    [RelayCommand]
    private void RotateLeft()
    {
        if (!CanEditTransform) return;
        _historyStack.Commit(CurrentDraft.WithRotationDelta(-90));
    }

    [RelayCommand]
    private void RotateRight()
    {
        if (!CanEditTransform) return;
        _historyStack.Commit(CurrentDraft.WithRotationDelta(90));
    }

    [RelayCommand]
    private void ToggleFlipHorizontal()
    {
        if (!CanEditTransform) return;
        _historyStack.Commit(CurrentDraft.WithToggleFlipHorizontal());
    }

    [RelayCommand]
    private void ResetTransform()
    {
        if (!HasTransformDraft) return;
        _historyStack.Commit(CurrentDraft with { RotationDegrees = 0, FlipHorizontal = false });
    }

    public long TotalDurationUs
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(CurrentDraft.ReplacedVideoPath) &&
                _replacedVideoDurationUs is > 0)
            {
                return _replacedVideoDurationUs.Value;
            }
            if (CurrentDocument is { DurationUs: > 0 } doc)
                return doc.DurationUs;
            if (TimelineFrames.Count > 0)
            {
                long lastUs = TimelineFrames[^1].Timestamp.Ticks / 10L;
                long stepUs = TimelineFrames.Count > 1
                    ? Math.Max(33_333L, (TimelineFrames[^1].Timestamp - TimelineFrames[0].Timestamp).Ticks / 10L / (TimelineFrames.Count - 1))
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

    public bool HasTrimDraft =>
        TotalDurationUs > 0 && (EffectiveTrimStartUs > 0 || EffectiveTrimEndUs < TotalDurationUs);

    public bool CanEditTrim =>
        HasDocument && !IsSelectedPairIncomplete && HasEffectiveMotionVideo &&
        HasTimelineFrames && TotalDurationUs > 0;

    public string TrimSummaryText
    {
        get
        {
            long total = TotalDurationUs;
            if (total <= 0) return "--";
            double startSec = EffectiveTrimStartUs / 1_000_000.0;
            double endSec = EffectiveTrimEndUs / 1_000_000.0;
            return $"{startSec:F2}s → {endSec:F2}s";
        }
    }

    public string TrimDurationText
    {
        get
        {
            long total = TotalDurationUs;
            if (total <= 0) return "--";
            double durSec = Math.Max(0L, EffectiveTrimEndUs - EffectiveTrimStartUs) / 1_000_000.0;
            return $"{durSec:F2}s";
        }
    }

    /// <summary>输出面板：封装形态与扩展名摘要（如 "单文件 (.JPG + .MP4)" 或 "双文件 (.HEIC + .MOV)"）</summary>
    public string OutputFormSummaryText
    {
        get
        {
            if (CurrentDocument == null)
                return string.Empty;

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

    /// <summary>输出面板：实时预览保存副本的目标文件名</summary>
    public string OutputFileNamePreviewText
    {
        get
        {
            if (CurrentDocument == null || string.IsNullOrEmpty(CurrentDocument.PrimaryPath))
                return string.Empty;

            var profile = EditSavePipeline.ResolveEffectiveOutputProfile(CurrentDocument, CurrentDraft);

            string stem = Path.GetFileNameWithoutExtension(CurrentDocument.PrimaryPath);
            string suffix = IsComposingLivePhoto
                ? "_live"
                : (DraftEvaluation.HasCoverChange ? "_cover" : "_edited");
            string imgExt = EditSavePipeline.GetRecommendedOutputExtension(profile);
            string vidExt = profile.MediaRequirement.VideoContainer == VideoContainer.Mov ? ".mov" : ".mp4";
            bool isDual = profile.TargetProtocol is TargetProtocol.AppleLivePhoto or TargetProtocol.VivoLegacyDualFile;
            return isDual
                ? $"{stem}{suffix}{imgExt} + {vidExt}"
                : $"{stem}{suffix}{imgExt}";
        }
    }

    private long ResolveMinimumTrimSpanUs(long totalUs)
    {
        if (TimelineFrames.Count > 1 && totalUs > 0)
        {
            long avgFrameUs = Math.Max(10_000L, totalUs / TimelineFrames.Count);
            return Math.Min(avgFrameUs, totalUs);
        }
        return Math.Min(200_000L, totalUs);
    }

    private long[] CollectTimelineFrameStartUs()
    {
        int count = TimelineFrames.Count;
        var starts = new long[count];
        for (int i = 0; i < count; i++)
        {
            starts[i] = Math.Max(0L, TimelineFrames[i].Timestamp.Ticks / 10L);
        }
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
    private void SetTrimStartAtCurrentFrame()
    {
        if (!CanEditTrim || SelectedTimelineFrame == null || TimelineFrames.Count == 0) return;

        long total = TotalDurationUs;
        long[] frameStarts = CollectTimelineFrameStartUs();
        int frameIdx = Math.Clamp(TimelineFrames.IndexOf(SelectedTimelineFrame), 0, frameStarts.Length - 1);
        int currentEndBoundary = DesktopTimelineMath.TimeUsToNearestFrameBoundary(EffectiveTrimEndUs, frameStarts, total);

        var (startB, endB) = DesktopTimelineMath.ClampTrimBoundaries(
            frameIdx,
            currentEndBoundary,
            frameStarts.Length,
            editingStart: true,
            minSpanFrames: 1);

        long targetStartUs = DesktopTimelineMath.FrameBoundaryToTimeUs(startB, frameStarts, total);
        long targetEndUs = DesktopTimelineMath.FrameBoundaryToTimeUs(endB, frameStarts, total);
        CommitTrimRangeUs(targetStartUs, CurrentDraft.TrimEndUs.HasValue ? targetEndUs : null);
    }

    [RelayCommand]
    private void SetTrimEndAtCurrentFrame()
    {
        if (!CanEditTrim || SelectedTimelineFrame == null || TimelineFrames.Count == 0) return;

        long total = TotalDurationUs;
        long[] frameStarts = CollectTimelineFrameStartUs();
        int frameIdx = Math.Clamp(TimelineFrames.IndexOf(SelectedTimelineFrame), 0, frameStarts.Length - 1);
        int currentStartBoundary = DesktopTimelineMath.TimeUsToNearestFrameBoundary(EffectiveTrimStartUs, frameStarts, total);

        // 出点落在当前选中帧的末尾边界（frameIdx + 1），使当前帧包含在保留片段内
        var (startB, endB) = DesktopTimelineMath.ClampTrimBoundaries(
            currentStartBoundary,
            frameIdx + 1,
            frameStarts.Length,
            editingStart: false,
            minSpanFrames: 1);

        long targetStartUs = DesktopTimelineMath.FrameBoundaryToTimeUs(startB, frameStarts, total);
        long targetEndUs = DesktopTimelineMath.FrameBoundaryToTimeUs(endB, frameStarts, total);
        CommitTrimRangeUs(CurrentDraft.TrimStartUs.HasValue ? targetStartUs : null, targetEndUs);
    }

    [RelayCommand]
    private void ResetTrimRange()
    {
        _isTrimPreviewing = false;
        _historyStack.Commit(CurrentDraft.WithTrimRange(null, null));
    }

    private void UpdateTimelineFrameTrimStates()
    {
        if (TimelineFrames.Count == 0) return;

        bool active = HasTrimDraft || _isTrimPreviewing;
        long startUs = EffectiveTrimStartUs;
        long endUs = EffectiveTrimEndUs;

        foreach (var frame in TimelineFrames)
        {
            if (!active)
            {
                frame.IsTrimmedOut = false;
                continue;
            }

            long tsUs = frame.Timestamp.Ticks / 10L;
            frame.IsTrimmedOut = tsUs < startUs || tsUs > endUs;
        }
    }

    public bool CanEditExportAudio =>
        HasDocument && !IsSelectedPairIncomplete && HasEffectiveMotionVideo;

    public bool CanAdjustExportVolume => CanEditExportAudio && !DraftRemoveAudio;

    public int DraftVolumePercent => _previewVolumePercent ?? CurrentDraft.VolumePercent;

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

    public void CommitExportVolumePercent(int percent)
    {
        int clamped = Math.Clamp(percent, 0, 200);
        _previewVolumePercent = null;
        _historyStack.Commit(CurrentDraft.WithAudio(clamped, DraftRemoveAudio));
        NotifyTimelineVisualChanged();
    }

    [RelayCommand]
    private void DismissDiagnosticInfoBar()
    {
        IsDiagnosticInfoBarVisible = false;
    }

    [RelayCommand]
    private async Task RunQuickDiagnosticRepairAsync()
    {
        var doc = CurrentDocument;
        var analysis = _latestDiagnosticAnalysis;
        if (doc == null || analysis is not { NeedsRepair: true } || IsQuickDiagnosticRepairRunning)
            return;

        try
        {
            var folder = await FilePickerService.PickFolderAsync();
            if (folder == null) return;

            IsQuickDiagnosticRepairRunning = true;
            string destPath = Path.Combine(folder.Path, Path.GetFileName(doc.PrimaryPath));
            if (string.Equals(Path.GetFullPath(doc.PrimaryPath), Path.GetFullPath(destPath), StringComparison.OrdinalIgnoreCase))
            {
                string repairedDir = Path.Combine(folder.Path, "Repaired");
                Directory.CreateDirectory(repairedDir);
                destPath = Path.Combine(repairedDir, Path.GetFileName(doc.PrimaryPath));
            }

            var (success, message) = await LivePhotoRepairService.RepairAsync(
                doc.PrimaryPath,
                destPath,
                analysis,
                CancellationToken.None);

            if (success)
            {
                DiagnosticInfoBarSeverity = InfoBarSeverity.Success;
                DiagnosticInfoBarTitle = ResourceService.GetString("EditPage_DiagnosticRepairedTitle");
                DiagnosticInfoBarMessage = ResourceService.Format(
                    "EditPage_DiagnosticRepairedMessage",
                    Path.GetDirectoryName(destPath) ?? folder.Path);
                CanQuickDiagnosticRepair = false;
            }
            else
            {
                DiagnosticInfoBarSeverity = InfoBarSeverity.Error;
                DiagnosticInfoBarTitle = ResourceService.GetString("EditPage_DiagnosticRepairFailedTitle");
                DiagnosticInfoBarMessage = message;
            }
        }
        catch (Exception ex)
        {
            LogService.Repair($"Quick diagnostic repair failed: {ex.Message}", LogLevel.Warning, ex);
            DiagnosticInfoBarSeverity = InfoBarSeverity.Error;
            DiagnosticInfoBarTitle = ResourceService.GetString("EditPage_DiagnosticRepairFailedTitle");
            DiagnosticInfoBarMessage = ex.Message;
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
        DiagnosticInfoBarTitle = string.Empty;
        DiagnosticInfoBarMessage = string.Empty;

        if (doc == null || string.IsNullOrWhiteSpace(doc.PrimaryPath) || !File.Exists(doc.PrimaryPath))
            return;

        _diagnosticCts = new CancellationTokenSource();
        _ = RunDocumentDiagnosticAsync(doc.PrimaryPath, _diagnosticCts.Token);
    }

    private async Task RunDocumentDiagnosticAsync(string primaryPath, CancellationToken token)
    {
        try
        {
            var analysis = await LivePhotoRepairService.AnalyzeFileAsync(primaryPath, token);
            if (token.IsCancellationRequested) return;
            if (!string.Equals(CurrentDocument?.PrimaryPath, primaryPath, StringComparison.OrdinalIgnoreCase))
                return;

            _latestDiagnosticAnalysis = analysis;
            if (!analysis.NeedsRepair)
            {
                IsDiagnosticInfoBarVisible = false;
                CanQuickDiagnosticRepair = false;
                return;
            }

            DiagnosticInfoBarSeverity = InfoBarSeverity.Warning;
            DiagnosticInfoBarTitle = ResourceService.GetString("EditPage_DiagnosticTitle");
            DiagnosticInfoBarMessage = !string.IsNullOrWhiteSpace(analysis.IssueDescription)
                ? analysis.IssueDescription
                : ResourceService.GetString("EditPage_DiagnosticDefaultMessage");
            CanQuickDiagnosticRepair = true;
            IsDiagnosticInfoBarVisible = true;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            LogService.Debug($"EditPage diagnostic check skipped: {ex.Message}", LogSource.UI);
        }
    }

    // ══════════════════════════════════════════════════════════════
    //  第 4 步：外部应用编辑 + 自动监听回写 + 一键还原
    // ══════════════════════════════════════════════════════════════

    private readonly ExternalEditSessionService _externalEditService = new();

    [ObservableProperty]
    private bool _isCoverExternalEditing;

    [ObservableProperty]
    private string _coverExternalEditStatusText = string.Empty;

    [ObservableProperty]
    private bool _isCoverExternalLaunching;

    partial void OnIsCoverExternalLaunchingChanged(bool value) =>
        OnPropertyChanged(nameof(CanEditCoverExternal));

    [ObservableProperty]
    private bool _isVideoExternalEditing;

    [ObservableProperty]
    private string _videoExternalEditStatusText = string.Empty;

    [ObservableProperty]
    private bool _isVideoExternalLaunching;

    partial void OnIsVideoExternalLaunchingChanged(bool value) =>
        OnPropertyChanged(nameof(CanEditVideoExternal));

    public bool CanEditCoverExternal =>
        HasDocument && HasExplicitCoverImage && !IsSelectedPairIncomplete && !IsCoverExternalLaunching;

    public bool CanEditVideoExternal =>
        HasDocument && !IsSelectedPairIncomplete && HasEffectiveMotionVideo && !IsVideoExternalLaunching;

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
            await FilePickerService.OpenFileWithPickerAsync(session.WorkingFilePath);
        }
        catch (Exception ex)
        {
            LogService.FileOp($"EditCoverInExternalAppAsync failed: {ex.Message}", LogLevel.Warning, ex);
            IsCoverExternalEditing = false;
            CoverExternalEditStatusText = ResourceService.Format("EditPage_ExternalEditFailedFmt", ex.Message);
        }
        finally
        {
            IsCoverExternalLaunching = false;
        }
    }

    [RelayCommand]
    private async Task SyncExternalCoverNowAsync()
    {
        var session = _externalEditService.GetActiveSession(ExternalEditTargetKind.CoverImage);
        if (session != null)
            await session.CheckForChangesNowAsync();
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
            await FilePickerService.OpenFileWithPickerAsync(session.WorkingFilePath);
        }
        catch (Exception ex)
        {
            LogService.FileOp($"EditVideoInExternalAppAsync failed: {ex.Message}", LogLevel.Warning, ex);
            IsVideoExternalEditing = false;
            VideoExternalEditStatusText = ResourceService.Format("EditPage_ExternalEditFailedFmt", ex.Message);
        }
        finally
        {
            IsVideoExternalLaunching = false;
        }
    }

    [RelayCommand]
    private async Task SyncExternalVideoNowAsync()
    {
        var session = _externalEditService.GetActiveSession(ExternalEditTargetKind.MotionVideo);
        if (session != null)
            await session.CheckForChangesNowAsync();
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
        _ = LoadAudioWaveformForCurrentDocumentAsync();
    }

    public void CleanupExternalEditSessions()
    {
        _externalEditService.CloseAllSessions();
        _editedFrameThumbnailCache.Clear();
        _activeExternalFrameIndex = null;
        IsCoverExternalEditing = false;
        CoverExternalEditStatusText = string.Empty;
        IsVideoExternalEditing = false;
        VideoExternalEditStatusText = string.Empty;
        IsSingleFrameExternalEditing = false;
        SingleFrameExternalEditStatusText = string.Empty;
    }

    private void OnExternalEditRevisionCommitted(object? sender, ExternalEditRevisionEventArgs args)
    {
        var dispatcher = App.MainWindow?.DispatcherQueue;
        if (dispatcher != null && !dispatcher.HasThreadAccess)
        {
            dispatcher.TryEnqueue(() => ApplyExternalEditRevisionOnUi(args));
        }
        else
        {
            ApplyExternalEditRevisionOnUi(args);
        }
    }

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
            _ = RefreshReplacedCoverPreviewAsync(args.SnapshotPath);
            IsCoverExternalEditing = true;
            CoverExternalEditStatusText = ResourceService.Format(
                "EditPage_ExternalEditSyncedFmt", args.RevisionNumber, timeText);
        }
        else if (args.TargetKind == ExternalEditTargetKind.MotionVideo)
        {
            _historyStack.Commit(CurrentDraft.WithReplacedVideo(args.SnapshotPath, externallyEdited: true));
            _ = LoadAudioWaveformForCurrentDocumentAsync();
            IsVideoExternalEditing = true;
            VideoExternalEditStatusText = ResourceService.Format(
                "EditPage_ExternalEditSyncedFmt", args.RevisionNumber, timeText);
        }
        else if (args.TargetKind == ExternalEditTargetKind.SingleFrame && args.FrameIndex is int frameIdx)
        {
            _activeExternalFrameIndex = frameIdx;
            _historyStack.Commit(CurrentDraft.WithExternallyEditedFrame(frameIdx, args.SnapshotPath));
            IsSingleFrameExternalEditing = true;
            SingleFrameExternalEditStatusText = ResourceService.Format(
                "EditPage_ExternalEditFrameSyncedFmt", frameIdx + 1, args.RevisionNumber, timeText);
            if (SelectedTimelineFrame?.FrameIndex == frameIdx)
            {
                _ = UpdatePreviewForTimelineFrameAsync(SelectedTimelineFrame);
            }
        }
    }

    // ══════════════════════════════════════════════════════════════
    //  第 5 步：时间轴帧级编辑（删帧 / 插帧 / 定格 / 单帧外部编辑）
    // ══════════════════════════════════════════════════════════════

    private readonly Dictionary<int, (string Path, BitmapImage Image)> _editedFrameThumbnailCache = new();
    private int? _activeExternalFrameIndex;

    [ObservableProperty]
    private bool _isSingleFrameExternalEditing;

    [ObservableProperty]
    private string _singleFrameExternalEditStatusText = string.Empty;

    [ObservableProperty]
    private bool _isSingleFrameExternalLaunching;

    partial void OnIsSingleFrameExternalLaunchingChanged(bool value) =>
        OnPropertyChanged(nameof(CanEditSelectedFrameExternal));

    public bool CanEditTimelineFrames =>
        HasDocument && !IsSelectedPairIncomplete && HasEffectiveMotionVideo &&
        HasTimelineFrames && SelectedTimelineFrame != null;

    public bool IsSelectedFrameDeleted =>
        SelectedTimelineFrame != null &&
        CurrentDraft.DeletedFrameIndices.Contains(SelectedTimelineFrame.FrameIndex);

    public bool CanDeleteSelectedFrame =>
        CanEditTimelineFrames &&
        (IsSelectedFrameDeleted || (TimelineFrames.Count - CurrentDraft.DeletedFrameIndices.Count) > 1);

    public string DeleteSelectedFrameButtonLabel =>
        ResourceService.GetString(IsSelectedFrameDeleted
            ? "EditPage_TimelineRestoreFrameText"
            : "EditPage_TimelineDeleteFrameText");

    public bool IsSelectedFrameExternallyEdited =>
        SelectedTimelineFrame != null &&
        CurrentDraft.ExternallyEditedFrames.ContainsKey(SelectedTimelineFrame.FrameIndex);

    public bool HasSelectedFrameInsertedFrames =>
        SelectedTimelineFrame != null &&
        CurrentDraft.InsertedFrames.Any(x => x.AfterFrameIndex == SelectedTimelineFrame.FrameIndex);

    public bool CanEditSelectedFrameExternal =>
        CanEditTimelineFrames && !IsSingleFrameExternalLaunching;

    private TimelineFrame? ResolveTargetTimelineFrame(TimelineFrame? frame) =>
        frame ?? SelectedTimelineFrame;

    [RelayCommand]
    private void ToggleDeleteFrame(TimelineFrame? frame = null)
    {
        var target = ResolveTargetTimelineFrame(frame);
        if (target == null || !HasDocument || IsSelectedPairIncomplete || !HasEffectiveMotionVideo)
            return;

        bool currentlyDeleted = CurrentDraft.DeletedFrameIndices.Contains(target.FrameIndex);
        if (!currentlyDeleted && (TimelineFrames.Count - CurrentDraft.DeletedFrameIndices.Count) <= 1)
            return;

        _historyStack.Commit(CurrentDraft.WithToggleDeleteFrame(target.FrameIndex));
    }

    [RelayCommand]
    private void InsertFreezeFrameAfterFrame(TimelineFrame? frame = null)
    {
        var target = ResolveTargetTimelineFrame(frame);
        if (target == null || !HasDocument || IsSelectedPairIncomplete || !HasEffectiveMotionVideo)
            return;

        _historyStack.Commit(CurrentDraft.WithInsertedFrame(new EditInsertedFrame
        {
            AfterFrameIndex = target.FrameIndex,
            ImagePath = target.FullFramePath ?? "__freeze__",
            DurationUs = 500_000L,
            IsFreezeCopy = true
        }));
    }

    [RelayCommand]
    private async Task InsertExternalImageAfterFrameAsync(TimelineFrame? frame = null)
    {
        var target = ResolveTargetTimelineFrame(frame);
        if (target == null || !HasDocument || IsSelectedPairIncomplete || !HasEffectiveMotionVideo)
            return;

        string? picked = await FilePickerService.PickSingleImageFileAsync();
        if (string.IsNullOrWhiteSpace(picked) || !File.Exists(picked))
            return;

        _historyStack.Commit(CurrentDraft.WithInsertedFrame(new EditInsertedFrame
        {
            AfterFrameIndex = target.FrameIndex,
            ImagePath = picked,
            DurationUs = 500_000L,
            IsFreezeCopy = false
        }));
    }

    [RelayCommand]
    private void ClearInsertedFramesAfterFrame(TimelineFrame? frame = null)
    {
        var target = ResolveTargetTimelineFrame(frame);
        if (target == null || !HasDocument || IsSelectedPairIncomplete || !HasEffectiveMotionVideo)
            return;

        _historyStack.Commit(CurrentDraft.WithRemovedInsertedFramesAfter(target.FrameIndex));
    }

    [RelayCommand]
    private async Task EditFrameInExternalAppAsync(TimelineFrame? frame = null)
    {
        var doc = CurrentDocument;
        var target = ResolveTargetTimelineFrame(frame);
        if (doc == null || target == null || !CanEditSelectedFrameExternal)
            return;

        try
        {
            IsSingleFrameExternalLaunching = true;
            var session = await _externalEditService.PrepareOrGetSessionAsync(new ExternalEditPrepareRequest
            {
                Document = doc,
                Draft = CurrentDraft,
                TargetKind = ExternalEditTargetKind.SingleFrame,
                FrameIndex = target.FrameIndex
            });

            _activeExternalFrameIndex = target.FrameIndex;
            IsSingleFrameExternalEditing = true;
            SingleFrameExternalEditStatusText = ResourceService.Format(
                "EditPage_ExternalEditFrameWatchingFmt", target.FrameIndex + 1);
            await FilePickerService.OpenFileWithPickerAsync(session.WorkingFilePath);
        }
        catch (Exception ex)
        {
            LogService.FileOp($"EditFrameInExternalAppAsync failed: {ex.Message}", LogLevel.Warning, ex);
            IsSingleFrameExternalEditing = false;
            SingleFrameExternalEditStatusText = ResourceService.Format("EditPage_ExternalEditFailedFmt", ex.Message);
        }
        finally
        {
            IsSingleFrameExternalLaunching = false;
        }
    }

    [RelayCommand]
    private void RevertExternalFrameEdit(TimelineFrame? frame = null)
    {
        var target = ResolveTargetTimelineFrame(frame);
        if (target == null || !HasDocument) return;

        if (_activeExternalFrameIndex == target.FrameIndex)
        {
            StopExternalFrameEdit();
        }

        _editedFrameThumbnailCache.Remove(target.FrameIndex);
        _historyStack.Commit(CurrentDraft.WithRemovedExternallyEditedFrame(target.FrameIndex));

        if (SelectedTimelineFrame?.FrameIndex == target.FrameIndex)
        {
            _ = UpdatePreviewForTimelineFrameAsync(SelectedTimelineFrame);
        }
    }

    [RelayCommand]
    private async Task SyncExternalFrameNowAsync()
    {
        if (_activeExternalFrameIndex is not int frameIdx) return;
        var session = _externalEditService.GetActiveSession(ExternalEditTargetKind.SingleFrame, frameIdx);
        if (session != null)
            await session.CheckForChangesNowAsync();
    }

    [RelayCommand]
    private void StopExternalFrameEdit()
    {
        if (_activeExternalFrameIndex is int frameIdx)
        {
            _externalEditService.StopSessionWatching(ExternalEditTargetKind.SingleFrame, frameIdx);
        }
        _activeExternalFrameIndex = null;
        IsSingleFrameExternalEditing = false;
        SingleFrameExternalEditStatusText = string.Empty;
    }

    private void SyncTimelineFrameEditsFromDraft()
    {
        if (TimelineFrames.Count == 0)
            return;

        Dictionary<int, int>? insertCounts = null;
        if (CurrentDraft.InsertedFrames.Count > 0)
        {
            insertCounts = new Dictionary<int, int>();
            foreach (var item in CurrentDraft.InsertedFrames)
            {
                insertCounts.TryGetValue(item.AfterFrameIndex, out int existing);
                insertCounts[item.AfterFrameIndex] = existing + 1;
            }
        }

        bool hasReplacedCover = !string.IsNullOrWhiteSpace(CurrentDraft.ReplacedCoverPath) &&
                                File.Exists(CurrentDraft.ReplacedCoverPath);
        BitmapImage? replacedCoverThumb = hasReplacedCover
            ? GetOrLoadReplacedCoverThumbnail(CurrentDraft.ReplacedCoverPath)
            : null;

        foreach (var frame in TimelineFrames)
        {
            frame.IsMarkedDeleted = CurrentDraft.DeletedFrameIndices.Contains(frame.FrameIndex);
            frame.InsertedAfterCount = insertCounts != null && insertCounts.TryGetValue(frame.FrameIndex, out int count)
                ? count
                : 0;

            if (CurrentDraft.ExternallyEditedFrames.TryGetValue(frame.FrameIndex, out var editedPath) &&
                !string.IsNullOrWhiteSpace(editedPath) &&
                File.Exists(editedPath))
            {
                frame.IsExternallyEditedFrame = true;
                if (!_editedFrameThumbnailCache.TryGetValue(frame.FrameIndex, out var cached) ||
                    !string.Equals(cached.Path, editedPath, StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        var bmp = new BitmapImage(new Uri(editedPath)) { DecodePixelWidth = 120 };
                        _editedFrameThumbnailCache[frame.FrameIndex] = (editedPath, bmp);
                        frame.EditedThumbnail = bmp;
                    }
                    catch (Exception ex)
                    {
                        LogService.Debug($"Failed to load edited frame thumbnail '{Path.GetFileName(editedPath)}': {ex.Message}", LogSource.UI);
                        frame.EditedThumbnail = null;
                    }
                }
                else
                {
                    frame.EditedThumbnail = cached.Image;
                }
            }
            else if (frame.IsStillPhoto && hasReplacedCover)
            {
                frame.IsExternallyEditedFrame = true;
                frame.EditedThumbnail = replacedCoverThumb;
            }
            else
            {
                frame.IsExternallyEditedFrame = false;
                frame.EditedThumbnail = null;
            }
        }
    }

    private void ScheduleTimelineSyncForDraftVideo()
    {
        var doc = CurrentDocument;
        if (doc == null)
            return;

        string? desiredVideoPath = !string.IsNullOrWhiteSpace(CurrentDraft.ReplacedVideoPath) &&
                                   File.Exists(CurrentDraft.ReplacedVideoPath)
            ? CurrentDraft.ReplacedVideoPath
            : null;

        if (desiredVideoPath == null && IsSelectedPairIncomplete)
            return;

        if (string.Equals(_loadedTimelineVideoPath, desiredVideoPath, StringComparison.OrdinalIgnoreCase))
            return;

        _videoTimelineReloadCts?.Cancel();
        _videoTimelineReloadCts?.Dispose();
        _videoTimelineReloadCts = new CancellationTokenSource();
        var ct = _videoTimelineReloadCts.Token;

        _ = ReloadTimelineForDraftVideoAsync(doc, desiredVideoPath, ct);
    }

    private async Task ReloadTimelineForDraftVideoAsync(
        EditDocument expectedDoc,
        string? overrideVideoPath,
        CancellationToken ct)
    {
        try
        {
            _loadedTimelineVideoPath = overrideVideoPath;

            if (overrideVideoPath != null)
            {
                try
                {
                    var facts = await NativeMediaService.ProbeVideoAsync(overrideVideoPath, ct).ConfigureAwait(false);
                    if (ct.IsCancellationRequested) return;
                    _replacedVideoFacts = facts;
                    _replacedVideoDurationUs = facts.DurationSeconds > 0
                        ? (long)Math.Round(facts.DurationSeconds * 1_000_000.0)
                        : null;
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    LogService.Debug($"Failed to probe replaced video duration '{Path.GetFileName(overrideVideoPath)}': {ex.Message}", LogSource.UI);
                    _replacedVideoFacts = null;
                    _replacedVideoDurationUs = null;
                }

                if (!string.Equals(CurrentDocument?.PrimaryPath, expectedDoc.PrimaryPath, StringComparison.OrdinalIgnoreCase))
                    return;

                var timelineDoc = expectedDoc with
                {
                    MotionPath = overrideVideoPath,
                    MediaKind = EditMediaKind.LivePhoto,
                    PairState = EditPairState.Complete,
                    CurrentKeyPhoto = null,
                    OriginalKeyPhoto = null
                };

                await LoadTimelineAsync(timelineDoc, ct).ConfigureAwait(false);
            }
            else
            {
                _replacedVideoFacts = null;
                _replacedVideoDurationUs = null;
                if (!string.Equals(CurrentDocument?.PrimaryPath, expectedDoc.PrimaryPath, StringComparison.OrdinalIgnoreCase))
                    return;

                if ((expectedDoc.IsLivePhoto && expectedDoc.IsPairComplete) || expectedDoc.MediaKind == EditMediaKind.Video)
                {
                    await LoadTimelineAsync(expectedDoc, ct).ConfigureAwait(false);
                }
                else
                {
                    var clearDispatcher = App.MainWindow?.DispatcherQueue;
                    void ClearTimelineOnUi()
                    {
                        if (ct.IsCancellationRequested ||
                            !string.Equals(CurrentDocument?.PrimaryPath, expectedDoc.PrimaryPath, StringComparison.OrdinalIgnoreCase))
                        {
                            return;
                        }

                        TimelineFrames.Clear();
                        HasTimelineFrames = false;
                        TimelineState = TimelineState.NotLoaded;
                        IsTimelineLoading = false;
                        SelectedTimelineFrame = null;
                        ResetAudioWaveform();
                    }

                    if (clearDispatcher != null && !clearDispatcher.HasThreadAccess)
                        clearDispatcher.TryEnqueue(ClearTimelineOnUi);
                    else
                        ClearTimelineOnUi();
                }
            }

            if (ct.IsCancellationRequested)
                return;

            var dispatcher = App.MainWindow?.DispatcherQueue;
            void RefreshOnUi()
            {
                if (ct.IsCancellationRequested ||
                    !string.Equals(CurrentDocument?.PrimaryPath, expectedDoc.PrimaryPath, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                RefreshAllDraftBindings();
                RefreshTimelineAndCanvasBindings();
                if (!string.IsNullOrWhiteSpace(CurrentDraft.ReplacedCoverPath) &&
                    File.Exists(CurrentDraft.ReplacedCoverPath) &&
                    (IsSelectedFileVideo || SelectedTimelineFrame == null || SelectedTimelineFrame.IsStillPhoto))
                {
                    _ = LoadPreviewAsync(CurrentDraft.ReplacedCoverPath);
                }
                else if (SelectedTimelineFrame != null)
                {
                    _ = UpdatePreviewForTimelineFrameAsync(SelectedTimelineFrame);
                }
                else if (!IsSelectedFileVideo && !string.IsNullOrEmpty(expectedDoc.PrimaryPath) && File.Exists(expectedDoc.PrimaryPath))
                {
                    _ = LoadPreviewAsync(expectedDoc.PrimaryPath);
                }
            }

            if (dispatcher != null && !dispatcher.HasThreadAccess)
                dispatcher.TryEnqueue(RefreshOnUi);
            else
                RefreshOnUi();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            LogService.FileOp($"ReloadTimelineForDraftVideoAsync failed: {ex.Message}", LogLevel.Warning, ex);
        }
    }
}
