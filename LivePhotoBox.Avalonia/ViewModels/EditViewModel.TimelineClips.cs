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
using LivePhotoBox.Avalonia.Services;
using LivePhotoBox.Interop;
using LivePhotoBox.Models;

namespace LivePhotoBox.Avalonia.ViewModels;

public sealed partial class EditViewModel
{
    private Guid? _selectedVideoClipId;
    private Guid? _selectedAudioClipId;
    private long _playheadEffectiveUs;
    private long _playheadEffectiveFrameEndUs;
    private TimelineProjection _cachedProjection = TimelineProjection.Empty;
    private readonly TimelinePreviewProxyService _previewProxyService = new();
    private bool _previewProxyHooked;
    private bool _isPreviewProxyRendering;

    public bool IsPreviewProxyRendering => _isPreviewProxyRendering;
    private ImmutableList<TimelineVideoClip> _defaultVideoClipsCache = ImmutableList<TimelineVideoClip>.Empty;
    private ImmutableList<TimelineAudioClip> _defaultAudioClipsCache = ImmutableList<TimelineAudioClip>.Empty;
    private long _defaultClipsDurationUs;
    private bool _defaultClipsHasAudio;

    // 拖拽片段边缘时的实时预览态（松手后一次性提交至 Undo 栈）
    private ImmutableList<TimelineVideoClip>? _liveTrimPreviewVideos;
    private ImmutableList<TimelineAudioClip>? _liveTrimPreviewAudios;
    private ImmutableList<TimelineVideoClip>? _trimBaselineVideos;
    private ImmutableList<TimelineAudioClip>? _trimBaselineAudios;

    public Guid? SelectedVideoClipId => _selectedVideoClipId;
    public Guid? SelectedAudioClipId => _selectedAudioClipId;
    public bool HasSelectedVideoClip => _selectedVideoClipId.HasValue;
    public bool HasSelectedAudioClip => _selectedAudioClipId.HasValue;
    public bool HasAnySelectedClip => _selectedVideoClipId.HasValue || _selectedAudioClipId.HasValue;

    public bool IsAudioLinked => CurrentDraft.IsAudioLinked;

    public long PlayheadEffectiveUs => _playheadEffectiveUs;
    public long PlayheadEffectiveFrameEndUs => _playheadEffectiveFrameEndUs;
    public double EffectiveTimelineFps => EffectiveVideoFps > 1.0 ? EffectiveVideoFps : 30.0;

    public bool IsSelectedPairLinked
    {
        get
        {
            if (!_selectedVideoClipId.HasValue && !_selectedAudioClipId.HasValue)
                return false;
            var audios = EffectiveAudioClips;
            if (_selectedAudioClipId.HasValue)
            {
                var a = audios.FirstOrDefault(x => x.ClipId == _selectedAudioClipId.Value);
                if (a != null && a.LinkedVideoClipId.HasValue)
                    return !_selectedVideoClipId.HasValue || a.LinkedVideoClipId == _selectedVideoClipId;
            }
            if (_selectedVideoClipId.HasValue)
            {
                return audios.Any(x => x.LinkedVideoClipId == _selectedVideoClipId.Value);
            }
            return false;
        }
    }

    public bool CanLinkSelectedClips =>
        HasDocument && HasEffectiveMotionVideo && !IsExportInProgress &&
        _selectedVideoClipId.HasValue && _selectedAudioClipId.HasValue && !IsSelectedPairLinked;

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
            if (_liveTrimPreviewVideos != null)
                return _liveTrimPreviewVideos;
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
            if (_liveTrimPreviewAudios != null)
                return _liveTrimPreviewAudios;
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

    public bool HasModifiedTimelineClips => CurrentDraft.HasModifiedTimelineClips(CurrentDocument);

    public bool CanSplitAtPlayhead =>
        HasDocument && HasEffectiveMotionVideo && !IsExportInProgress &&
        TimelineProjection.CanSplitAt(
            EffectiveVideoClips,
            EffectiveAudioClips,
            _playheadEffectiveUs,
            IsAudioLinked,
            _selectedAudioClipId);

    public bool CanDeleteSelectedClip
    {
        get
        {
            if (!HasDocument || !HasEffectiveMotionVideo || IsExportInProgress)
                return false;
            if (_selectedAudioClipId.HasValue && !_selectedVideoClipId.HasValue)
            {
                var targetA = EffectiveAudioClips.FirstOrDefault(c => c.ClipId == _selectedAudioClipId.Value);
                if (targetA == null) return false;
                return targetA.LinkedVideoClipId.HasValue ? EffectiveVideoClips.Count > 1 : true;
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

            bool isZh = AvaloniaLocalizationService.Instance.IsChineseUi;
            var proj = CurrentTimelineProjection;

            if (_selectedVideoClipId.HasValue)
            {
                var vc = proj.FindVideoClip(_selectedVideoClipId.Value);
                if (vc.HasValue)
                {
                    double durSec = vc.Value.DurationUs / 1_000_000.0;
                    string kindTag = vc.Value.Clip.Kind switch
                    {
                        TimelineClipKind.FreezeFrame => isZh ? "定格" : "Freeze",
                        TimelineClipKind.ExternalImage => isZh ? "图片" : "Image",
                        TimelineClipKind.ExternalVideo => isZh ? "外部视频" : "Ext Video",
                        _ => isZh ? "片段" : "Clip"
                    };
                    return $"{kindTag} {vc.Value.Index + 1}/{proj.VideoClips.Count} · {durSec:F2}s";
                }
            }

            if (_selectedAudioClipId.HasValue)
            {
                var ac = proj.FindAudioClip(_selectedAudioClipId.Value);
                if (ac.HasValue)
                {
                    double durSec = ac.Value.DurationUs / 1_000_000.0;
                    string muteTag = ac.Value.Clip.IsMuted ? (isZh ? " · 已静音" : " · Muted") : string.Empty;
                    return isZh
                        ? $"音频段 {ac.Value.Index + 1}/{proj.AudioClips.Count} · {durSec:F2}s{muteTag}"
                        : $"Audio {ac.Value.Index + 1}/{proj.AudioClips.Count} · {durSec:F2}s{muteTag}";
                }
            }

            double curSec = Math.Max(0L, _playheadEffectiveUs) / 1_000_000.0;
            double totSec = Math.Max(0L, EffectiveTimelineDurationUs) / 1_000_000.0;
            return proj.VideoClips.Count > 1
                ? (isZh
                    ? $"{proj.VideoClips.Count} 段 · {curSec:F2}s / {totSec:F2}s"
                    : $"{proj.VideoClips.Count} clips · {curSec:F2}s / {totSec:F2}s")
                : $"{curSec:F2}s / {totSec:F2}s";
        }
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
        _playheadEffectiveUs = 0L;
        _liveTrimPreviewVideos = null;
        _liveTrimPreviewAudios = null;
        _trimBaselineVideos = null;
        _trimBaselineAudios = null;
        _defaultVideoClipsCache = ImmutableList<TimelineVideoClip>.Empty;
        _defaultAudioClipsCache = ImmutableList<TimelineAudioClip>.Empty;
        _defaultClipsDurationUs = 0L;
        EnsureProjectionUpToDate();
    }

    public void SelectVideoClip(Guid? clipId, bool additive = false)
    {
        _selectedVideoClipId = clipId;
        if (!additive)
        {
            if (clipId.HasValue)
            {
                var linkedA = EffectiveAudioClips.FirstOrDefault(a => a.LinkedVideoClipId == clipId.Value);
                _selectedAudioClipId = linkedA?.ClipId;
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

    public void SelectAudioClip(Guid? audioClipId, bool additive = false)
    {
        _selectedAudioClipId = audioClipId;
        if (!additive)
        {
            if (audioClipId.HasValue)
            {
                var a = EffectiveAudioClips.FirstOrDefault(x => x.ClipId == audioClipId.Value);
                _selectedVideoClipId = a?.LinkedVideoClipId;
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
        if (!_selectedVideoClipId.HasValue && !_selectedAudioClipId.HasValue)
            return;
        _selectedVideoClipId = null;
        _selectedAudioClipId = null;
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
        long maxUs = Math.Max(0L, proj.EffectiveVideoDurationUs > 0L ? proj.EffectiveVideoDurationUs : TotalDurationUs);
        long clamped = Math.Clamp(effectiveUs, 0L, maxUs);
        long[] pts = GetCachedTimelineFrameStartUs();
        double fps = EffectiveTimelineFps;

        long nextEffUs;
        long nextFrameEndUs;
        if (snapToFrameBoundary && proj.TrySnapEffectiveUsToFrameSpan(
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
            long stepUs = Math.Max(16_667L, (long)Math.Round(1_000_000.0 / fps));
            nextFrameEndUs = Math.Min(maxUs, clamped + stepUs);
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
            else if (mapped.Value.SourceFrameIndex >= 0 && mapped.Value.SourceFrameIndex < TimelineFrames.Count)
            {
                _playheadFrameIndex = mapped.Value.SourceFrameIndex;
                _playheadTimestampUs = TimelineFrames[mapped.Value.SourceFrameIndex].TimestampUs;
                if (emitPreview)
                    EmitCanvasPreviewForFrame(TimelineFrames[mapped.Value.SourceFrameIndex]);
            }
        }

        UpdateFramePositionSummaryText();
        OnPropertyChanged(nameof(PlayheadEffectiveUs));
        OnPropertyChanged(nameof(PlayheadEffectiveFrameEndUs));
        OnPropertyChanged(nameof(PlayheadFrameIndex));
        OnPropertyChanged(nameof(PlayheadTimestampUs));
        OnPropertyChanged(nameof(FormattedCurrentTimecode));
        OnPropertyChanged(nameof(TimelineClipSummaryText));
        OnPropertyChanged(nameof(CanSplitAtPlayhead));
        NotifyTimelineVisualChanged();
    }

    /// <summary>
    /// 在有效波纹时间轴上严格逐帧步进（按离散帧切片精确移动，跨片段接缝无缝前进/后退）。
    /// </summary>
    public void StepEffectiveFrame(int delta)
    {
        if (delta == 0 || !HasEffectiveMotionVideo)
            return;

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

        OnPropertyChanged(nameof(PlayheadEffectiveUs));
        OnPropertyChanged(nameof(PlayheadFrameIndex));
        OnPropertyChanged(nameof(FormattedCurrentTimecode));
        OnPropertyChanged(nameof(TimelineClipSummaryText));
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
    public void DeleteSelectedClip()
    {
        if (!CanDeleteSelectedClip)
            return;

        StopPlaybackRequested?.Invoke();
        var videos = EffectiveVideoClips;
        var audios = EffectiveAudioClips;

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
            var res = TimelineProjection.UnlinkClip(
                EffectiveVideoClips, EffectiveAudioClips, _selectedVideoClipId, _selectedAudioClipId);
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
        var target = ResolveTargetAudioClip();
        if (target == null || target.IsSilenceSpacer)
            return;

        var nextAudios = TimelineProjection.ToggleMuteAudioClip(EffectiveAudioClips, target.ClipId);
        if (ReferenceEquals(nextAudios, EffectiveAudioClips))
            return;

        CommitTimelineClipEdit(new TimelineEditResult(
            EffectiveVideoClips,
            nextAudios,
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
        try
        {
            var facts = await NativeMediaService.ProbeVideoAsync(picked);
            if (facts.DurationSeconds > 0.05)
                durUs = (long)Math.Round(facts.DurationSeconds * 1_000_000.0);
        }
        catch { }

        var extClip = TimelineVideoClip.CreateExternalVideo(picked, durUs);
        var res = TimelineProjection.InsertStaticClipAt(
            EffectiveVideoClips,
            EffectiveAudioClips,
            _playheadEffectiveUs,
            extClip,
            IsAudioLinked);

        if (res.Changed)
            CommitTimelineClipEdit(res);
    }

    /// <summary>
    /// 同步检查当前剪辑状态是否已有可直接用于零切换拖拽/播放的预览代理文件。
    /// </summary>
    public bool TryGetCachedCompositeProxyPath(out string? proxyPath)
    {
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
        SeekEffectiveTimelineUs(res.Changed ? res.NextPlayheadTimelineUs : _playheadEffectiveUs, emitPreview: true);
    }

    public void PreviewAudioClipEdgeTrim(Guid audioClipId, bool isStartEdge, long deltaUs)
    {
        if (_trimBaselineVideos == null || _trimBaselineAudios == null)
            return;

        var res = TimelineProjection.TrimAudioClipEdge(
            _trimBaselineVideos,
            _trimBaselineAudios,
            audioClipId,
            isStartEdge,
            deltaUs);

        _liveTrimPreviewVideos = res.VideoClips;
        _liveTrimPreviewAudios = res.AudioClips;
        EnsureProjectionUpToDate();
        NotifyClipBindingsChanged();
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

        if (finalV == null || finalA == null || baseV == null || baseA == null)
            return;

        if (finalV.SequenceEqual(baseV) && finalA.SequenceEqual(baseA))
        {
            EnsureProjectionUpToDate();
            NotifyTimelineVisualChanged();
            return;
        }

        CommitTimelineClipEdit(new TimelineEditResult(
            finalV,
            finalA,
            _selectedVideoClipId,
            _selectedAudioClipId,
            _playheadEffectiveUs,
            Changed: true));
    }

    public void CancelClipEdgeTrim()
    {
        _liveTrimPreviewVideos = null;
        _liveTrimPreviewAudios = null;
        _trimBaselineVideos = null;
        _trimBaselineAudios = null;
        EnsureProjectionUpToDate();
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
        if (_selectedVideoClipId.HasValue && CurrentTimelineProjection.FindVideoClip(_selectedVideoClipId.Value) is null)
            _selectedVideoClipId = null;
        if (_selectedAudioClipId.HasValue && CurrentTimelineProjection.FindAudioClip(_selectedAudioClipId.Value) is null)
            _selectedAudioClipId = null;

        long maxUs = Math.Max(0L, EffectiveTimelineDurationUs);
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
        OnPropertyChanged(nameof(CanLinkSelectedClips));
        OnPropertyChanged(nameof(CanUnlinkSelectedClips));
        OnPropertyChanged(nameof(CanToggleLinkOrUnlinkSelectedClips));
        OnPropertyChanged(nameof(LinkUnlinkButtonLabel));
        OnPropertyChanged(nameof(PlayheadEffectiveUs));
        OnPropertyChanged(nameof(PlayheadEffectiveFrameEndUs));
        OnPropertyChanged(nameof(EffectiveTimelineDurationUs));
        OnPropertyChanged(nameof(HasModifiedTimelineClips));
        OnPropertyChanged(nameof(CanSplitAtPlayhead));
        OnPropertyChanged(nameof(CanDeleteSelectedClip));
        OnPropertyChanged(nameof(CanToggleMuteSelectedAudioClip));
        OnPropertyChanged(nameof(IsTargetAudioClipMuted));
        OnPropertyChanged(nameof(DeleteSelectedClipButtonLabel));
        OnPropertyChanged(nameof(AudioLinkButtonTooltip));
        OnPropertyChanged(nameof(TimelineClipSummaryText));
        OnPropertyChanged(nameof(FormattedCurrentTimecode));
        OnPropertyChanged(nameof(FormattedTotalDuration));
    }
}
