using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using LivePhotoBox.Media;
using LivePhotoBox.Models;
using LivePhotoBox.ViewModels.Editor;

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

/// <summary>
/// 时间轴核心属性、方法与命令转发分片（逻辑位于 <see cref="EditTimelineViewModel"/>）。
/// </summary>
public sealed partial class EditViewModel
{
    public TimelineFrameCacheService FrameCache => Timeline.FrameCache;
    public ObservableCollection<TimelineFrame> TimelineFrames => Timeline.TimelineFrames;
    public IReadOnlyList<float> AudioWaveformPeaks => Timeline.AudioWaveformPeaks;

    public bool IsPreviewProxyRendering => Timeline.IsPreviewProxyRendering;

    public bool IsTimelinePlaying
    {
        get => Timeline.IsTimelinePlaying;
        set => Timeline.IsTimelinePlaying = value;
    }

    public bool IsLoopPlaybackEnabled
    {
        get => Timeline.IsLoopPlaybackEnabled;
        set => Timeline.IsLoopPlaybackEnabled = value;
    }

    public bool IsFrameGridMode
    {
        get => Timeline.IsFrameGridMode;
        set => Timeline.IsFrameGridMode = value;
    }

    public bool DraftRemoveAudio
    {
        get => Timeline.DraftRemoveAudio;
        set => Timeline.DraftRemoveAudio = value;
    }

    public int DraftVolumePercent
    {
        get => Timeline.DraftVolumePercent;
        set => Timeline.DraftVolumePercent = value;
    }

    public bool HasTimelineFrames => Timeline.HasTimelineFrames;
    public bool IsTimelineLoading => Timeline.IsTimelineLoading;
    public string CurrentFramePositionText => Timeline.CurrentFramePositionText;
    public bool HasOriginalPhotoFrame => Timeline.HasOriginalPhotoFrame;
    public bool CanNavigatePreviousFrame => Timeline.CanNavigatePreviousFrame;
    public bool CanNavigateNextFrame => Timeline.CanNavigateNextFrame;

    public int PlayheadFrameIndex => Timeline.PlayheadFrameIndex;
    public long PlayheadEffectiveUs => Timeline.PlayheadEffectiveUs;
    public long PlayheadEffectiveFrameEndUs => Timeline.PlayheadEffectiveFrameEndUs;
    public double EffectiveVideoAspectRatio => Timeline.EffectiveVideoAspectRatio;

    public int CurrentCoverFrameIndex => Timeline.CurrentCoverFrameIndex;
    public int OriginalCoverFrameIndex => Timeline.OriginalCoverFrameIndex;

    public string FormattedCurrentTimecode => Timeline.FormattedCurrentTimecode;
    public string FormattedTotalDuration => Timeline.FormattedTotalDuration;
    public long TotalDurationUs => Timeline.TotalDurationUs;

    public Guid? SelectedVideoClipId => Timeline.SelectedVideoClipId;
    public Guid? SelectedAudioClipId => Timeline.SelectedAudioClipId;
    public LiveEdgeTrimState? LiveEdgeTrimVisual => Timeline.LiveEdgeTrimVisual;
    public bool IsAudioLinked => Timeline.IsAudioLinked;
    public double EffectiveTimelineFps => Timeline.EffectiveTimelineFps;
    public TimelineProjection CurrentTimelineProjection => Timeline.CurrentTimelineProjection;
    public long EffectiveTimelineDurationUs => Timeline.EffectiveTimelineDurationUs;
    public long EffectiveCanvasDurationUs => Timeline.EffectiveCanvasDurationUs;
    public bool HasLiveDurationAdvisory => Timeline.HasLiveDurationAdvisory;
    public string LiveDurationAdvisoryTooltip => Timeline.LiveDurationAdvisoryTooltip;
    public bool HasModifiedTimelineClips => Timeline.HasModifiedTimelineClips;

    public bool CanSplitAtPlayhead => Timeline.CanSplitAtPlayhead;
    public bool CanTrimClipStartToPlayhead => Timeline.CanTrimClipStartToPlayhead;
    public bool CanTrimClipEndToPlayhead => Timeline.CanTrimClipEndToPlayhead;
    public bool CanDeleteSelectedClip => Timeline.CanDeleteSelectedClip;
    public bool CanToggleMuteSelectedAudioClip => Timeline.CanToggleMuteSelectedAudioClip;
    public bool IsTargetAudioClipMuted => Timeline.IsTargetAudioClipMuted;
    public bool IsEffectiveTimelineAudioMuted => Timeline.IsEffectiveTimelineAudioMuted;
    public bool CanSplitAudioClipAtPlayhead => Timeline.CanSplitAudioClipAtPlayhead;
    public bool CanDeleteSelectedAudioClip => Timeline.CanDeleteSelectedAudioClip;
    public bool CanUnlinkSound => Timeline.CanUnlinkSound;
    public bool CanLinkSound => Timeline.CanLinkSound;
    public bool CanToggleAudioLink => Timeline.CanToggleAudioLink;

    public bool HasEditableTimelineAudio => Timeline.HasEditableTimelineAudio;
    public bool CanAdjustTimelineVolume => Timeline.CanAdjustTimelineVolume;
    public Guid? TimelineVolumeClipId => Timeline.TimelineVolumeClipId;
    public int TimelineVolumePercent => Timeline.TimelineVolumePercent;
    public string TimelineVolumeLabel => Timeline.TimelineVolumeLabel;
    public string CompactVolumeLabel => Timeline.CompactVolumeLabel;
    public string VolumeActionHint => Timeline.VolumeActionHint;

    public string UnlinkSoundLabel => Timeline.UnlinkSoundLabel;
    public string LinkSoundLabel => Timeline.LinkSoundLabel;
    public string ResetTimelineLabel => Timeline.ResetTimelineLabel;
    public string PlaybackFrameText => Timeline.PlaybackFrameText;
    public string TimelineSelectionLabel => Timeline.TimelineSelectionLabel;
    public string TimelineToolbarSelectionText => Timeline.TimelineToolbarSelectionText;
    public string TimelineFrameReadoutCurrentText => Timeline.TimelineFrameReadoutCurrentText;

    public bool HasTransferredFrames => Timeline.HasTransferredFrames;
    public IReadOnlySet<int> SelectedFrameSliceIndices => Timeline.SelectedFrameSliceIndices;
    public bool HasMultiFrameSliceSelection => Timeline.HasMultiFrameSliceSelection;
    public bool CanReplaceSelectedFrame => Timeline.CanReplaceSelectedFrame;
    public bool CanRevertCurrentFrameReplacement => Timeline.CanRevertCurrentFrameReplacement;
    public bool CanDeleteSelectedFrameSlices => Timeline.CanDeleteSelectedFrameSlices;
    public bool CanSwapSelectedFrames => Timeline.CanSwapSelectedFrames;
    public string FrameGridDeleteTooltip => Timeline.FrameGridDeleteTooltip;
    public string FrameGridReplaceTooltip => Timeline.FrameGridReplaceTooltip;
    public string FrameGridRevertTooltip => Timeline.FrameGridRevertTooltip;
    public string OrderedFrameInsertLabel => Timeline.OrderedFrameInsertLabel;
    public string AppendFrameInsertLabel => Timeline.AppendFrameInsertLabel;
    public string DuplicateFrameLabel => Timeline.DuplicateFrameLabel;

    // ── 命令转发 ──

    public IRelayCommand SplitAtPlayheadCommand => Timeline.SplitAtPlayheadCommand;
    public IRelayCommand SplitAudioClipAtPlayheadCommand => Timeline.SplitAudioClipAtPlayheadCommand;
    public IRelayCommand TrimClipStartToPlayheadCommand => Timeline.TrimClipStartToPlayheadCommand;
    public IRelayCommand TrimClipEndToPlayheadCommand => Timeline.TrimClipEndToPlayheadCommand;
    public IRelayCommand DeleteSelectedClipCommand => Timeline.DeleteSelectedClipCommand;
    public IRelayCommand DeleteSelectedAudioClipCommand => Timeline.DeleteSelectedAudioClipCommand;
    public IRelayCommand ToggleMuteSelectedAudioClipCommand => Timeline.ToggleMuteSelectedAudioClipCommand;
    public IRelayCommand UnlinkSoundCommand => Timeline.UnlinkSoundCommand;
    public IRelayCommand LinkSoundCommand => Timeline.LinkSoundCommand;
    public IRelayCommand ToggleAudioLinkCommand => Timeline.ToggleAudioLinkCommand;
    public IRelayCommand InsertFreezeFrameClipAtPlayheadCommand => Timeline.InsertFreezeFrameClipAtPlayheadCommand;
    public IAsyncRelayCommand InsertExternalImageClipAtPlayheadCommand => Timeline.InsertExternalImageClipAtPlayheadCommand;
    public IAsyncRelayCommand InsertExternalVideoClipAtPlayheadCommand => Timeline.InsertExternalVideoClipAtPlayheadCommand;
    public IAsyncRelayCommand ResetAllTimelineClipsCommand => Timeline.ResetAllTimelineClipsCommand;
    public IAsyncRelayCommand ReplaceSelectedFrameWithImageCommand => Timeline.ReplaceSelectedFrameWithImageCommand;
    public IRelayCommand SwapSelectedFramesCommand => Timeline.SwapSelectedFramesCommand;
    public IRelayCommand DeleteSelectedFrameSlicesCommand => Timeline.DeleteSelectedFrameSlicesCommand;
    public IAsyncRelayCommand InsertExternalImageAfterSelectedFrameCommand => Timeline.InsertExternalImageAfterSelectedFrameCommand;
    public IAsyncRelayCommand InsertOrderedImagesAfterSelectedFrameCommand => Timeline.InsertOrderedImagesAfterSelectedFrameCommand;
    public IAsyncRelayCommand AppendImageFramesCommand => Timeline.AppendImageFramesCommand;
    public IRelayCommand DuplicateSelectedFrameCommand => Timeline.DuplicateSelectedFrameCommand;
    public IRelayCommand RevertExternalFrameEditCommand => Timeline.RevertExternalFrameEditCommand;

    // ── 方法转发 ──

    public static string FormatTabularSeconds(double totalSeconds) => EditTimelineViewModel.FormatTabularSeconds(totalSeconds);
    public bool IsFrameContext(TimelineVideoClip clip) => Timeline.IsFrameContext(clip);
    public bool IsVideoClipSelected(Guid clipId) => Timeline.IsVideoClipSelected(clipId);
    public bool IsAudioClipSelected(Guid clipId) => Timeline.IsAudioClipSelected(clipId);
    public long[] GetCachedTimelineFrameStartUs() => Timeline.GetCachedTimelineFrameStartUs();
    public void MarkPlayheadMovedByUser() => Timeline.MarkPlayheadMovedByUser();
    internal void InvalidateCachedCompositeProxyLookup() => Timeline.InvalidateCachedCompositeProxyLookup();
    public void SeekEffectiveTimelineUs(long effectiveUs, bool emitPreview = true, bool snapToFrameBoundary = true, bool snapToNearestFrameStart = false) =>
        Timeline.SeekEffectiveTimelineUs(effectiveUs, emitPreview, snapToFrameBoundary, snapToNearestFrameStart);

    public void SelectVideoClip(Guid? clipId, bool additive = false, bool range = false) => Timeline.SelectVideoClip(clipId, additive, range);
    public void SelectAudioClip(Guid? audioClipId, bool additive = false, bool range = false) => Timeline.SelectAudioClip(audioClipId, additive, range);
    public void ClearClipSelection() => Timeline.ClearClipSelection();
    public void PreviewExportVolumePercent(int percent) => Timeline.PreviewExportVolumePercent(percent);
    public void CommitTimelineVolume(int percent, Guid? audioClipId) => Timeline.CommitTimelineVolume(percent, audioClipId);

    public void BeginClipEdgeTrim() => Timeline.BeginClipEdgeTrim();
    public void PreviewVideoClipEdgeTrim(Guid clipId, bool isStartEdge, long deltaUs) => Timeline.PreviewVideoClipEdgeTrim(clipId, isStartEdge, deltaUs);
    public void PreviewAudioClipEdgeTrim(Guid audioClipId, bool isStartEdge, long deltaUs) => Timeline.PreviewAudioClipEdgeTrim(audioClipId, isStartEdge, deltaUs);
    public void CommitClipEdgeTrim() => Timeline.CommitClipEdgeTrim();
    public void CancelClipEdgeTrim() => Timeline.CancelClipEdgeTrim();
    public void CommitReorderVideoClip(Guid clipId, int targetIndex) => Timeline.CommitReorderVideoClip(clipId, targetIndex);
    public void CommitReorderAudioClip(Guid id, int index, long startUs) => Timeline.CommitReorderAudioClip(id, index, startUs);

    public Task InsertVideoAtAsync(string picked, long atUs) => Timeline.InsertVideoAtAsync(picked, atUs);
    public Task ApplyImageMotionAsync(IReadOnlyList<string> picked) => Timeline.ApplyImageMotionAsync(picked);
    public void InsertImagesAtTime(IReadOnlyList<string> paths, long time) => Timeline.InsertImagesAtTime(paths, time);
    internal void InsertImagesAtFrameBoundary(IReadOnlyList<string> paths, int boundary, bool preserveOrder = false) =>
        Timeline.InsertImagesAtFrameBoundary(paths, boundary, preserveOrder);

    public void SelectFrameSlice(int sliceIndex, bool additive = false, bool range = false) => Timeline.SelectFrameSlice(sliceIndex, additive, range);
    public void ClearFrameSliceSelection() => Timeline.ClearFrameSliceSelection();
    public void MoveFrameSlice(int from, int boundary) => Timeline.MoveFrameSlice(from, boundary);
    public Task ReplaceFrameSliceWithImageAsync(int? sliceIndex, string? imagePath) => Timeline.ReplaceFrameSliceWithImageAsync(sliceIndex, imagePath);
    public void GoToKeyPhoto() => Timeline.GoToKeyPhoto();
    public void GoToOriginalPhoto() => Timeline.GoToOriginalPhoto();
}
