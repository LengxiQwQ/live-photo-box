using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Models;
using LivePhotoBox.Services;

namespace LivePhotoBox.ViewModels.Editor;

/// <summary>
/// 图片组节奏、帧率、停留时长、画面适配模式与序列排序/倒序子 ViewModel。
/// 统一使用规范自然序比较器 <see cref="FrameNameComparer"/>，并在多帧定时失败时回滚全部已生成临时快照。
/// </summary>
public sealed partial class EditTimingViewModel : ObservableObject
{
    public static readonly StringComparer FrameNameComparer = StringComparer.Create(
        CultureInfo.InvariantCulture, CompareOptions.NumericOrdering | CompareOptions.IgnoreCase);

    private readonly EditViewModel _host;
    private readonly EditDraftStore _draftStore;

    private ImmutableList<TimelineVideoClip>? _lastTimingVideo;
    private Guid? _lastTimingGroup;
    private double _lastTimingFps;
    private bool _lastTimingAllImages;
    private bool _lastHasFrames;

    public EditTimingViewModel(EditViewModel host, EditDraftStore draftStore)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _draftStore = draftStore ?? throw new ArgumentNullException(nameof(draftStore));
    }

    private EditDraftState CurrentDraft => _draftStore.CurrentDraft;
    private EditTimelineViewModel Timeline => _host.Timeline;

    public string RhythmLabel => CanSortFrameSequence
        ? ResourceService.GetString("EditPage_TimingRhythmSequence")
        : ResourceService.GetString("EditPage_TimingRhythmGroup");

    public string BaseFpsLabel => ResourceService.GetString("EditPage_TimingBaseFpsLabel");
    public string DefaultTimeLabel => ResourceService.GetString("EditPage_TimingDefaultHoldLabel");
    public string TotalTimeLabel => ResourceService.GetString("EditPage_TimingTotalSecondsLabel");
    public string UnifyLabel => ResourceService.GetString("EditPage_TimingUnifyLabel");
    public string RestoreTimingLabel => ResourceService.GetString("EditPage_TimingRestoreLabel");
    public string ResetVideoTimeLabel => ResourceService.GetString("EditPage_TimingResetVideoLabel");
    public string FrameTimeLabel => ResourceService.GetString("EditPage_TimingHoldLabel");

    private TimelineVideoClip? CurrentTimingClip =>
        !Timeline.IsFrameGridMode && Timeline.SelectedVideoClipId is Guid id
            ? Timeline.CurrentTimelineProjection.FindVideoClip(id)?.Clip
            : Timeline.CurrentTimelineProjection.VideoClips.FirstOrDefault(p => p.TimelineEndUs > Timeline.PlayheadEffectiveUs).Clip;

    private ImmutableList<TimelineVideoClip> TimingSequence
    {
        get
        {
            if (!_host.HasDocument)
                return [];
            if (CanSortFrameSequence)
                return Timeline.EffectiveVideoClips;
            return CurrentTimingClip is { Kind: TimelineClipKind.ExternalImage } image
                ? TimelineProjection.GetLogicalClipMembers(Timeline.EffectiveVideoClips, image.ClipId)
                : [];
        }
    }

    public bool ShowTimingSequence => TimingSequence.Count > 0;

    public int PlaybackPictureCount =>
        _host.HasDocument && Timeline.HasTimelineFrames ? Timeline.GetCurrentEffectiveSlices().Count : 0;

    public bool ShowPlaybackRate => PlaybackPictureCount > 1;

    public double PlaybackRate => Timeline.EffectiveTimelineDurationUs > 0
        ? PlaybackPictureCount * 1e6 / Timeline.EffectiveTimelineDurationUs
        : 0;

    public string PlaybackRateText
    {
        get
        {
            if (!ShowPlaybackRate)
                return string.Empty;
            var frames = Timeline.GetCurrentEffectiveSlices();
            double period = (double)Timeline.EffectiveTimelineDurationUs / frames.Count;
            bool variable = frames.Any(s => Math.Abs(s.TimelineEndUs - s.TimelineStartUs - period) >= 1);
            string prefix = variable ? ResourceService.GetString("EditPage_TimingAvgFpsPrefix") : string.Empty;
            return $"{prefix}{PlaybackRate:0.###} FPS";
        }
    }

    public string PlaybackLengthText =>
        ResourceService.Format("EditPage_TimingPlaybackLengthFmt", PlaybackPictureCount, Timeline.EffectiveTimelineDurationUs / 1e6);

    public bool CanResetVideoTime =>
        _host.HasDocument &&
        !_host.Output.IsExportInProgress &&
        Timeline.EffectiveVideoClips.Any(c => c.Original?.Kind is TimelineClipKind.VideoSource or TimelineClipKind.ExternalVideo);

    public string SequenceTimingSummary
    {
        get
        {
            var images = TimingSequence;
            int custom = images.Count(c => c.HasCustomTime);
            return ResourceService.Format("EditPage_TimingSequenceSummaryFmt", images.Count, custom);
        }
    }

    public bool HasTimingOverrides => TimingSequence.Any(c => c.HasCustomTime);

    public double DefaultMilliseconds
    {
        get => Math.Round((TimingSequence.FirstOrDefault()?.DefaultPeriodUs ?? 100_000) / 1000d, 4);
        set
        {
            if (Math.Abs(value - DefaultMilliseconds) > 0.0005)
                SetPeriod(value * 1000, uniform: false);
        }
    }

    public double SequenceFps
    {
        get => Math.Round(1e6 / (TimingSequence.FirstOrDefault()?.DefaultPeriodUs ?? 100_000), 6);
        set
        {
            if (value > 0 && Math.Abs(value - SequenceFps) > 0.0005)
                SetPeriod(1e6 / value, uniform: false);
        }
    }

    public double SequenceSeconds
    {
        get => Math.Round((ShowTimingSequence ? TimingSequence.Sum(c => c.DurationUs) : Timeline.EffectiveTimelineDurationUs) / 1e6, 6);
        set
        {
            var group = TimingSequence;
            if (group.Count == 0 || !double.IsFinite(value) || value <= 0 || _host.Output.IsExportInProgress ||
                Math.Abs(value - SequenceSeconds) < 0.0005)
            {
                return;
            }

            long[] durations = group.Select(c => c.DurationUs).ToArray();
            var scaled = TimelineProjection.ScaleDurations(durations, value);
            if (durations.SequenceEqual(scaled))
                return;

            double ratio = (double)scaled.Sum() / durations.Sum();
            var updates = new Dictionary<Guid, TimelineVideoClip>();
            for (int i = 0; i < group.Count; i++)
            {
                var clip = group[i];
                double period = Math.Clamp(
                    clip.DefaultPeriodUs * ratio,
                    TimelineVideoClip.MinPictureUs,
                    TimelineVideoClip.MaxStaticClipDurationUs);
                updates[clip.ClipId] = clip with { BasePeriodUs = period, SourceStartUs = 0, SourceEndUs = scaled[i] };
            }

            Timeline.CommitImageSequence(
                Timeline.EffectiveVideoClips.ConvertAll(c => updates.GetValueOrDefault(c.ClipId, c)),
                Timeline.EffectiveAudioClips);
        }
    }

    public bool ShowCanvasFitModeOption =>
        _host.HasDocument &&
        (_host.IsImageSequenceDocument || Timeline.EffectiveVideoClips.Any(c => c.Kind == TimelineClipKind.ExternalImage));

    public int SelectedCanvasFitModeIndex
    {
        get => (int)CurrentDraft.CanvasFitMode;
        set
        {
            var mode = value == 1 ? SequenceCanvasFitMode.CoverCrop : SequenceCanvasFitMode.ContainLetterbox;
            if (CurrentDraft.CanvasFitMode == mode)
                return;
            _draftStore.Commit(CurrentDraft.WithCanvasFitMode(mode));
            OnPropertyChanged(nameof(SelectedCanvasFitModeIndex));
        }
    }

    public bool CanSortFrameSequence =>
        _host.HasDocument &&
        !_host.Output.IsExportInProgress &&
        Timeline.EffectiveVideoClips.Count >= 2 &&
        Timeline.EffectiveVideoClips.All(c => c.Kind == TimelineClipKind.ExternalImage);

    public bool CanReverseFrameSequence =>
        _host.HasDocument &&
        Timeline.IsFrameGridMode &&
        !_host.Output.IsExportInProgress &&
        Timeline.GetCurrentEffectiveSlices().Count >= 2;

    public string SelectedFrameDurationDisplay
    {
        get
        {
            if (!Timeline.IsFrameGridMode || !Timeline.HasTimelineFrames)
                return FrameTimeLabel;
            long[] times = SelectedPictureTimes();
            if (times.Length == 0)
                return FrameTimeLabel;
            return times.Max() - times.Min() <= 1
                ? FormatHold(times[0])
                : ResourceService.GetString("EditPage_TimingMixed");
        }
    }

    public static string FormatHold(long us) => us >= 1_000_000
        ? $"{us / 1e6:0.###}s"
        : $"{us / 1000d:0.##}ms";

    public static string[] SortFrameImagePaths(IEnumerable<string> paths) =>
        paths.OrderBy(path => Path.GetFileName(path), FrameNameComparer)
            .ThenBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private int[] TimingIndices(int count)
    {
        if (count == 0)
            return [];
        var indices = Timeline.SelectedFrameSliceIndices.Where(i => i >= 0 && i < count).Order().ToArray();
        if (indices.Length > 0)
            return indices;
        return [Math.Clamp(Timeline.FindCurrentEffectiveSliceIndex(Timeline.GetCurrentEffectiveSlices()), 0, count - 1)];
    }

    public long[] SelectedPictureTimes(bool original = false)
    {
        var slices = Timeline.GetCurrentEffectiveSlices();
        return TimingIndices(slices.Count).Select(i =>
        {
            var slice = slices[i];
            var clip = Timeline.EffectiveVideoClips[slice.ClipIndex];
            if (original && clip.HasCustomTime)
            {
                return clip.Kind == TimelineClipKind.ExternalImage
                    ? (long)Math.Round(clip.DefaultPeriodUs)
                    : clip.OriginalDurationUs;
            }
            return slice.TimelineEndUs - slice.TimelineStartUs;
        }).ToArray();
    }

    [RelayCommand]
    public void UnifySequence() => SetPeriod(TimingSequence.FirstOrDefault()?.DefaultPeriodUs ?? 100_000, uniform: true);

    [RelayCommand]
    public Task ResetVideoTimeAsync() => ApplyPictureTimingAsync("resetVideo", 1);

    [RelayCommand]
    public async Task SetPlaybackRateAsync(double fps)
    {
        if (_host.Output.IsExportInProgress || !double.IsFinite(fps) || fps is < 0.1 or > 1000 || !ShowPlaybackRate)
            return;
        if (CanSortFrameSequence)
        {
            SetPeriod(1e6 / fps, uniform: true);
            return;
        }
        await ApplyPictureTimingAsync("fps", fps, entireTimeline: true);
    }

    [RelayCommand]
    public void SortFrameSequenceByName()
    {
        if (!CanSortFrameSequence)
            return;

        _host.RequestStopPlayback();
        var sorted = Timeline.EffectiveVideoClips
            .OrderBy(c => Path.GetFileName(c.DisplayImagePath ?? string.Empty), FrameNameComparer)
            .ToImmutableList();

        if (sorted.SequenceEqual(Timeline.EffectiveVideoClips))
            return;

        Timeline.CommitImageSequence(sorted, ImmutableList<TimelineAudioClip>.Empty);
    }

    [RelayCommand]
    public void ReverseFrameSequenceOrder()
    {
        if (!CanReverseFrameSequence)
            return;

        _host.RequestStopPlayback();
        if (CanSortFrameSequence)
        {
            Timeline.CommitImageSequence(Timeline.EffectiveVideoClips.Reverse().ToImmutableList(), Timeline.EffectiveAudioClips);
            return;
        }

        var slices = Timeline.GetCurrentEffectiveSlices();
        int focused = Math.Clamp(Timeline.FindCurrentEffectiveSliceIndex(slices), 0, slices.Count - 1);
        var frames = ImmutableList.CreateBuilder<TimelineVideoClip>();
        for (int i = slices.Count - 1; i >= 0; i--)
        {
            var slice = slices[i];
            var owner = Timeline.CurrentTimelineProjection.VideoClips[slice.ClipIndex];
            var clip = owner.Clip;
            if (owner.TimelineStartUs == slice.TimelineStartUs && owner.TimelineEndUs == slice.TimelineEndUs)
            {
                frames.Add(clip);
            }
            else
            {
                frames.Add(clip with
                {
                    ClipId = Guid.NewGuid(),
                    EditGroupId = clip.LogicalClipId,
                    SourceStartUs = clip.SourceStartUs + slice.TimelineStartUs - owner.TimelineStartUs,
                    SourceEndUs = clip.SourceStartUs + slice.TimelineEndUs - owner.TimelineStartUs
                });
            }
        }

        Timeline.CommitFrameEdit(new TimelineEditResult(
            frames.ToImmutable(),
            Timeline.EffectiveAudioClips,
            frames[slices.Count - 1 - focused].ClipId,
            null,
            Timeline.EffectiveTimelineDurationUs - slices[focused].TimelineEndUs,
            Changed: true));
    }

    public async Task ApplyPictureTimingAsync(string mode, double value, bool entireTimeline = false)
    {
        if (!_host.HasDocument || _host.Output.IsExportInProgress || !double.IsFinite(value) || value <= 0)
            return;

        var before = CurrentDraft;
        var doc = _host.CurrentDocument;
        var video = Timeline.EffectiveVideoClips;
        var audio = Timeline.EffectiveAudioClips;
        var slices = Timeline.GetCurrentEffectiveSlices();
        bool resetVideo = mode == "resetVideo";
        bool restore = resetVideo || mode == "restore" || (mode == "factor" && value == 1);
        int[] indices = entireTimeline
            ? Enumerable.Range(0, slices.Count).ToArray()
            : resetVideo
                ? Enumerable.Range(0, slices.Count)
                    .Where(i => video[slices[i].ClipIndex].Original?.Kind is TimelineClipKind.VideoSource or TimelineClipKind.ExternalVideo)
                    .ToArray()
                : TimingIndices(slices.Count);

        bool whole = entireTimeline || resetVideo;
        if (indices.Length == 0 || (!whole && !Timeline.IsFrameGridMode))
            return;

        _host.RequestStopPlayback();
        int focus = whole
            ? Math.Clamp(Timeline.FindCurrentEffectiveSliceIndex(slices), 0, slices.Count - 1)
            : indices.Contains(Timeline.PrimarySelectedSliceIndex) ? Timeline.PrimarySelectedSliceIndex : indices[0];
        int[] selected = whole ? Timeline.SelectedFrameSliceIndices.ToArray() : indices;

        var targets = new Dictionary<int, long>();
        var snapshots = new Dictionary<int, string>();
        var createdSnapshots = new List<string>();

        void RollbackAllCreatedSnapshots()
        {
            foreach (string created in createdSnapshots)
                _host.Cover.RollbackCoverSnapshot(created);
            createdSnapshots.Clear();
        }

        long[]? scaled = mode == "total"
            ? TimelineProjection.ScaleDurations(indices.Select(i => slices[i].TimelineEndUs - slices[i].TimelineStartUs).ToArray(), value / 1000)
            : null;

        int groupStart = 0;
        bool allImages = CanSortFrameSequence;
        for (int j = 0; j < indices.Length; j++)
        {
            int i = indices[j];
            var slice = slices[i];
            var clip = video[slice.ClipIndex];
            long current = slice.TimelineEndUs - slice.TimelineStartUs;
            if (restore && !clip.HasCustomTime)
                continue;

            double original = clip.HasCustomTime ? clip.OriginalDurationUs : current;
            if (clip.Kind == TimelineClipKind.ExternalImage)
            {
                if (!allImages && video[groupStart].LogicalClipId != clip.LogicalClipId)
                {
                    groupStart = slice.ClipIndex;
                    while (groupStart > 0 && video[groupStart - 1].LogicalClipId == clip.LogicalClipId)
                        groupStart--;
                }
                original = restore
                    ? TimelineProjection.PeriodAt(clip.DefaultPeriodUs, slice.ClipIndex - groupStart)
                    : clip.DefaultPeriodUs;
            }

            double exact = mode switch
            {
                "restore" or "resetVideo" => original,
                "factor" => original * value,
                "fps" => TimelineProjection.PeriodAt(1e6 / value, j),
                "total" => scaled![j],
                "ms" => value * 1000,
                _ => throw new ArgumentException(nameof(mode))
            };

            long target = (long)Math.Round(Math.Clamp(exact, TimelineVideoClip.MinPictureUs, TimelineVideoClip.MaxStaticClipDurationUs));
            targets[i] = target;
            if (target == current || clip.Kind != TimelineClipKind.ExternalVideo)
                continue;

            var owner = Timeline.CurrentTimelineProjection.VideoClips[slice.ClipIndex];
            long timestamp = clip.SourceStartUs + slice.TimelineStartUs - owner.TimelineStartUs;
            var work = BatchWorkCoordinator.Instance.Work;
            using var lease = work.TryBegin("TimelineHoldExtract");
            if (lease == null)
            {
                RollbackAllCreatedSnapshots();
                return;
            }

            string path = Path.Combine(PreviewTempFiles.CurrentSession, "edit-ext-cover-cache", $"hold_{Guid.NewGuid():N}.jpg");
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var result = await NativeMediaService.TryExtractVideoFrameAsync(
                    clip.AssetPath!,
                    path,
                    ImageContainer.Jpeg,
                    timestamp,
                    -1,
                    null,
                    0,
                    98,
                    token: work.Token);
                if (!result.Succeeded)
                    throw new IOException(result.Diagnostic);

                if (_host.IsDisposed || _host.Output.IsExportInProgress ||
                    !ReferenceEquals(CurrentDraft, before) || !ReferenceEquals(_host.CurrentDocument, doc))
                {
                    EditCoverViewModel.DeleteCoverSnapshot(path);
                    RollbackAllCreatedSnapshots();
                    return;
                }

                _host.Cover.RegisterCoverSnapshot(path);
                createdSnapshots.Add(path);
                snapshots[i] = path;
            }
            catch (Exception)
            {
                EditCoverViewModel.DeleteCoverSnapshot(path);
                RollbackAllCreatedSnapshots();
                _host.Output.NotifyGuardError(ResourceService.GetString("EditPage_GuardCannotReadFrameTimingUnchanged"));
                return;
            }
        }

        var edit = TimelineProjection.RetimePictures(video, audio, slices, targets, focus, restore, snapshots);
        if (!Timeline.CommitFrameEdit(edit))
        {
            RollbackAllCreatedSnapshots();
            return;
        }

        if (Timeline.IsFrameGridMode && selected.Length >= 2)
            Timeline.RestoreFrameSliceSelectionAfterEdit(selected, focus);
    }

    private void SetPeriod(double period, bool uniform)
    {
        if (_host.Output.IsExportInProgress || !double.IsFinite(period))
            return;
        var ids = TimingSequence.Select(c => c.ClipId).ToHashSet();
        if (ids.Count == 0)
            return;
        var next = TimelineProjection.SetSequencePeriod(Timeline.EffectiveVideoClips, ids, period, uniform);
        if (!next.SequenceEqual(Timeline.EffectiveVideoClips))
            Timeline.CommitImageSequence(next, Timeline.EffectiveAudioClips);
    }

    internal void NotifyPlaybackRateChanged()
    {
        _host.NotifyCurrentVideoStatusChanged();
        OnPropertyChanged(nameof(PlaybackPictureCount));
        OnPropertyChanged(nameof(ShowPlaybackRate));
        OnPropertyChanged(nameof(PlaybackRate));
        OnPropertyChanged(nameof(PlaybackRateText));
        OnPropertyChanged(nameof(PlaybackLengthText));
    }

    public void NotifyLanguageChanged()
    {
        OnPropertyChanged(nameof(RhythmLabel));
        OnPropertyChanged(nameof(BaseFpsLabel));
        OnPropertyChanged(nameof(DefaultTimeLabel));
        OnPropertyChanged(nameof(TotalTimeLabel));
        OnPropertyChanged(nameof(UnifyLabel));
        OnPropertyChanged(nameof(RestoreTimingLabel));
        OnPropertyChanged(nameof(ResetVideoTimeLabel));
        OnPropertyChanged(nameof(FrameTimeLabel));
        NotifyPlaybackRateChanged();
        OnPropertyChanged(nameof(SequenceTimingSummary));
        OnPropertyChanged(nameof(SelectedFrameDurationDisplay));
    }

    public void NotifyExportBusyChanged()
    {
        OnPropertyChanged(nameof(CanResetVideoTime));
        OnPropertyChanged(nameof(CanSortFrameSequence));
        OnPropertyChanged(nameof(CanReverseFrameSequence));
    }

    public void NotifyCanvasFitChanged()
    {
        OnPropertyChanged(nameof(ShowCanvasFitModeOption));
        OnPropertyChanged(nameof(SelectedCanvasFitModeIndex));
    }

    public void NotifyTimingChanged(bool force = false)
    {
        // A playback tick moves the cursor. Do not rewrite the numeric editors
        // or recalculate the sequence totals unless the timing scope changed.
        var video = _host.HasDocument ? Timeline.EffectiveVideoClips : null;
        bool changed = force || !ReferenceEquals(video, _lastTimingVideo);
        if (changed)
            _lastTimingAllImages = CanSortFrameSequence;

        Guid? group = video != null && !_lastTimingAllImages &&
            CurrentTimingClip is { Kind: TimelineClipKind.ExternalImage } image
                ? image.LogicalClipId
                : null;

        if (!changed &&
            _lastTimingGroup == group &&
            _lastTimingFps == Timeline.EffectiveTimelineFps &&
            _lastHasFrames == Timeline.HasTimelineFrames)
        {
            return;
        }

        _lastTimingVideo = video;
        _lastHasFrames = Timeline.HasTimelineFrames;
        _lastTimingGroup = group;
        _lastTimingFps = Timeline.EffectiveTimelineFps;

        OnPropertyChanged(nameof(ShowTimingSequence));
        OnPropertyChanged(nameof(RhythmLabel));
        OnPropertyChanged(nameof(CanResetVideoTime));
        OnPropertyChanged(nameof(CanSortFrameSequence));
        OnPropertyChanged(nameof(CanReverseFrameSequence));
        NotifyPlaybackRateChanged();
        OnPropertyChanged(nameof(SequenceTimingSummary));
        OnPropertyChanged(nameof(HasTimingOverrides));
        OnPropertyChanged(nameof(DefaultMilliseconds));
        OnPropertyChanged(nameof(SequenceFps));
        OnPropertyChanged(nameof(SequenceSeconds));
        OnPropertyChanged(nameof(SelectedFrameDurationDisplay));
        NotifyCanvasFitChanged();
    }
}
