using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.Input;
using LivePhotoBox.Interop;
using LivePhotoBox.Media;
using LivePhotoBox.Models;
using LivePhotoBox.Services;

namespace LivePhotoBox.ViewModels.Editor;

public sealed partial class EditTimelineViewModel
{
    public Guid? SelectedVideoClipId => _selectedVideoClipId;
    public Guid? SelectedAudioClipId => _selectedAudioClipId;
    public IReadOnlySet<Guid> SelectedVideoClipIds => _selectedVideoClipIds;
    public IReadOnlySet<Guid> SelectedAudioClipIds => _selectedAudioClipIds;
    public LiveEdgeTrimState? LiveEdgeTrimVisual => _liveEdgeTrimState;
    public bool IsLiveTrimPreviewActive => _liveEdgeTrimState.HasValue || _liveTrimPreviewVideos != null || _liveTrimPreviewAudios != null;

    public bool IsVideoClipSelected(Guid clipId) =>
        _selectedVideoClipIds.Contains(clipId) ||
        TimelineProjection.GetLogicalClipMembers(EffectiveVideoClips, clipId)
            .Any(clip => _selectedVideoClipIds.Contains(clip.ClipId));

    public bool IsAudioClipSelected(Guid clipId) => _selectedAudioClipIds.Contains(clipId);
    public bool HasSelectedVideoClip => _selectedVideoClipIds.Count > 0;
    public bool HasSelectedAudioClip => _selectedAudioClipIds.Count > 0;
    public bool HasAnySelectedClip => _selectedVideoClipIds.Count > 0 || _selectedAudioClipIds.Count > 0;

    // Permission to follow existing links. Detached tracks have no video owner.
    public bool IsAudioLinked => !IsFrameGridMode && CurrentDraft.IsAudioLinked;

    public string UnlinkSoundLabel => ResourceService.GetString("EditTimeline_UnlinkAudio");
    public string LinkSoundLabel => ResourceService.GetString("EditTimeline_LinkAudio");
    public string ResetTimelineLabel => ResourceService.GetString("EditTimeline_ResetAllEdits");

    private TimelineEditResult ChangeAudioBinding(bool link)
    {
        var video = EffectiveVideoClips;
        var audio = EffectiveAudioClips;
        if (!link)
        {
            return TimelineProjection.UnlinkClips(
                video, audio, _selectedVideoClipIds, _selectedAudioClipIds, _selectedVideoClipId, _selectedAudioClipId);
        }

        if (_selectedVideoClipIds.Count != 1)
            return new TimelineEditResult(video, audio, null, null, 0, Changed: false);

        Guid id = _selectedVideoClipIds.First();
        var group = TimelineProjection.GetLogicalClipMembers(video, id);
        var projection = CurrentTimelineProjection;
        if (group.Count == 0)
            return new TimelineEditResult(video, audio, null, null, 0, Changed: false);

        long start = projection.FindVideoClip(group[0].ClipId)!.Value.TimelineStartUs;
        long end = projection.FindVideoClip(group[^1].ClipId)!.Value.TimelineEndUs;
        var matching = projection.AudioClips
            .Where(a => a.TimelineStartUs >= start && a.TimelineEndUs <= end &&
                        !a.Clip.LinkedVideoClipId.HasValue && !a.Clip.IsSilenceSpacer)
            .Select(a => a.Clip.ClipId)
            .ToHashSet();
        return TimelineProjection.LinkVideoAndAudioClips(video, audio, id, matching);
    }

    public bool CanUnlinkSound => !IsFrameGridMode && !IsExportInProgress && HasAnySelectedClip && ChangeAudioBinding(false).Changed;
    public bool CanLinkSound => !IsFrameGridMode && !IsExportInProgress && HasSelectedVideoClip && ChangeAudioBinding(true).Changed;
    public bool CanToggleAudioLink => CanUnlinkSound || CanLinkSound;

    [RelayCommand]
    public void UnlinkSound()
    {
        if (CanUnlinkSound)
            CommitBinding(ChangeAudioBinding(false));
    }

    [RelayCommand]
    public void LinkSound()
    {
        if (CanLinkSound)
            CommitBinding(ChangeAudioBinding(true));
    }

    /// <summary>
    /// Ctrl+L 快捷切换音画联动状态（已联动时解除联动，可联动时关联同范围音频）。
    /// </summary>
    [RelayCommand]
    public void ToggleAudioLink()
    {
        if (CanUnlinkSound)
            UnlinkSound();
        else if (CanLinkSound)
            LinkSound();
    }

    private void CommitBinding(TimelineEditResult edit)
    {
        _host.RequestStopPlayback();
        CommitTimelineClipEdit(edit with { NextPlayheadTimelineUs = _playheadEffectiveUs });
    }

    public void CommitReorderAudioClip(Guid id, int index, long startUs)
    {
        if (IsFrameGridMode || IsExportInProgress)
            return;
        var audio = EffectiveAudioClips;
        var target = CurrentTimelineProjection.FindAudioClip(id);
        if (target is not { } hit || hit.Clip.LinkedVideoClipId.HasValue)
            return;

        var edit = TimelineProjection.ReorderAudioClip(EffectiveVideoClips, audio, id, index);
        if (index == hit.Index)
        {
            long left = hit.Index == 0 ? 0 : CurrentTimelineProjection.AudioClips[hit.Index - 1].TimelineEndUs;
            long right = hit.Index + 1 < audio.Count
                ? CurrentTimelineProjection.AudioClips[hit.Index + 1].TimelineStartUs - hit.DurationUs
                : Math.Max(0, EffectiveTimelineDurationUs - 1);
            if (right < left)
                return;
            long start = Math.Clamp(startUs, left, right);
            if (start == hit.TimelineStartUs)
                return;
            edit = new TimelineEditResult(
                EffectiveVideoClips,
                audio.SetItem(hit.Index, hit.Clip with { FixedStartUs = start }),
                null,
                id,
                start,
                Changed: true);
        }

        if (edit.Changed)
            CommitBinding(edit);
    }

    public bool ShowClipTrimInspector =>
        !IsFrameGridMode && HasEffectiveMotionVideo && (_selectedVideoClipIds.Count == 1 || CanResetTrimRange);

    public bool CanResetTrimRange =>
        CurrentDraft.HasModifiedTimelineClips(CurrentDocument);

    public ImmutableList<TimelineVideoClip> EffectiveVideoClips
    {
        get
        {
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
            if (CurrentDraft.VideoClips.Count > 0 || CurrentDraft.AudioClips.Count > 0 || CurrentDraft.AudioTrackExplicitlyCleared)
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
            return proj.EffectiveVideoDurationUs > 0L ? proj.EffectiveVideoDurationUs : TotalDurationUs;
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
        _host.HasEffectiveLivePhoto &&
        EffectiveTimelineDurationUs > 0L &&
        (EffectiveTimelineDurationUs < 500_000L || EffectiveTimelineDurationUs > 4_000_000L);

    public string LiveDurationAdvisoryTooltip => HasLiveDurationAdvisory
        ? ResourceService.Format("EditTimeline_LiveDurationAdvisoryFmt", EffectiveTimelineDurationUs / 1_000_000.0)
        : string.Empty;

    public bool HasModifiedTimelineClips => CurrentDraft.HasModifiedTimelineClips(CurrentDocument);

    public bool HasAnyStaticVideoClips =>
        HasDocument && EffectiveVideoClips.Any(c => c.IsStatic || c.FrameImagePath is not null);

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
            if (HasTransferredFrames)
                return CanDeleteSelectedFrameSlices;
            if (_selectedVideoClipIds.Count > 0)
            {
                var selected = _selectedVideoClipIds
                    .SelectMany(id => TimelineProjection.GetLogicalClipMembers(EffectiveVideoClips, id))
                    .Select(clip => clip.ClipId)
                    .ToHashSet();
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
            if (IsFrameGridMode || !HasDocument || !HasEffectiveMotionVideo || IsExportInProgress || EffectiveAudioClips.Count == 0)
                return false;
            var target = ResolveTargetAudioClip();
            return target != null && !target.IsSilenceSpacer;
        }
    }

    public bool IsTargetAudioClipMuted => ResolveTargetAudioClip()?.IsMuted == true;

    public bool CanSplitAudioClipAtPlayhead
    {
        get
        {
            if (IsFrameGridMode || !HasDocument || !HasEffectiveMotionVideo || IsExportInProgress)
                return false;
            var target = ResolveTargetAudioClip();
            if (target == null)
                return false;
            return TimelineProjection.CanSplitAt(
                EffectiveVideoClips,
                EffectiveAudioClips,
                _playheadEffectiveUs,
                IsAudioLinked,
                selectedAudioClipId: target.ClipId);
        }
    }

    public bool CanDeleteSelectedAudioClip
    {
        get
        {
            if (IsFrameGridMode || !HasDocument || !HasEffectiveMotionVideo || IsExportInProgress || EffectiveAudioClips.Count == 0)
                return false;

            if (_selectedAudioClipIds.Count > 1)
            {
                var linkedV = EffectiveAudioClips
                    .Where(a => _selectedAudioClipIds.Contains(a.ClipId) && a.LinkedVideoClipId.HasValue)
                    .Select(a => a.LinkedVideoClipId!.Value)
                    .ToHashSet();
                return linkedV.Count == 0 || EffectiveVideoClips.Count(v => !linkedV.Contains(v.ClipId)) >= 1;
            }

            var target = ResolveTargetAudioClip();
            if (target == null)
                return false;
            if (target.LinkedVideoClipId is Guid lv && EffectiveVideoClips.Any(v => v.ClipId == lv))
                return EffectiveVideoClips.Count > 1;
            return true;
        }
    }

    public bool CanEditExportAudio => HasDocument && !_host.IsSelectedPairIncomplete && HasEffectiveMotionVideo;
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
        if (_previewVolumePercent == clamped)
            return;
        _previewVolumePercent = clamped;
        OnPropertyChanged(nameof(DraftVolumePercent));
        OnPropertyChanged(nameof(DraftVolumePercentText));
        OnPropertyChanged(nameof(IsEffectiveTimelineAudioMuted));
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
            OnPropertyChanged(nameof(IsEffectiveTimelineAudioMuted));
            return;
        }
        _draftStore.Commit(CurrentDraft.WithAudio(clamped, removeAudio));
        NotifyTimelineVisualChanged();
    }

    public bool HasEditableTimelineAudio =>
        CanEditExportAudio && !IsExportInProgress && EffectiveAudioClips.Any(clip => !clip.IsSilenceSpacer);

    public bool IsEffectiveTimelineAudioMuted
    {
        get
        {
            if (DraftRemoveAudio || DraftVolumePercent == 0)
                return true;

            if (!HasEditableTimelineAudio)
                return false;

            bool hasNonSpacer = false;
            foreach (var projected in CurrentTimelineProjection.AudioClips)
            {
                var clip = projected.Clip;
                if (clip.IsSilenceSpacer)
                    continue;
                hasNonSpacer = true;
                if (!clip.IsMuted && clip.VolumePercent > 0)
                    return false;
            }

            return hasNonSpacer;
        }
    }

    public bool CanAdjustTimelineVolume =>
        HasEditableTimelineAudio &&
        (IsFrameGridMode || DraftRemoveAudio || _selectedAudioClipIds.Count == 0 || TimelineVolumeClipId.HasValue);

    public Guid? TimelineVolumeClipId =>
        !IsFrameGridMode && !DraftRemoveAudio && _selectedAudioClipIds.Count == 1 &&
        ResolveTargetAudioClip() is { IsSilenceSpacer: false } target
            ? target.ClipId
            : null;

    public int TimelineVolumePercent => TimelineVolumeClipId.HasValue
        ? (ResolveTargetAudioClip() is { IsMuted: false } clip ? clip.VolumePercent : 0)
        : (DraftRemoveAudio ? 0 : DraftVolumePercent);

    public string TimelineVolumeLabel => ResourceService.GetString(
        TimelineVolumeClipId.HasValue ? "EditTimeline_VolumeClipLabel" : "EditTimeline_VolumeOverallLabel");

    public string CompactVolumeLabel => ResourceService.GetString(
        TimelineVolumeClipId.HasValue ? "EditTimeline_VolumeClipCompact" : "EditTimeline_VolumeOverallCompact");

    public string VolumeActionHint => CanAdjustTimelineVolume
        ? ResourceService.Format("EditTimeline_VolumeHintActiveFmt", TimelineVolumeLabel, TimelineVolumePercent)
        : IsExportInProgress
            ? ResourceService.GetString("EditTimeline_VolumeHintExportLocked")
            : !HasEditableTimelineAudio
                ? ResourceService.GetString("EditTimeline_VolumeHintNoAudio")
                : ResourceService.GetString("EditTimeline_VolumeHintSelectOne");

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
                .Select(clip => clip.ClipId)
                .ToHashSet();
            foreach (var clip in audioClips)
            {
                if (clip.LinkedVideoClipId is Guid id && owners.Contains(id))
                    next = TimelineProjection.SetAudioClipVolume(next, clip.ClipId, percent);
            }
        }
        else
        {
            next = TimelineProjection.SetAudioClipVolume(next, audioClipId.Value, percent);
        }

        if (!ReferenceEquals(audioClips, next))
        {
            _host.RequestStopPlayback();
            _draftStore.Commit(CurrentDraft.WithTimelineClips(
                EffectiveVideoClips,
                next,
                audioTrackExplicitlyCleared: ComputeAudioExplicitlyCleared(EffectiveAudioClips, next)));
        }
    }

    public string DeleteSelectedClipButtonLabel =>
        !EffectiveVideoClips.Select(clip => clip.LogicalClipId).Distinct().Skip(1).Any()
            ? ResourceService.GetString("EditTimeline_DeleteClipNeedSplit")
            : ResourceService.GetString("EditTimeline_DeleteClipTooltip");

    public string PlaybackFrameText =>
        ResourceService.Format("EditPage_PlaybackFrameFmt", TimelineFrameReadoutCurrentText);

    public string TimelineFrameReadoutLabelText => ResourceService.GetString("EditTimeline_ReadoutFrameLabel");
    public string TimelineTotalDurationLabelText => ResourceService.GetString("EditTimeline_ReadoutTotalLabel");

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
            : HasAnySelectedClip);

    public string TimelineSelectionPillPrefixText
    {
        get
        {
            if (!HasTimelineSelectionPill)
                return string.Empty;

            if (IsFrameGridMode && _selectedFrameSliceIndices.Count > 1)
                return ResourceService.GetString("EditTimeline_SelPrefixSelected");

            var proj = GetTelemetryTimelineProjection();
            if (_selectedVideoClipIds.Count > 1)
                return ResourceService.Format("EditTimeline_SelPrefixClipsCountFmt", _selectedVideoClipIds.Count);

            if (_selectedVideoClipId.HasValue)
            {
                var vc = proj.FindVideoClip(_selectedVideoClipId.Value);
                if (vc.HasValue)
                {
                    var groups = proj.VideoClips.Select(v => v.Clip.LogicalClipId).Distinct().ToList();
                    string fracSuffix = groups.Count > 1 ? $" {groups.IndexOf(vc.Value.Clip.LogicalClipId) + 1}/{groups.Count}" : string.Empty;
                    return (vc.Value.Clip.Original?.Kind ?? vc.Value.Clip.Kind) switch
                    {
                        TimelineClipKind.FreezeFrame => ResourceService.GetString("EditTimeline_SelPrefixFreeze") + fracSuffix,
                        TimelineClipKind.ExternalImage => ResourceService.GetString("EditTimeline_SelPrefixImage") + fracSuffix,
                        TimelineClipKind.ExternalVideo => ResourceService.GetString("EditTimeline_SelPrefixVideo") + fracSuffix,
                        _ => groups.Count > 1
                            ? ResourceService.GetString("EditTimeline_SelPrefixClip") + fracSuffix
                            : ResourceService.GetString("EditTimeline_SelPrefixVideoClip")
                    };
                }
            }

            if (_selectedAudioClipIds.Count > 1)
                return ResourceService.Format("EditTimeline_SelPrefixAudioCountFmt", _selectedAudioClipIds.Count);

            if (_selectedAudioClipId.HasValue)
            {
                var ac = proj.FindAudioClip(_selectedAudioClipId.Value);
                if (ac.HasValue)
                {
                    return proj.AudioClips.Count > 1
                        ? ResourceService.Format("EditTimeline_SelPrefixAudioIndexFmt", ac.Value.Index + 1)
                        : ResourceService.GetString("EditTimeline_SelPrefixAudio");
                }
            }

            return string.Empty;
        }
    }

    public string TimelineSelectionPillMetricsText
    {
        get
        {
            if (!HasTimelineSelectionPill)
                return string.Empty;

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
                return ResourceService.Format("EditTimeline_SelMetricsFramesDurationFmt", validCount, sumUs / 1_000_000.0);
            }

            if (_selectedVideoClipIds.Count > 0)
            {
                var groups = proj.VideoClips
                    .Where(p => _selectedVideoClipIds.Contains(p.Clip.ClipId))
                    .Select(p => p.Clip.LogicalClipId)
                    .ToHashSet();
                var idxSet = new HashSet<int>();
                long sumUs = 0L;
                for (int i = 0; i < proj.VideoClips.Count; i++)
                {
                    if (groups.Contains(proj.VideoClips[i].Clip.LogicalClipId))
                    {
                        idxSet.Add(proj.VideoClips[i].Index);
                        sumUs += proj.VideoClips[i].DurationUs;
                    }
                }
                int frames = slices.Count(s => idxSet.Contains(s.ClipIndex));
                return ResourceService.Format("EditTimeline_SelMetricsFramesDurationFmt", frames, sumUs / 1_000_000.0);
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
                    string muteTag = ac.Value.Clip.IsMuted
                        ? ResourceService.GetString("EditTimeline_SelMetricsMutedSuffix")
                        : string.Empty;
                    return $"{durSec:F2}s{muteTag}";
                }
            }

            return string.Empty;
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

    public string TimelineSelectionLabel
    {
        get
        {
            if (HasMultiFrameSliceSelection || HasTransferredFrames)
                return ResourceService.Format("EditTimeline_SelFramesCountFmt", _selectedFrameSliceIndices.Count);
            return !IsFrameGridMode ? TimelineSelectionPillPrefixText : string.Empty;
        }
    }

    public string TimelineToolbarSelectionText =>
        !IsFrameGridMode && HasTimelineSelectionPill && !HasTransferredFrames
            ? $"{TimelineSelectionLabel} · {TimelineSelectionPillMetricsText}"
            : TimelineSelectionLabel;

    public bool HasTrimDraft => HasModifiedTimelineClips;

    public bool CanEditTrim =>
        HasDocument && !_host.IsSelectedPairIncomplete && HasEffectiveMotionVideo && HasTimelineFrames && TotalDurationUs > 0;

    private (long Start, long End) InspectorClipBounds
    {
        get
        {
            var projection = GetTelemetryTimelineProjection();
            if (_selectedVideoClipId is not Guid id || projection.FindVideoClip(id) is not { } selected)
                return (0L, EffectiveTimelineDurationUs);
            var group = selected.Clip.LogicalClipId;
            return (projection.VideoClips.First(p => p.Clip.LogicalClipId == group).TimelineStartUs,
                    projection.VideoClips.Last(p => p.Clip.LogicalClipId == group).TimelineEndUs);
        }
    }

    public string TrimSummaryText
    {
        get
        {
            var (start, end) = InspectorClipBounds;
            return $"{start / 1e6:F2}s → {end / 1e6:F2}s";
        }
    }

    public string TrimDurationText
    {
        get
        {
            var (start, end) = InspectorClipBounds;
            return $"{(end - start) / 1e6:F2}s";
        }
    }

    // ══════════════════════════════════════════════════════════════
    //  片段选择、寻址与操作命令
    // ══════════════════════════════════════════════════════════════

    private void SelectClipAtCurrentTime()
    {
        var clips = CurrentTimelineProjection.VideoClips;
        if (clips.Count == 0)
            return;
        var hit = clips.FirstOrDefault(c => c.TimelineEndUs > _playheadEffectiveUs);
        SelectVideoClip((hit.Clip ?? clips[^1].Clip).ClipId);
    }

    public void SelectVideoClip(Guid? clipId, bool additive = false, bool range = false)
    {
        DropTransferredSelection();
        if (!clipId.HasValue)
        {
            ClearClipSelection();
            return;
        }

        var members = TimelineProjection.GetLogicalClipMembers(EffectiveVideoClips, clipId.Value);
        if (members.Count == 0)
            return;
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
                    Guid vid = proj.VideoClips[i].Clip.ClipId;
                    var group = TimelineProjection.GetLogicalClipMembers(EffectiveVideoClips, vid);
                    if (!_selectedVideoClipIds.Add(group[0].ClipId))
                        continue;
                    var groupIds = group.Select(clip => clip.ClipId).ToHashSet();
                    var linkedA = audios.FirstOrDefault(a => !a.IsSilenceSpacer &&
                        a.LinkedVideoClipId is Guid id && groupIds.Contains(id));
                    if (linkedA != null)
                        _selectedAudioClipIds.Add(linkedA.ClipId);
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
                if (linkedA != null)
                    _selectedAudioClipIds.Remove(linkedA.ClipId);
                _selectedVideoClipId = _selectedVideoClipIds.Count > 0 ? _selectedVideoClipIds.First() : null;
                _selectedAudioClipId = _selectedAudioClipIds.Count > 0 ? _selectedAudioClipIds.First() : null;
            }
            else
            {
                _selectedVideoClipIds.Add(clipId.Value);
                var linkedA = audios.FirstOrDefault(a => a.LinkedVideoClipId is Guid id && owners.Contains(id) && !a.IsSilenceSpacer);
                if (linkedA != null)
                    _selectedAudioClipIds.Add(linkedA.ClipId);
                _selectedVideoClipId = clipId.Value;
                _videoSelectionAnchorClipId = clipId.Value;
                if (linkedA != null)
                    _selectedAudioClipId = linkedA.ClipId;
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

        NotifyClipBindingsChanged();
    }

    public void SelectAudioClip(Guid? audioClipId, bool additive = false, bool range = false)
    {
        DropTransferredSelection();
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

        NotifyClipBindingsChanged();
    }

    public void ClearClipSelection()
    {
        DropTransferredSelection();
        if (!_selectedVideoClipId.HasValue && !_selectedAudioClipId.HasValue &&
            _selectedVideoClipIds.Count == 0 && _selectedAudioClipIds.Count == 0)
        {
            return;
        }
        _selectedVideoClipId = null;
        _selectedAudioClipId = null;
        _selectedVideoClipIds.Clear();
        _selectedAudioClipIds.Clear();
        _videoSelectionAnchorClipId = null;
        _audioSelectionAnchorClipId = null;
        NotifyClipBindingsChanged();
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
    }

    private Guid GetGroupAnchor(Guid clipId) =>
        TimelineProjection.GetLogicalClipMembers(EffectiveVideoClips, clipId).FirstOrDefault()?.ClipId ?? clipId;

    public void SeekEffectiveTimelineUs(
        long effectiveUs,
        bool emitPreview = true,
        bool snapToFrameBoundary = true,
        bool snapToNearestFrameStart = false)
    {
        DropTransferredSelection();
        var proj = CurrentTimelineProjection;
        long videoEndUs = Math.Max(0L, proj.EffectiveVideoDurationUs > 0L ? proj.EffectiveVideoDurationUs : TotalDurationUs);
        long clamped = Math.Clamp(effectiveUs, 0L, videoEndUs);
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

        if (nextEffUs == _playheadEffectiveUs &&
            nextFrameEndUs == _playheadEffectiveFrameEndUs &&
            !IsTimelinePlaying &&
            !(emitPreview && _host.Cover.ShowingCover))
        {
            return;
        }

        if (emitPreview)
            _host.Cover.SetShowingCover(false, notify: false);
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
                    _host.RequestCanvasPreview(new CanvasPreviewRequest(CanvasPreviewKind.StaticImagePath, imagePath, ResetTransform: false));
            }
            else if (mapped.Value.Clip.Kind == TimelineClipKind.ExternalVideo &&
                     !string.IsNullOrWhiteSpace(mapped.Value.Clip.AssetPath) &&
                     File.Exists(mapped.Value.Clip.AssetPath))
            {
                _playheadTimestampUs = mapped.Value.SourceUs;
                if (emitPreview)
                {
                    _host.RequestCanvasPreview(new CanvasPreviewRequest(
                        CanvasPreviewKind.ExternalVideoFrame,
                        mapped.Value.Clip.AssetPath,
                        FrameIndex: -1,
                        ResetTransform: false,
                        TimestampUs: mapped.Value.SourceUs));
                }
            }
            else if (mapped.Value.SourceFrameIndex >= 0 && mapped.Value.SourceFrameIndex < TimelineFrames.Count)
            {
                _playheadFrameIndex = mapped.Value.SourceFrameIndex;
                _playheadTimestampUs = TimelineFrames[mapped.Value.SourceFrameIndex].TimestampUs;
                if (emitPreview)
                    EmitCanvasPreviewForFrame(TimelineFrames[mapped.Value.SourceFrameIndex]);
            }
        }

        TimelineFrame? nextTarget = PlayheadTimelineFrame;
        if (!ReferenceEquals(SelectedTimelineFrame, nextTarget))
            SelectedTimelineFrame = nextTarget;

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
        OnPropertyChanged(nameof(CanSplitAudioClipAtPlayhead));
        OnPropertyChanged(nameof(CanDeleteSelectedAudioClip));
        NotifyTimelineAudioControls();
        NotifyTimelineTelemetryChanged();
        NotifyTimelineVisualChanged();
    }

    public void StepEffectiveFrame(int delta)
    {
        if (delta == 0 || !HasEffectiveMotionVideo)
            return;

        MarkPlayheadMovedByUser();
        var proj = CurrentTimelineProjection;
        long[] pts = GetCachedTimelineFrameStartUs();
        double fps = EffectiveTimelineFps;
        var slices = proj.ComputeEffectiveFrameSlices(pts, TotalDurationUs, fps);
        if (slices.Count == 0)
            return;

        int curIdx = FindCurrentEffectiveSliceIndex(slices);
        if (curIdx < 0)
            curIdx = 0;

        int nextIdx = Math.Clamp(curIdx + delta, 0, slices.Count - 1);
        SeekEffectiveTimelineUs(slices[nextIdx].TimelineStartUs, emitPreview: true, snapToFrameBoundary: true);
    }

    [RelayCommand]
    public void SplitAtPlayhead()
    {
        if (!CanSplitAtPlayhead)
            return;

        _host.RequestStopPlayback();
        var res = TimelineProjection.SplitAt(
            EffectiveVideoClips,
            EffectiveAudioClips,
            _playheadEffectiveUs,
            IsAudioLinked,
            _selectedAudioClipId);

        if (res.Changed)
            CommitTimelineClipEdit(res);
    }

    [RelayCommand]
    public void SplitAudioClipAtPlayhead()
    {
        if (!CanSplitAudioClipAtPlayhead)
            return;
        var target = ResolveTargetAudioClip();
        if (target == null)
            return;

        _host.RequestStopPlayback();
        var res = TimelineProjection.SplitAt(
            EffectiveVideoClips,
            EffectiveAudioClips,
            _playheadEffectiveUs,
            IsAudioLinked,
            selectedAudioClipId: target.ClipId);

        if (res.Changed)
            CommitTimelineClipEdit(res);
    }

    [RelayCommand]
    public void TrimClipStartToPlayhead()
    {
        if (!CanTrimClipStartToPlayhead)
            return;

        _host.RequestStopPlayback();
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

        _host.RequestStopPlayback();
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
        if (HasTransferredFrames)
        {
            DeleteSelectedFrameSlices();
            return;
        }

        _host.RequestStopPlayback();
        var videos = EffectiveVideoClips;
        var audios = EffectiveAudioClips;

        if (_selectedVideoClipIds.Count > 1)
        {
            var multiVRes = TimelineProjection.RippleDeleteVideoClips(videos, audios, _selectedVideoClipIds, IsAudioLinked);
            if (multiVRes.Changed)
                CommitTimelineClipEdit(multiVRes);
            return;
        }

        if (_selectedVideoClipIds.Count == 0 && _selectedAudioClipIds.Count > 1)
        {
            var multiARes = TimelineProjection.RippleDeleteAudioClips(videos, audios, _selectedAudioClipIds);
            if (multiARes.Changed)
                CommitTimelineClipEdit(multiARes);
            return;
        }

        if (_selectedAudioClipId.HasValue && !_selectedVideoClipId.HasValue)
        {
            var aRes = TimelineProjection.RippleDeleteAudioClip(videos, audios, _selectedAudioClipId.Value);
            if (aRes.Changed)
                CommitTimelineClipEdit(aRes);
            return;
        }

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
    public void DeleteSelectedAudioClip()
    {
        if (!CanDeleteSelectedAudioClip)
            return;

        _host.RequestStopPlayback();
        var videos = EffectiveVideoClips;
        var audios = EffectiveAudioClips;

        if (_selectedAudioClipIds.Count > 1)
        {
            var multiRes = TimelineProjection.RippleDeleteAudioClips(videos, audios, _selectedAudioClipIds);
            if (multiRes.Changed)
                CommitTimelineClipEdit(multiRes);
            return;
        }

        var target = ResolveTargetAudioClip();
        if (target == null)
            return;

        var res = TimelineProjection.RippleDeleteAudioClip(videos, audios, target.ClipId);
        if (res.Changed)
            CommitTimelineClipEdit(res);
    }

    [RelayCommand]
    public void ToggleMuteSelectedAudioClip()
    {
        if (IsFrameGridMode || !CanToggleMuteSelectedAudioClip)
            return;

        var target = ResolveTargetAudioClip();
        if (target == null)
            return;

        var audios = EffectiveAudioClips;
        var selectedOwners = new HashSet<Guid>(_selectedVideoClipIds);
        if (target.LinkedVideoClipId is Guid owner)
            selectedOwners.Add(owner);

        var owners = selectedOwners
            .SelectMany(id => TimelineProjection.GetLogicalClipMembers(EffectiveVideoClips, id))
            .Select(clip => clip.ClipId)
            .ToHashSet();

        var targets = audios
            .Where(clip => !clip.IsSilenceSpacer &&
                           (_selectedAudioClipIds.Contains(clip.ClipId) ||
                            clip.ClipId == target.ClipId ||
                            (clip.LinkedVideoClipId is Guid id && owners.Contains(id))))
            .ToHashSet();
        if (targets.Count == 0)
            return;

        bool mute = targets.Any(clip => !clip.IsMuted);
        var next = audios.Select(clip => targets.Contains(clip) ? clip with { IsMuted = mute } : clip).ToImmutableList();

        _host.RequestStopPlayback();
        CommitTimelineClipEdit(new TimelineEditResult(
            EffectiveVideoClips, next, _selectedVideoClipId, target.ClipId, _playheadEffectiveUs, Changed: true));
    }

    [RelayCommand]
    public void InsertFreezeFrameClipAtPlayhead()
    {
        if (!HasDocument || !HasEffectiveMotionVideo || TimelineFrames.Count == 0)
            return;

        _host.RequestStopPlayback();
        int frameIdx = Math.Clamp(_playheadFrameIndex >= 0 ? _playheadFrameIndex : 0, 0, TimelineFrames.Count - 1);
        var active = CurrentTimelineProjection.VideoClips.FirstOrDefault(c => c.TimelineEndUs > _playheadEffectiveUs);
        var freezeClip = active.Clip?.DisplayImagePath is { } image
            ? TimelineVideoClip.CreateExternalImage(image, 500_000L)
            : TimelineVideoClip.CreateFreezeFrame(frameIdx, durationUs: 500_000L);
        var res = TimelineProjection.InsertStaticClipAt(
            EffectiveVideoClips, EffectiveAudioClips, _playheadEffectiveUs, freezeClip, IsAudioLinked);

        if (!res.Changed)
            return;
        if (IsFrameGridMode)
            CommitFrameEdit(res);
        else
            CommitTimelineClipEdit(res);
    }

    [RelayCommand]
    public async Task InsertExternalImageClipAtPlayheadAsync()
    {
        if (!HasDocument || !HasEffectiveMotionVideo)
            return;

        _host.RequestStopPlayback();
        string? picked = await FilePickerService.Instance.PickFileAsync(
            ResourceService.GetString("EditPage_PickerInsertImageTitle"),
            [new FilePickerFileType(ResourceService.GetString("EditPage_PickerFilterImages"))
            {
                Patterns = ["*.jpg", "*.jpeg", "*.png", "*.bmp", "*.webp", "*.heic"]
            }]);
        if (string.IsNullOrWhiteSpace(picked) || !File.Exists(picked))
            return;

        var imgClip = TimelineVideoClip.CreateExternalImage(picked, durationUs: 500_000L);
        var res = TimelineProjection.InsertStaticClipAt(
            EffectiveVideoClips, EffectiveAudioClips, _playheadEffectiveUs, imgClip, IsAudioLinked);

        if (!res.Changed)
            return;
        if (IsFrameGridMode)
            CommitFrameEdit(res);
        else
            CommitTimelineClipEdit(res);
    }

    [RelayCommand]
    public async Task InsertExternalVideoClipAtPlayheadAsync()
    {
        if (!HasDocument || !HasEffectiveMotionVideo)
            return;

        _host.RequestStopPlayback();
        string? picked = await FilePickerService.Instance.PickFileAsync(
            ResourceService.GetString("EditPage_PickerSpliceVideoTitle"),
            [new FilePickerFileType(ResourceService.GetString("EditPage_PickerFilterVideos"))
            {
                Patterns = ["*.mp4", "*.mov", "*.m4v"]
            }]);
        if (string.IsNullOrWhiteSpace(picked) || !File.Exists(picked))
            return;

        await InsertVideoAtAsync(picked, _playheadEffectiveUs);
    }

    public async Task InsertVideoAtAsync(string picked, long atUs)
    {
        if (IsExportInProgress || !HasEffectiveMotionVideo)
            return;

        _host.RequestStopPlayback();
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

        if (!ReferenceEquals(document, CurrentDocument) || !ReferenceEquals(before, CurrentDraft))
            return;
        if (durUs <= 0)
        {
            _host.Output.NotifyGuardError(ResourceService.GetString("EditPage_GuardCannotReadVideo"));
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

        if (!res.Changed)
            return;
        if (IsFrameGridMode)
            CommitFrameEdit(res);
        else
            CommitTimelineClipEdit(res);
    }

    [RelayCommand]
    public async Task ReplaceMotionWithImagesAsync()
    {
        if (!HasDocument || IsExportInProgress)
            return;

        IReadOnlyList<string> picked = await FilePickerService.Instance.PickFilesAsync(
            ResourceService.GetString("EditPage_PickerReplaceMotionImagesTitle"),
            [new FilePickerFileType(ResourceService.GetString("EditPage_PickerFilterImages"))
            {
                Patterns = ["*.jpg", "*.jpeg", "*.heic", "*.heif", "*.png", "*.webp", "*.bmp"]
            }]);

        await ApplyImageMotionAsync(picked);
    }

    public async Task ApplyImageMotionAsync(IReadOnlyList<string> picked)
    {
        if (picked.Count < 2 || !HasDocument || IsExportInProgress)
            return;

        var doc = CurrentDocument;
        if (!await _host.ValidateIncomingImagesAsync(picked) || !ReferenceEquals(CurrentDocument, doc))
            return;

        string? missing = picked.FirstOrDefault(path => !File.Exists(path));
        if (missing != null)
        {
            ShowFrameImageUnavailable(missing);
            return;
        }

        _host.RequestStopPlayback();
        var sortedPaths = picked
            .Where(File.Exists)
            .OrderBy(p => Path.GetFileName(p), EditTimingViewModel.FrameNameComparer)
            .ToList();
        if (sortedPaths.Count < 2)
            return;

        const long defaultDurUs = 100_000L;
        Guid sequenceGroup = Guid.NewGuid();
        var clips = sortedPaths
            .Select(p => TimelineVideoClip.CreateExternalImage(p, defaultDurUs) with { EditGroupId = sequenceGroup })
            .ToImmutableList();

        var before = CurrentDraft;
        var prepared = await _host.Cover.PreserveCoverForMotionChangeAsync();
        if (prepared == null || !ReferenceEquals(before, CurrentDraft))
            return;

        var nextDraft = prepared
            .WithOriginalVideo()
            .WithTimelineClips(clips, ImmutableList<TimelineAudioClip>.Empty, audioTrackExplicitlyCleared: false);
        _draftStore.Commit(nextDraft);

        SetLoopPlaybackSilent(true);
        _selectedFrameSliceIndices.Clear();
        IsFrameGridMode = true;
        _playheadEffectiveFrameEndUs = -1;
        SeekEffectiveTimelineUs(0L, emitPreview: true);
        _host.NotifyDocumentMetadataAndLayoutChanged();
        _host.Output.RefreshOutputSummary();
        NotifyTimelineVisualChanged();
    }

    [RelayCommand]
    public async Task ResetAllTimelineClipsAsync()
    {
        if (!HasDocument || !HasEffectiveMotionVideo)
            return;

        var draft = CurrentDraft;
        bool confirmed = await _dialogService.ConfirmResetTimelineAsync();
        if (!confirmed || !ReferenceEquals(draft, CurrentDraft))
            return;

        _host.RequestStopPlayback();
        ClearClipSelection();
        var reset = CurrentDraft
            .WithResetTimelineClips()
            .WithAudio(100, false);

        if (CurrentDraft.Position is { } previous)
        {
            var mapping = _host.Cover.GetEffectiveCoverMapping();
            long? restoredTime = mapping is { SourceFrameIndex: >= 0 } original &&
                                 original.SourceFrameIndex < _cachedFrameStartUs.Length
                ? _cachedFrameStartUs[original.SourceFrameIndex]
                : null;
            reset = reset with
            {
                Position = new(restoredTime, previous.FollowsFrame &&
                    restoredTime.HasValue && reset.SelectedCoverFrameIndex.HasValue)
            };
        }

        _draftStore.Commit(reset);
        SeekEffectiveTimelineUs(0L, emitPreview: true);
    }

    /// <summary>
    /// 重置片段级裁剪与时间轴片段改动。
    /// </summary>
    [RelayCommand]
    public void ResetTrimRange()
    {
        if (!HasDocument)
            return;

        _host.RequestStopPlayback();
        ClearClipSelection();

        var reset = CurrentDraft.WithResetTimelineClips();
        if (CurrentDraft.Position is { } previous)
        {
            var mapping = _host.Cover.GetEffectiveCoverMapping();
            long? restoredTime = mapping is { SourceFrameIndex: >= 0 } original &&
                                 original.SourceFrameIndex < _cachedFrameStartUs.Length
                ? _cachedFrameStartUs[original.SourceFrameIndex]
                : null;
            reset = reset with
            {
                Position = new(restoredTime, previous.FollowsFrame &&
                    restoredTime.HasValue && reset.SelectedCoverFrameIndex.HasValue)
            };
        }

        _draftStore.Commit(reset);
        var cover = TimelineFrames.FirstOrDefault(f => f.IsStillPhoto) ?? TimelineFrames.FirstOrDefault();
        if (cover != null)
            SelectTimelineFrameProgrammatically(cover);
        else
            SeekEffectiveTimelineUs(0L, emitPreview: true);
    }

    // ══════════════════════════════════════════════════════════════
    //  边缘拖拽裁剪（延迟波纹）与片段排序
    // ══════════════════════════════════════════════════════════════

    public void BeginClipEdgeTrim()
    {
        _host.RequestStopPlayback();
        _trimBaselineVideos = EffectiveVideoClips;
        _trimBaselineAudios = EffectiveAudioClips;
        _liveTrimPreviewVideos = _trimBaselineVideos;
        _liveTrimPreviewAudios = _trimBaselineAudios;
        _cachedLiveTrimProjection = null;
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
            IsAudioLinked,
            sourceFrameStartUs: GetCachedTimelineFrameStartUs());

        _liveTrimPreviewVideos = res.VideoClips;
        _liveTrimPreviewAudios = res.AudioClips;
        _cachedLiveTrimProjection = TimelineProjection.Build(_liveTrimPreviewVideos, _liveTrimPreviewAudios);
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
                Guid? linkedAudioId = _trimBaselineAudios.FirstOrDefault(a => a.LinkedVideoClipId == clipId)?.ClipId;
                _liveEdgeTrimState = new LiveEdgeTrimState(
                    clipId, linkedAudioId, IsAudioPrimary: false, isStartEdge,
                    appliedDeltaUs, basePc.Value.TimelineEndUs, previewEdgeTimelineUs, previewSourceUs);
                EmitClipPreview(nextClip, previewSourceUs);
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
            _trimBaselineVideos, _trimBaselineAudios, audioClipId, isStartEdge, deltaUs);

        _liveTrimPreviewVideos = res.VideoClips;
        _liveTrimPreviewAudios = res.AudioClips;
        _cachedLiveTrimProjection = TimelineProjection.Build(_liveTrimPreviewVideos, _liveTrimPreviewAudios);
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
                    EmitClipPreview(nextV, vSrcUs);
                }
            }
        }

        NotifyTimelineTelemetryChanged();
        NotifyTimelineVisualChanged();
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
            finalV, finalA, _selectedVideoClipId, _selectedAudioClipId, clampedPlayhead, Changed: true));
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
        _host.RequestStopPlayback();
        var res = TimelineProjection.ReorderVideoClip(
            EffectiveVideoClips, EffectiveAudioClips, clipId, targetIndex, IsAudioLinked);
        if (res.Changed)
            CommitTimelineClipEdit(res);
    }

    // ══════════════════════════════════════════════════════════════
    //  核心提交与目标音频解析
    // ══════════════════════════════════════════════════════════════

    internal void CommitImageSequence(ImmutableList<TimelineVideoClip> videos, ImmutableList<TimelineAudioClip> audios)
    {
        _host.RequestStopPlayback();
        var current = CurrentTimelineProjection.VideoClips.FirstOrDefault(c => c.TimelineEndUs > _playheadEffectiveUs);
        var selected = IsFrameGridMode
            ? _selectedFrameSliceIndices.Where(i => i >= 0 && i < EffectiveVideoClips.Count)
                .Select(i => EffectiveVideoClips[i].ClipId).ToHashSet()
            : new HashSet<Guid>();
        var edit = TimelineProjection.FinishFrameEdit(
            EffectiveVideoClips, EffectiveAudioClips, new TimelineEditResult(videos, audios, null, null, _playheadEffectiveUs, Changed: true));
        var next = CurrentDraft.WithTimelineClips(
            edit.VideoClips,
            edit.AudioClips,
            audioTrackExplicitlyCleared: ComputeAudioExplicitlyCleared(EffectiveAudioClips, edit.AudioClips));
        _draftStore.Commit(_host.Cover.FollowCoverAfterEdit(next, TimelineProjection.Build(edit.VideoClips, edit.AudioClips)));

        var after = current.Clip == null ? null : CurrentTimelineProjection.FindVideoClip(current.Clip.ClipId);
        long time = after is { } item
            ? item.TimelineStartUs + Math.Clamp(_playheadEffectiveUs - current.TimelineStartUs, 0L, Math.Max(0, item.DurationUs - 1))
            : 0L;
        _playheadEffectiveFrameEndUs = -1;
        _selectedFrameSliceIndices.Clear();
        SeekEffectiveTimelineUs(time, emitPreview: true);
        if (IsFrameGridMode)
            _anchorSelectedSliceIndex = _primarySelectedSliceIndex;
        if (selected.Count > 1 && _host.Timing.CanSortFrameSequence)
        {
            for (int i = 0; i < videos.Count; i++)
            {
                if (selected.Contains(videos[i].ClipId))
                    _selectedFrameSliceIndices.Add(i);
            }
        }

        NotifyClipBindingsChanged();
        NotifyTimelineVisualChanged();
        RequestScrollToPlayhead?.Invoke();
    }

    private bool CommitTimelineClipEdit(TimelineEditResult res, string? restoredCover = null)
    {
        var nextProj = TimelineProjection.Build(res.VideoClips, res.AudioClips);
        if (nextProj.HasConflictingAudioPlacement())
        {
            NotificationService.Instance.ShowInAppBanner(
                ResourceService.GetString("EditPage_BannerAudioConflictTitle"),
                ResourceService.GetString("EditPage_BannerAudioConflictBody"),
                InAppBannerSeverity.Warning);
            return false;
        }

        if (res.VideoClips.Count == 0)
            return false;

        bool audioCleared = ComputeAudioExplicitlyCleared(EffectiveAudioClips, res.AudioClips);
        EditDraftState nextDraft = CurrentDraft.WithTimelineClips(
            res.VideoClips,
            res.AudioClips,
            audioTrackExplicitlyCleared: audioCleared);

        if (restoredCover != null)
            nextDraft = nextDraft.WithReplacedCover(restoredCover);
        nextDraft = _host.Cover.FollowCoverAfterEdit(nextDraft, nextProj);

        _selectedVideoClipId = res.NextSelectedVideoClipId;
        _selectedAudioClipId = res.NextSelectedAudioClipId;
        _selectedVideoClipIds.Clear();
        _selectedAudioClipIds.Clear();
        if (_selectedVideoClipId.HasValue)
        {
            var members = TimelineProjection.GetLogicalClipMembers(res.VideoClips, _selectedVideoClipId.Value);
            _selectedVideoClipId = members.FirstOrDefault()?.ClipId;
            if (_selectedVideoClipId is Guid anchor)
                _selectedVideoClipIds.Add(anchor);
            var owners = members.Select(clip => clip.ClipId).ToHashSet();
            var linkedA = res.AudioClips.FirstOrDefault(a => !a.IsSilenceSpacer &&
                a.LinkedVideoClipId is Guid id && owners.Contains(id));
            if (_selectedAudioClipId is not Guid selectedAudio || !res.AudioClips.Any(clip => clip.ClipId == selectedAudio))
                _selectedAudioClipId = linkedA?.ClipId;
        }
        if (_selectedAudioClipId.HasValue)
            _selectedAudioClipIds.Add(_selectedAudioClipId.Value);

        MarkPlayheadMovedByUser();
        _draftStore.Commit(nextDraft);
        EnsureProjectionUpToDate();
        _playheadEffectiveFrameEndUs = -1;
        SeekEffectiveTimelineUs(res.NextPlayheadTimelineUs, emitPreview: true);
        return true;
    }

    private bool ComputeAudioExplicitlyCleared(
        ImmutableList<TimelineAudioClip> previousAudioClips,
        ImmutableList<TimelineAudioClip> nextAudioClips)
    {
        bool hasNextAudio = nextAudioClips.Any(a => !a.IsSilenceSpacer);
        if (hasNextAudio)
            return false;
        bool hadPreviousAudio = previousAudioClips.Any(a => !a.IsSilenceSpacer);
        return hadPreviousAudio || CurrentDraft.AudioTrackExplicitlyCleared;
    }

    /// <summary>
    /// 统一解析音频操作目标片段（支持单选音频段、选中联动视频段/逻辑组，以及播放头下方音频段）。
    /// </summary>
    private TimelineAudioClip? ResolveTargetAudioClip()
    {
        var proj = CurrentTimelineProjection;
        if (_selectedAudioClipId.HasValue)
        {
            var hit = proj.FindAudioClip(_selectedAudioClipId.Value)?.Clip;
            if (hit != null && !hit.IsSilenceSpacer)
                return hit;
        }

        if (_selectedVideoClipId.HasValue)
        {
            var owners = TimelineProjection.GetLogicalClipMembers(EffectiveVideoClips, _selectedVideoClipId.Value)
                .Select(c => c.ClipId)
                .ToHashSet();
            var linked = EffectiveAudioClips.FirstOrDefault(a =>
                !a.IsSilenceSpacer && a.LinkedVideoClipId is Guid lid && owners.Contains(lid));
            if (linked != null)
                return linked;
        }

        if (_selectedVideoClipIds.Count > 0)
        {
            var owners = _selectedVideoClipIds
                .SelectMany(id => TimelineProjection.GetLogicalClipMembers(EffectiveVideoClips, id))
                .Select(c => c.ClipId)
                .ToHashSet();
            var linked = EffectiveAudioClips.FirstOrDefault(a =>
                !a.IsSilenceSpacer && a.LinkedVideoClipId is Guid lid && owners.Contains(lid));
            if (linked != null)
                return linked;
        }

        var atPlayhead = proj.FindAudioClipAt(_playheadEffectiveUs)?.Clip;
        return atPlayhead is { IsSilenceSpacer: false } ? atPlayhead : null;
    }

    internal void HandleHistoryMove(bool redo)
    {
        var before = CurrentTimelineProjection.VideoClips.FirstOrDefault(c => c.TimelineEndUs > _playheadEffectiveUs);
        long offset = Math.Max(0L, _playheadEffectiveUs - before.TimelineStartUs);
        _host.RequestStopPlayback();
        bool moved = redo ? _draftStore.Redo() : _draftStore.Undo();
        if (!moved)
            return;

        if (before.Clip != null && CurrentTimelineProjection.FindVideoClip(before.Clip.ClipId) is { } after)
        {
            _playheadEffectiveUs = after.TimelineStartUs + Math.Min(offset, Math.Max(0L, after.Clip.DurationUs - 1));
        }
        else
        {
            long source = before.Clip?.Original?.Start ?? (before.Clip?.SourceStartUs ?? 0L) + offset;
            var found = CurrentTimelineProjection.VideoClips.FirstOrDefault(c =>
                before.Clip is { } old &&
                (old.Original?.Kind ?? old.Kind) == (c.Clip.Original?.Kind ?? c.Clip.Kind) &&
                (old.Original?.Kind ?? old.Kind) is TimelineClipKind.VideoSource or TimelineClipKind.ExternalVideo &&
                StringComparer.OrdinalIgnoreCase.Equals(old.AssetPath, c.Clip.AssetPath) &&
                source >= (c.Clip.Original?.Start ?? c.Clip.SourceStartUs) &&
                source < (c.Clip.Original?.End ?? c.Clip.SourceEndUs));
            _playheadEffectiveUs = found.Clip != null
                ? found.TimelineStartUs + source - (found.Clip.Original?.Start ?? found.Clip.SourceStartUs)
                : Math.Clamp(_playheadEffectiveUs, 0, Math.Max(0L, EffectiveTimelineDurationUs - 1));
        }

        _selectedFrameSliceIndices.Clear();
        _host.RefreshCurrentCanvasPreview();
        if (IsFrameGridMode)
            EnsurePlayheadSliceSelected();
        else if (HasTimelineFrames)
            SelectClipAtCurrentTime();
        NotifyClipBindingsChanged();
        RequestScrollToPlayhead?.Invoke();
    }

    // ══════════════════════════════════════════════════════════════
    //  投影缓存与针对性通知
    // ══════════════════════════════════════════════════════════════

    private void EnsureDefaultClipsCache()
    {
        if (_host.IsImageSequenceDocument && CurrentDocument is { } seqDoc)
        {
            if (_defaultVideoClipsCache.Count == 0 && seqDoc.SequenceImagePaths.Count > 0)
            {
                long defaultDurUs = seqDoc.ImageFrameDurationUs;
                var builder = ImmutableList.CreateBuilder<TimelineVideoClip>();
                Guid group = Guid.NewGuid();
                foreach (string path in seqDoc.SequenceImagePaths)
                    builder.Add(TimelineVideoClip.CreateExternalImage(path, defaultDurUs) with { EditGroupId = group });
                _defaultVideoClipsCache = builder.ToImmutable();
                _defaultAudioClipsCache = ImmutableList<TimelineAudioClip>.Empty;
                _defaultClipsDurationUs = defaultDurUs * seqDoc.SequenceImagePaths.Count;
                _defaultClipsHasAudio = false;
            }
            return;
        }

        long dur = TotalDurationUs;
        bool hasAudio = _host.HasAudioTrack;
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

    private TimelineProjection GetTelemetryTimelineProjection()
    {
        if (_liveTrimPreviewVideos != null)
            return _cachedLiveTrimProjection ??= TimelineProjection.Build(_liveTrimPreviewVideos, _liveTrimPreviewAudios ?? EffectiveAudioClips);
        return CurrentTimelineProjection;
    }

    private void ResetClipSelectionForNewDocument()
    {
        EnsurePreviewProxyHooked();
        _previewProxyService.ResetSession();
        InvalidateCachedCompositeProxyLookup();
        _frameContextGroup = _rememberedAudio = null;
        _rememberedDraft = null;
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

    internal void SyncTimelineClipsBindings()
    {
        EnsureProjectionUpToDate();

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
        string? proxySource = !string.IsNullOrWhiteSpace(ActivePlayableVideoPath) && File.Exists(ActivePlayableVideoPath)
            ? ActivePlayableVideoPath
            : (!string.IsNullOrWhiteSpace(CurrentDraft.ExternalVideoSource) && File.Exists(CurrentDraft.ExternalVideoSource)
                ? CurrentDraft.ExternalVideoSource
                : null);
        if (proxySource != null)
            _previewProxyService.ScheduleBackgroundRender(proxySource, CurrentDraft, CurrentDocument);

        NotifyClipBindingsChanged();
    }

    internal void NotifyTimelineAudioControls()
    {
        OnPropertyChanged(nameof(CanEditExportAudio));
        OnPropertyChanged(nameof(CanAdjustExportVolume));
        OnPropertyChanged(nameof(DraftVolumePercent));
        OnPropertyChanged(nameof(DraftVolumePercentText));
        OnPropertyChanged(nameof(HasEditableTimelineAudio));
        OnPropertyChanged(nameof(IsEffectiveTimelineAudioMuted));
        OnPropertyChanged(nameof(CanAdjustTimelineVolume));
        OnPropertyChanged(nameof(TimelineVolumeClipId));
        OnPropertyChanged(nameof(TimelineVolumeLabel));
        OnPropertyChanged(nameof(CompactVolumeLabel));
        OnPropertyChanged(nameof(VolumeActionHint));
        OnPropertyChanged(nameof(TimelineVolumePercent));
    }

    internal void NotifyTimelineTelemetryChanged()
    {
        _host.Cover.NotifyPreviewKind();
        _host.Cover.NotifyCoverSelection();
        OnPropertyChanged(nameof(PlaybackFrameText));
        OnPropertyChanged(nameof(TimelineSelectionLabel));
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
        _host.Timing.NotifyTimingChanged();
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

    internal void NotifyClipBindingsChanged()
    {
        NotifyTimelineAudioControls();
        OnPropertyChanged(nameof(SelectedVideoClipId));
        OnPropertyChanged(nameof(SelectedAudioClipId));
        OnPropertyChanged(nameof(HasSelectedVideoClip));
        OnPropertyChanged(nameof(HasSelectedAudioClip));
        OnPropertyChanged(nameof(HasAnySelectedClip));
        OnPropertyChanged(nameof(IsAudioLinked));
        OnPropertyChanged(nameof(CanLinkSound));
        OnPropertyChanged(nameof(CanUnlinkSound));
        OnPropertyChanged(nameof(CanToggleAudioLink));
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
        OnPropertyChanged(nameof(CanSplitAudioClipAtPlayhead));
        OnPropertyChanged(nameof(CanDeleteSelectedAudioClip));
        OnPropertyChanged(nameof(DeleteSelectedClipButtonLabel));
        OnPropertyChanged(nameof(FormattedCurrentTimecode));
        OnPropertyChanged(nameof(FormattedTotalDuration));
        OnPropertyChanged(nameof(HasAnyStaticVideoClips));
        _host.PhotoInfo.NotifyCoverAndTimingSummaryChanged();
        _host.Timing.NotifyCanvasFitChanged();
        NotifyTimelineTelemetryChanged();
    }

    public void NotifyExportBusyChanged()
    {
        NotifyTimelineAudioControls();
        OnPropertyChanged(nameof(CanSplitAtPlayhead));
        OnPropertyChanged(nameof(CanTrimClipStartToPlayhead));
        OnPropertyChanged(nameof(CanTrimClipEndToPlayhead));
        OnPropertyChanged(nameof(CanDeleteSelectedClip));
        OnPropertyChanged(nameof(CanToggleMuteSelectedAudioClip));
        OnPropertyChanged(nameof(CanSplitAudioClipAtPlayhead));
        OnPropertyChanged(nameof(CanDeleteSelectedAudioClip));
        OnPropertyChanged(nameof(CanUnlinkSound));
        OnPropertyChanged(nameof(CanLinkSound));
        OnPropertyChanged(nameof(CanToggleAudioLink));
        OnPropertyChanged(nameof(CanReplaceSelectedFrame));
        OnPropertyChanged(nameof(CanRevertCurrentFrameReplacement));
        OnPropertyChanged(nameof(CanDeleteSelectedFrameSlices));
        OnPropertyChanged(nameof(CanSwapSelectedFrames));
    }

    public void NotifyLanguageChanged()
    {
        OnPropertyChanged(nameof(UnlinkSoundLabel));
        OnPropertyChanged(nameof(LinkSoundLabel));
        OnPropertyChanged(nameof(ResetTimelineLabel));
        OnPropertyChanged(nameof(OrderedFrameInsertLabel));
        OnPropertyChanged(nameof(AppendFrameInsertLabel));
        OnPropertyChanged(nameof(DuplicateFrameLabel));
        OnPropertyChanged(nameof(FrameGridJumpToCoverTooltip));
        RefreshTimelineAndCanvasBindings();
    }
}
