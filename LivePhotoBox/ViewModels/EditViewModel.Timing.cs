using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Models;
using LivePhotoBox.Services;

namespace LivePhotoBox.ViewModels;

public sealed partial class EditViewModel
{
    private static bool ZhTiming => LocalizationService.Instance.IsChineseUi;
    public string RhythmLabel => ZhTiming ? "播放节奏" : "Playback timing";
    public string BaseFpsLabel => ZhTiming ? "基础帧率 (FPS)" : "Base rate (FPS)";
    public string DefaultTimeLabel => ZhTiming ? "每张默认停留 (ms)" : "Default hold (ms)";
    public string UnifyLabel => ZhTiming ? "全部恢复为基础帧率" : "Reset all to base rate";
    public string RestoreTimingLabel => ZhTiming ? "恢复原始时长" : "Restore original timing";
    public string ResetVideoTimeLabel => ZhTiming ? "恢复视频帧原始时长" : "Reset video frame timing";
    public string FrameTimeLabel => ZhTiming ? "停留时长" : "Hold time";

    // A single still-image document uses its whole sequence. In a mixed timeline
    // only change the selected group of consecutive pictures.
    private TimelineVideoClip? CurrentTimingClip => !IsFrameGridMode && _selectedVideoClipId is Guid id
        ? CurrentTimelineProjection.FindVideoClip(id)?.Clip
        : CurrentTimelineProjection.VideoClips.FirstOrDefault(p => p.TimelineEndUs > _playheadEffectiveUs).Clip;

    private ImmutableList<TimelineVideoClip> TimingSequence
    {
        get
        {
            if (!HasDocument) return [];
            if (CanSortFrameSequence) return EffectiveVideoClips;
            return CurrentTimingClip is { Kind: TimelineClipKind.ExternalImage } image
                ? TimelineProjection.GetLogicalClipMembers(EffectiveVideoClips, image.ClipId) : [];
        }
    }

    public bool ShowTimingSequence => TimingSequence.Count > 0;
    public bool ShowVideoTiming => HasDocument && HasEffectiveMotionVideo && !ShowTimingSequence;
    public bool CanResetVideoTime => HasDocument && EffectiveVideoClips.Any(c => c.Original?.Kind is
        TimelineClipKind.VideoSource or TimelineClipKind.ExternalVideo);
    public string VideoTimingSummary
    {
        get
        {
            int count = EffectiveVideoClips.Count(c => c.Original?.Kind is TimelineClipKind.VideoSource or TimelineClipKind.ExternalVideo);
            return ZhTiming ? $"源视频 {EffectiveTimelineFps:0.###} FPS · 当前 {EffectiveTimelineDurationUs / 1e6:0.###} 秒 · 已调 {count} 帧"
                : $"Source {EffectiveTimelineFps:0.###} FPS · {EffectiveTimelineDurationUs / 1e6:0.###} s · {count} adjusted";
        }
    }
    public string SequenceTimingSummary
    {
        get
        {
            var images = TimingSequence;
            int custom = images.Count(c => c.HasCustomTime);
            return ZhTiming ? $"{images.Count} 张 · {custom} 张已单独调整" : $"{images.Count} pictures · {custom} custom";
        }
    }
    public bool HasTimingOverrides => TimingSequence.Any(c => c.HasCustomTime);
    public double DefaultMilliseconds
    {
        get => Math.Round((TimingSequence.FirstOrDefault()?.DefaultPeriodUs ?? 100_000) / 1000d, 4);
        set { if (Math.Abs(value - DefaultMilliseconds) > 0.0005) SetPeriod(value * 1000, false); }
    }
    public double SequenceFps
    {
        get => Math.Round(1e6 / (TimingSequence.FirstOrDefault()?.DefaultPeriodUs ?? 100_000), 6);
        set { if (value > 0 && Math.Abs(value - SequenceFps) > 0.0005) SetPeriod(1e6 / value, false); }
    }
    public double SequenceSeconds
    {
        get => Math.Round((ShowTimingSequence ? TimingSequence.Sum(c => c.DurationUs) : EffectiveTimelineDurationUs) / 1e6, 6);
        set
        {
            var group = TimingSequence;
            if (group.Count == 0 || !double.IsFinite(value) || value <= 0 || IsExportInProgress ||
                Math.Abs(value - SequenceSeconds) < 0.0005) return;
            long[] durations = group.Select(c => c.DurationUs).ToArray();
            var scaled = TimelineProjection.ScaleDurations(durations, value);
            if (durations.SequenceEqual(scaled)) return;
            double ratio = (double)scaled.Sum() / durations.Sum();
            var updates = new Dictionary<Guid, TimelineVideoClip>();
            for (int i = 0; i < group.Count; i++)
            {
                var clip = group[i];
                double period = Math.Clamp(clip.DefaultPeriodUs * ratio,
                    TimelineVideoClip.MinPictureUs, TimelineVideoClip.MaxStaticClipDurationUs);
                updates[clip.ClipId] = clip with { BasePeriodUs = period, SourceStartUs = 0, SourceEndUs = scaled[i] };
            }
            CommitImageSequence(EffectiveVideoClips.ConvertAll(c => updates.GetValueOrDefault(c.ClipId, c)), EffectiveAudioClips);
        }
    }

    [RelayCommand]
    private void SetBaseRate(string rate)
    {
        if (int.TryParse(rate, out int fps)) SequenceFps = fps;
    }

    [RelayCommand]
    private void UnifySequence() => SetPeriod(TimingSequence.FirstOrDefault()?.DefaultPeriodUs ?? 100_000, true);

    private void SetPeriod(double period, bool uniform)
    {
        if (IsExportInProgress || !double.IsFinite(period)) return;
        var ids = TimingSequence.Select(c => c.ClipId).ToHashSet();
        if (ids.Count == 0) return;
        var next = TimelineProjection.SetSequencePeriod(EffectiveVideoClips, ids, period, uniform);
        if (!next.SequenceEqual(EffectiveVideoClips)) CommitImageSequence(next, EffectiveAudioClips);
    }

    public static string FormatHold(long us) => us >= 1_000_000
        ? $"{us / 1e6:0.###}s" : $"{us / 1000d:0.##}ms";

    private int[] TimingIndices(int count)
    {
        if (count == 0) return [];
        var indices = _selectedFrameSliceIndices.Where(i => i >= 0 && i < count).Order().ToArray();
        if (indices.Length > 0) return indices;
        return [Math.Clamp(FindCurrentEffectiveSliceIndex(GetCurrentEffectiveSlices()), 0, count - 1)];
    }

    public long[] SelectedPictureTimes(bool original = false)
    {
        var slices = GetCurrentEffectiveSlices();
        return TimingIndices(slices.Count).Select(i =>
        {
            var slice = slices[i];
            var clip = EffectiveVideoClips[slice.ClipIndex];
            if (original && clip.HasCustomTime) return clip.Kind == TimelineClipKind.ExternalImage
                ? (long)Math.Round(clip.DefaultPeriodUs) : clip.OriginalDurationUs;
            return slice.TimelineEndUs - slice.TimelineStartUs;
        }).ToArray();
    }

    public string SelectedFrameDurationDisplay
    {
        get
        {
            if (!IsFrameGridMode || !HasTimelineFrames) return FrameTimeLabel;
            long[] times = SelectedPictureTimes();
            if (times.Length == 0) return FrameTimeLabel;
            return times.Max() - times.Min() <= 1 ? FormatHold(times[0]) : ZhTiming ? "不同" : "Mixed";
        }
    }

    [RelayCommand]
    private Task ResetVideoTimeAsync() => ApplyPictureTimingAsync("resetVideo", 1);

    public async Task ApplyPictureTimingAsync(string mode, double value)
    {
        if (!HasDocument || IsExportInProgress || !double.IsFinite(value) || value <= 0) return;
        var before = CurrentDraft;
        var doc = CurrentDocument;
        var video = EffectiveVideoClips;
        var audio = EffectiveAudioClips;
        var slices = GetCurrentEffectiveSlices();
        bool resetVideo = mode == "resetVideo";
        bool restore = resetVideo || mode == "restore" || (mode == "factor" && value == 1);
        var indices = resetVideo ? Enumerable.Range(0, slices.Count).Where(i =>
            video[slices[i].ClipIndex].Original?.Kind is TimelineClipKind.VideoSource or TimelineClipKind.ExternalVideo).ToArray()
            : TimingIndices(slices.Count);
        if (indices.Length == 0 || (!resetVideo && !IsFrameGridMode)) return;
        StopPlaybackRequested?.Invoke();
        int focus = resetVideo ? Math.Clamp(FindCurrentEffectiveSliceIndex(slices), 0, slices.Count - 1)
            : indices.Contains(_primarySelectedSliceIndex) ? _primarySelectedSliceIndex : indices[0];
        var targets = new Dictionary<int, long>();
        var snapshots = new Dictionary<int, string>();
        var scaled = mode == "total" ? TimelineProjection.ScaleDurations(indices.Select(i =>
            slices[i].TimelineEndUs - slices[i].TimelineStartUs).ToArray(), value / 1000) : null;
        // Realign restored pictures with the same rounded boundaries as a
        // freshly timed sequence (e.g. 41667, 41666, 41667 at 24 fps).
        int groupStart = 0;
        bool allImages = CanSortFrameSequence;
        for (int j = 0; j < indices.Length; j++)
        {
            int i = indices[j];
            var slice = slices[i];
            var clip = video[slice.ClipIndex];
            long current = slice.TimelineEndUs - slice.TimelineStartUs;
            if (restore && !clip.HasCustomTime) continue;
            double original = clip.HasCustomTime ? clip.OriginalDurationUs : current;
            if (clip.Kind == TimelineClipKind.ExternalImage)
            {
                if (!allImages && video[groupStart].LogicalClipId != clip.LogicalClipId)
                {
                    groupStart = slice.ClipIndex;
                    while (groupStart > 0 && video[groupStart - 1].LogicalClipId == clip.LogicalClipId) groupStart--;
                }
                original = restore ? TimelineProjection.PeriodAt(clip.DefaultPeriodUs, slice.ClipIndex - groupStart)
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
            if (target == current || clip.Kind != TimelineClipKind.ExternalVideo) continue;
            var owner = CurrentTimelineProjection.VideoClips[slice.ClipIndex];
            long timestamp = clip.SourceStartUs + slice.TimelineStartUs - owner.TimelineStartUs;
            string path = Path.Combine(Path.GetTempPath(), "LivePhotoBox", "edit-ext-cover-cache", $"hold_{Guid.NewGuid():N}.jpg");
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var result = await NativeMediaService.TryExtractVideoFrameAsync(clip.AssetPath!, path,
                    ImageContainer.Jpeg, timestamp, -1, null, 0, 98);
                if (!result.Succeeded) throw new IOException(result.Diagnostic);
                if (!ReferenceEquals(CurrentDraft, before) || !ReferenceEquals(CurrentDocument, doc))
                {
                    DeleteCoverSnapshot(path);
                    return;
                }
                _coverSnapshots.Add(path);
                snapshots[i] = path;
            }
            catch (Exception)
            {
                DeleteCoverSnapshot(path);
                ((IEditExportProgressNotifier)this).NotifyGuardError(ZhTiming ? "无法读取该视频帧，时长未更改" : "Could not read frame. Timing unchanged.");
                return;
            }
        }
        var edit = TimelineProjection.RetimePictures(video, audio, slices, targets, focus, restore, snapshots);
        if (!CommitFrameEdit(edit) || resetVideo || indices.Length < 2) return;
        _selectedFrameSliceIndices.UnionWith(indices);
        _primarySelectedSliceIndex = focus;
        NotifyClipBindingsChanged();
        NotifyTimelineVisualChanged();
    }

    private ImmutableList<TimelineVideoClip>? _lastTimingVideo;
    private Guid? _lastTimingGroup;
    private double _lastTimingFps;
    private bool _lastTimingAllImages;

    private void NotifyTimingChanged()
    {
        // A playback tick moves the cursor. Do not rewrite the numeric editors
        // or recalculate the sequence totals unless the timing scope changed.
        var video = HasDocument ? EffectiveVideoClips : null;
        bool changed = !ReferenceEquals(video, _lastTimingVideo);
        if (changed) _lastTimingAllImages = CanSortFrameSequence;
        Guid? group = video != null && !_lastTimingAllImages &&
            CurrentTimingClip is { Kind: TimelineClipKind.ExternalImage } image ? image.LogicalClipId : null;
        if (!changed && _lastTimingGroup == group && _lastTimingFps == EffectiveTimelineFps) return;
        _lastTimingVideo = video;
        _lastTimingGroup = group;
        _lastTimingFps = EffectiveTimelineFps;
        OnPropertyChanged(nameof(ShowTimingSequence));
        OnPropertyChanged(nameof(ShowVideoTiming));
        OnPropertyChanged(nameof(CanResetVideoTime));
        OnPropertyChanged(nameof(VideoTimingSummary));
        OnPropertyChanged(nameof(SequenceTimingSummary));
        OnPropertyChanged(nameof(HasTimingOverrides));
        OnPropertyChanged(nameof(DefaultMilliseconds));
        OnPropertyChanged(nameof(SequenceFps));
        OnPropertyChanged(nameof(SequenceSeconds));
    }
}
