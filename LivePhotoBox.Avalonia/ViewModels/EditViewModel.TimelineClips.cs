using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.Input;
using LivePhotoBox.Avalonia.Media;
using LivePhotoBox.Avalonia.Models;
using LivePhotoBox.Avalonia.Services;
using LivePhotoBox.Interop;
using LivePhotoBox.Models;
using LivePhotoBox.Services;

namespace LivePhotoBox.Avalonia.ViewModels;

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
    private readonly TimelinePreviewProxyService _previewProxyService = new();
    private bool _previewProxyHooked;
    private bool _isPreviewProxyRendering;

    public bool IsPreviewProxyRendering => _isPreviewProxyRendering;
    private ImmutableList<TimelineVideoClip> _defaultVideoClipsCache = ImmutableList<TimelineVideoClip>.Empty;
    private ImmutableList<TimelineAudioClip> _defaultAudioClipsCache = ImmutableList<TimelineAudioClip>.Empty;
    private long _defaultClipsDurationUs;
    private bool _defaultClipsHasAudio;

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
    public bool IsVideoClipSelected(Guid clipId) => _selectedVideoClipIds.Contains(clipId);
    public bool IsAudioClipSelected(Guid clipId) => _selectedAudioClipIds.Contains(clipId);
    public bool HasSelectedVideoClip => _selectedVideoClipIds.Count > 0;
    public bool HasSelectedAudioClip => _selectedAudioClipIds.Count > 0;
    public bool HasAnySelectedClip => _selectedVideoClipIds.Count > 0 || _selectedAudioClipIds.Count > 0;
    public LiveEdgeTrimState? LiveEdgeTrimVisual => _liveEdgeTrimState;

    public bool IsAudioLinked => CurrentDraft.IsAudioLinked;

    public long PlayheadEffectiveUs => _playheadEffectiveUs;
    public long PlayheadEffectiveFrameEndUs => _playheadEffectiveFrameEndUs;
    public bool HasUserMovedPlayheadSinceOpen => _hasUserMovedPlayheadSinceOpen;
    public void MarkPlayheadMovedByUser() => _hasUserMovedPlayheadSinceOpen = true;
    public bool IsLiveTrimPreviewActive => _liveEdgeTrimState.HasValue || _liveTrimPreviewVideos != null || _liveTrimPreviewAudios != null;
    public double EffectiveTimelineFps => EffectiveVideoFps > 1.0 ? EffectiveVideoFps : 30.0;

    private (Guid? VideoClipId, Guid? AudioClipId, bool IsLinked) ResolveTargetLinkPair()
    {
        var audios = EffectiveAudioClips;
        if (_selectedVideoClipId.HasValue || _selectedAudioClipId.HasValue)
        {
            if (_selectedAudioClipId.HasValue)
            {
                var a = audios.FirstOrDefault(x => x.ClipId == _selectedAudioClipId.Value);
                if (a != null && a.LinkedVideoClipId.HasValue &&
                    (!_selectedVideoClipId.HasValue || a.LinkedVideoClipId == _selectedVideoClipId))
                {
                    return (a.LinkedVideoClipId, a.ClipId, true);
                }
            }
            if (_selectedVideoClipId.HasValue)
            {
                var linkedA = audios.FirstOrDefault(x => x.LinkedVideoClipId == _selectedVideoClipId.Value);
                if (linkedA != null && (!_selectedAudioClipId.HasValue || linkedA.ClipId == _selectedAudioClipId.Value))
                    return (_selectedVideoClipId, linkedA.ClipId, true);
            }
            return (_selectedVideoClipId, _selectedAudioClipId, false);
        }

        // 未显式选中片段时，自动回退到当前播放头所在的视频片段及其绑定音频段
        var proj = CurrentTimelineProjection;
        ProjectedVideoClip? hitV = null;
        for (int i = 0; i < proj.VideoClips.Count; i++)
        {
            var pc = proj.VideoClips[i];
            if (_playheadEffectiveUs >= pc.TimelineStartUs && _playheadEffectiveUs < pc.TimelineEndUs)
            {
                hitV = pc;
                break;
            }
        }
        if (!hitV.HasValue && proj.VideoClips.Count > 0)
            hitV = proj.VideoClips[^1];

        if (hitV.HasValue)
        {
            var linkedA = audios.FirstOrDefault(x => x.LinkedVideoClipId == hitV.Value.Clip.ClipId);
            if (linkedA != null)
                return (hitV.Value.Clip.ClipId, linkedA.ClipId, true);
        }
        return (null, null, false);
    }

    public bool IsSelectedPairLinked => ResolveTargetLinkPair().IsLinked;

    public bool IsAudioLinkActiveHighlight => HasAnySelectedClip && IsSelectedPairLinked;

    public bool CanLinkSelectedClips =>
        HasDocument && HasEffectiveMotionVideo && !IsExportInProgress &&
        _selectedVideoClipIds.Count == 1 && _selectedAudioClipIds.Count == 1 && !IsSelectedPairLinked;

    public bool CanUnlinkSelectedClips =>
        HasDocument && HasEffectiveMotionVideo && !IsExportInProgress && IsSelectedPairLinked;

    public bool CanToggleLinkOrUnlinkSelectedClips => CanLinkSelectedClips || CanUnlinkSelectedClips;

    public string LinkUnlinkButtonLabel
    {
        get
        {
            bool isZh = AvaloniaLocalizationService.Instance.IsChineseUi;
            if (CanUnlinkSelectedClips)
                return isZh ? "解绑音频" : "Unlink";
            if (CanLinkSelectedClips)
                return isZh ? "绑定音频" : "Link";
            return isZh ? "音画链接" : "Link";
        }
    }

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
            return AvaloniaLocalizationService.Instance.IsChineseUi
                ? $"当前有效时长 {sec:F2}s；多数手机相册实况最佳动效区间为 1.0s ~ 3.5s（不影响正常保存导出）"
                : $"Effective duration is {sec:F2}s; most phone galleries work best with 1.0s – 3.5s Live Photos (saving/exporting is unaffected)";
        }
    }

    public bool HasModifiedTimelineClips => CurrentDraft.HasModifiedTimelineClips(CurrentDocument);

    public bool CanSplitAtPlayhead =>
        HasDocument && HasEffectiveMotionVideo && !IsExportInProgress &&
        TimelineProjection.CanSplitAt(
            EffectiveVideoClips,
            EffectiveAudioClips,
            _playheadEffectiveUs,
            IsAudioLinked,
            _selectedAudioClipId);

    public bool CanTrimClipStartToPlayhead =>
        HasDocument && HasEffectiveMotionVideo && !IsExportInProgress &&
        TimelineProjection.CanTrimClipToPlayhead(
            EffectiveVideoClips,
            EffectiveAudioClips,
            _playheadEffectiveUs,
            trimStartToPlayhead: true,
            IsAudioLinked,
            _selectedAudioClipId);

    public bool CanTrimClipEndToPlayhead =>
        HasDocument && HasEffectiveMotionVideo && !IsExportInProgress &&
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
                int removeCount = EffectiveVideoClips.Count(c => _selectedVideoClipIds.Contains(c.ClipId));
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
            return EffectiveVideoClips.Count > 1;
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

    public string DeleteSelectedClipButtonLabel
    {
        get
        {
            bool isZh = AvaloniaLocalizationService.Instance.IsChineseUi;
            if (_selectedAudioClipId.HasValue && !_selectedVideoClipId.HasValue)
                return isZh ? "删除选中音频段 (Delete)" : "Delete Selected Audio Clip (Delete)";
            if (EffectiveVideoClips.Count <= 1)
                return isZh ? "请先分割后再删除片段" : "Split first before deleting a clip";
            return isZh ? "波纹删除选中片段 (Delete)" : "Ripple Delete Clip (Delete)";
        }
    }

    public string AudioLinkButtonTooltip
    {
        get
        {
            bool isZh = AvaloniaLocalizationService.Instance.IsChineseUi;
            if (CanUnlinkSelectedClips)
                return isZh ? "解除当前片段的音画绑定 (Ctrl+L)" : "Unlink selected clip audio (Ctrl+L)";
            if (CanLinkSelectedClips)
                return isZh ? "将同时选中的视频段与音频段重新绑定 (Ctrl+L)" : "Link selected video & audio clips (Ctrl+L)";
            return isZh
                ? "选中已绑定片段可解绑；按住 Ctrl 同时选中视频段与音频段可重新绑定 (Ctrl+L)"
                : "Select a linked clip to unlink, or Ctrl+Click a video & audio clip to link (Ctrl+L)";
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
                return AvaloniaLocalizationService.Instance.IsChineseUi ? "当前封面" : "Key Photo";
            return ResourceService.GetString("EditPage_TimelineSetAsCoverLabel.Text");
        }
    }

    public string SetCoverButtonTooltip
    {
        get
        {
            bool isZh = AvaloniaLocalizationService.Instance.IsChineseUi;
            if (IsPlayheadOnEffectiveCover && !CanMarkSelectedFrameAsCover)
                return isZh ? "播放头当前所在帧已是实况封面" : "Current playhead frame is already the Live Photo cover";
            return isZh ? "将当前播放头所在帧设为实况封面 (K)" : "Set current playhead frame as Live Photo cover (K)";
        }
    }

    public string TimelineFrameReadoutLabelText =>
        AvaloniaLocalizationService.Instance.IsChineseUi ? "帧" : "Frame";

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
        AvaloniaLocalizationService.Instance.IsChineseUi ? "总长" : "Total";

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
        (HasAnySelectedClip || HasAnyExplicitTimelineSelection);

    public string TimelineSelectionPillPrefixText
    {
        get
        {
            if (!HasTimelineSelectionPill)
                return string.Empty;

            bool isZh = AvaloniaLocalizationService.Instance.IsChineseUi;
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

            bool isZh = AvaloniaLocalizationService.Instance.IsChineseUi;
            var proj = GetTelemetryTimelineProjection();
            var slices = proj.ComputeEffectiveFrameSlices(
                GetCachedTimelineFrameStartUs(), TotalDurationUs, EffectiveTimelineFps);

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
        OnPropertyChanged(nameof(TimelineFrameReadoutLabelText));
        OnPropertyChanged(nameof(TimelineFrameReadoutCurrentText));
        OnPropertyChanged(nameof(TimelineFrameReadoutTotalText));
        OnPropertyChanged(nameof(TimelineTotalDurationLabelText));
        OnPropertyChanged(nameof(TimelineTotalDurationValueText));
        OnPropertyChanged(nameof(HasTimelineSelectionPill));
        OnPropertyChanged(nameof(TimelineSelectionPillPrefixText));
        OnPropertyChanged(nameof(TimelineSelectionPillMetricsText));
        OnPropertyChanged(nameof(TimelineClipSummaryText));
    }

    private void EnsureDefaultClipsCache()
    {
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
        _cachedProjection = TimelineProjection.Build(v, a);
    }

    public event Action<string>? CompositeProxyReady;

    private void EnsurePreviewProxyHooked()
    {
        if (_previewProxyHooked) return;
        _previewProxyHooked = true;
        _previewProxyService.RenderingStateChanged += rendering =>
        {
            AvaloniaUiDispatcher.Instance.Post(() =>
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
            AvaloniaUiDispatcher.Instance.Post(() => CompositeProxyReady?.Invoke(proxyPath));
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
                    _selectedVideoClipIds.Add(vid);
                    var linkedA = audios.FirstOrDefault(a => a.LinkedVideoClipId == vid);
                    if (linkedA != null) _selectedAudioClipIds.Add(linkedA.ClipId);
                }
                _selectedVideoClipId = clipId.Value;
                _selectedAudioClipId = audios.FirstOrDefault(a => a.LinkedVideoClipId == clipId.Value)?.ClipId
                    ?? (_selectedAudioClipIds.Count > 0 ? _selectedAudioClipIds.First() : null);
            }
        }
        else if (additive)
        {
            if (_selectedVideoClipIds.Contains(clipId.Value))
            {
                _selectedVideoClipIds.Remove(clipId.Value);
                var linkedA = audios.FirstOrDefault(a => a.LinkedVideoClipId == clipId.Value);
                if (linkedA != null) _selectedAudioClipIds.Remove(linkedA.ClipId);
                _selectedVideoClipId = _selectedVideoClipIds.Count > 0 ? _selectedVideoClipIds.First() : null;
                _selectedAudioClipId = _selectedAudioClipIds.Count > 0 ? _selectedAudioClipIds.First() : null;
            }
            else
            {
                _selectedVideoClipIds.Add(clipId.Value);
                var linkedA = audios.FirstOrDefault(a => a.LinkedVideoClipId == clipId.Value);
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
            var linkedA = audios.FirstOrDefault(a => a.LinkedVideoClipId == clipId.Value);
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
                        _selectedVideoClipIds.Add(ac.LinkedVideoClipId.Value);
                }
                _selectedAudioClipId = audioClipId.Value;
                _selectedVideoClipId = clicked.Value.Clip.LinkedVideoClipId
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
                    _selectedVideoClipIds.Remove(lv);
                _selectedAudioClipId = _selectedAudioClipIds.Count > 0 ? _selectedAudioClipIds.First() : null;
                _selectedVideoClipId = _selectedVideoClipIds.Count > 0 ? _selectedVideoClipIds.First() : null;
            }
            else
            {
                _selectedAudioClipIds.Add(audioClipId.Value);
                if (clickedA?.LinkedVideoClipId is Guid lv)
                {
                    _selectedVideoClipIds.Add(lv);
                    _selectedVideoClipId = lv;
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
                _selectedVideoClipIds.Add(lv);
                _selectedVideoClipId = lv;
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
            if (mapped.Value.Clip.Kind == TimelineClipKind.ExternalImage &&
                !string.IsNullOrWhiteSpace(mapped.Value.Clip.AssetPath) &&
                File.Exists(mapped.Value.Clip.AssetPath))
            {
                _playheadTimestampUs = mapped.Value.SourceUs;
                if (emitPreview)
                    RequestCanvasPreview(new CanvasPreviewRequest(CanvasPreviewKind.StaticImagePath, mapped.Value.Clip.AssetPath, ResetTransform: false));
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
            AvaloniaTimelineFrame? nextTarget = PlayheadTimelineFrame;
            if (!ReferenceEquals(SelectedTimelineFrame, nextTarget))
                SelectedTimelineFrame = nextTarget;
        }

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
        OnPropertyChanged(nameof(IsSelectedPairLinked));
        OnPropertyChanged(nameof(IsAudioLinkActiveHighlight));
        OnPropertyChanged(nameof(CanUnlinkSelectedClips));
        OnPropertyChanged(nameof(CanToggleLinkOrUnlinkSelectedClips));
        OnPropertyChanged(nameof(LinkUnlinkButtonLabel));
        OnPropertyChanged(nameof(AudioLinkButtonTooltip));
        OnPropertyChanged(nameof(CanToggleMuteSelectedAudioClip));
        OnPropertyChanged(nameof(IsTargetAudioClipMuted));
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
            AvaloniaTimelineFrame? nextTarget = PlayheadTimelineFrame;
            if (!ReferenceEquals(SelectedTimelineFrame, nextTarget))
                SelectedTimelineFrame = nextTarget;
        }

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
    public void ToggleAudioLinked()
    {
        LinkOrUnlinkSelectedClips();
    }

    [RelayCommand]
    public void LinkOrUnlinkSelectedClips()
    {
        if (!HasDocument || !HasEffectiveMotionVideo)
            return;

        if (CanUnlinkSelectedClips)
        {
            if (_selectedVideoClipIds.Count > 1 || _selectedAudioClipIds.Count > 1)
            {
                var nextAudios = EffectiveAudioClips;
                bool changed = false;
                for (int i = 0; i < nextAudios.Count; i++)
                {
                    var a = nextAudios[i];
                    if (a.LinkedVideoClipId.HasValue &&
                        (_selectedVideoClipIds.Contains(a.LinkedVideoClipId.Value) || _selectedAudioClipIds.Contains(a.ClipId)))
                    {
                        nextAudios = nextAudios.SetItem(i, a with { LinkedVideoClipId = null });
                        changed = true;
                    }
                }
                if (changed)
                {
                    CommitTimelineClipEdit(new TimelineEditResult(
                        EffectiveVideoClips, nextAudios, _selectedVideoClipId, _selectedAudioClipId, _playheadEffectiveUs, Changed: true));
                }
                return;
            }

            var pair = ResolveTargetLinkPair();
            var res = TimelineProjection.UnlinkClip(
                EffectiveVideoClips, EffectiveAudioClips, pair.VideoClipId, pair.AudioClipId);
            if (res.Changed)
                CommitTimelineClipEdit(res with { NextPlayheadTimelineUs = _playheadEffectiveUs });
        }
        else if (CanLinkSelectedClips && _selectedVideoClipId.HasValue && _selectedAudioClipId.HasValue)
        {
            var res = TimelineProjection.LinkVideoAndAudioClip(
                EffectiveVideoClips, EffectiveAudioClips, _selectedVideoClipId.Value, _selectedAudioClipId.Value);
            if (res.Changed)
                CommitTimelineClipEdit(res with { NextPlayheadTimelineUs = _playheadEffectiveUs });
        }
    }

    public void CommitReorderAudioClip(Guid audioClipId, int targetIndex)
    {
        StopPlaybackRequested?.Invoke();
        var res = TimelineProjection.ReorderAudioClip(EffectiveVideoClips, EffectiveAudioClips, audioClipId, targetIndex);
        if (res.Changed)
            CommitTimelineClipEdit(res);
    }

    [RelayCommand]
    public void ToggleMuteSelectedAudioClip()
    {
        if (_selectedAudioClipIds.Count > 1)
        {
            var audios = EffectiveAudioClips;
            var targets = audios.Where(a => _selectedAudioClipIds.Contains(a.ClipId) && !a.IsSilenceSpacer).ToList();
            if (targets.Count == 0) return;
            bool muteAll = targets.Any(a => !a.IsMuted);
            var nextAudios = audios;
            for (int i = 0; i < nextAudios.Count; i++)
            {
                if (_selectedAudioClipIds.Contains(nextAudios[i].ClipId) && !nextAudios[i].IsSilenceSpacer)
                    nextAudios = nextAudios.SetItem(i, nextAudios[i] with { IsMuted = muteAll });
            }
            if (!ReferenceEquals(nextAudios, audios))
            {
                CommitTimelineClipEdit(new TimelineEditResult(
                    EffectiveVideoClips, nextAudios, _selectedVideoClipId, _selectedAudioClipId, _playheadEffectiveUs, Changed: true));
            }
            return;
        }

        var target = ResolveTargetAudioClip();
        if (target == null || target.IsSilenceSpacer)
            return;

        var nextAudiosSingle = TimelineProjection.ToggleMuteAudioClip(EffectiveAudioClips, target.ClipId);
        if (ReferenceEquals(nextAudiosSingle, EffectiveAudioClips))
            return;

        CommitTimelineClipEdit(new TimelineEditResult(
            EffectiveVideoClips,
            nextAudiosSingle,
            _selectedVideoClipId,
            target.ClipId,
            _playheadEffectiveUs,
            Changed: true));
    }

    [RelayCommand]
    public void InsertFreezeFrameClipAtPlayhead()
    {
        if (!HasDocument || !HasEffectiveMotionVideo || TimelineFrames.Count == 0)
            return;

        StopPlaybackRequested?.Invoke();
        int frameIdx = Math.Clamp(_playheadFrameIndex >= 0 ? _playheadFrameIndex : 0, 0, TimelineFrames.Count - 1);
        var freezeClip = TimelineVideoClip.CreateFreezeFrame(frameIdx, durationUs: 500_000L);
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
        string? picked = await AvaloniaFilePickerService.Instance.PickFileAsync(
            AvaloniaLocalizationService.Instance.IsChineseUi ? "选择要插入的图片" : "Select Image to Insert",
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
        string? picked = await AvaloniaFilePickerService.Instance.PickFileAsync(
            AvaloniaLocalizationService.Instance.IsChineseUi ? "选择要拼接的外部视频" : "Select Video to Splice",
            [new FilePickerFileType("Videos") { Patterns = ["*.mp4", "*.mov", "*.m4v"] }]);
        if (string.IsNullOrWhiteSpace(picked) || !File.Exists(picked))
            return;

        long durUs = 2_000_000L;
        bool extHasAudio = false;
        try
        {
            var facts = await NativeMediaService.ProbeVideoAsync(picked);
            if (facts.DurationSeconds > 0.05)
                durUs = (long)Math.Round(facts.DurationSeconds * 1_000_000.0);
            extHasAudio = facts.HasAudio;
        }
        catch { }

        var extClip = TimelineVideoClip.CreateExternalVideo(picked, durUs);
        var res = TimelineProjection.InsertExternalVideoClipAt(
            EffectiveVideoClips,
            EffectiveAudioClips,
            _playheadEffectiveUs,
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
        string? src = ActivePlayableVideoPath;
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
        string? sourcePath = ActivePlayableVideoPath ?? await GetPlayableMotionVideoAsync(ct: ct);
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
    public void ResetAllTimelineClips()
    {
        if (!HasDocument || !HasEffectiveMotionVideo)
            return;

        StopPlaybackRequested?.Invoke();
        _selectedVideoClipId = null;
        _selectedAudioClipId = null;
        _historyStack.Commit(CurrentDraft.WithResetTimelineClips());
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

        var origClip = _trimBaselineVideos.FirstOrDefault(c => c.ClipId == clipId);
        var nextClip = res.VideoClips.FirstOrDefault(c => c.ClipId == clipId);
        var basePc = CurrentTimelineProjection.FindVideoClip(clipId);
        if (origClip != null && nextClip != null && basePc.HasValue)
        {
            long appliedDeltaUs = origClip.IsStatic
                ? (isStartEdge ? (origClip.DurationUs - nextClip.DurationUs) : (nextClip.DurationUs - origClip.DurationUs))
                : (isStartEdge ? (nextClip.SourceStartUs - origClip.SourceStartUs) : (nextClip.SourceEndUs - origClip.SourceEndUs));
            long previewEdgeTimelineUs = isStartEdge
                ? basePc.Value.TimelineStartUs + appliedDeltaUs
                : basePc.Value.TimelineEndUs + appliedDeltaUs;
            long previewSourceUs = isStartEdge
                ? nextClip.SourceStartUs
                : Math.Max(nextClip.SourceStartUs, nextClip.SourceEndUs - 1L);
            Guid? linkedAudioId = IsAudioLinked
                ? _trimBaselineAudios.FirstOrDefault(a => a.LinkedVideoClipId == clipId)?.ClipId
                : null;

            _liveEdgeTrimState = new LiveEdgeTrimState(
                clipId, linkedAudioId, IsAudioPrimary: false, isStartEdge,
                appliedDeltaUs, basePc.Value.TimelineEndUs, previewEdgeTimelineUs, previewSourceUs);
            EmitEdgeTrimMonitorPreview(nextClip, previewSourceUs);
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
        if (clip.Kind == TimelineClipKind.ExternalImage &&
            !string.IsNullOrWhiteSpace(clip.AssetPath) && File.Exists(clip.AssetPath))
        {
            RequestCanvasPreview(new CanvasPreviewRequest(CanvasPreviewKind.StaticImagePath, clip.AssetPath, ResetTransform: false));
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

    private void CommitTimelineClipEdit(TimelineEditResult res)
    {
        long[] pts = GetCachedTimelineFrameStartUs();
        var nextProj = TimelineProjection.Build(res.VideoClips, res.AudioClips);
        EditDraftState nextDraft = CurrentDraft.WithTimelineClips(res.VideoClips, res.AudioClips);

        // 智能封面保护：若当前封面所在帧被裁掉/删掉，自动迁移至最近存活帧
        int curCoverIdx = CurrentCoverFrameIndex;
        if (curCoverIdx >= 0 && pts.Length > 0 && string.IsNullOrWhiteSpace(CurrentDraft.ReplacedCoverPath))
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
                    bool isZh = AvaloniaLocalizationService.Instance.IsChineseUi;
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
            _selectedVideoClipIds.Add(_selectedVideoClipId.Value);
            var linkedA = res.AudioClips.FirstOrDefault(a => a.LinkedVideoClipId == _selectedVideoClipId.Value);
            if (linkedA != null)
            {
                _selectedAudioClipIds.Add(linkedA.ClipId);
                _selectedAudioClipId ??= linkedA.ClipId;
            }
        }
        if (_selectedAudioClipId.HasValue)
            _selectedAudioClipIds.Add(_selectedAudioClipId.Value);
        MarkPlayheadMovedByUser();
        _historyStack.Commit(nextDraft);
        EnsureProjectionUpToDate();
        SeekEffectiveTimelineUs(res.NextPlayheadTimelineUs, emitPreview: true);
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
        int idx = CurrentCoverFrameIndex;
        if (idx < 0 || TimelineFrames.Count == 0)
            return null;
        return CurrentTimelineProjection.MapSourceFrameToTimeline(
            idx, GetCachedTimelineFrameStartUs(), TotalDurationUs, CurrentDraft.SelectedCoverClipId);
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
        OnPropertyChanged(nameof(IsSelectedPairLinked));
        OnPropertyChanged(nameof(IsAudioLinkActiveHighlight));
        OnPropertyChanged(nameof(CanLinkSelectedClips));
        OnPropertyChanged(nameof(CanUnlinkSelectedClips));
        OnPropertyChanged(nameof(CanToggleLinkOrUnlinkSelectedClips));
        OnPropertyChanged(nameof(LinkUnlinkButtonLabel));
        OnPropertyChanged(nameof(PlayheadEffectiveUs));
        OnPropertyChanged(nameof(PlayheadEffectiveFrameEndUs));
        OnPropertyChanged(nameof(EffectiveTimelineDurationUs));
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
        OnPropertyChanged(nameof(AudioLinkButtonTooltip));
        OnPropertyChanged(nameof(FormattedCurrentTimecode));
        OnPropertyChanged(nameof(FormattedTotalDuration));
        NotifyTimelineTelemetryChanged();
    }
}
