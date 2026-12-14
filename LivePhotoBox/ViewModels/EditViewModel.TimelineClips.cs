using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.Input;
using LivePhotoBox.Media;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using LivePhotoBox.Interop;

namespace LivePhotoBox.ViewModels;

public readonly record struct LiveEdgeTrimState(
    Guid ClipId,
    Guid? LinkedCompanionClipId,
    bool IsAudioPrimary,
    bool IsStartEdge,
    long AppliedDeltaUs,
    long OrigClipEndUs,
    long PreviewEdgeTimelineUs,
    long PreviewSourceUs)
{
    /// <summary>向外拉长时的实时扩展时长（向内裁短时为 0，保持延迟波纹原地留空）。</summary>
    public long ExtendDeltaUs => Math.Max(0L, IsStartEdge ? -AppliedDeltaUs : AppliedDeltaUs);
}

public sealed partial class EditViewModel
{
    private Guid? _selectedVideoClipId;
    private Guid? _selectedAudioClipId;
    private readonly HashSet<Guid> _selectedVideoClipIds = new();
    private readonly HashSet<Guid> _selectedAudioClipIds = new();
    private Guid? _videoSelectionAnchorClipId;
    private Guid? _audioSelectionAnchorClipId;
    private long _playheadEffectiveUs;
    private long _playheadEffectiveFrameEndUs;
    private bool _hasUserMovedPlayheadSinceOpen;
    private TimelineProjection _cachedProjection = TimelineProjection.Empty;
    private ImmutableList<TimelineVideoClip>? _projectedVideoClips;
    private ImmutableList<TimelineAudioClip>? _projectedAudioClips;
    private readonly TimelinePreviewProxyService _previewProxyService = new();
    private bool _previewProxyHooked;
    private bool _isPreviewProxyRendering;

    public bool IsPreviewProxyRendering => _isPreviewProxyRendering;
    private ImmutableList<TimelineVideoClip> _defaultVideoClipsCache = ImmutableList<TimelineVideoClip>.Empty;
    private ImmutableList<TimelineAudioClip> _defaultAudioClipsCache = ImmutableList<TimelineAudioClip>.Empty;
    private long _defaultClipsDurationUs;
    private bool _defaultClipsHasAudio;

    // 逐帧精修模式（与连续模式彻底解耦：固定正方形帧卡、禁用缩放、支持单帧直接替换与多帧批量删帧）
    private bool _isFrameGridMode;
    private readonly HashSet<int> _selectedFrameSliceIndices = new();
    private int _primarySelectedSliceIndex = -1;
    private int _anchorSelectedSliceIndex = -1;

    public bool IsFrameGridMode
    {
        get => _isFrameGridMode;
        set
        {
            if (!SetProperty(ref _isFrameGridMode, value))
                return;

            if (value)
            {
                ClearClipSelection();
                if (HasExplicitFrameSelection)
                    ClearExplicitFrameSelection();
                EnsurePlayheadSliceSelected();
            }
            else
            {
                _selectedFrameSliceIndices.Clear();
                _primarySelectedSliceIndex = -1;
                _anchorSelectedSliceIndex = -1;
                var atPlayhead = CurrentTimelineProjection.VideoClips.FirstOrDefault(clip =>
                    clip.TimelineStartUs <= _playheadEffectiveUs && _playheadEffectiveUs < clip.TimelineEndUs);
                if (atPlayhead.Clip is not null)
                    SelectVideoClip(atPlayhead.Clip.ClipId);
            }

            NotifyClipBindingsChanged();
            NotifyTimelineVisualChanged();
        }
    }

    public IReadOnlySet<int> SelectedFrameSliceIndices => _selectedFrameSliceIndices;
    public int PrimarySelectedSliceIndex => _primarySelectedSliceIndex;
    public bool HasMultiFrameSliceSelection => IsFrameGridMode && _selectedFrameSliceIndices.Count > 1;

    public event Action? RequestScrollToPlayhead;

    private IReadOnlyList<(long TimelineStartUs, long TimelineEndUs, int SourceFrameIndex, int ClipIndex)> GetCurrentEffectiveSlices()
    {
        return CurrentTimelineProjection.ComputeEffectiveFrameSlices(
            GetCachedTimelineFrameStartUs(), TotalDurationUs, EffectiveTimelineFps);
    }

    private void EnsurePlayheadSliceSelected()
    {
        var slices = GetCurrentEffectiveSlices();
        if (slices.Count == 0)
        {
            _selectedFrameSliceIndices.Clear();
            _primarySelectedSliceIndex = -1;
            _anchorSelectedSliceIndex = -1;
            return;
        }

        int cur = FindCurrentEffectiveSliceIndex(slices);
        if (cur < 0 || cur >= slices.Count) cur = 0;
        _selectedFrameSliceIndices.Clear();
        _selectedFrameSliceIndices.Add(cur);
        _primarySelectedSliceIndex = cur;
        _anchorSelectedSliceIndex = cur;
    }

    public void SelectFrameSlice(int sliceIndex, bool additive = false, bool range = false)
    {
        var slices = GetCurrentEffectiveSlices();
        if (slices.Count == 0)
            return;

        int target = Math.Clamp(sliceIndex, 0, slices.Count - 1);
        int previewIdx = target;

        if (range)
        {
            int anchor = _anchorSelectedSliceIndex >= 0 && _anchorSelectedSliceIndex < slices.Count
                ? _anchorSelectedSliceIndex
                : (_primarySelectedSliceIndex >= 0 && _primarySelectedSliceIndex < slices.Count
                    ? _primarySelectedSliceIndex
                    : Math.Max(0, FindCurrentEffectiveSliceIndex(slices)));
            int lo = Math.Min(anchor, target);
            int hi = Math.Max(anchor, target);
            _selectedFrameSliceIndices.Clear();
            for (int i = lo; i <= hi; i++)
                _selectedFrameSliceIndices.Add(i);
            _anchorSelectedSliceIndex = anchor;
            _primarySelectedSliceIndex = target;
        }
        else if (additive)
        {
            if (!_selectedFrameSliceIndices.Remove(target))
            {
                _selectedFrameSliceIndices.Add(target);
                _primarySelectedSliceIndex = target;
                _anchorSelectedSliceIndex = target;
            }
            else if (_selectedFrameSliceIndices.Count > 0)
            {
                if (_primarySelectedSliceIndex == target)
                    _primarySelectedSliceIndex = _selectedFrameSliceIndices.Max();
                previewIdx = Math.Clamp(_primarySelectedSliceIndex, 0, slices.Count - 1);
            }
            else
            {
                _selectedFrameSliceIndices.Add(target);
                _primarySelectedSliceIndex = target;
                _anchorSelectedSliceIndex = target;
            }
        }
        else
        {
            _selectedFrameSliceIndices.Clear();
            _selectedFrameSliceIndices.Add(target);
            _primarySelectedSliceIndex = target;
            _anchorSelectedSliceIndex = target;
        }

        StopPlaybackRequested?.Invoke();
        MarkPlayheadMovedByUser();
        SeekEffectiveTimelineUs(slices[previewIdx].TimelineStartUs, emitPreview: true, snapToFrameBoundary: true);
        NotifyClipBindingsChanged();
        NotifyTimelineVisualChanged();
    }

    public void ClearFrameSliceSelection()
    {
        if (!IsFrameGridMode)
            return;
        EnsurePlayheadSliceSelected();
        NotifyClipBindingsChanged();
        NotifyTimelineVisualChanged();
    }

    public void SelectAllFrameSlices()
    {
        var slices = GetCurrentEffectiveSlices();
        if (slices.Count == 0)
            return;
        _selectedFrameSliceIndices.Clear();
        for (int i = 0; i < slices.Count; i++)
            _selectedFrameSliceIndices.Add(i);
        _anchorSelectedSliceIndex = 0;
        _primarySelectedSliceIndex = slices.Count - 1;
        NotifyClipBindingsChanged();
        NotifyTimelineVisualChanged();
    }

    public void StepOrExtendFrameGridSlice(int delta, bool extendRange)
    {
        var slices = GetCurrentEffectiveSlices();
        if (slices.Count == 0 || delta == 0)
            return;

        if (extendRange)
        {
            int cur = _primarySelectedSliceIndex >= 0 && _primarySelectedSliceIndex < slices.Count
                ? _primarySelectedSliceIndex
                : Math.Max(0, FindCurrentEffectiveSliceIndex(slices));
            int next = Math.Clamp(cur + delta, 0, slices.Count - 1);
            SelectFrameSlice(next, additive: false, range: true);
            RequestScrollToPlayhead?.Invoke();
            return;
        }

        int curSingle = _primarySelectedSliceIndex >= 0 && _primarySelectedSliceIndex < slices.Count
            ? _primarySelectedSliceIndex
            : Math.Max(0, FindCurrentEffectiveSliceIndex(slices));
        int nextSingle = Math.Clamp(curSingle + delta, 0, slices.Count - 1);
        SelectFrameSlice(nextSingle, additive: false, range: false);
        RequestScrollToPlayhead?.Invoke();
    }

    public bool IsCurrentFrameReplacedOrEdited
    {
        get
        {
            var slices = GetCurrentEffectiveSlices();
            if (slices.Count == 0)
                return IsSelectedFrameExternallyEdited;

            int cur = _primarySelectedSliceIndex >= 0 && _primarySelectedSliceIndex < slices.Count
                ? _primarySelectedSliceIndex
                : FindCurrentEffectiveSliceIndex(slices);
            if (cur >= 0 && cur < slices.Count)
            {
                var slice = slices[cur];
                if (CurrentTimelineProjection.VideoClips[slice.ClipIndex].Clip.FrameImagePath is not null)
                    return true;
                int srcIdx = slice.SourceFrameIndex;
                if (srcIdx >= 0 && CurrentDraft.ExternallyEditedFrames.ContainsKey(srcIdx))
                    return true;
            }
            return IsSelectedFrameExternallyEdited;
        }
    }

    public bool CanReplaceSelectedFrame =>
        HasDocument && HasEffectiveMotionVideo && !IsExportInProgress &&
        TimelineFrames.Count > 0 && GetCurrentEffectiveSlices().Count > 0;

    public bool CanRevertCurrentFrameReplacement =>
        HasDocument && !IsExportInProgress && IsCurrentFrameReplacedOrEdited;

    public bool CanDeleteSelectedFrameSlices
    {
        get
        {
            if (!HasDocument || !HasEffectiveMotionVideo || IsExportInProgress || TimelineFrames.Count == 0)
                return false;
            int total = GetCurrentEffectiveSlices().Count;
            if (total <= 1)
                return false;
            int delCount = _selectedFrameSliceIndices.Count > 0 ? _selectedFrameSliceIndices.Count : 1;
            return total - delCount >= 1;
        }
    }

    public string FrameGridDeleteTooltip
    {
        get
        {
            bool isZh = LocalizationService.Instance.IsChineseUi;
            int count = _selectedFrameSliceIndices.Count;
            if (IsFrameGridMode && count > 1)
                return isZh ? $"波纹删除所选 {count} 帧 (Delete)" : $"Ripple Delete {count} Selected Frames (Delete)";
            return isZh ? "波纹删除当前帧 (Delete)" : "Ripple Delete Current Frame (Delete)";
        }
    }

    public string FrameGridReplaceTooltip =>
        LocalizationService.Instance.IsChineseUi
            ? "选择本地图片直接替换当前帧画面（可拖入图片到帧卡）"
            : "Replace current frame with an image file (or drop an image onto a card)";

    public string FrameGridRevertTooltip =>
        LocalizationService.Instance.IsChineseUi
            ? "还原当前帧的画面替换 / 外部修改"
            : "Revert current frame replacement / external edit";

    public string FrameGridJumpToCoverTooltip =>
        LocalizationService.Instance.IsChineseUi
            ? "定位到当前实况封面帧"
            : "Jump to Live Photo cover frame";

    // 拖拽片段边缘时的延迟波纹实时预览态（拖拽中保持原位留空不波纹，松手后一次性提交并波纹替补）
    private ImmutableList<TimelineVideoClip>? _liveTrimPreviewVideos;
    private ImmutableList<TimelineAudioClip>? _liveTrimPreviewAudios;
    private ImmutableList<TimelineVideoClip>? _trimBaselineVideos;
    private ImmutableList<TimelineAudioClip>? _trimBaselineAudios;
    private LiveEdgeTrimState? _liveEdgeTrimState;

    public Guid? SelectedVideoClipId => _selectedVideoClipId;
    public Guid? SelectedAudioClipId => _selectedAudioClipId;
    public IReadOnlySet<Guid> SelectedVideoClipIds => _selectedVideoClipIds;
    public IReadOnlySet<Guid> SelectedAudioClipIds => _selectedAudioClipIds;
    public bool IsVideoClipSelected(Guid clipId) => _selectedVideoClipIds.Contains(clipId) ||
        TimelineProjection.GetLogicalClipMembers(EffectiveVideoClips, clipId)
            .Any(clip => _selectedVideoClipIds.Contains(clip.ClipId));
    public bool IsAudioClipSelected(Guid clipId) => _selectedAudioClipIds.Contains(clipId);
    public bool HasSelectedVideoClip => _selectedVideoClipIds.Count > 0;
    public bool HasSelectedAudioClip => _selectedAudioClipIds.Count > 0;
    public bool HasAnySelectedClip => _selectedVideoClipIds.Count > 0 || _selectedAudioClipIds.Count > 0;
    public LiveEdgeTrimState? LiveEdgeTrimVisual => _liveEdgeTrimState;

    public bool IsAudioLinked => true;

    public bool ShowClipTrimInspector => !IsFrameGridMode && HasEffectiveMotionVideo;
    public bool CanResetTrimRange => CurrentDraft.TrimStartUs.HasValue || CurrentDraft.TrimEndUs.HasValue;
    public string ResetTimelineLabel => LocalizationService.Instance.IsChineseUi
        ? "重置时间轴上的全部编辑…" : "Reset all timeline edits…";

    public long PlayheadEffectiveUs => _playheadEffectiveUs;
    public long PlayheadEffectiveFrameEndUs => _playheadEffectiveFrameEndUs;
    public bool HasUserMovedPlayheadSinceOpen => _hasUserMovedPlayheadSinceOpen;
    public void MarkPlayheadMovedByUser() => _hasUserMovedPlayheadSinceOpen = true;
    public bool IsLiveTrimPreviewActive => _liveEdgeTrimState.HasValue || _liveTrimPreviewVideos != null || _liveTrimPreviewAudios != null;
    public double EffectiveTimelineFps => EffectiveVideoFps > 1.0 ? EffectiveVideoFps : 30.0;

    public ImmutableList<TimelineVideoClip> EffectiveVideoClips
    {
        get
        {
            // 拖边实时预览期间保持基线片段不动（原地留空，松手后再波纹替补）
            if (_trimBaselineVideos != null)
                return _trimBaselineVideos;
            if (CurrentDraft.VideoClips.Count > 0)
                return CurrentDraft.VideoClips;
            EnsureDefaultClipsCache();
            return _defaultVideoClipsCache;
        }
    }

    public ImmutableList<TimelineAudioClip> EffectiveAudioClips
    {
        get
        {
            if (_trimBaselineAudios != null)
                return _trimBaselineAudios;
            if (CurrentDraft.VideoClips.Count > 0 || CurrentDraft.AudioClips.Count > 0)
                return CurrentDraft.AudioClips;
            EnsureDefaultClipsCache();
            return _defaultAudioClipsCache;
        }
    }

    public TimelineProjection CurrentTimelineProjection
    {
        get
        {
            EnsureProjectionUpToDate();
            return _cachedProjection;
        }
    }

    public long EffectiveTimelineDurationUs
    {
        get
        {
            var proj = CurrentTimelineProjection;
            if (proj.EffectiveVideoDurationUs > 0L)
                return proj.EffectiveVideoDurationUs;
            return TotalDurationUs;
        }
    }

    public long EffectiveCanvasDurationUs
    {
        get
        {
            var proj = CurrentTimelineProjection;
            long baseDur = proj.EffectiveDurationUs > 0L ? proj.EffectiveDurationUs : TotalDurationUs;
            long extendUs = _liveEdgeTrimState?.ExtendDeltaUs ?? 0L;
            return baseDur + extendUs;
        }
    }

    public bool HasLiveDurationAdvisory =>
        HasEffectiveLivePhoto &&
        EffectiveTimelineDurationUs > 0L &&
        (EffectiveTimelineDurationUs < 500_000L || EffectiveTimelineDurationUs > 4_000_000L);

    public string LiveDurationAdvisoryTooltip
    {
        get
        {
            if (!HasLiveDurationAdvisory) return string.Empty;
            double sec = EffectiveTimelineDurationUs / 1_000_000.0;
            return LocalizationService.Instance.IsChineseUi
                ? $"当前有效时长 {sec:F2}s；多数手机相册实况最佳动效区间为 1.0s ~ 3.5s（不影响正常保存导出）"
                : $"Effective duration is {sec:F2}s; most phone galleries work best with 1.0s – 3.5s Live Photos (saving/exporting is unaffected)";
        }
    }

    public bool HasModifiedTimelineClips => CurrentDraft.HasModifiedTimelineClips(CurrentDocument);

    public bool CanSplitAtPlayhead =>
        !IsFrameGridMode && HasDocument && HasEffectiveMotionVideo && !IsExportInProgress &&
        TimelineProjection.CanSplitAt(
            EffectiveVideoClips,
            EffectiveAudioClips,
            _playheadEffectiveUs,
            IsAudioLinked,
            _selectedAudioClipId);

    public bool CanTrimClipStartToPlayhead =>
        !IsFrameGridMode && HasDocument && HasEffectiveMotionVideo && !IsExportInProgress &&
        TimelineProjection.CanTrimClipToPlayhead(
            EffectiveVideoClips,
            EffectiveAudioClips,
            _playheadEffectiveUs,
            trimStartToPlayhead: true,
            IsAudioLinked,
            _selectedAudioClipId);

    public bool CanTrimClipEndToPlayhead =>
        !IsFrameGridMode && HasDocument && HasEffectiveMotionVideo && !IsExportInProgress &&
        TimelineProjection.CanTrimClipToPlayhead(
            EffectiveVideoClips,
            EffectiveAudioClips,
            _playheadEffectiveUs,
            trimStartToPlayhead: false,
            IsAudioLinked,
            _selectedAudioClipId);

    public bool CanDeleteSelectedClip
    {
        get
        {
            if (!HasDocument || !HasEffectiveMotionVideo || IsExportInProgress)
                return false;
            if (_selectedVideoClipIds.Count > 0)
            {
                var selected = _selectedVideoClipIds.SelectMany(id => TimelineProjection.GetLogicalClipMembers(EffectiveVideoClips, id))
                    .Select(clip => clip.ClipId).ToHashSet();
                int removeCount = selected.Count;
                return removeCount > 0 && EffectiveVideoClips.Count - removeCount >= 1;
            }
            if (_selectedAudioClipIds.Count > 0)
            {
                var linkedV = new HashSet<Guid>();
                foreach (var a in EffectiveAudioClips)
                {
                    if (_selectedAudioClipIds.Contains(a.ClipId) && a.LinkedVideoClipId.HasValue)
                        linkedV.Add(a.LinkedVideoClipId.Value);
                }
                if (linkedV.Count > 0)
                    return EffectiveVideoClips.Count(v => !linkedV.Contains(v.ClipId)) >= 1;
                return true;
            }
            return EffectiveVideoClips.Select(clip => clip.LogicalClipId).Distinct().Skip(1).Any();
        }
    }

    public bool CanToggleMuteSelectedAudioClip
    {
        get
        {
            if (!HasDocument || !HasEffectiveMotionVideo || IsExportInProgress || EffectiveAudioClips.Count == 0)
                return false;
            var target = ResolveTargetAudioClip();
            return target != null && !target.IsSilenceSpacer;
        }
    }

    public bool IsTargetAudioClipMuted => ResolveTargetAudioClip()?.IsMuted == true;

    public bool HasEditableTimelineAudio =>
        CanEditExportAudio && !IsExportInProgress && EffectiveAudioClips.Any(clip => !clip.IsSilenceSpacer);

    public bool CanAdjustTimelineVolume => HasEditableTimelineAudio &&
        (IsFrameGridMode || DraftRemoveAudio || _selectedAudioClipIds.Count == 0 || TimelineVolumeClipId.HasValue);

    public Guid? TimelineVolumeClipId => !IsFrameGridMode && !DraftRemoveAudio && _selectedAudioClipIds.Count == 1 &&
        ResolveTargetAudioClip() is { IsSilenceSpacer: false } target ? target.ClipId : null;

    public int TimelineVolumePercent => TimelineVolumeClipId.HasValue
        ? ResolveTargetAudioClip() is { IsMuted: false } clip ? clip.VolumePercent : 0
        : DraftRemoveAudio ? 0 : DraftVolumePercent;

    public string TimelineVolumeLabel => LocalizationService.Instance.IsChineseUi
        ? (TimelineVolumeClipId.HasValue ? "片段音量" : "整段音量")
        : (TimelineVolumeClipId.HasValue ? "Clip volume" : "Overall volume");

    public void CommitTimelineVolume(int percent, Guid? audioClipId)
    {
        if (!audioClipId.HasValue)
        {
            CommitExportVolumePercent(percent, restoreAudio: percent > 0);
            return;
        }

        var audioClips = EffectiveAudioClips;
        var chosen = audioClips.FirstOrDefault(clip => clip.ClipId == audioClipId.Value);
        var next = audioClips;
        if (chosen?.LinkedVideoClipId is Guid owner)
        {
            var owners = TimelineProjection.GetLogicalClipMembers(EffectiveVideoClips, owner)
                .Select(clip => clip.ClipId).ToHashSet();
            foreach (var clip in audioClips)
            {
                if (clip.LinkedVideoClipId is Guid id && owners.Contains(id))
                    next = TimelineProjection.SetAudioClipVolume(next, clip.ClipId, percent);
            }
        }
        else
            next = TimelineProjection.SetAudioClipVolume(next, audioClipId.Value, percent);
        if (!ReferenceEquals(audioClips, next))
        {
            StopPlaybackRequested?.Invoke();
            _historyStack.Commit(CurrentDraft.WithTimelineClips(EffectiveVideoClips, next));
        }
    }

    private void NotifyTimelineAudioControls()
    {
        OnPropertyChanged(nameof(HasEditableTimelineAudio));
        OnPropertyChanged(nameof(CanAdjustTimelineVolume));
        OnPropertyChanged(nameof(TimelineVolumeLabel));
        OnPropertyChanged(nameof(TimelineVolumePercent));
    }

    public string DeleteSelectedClipButtonLabel
    {
        get
        {
            bool isZh = LocalizationService.Instance.IsChineseUi;
            if (!EffectiveVideoClips.Select(clip => clip.LogicalClipId).Distinct().Skip(1).Any())
                return isZh ? "请先分割后再删除片段" : "Split first before deleting a clip";
            return isZh ? "波纹删除选中片段 (Delete)" : "Ripple Delete Clip (Delete)";
        }
    }

    public string TimelineClipSummaryText
    {
        get
        {
            if (!HasEffectiveMotionVideo || TimelineFrames.Count == 0)
                return string.Empty;

            if (HasTimelineSelectionPill)
                return $"{TimelineSelectionPillPrefixText} · {TimelineSelectionPillMetricsText}";

            return $"{TimelineFrameReadoutLabelText} {TimelineFrameReadoutCurrentText} {TimelineFrameReadoutTotalText} · {TimelineTotalDurationLabelText} {TimelineTotalDurationValueText}";
        }
    }

    private TimelineProjection GetTelemetryTimelineProjection()
    {
        if (_liveTrimPreviewVideos != null)
            return TimelineProjection.Build(_liveTrimPreviewVideos, _liveTrimPreviewAudios ?? EffectiveAudioClips);
        return CurrentTimelineProjection;
    }

    public bool IsPlayheadOnEffectiveCover
    {
        get
        {
            if (!HasDocument || !HasEffectiveMotionVideo || !HasEffectiveCoverPhoto || TimelineFrames.Count == 0)
                return false;
            if (!string.IsNullOrWhiteSpace(CurrentDraft.ReplacedCoverPath))
                return false;
            if (IsSelectedFileVideo && !CurrentDraft.SelectedCoverFrameIndex.HasValue && !CurrentDraft.SelectedCoverTimestampUs.HasValue)
                return false;

            var covMap = GetEffectiveCoverMapping();
            if (!covMap.HasValue)
                return false;

            var slices = CurrentTimelineProjection.ComputeEffectiveFrameSlices(
                GetCachedTimelineFrameStartUs(), TotalDurationUs, EffectiveTimelineFps);
            if (slices.Count == 0)
                return PlayheadTimelineFrame?.IsStillPhoto == true;

            int curIdx = FindCurrentEffectiveSliceIndex(slices);
            if (curIdx < 0 || curIdx >= slices.Count)
                return false;

            var curSlice = slices[curIdx];
            if (covMap.Value.SourceFrameIndex < 0)
            {
                return curSlice.ClipIndex >= 0 &&
                       curSlice.ClipIndex < CurrentTimelineProjection.VideoClips.Count &&
                       CurrentTimelineProjection.VideoClips[curSlice.ClipIndex].Clip.ClipId == covMap.Value.ClipId;
            }
            long tolUs = Math.Max(2_000L, curSlice.TimelineEndUs - curSlice.TimelineStartUs);
            return curSlice.SourceFrameIndex == covMap.Value.SourceFrameIndex &&
                   Math.Abs(curSlice.TimelineStartUs - covMap.Value.TimelineUs) <= tolUs;
        }
    }

    public string SetCoverButtonLabel
    {
        get
        {
            if (IsPlayheadOnEffectiveCover && !CanMarkSelectedFrameAsCover)
                return LocalizationService.Instance.IsChineseUi ? "当前封面" : "Key Photo";
            return ResourceService.GetString("EditPage_TimelineSetAsCoverLabel.Text");
        }
    }

    public string SetCoverButtonTooltip
    {
        get
        {
            bool isZh = LocalizationService.Instance.IsChineseUi;
            if (IsPlayheadOnEffectiveCover && !CanMarkSelectedFrameAsCover)
                return isZh ? "播放头当前所在帧已是实况封面" : "Current playhead frame is already the Live Photo cover";
            return isZh ? "将当前播放头所在帧设为实况封面 (K)" : "Set current playhead frame as Live Photo cover (K)";
        }
    }

    public string TimelineFrameReadoutLabelText =>
        LocalizationService.Instance.IsChineseUi ? "帧" : "Frame";

    public string TimelineFrameReadoutCurrentText
    {
        get
        {
            if (!HasEffectiveMotionVideo || TimelineFrames.Count == 0)
                return "0";
            var proj = GetTelemetryTimelineProjection();
            var slices = proj.ComputeEffectiveFrameSlices(
                GetCachedTimelineFrameStartUs(), TotalDurationUs, EffectiveTimelineFps);
            if (slices.Count == 0)
                return $"{Math.Clamp(_playheadFrameIndex + 1, 1, TimelineFrames.Count)}";
            int idx = FindCurrentEffectiveSliceIndex(slices);
            return $"{Math.Clamp(idx + 1, 1, slices.Count)}";
        }
    }

    public string TimelineFrameReadoutTotalText
    {
        get
        {
            if (!HasEffectiveMotionVideo || TimelineFrames.Count == 0)
                return "/ 0";
            var proj = GetTelemetryTimelineProjection();
            var slices = proj.ComputeEffectiveFrameSlices(
                GetCachedTimelineFrameStartUs(), TotalDurationUs, EffectiveTimelineFps);
            int total = slices.Count > 0 ? slices.Count : TimelineFrames.Count;
            return $"/ {total}";
        }
    }

    public string TimelineTotalDurationLabelText =>
        LocalizationService.Instance.IsChineseUi ? "总长" : "Total";

    public string TimelineTotalDurationValueText
    {
        get
        {
            if (!HasEffectiveMotionVideo || TimelineFrames.Count == 0)
                return "0.00s";
            var proj = GetTelemetryTimelineProjection();
            long effUs = proj.EffectiveVideoDurationUs > 0L ? proj.EffectiveVideoDurationUs : TotalDurationUs;
            return $"{Math.Max(0L, effUs) / 1_000_000.0:F2}s";
        }
    }

    public bool HasTimelineSelectionPill =>
        HasEffectiveMotionVideo && TimelineFrames.Count > 0 &&
        (IsFrameGridMode
            ? _selectedFrameSliceIndices.Count > 1
            : (HasAnySelectedClip || HasAnyExplicitTimelineSelection));

    public string TimelineSelectionPillPrefixText
    {
        get
        {
            if (!HasTimelineSelectionPill)
                return string.Empty;

            bool isZh = LocalizationService.Instance.IsChineseUi;
            if (IsFrameGridMode && _selectedFrameSliceIndices.Count > 1)
                return isZh ? "已选" : "Selected";

            var proj = GetTelemetryTimelineProjection();

            if (_selectedVideoClipIds.Count > 1)
                return isZh ? $"已选 {_selectedVideoClipIds.Count} 段" : $"{_selectedVideoClipIds.Count} Clips";

            if (_selectedVideoClipId.HasValue)
            {
                var vc = proj.FindVideoClip(_selectedVideoClipId.Value);
                if (vc.HasValue)
                {
                    bool multiTotal = proj.VideoClips.Count > 1;
                    string fracSuffix = multiTotal ? $" {vc.Value.Index + 1}/{proj.VideoClips.Count}" : string.Empty;
                    return vc.Value.Clip.Kind switch
                    {
                        TimelineClipKind.FreezeFrame => (isZh ? "定格" : "Freeze") + fracSuffix,
                        TimelineClipKind.ExternalImage => (isZh ? "图片" : "Image") + fracSuffix,
                        TimelineClipKind.ExternalVideo => (isZh ? "视频" : "Video") + fracSuffix,
                        _ => multiTotal
                            ? (isZh ? $"片段 {vc.Value.Index + 1}/{proj.VideoClips.Count}" : $"Clip {vc.Value.Index + 1}/{proj.VideoClips.Count}")
                            : (isZh ? "已选" : "Clip")
                    };
                }
            }

            if (_selectedAudioClipIds.Count > 1)
                return isZh ? $"音频 {_selectedAudioClipIds.Count} 段" : $"{_selectedAudioClipIds.Count} Audio";

            if (_selectedAudioClipId.HasValue)
            {
                var ac = proj.FindAudioClip(_selectedAudioClipId.Value);
                if (ac.HasValue)
                {
                    return proj.AudioClips.Count > 1
                        ? (isZh ? $"音频 #{ac.Value.Index + 1}" : $"Audio #{ac.Value.Index + 1}")
                        : (isZh ? "已选音频" : "Audio");
                }
            }

            if (HasSelectedAudioRange)
                return isZh ? "音频选区" : "Audio Range";

            if (_selectedFrameIndices.Count > 1)
                return isZh ? "已选帧" : "Frames";

            if (HasExplicitFrameSelection)
                return isZh ? "检视帧" : "Frame";

            return string.Empty;
        }
    }

    public string TimelineSelectionPillMetricsText
    {
        get
        {
            if (!HasTimelineSelectionPill)
                return string.Empty;

            bool isZh = LocalizationService.Instance.IsChineseUi;
            var proj = GetTelemetryTimelineProjection();
            var slices = proj.ComputeEffectiveFrameSlices(
                GetCachedTimelineFrameStartUs(), TotalDurationUs, EffectiveTimelineFps);

            if (IsFrameGridMode && _selectedFrameSliceIndices.Count > 1)
            {
                long sumUs = 0L;
                int validCount = 0;
                foreach (int idx in _selectedFrameSliceIndices)
                {
                    if (idx >= 0 && idx < slices.Count)
                    {
                        sumUs += Math.Max(0L, slices[idx].TimelineEndUs - slices[idx].TimelineStartUs);
                        validCount++;
                    }
                }
                return isZh
                    ? $"{validCount}帧 · {sumUs / 1_000_000.0:F2}s"
                    : $"{validCount}f · {sumUs / 1_000_000.0:F2}s";
            }

            if (_selectedVideoClipIds.Count > 1)
            {
                var idxSet = new HashSet<int>();
                long sumUs = 0L;
                for (int i = 0; i < proj.VideoClips.Count; i++)
                {
                    if (_selectedVideoClipIds.Contains(proj.VideoClips[i].Clip.ClipId))
                    {
                        idxSet.Add(proj.VideoClips[i].Index);
                        sumUs += proj.VideoClips[i].DurationUs;
                    }
                }
                int frames = slices.Count(s => idxSet.Contains(s.ClipIndex));
                return isZh
                    ? $"{frames}帧 · {sumUs / 1_000_000.0:F2}s"
                    : $"{frames}f · {sumUs / 1_000_000.0:F2}s";
            }

            if (_selectedVideoClipId.HasValue)
            {
                var vc = proj.FindVideoClip(_selectedVideoClipId.Value);
                if (vc.HasValue)
                {
                    int frames = Math.Max(1, slices.Count(s => s.ClipIndex == vc.Value.Index));
                    double durSec = vc.Value.DurationUs / 1_000_000.0;
                    return isZh
                        ? $"{frames}帧 · {durSec:F2}s"
                        : $"{frames}f · {durSec:F2}s";
                }
            }

            if (_selectedAudioClipIds.Count > 1)
            {
                long sumUs = proj.AudioClips.Where(c => _selectedAudioClipIds.Contains(c.Clip.ClipId)).Sum(c => c.DurationUs);
                return $"{sumUs / 1_000_000.0:F2}s";
            }

            if (_selectedAudioClipId.HasValue)
            {
                var ac = proj.FindAudioClip(_selectedAudioClipId.Value);
                if (ac.HasValue)
                {
                    double durSec = ac.Value.DurationUs / 1_000_000.0;
                    string muteTag = ac.Value.Clip.IsMuted ? (isZh ? " · 已静音" : " · Muted") : string.Empty;
                    return $"{durSec:F2}s{muteTag}";
                }
            }

            if (HasSelectedAudioRange)
            {
                double spanSec = Math.Max(0L, _selectedAudioRange.EndUs - _selectedAudioRange.StartUs) / 1_000_000.0;
                return $"{spanSec:F2}s";
            }

            if (_selectedFrameIndices.Count > 1)
            {
                double approxSec = _selectedFrameIndices.Count / Math.Max(1.0, EffectiveTimelineFps);
                return isZh
                    ? $"{_selectedFrameIndices.Count}帧 · {approxSec:F2}s"
                    : $"{_selectedFrameIndices.Count}f · {approxSec:F2}s";
            }

            if (HasExplicitFrameSelection)
                return $"#{_primarySelectedFrameIndex + 1}";

            return string.Empty;
        }
    }

    public void ClearAllTimelineSelections()
    {
        if (IsFrameGridMode)
        {
            ClearFrameSliceSelection();
            return;
        }
        if (HasAnySelectedClip)
            ClearClipSelection();
        if (HasAnyExplicitTimelineSelection)
            ClearExplicitFrameSelection();
    }

    internal void NotifyTimelineTelemetryChanged()
    {
        OnPropertyChanged(nameof(IsPlayheadOnEffectiveCover));
        OnPropertyChanged(nameof(CanMarkSelectedFrameAsCover));
        OnPropertyChanged(nameof(SetCoverButtonLabel));
        OnPropertyChanged(nameof(SetCoverButtonTooltip));
        OnPropertyChanged(nameof(TimelineToolbarSelectionText));
        OnPropertyChanged(nameof(ShowClipTrimInspector));
        OnPropertyChanged(nameof(CanResetTrimRange));
        OnPropertyChanged(nameof(TimelineFrameReadoutLabelText));
        OnPropertyChanged(nameof(TimelineFrameReadoutCurrentText));
        OnPropertyChanged(nameof(TimelineFrameReadoutTotalText));
        OnPropertyChanged(nameof(TimelineTotalDurationLabelText));
        OnPropertyChanged(nameof(TimelineTotalDurationValueText));
        OnPropertyChanged(nameof(HasTimelineSelectionPill));
        OnPropertyChanged(nameof(TimelineSelectionPillPrefixText));
        OnPropertyChanged(nameof(TimelineSelectionPillMetricsText));
        OnPropertyChanged(nameof(TimelineClipSummaryText));
        OnPropertyChanged(nameof(HasEditableStaticFrameDuration));
        OnPropertyChanged(nameof(SelectedFrameDurationSeconds));
        OnPropertyChanged(nameof(SelectedFrameDurationDisplay));
        OnPropertyChanged(nameof(HasMultiFrameSliceSelection));
        OnPropertyChanged(nameof(CanSwapSelectedFrames));
        OnPropertyChanged(nameof(IsCurrentFrameReplacedOrEdited));
        OnPropertyChanged(nameof(CanReplaceSelectedFrame));
        OnPropertyChanged(nameof(CanRevertCurrentFrameReplacement));
        OnPropertyChanged(nameof(CanDeleteSelectedFrameSlices));
        OnPropertyChanged(nameof(FrameGridDeleteTooltip));
        OnPropertyChanged(nameof(FrameGridReplaceTooltip));
        OnPropertyChanged(nameof(FrameGridRevertTooltip));
    }

    private void EnsureDefaultClipsCache()
    {
        if (IsImageSequenceDocument && CurrentDocument is { } seqDoc)
        {
            if (_defaultVideoClipsCache.Count == 0 && seqDoc.SequenceImagePaths.Count > 0)
            {
                long defaultDurUs = seqDoc.ImageFrameDurationUs;
                var builder = ImmutableList.CreateBuilder<TimelineVideoClip>();
                foreach (string path in seqDoc.SequenceImagePaths)
                    builder.Add(TimelineVideoClip.CreateExternalImage(path, defaultDurUs));
                _defaultVideoClipsCache = builder.ToImmutable();
                _defaultAudioClipsCache = ImmutableList<TimelineAudioClip>.Empty;
                _defaultClipsDurationUs = defaultDurUs * seqDoc.SequenceImagePaths.Count;
                _defaultClipsHasAudio = false;
            }
            return;
        }

        long dur = TotalDurationUs;
        bool hasAudio = HasAudioTrack;
        if (dur <= 0L)
        {
            _defaultVideoClipsCache = ImmutableList<TimelineVideoClip>.Empty;
            _defaultAudioClipsCache = ImmutableList<TimelineAudioClip>.Empty;
            _defaultClipsDurationUs = 0L;
            _defaultClipsHasAudio = false;
            return;
        }

        if (_defaultVideoClipsCache.Count == 0 ||
            _defaultClipsDurationUs != dur ||
            _defaultClipsHasAudio != hasAudio)
        {
            var (v, a) = TimelineProjection.CreateDefaultClips(dur, hasAudio);
            _defaultVideoClipsCache = v;
            _defaultAudioClipsCache = a;
            _defaultClipsDurationUs = dur;
            _defaultClipsHasAudio = hasAudio;
        }
    }

    private void EnsureProjectionUpToDate()
    {
        var v = EffectiveVideoClips;
        var a = EffectiveAudioClips;
        if (ReferenceEquals(v, _projectedVideoClips) && ReferenceEquals(a, _projectedAudioClips))
            return;

        _cachedProjection = TimelineProjection.Build(v, a);
        _projectedVideoClips = v;
        _projectedAudioClips = a;
    }

    public event Action<string>? CompositeProxyReady;

    private void EnsurePreviewProxyHooked()
    {
        if (_previewProxyHooked) return;
        _previewProxyHooked = true;
        _previewProxyService.RenderingStateChanged += rendering =>
        {
            UiDispatcher.Instance.Post(() =>
            {
                if (_isPreviewProxyRendering != rendering)
                {
                    _isPreviewProxyRendering = rendering;
                    OnPropertyChanged(nameof(IsPreviewProxyRendering));
                }
            });
        };
        _previewProxyService.ProxyReady += (_, proxyPath) =>
        {
            UiDispatcher.Instance.Post(() => CompositeProxyReady?.Invoke(proxyPath));
        };
    }

    private void ResetClipSelectionForNewDocument()
    {
        EnsurePreviewProxyHooked();
        _previewProxyService.ResetSession();
        _selectedVideoClipId = null;
        _selectedAudioClipId = null;
        _selectedVideoClipIds.Clear();
        _selectedAudioClipIds.Clear();
        _videoSelectionAnchorClipId = null;
        _audioSelectionAnchorClipId = null;
        _playheadEffectiveUs = 0L;
        _playheadEffectiveFrameEndUs = 0L;
        _hasUserMovedPlayheadSinceOpen = false;
        _liveTrimPreviewVideos = null;
        _liveTrimPreviewAudios = null;
        _trimBaselineVideos = null;
        _trimBaselineAudios = null;
        _liveEdgeTrimState = null;
        _defaultVideoClipsCache = ImmutableList<TimelineVideoClip>.Empty;
        _defaultAudioClipsCache = ImmutableList<TimelineAudioClip>.Empty;
        _defaultClipsDurationUs = 0L;
        EnsureProjectionUpToDate();
    }

    public void SelectVideoClip(Guid? clipId, bool additive = false, bool range = false)
    {
        if (!clipId.HasValue)
        {
            ClearClipSelection();
            return;
        }

        var members = TimelineProjection.GetLogicalClipMembers(EffectiveVideoClips, clipId.Value);
        if (members.Count == 0) return;
        var owners = members.Select(clip => clip.ClipId).ToHashSet();
        clipId = members[0].ClipId;
        var proj = CurrentTimelineProjection;
        var audios = EffectiveAudioClips;

        if (range)
        {
            var clicked = proj.FindVideoClip(clipId.Value);
            if (clicked.HasValue)
            {
                Guid? anchorId = _videoSelectionAnchorClipId ?? _selectedVideoClipId;
                int anchorIdx = anchorId.HasValue ? (proj.FindVideoClip(anchorId.Value)?.Index ?? clicked.Value.Index) : clicked.Value.Index;
                int lo = Math.Min(anchorIdx, clicked.Value.Index);
                int hi = Math.Max(anchorIdx, clicked.Value.Index);

                if (!additive)
                {
                    _selectedVideoClipIds.Clear();
                    _selectedAudioClipIds.Clear();
                }
                for (int i = lo; i <= hi; i++)
                {
                    var vid = proj.VideoClips[i].Clip.ClipId;
                    var group = TimelineProjection.GetLogicalClipMembers(EffectiveVideoClips, vid);
                    if (!_selectedVideoClipIds.Add(group[0].ClipId)) continue;
                    var groupIds = group.Select(clip => clip.ClipId).ToHashSet();
                    var linkedA = audios.FirstOrDefault(a => !a.IsSilenceSpacer &&
                        a.LinkedVideoClipId is Guid id && groupIds.Contains(id));
                    if (linkedA != null) _selectedAudioClipIds.Add(linkedA.ClipId);
                }
                _selectedVideoClipId = clipId.Value;
                _selectedAudioClipId = audios.FirstOrDefault(a => a.LinkedVideoClipId is Guid id && owners.Contains(id) && !a.IsSilenceSpacer)?.ClipId
                    ?? (_selectedAudioClipIds.Count > 0 ? _selectedAudioClipIds.First() : null);
            }
        }
        else if (additive)
        {
            if (_selectedVideoClipIds.Contains(clipId.Value))
            {
                _selectedVideoClipIds.Remove(clipId.Value);
                var linkedA = audios.FirstOrDefault(a => a.LinkedVideoClipId is Guid id && owners.Contains(id) && !a.IsSilenceSpacer);
                if (linkedA != null) _selectedAudioClipIds.Remove(linkedA.ClipId);
                _selectedVideoClipId = _selectedVideoClipIds.Count > 0 ? _selectedVideoClipIds.First() : null;
                _selectedAudioClipId = _selectedAudioClipIds.Count > 0 ? _selectedAudioClipIds.First() : null;
            }
            else
            {
                _selectedVideoClipIds.Add(clipId.Value);
                var linkedA = audios.FirstOrDefault(a => a.LinkedVideoClipId is Guid id && owners.Contains(id) && !a.IsSilenceSpacer);
                if (linkedA != null) _selectedAudioClipIds.Add(linkedA.ClipId);
                _selectedVideoClipId = clipId.Value;
                _videoSelectionAnchorClipId = clipId.Value;
                if (linkedA != null) _selectedAudioClipId = linkedA.ClipId;
            }
        }
        else
        {
            _selectedVideoClipIds.Clear();
            _selectedAudioClipIds.Clear();
            _selectedVideoClipIds.Add(clipId.Value);
            _selectedVideoClipId = clipId.Value;
            _videoSelectionAnchorClipId = clipId.Value;
            var linkedA = audios.FirstOrDefault(a => a.LinkedVideoClipId is Guid id && owners.Contains(id) && !a.IsSilenceSpacer);
            if (linkedA != null)
            {
                _selectedAudioClipIds.Add(linkedA.ClipId);
                _selectedAudioClipId = linkedA.ClipId;
            }
            else
            {
                _selectedAudioClipId = null;
            }
        }

        _selectedFrameIndices.Clear();
        _primarySelectedFrameIndex = -1;
        _selectedAudioRange = TimelineAudioRange.Empty;
        NotifyClipBindingsChanged();
    }

    public void SelectAudioClip(Guid? audioClipId, bool additive = false, bool range = false)
    {
        if (!audioClipId.HasValue)
        {
            ClearClipSelection();
            return;
        }

        var proj = CurrentTimelineProjection;
        var audios = EffectiveAudioClips;

        if (range)
        {
            var clicked = proj.FindAudioClip(audioClipId.Value);
            if (clicked.HasValue)
            {
                Guid? anchorId = _audioSelectionAnchorClipId ?? _selectedAudioClipId;
                int anchorIdx = anchorId.HasValue ? (proj.FindAudioClip(anchorId.Value)?.Index ?? clicked.Value.Index) : clicked.Value.Index;
                int lo = Math.Min(anchorIdx, clicked.Value.Index);
                int hi = Math.Max(anchorIdx, clicked.Value.Index);

                if (!additive)
                {
                    _selectedVideoClipIds.Clear();
                    _selectedAudioClipIds.Clear();
                }
                for (int i = lo; i <= hi; i++)
                {
                    var ac = proj.AudioClips[i].Clip;
                    _selectedAudioClipIds.Add(ac.ClipId);
                    if (ac.LinkedVideoClipId.HasValue)
                        _selectedVideoClipIds.Add(GetGroupAnchor(ac.LinkedVideoClipId.Value));
                }
                _selectedAudioClipId = audioClipId.Value;
                _selectedVideoClipId = (clicked.Value.Clip.LinkedVideoClipId is Guid owner ? (Guid?)GetGroupAnchor(owner) : null)
                    ?? (_selectedVideoClipIds.Count > 0 ? _selectedVideoClipIds.First() : null);
            }
        }
        else if (additive)
        {
            var clickedA = audios.FirstOrDefault(x => x.ClipId == audioClipId.Value);
            if (_selectedAudioClipIds.Contains(audioClipId.Value))
            {
                _selectedAudioClipIds.Remove(audioClipId.Value);
                if (clickedA?.LinkedVideoClipId is Guid lv)
                    _selectedVideoClipIds.Remove(GetGroupAnchor(lv));
                _selectedAudioClipId = _selectedAudioClipIds.Count > 0 ? _selectedAudioClipIds.First() : null;
                _selectedVideoClipId = _selectedVideoClipIds.Count > 0 ? _selectedVideoClipIds.First() : null;
            }
            else
            {
                _selectedAudioClipIds.Add(audioClipId.Value);
                if (clickedA?.LinkedVideoClipId is Guid lv)
                {
                    _selectedVideoClipId = GetGroupAnchor(lv);
                    _selectedVideoClipIds.Add(_selectedVideoClipId.Value);
                }
                _selectedAudioClipId = audioClipId.Value;
                _audioSelectionAnchorClipId = audioClipId.Value;
            }
        }
        else
        {
            _selectedVideoClipIds.Clear();
            _selectedAudioClipIds.Clear();
            _selectedAudioClipIds.Add(audioClipId.Value);
            _selectedAudioClipId = audioClipId.Value;
            _audioSelectionAnchorClipId = audioClipId.Value;
            var a = audios.FirstOrDefault(x => x.ClipId == audioClipId.Value);
            if (a?.LinkedVideoClipId is Guid lv)
            {
                _selectedVideoClipId = GetGroupAnchor(lv);
                _selectedVideoClipIds.Add(_selectedVideoClipId.Value);
            }
            else
            {
                _selectedVideoClipId = null;
            }
        }

        _selectedFrameIndices.Clear();
        _primarySelectedFrameIndex = -1;
        _selectedAudioRange = TimelineAudioRange.Empty;
        NotifyClipBindingsChanged();
    }

    public void ClearClipSelection()
    {
        if (!_selectedVideoClipId.HasValue && !_selectedAudioClipId.HasValue &&
            _selectedVideoClipIds.Count == 0 && _selectedAudioClipIds.Count == 0)
            return;
        _selectedVideoClipId = null;
        _selectedAudioClipId = null;
        _selectedVideoClipIds.Clear();
        _selectedAudioClipIds.Clear();
        _videoSelectionAnchorClipId = null;
        _audioSelectionAnchorClipId = null;
        NotifyClipBindingsChanged();
    }

    private Guid GetGroupAnchor(Guid clipId) => TimelineProjection.GetLogicalClipMembers(EffectiveVideoClips, clipId)
        .FirstOrDefault()?.ClipId ?? clipId;

    /// <summary>
    /// 在有效波纹时间轴上定位播放头（默认按 PR 风格严格吸附到离散帧左边界），带同帧去重避免高频拖拽卡顿。
    /// </summary>
    public void SeekEffectiveTimelineUs(
        long effectiveUs,
        bool emitPreview = true,
        bool snapToFrameBoundary = true,
        bool snapToNearestFrameStart = false)
    {
        var proj = CurrentTimelineProjection;
        long videoEndUs = Math.Max(0L, proj.EffectiveVideoDurationUs > 0L ? proj.EffectiveVideoDurationUs : TotalDurationUs);
        long clamped = Math.Max(0L, effectiveUs);
        long[] pts = GetCachedTimelineFrameStartUs();
        double fps = EffectiveTimelineFps;
        long stepUs = Math.Max(16_667L, (long)Math.Round(1_000_000.0 / fps));

        long nextEffUs;
        long nextFrameEndUs;
        if (clamped < videoEndUs && snapToFrameBoundary && proj.TrySnapEffectiveUsToFrameSpan(
                clamped, pts, TotalDurationUs, fps,
                out long fStart, out long fEnd, out _,
                snapToNearestFrameStart))
        {
            nextEffUs = fStart;
            nextFrameEndUs = fEnd;
        }
        else
        {
            nextEffUs = clamped;
            nextFrameEndUs = clamped + stepUs;
        }

        // 同帧去重：鼠标在同一帧内高频移动时不重复触发预览解码与全量 UI 通知
        if (nextEffUs == _playheadEffectiveUs && nextFrameEndUs == _playheadEffectiveFrameEndUs && !IsTimelinePlaying)
            return;

        _playheadEffectiveUs = nextEffUs;
        _playheadEffectiveFrameEndUs = nextFrameEndUs;

        var mapped = proj.MapTimelineToSource(_playheadEffectiveUs, pts, TotalDurationUs);
        if (mapped.HasValue)
        {
            if (mapped.Value.Clip.DisplayImagePath is { Length: > 0 } imagePath)
            {
                _playheadFrameIndex = mapped.Value.SourceFrameIndex;
                _playheadTimestampUs = mapped.Value.SourceUs;
                if (emitPreview)
                    RequestCanvasPreview(new CanvasPreviewRequest(CanvasPreviewKind.StaticImagePath, imagePath, ResetTransform: false));
            }
            else if (mapped.Value.Clip.Kind == TimelineClipKind.ExternalVideo &&
                     !string.IsNullOrWhiteSpace(mapped.Value.Clip.AssetPath) &&
                     File.Exists(mapped.Value.Clip.AssetPath))
            {
                _playheadTimestampUs = mapped.Value.SourceUs;
                if (emitPreview)
                    RequestCanvasPreview(new CanvasPreviewRequest(
                        CanvasPreviewKind.ExternalVideoFrame,
                        mapped.Value.Clip.AssetPath,
                        FrameIndex: -1,
                        ResetTransform: false,
                        TimestampUs: mapped.Value.SourceUs));
            }
            else if (mapped.Value.SourceFrameIndex >= 0 && mapped.Value.SourceFrameIndex < TimelineFrames.Count)
            {
                _playheadFrameIndex = mapped.Value.SourceFrameIndex;
                _playheadTimestampUs = TimelineFrames[mapped.Value.SourceFrameIndex].TimestampUs;
                if (emitPreview)
                    EmitCanvasPreviewForFrame(TimelineFrames[mapped.Value.SourceFrameIndex]);
            }
        }

        if (!HasExplicitFrameSelection)
        {
            TimelineFrame? nextTarget = PlayheadTimelineFrame;
            if (!ReferenceEquals(SelectedTimelineFrame, nextTarget))
                SelectedTimelineFrame = nextTarget;
        }

        if (_isFrameGridMode && _selectedFrameSliceIndices.Count <= 1)
            EnsurePlayheadSliceSelected();

        UpdateFramePositionSummaryText();
        OnPropertyChanged(nameof(PlayheadEffectiveUs));
        OnPropertyChanged(nameof(PlayheadEffectiveFrameEndUs));
        OnPropertyChanged(nameof(PlayheadFrameIndex));
        OnPropertyChanged(nameof(PlayheadTimestampUs));
        OnPropertyChanged(nameof(FormattedCurrentTimecode));
        OnPropertyChanged(nameof(CanSplitAtPlayhead));
        OnPropertyChanged(nameof(CanTrimClipStartToPlayhead));
        OnPropertyChanged(nameof(CanTrimClipEndToPlayhead));
        OnPropertyChanged(nameof(CanNavigatePreviousFrame));
        OnPropertyChanged(nameof(CanNavigateNextFrame));
        OnPropertyChanged(nameof(CanToggleMuteSelectedAudioClip));
        OnPropertyChanged(nameof(IsTargetAudioClipMuted));
        NotifyTimelineAudioControls();
        NotifyTimelineTelemetryChanged();
        NotifyTimelineVisualChanged();
    }

    /// <summary>
    /// 在有效波纹时间轴上严格逐帧步进（按离散帧切片精确移动，跨片段接缝无缝前进/后退）。
    /// </summary>
    public void StepEffectiveFrame(int delta)
    {
        if (delta == 0 || !HasEffectiveMotionVideo)
            return;

        MarkPlayheadMovedByUser();

        var proj = CurrentTimelineProjection;
        long[] pts = GetCachedTimelineFrameStartUs();
        double fps = EffectiveVideoFps > 1.0 ? EffectiveVideoFps : 30.0;
        var slices = proj.ComputeEffectiveFrameSlices(pts, TotalDurationUs, fps);
        if (slices.Count == 0)
            return;

        int curIdx = 0;
        for (int i = 0; i < slices.Count; i++)
        {
            if (_playheadEffectiveUs < slices[i].TimelineEndUs || i == slices.Count - 1)
            {
                curIdx = i;
                break;
            }
        }

        int nextIdx = Math.Clamp(curIdx + delta, 0, slices.Count - 1);
        SeekEffectiveTimelineUs(slices[nextIdx].TimelineStartUs, emitPreview: true, snapToFrameBoundary: true);
    }

    /// <summary>
    /// 播放期间由虚拟时间轴调度器更新有效播放头位置。
    /// </summary>
    public void UpdateEffectivePlaybackPosition(long effectiveUs)
    {
        long maxUs = Math.Max(0L, EffectiveTimelineDurationUs);
        _playheadEffectiveUs = Math.Clamp(effectiveUs, 0L, maxUs);
        PlaybackCurrentSeconds = _playheadEffectiveUs / 1_000_000.0;
        PlaybackDurationSeconds = maxUs / 1_000_000.0;

        long[] pts = GetCachedTimelineFrameStartUs();
        var mapped = CurrentTimelineProjection.MapTimelineToSource(_playheadEffectiveUs, pts, TotalDurationUs);
        if (mapped.HasValue && mapped.Value.SourceFrameIndex >= 0 && mapped.Value.SourceFrameIndex < TimelineFrames.Count)
        {
            _playheadFrameIndex = mapped.Value.SourceFrameIndex;
            _playheadTimestampUs = TimelineFrames[_playheadFrameIndex].TimestampUs;
        }

        if (!HasExplicitFrameSelection)
        {
            TimelineFrame? nextTarget = PlayheadTimelineFrame;
            if (!ReferenceEquals(SelectedTimelineFrame, nextTarget))
                SelectedTimelineFrame = nextTarget;
        }

        if (_isFrameGridMode && _selectedFrameSliceIndices.Count <= 1)
            EnsurePlayheadSliceSelected();

        OnPropertyChanged(nameof(PlayheadEffectiveUs));
        OnPropertyChanged(nameof(PlayheadFrameIndex));
        OnPropertyChanged(nameof(FormattedCurrentTimecode));
        NotifyTimelineTelemetryChanged();
        NotifyTimelineVisualChanged();
    }

    [RelayCommand]
    public void SplitAtPlayhead()
    {
        if (!CanSplitAtPlayhead)
            return;

        StopPlaybackRequested?.Invoke();
        var res = TimelineProjection.SplitAt(
            EffectiveVideoClips,
            EffectiveAudioClips,
            _playheadEffectiveUs,
            IsAudioLinked,
            _selectedAudioClipId);

        if (!res.Changed)
            return;

        CommitTimelineClipEdit(res);
    }

    [RelayCommand]
    public void TrimClipStartToPlayhead()
    {
        if (!CanTrimClipStartToPlayhead)
            return;

        StopPlaybackRequested?.Invoke();
        var res = TimelineProjection.TrimClipToPlayhead(
            EffectiveVideoClips,
            EffectiveAudioClips,
            _playheadEffectiveUs,
            trimStartToPlayhead: true,
            IsAudioLinked,
            _selectedAudioClipId);

        if (res.Changed)
            CommitTimelineClipEdit(res);
    }

    [RelayCommand]
    public void TrimClipEndToPlayhead()
    {
        if (!CanTrimClipEndToPlayhead)
            return;

        StopPlaybackRequested?.Invoke();
        var res = TimelineProjection.TrimClipToPlayhead(
            EffectiveVideoClips,
            EffectiveAudioClips,
            _playheadEffectiveUs,
            trimStartToPlayhead: false,
            IsAudioLinked,
            _selectedAudioClipId);

        if (res.Changed)
            CommitTimelineClipEdit(res);
    }

    [RelayCommand]
    public void DeleteSelectedClip()
    {
        if (!CanDeleteSelectedClip)
            return;

        StopPlaybackRequested?.Invoke();
        var videos = EffectiveVideoClips;
        var audios = EffectiveAudioClips;

        // 多选视频段 -> 批量波纹删除
        if (_selectedVideoClipIds.Count > 1)
        {
            var multiVRes = TimelineProjection.RippleDeleteVideoClips(videos, audios, _selectedVideoClipIds, IsAudioLinked);
            if (multiVRes.Changed)
                CommitTimelineClipEdit(multiVRes);
            return;
        }

        // 多选纯音频段 -> 批量波纹删除音频段
        if (_selectedVideoClipIds.Count == 0 && _selectedAudioClipIds.Count > 1)
        {
            var multiARes = TimelineProjection.RippleDeleteAudioClips(videos, audios, _selectedAudioClipIds);
            if (multiARes.Changed)
                CommitTimelineClipEdit(multiARes);
            return;
        }

        // 单独选中音频段 -> 波纹删除音频段
        if (_selectedAudioClipId.HasValue && !_selectedVideoClipId.HasValue)
        {
            var aRes = TimelineProjection.RippleDeleteAudioClip(videos, audios, _selectedAudioClipId.Value);
            if (aRes.Changed)
                CommitTimelineClipEdit(aRes);
            return;
        }

        // 选中视频段，或未显式选中时删除播放头所在视频段
        Guid? targetVideoId = _selectedVideoClipId;
        if (!targetVideoId.HasValue)
        {
            var mapped = CurrentTimelineProjection.MapTimelineToSource(
                _playheadEffectiveUs, GetCachedTimelineFrameStartUs(), TotalDurationUs);
            targetVideoId = mapped?.Clip.ClipId;
        }

        if (!targetVideoId.HasValue)
            return;

        var vRes = TimelineProjection.RippleDeleteVideoClip(videos, audios, targetVideoId.Value, IsAudioLinked);
        if (vRes.Changed)
            CommitTimelineClipEdit(vRes);
    }

    [RelayCommand]
    public void ToggleMuteSelectedAudioClip()
    {
        if (IsFrameGridMode || !CanToggleMuteSelectedAudioClip) return;
        var target = ResolveTargetAudioClip();
        var audios = EffectiveAudioClips;
        var selectedOwners = new HashSet<Guid>(_selectedVideoClipIds);
        if (target?.LinkedVideoClipId is Guid owner) selectedOwners.Add(owner);
        var owners = selectedOwners.SelectMany(id => TimelineProjection.GetLogicalClipMembers(EffectiveVideoClips, id))
            .Select(clip => clip.ClipId).ToHashSet();
        var targets = audios.Where(clip => !clip.IsSilenceSpacer &&
            (_selectedAudioClipIds.Contains(clip.ClipId) || clip.ClipId == target?.ClipId ||
             (clip.LinkedVideoClipId is Guid id && owners.Contains(id)))).ToHashSet();
        if (targets.Count == 0) return;
        bool mute = targets.Any(clip => !clip.IsMuted);
        var next = audios.Select(clip => targets.Contains(clip) ? clip with { IsMuted = mute } : clip).ToImmutableList();

        StopPlaybackRequested?.Invoke();
        CommitTimelineClipEdit(new TimelineEditResult(
            EffectiveVideoClips, next, _selectedVideoClipId, target?.ClipId, _playheadEffectiveUs, Changed: true));
    }

    [RelayCommand]
    public void InsertFreezeFrameClipAtPlayhead()
    {
        if (!HasDocument || !HasEffectiveMotionVideo || TimelineFrames.Count == 0)
            return;

        StopPlaybackRequested?.Invoke();
        int frameIdx = Math.Clamp(_playheadFrameIndex >= 0 ? _playheadFrameIndex : 0, 0, TimelineFrames.Count - 1);
        var active = CurrentTimelineProjection.VideoClips.FirstOrDefault(c => c.TimelineEndUs > _playheadEffectiveUs);
        var freezeClip = active.Clip?.DisplayImagePath is { } image
            ? TimelineVideoClip.CreateExternalImage(image, 500_000L)
            : TimelineVideoClip.CreateFreezeFrame(frameIdx, durationUs: 500_000L);
        var res = TimelineProjection.InsertStaticClipAt(
            EffectiveVideoClips,
            EffectiveAudioClips,
            _playheadEffectiveUs,
            freezeClip,
            IsAudioLinked);

        if (res.Changed)
            CommitTimelineClipEdit(res);
    }

    [RelayCommand]
    public async Task InsertExternalImageClipAtPlayheadAsync()
    {
        if (!HasDocument || !HasEffectiveMotionVideo)
            return;

        StopPlaybackRequested?.Invoke();
        string? picked = await FilePickerService.Instance.PickFileAsync(
            LocalizationService.Instance.IsChineseUi ? "选择要插入的图片" : "Select Image to Insert",
            [new FilePickerFileType("Images") { Patterns = ["*.jpg", "*.jpeg", "*.png", "*.bmp", "*.webp", "*.heic"] }]);
        if (string.IsNullOrWhiteSpace(picked) || !File.Exists(picked))
            return;

        var imgClip = TimelineVideoClip.CreateExternalImage(picked, durationUs: 500_000L);
        var res = TimelineProjection.InsertStaticClipAt(
            EffectiveVideoClips,
            EffectiveAudioClips,
            _playheadEffectiveUs,
            imgClip,
            IsAudioLinked);

        if (res.Changed)
            CommitTimelineClipEdit(res);
    }

    [RelayCommand]
    public async Task InsertExternalVideoClipAtPlayheadAsync()
    {
        if (!HasDocument || !HasEffectiveMotionVideo)
            return;

        StopPlaybackRequested?.Invoke();
        string? picked = await FilePickerService.Instance.PickFileAsync(
            LocalizationService.Instance.IsChineseUi ? "选择要拼接的外部视频" : "Select Video to Splice",
            [new FilePickerFileType("Videos") { Patterns = ["*.mp4", "*.mov", "*.m4v"] }]);
        if (string.IsNullOrWhiteSpace(picked) || !File.Exists(picked))
            return;

        await InsertVideoAtAsync(picked, _playheadEffectiveUs);
    }

    public async Task InsertVideoAtAsync(string picked, long atUs)
    {
        if (IsExportInProgress || !HasEffectiveMotionVideo) return;
        StopPlaybackRequested?.Invoke();
        var document = CurrentDocument;
        var before = CurrentDraft;
        var index = await Task.Run(() => NativeVideoFrameExtractor.TryProbeFrameTimestamps(picked));
        long durUs = index is { DurationUs: > 0 } ? index.DurationUs : 0L;
        bool extHasAudio = index?.HasAudio == true;
        if (index is not { DurationUs: > 0 })
        {
            try
            {
                var facts = await NativeMediaService.ProbeVideoAsync(picked);
                if (facts.DurationSeconds > 0.05)
                    durUs = (long)Math.Round(facts.DurationSeconds * 1_000_000.0);
                extHasAudio = facts.HasAudio;
            }
            catch { }
        }

        if (!ReferenceEquals(document, CurrentDocument) || !ReferenceEquals(before, CurrentDraft)) return;
        if (durUs <= 0)
        {
            ((IEditExportProgressNotifier)this).NotifyGuardError(LocalizationService.Instance.IsChineseUi ? "无法读取这段视频" : "Cannot read the video");
            return;
        }
        var extClip = TimelineVideoClip.CreateExternalVideo(picked, durUs) with
        {
            ExternalFrameStartUs = index is { } probe && probe.FramePtsUs.Length >= probe.TotalFrames
                ? probe.FramePtsUs.ToImmutableArray()
                : ImmutableArray<long>.Empty
        };
        var res = TimelineProjection.InsertExternalVideoClipAt(
            EffectiveVideoClips,
            EffectiveAudioClips,
            Math.Clamp(atUs, 0L, EffectiveTimelineDurationUs),
            extClip,
            extHasAudio,
            IsAudioLinked);

        if (res.Changed)
            CommitTimelineClipEdit(res);
    }

    /// <summary>
    /// 同步检查当前剪辑状态是否已有可直接用于零切换拖拽/播放的预览代理文件。
    /// </summary>
    public bool TryGetCachedCompositeProxyPath(out string? proxyPath)
    {
        if (IsLiveTrimPreviewActive)
        {
            proxyPath = null;
            return false;
        }
        string? src = ActivePlayableVideoPath ?? CurrentDraft.ExternalVideoSource;
        if (!string.IsNullOrWhiteSpace(src) &&
            TimelinePreviewProxyService.NeedsProxy(CurrentDraft, CurrentDocument) &&
            _previewProxyService.TryGetCachedProxy(src, CurrentDraft, out string? cached) &&
            !string.IsNullOrWhiteSpace(cached))
        {
            proxyPath = cached;
            return true;
        }
        proxyPath = null;
        return false;
    }

    /// <summary>
    /// 获取供播放器直接流畅播放的视频路径：未修改时返回原视频；已分割/换序/插图/拼外部视频时返回后台智能预览代理。
    /// </summary>
    public async Task<(string? VideoPath, bool IsCompositeProxy)> GetEffectivePlayableVideoForPreviewAsync(CancellationToken ct = default)
    {
        EnsurePreviewProxyHooked();
        string? sourcePath = CurrentDraft.ReplacedVideoPath ?? ActivePlayableVideoPath ?? await GetPlayableMotionVideoAsync(ct: ct) ?? CurrentDraft.ExternalVideoSource;
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            return (null, false);

        if (!TimelinePreviewProxyService.NeedsProxy(CurrentDraft, CurrentDocument))
            return (sourcePath, false);

        string? proxy = await _previewProxyService.GetOrBuildProxyAsync(sourcePath, CurrentDraft, CurrentDocument, ct);
        if (!string.IsNullOrWhiteSpace(proxy) && File.Exists(proxy))
            return (proxy, true);

        return (sourcePath, false);
    }

    [RelayCommand]
    public void RippleDeleteCurrentFrame()
    {
        if (!HasDocument || !HasEffectiveMotionVideo || TimelineFrames.Count == 0)
            return;

        StopPlaybackRequested?.Invoke();
        var res = TimelineProjection.RippleDeleteSingleFrameAt(
            EffectiveVideoClips,
            EffectiveAudioClips,
            _playheadEffectiveUs,
            GetCachedTimelineFrameStartUs(),
            TotalDurationUs,
            IsAudioLinked);

        if (res.Changed)
            CommitTimelineClipEdit(res);
    }

    [RelayCommand]
    public Task ReplaceSelectedFrameWithImageAsync() => ReplaceFrameSliceWithImageAsync(sliceIndex: null, imagePath: null);

    public async Task ReplaceFrameSliceWithImageAsync(int? sliceIndex, string? imagePath)
    {
        if (!HasDocument || !HasEffectiveMotionVideo || TimelineFrames.Count == 0 || IsExportInProgress)
            return;

        var slices = GetCurrentEffectiveSlices();
        if (slices.Count == 0)
            return;

        int resolvedSlice = sliceIndex ?? (_primarySelectedSliceIndex >= 0 && _primarySelectedSliceIndex < slices.Count
            ? _primarySelectedSliceIndex
            : FindCurrentEffectiveSliceIndex(slices));
        if (resolvedSlice < 0 || resolvedSlice >= slices.Count)
            resolvedSlice = 0;

        var document = CurrentDocument;
        var originalVideos = EffectiveVideoClips;
        var sourceTimestamps = GetCachedTimelineFrameStartUs();
        bool inFrameMode = IsFrameGridMode;
        var selected = inFrameMode && !sliceIndex.HasValue && HasMultiFrameSliceSelection
            ? _selectedFrameSliceIndices.Order().ToArray()
            : [resolvedSlice];

        string? picked = imagePath;
        if (string.IsNullOrWhiteSpace(picked))
        {
            StopPlaybackRequested?.Invoke();
            picked = await FilePickerService.Instance.PickFileAsync(
                LocalizationService.Instance.IsChineseUi ? "选择图片替换当前帧画面" : "Select Image to Replace Frame",
                [new FilePickerFileType("Images") { Patterns = ["*.jpg", "*.jpeg", "*.png", "*.bmp", "*.webp", "*.heic", "*.heif"] }]);
        }

        if (string.IsNullOrWhiteSpace(picked) || !await ValidateIncomingImagesAsync([picked]))
            return;
        if (!IsFrameArtTargetCurrent(document, originalVideos, sourceTimestamps, inFrameMode))
            return;
        if (!File.Exists(picked))
        {
            ShowFrameImageUnavailable(picked);
            return;
        }

        if (inFrameMode)
        {
            var video = EffectiveVideoClips;
            var audio = EffectiveAudioClips;
            Guid? selectedClipId = null;
            foreach (int index in selected)
            {
                var slice = slices[index];
                var result = TimelineProjection.IsolateFrame(video, audio, slice.TimelineStartUs, slice.TimelineEndUs, IsAudioLinked);
                int clipIndex = result.VideoClips.FindIndex(clip => clip.ClipId == result.NextSelectedVideoClipId);
                if (clipIndex < 0) continue;
                var clip = result.VideoClips[clipIndex];
                video = result.VideoClips.SetItem(clipIndex, clip with { FrameImagePath = picked });
                audio = result.AudioClips;
                selectedClipId ??= clip.ClipId;
            }
            if (selectedClipId.HasValue)
                CommitFrameEdit(new(video, audio, selectedClipId, null, slices[resolvedSlice].TimelineStartUs, Changed: true));
            return;
        }

        int frameIndex = slices[resolvedSlice].SourceFrameIndex;
        if (frameIndex >= 0 && frameIndex < TimelineFrames.Count)
        {
            _historyStack.Commit(CurrentDraft.WithExternallyEditedFrame(frameIndex, picked));
            if (PlayheadTimelineFrame?.FrameIndex == frameIndex)
                EmitCanvasPreviewForFrame(TimelineFrames[frameIndex]);
            NotifyTimelineVisualChanged();
        }
    }

    public void MoveFrameSlice(int from, int boundary)
    {
        var slices = GetCurrentEffectiveSlices();
        if (!IsFrameGridMode || IsExportInProgress || from < 0 || from >= slices.Count || boundary < 0 || boundary > slices.Count)
            return;
        var frame = slices[from];
        long destination = boundary == slices.Count ? slices[^1].TimelineEndUs : slices[boundary].TimelineStartUs;
        CommitFrameEdit(TimelineProjection.MoveFrame(EffectiveVideoClips, EffectiveAudioClips,
            frame.TimelineStartUs, frame.TimelineEndUs, destination, IsAudioLinked));
    }

    public bool CanSwapSelectedFrames => IsFrameGridMode && !IsExportInProgress && _selectedFrameSliceIndices.Count == 2;

    [RelayCommand]
    public void SwapSelectedFrames()
    {
        if (!CanSwapSelectedFrames) return;
        var slices = GetCurrentEffectiveSlices();
        int[] selected = _selectedFrameSliceIndices.Order().ToArray();
        if (selected[^1] >= slices.Count) return;
        var first = slices[selected[0]];
        var second = slices[selected[1]];
        CommitFrameEdit(TimelineProjection.MoveFrame(EffectiveVideoClips, EffectiveAudioClips,
            first.TimelineStartUs, first.TimelineEndUs, second.TimelineStartUs, IsAudioLinked, second.TimelineEndUs));
    }

    private bool CommitFrameEdit(TimelineEditResult result)
    {
        if (!result.Changed) return false;
        StopPlaybackRequested?.Invoke();
        if (!CommitTimelineClipEdit(result)) return false;
        ClearClipSelection();
        EnsurePlayheadSliceSelected();
        NotifyClipBindingsChanged();
        NotifyTimelineVisualChanged();
        RequestScrollToPlayhead?.Invoke();
        return true;
    }

    [RelayCommand]
    public void DeleteSelectedFrameSlices()
    {
        if (!CanDeleteSelectedFrameSlices)
            return;

        var slices = GetCurrentEffectiveSlices();
        if (slices.Count == 0)
            return;

        StopPlaybackRequested?.Invoke();
        var spans = new List<(long StartUs, long EndUs)>();
        if (_selectedFrameSliceIndices.Count > 0)
        {
            foreach (int idx in _selectedFrameSliceIndices)
            {
                if (idx >= 0 && idx < slices.Count)
                    spans.Add((slices[idx].TimelineStartUs, slices[idx].TimelineEndUs));
            }
        }

        if (spans.Count == 0)
        {
            int cur = Math.Clamp(FindCurrentEffectiveSliceIndex(slices), 0, slices.Count - 1);
            spans.Add((slices[cur].TimelineStartUs, slices[cur].TimelineEndUs));
        }

        var res = TimelineProjection.RippleDeleteFrameSpans(
            EffectiveVideoClips,
            EffectiveAudioClips,
            spans,
            IsAudioLinked);

        if (res.Changed)
        {
            CommitTimelineClipEdit(res);
            if (IsFrameGridMode)
            {
                EnsurePlayheadSliceSelected();
                NotifyClipBindingsChanged();
                NotifyTimelineVisualChanged();
            }
        }
    }

    public string TimelineToolbarSelectionText
    {
        get
        {
            bool isZh = LocalizationService.Instance.IsChineseUi;
            if (HasMultiFrameSliceSelection)
                return isZh ? $"已选 {_selectedFrameSliceIndices.Count} 帧" : $"{_selectedFrameSliceIndices.Count} selected";
            if (!IsFrameGridMode && HasTimelineSelectionPill)
                return TimelineSelectionPillPrefixText + " " + TimelineSelectionPillMetricsText;
            var slices = GetCurrentEffectiveSlices();
            string current = IsFrameGridMode && _primarySelectedSliceIndex >= 0 && _primarySelectedSliceIndex < slices.Count
                ? (_primarySelectedSliceIndex + 1).ToString(CultureInfo.InvariantCulture)
                : TimelineFrameReadoutCurrentText;
            return isZh ? $"第 {current} {TimelineFrameReadoutTotalText} 帧" : $"Frame {current} {TimelineFrameReadoutTotalText}";
        }
    }

    public string OrderedFrameInsertLabel => LocalizationService.Instance.IsChineseUi
        ? "批量插入并排序…" : "Insert and reorder images…";

    public string AppendFrameInsertLabel => LocalizationService.Instance.IsChineseUi
        ? "追加图片到末尾…" : "Append images…";

    public string DuplicateFrameLabel => LocalizationService.Instance.IsChineseUi ? "复制此帧" : "Duplicate frame";

    private static readonly StringComparer FrameNameComparer = StringComparer.Create(
        CultureInfo.InvariantCulture, CompareOptions.NumericOrdering | CompareOptions.IgnoreCase);

    [RelayCommand]
    private Task InsertExternalImageAfterSelectedFrameAsync() => PickImagesForInsertionAsync();

    [RelayCommand]
    private Task InsertOrderedImagesAfterSelectedFrameAsync() => PickImagesForInsertionAsync(editOrder: true);

    [RelayCommand]
    private Task AppendImageFramesAsync() => PickImagesForInsertionAsync(append: true);

    private Task PickImagesForInsertionAsync(bool append = false, bool editOrder = false) =>
        InsertPickedImagesAsync(
            () => FilePickerService.Instance.PickFilesAsync(
                LocalizationService.Instance.IsChineseUi ? "选择要插入的图片" : "Choose images to insert",
                [new FilePickerFileType("Images") { Patterns = ["*.jpg", "*.jpeg", "*.png", "*.bmp", "*.webp", "*.heic", "*.heif"] }]),
            append, editOrder ? FrameInsertionOrderDialog.ShowAsync : null);

    internal async Task InsertPickedImagesAsync(Func<Task<IReadOnlyList<string>>> pickFiles, bool append,
        Func<string[], Task<string[]?>>? editOrder = null)
    {
        var slices = GetCurrentEffectiveSlices();
        if (!IsFrameGridMode || slices.Count == 0 || IsExportInProgress) return;
        var document = CurrentDocument;
        var originalVideos = EffectiveVideoClips;
        var sourceTimestamps = GetCachedTimelineFrameStartUs();
        int current = _primarySelectedSliceIndex >= 0 && _primarySelectedSliceIndex < slices.Count
            ? _primarySelectedSliceIndex : FindCurrentEffectiveSliceIndex(slices);
        var paths = await pickFiles();
        if (paths.Count == 0 || !IsFrameArtTargetCurrent(document, originalVideos, sourceTimestamps, inFrameMode: true))
            return;

        var ordered = SortFrameImagePaths(paths);
        if (editOrder != null && ordered.Length > 1)
        {
            string[]? confirmed = await editOrder(ordered);
            if (confirmed == null) return;
            ordered = confirmed;
        }
        if (IsFrameArtTargetCurrent(document, originalVideos, sourceTimestamps, inFrameMode: true))
            InsertImagesAtFrameBoundary(ordered, append ? slices.Count : current + 1, preserveOrder: true);
    }

    private bool IsFrameArtTargetCurrent(EditDocument? document, ImmutableList<TimelineVideoClip> videos,
        long[] sourceTimestamps, bool inFrameMode)
    {
        if (!IsExportInProgress && IsFrameGridMode == inFrameMode &&
            ReferenceEquals(document, CurrentDocument) && ReferenceEquals(videos, EffectiveVideoClips) &&
            ReferenceEquals(sourceTimestamps, GetCachedTimelineFrameStartUs()))
            return true;

        bool isZh = LocalizationService.Instance.IsChineseUi;
        NotificationService.Instance.ShowInAppBanner(
            isZh ? "时间轴已变化" : "Timeline changed",
            isZh ? "请重新选择插入位置或要替换的帧。" : "Select the insertion point or frame again.",
            InAppBannerSeverity.Warning);
        return false;
    }

    private static void ShowFrameImageUnavailable(string path)
    {
        bool isZh = LocalizationService.Instance.IsChineseUi;
        NotificationService.Instance.ShowInAppBanner(
            isZh ? "无法读取图片" : "Image unavailable",
            isZh ? $"无法读取 {Path.GetFileName(path)}，请检查文件或重新选择。" : $"Could not find {Path.GetFileName(path)}.",
            InAppBannerSeverity.Warning);
    }

    private static string[] SortFrameImagePaths(IEnumerable<string> paths) =>
        paths.OrderBy(path => Path.GetFileName(path), FrameNameComparer)
            .ThenBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();

    public void InsertImagesAtTime(IReadOnlyList<string> paths, long time)
    {
        var slices = GetCurrentEffectiveSlices();
        int boundary = 0;
        while (boundary < slices.Count && slices[boundary].TimelineStartUs < time) boundary++;
        InsertImagesAtFrameBoundary(paths, boundary);
    }

    internal void InsertImagesAtFrameBoundary(IReadOnlyList<string> paths, int boundary, bool preserveOrder = false)
    {
        var slices = GetCurrentEffectiveSlices();
        if (IsExportInProgress || slices.Count == 0 || paths.Count == 0 ||
            boundary < 0 || boundary > slices.Count) return;

        string? missing = paths.FirstOrDefault(path => !File.Exists(path));
        if (missing != null)
        {
            ShowFrameImageUnavailable(missing);
            return;
        }

        long time = boundary == slices.Count ? slices[^1].TimelineEndUs : slices[boundary].TimelineStartUs;
        var neighbor = EffectiveVideoClips[slices[Math.Max(0, boundary - 1)].ClipIndex];
        long duration = neighbor.IsStatic ? neighbor.DurationUs
            : Math.Max(20_000L, (long)Math.Round(1_000_000.0 / EffectiveTimelineFps));
        var ordered = preserveOrder ? paths : SortFrameImagePaths(paths);
        var images = ordered.Select(path => TimelineVideoClip.CreateExternalImage(path) with { SourceEndUs = duration }).ToArray();
        var result = TimelineProjection.InsertFrameClips(EffectiveVideoClips, EffectiveAudioClips, time, images, IsAudioLinked);
        if (!CommitFrameEdit(result)) return;
        if (images.Length > 1 && IsFrameGridMode)
        {
            var updated = GetCurrentEffectiveSlices();
            var ids = images.Select(image => image.ClipId).ToHashSet();
            var projection = CurrentTimelineProjection;
            _selectedFrameSliceIndices.Clear();
            for (int i = boundary; i < updated.Count && _selectedFrameSliceIndices.Count < images.Length; i++)
            {
                if (ids.Contains(projection.VideoClips[updated[i].ClipIndex].Clip.ClipId))
                    _selectedFrameSliceIndices.Add(i);
            }
            if (_selectedFrameSliceIndices.Count > 0)
            {
                _primarySelectedSliceIndex = _selectedFrameSliceIndices.Min();
                _anchorSelectedSliceIndex = _primarySelectedSliceIndex;
            }
            NotifyClipBindingsChanged();
            NotifyTimelineVisualChanged();
        }
    }

    [RelayCommand]
    public void DuplicateSelectedFrame()
    {
        var slices = GetCurrentEffectiveSlices();
        int selected = _primarySelectedSliceIndex;
        if (!IsFrameGridMode || IsExportInProgress || selected < 0 || selected >= slices.Count)
            return;
        var slice = slices[selected];
        var projected = CurrentTimelineProjection.VideoClips[slice.ClipIndex];
        var clip = projected.Clip;
        long duration = slice.TimelineEndUs - slice.TimelineStartUs;
        long sourceStart = clip.IsStatic ? 0 : clip.SourceStartUs + slice.TimelineStartUs - projected.TimelineStartUs;
        var duplicate = clip with
        {
            ClipId = Guid.NewGuid(),
            SourceStartUs = sourceStart,
            SourceEndUs = sourceStart + duration
        };
        CommitFrameEdit(TimelineProjection.InsertFrameClip(EffectiveVideoClips, EffectiveAudioClips,
            slice.TimelineEndUs, duplicate, IsAudioLinked));
    }

    [RelayCommand]
    public void InsertFreezeFrameAfterSelectedFrame()
    {
        if (!HasDocument || !HasEffectiveMotionVideo || TimelineFrames.Count == 0)
            return;

        StopPlaybackRequested?.Invoke();
        var slices = GetCurrentEffectiveSlices();
        long insertAtUs = _playheadEffectiveUs;
        int freezeSourceIdx = Math.Clamp(_playheadFrameIndex >= 0 ? _playheadFrameIndex : 0, 0, TimelineFrames.Count - 1);

        if (slices.Count > 0)
        {
            int cur = _primarySelectedSliceIndex >= 0 && _primarySelectedSliceIndex < slices.Count
                ? _primarySelectedSliceIndex
                : Math.Clamp(FindCurrentEffectiveSliceIndex(slices), 0, slices.Count - 1);
            insertAtUs = slices[cur].TimelineEndUs;
            if (slices[cur].SourceFrameIndex >= 0 && slices[cur].SourceFrameIndex < TimelineFrames.Count)
                freezeSourceIdx = slices[cur].SourceFrameIndex;
        }

        var active = CurrentTimelineProjection.VideoClips.FirstOrDefault(c => c.TimelineEndUs >= insertAtUs);
        var freezeClip = active.Clip?.DisplayImagePath is { } image
            ? TimelineVideoClip.CreateExternalImage(image, 500_000L)
            : TimelineVideoClip.CreateFreezeFrame(freezeSourceIdx, durationUs: 500_000L);
        var res = TimelineProjection.InsertStaticClipAt(
            EffectiveVideoClips,
            EffectiveAudioClips,
            insertAtUs,
            freezeClip,
            IsAudioLinked);

        if (res.Changed)
        {
            CommitTimelineClipEdit(res);
            if (IsFrameGridMode)
                EnsurePlayheadSliceSelected();
        }
    }

    [RelayCommand]
    public void FrameGridJumpToCover()
    {
        if (!HasDocument || !HasEffectiveMotionVideo || TimelineFrames.Count == 0)
            return;

        StopPlaybackRequested?.Invoke();
        GoToKeyPhoto();
        if (IsFrameGridMode)
        {
            EnsurePlayheadSliceSelected();
            NotifyClipBindingsChanged();
            NotifyTimelineVisualChanged();
        }
        RequestScrollToPlayhead?.Invoke();
    }

    [RelayCommand]
    public async Task ResetAllTimelineClipsAsync()
    {
        if (!HasDocument || !HasEffectiveMotionVideo)
            return;

        var draft = CurrentDraft;
        bool isZh = LocalizationService.Instance.IsChineseUi;
        bool confirmed = await DialogService.Instance.ShowConfirmAsync(
            isZh ? "重置时间轴上的全部编辑？" : "Reset all timeline edits?",
            isZh ? "这会还原片段剪辑、逐帧修改和音频编辑。重置后可以撤销。"
                : "This restores the original clips, frames, and audio. You can undo the reset.");
        if (!confirmed || !ReferenceEquals(draft, CurrentDraft)) return;

        StopPlaybackRequested?.Invoke();
        _selectedVideoClipId = null;
        _selectedAudioClipId = null;
        _historyStack.Commit(CurrentDraft.WithResetTimelineClips()
            .WithTrimRange(null, null).WithClearAllFrameEdits().WithClearMutedAudioRanges().WithAudio(100, false));
        SeekEffectiveTimelineUs(0L, emitPreview: true);
    }

    public void BeginClipEdgeTrim()
    {
        StopPlaybackRequested?.Invoke();
        _trimBaselineVideos = EffectiveVideoClips;
        _trimBaselineAudios = EffectiveAudioClips;
        _liveTrimPreviewVideos = _trimBaselineVideos;
        _liveTrimPreviewAudios = _trimBaselineAudios;
        _liveEdgeTrimState = null;
    }

    public void PreviewVideoClipEdgeTrim(Guid clipId, bool isStartEdge, long deltaUs)
    {
        if (_trimBaselineVideos == null || _trimBaselineAudios == null)
            return;

        var res = TimelineProjection.TrimVideoClipEdge(
            _trimBaselineVideos,
            _trimBaselineAudios,
            clipId,
            isStartEdge,
            deltaUs,
            IsAudioLinked);

        _liveTrimPreviewVideos = res.VideoClips;
        _liveTrimPreviewAudios = res.AudioClips;
        EnsureProjectionUpToDate();

        var group = TimelineProjection.GetLogicalClipMembers(_trimBaselineVideos, clipId);
        var basePc = CurrentTimelineProjection.FindVideoClip(clipId);
        if (group.Count > 0 && basePc.HasValue)
        {
            var revisedGroup = res.VideoClips.Where(item => item.LogicalClipId == group[0].LogicalClipId).ToArray();
            var nextClip = isStartEdge ? revisedGroup.FirstOrDefault() : revisedGroup.LastOrDefault();
            if (nextClip is not null)
            {
                long lengthChange = revisedGroup.Sum(item => item.DurationUs) - group.Sum(item => item.DurationUs);
                long appliedDeltaUs = isStartEdge ? -lengthChange : lengthChange;
                long previewEdgeTimelineUs = isStartEdge
                    ? basePc.Value.TimelineStartUs + appliedDeltaUs
                    : basePc.Value.TimelineEndUs + appliedDeltaUs;
                long previewSourceUs = isStartEdge ? nextClip.SourceStartUs : Math.Max(nextClip.SourceStartUs, nextClip.SourceEndUs - 1);
                var linkedAudioId = _trimBaselineAudios.FirstOrDefault(a => a.LinkedVideoClipId == clipId)?.ClipId;
                _liveEdgeTrimState = new LiveEdgeTrimState(
                    clipId, linkedAudioId, IsAudioPrimary: false, isStartEdge,
                    appliedDeltaUs, basePc.Value.TimelineEndUs, previewEdgeTimelineUs, previewSourceUs);
                EmitEdgeTrimMonitorPreview(nextClip, previewSourceUs);
            }
        }

        NotifyTimelineTelemetryChanged();
        NotifyTimelineVisualChanged();
    }

    public void PreviewAudioClipEdgeTrim(Guid audioClipId, bool isStartEdge, long deltaUs)
    {
        if (_trimBaselineVideos == null || _trimBaselineAudios == null)
            return;

        var origAudio = _trimBaselineAudios.FirstOrDefault(a => a.ClipId == audioClipId);
        Guid? linkedVideoId = origAudio?.LinkedVideoClipId is Guid lid && _trimBaselineVideos.Any(v => v.ClipId == lid)
            ? lid
            : null;

        var res = TimelineProjection.TrimAudioClipEdge(
            _trimBaselineVideos,
            _trimBaselineAudios,
            audioClipId,
            isStartEdge,
            deltaUs);

        _liveTrimPreviewVideos = res.VideoClips;
        _liveTrimPreviewAudios = res.AudioClips;
        EnsureProjectionUpToDate();

        var nextAudio = res.AudioClips.FirstOrDefault(a => a.ClipId == audioClipId);
        var basePa = CurrentTimelineProjection.FindAudioClip(audioClipId);
        if (origAudio != null && nextAudio != null && basePa.HasValue)
        {
            long appliedDeltaUs = origAudio.IsSilenceSpacer
                ? (isStartEdge ? (origAudio.DurationUs - nextAudio.DurationUs) : (nextAudio.DurationUs - origAudio.DurationUs))
                : (isStartEdge ? (nextAudio.SourceStartUs - origAudio.SourceStartUs) : (nextAudio.SourceEndUs - origAudio.SourceEndUs));
            long previewEdgeTimelineUs = isStartEdge
                ? basePa.Value.TimelineStartUs + appliedDeltaUs
                : basePa.Value.TimelineEndUs + appliedDeltaUs;
            long previewSourceUs = isStartEdge
                ? nextAudio.SourceStartUs
                : Math.Max(nextAudio.SourceStartUs, nextAudio.SourceEndUs - 1L);

            _liveEdgeTrimState = new LiveEdgeTrimState(
                audioClipId, linkedVideoId, IsAudioPrimary: true, isStartEdge,
                appliedDeltaUs, basePa.Value.TimelineEndUs, previewEdgeTimelineUs, previewSourceUs);

            if (linkedVideoId.HasValue)
            {
                var nextV = res.VideoClips.FirstOrDefault(v => v.ClipId == linkedVideoId.Value);
                if (nextV != null)
                {
                    long vSrcUs = isStartEdge ? nextV.SourceStartUs : Math.Max(nextV.SourceStartUs, nextV.SourceEndUs - 1L);
                    EmitEdgeTrimMonitorPreview(nextV, vSrcUs);
                }
            }
        }

        NotifyTimelineTelemetryChanged();
        NotifyTimelineVisualChanged();
    }

    private void EmitEdgeTrimMonitorPreview(TimelineVideoClip clip, long sourceUs)
    {
        if (clip.DisplayImagePath is { Length: > 0 } imagePath)
        {
            RequestCanvasPreview(new CanvasPreviewRequest(CanvasPreviewKind.StaticImagePath, imagePath, ResetTransform: false));
            return;
        }
        if (clip.Kind == TimelineClipKind.ExternalVideo &&
            !string.IsNullOrWhiteSpace(clip.AssetPath) && File.Exists(clip.AssetPath))
        {
            RequestCanvasPreview(new CanvasPreviewRequest(
                CanvasPreviewKind.ExternalVideoFrame, clip.AssetPath, FrameIndex: -1, ResetTransform: false, TimestampUs: sourceUs));
            return;
        }
        if (clip.Kind == TimelineClipKind.FreezeFrame && clip.FreezeSourceFrameIndex >= 0 && clip.FreezeSourceFrameIndex < TimelineFrames.Count)
        {
            EmitCanvasPreviewForFrame(TimelineFrames[clip.FreezeSourceFrameIndex]);
            return;
        }
        long[] pts = GetCachedTimelineFrameStartUs();
        if (pts.Length > 0 && TimelineFrames.Count > 0)
        {
            int idx = EditTimelineMetrics.FindNearestFrameIndex(pts, sourceUs);
            if (idx >= 0 && idx < TimelineFrames.Count)
                EmitCanvasPreviewForFrame(TimelineFrames[idx]);
        }
    }

    public void CommitClipEdgeTrim()
    {
        var finalV = _liveTrimPreviewVideos;
        var finalA = _liveTrimPreviewAudios;
        var baseV = _trimBaselineVideos;
        var baseA = _trimBaselineAudios;
        _liveTrimPreviewVideos = null;
        _liveTrimPreviewAudios = null;
        _trimBaselineVideos = null;
        _trimBaselineAudios = null;
        _liveEdgeTrimState = null;

        if (finalV == null || finalA == null || baseV == null || baseA == null)
            return;

        if (finalV.SequenceEqual(baseV) && finalA.SequenceEqual(baseA))
        {
            EnsureProjectionUpToDate();
            SeekEffectiveTimelineUs(_playheadEffectiveUs, emitPreview: true);
            NotifyTimelineVisualChanged();
            return;
        }

        var nextProj = TimelineProjection.Build(finalV, finalA);
        long clampedPlayhead = Math.Clamp(_playheadEffectiveUs, 0L, Math.Max(0L, nextProj.EffectiveVideoDurationUs));
        CommitTimelineClipEdit(new TimelineEditResult(
            finalV,
            finalA,
            _selectedVideoClipId,
            _selectedAudioClipId,
            clampedPlayhead,
            Changed: true));
    }

    public void CancelClipEdgeTrim()
    {
        _liveTrimPreviewVideos = null;
        _liveTrimPreviewAudios = null;
        _trimBaselineVideos = null;
        _trimBaselineAudios = null;
        _liveEdgeTrimState = null;
        EnsureProjectionUpToDate();
        SeekEffectiveTimelineUs(_playheadEffectiveUs, emitPreview: true);
        NotifyClipBindingsChanged();
        NotifyTimelineVisualChanged();
    }

    public void CommitReorderVideoClip(Guid clipId, int targetIndex)
    {
        StopPlaybackRequested?.Invoke();
        var res = TimelineProjection.ReorderVideoClip(
            EffectiveVideoClips,
            EffectiveAudioClips,
            clipId,
            targetIndex,
            IsAudioLinked);

        if (res.Changed)
            CommitTimelineClipEdit(res);
    }

    private bool CommitTimelineClipEdit(TimelineEditResult res)
    {
        long[] pts = GetCachedTimelineFrameStartUs();
        var nextProj = TimelineProjection.Build(res.VideoClips, res.AudioClips);
        if (nextProj.HasConflictingAudioPlacement())
        {
            bool isZh = LocalizationService.Instance.IsChineseUi;
            NotificationService.Instance.ShowInAppBanner(
                isZh ? "音频位置冲突" : "Audio position conflict",
                isZh ? "这次剪辑会让绑定音频和另一段音频重叠。请先移动或重新绑定冲突的音频段。"
                    : "This edit would overlap two audio clips. Move or re-link the conflicting clip and try again.",
                InAppBannerSeverity.Warning);
            return false;
        }

        EditDraftState nextDraft = CurrentDraft.WithTimelineClips(res.VideoClips, res.AudioClips);

        // 智能封面保护：若当前封面所在帧被裁掉/删掉，自动迁移至最近存活帧
        int curCoverIdx = CurrentCoverFrameIndex;
        if (res.VideoClips.Count == 0) return false;
        if (CurrentDraft.SelectedCoverClipId is Guid imageId &&
            CurrentTimelineProjection.FindVideoClip(imageId)?.Clip.DisplayImagePath != null)
        {
            var keep = nextProj.FindVideoClip(imageId);
            var next = keep ?? nextProj.VideoClips.FirstOrDefault(c => c.TimelineEndUs > res.NextPlayheadTimelineUs);
            if (next.Clip == null) next = nextProj.VideoClips.LastOrDefault();
            if (next.Clip?.DisplayImagePath != null)
                nextDraft = nextDraft.WithCoverClip(next.Clip.ClipId, next.TimelineStartUs);
            else if (next.Clip is { Kind: TimelineClipKind.VideoSource } &&
                     nextProj.MapTimelineToSource(next.TimelineStartUs, pts, TotalDurationUs) is { SourceFrameIndex: >= 0 } source)
                nextDraft = nextDraft.WithCoverFrame(source.SourceFrameIndex, source.SourceUs, next.Clip.ClipId);
            else nextDraft = nextDraft.WithOriginalCover();
            if (keep == null)
            {
                bool zh = LocalizationService.Instance.IsChineseUi;
                NotificationService.Instance.ShowInAppBanner(zh ? "封面已更新" : "Cover updated",
                    zh ? "原封面已移除，按 Ctrl+Z 可撤销。" : "The cover was removed. Press Ctrl+Z to undo.",
                    InAppBannerSeverity.Informational);
            }
        }
        else if (!IsImageSequenceDocument && curCoverIdx >= 0 && pts.Length > 0 && string.IsNullOrWhiteSpace(CurrentDraft.ReplacedCoverPath))
        {
            var covMap = nextProj.MapSourceFrameToTimeline(curCoverIdx, pts, TotalDurationUs, CurrentDraft.SelectedCoverClipId);
            if (covMap.HasValue)
            {
                nextDraft = nextDraft with { SelectedCoverClipId = covMap.Value.ClipId };
            }
            else
            {
                var fallback = nextProj.FindNearestSurvivingCoverFrame(res.NextPlayheadTimelineUs, pts, TotalDurationUs);
                if (fallback.HasValue)
                {
                    nextDraft = nextDraft.WithCoverFrame(fallback.Value.SourceFrameIndex, fallback.Value.SourceUs, fallback.Value.ClipId);
                    bool isZh = LocalizationService.Instance.IsChineseUi;
                    DiagnosticNoticeTitle = isZh ? "封面已自动更新" : "Cover Auto-Updated";
                    DiagnosticNoticeMessage = isZh
                        ? $"原封面所在片段已移除，封面已自动切换至第 #{fallback.Value.SourceFrameIndex + 1} 帧"
                        : $"Cover clip removed; cover auto-shifted to frame #{fallback.Value.SourceFrameIndex + 1}";
                    DiagnosticSeverity = EditDiagnosticSeverity.Success;
                    IsDiagnosticInfoBarVisible = true;
                }
            }
        }

        _selectedVideoClipId = res.NextSelectedVideoClipId;
        _selectedAudioClipId = res.NextSelectedAudioClipId;
        _selectedVideoClipIds.Clear();
        _selectedAudioClipIds.Clear();
        if (_selectedVideoClipId.HasValue)
        {
            var members = TimelineProjection.GetLogicalClipMembers(res.VideoClips, _selectedVideoClipId.Value);
            _selectedVideoClipId = members.FirstOrDefault()?.ClipId;
            if (_selectedVideoClipId is Guid anchor) _selectedVideoClipIds.Add(anchor);
            var owners = members.Select(clip => clip.ClipId).ToHashSet();
            var linkedA = res.AudioClips.FirstOrDefault(a => !a.IsSilenceSpacer &&
                a.LinkedVideoClipId is Guid id && owners.Contains(id));
            if (_selectedAudioClipId is not Guid selectedAudio || !res.AudioClips.Any(clip => clip.ClipId == selectedAudio))
                _selectedAudioClipId = linkedA?.ClipId;
        }
        if (_selectedAudioClipId.HasValue)
            _selectedAudioClipIds.Add(_selectedAudioClipId.Value);
        MarkPlayheadMovedByUser();
        _historyStack.Commit(nextDraft);
        EnsureProjectionUpToDate();
        _playheadEffectiveFrameEndUs = -1;
        SeekEffectiveTimelineUs(res.NextPlayheadTimelineUs, emitPreview: true);
        return true;
    }

    private TimelineAudioClip? ResolveTargetAudioClip()
    {
        var proj = CurrentTimelineProjection;
        if (_selectedAudioClipId.HasValue)
            return proj.FindAudioClip(_selectedAudioClipId.Value)?.Clip;
        if (_selectedVideoClipId.HasValue)
        {
            var linked = EffectiveAudioClips.FirstOrDefault(a => a.LinkedVideoClipId == _selectedVideoClipId.Value);
            if (linked != null) return linked;
        }
        return proj.FindAudioClipAt(_playheadEffectiveUs)?.Clip;
    }

    /// <summary>
    /// 供画布与 ViewModel 同步封面帧在当前有效时间轴上的位置（支持换序与波纹前移）。
    /// </summary>
    public TimelineCoverMapping? GetEffectiveCoverMapping()
    {
        var proj = CurrentTimelineProjection;
        if (CurrentDraft.SelectedCoverClipId is Guid covClipId &&
            proj.FindVideoClip(covClipId) is { } covClip &&
            covClip.Clip.Kind == TimelineClipKind.ExternalImage)
        {
            return new TimelineCoverMapping(covClip.Clip.ClipId, covClip.Index, -1, covClip.TimelineStartUs, 0L);
        }

        if (IsImageSequenceDocument &&
            string.IsNullOrWhiteSpace(CurrentDraft.ReplacedCoverPath) &&
            proj.VideoClips.Count > 0)
        {
            var first = proj.VideoClips[0];
            return new TimelineCoverMapping(first.Clip.ClipId, first.Index, -1, first.TimelineStartUs, 0L);
        }

        int idx = CurrentCoverFrameIndex;
        if (idx < 0 || TimelineFrames.Count == 0)
            return null;
        return proj.MapSourceFrameToTimeline(
            idx, GetCachedTimelineFrameStartUs(), TotalDurationUs, CurrentDraft.SelectedCoverClipId);
    }

    private string? ResolveSelectedCoverClipImagePath()
    {
        var proj = CurrentTimelineProjection;
        if (CurrentDraft.SelectedCoverClipId is Guid covClipId &&
            proj.FindVideoClip(covClipId) is { } covClip &&
            covClip.Clip.DisplayImagePath is { Length: > 0 } p && File.Exists(p))
        {
            return p;
        }
        if (IsImageSequenceDocument &&
            proj.VideoClips.Count > 0 &&
            proj.VideoClips[0].Clip.DisplayImagePath is { Length: > 0 } firstPath &&
            File.Exists(firstPath))
        {
            return firstPath;
        }
        return null;
    }

    private void LoadTimelineForImageSequence(EditDocument doc)
    {
        ResetTimelineCollections();
        _selectedFrameSliceIndices.Clear();
        _activePlayableVideoPath = null;

        if (doc.SequenceImagePaths.Count == 0)
            return;

        long defaultDurUs = doc.ImageFrameDurationUs;
        var clipsBuilder = ImmutableList.CreateBuilder<TimelineVideoClip>();
        var pts = new long[doc.SequenceImagePaths.Count];

        _suppressTimelineCollectionNotifications = true;
        try
        {
            for (int i = 0; i < doc.SequenceImagePaths.Count; i++)
            {
                string path = doc.SequenceImagePaths[i];
                long startUs = i * defaultDurUs;
                pts[i] = startUs;
                clipsBuilder.Add(TimelineVideoClip.CreateExternalImage(path, defaultDurUs));
                TimelineFrames.Add(new TimelineFrame
                {
                    FrameIndex = i,
                    TimestampUs = startUs,
                    IsStillPhoto = i == 0,
                    IsSourceStillFrame = i == 0
                });
            }
        }
        finally
        {
            _suppressTimelineCollectionNotifications = false;
        }

        long totalUs = defaultDurUs * doc.SequenceImagePaths.Count;
        _defaultVideoClipsCache = clipsBuilder.ToImmutable();
        _defaultAudioClipsCache = ImmutableList<TimelineAudioClip>.Empty;
        _defaultClipsDurationUs = totalUs;
        _defaultClipsHasAudio = false;
        _projectedVideoClips = null;
        _projectedAudioClips = null;

        _cachedFrameStartUs = pts;
        _probedDurationUs = totalUs;
        _probedFps = 1_000_000.0 / defaultDurUs;
        _probedHasAudio = false;
        _cachedHasOriginalPhotoFrame = false;
        _cachedOriginalCoverFrameIndex = -1;
        _cachedCurrentCoverFrameIndex = 0;

        HasTimelineFrames = TimelineFrames.Count > 0;
        TimelineState = HasTimelineFrames ? TimelineState.Ready : TimelineState.NotLoaded;
        IsTimelineLoading = false;
        _hasUserMovedPlayheadSinceOpen = false;
        _playheadEffectiveUs = 0L;
        _playheadEffectiveFrameEndUs = defaultDurUs;

        IsFrameGridMode = true;
        EnsureProjectionUpToDate();
        EnsurePlayheadSliceSelected();
        if (File.Exists(doc.SequenceImagePaths[0]))
            RequestCanvasPreview(new CanvasPreviewRequest(CanvasPreviewKind.StaticImagePath, doc.SequenceImagePaths[0], ResetTransform: true));
        NotifyAllDocumentPropertiesChanged();
        RefreshAllDraftBindings();
        RefreshSlotThumbnails();
        NotifyTimelineVisualChanged();
    }

    // ══════════════════════════════════════════════════════════════
    //  多图序列 / 静态帧时长控制、排序与画面适配
    // ══════════════════════════════════════════════════════════════

    public bool ShowCanvasFitModeOption =>
        HasDocument && (IsImageSequenceDocument || EffectiveVideoClips.Any(c => c.Kind == TimelineClipKind.ExternalImage));

    public int SelectedCanvasFitModeIndex
    {
        get => (int)CurrentDraft.CanvasFitMode;
        set
        {
            var mode = value == 1 ? SequenceCanvasFitMode.CoverCrop : SequenceCanvasFitMode.ContainLetterbox;
            if (CurrentDraft.CanvasFitMode == mode)
                return;
            _historyStack.Commit(CurrentDraft.WithCanvasFitMode(mode));
            OnPropertyChanged(nameof(SelectedCanvasFitModeIndex));
        }
    }

    public string TotalTimeLabel => LocalizationService.Instance.IsChineseUi ? "总时长（秒，按比例调整）" : "Total seconds (scale proportionally)";
    public string SaveLiveLabel => LocalizationService.Instance.IsChineseUi
        ? (IsSelectedLivePhoto ? "保存实况副本" : "制作实况") : (IsSelectedLivePhoto ? "Save live copy" : "Create live photo");
    public double SequenceSeconds
    {
        get => Math.Round(EffectiveTimelineDurationUs / 1_000_000d, 3);
        set
        {
            if (!CanSortFrameSequence || !double.IsFinite(value) || value <= 0 || Math.Abs(value - SequenceSeconds) < 0.0005) return;
            var videos = EffectiveVideoClips;
            var adjusted = TimelineProjection.ScaleImageDurations(videos, value);
            if (!ReferenceEquals(videos, adjusted))
                CommitImageSequence(adjusted, ImmutableList<TimelineAudioClip>.Empty);
        }
    }

    private void CommitImageSequence(ImmutableList<TimelineVideoClip> videos, ImmutableList<TimelineAudioClip> audios)
    {
        StopPlaybackRequested?.Invoke();
        var current = CurrentTimelineProjection.VideoClips.FirstOrDefault(c => c.TimelineEndUs > _playheadEffectiveUs);
        var selected = IsFrameGridMode ? _selectedFrameSliceIndices.Where(i => i >= 0 && i < EffectiveVideoClips.Count)
            .Select(i => EffectiveVideoClips[i].ClipId).ToHashSet() : new HashSet<Guid>();
        _historyStack.Commit(CurrentDraft.WithTimelineClips(videos, audios));
        long time = current.Clip == null ? 0 : CurrentTimelineProjection.FindVideoClip(current.Clip.ClipId)?.TimelineStartUs ?? 0L;
        _playheadEffectiveFrameEndUs = -1;
        _selectedFrameSliceIndices.Clear();
        SeekEffectiveTimelineUs(time, emitPreview: true);
        if (IsFrameGridMode) _anchorSelectedSliceIndex = _primarySelectedSliceIndex;
        if (selected.Count > 1 && CanSortFrameSequence)
            for (int i = 0; i < videos.Count; i++)
                if (selected.Contains(videos[i].ClipId)) _selectedFrameSliceIndices.Add(i);
        NotifyClipBindingsChanged();
        NotifyTimelineVisualChanged();
        RequestScrollToPlayhead?.Invoke();
    }

    public bool HasAnyStaticVideoClips =>
        HasDocument && EffectiveVideoClips.Any(c => c.IsStatic || c.FrameImagePath is not null);

    public bool CanSortFrameSequence =>
        HasDocument && EffectiveVideoClips.Count >= 2 &&
        EffectiveVideoClips.All(c => c.Kind == TimelineClipKind.ExternalImage);

    public bool CanReverseFrameSequence =>
        HasDocument && EffectiveVideoClips.Count >= 2;

    private HashSet<Guid> GetTargetStaticClipIdsForDurationEdit()
    {
        var ids = new HashSet<Guid>();
        var proj = CurrentTimelineProjection;
        if (proj.VideoClips.Count == 0)
            return ids;

        if (IsFrameGridMode)
        {
            var slices = GetCurrentEffectiveSlices();
            if (_selectedFrameSliceIndices.Count > 0)
            {
                foreach (int s in _selectedFrameSliceIndices)
                {
                    if (s >= 0 && s < slices.Count)
                    {
                        int ci = slices[s].ClipIndex;
                        if (ci >= 0 && ci < proj.VideoClips.Count &&
                            (proj.VideoClips[ci].Clip.IsStatic || proj.VideoClips[ci].Clip.FrameImagePath is not null))
                        {
                            ids.Add(proj.VideoClips[ci].Clip.ClipId);
                        }
                    }
                }
            }
            if (ids.Count == 0 && slices.Count > 0)
            {
                int cur = FindCurrentEffectiveSliceIndex(slices);
                if (cur >= 0 && cur < slices.Count)
                {
                    int ci = slices[cur].ClipIndex;
                    if (ci >= 0 && ci < proj.VideoClips.Count &&
                        (proj.VideoClips[ci].Clip.IsStatic || proj.VideoClips[ci].Clip.FrameImagePath is not null))
                    {
                        ids.Add(proj.VideoClips[ci].Clip.ClipId);
                    }
                }
            }
        }
        else
        {
            foreach (Guid id in _selectedVideoClipIds)
            {
                var found = proj.FindVideoClip(id);
                if (found.HasValue && (found.Value.Clip.IsStatic || found.Value.Clip.FrameImagePath is not null))
                    ids.Add(found.Value.Clip.ClipId);
            }
            if (ids.Count == 0)
            {
                var atPh = proj.VideoClips.FirstOrDefault(c =>
                    c.TimelineStartUs <= _playheadEffectiveUs && _playheadEffectiveUs < c.TimelineEndUs);
                if (atPh.Clip is not null && (atPh.Clip.IsStatic || atPh.Clip.FrameImagePath is not null))
                    ids.Add(atPh.Clip.ClipId);
            }
        }
        return ids;
    }

    public bool HasEditableStaticFrameDuration =>
        HasDocument && HasEffectiveMotionVideo && GetTargetStaticClipIdsForDurationEdit().Count > 0;

    public double SelectedFrameDurationSeconds
    {
        get
        {
            var ids = GetTargetStaticClipIdsForDurationEdit();
            if (ids.Count == 0)
                return 0.5;
            var first = EffectiveVideoClips.FirstOrDefault(c => ids.Contains(c.ClipId));
            long durUs = first?.DurationUs ?? 500_000L;
            return Math.Round(durUs / 1_000_000.0, 2);
        }
        set
        {
            if (!double.IsFinite(value))
                return;
            long us = (long)Math.Round(Math.Clamp(value, 0.02, 10.0) * 1_000_000.0);
            SetSelectedFramesDurationUs(us);
        }
    }

    public string SelectedFrameDurationDisplay
    {
        get
        {
            var ids = GetTargetStaticClipIdsForDurationEdit();
            if (ids.Count == 0)
                return "--";
            var first = EffectiveVideoClips.FirstOrDefault(c => ids.Contains(c.ClipId));
            long durUs = first?.DurationUs ?? 500_000L;
            if (EffectiveVideoClips.Any(c => ids.Contains(c.ClipId) && c.DurationUs != durUs))
                return LocalizationService.Instance.IsChineseUi ? "不同" : "Mixed";
            return durUs < 100_000L
                ? $"{Math.Round(durUs / 1_000.0):F0}ms"
                : $"{durUs / 1_000_000.0:F2}s";
        }
    }

    public void SetSelectedFramesDurationUs(long durationUs)
    {
        var ids = GetTargetStaticClipIdsForDurationEdit();
        if (ids.Count == 0)
            return;

        StopPlaybackRequested?.Invoke();
        var res = TimelineProjection.SetStaticClipsDuration(
            EffectiveVideoClips, EffectiveAudioClips, ids, durationUs);
        if (!res.Changed)
            return;

        if (CanSortFrameSequence) CommitImageSequence(res.VideoClips, res.AudioClips);
        else CommitFrameEdit(res);
    }

    [RelayCommand]
    public void SetSelectedFramesDurationMs(string? msText)
    {
        if (double.TryParse(msText, NumberStyles.Float, CultureInfo.InvariantCulture, out double ms) && ms >= 20)
            SetSelectedFramesDurationUs((long)Math.Round(ms * 1_000.0));
    }

    [RelayCommand]
    public void ApplyUniformDurationMsToAllFrames(string? msText)
    {
        if (!double.TryParse(msText, NumberStyles.Float, CultureInfo.InvariantCulture, out double ms) || ms < 20)
            return;

        var allStaticIds = EffectiveVideoClips
            .Where(c => c.IsStatic || c.FrameImagePath is not null)
            .Select(c => c.ClipId)
            .ToHashSet();
        if (allStaticIds.Count == 0)
            return;

        StopPlaybackRequested?.Invoke();
        var res = TimelineProjection.SetStaticClipsDuration(
            EffectiveVideoClips, EffectiveAudioClips, allStaticIds, (long)Math.Round(ms * 1_000.0));
        if (!res.Changed)
            return;

        if (CanSortFrameSequence) CommitImageSequence(res.VideoClips, res.AudioClips);
        else CommitFrameEdit(res);
    }

    [RelayCommand]
    public void SortFrameSequenceByName()
    {
        if (!CanSortFrameSequence)
            return;

        StopPlaybackRequested?.Invoke();
        var sorted = EffectiveVideoClips
            .OrderBy(c => Path.GetFileName(c.DisplayImagePath ?? string.Empty), NaturalStringComparer.Instance)
            .ToImmutableList();

        if (sorted.SequenceEqual(EffectiveVideoClips))
            return;

        CommitImageSequence(sorted, ImmutableList<TimelineAudioClip>.Empty);
    }

    [RelayCommand]
    public void ReverseFrameSequenceOrder()
    {
        if (!CanReverseFrameSequence)
            return;

        StopPlaybackRequested?.Invoke();
        var reversedVideos = EffectiveVideoClips.Reverse().ToImmutableList();
        ImmutableList<TimelineAudioClip> nextAudios = EffectiveAudioClips.Count > 0
            ? RebuildAlignedAudiosAfterReorder(reversedVideos, EffectiveAudioClips)
            : ImmutableList<TimelineAudioClip>.Empty;

        CommitImageSequence(reversedVideos, nextAudios);
    }

    private static ImmutableList<TimelineAudioClip> RebuildAlignedAudiosAfterReorder(
        ImmutableList<TimelineVideoClip> orderedVideos,
        ImmutableList<TimelineAudioClip> currentAudios)
    {
        var byVideoId = currentAudios
            .Where(a => a.LinkedVideoClipId.HasValue)
            .GroupBy(a => a.LinkedVideoClipId!.Value)
            .ToDictionary(g => g.Key, g => g.First());

        var builder = ImmutableList.CreateBuilder<TimelineAudioClip>();
        foreach (var vc in orderedVideos)
        {
            if (byVideoId.TryGetValue(vc.ClipId, out var linked))
            {
                builder.Add(linked with { LinkedOffsetUs = 0 });
            }
            else
            {
                builder.Add(TimelineAudioClip.CreateSilenceSpacer(vc.DurationUs, vc.ClipId) with { LinkedOffsetUs = 0 });
            }
        }
        return builder.ToImmutable();
    }

    [RelayCommand]
    public async Task ReplaceMotionWithImagesAsync()
    {
        if (!HasDocument || IsExportInProgress)
            return;

        bool isZh = LocalizationService.Instance.IsChineseUi;
        IReadOnlyList<string> picked = await FilePickerService.Instance.PickFilesAsync(
            isZh ? "选择多张图片替换动态画面（将保留当前封面与 EXIF）" : "Select Images to Replace Motion (Preserves Cover & EXIF)",
            [
                new FilePickerFileType("Images")
                {
                    Patterns = ["*.jpg", "*.jpeg", "*.heic", "*.heif", "*.png", "*.webp", "*.bmp"]
                }
            ]);

        await ApplyImageMotionAsync(picked);
    }

    private void SyncPhotoMotionFrames()
    {
        if (CurrentDocument?.MediaKind != EditMediaKind.Photo || CurrentDraft.ReplacedVideoPath != null ||
            _loadedTimelineVideoPath != null) return;
        var clips = CurrentDraft.VideoClips;
        if (clips.Count == 0)
        {
            if (TimelineFrames.Count != 0) ResetTimelineCollections();
            return;
        }

        var starts = new long[clips.Count];
        for (int i = 1; i < clips.Count; i++) starts[i] = starts[i - 1] + clips[i - 1].DurationUs;
        if (TimelineFrames.Count == clips.Count && _cachedFrameStartUs.SequenceEqual(starts)) return;
        _suppressTimelineCollectionNotifications = true;
        try
        {
            TimelineFrames.Clear();
            for (int i = 0; i < clips.Count; i++)
                TimelineFrames.Add(new TimelineFrame { FrameIndex = i, TimestampUs = starts[i], IsStillPhoto = i == 0 });
        }
        finally { _suppressTimelineCollectionNotifications = false; }
        _cachedFrameStartUs = starts;
        HasTimelineFrames = true;
        TimelineState = TimelineState.Ready;
    }

    public async Task ApplyImageMotionAsync(IReadOnlyList<string> picked)
    {
        if (picked.Count < 2 || !HasDocument || IsExportInProgress) return;
        var doc = CurrentDocument;
        if (!await ValidateIncomingImagesAsync(picked) || !ReferenceEquals(CurrentDocument, doc)) return;
        string? missing = picked.FirstOrDefault(path => !File.Exists(path));
        if (missing != null) { ShowFrameImageUnavailable(missing); return; }
        StopPlaybackRequested?.Invoke();
        var sortedPaths = picked
            .Where(File.Exists)
            .OrderBy(p => Path.GetFileName(p), NaturalStringComparer.Instance)
            .ToList();
        if (sortedPaths.Count < 2)
            return;

        long defaultDurUs = 100_000L;
        var clips = sortedPaths
            .Select(p => TimelineVideoClip.CreateExternalImage(p, defaultDurUs))
            .ToImmutableList();

        var before = CurrentDraft;
        var prepared = await PreserveCoverForMotionChangeAsync();
        if (prepared == null || !ReferenceEquals(before, CurrentDraft)) return;
        var nextDraft = prepared
            .WithOriginalVideo()
            .WithTimelineClips(clips, ImmutableList<TimelineAudioClip>.Empty);
        _historyStack.Commit(nextDraft);

        _isLoopPlaybackEnabled = true;
        OnPropertyChanged(nameof(IsLoopPlaybackEnabled));
        _selectedFrameSliceIndices.Clear();
        IsFrameGridMode = true;
        _playheadEffectiveFrameEndUs = -1;
        SeekEffectiveTimelineUs(0L, emitPreview: true);
        NotifyAllDocumentPropertiesChanged();
        RefreshAllDraftBindings();
        NotifyTimelineVisualChanged();
    }

    private sealed class NaturalStringComparer : IComparer<string>
    {
        public static readonly NaturalStringComparer Instance = new();

        public int Compare(string? x, string? y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x is null) return -1;
            if (y is null) return 1;
            int ix = 0, iy = 0;
            while (ix < x.Length && iy < y.Length)
            {
                if (char.IsDigit(x[ix]) && char.IsDigit(y[iy]))
                {
                    int sx = ix, sy = iy;
                    while (ix < x.Length && char.IsDigit(x[ix])) ix++;
                    while (iy < y.Length && char.IsDigit(y[iy])) iy++;
                    string nx = x[sx..ix].TrimStart('0');
                    string ny = y[sy..iy].TrimStart('0');
                    int lenCmp = nx.Length.CompareTo(ny.Length);
                    if (lenCmp != 0) return lenCmp;
                    int valCmp = string.CompareOrdinal(nx, ny);
                    if (valCmp != 0) return valCmp;
                    int origCmp = (ix - sx).CompareTo(iy - sy);
                    if (origCmp != 0) return origCmp;
                }
                else
                {
                    int c = char.ToUpperInvariant(x[ix]).CompareTo(char.ToUpperInvariant(y[iy]));
                    if (c != 0) return c;
                    ix++;
                    iy++;
                }
            }
            return x.Length.CompareTo(y.Length);
        }
    }

    private void SyncTimelineClipsBindings()
    {
        EnsureProjectionUpToDate();

        // 若 Undo/Redo 后选中的 ClipId 已不存在，自动清空避免悬空
        _selectedVideoClipIds.RemoveWhere(id => CurrentTimelineProjection.FindVideoClip(id) is null);
        _selectedAudioClipIds.RemoveWhere(id => CurrentTimelineProjection.FindAudioClip(id) is null);
        if (_selectedVideoClipId.HasValue && !_selectedVideoClipIds.Contains(_selectedVideoClipId.Value))
            _selectedVideoClipId = _selectedVideoClipIds.Count > 0 ? _selectedVideoClipIds.First() : null;
        if (_selectedAudioClipId.HasValue && !_selectedAudioClipIds.Contains(_selectedAudioClipId.Value))
            _selectedAudioClipId = _selectedAudioClipIds.Count > 0 ? _selectedAudioClipIds.First() : null;

        long maxUs = Math.Max(0L, EffectiveCanvasDurationUs);
        if (_playheadEffectiveUs > maxUs)
            _playheadEffectiveUs = maxUs;

        if (_isFrameGridMode)
        {
            int sliceCount = GetCurrentEffectiveSlices().Count;
            _selectedFrameSliceIndices.RemoveWhere(idx => idx < 0 || idx >= sliceCount);
            if (_selectedFrameSliceIndices.Count == 0 && sliceCount > 0)
                EnsurePlayheadSliceSelected();
        }

        EnsurePreviewProxyHooked();
        if (!string.IsNullOrWhiteSpace(ActivePlayableVideoPath) && File.Exists(ActivePlayableVideoPath))
            _previewProxyService.ScheduleBackgroundRender(ActivePlayableVideoPath, CurrentDraft, CurrentDocument);

        NotifyClipBindingsChanged();
    }

    private void NotifyClipBindingsChanged()
    {
        OnPropertyChanged(nameof(SelectedVideoClipId));
        OnPropertyChanged(nameof(SelectedAudioClipId));
        OnPropertyChanged(nameof(HasSelectedVideoClip));
        OnPropertyChanged(nameof(HasSelectedAudioClip));
        OnPropertyChanged(nameof(HasAnySelectedClip));
        OnPropertyChanged(nameof(IsAudioLinked));
        OnPropertyChanged(nameof(PlayheadEffectiveUs));
        OnPropertyChanged(nameof(PlayheadEffectiveFrameEndUs));
        OnPropertyChanged(nameof(EffectiveTimelineDurationUs));
        OnPropertyChanged(nameof(MotionDurationDetail));
        OnPropertyChanged(nameof(EffectiveCanvasDurationUs));
        OnPropertyChanged(nameof(HasLiveDurationAdvisory));
        OnPropertyChanged(nameof(LiveDurationAdvisoryTooltip));
        OnPropertyChanged(nameof(HasModifiedTimelineClips));
        OnPropertyChanged(nameof(CanSplitAtPlayhead));
        OnPropertyChanged(nameof(CanTrimClipStartToPlayhead));
        OnPropertyChanged(nameof(CanTrimClipEndToPlayhead));
        OnPropertyChanged(nameof(CanNavigatePreviousFrame));
        OnPropertyChanged(nameof(CanNavigateNextFrame));
        OnPropertyChanged(nameof(HasTrimDraft));
        OnPropertyChanged(nameof(TrimSummaryText));
        OnPropertyChanged(nameof(TrimDurationText));
        OnPropertyChanged(nameof(CanDeleteSelectedClip));
        OnPropertyChanged(nameof(CanToggleMuteSelectedAudioClip));
        OnPropertyChanged(nameof(IsTargetAudioClipMuted));
        OnPropertyChanged(nameof(DeleteSelectedClipButtonLabel));
        OnPropertyChanged(nameof(FormattedCurrentTimecode));
        OnPropertyChanged(nameof(FormattedTotalDuration));
        OnPropertyChanged(nameof(CoverTimingDetail));
        OnPropertyChanged(nameof(OriginalCoverDetail));
        OnPropertyChanged(nameof(ShowCanvasFitModeOption));
        OnPropertyChanged(nameof(SelectedCanvasFitModeIndex));
        OnPropertyChanged(nameof(SequenceSeconds));
        OnPropertyChanged(nameof(SaveLiveLabel));
        OnPropertyChanged(nameof(HasAnyStaticVideoClips));
        OnPropertyChanged(nameof(HasEditableStaticFrameDuration));
        OnPropertyChanged(nameof(SelectedFrameDurationSeconds));
        OnPropertyChanged(nameof(SelectedFrameDurationDisplay));
        OnPropertyChanged(nameof(CanSortFrameSequence));
        OnPropertyChanged(nameof(CanReverseFrameSequence));
        NotifyTimelineTelemetryChanged();
    }
}
