using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LivePhotoBox.Interop;
using LivePhotoBox.Media;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Models;
using LivePhotoBox.Services;

namespace LivePhotoBox.ViewModels.Editor;

/// <summary>
/// 封面选择、封面/动态预览切换、原图对比、OPPO 原始封面缩略图与封面/视频槽位管理子 ViewModel。
/// 统一使用 <see cref="EditCoverSelection"/> 事实模型与 <see cref="EditThumbnailLeaseBox{TLease}"/> 安全租约容器。
/// </summary>
public sealed partial class EditCoverViewModel : ObservableObject, IDisposable
{
    private readonly EditViewModel _host;
    private readonly EditDraftStore _draftStore;
    private readonly EditThumbnailLeaseBox<BitmapLease> _coverThumbBox;
    private readonly EditThumbnailLeaseBox<TimelineFrameCacheService.FilmstripBitmapLease> _coverFrameThumbBox;
    private readonly EditThumbnailLeaseBox<OwnedBitmapLease> _originalCoverThumbBox;
    private readonly List<string> _coverSnapshots = new();

    private string? _lastCoverThumbPath;
    private int _sourceCoverIndex = -1;
    private long _coverReadVersion;
    private bool _showingCover;
    private CancellationTokenSource? _originalCoverCts;
    private volatile bool _disposed;

    [ObservableProperty] private bool _isComparingOriginalCover;

    public EditCoverViewModel(EditViewModel host, EditDraftStore draftStore)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _draftStore = draftStore ?? throw new ArgumentNullException(nameof(draftStore));

        _coverThumbBox = new EditThumbnailLeaseBox<BitmapLease>(
            lease => lease.IsDisposed ? null : lease.Bitmap,
            NotifyCoverThumbProperties);
        _coverFrameThumbBox = new EditThumbnailLeaseBox<TimelineFrameCacheService.FilmstripBitmapLease>(
            lease => lease.Bitmap,
            NotifyCoverThumbProperties);
        _originalCoverThumbBox = new EditThumbnailLeaseBox<OwnedBitmapLease>(
            lease => lease.BitmapOrNull,
            NotifyOriginalCoverThumbProperties);
    }

    private EditDraftState CurrentDraft => _draftStore.CurrentDraft;
    private EditDocument? CurrentDocument => _host.CurrentDocument;

    internal int SourceCoverIndex
    {
        get => _sourceCoverIndex;
        set => _sourceCoverIndex = value;
    }

    public bool ShowingCover => _showingCover;

    internal void SetShowingCover(bool value, bool notify = true)
    {
        if (_showingCover == value)
            return;
        _showingCover = value;
        if (notify)
            NotifyPreviewKind();
    }

    public bool ShowPreviewSwitcher =>
        !_host.Timeline.IsTimelinePlaying &&
        !IsComparingOriginalCover &&
        _host.Timeline.HasTimelineFrames &&
        _host.HasEffectiveLivePhoto;

    /// <summary>
    /// 允许在实况照片、以及存在画面变换或替换封面的纯静态照片上执行“按住对比原图”。
    /// </summary>
    public bool CanCompareOriginalCover =>
        _host.HasDocument &&
        !_host.IsSelectedFileVideo &&
        !_host.IsSelectedPairIncomplete &&
        (_host.HasEffectiveLivePhoto ||
         _draftStore.Evaluation.HasTransformChange ||
         _draftStore.Evaluation.HasCoverChange);

    public bool ShowCanvasPreviewBadge =>
        _host.HasDocument &&
        !_host.Timeline.IsTimelinePlaying &&
        !ShowPreviewSwitcher &&
        (IsComparingOriginalCover || _showingCover || _host.Timeline.HasTimelineFrames);

    public string CanvasPreviewBadgeText
    {
        get
        {
            if (!_host.HasDocument || CurrentDocument == null)
                return string.Empty;

            if (IsComparingOriginalCover)
            {
                return ResourceService.Format(
                    "EditPage_CanvasBadgeComparingOriginal",
                    FormatResolutionWithHdr(CurrentDocument.Width, CurrentDocument.Height, CurrentDocument.HasGainMap));
            }

            if (_host.Timeline.IsTimelinePlaying)
            {
                double totalSec = _host.Timeline.PlaybackDurationSeconds > 0
                    ? _host.Timeline.PlaybackDurationSeconds
                    : Math.Max(0, _host.Timeline.TotalDurationUs / 1_000_000.0);
                return ResourceService.Format(
                    "EditPage_CanvasBadgePlaying",
                    $"{_host.Timeline.PlaybackCurrentSeconds:F2}s",
                    $"{totalSec:F2}s");
            }

            if (_showingCover)
                return ResourceService.GetString("EditPage_CanvasBadgeCoverPhoto");

            int index = _host.Timeline.FindCurrentEffectiveSliceIndex(_host.Timeline.GetCurrentEffectiveSlices());
            if (index < 0)
                return string.Empty;
            return ResourceService.Format("EditPage_CanvasBadgeVideoFrameIndexFmt", index + 1);
        }
    }

    internal TimelineCoverMapping? PlayheadPicture =>
        _host.HasDocument && _host.Timeline.HasTimelineFrames
            ? _host.Timeline.CurrentTimelineProjection.PictureAt(
                Math.Min(_host.Timeline.PlayheadEffectiveUs, Math.Max(0L, _host.Timeline.EffectiveTimelineDurationUs - 1)),
                _host.Timeline.GetCachedTimelineFrameStartUs(),
                _host.Timeline.TotalDurationUs,
                _host.Timeline.EffectiveTimelineFps)
            : null;

    public bool CoverFollowsFrame =>
        CurrentDraft.CoverSelection?.FollowsClip ??
        CurrentDraft.Position?.FollowsFrame ??
        (_host.IsImageSequenceDocument && CurrentDraft.ReplacedCoverPath == null);

    public bool HasCoverPosition => GetEffectiveCoverMapping().HasValue;

    public bool IsPlayheadOnEffectiveCover =>
        GetEffectiveCoverMapping() is { } cover &&
        PlayheadPicture is { } picture &&
        cover.TimelineUs == picture.TimelineUs;

    private bool HasMultipleCoverCandidates =>
        _host.Timeline.SelectedFrameSliceIndices.Count > 1;

    internal bool CanPickPicture =>
        _host.HasDocument &&
        _host.HasEffectiveMotionVideo &&
        !HasMultipleCoverCandidates &&
        !_host.Output.IsExportInProgress &&
        PlayheadPicture.HasValue;

    public bool CanSetCoverPosition =>
        CanPickPicture && _host.HasEffectiveCoverPhoto && !IsPlayheadOnEffectiveCover;

    public bool CanJumpToMatchedCoverFrame =>
        HasCoverPosition && _host.Timeline.HasTimelineFrames && !_host.Output.IsExportInProgress;

    public bool IsCurrentCoverFrame =>
        !HasMultipleCoverCandidates && CoverFollowsFrame && IsPlayheadOnEffectiveCover;

    public bool CanMarkSelectedFrameAsCover => CanPickPicture && !IsCurrentCoverFrame;

    public bool CanUseVideoFrameAsCover => _host.IsSelectedFileVideo && CanPickPicture;

    public bool ShowCoverChooser =>
        _showingCover &&
        _host.HasEffectiveCoverPhoto &&
        _host.HasEffectiveMotionVideo &&
        !HasMultipleCoverCandidates &&
        !IsCurrentCoverFrame;

    public string CoverActionText => IsCurrentCoverFrame
        ? ResourceService.GetString("EditPage_CoverActionAlreadySet")
        : ShowCoverChooser
            ? ResourceService.GetString("EditPage_CoverActionPickFrame")
            : ResourceService.GetString("EditPage_CoverActionSet");

    public string InspectorExtractCoverLabel => IsCurrentCoverFrame
        ? ResourceService.GetString("EditPage_CoverActionAlreadySet")
        : ResourceService.GetString("EditPage_CoverExtractFromFrame");

    public string SetCoverPositionLabel => ResourceService.GetString("EditPage_CoverMatchToPlayheadKeepPhoto");
    public string MatchFrameActionText => ResourceService.GetString("EditPage_CoverMatchFrameOnly");
    public string SetCoverPositionHint => ResourceService.GetString("EditPage_CoverPositionHint");
    public string NoCoverPositionHint => ResourceService.GetString("EditPage_CoverNoPositionHint");

    public string PlayheadTargetCaption
    {
        get
        {
            if (!_host.HasEffectiveMotionVideo || !_host.Timeline.HasTimelineFrames)
                return string.Empty;

            int ordinal = int.TryParse(_host.Timeline.TimelineFrameReadoutCurrentText, out int parsed) && parsed >= 1
                ? parsed
                : Math.Max(1, _host.Timeline.PlayheadFrameIndex + 1);
            return ResourceService.Format("EditPage_CoverPlayheadTargetFmt", ordinal);
        }
    }

    public bool ShowPlayheadTargetCaption =>
        _host.HasEffectiveMotionVideo && !string.IsNullOrEmpty(PlayheadTargetCaption);

    public string CoverLocationLabel => HasCoverPosition
        ? _host.PhotoInfo.CoverTimingDetail
        : (CurrentDraft.Position is { TimelineUs: null } ||
           CurrentDraft.CoverSelection is { LinkedTimelineUs: null, FollowsClip: false })
            ? ResourceService.GetString("EditPage_CoverLocationPhotoKeptNoFrame")
            : ResourceService.GetString("EditPage_CoverLocationNone");

    public string SetCoverButtonLabel => IsCurrentCoverFrame
        ? ResourceService.GetString("EditPage_CoverCurrentLabel")
        : ShowCoverChooser
            ? ResourceService.GetString("EditPage_CoverPickVideoFrame")
            : ResourceService.GetString("EditPage_CoverUseFrameLabel");

    public string SetCoverButtonTooltip
    {
        get
        {
            if (HasMultipleCoverCandidates)
                return ResourceService.GetString("EditPage_CoverTipSelectSingle");
            if (IsCurrentCoverFrame)
                return SetCoverButtonLabel;
            if (ShowCoverChooser)
                return ResourceService.GetString("EditPage_CoverTipPreviewFirst");

            string action = ResourceService.GetString("EditPage_CoverTipUseFrameAction");
            uint videoW = _host.Timeline.ProbedVideoWidth;
            uint videoH = _host.Timeline.ProbedVideoHeight;
            if (!_host.HasEffectiveCoverPhoto || videoW == 0 || videoH == 0 ||
                PlayheadPicture is not { SourceFrameIndex: >= 0 } picture ||
                _host.Timeline.CurrentTimelineProjection.VideoClips[picture.ClipIndex].Clip.DisplayImagePath != null)
            {
                return action;
            }

            var (width, height) = _host.EffectivePhotoDimensions;
            if ((long)width * height <= (long)videoW * videoH)
                return action;

            return action + Environment.NewLine + ResourceService.Format("EditPage_CoverTipLowerResWarningFmt", videoW, videoH);
        }
    }

    public string CurrentCoverStatusText
    {
        get
        {
            if (!_host.HasEffectiveCoverPhoto)
                return string.Empty;

            string source = CoverFollowsFrame
                ? (_host.IsImageSequenceDocument || (CurrentDraft.ReplacedCoverPath != null && !IsSnapshotCover)
                    ? ResourceService.GetString("EditPage_CoverSourceTimelinePicture")
                    : ResourceService.GetString("EditPage_CoverSourceVideoFrame"))
                : CurrentDraft.SelectedCoverFrameIndex.HasValue || IsSnapshotCover
                    ? ResourceService.GetString("EditPage_CoverSourceSavedFrame")
                    : CurrentDraft.ReplacedCoverPath != null
                        ? ResourceService.GetString("EditPage_CoverSourceCustomPhoto")
                        : ResourceService.GetString("EditPage_CoverSourceOriginalPhoto");

            var (w, h) = _host.EffectivePhotoDimensions;
            return w > 0 && h > 0 ? $"{source} · {w} × {h}" : source;
        }
    }

    public bool ShowCoverSlotResetButton =>
        _host.HasDocument &&
        (_draftStore.Evaluation.HasCoverChange || (!_host.HasEffectiveMotionVideo && _host.HasExplicitCoverImage));

    public bool ShowVideoSlotResetButton =>
        _host.HasDocument &&
        (_draftStore.Evaluation.HasVideoAssetChange || (!_host.HasEffectiveCoverPhoto && _host.IsSelectedFileVideo));

    public string CoverSlotResetLabel => _host.IsSelectedFileVideo
        ? ResourceService.GetString("EditPage_InspectorRemoveAction")
        : _draftStore.Evaluation.HasCoverChange
            ? ResourceService.GetString("EditPage_InspectorRestoreAction")
            : ResourceService.GetString("EditPage_InspectorRemoveAction");

    public string VideoSlotResetLabel => _draftStore.Evaluation.HasVideoAssetChange
        ? ResourceService.GetString("EditPage_InspectorRestoreAction")
        : ResourceService.GetString("EditPage_InspectorRemoveAction");

    public Bitmap? CurrentCoverThumbnail => _coverFrameThumbBox.Bitmap ?? _coverThumbBox.Bitmap;
    public bool HasCurrentCoverThumbnail => CurrentCoverThumbnail != null;

    public Bitmap? OriginalCoverThumbnail => _originalCoverThumbBox.Bitmap;
    public bool HasOriginalCoverThumbnail => OriginalCoverThumbnail != null;

    private bool IsSnapshotCover =>
        CurrentDraft.ReplacedCoverPath is { } path && _coverSnapshots.Contains(path);

    partial void OnIsComparingOriginalCoverChanged(bool value)
    {
        NotifyPreviewKind();
        _host.NotifyTransformCanvasChanged();
    }

    // ══════════════════════════════════════════════════════════════
    //  封面映射、跟踪与 EditCoverSelection 统一模型
    // ══════════════════════════════════════════════════════════════

    public TimelineCoverMapping? GetEffectiveCoverMapping()
    {
        if (!_host.HasDocument || !_host.Timeline.HasTimelineFrames)
            return null;

        var proj = _host.Timeline.CurrentTimelineProjection;
        long[] pts = _host.Timeline.GetCachedTimelineFrameStartUs();
        long totalDur = _host.Timeline.TotalDurationUs;
        double fps = _host.Timeline.EffectiveTimelineFps;

        if (CurrentDraft.CoverSelection is { } sel &&
            (sel.LinkedTimelineUs.HasValue || !sel.FollowsClip))
        {
            return sel.LinkedTimelineUs is long selTime
                ? proj.PictureAt(selTime, pts, totalDur, fps)
                : null;
        }

        if (CurrentDraft.Position is { } position)
        {
            return position.TimelineUs is long time
                ? proj.PictureAt(time, pts, totalDur, fps)
                : null;
        }

        if (CurrentDraft.ReplacedCoverPath != null || CurrentDraft.ReplacedVideoPath != null)
            return null;

        if (_host.IsImageSequenceDocument)
            return proj.PictureAt(0, pts, totalDur, fps);

        int idx = CurrentDraft.SelectedCoverFrameIndex ?? _sourceCoverIndex;
        return idx < 0
            ? null
            : proj.MapSourceFrameToTimeline(idx, pts, totalDur, CurrentDraft.SelectedCoverClipId);
    }

    internal string? ResolveSelectedCoverClipImagePath()
    {
        var proj = _host.Timeline.CurrentTimelineProjection;
        Guid? covClipId = CurrentDraft.CoverSelection?.ClipId ?? CurrentDraft.SelectedCoverClipId;
        if (covClipId is Guid id &&
            proj.FindVideoClip(id) is { } covClip &&
            covClip.Clip.DisplayImagePath is { Length: > 0 } p &&
            File.Exists(p))
        {
            return p;
        }

        if (_host.IsImageSequenceDocument &&
            CurrentDraft.ReplacedCoverPath == null &&
            CurrentDraft.Position == null &&
            CurrentDraft.CoverSelection is null &&
            proj.VideoClips.Count > 0 &&
            proj.VideoClips[0].Clip.DisplayImagePath is { Length: > 0 } firstPath &&
            File.Exists(firstPath))
        {
            return firstPath;
        }

        return null;
    }

    internal TimelineFrame? ResolveCoverExportFrame()
    {
        if (CurrentDraft.ReplacedCoverPath != null)
            return null;
        if (CurrentDraft.SelectedCoverFrameIndex is int idx && idx >= 0 && idx < _host.Timeline.TimelineFrames.Count)
            return new TimelineFrame { TimestampUs = _host.Timeline.TimelineFrames[idx].TimestampUs, FrameIndex = idx };
        if (CurrentDraft.SelectedCoverTimestampUs is long timestamp)
            return new TimelineFrame { TimestampUs = timestamp, FrameIndex = -1 };
        return null;
    }

    internal EditDraftState UsePicture(EditDraftState draft, TimelineProjection projection, TimelineCoverMapping picture)
    {
        var clip = projection.VideoClips[picture.ClipIndex].Clip;
        if (clip.DisplayImagePath is { } image)
        {
            return draft.WithCoverSelection(new EditCoverSelection
            {
                Kind = EditCoverSourceKind.ExternalImage,
                ImagePath = image,
                OccurrenceId = clip.OccurrenceId,
                ClipId = clip.ClipId,
                LinkedTimelineUs = picture.TimelineUs,
                FollowsClip = true
            });
        }

        if (picture.SourceFrameIndex >= 0)
        {
            int index = picture.SourceFrameIndex;
            long[] pts = _host.Timeline.GetCachedTimelineFrameStartUs();
            long sourceUs = index < pts.Length ? pts[index] : Math.Max(0L, picture.SourceUs);

            return draft.WithCoverSelection(new EditCoverSelection
            {
                Kind = EditCoverSourceKind.TimelineFrame,
                OccurrenceId = clip.OccurrenceId,
                ClipId = picture.ClipId,
                SourceFrameIndex = index,
                SourceUs = sourceUs,
                LinkedTimelineUs = picture.TimelineUs,
                FollowsClip = true
            });
        }

        if (clip.Kind == TimelineClipKind.ExternalVideo && !string.IsNullOrWhiteSpace(clip.AssetPath))
        {
            if (!string.IsNullOrWhiteSpace(draft.ReplacedCoverPath))
            {
                return draft.WithCoverSelection(new EditCoverSelection
                {
                    Kind = EditCoverSourceKind.ExternalImage,
                    ImagePath = draft.ReplacedCoverPath,
                    OccurrenceId = clip.OccurrenceId,
                    ClipId = clip.ClipId,
                    SourceUs = Math.Max(0L, picture.SourceUs),
                    ExternalVideoPath = clip.AssetPath,
                    LinkedTimelineUs = picture.TimelineUs,
                    FollowsClip = true
                });
            }

            return draft.WithCoverSelection(new EditCoverSelection
            {
                Kind = EditCoverSourceKind.TimelineFrame,
                OccurrenceId = clip.OccurrenceId,
                ClipId = clip.ClipId,
                SourceUs = Math.Max(0L, picture.SourceUs),
                ExternalVideoPath = clip.AssetPath,
                LinkedTimelineUs = picture.TimelineUs,
                FollowsClip = true
            });
        }

        return draft with { Position = new(picture.TimelineUs, true) };
    }

    internal EditDraftState FollowCoverAfterEdit(EditDraftState next, TimelineProjection projection)
    {
        if (GetEffectiveCoverMapping() is not { } picture)
            return next;

        var oldProjection = _host.Timeline.CurrentTimelineProjection;
        if (picture.ClipIndex < 0 || picture.ClipIndex >= oldProjection.VideoClips.Count)
            return next;

        if (CurrentDraft.Position == null &&
            CurrentDraft.CoverSelection is null &&
            _host.IsImageSequenceDocument &&
            CurrentDraft.ReplacedCoverPath == null &&
            projection.VideoClips.FirstOrDefault().Clip?.OccurrenceId == oldProjection.VideoClips[picture.ClipIndex].Clip.OccurrenceId)
        {
            return next;
        }

        var old = oldProjection.VideoClips[picture.ClipIndex];
        var moved = projection.FollowPicture(
            old,
            picture,
            _host.Timeline.GetCachedTimelineFrameStartUs(),
            _host.Timeline.TotalDurationUs,
            _host.Timeline.EffectiveTimelineFps);

        if (moved is { } current && CoverFollowsFrame)
            return UsePicture(next, projection, current);

        // A location change must never silently choose a different photograph.
        if (CurrentDraft.Position == null &&
            CurrentDraft.CoverSelection is null &&
            moved?.TimelineUs == picture.TimelineUs &&
            !CoverFollowsFrame)
        {
            return next;
        }

        if (CoverFollowsFrame && old.Clip.DisplayImagePath is { } path)
        {
            return next.WithCoverSelection(new EditCoverSelection
            {
                Kind = EditCoverSourceKind.ExternalImage,
                ImagePath = path,
                LinkedTimelineUs = moved?.TimelineUs,
                FollowsClip = false
            });
        }

        // Preserve exact ExternalVideoPath + SourceUs when an external video clip carrying the cover is deleted!
        if (CoverFollowsFrame && old.Clip.Kind == TimelineClipKind.ExternalVideo && !string.IsNullOrWhiteSpace(old.Clip.AssetPath))
        {
            if (!string.IsNullOrWhiteSpace(next.ReplacedCoverPath))
            {
                return next.WithCoverSelection(new EditCoverSelection
                {
                    Kind = EditCoverSourceKind.ExternalImage,
                    ImagePath = next.ReplacedCoverPath,
                    SourceUs = Math.Max(0L, picture.SourceUs),
                    ExternalVideoPath = old.Clip.AssetPath,
                    LinkedTimelineUs = moved?.TimelineUs,
                    FollowsClip = false
                });
            }

            return next.WithCoverSelection(new EditCoverSelection
            {
                Kind = EditCoverSourceKind.TimelineFrame,
                SourceUs = Math.Max(0L, picture.SourceUs),
                ExternalVideoPath = old.Clip.AssetPath,
                LinkedTimelineUs = moved?.TimelineUs,
                FollowsClip = false
            });
        }

        // Preserve untouched original still photo status (IsUserOverride = false) when auto-reanchoring after a timeline edit.
        return next.WithReanchoredCover(moved?.TimelineUs, preserveFollowsClip: false);
    }

    internal void RestorePicture(TimelineVideoClip clip, int index, long time)
    {
        var edit = new TimelineEditResult(
            _host.Timeline.EffectiveVideoClips.SetItem(index, clip with { FrameImagePath = null }),
            _host.Timeline.EffectiveAudioClips,
            clip.ClipId,
            null,
            time,
            Changed: true);

        if (clip.Kind == TimelineClipKind.ExternalVideo &&
            CoverFollowsFrame &&
            GetEffectiveCoverMapping() is { } position &&
            position.ClipIndex == index)
        {
            _ = MarkExternalVideoFrameAsCoverAsync(clip.AssetPath!, clip.OccurrenceId, position, edit);
        }
        else
        {
            _host.Timeline.CommitFrameEdit(edit);
        }
    }

    // ══════════════════════════════════════════════════════════════
    //  稳定封面与对应帧命令契约
    // ══════════════════════════════════════════════════════════════

    /// <summary>
    /// 始终确定性的一键“从当前帧提取封面”命令。
    /// </summary>
    [RelayCommand]
    public void ExtractCurrentFrameAsCover() => MarkSelectedFrameAsCover(null);

    /// <summary>
    /// 保留封面照片像素，仅将封面关联到当前播放头对应动态帧。
    /// </summary>
    [RelayCommand]
    public void MatchCoverToPlayhead() => SetCoverPosition();

    /// <summary>
    /// 跳转到当前封面对应的动态视频帧。
    /// </summary>
    [RelayCommand]
    public void JumpToMatchedCoverFrame()
    {
        if (!CanJumpToMatchedCoverFrame)
            return;
        _host.RequestStopPlayback();
        _host.Timeline.GoToKeyPhoto();
    }

    [RelayCommand]
    public void SetCoverPosition()
    {
        if (!CanSetCoverPosition || PlayheadPicture is not { } picture)
            return;

        _host.RequestStopPlayback();
        var draft = CurrentDraft;
        if (ResolveSelectedCoverClipImagePath() is { } image && draft.ReplacedCoverPath == null)
        {
            draft = draft.WithCoverSelection(new EditCoverSelection
            {
                Kind = EditCoverSourceKind.ExternalImage,
                ImagePath = image,
                LinkedTimelineUs = picture.TimelineUs,
                FollowsClip = false
            });
        }
        else
        {
            EditCoverSelection effective = draft.ResolveEffectiveCoverSelection();
            draft = draft.WithCoverSelection(effective with
            {
                ClipId = null,
                LinkedTimelineUs = picture.TimelineUs,
                FollowsClip = false,
                IsUserOverride = true
            });
        }

        _draftStore.Commit(draft);
        PreviewMotion();
    }

    [RelayCommand]
    public void ChooseCoverFrame()
    {
        if (!CanMarkSelectedFrameAsCover)
            return;
        // While the still is displayed, let the user see the candidate before
        // replacing the photo. A frame already on the canvas takes one click.
        if (ShowCoverChooser)
            PreviewMotion();
        else
            MarkSelectedFrameAsCover();
    }

    [RelayCommand]
    public void MarkSelectedFrameAsCover(TimelineFrame? targetOverride = null)
    {
        if (!_host.HasDocument || _host.Output.IsExportInProgress || (targetOverride == null && !CanMarkSelectedFrameAsCover))
            return;

        _host.RequestStopPlayback();
        var projection = _host.Timeline.CurrentTimelineProjection;
        var current = targetOverride == null
            ? PlayheadPicture
            : projection.MapSourceFrameToTimeline(
                targetOverride.FrameIndex,
                _host.Timeline.GetCachedTimelineFrameStartUs(),
                _host.Timeline.TotalDurationUs);
        if (current is not { } picture)
            return;

        var clip = projection.VideoClips[picture.ClipIndex].Clip;
        if (clip.Kind == TimelineClipKind.ExternalVideo && clip.DisplayImagePath == null)
        {
            _ = MarkExternalVideoFrameAsCoverAsync(clip.AssetPath!, clip.OccurrenceId, picture);
            return;
        }

        _draftStore.Commit(UsePicture(CurrentDraft, projection, picture));
        PreviewCover();
    }

    [RelayCommand]
    public void ShowPlayheadFrame()
    {
        if (!_host.Timeline.HasTimelineFrames || _host.Timeline.IsTimelinePlaying ||
            _host.Timeline.CurrentTimelineProjection.MapTimelineToSource(
                _host.Timeline.PlayheadEffectiveUs,
                _host.Timeline.GetCachedTimelineFrameStartUs(),
                _host.Timeline.TotalDurationUs) is not { } frame)
        {
            return;
        }

        _showingCover = false;
        _host.Timeline.EmitClipPreview(frame.Clip, frame.SourceUs, frame.SourceFrameIndex);
        NotifyPreviewKind();
        NotifyCoverSelection();
    }

    [RelayCommand]
    public void PreviewCover()
    {
        if (!_host.HasEffectiveCoverPhoto || CurrentDocument == null)
            return;

        _host.RequestStopPlayback();
        _showingCover = true;
        string? path = CurrentDraft.ReplacedCoverPath ?? ResolveSelectedCoverClipImagePath();
        if (path == null && CurrentDraft.SelectedCoverFrameIndex is int index)
            _host.RequestCanvasPreview(new CanvasPreviewRequest(CanvasPreviewKind.VideoFrameIndex, FrameIndex: index));
        else
            _host.RequestCanvasPreview(new CanvasPreviewRequest(CanvasPreviewKind.StaticImagePath, path ?? CurrentDocument.PrimaryPath));

        NotifyPreviewKind();
        NotifyCoverSelection();
    }

    public void PreviewMotion()
    {
        if (!_host.Timeline.HasTimelineFrames)
            return;
        _host.RequestStopPlayback();
        _host.Timeline.ResetPlayheadFrameEndCache();
        _host.Timeline.SeekEffectiveTimelineUs(_host.Timeline.PlayheadEffectiveUs);
    }

    public void BeginCompareOriginalCover()
    {
        if (!CanCompareOriginalCover || CurrentDocument == null)
            return;
        IsComparingOriginalCover = true;
        if (!string.IsNullOrEmpty(CurrentDocument.PrimaryPath) && File.Exists(CurrentDocument.PrimaryPath))
            _host.RequestCanvasPreview(new CanvasPreviewRequest(CanvasPreviewKind.StaticImagePath, CurrentDocument.PrimaryPath, ResetTransform: false));
    }

    public void EndCompareOriginalCover()
    {
        if (!IsComparingOriginalCover)
            return;
        IsComparingOriginalCover = false;
        _host.RefreshCurrentCanvasPreview();
    }

    // ══════════════════════════════════════════════════════════════
    //  封面/视频槽位替换与还原
    // ══════════════════════════════════════════════════════════════

    [RelayCommand]
    public void RestoreOriginalCoverInDraft()
    {
        var original = CurrentDraft.WithOriginalCover();
        if (_host.IsImageSequenceDocument &&
            CurrentDocument?.SequenceImagePaths.FirstOrDefault() is { } first &&
            _host.Timeline.EffectiveVideoClips.FirstOrDefault()?.DisplayImagePath != first)
        {
            var matching = _host.Timeline.CurrentTimelineProjection.VideoClips.FirstOrDefault(p => p.Clip.AssetPath == first);
            bool linked = matching.Clip?.DisplayImagePath == first;
            original = original.WithCoverSelection(new EditCoverSelection
            {
                Kind = EditCoverSourceKind.ExternalImage,
                ImagePath = first,
                OccurrenceId = linked ? matching.Clip?.OccurrenceId : null,
                ClipId = linked ? matching.Clip?.ClipId : null,
                LinkedTimelineUs = linked ? matching.TimelineStartUs : null,
                FollowsClip = linked
            });
        }

        _draftStore.Commit(original);
        if (_host.HasEffectiveCoverPhoto)
            PreviewCover();
        else
            PreviewMotion();
    }

    [RelayCommand]
    public async Task SelectCoverPhotoSlotAsync()
    {
        string? picked = await FilePickerService.Instance.PickFileAsync(
            ResourceService.GetString("EditPage_InspectorCurrentCoverLabel.Text"),
            [new FilePickerFileType(ResourceService.GetString("EditPage_PickerFilterImages"))
            {
                Patterns = ["*.jpg", "*.jpeg", "*.heic", "*.heif", "*.png", "*.webp", "*.bmp"]
            }]);
        if (!string.IsNullOrWhiteSpace(picked))
            await SetCoverPhotoFromSlotAsync(picked);
    }

    [RelayCommand]
    public async Task SelectMotionVideoSlotAsync()
    {
        string? picked = await FilePickerService.Instance.PickFileAsync(
            ResourceService.GetString("EditPage_InspectorReplaceVideo.Text"),
            [new FilePickerFileType(ResourceService.GetString("EditPage_PickerFilterVideos"))
            {
                Patterns = ["*.mov", "*.mp4"]
            }]);
        if (!string.IsNullOrWhiteSpace(picked))
            await SetMotionVideoFromSlotAsync(picked);
    }

    public async Task<bool> SetCoverPhotoFromSlotAsync(string imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath) ||
            !EditViewModel.IsSupportedImageExtension(Path.GetExtension(imagePath)))
        {
            return false;
        }

        _host.Diagnostics.SuggestedCompanionPath = null;
        if (!_host.HasDocument)
            return await _host.OpenMediaAsync(new EditOpenRequest(imagePath));

        var target = CurrentDocument;
        if (!await _host.ValidateIncomingImagesAsync([imagePath]) || !ReferenceEquals(target, CurrentDocument))
            return false;

        long? position = GetEffectiveCoverMapping()?.TimelineUs;
        _draftStore.Commit(CurrentDraft.WithCoverSelection(new EditCoverSelection
        {
            Kind = EditCoverSourceKind.ExternalImage,
            ImagePath = imagePath,
            LinkedTimelineUs = position,
            FollowsClip = false
        }));
        PreviewCover();
        return true;
    }

    public async Task<bool> SetMotionVideoFromSlotAsync(string videoPath)
    {
        if (string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath) ||
            !EditViewModel.IsSupportedVideoExtension(Path.GetExtension(videoPath)))
        {
            return false;
        }

        _host.Diagnostics.SuggestedCompanionPath = null;
        if (!_host.HasDocument)
            return await _host.OpenMediaAsync(new EditOpenRequest(videoPath));

        var before = CurrentDraft;
        var doc = CurrentDocument;
        var probe = await NativeMediaService.TryProbeVideoAsync(videoPath);
        if (!probe.Succeeded || probe.Facts is not { DurationSeconds: > 0 })
        {
            _host.Output.NotifyGuardError(ResourceService.GetString("EditPage_GuardCannotReadVideoEditsKept"));
            return false;
        }

        var prepared = await PreserveCoverForMotionChangeAsync();
        if (prepared == null || !ReferenceEquals(CurrentDocument, doc) || !ReferenceEquals(before, CurrentDraft))
            return false;

        _host.RequestStopPlayback();
        _host.Timeline.PrepareForMotionReplacement();
        _draftStore.Commit(prepared.WithReplacedVideo(videoPath));
        return true;
    }

    [RelayCommand]
    public void ClearOrRestoreCoverSlot()
    {
        if (!_host.HasDocument)
            return;
        if (_draftStore.Evaluation.HasCoverChange)
            RestoreOriginalCoverInDraft();
        else if (!_host.HasEffectiveMotionVideo)
            _ = _host.CloseMediaCommand.ExecuteAsync(null);
    }

    [RelayCommand]
    public void ClearOrRestoreVideoSlot()
    {
        if (!_host.HasDocument)
            return;
        if (_draftStore.Evaluation.HasVideoAssetChange)
            _ = RestoreOriginalVideoInDraftAsync();
        else if (!_host.HasEffectiveCoverPhoto)
            _ = _host.CloseMediaCommand.ExecuteAsync(null);
    }

    [RelayCommand]
    public async Task RestoreOriginalVideoInDraftAsync()
    {
        var before = CurrentDraft;
        var prepared = await PreserveCoverForMotionChangeAsync();
        if (prepared != null && ReferenceEquals(before, CurrentDraft))
            _draftStore.Commit(prepared.WithOriginalVideo());
    }

    // ══════════════════════════════════════════════════════════════
    //  封面临时快照生命周期与外部视频抽帧
    // ══════════════════════════════════════════════════════════════

    internal void RegisterCoverSnapshot(string path)
    {
        if (!string.IsNullOrWhiteSpace(path))
            _coverSnapshots.Add(path);
    }

    internal void RollbackCoverSnapshot(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;
        _coverSnapshots.Remove(path);
        DeleteCoverSnapshot(path);
    }

    internal static void DeleteCoverSnapshot(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    internal void ClearCoverSnapshots()
    {
        _coverReadVersion++;
        foreach (string path in _coverSnapshots)
            DeleteCoverSnapshot(path);
        _coverSnapshots.Clear();
    }

    internal async Task<EditDraftState?> PreserveCoverForMotionChangeAsync()
    {
        if (CurrentDocument is not { } doc)
            return null;

        var draft = CurrentDraft;
        if (!_host.HasEffectiveCoverPhoto)
            return draft;

        string? image = draft.ReplacedCoverPath ?? ResolveSelectedCoverClipImagePath();
        var frame = image == null ? ResolveCoverExportFrame() : null;
        if (draft.RotationDegrees == 0 && !draft.FlipHorizontal)
        {
            if (image != null)
                return draft.WithReplacedCover(image);
            if (frame == null)
                return draft;
        }

        // Bake the current cover before clearing the old motion's orientation and trim.
        string file = Path.Combine(PreviewTempFiles.CurrentSession, "edit-ext-cover-cache", $"cover_{Guid.NewGuid():N}.jpg");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            string? src = frame == null ? null : _host.Timeline.ActivePlayableVideoPath ?? await _host.GetPlayableMotionVideoAsync();
            await _host.Output.ExportCoverSnapshotAsync(
                doc,
                image != null ? draft.WithReplacedCover(image) : draft,
                frame,
                src,
                file);

            if (!ReferenceEquals(CurrentDraft, draft) || !ReferenceEquals(doc, CurrentDocument))
            {
                DeleteCoverSnapshot(file);
                return null;
            }

            _coverSnapshots.Add(file);
            return draft.WithReplacedCover(file);
        }
        catch (Exception ex)
        {
            DeleteCoverSnapshot(file);
            LogService.Warn($"Cover snapshot failed: {ex.Message}", source: LogSource.UI);
            _host.Output.NotifyGuardError(ResourceService.GetString("EditPage_GuardCannotPreserveCover"));
            return null;
        }
    }

    private async Task MarkExternalVideoFrameAsCoverAsync(
        string externalVideoPath,
        Guid occurrenceId,
        TimelineCoverMapping picture,
        TimelineEditResult? restore = null)
    {
        var work = BatchWorkCoordinator.Instance.Work;
        using var lease = work.TryBegin("CoverPreviewExtract");
        if (lease == null)
            return;

        var before = CurrentDraft;
        long version = ++_coverReadVersion;
        string? coverPath = null;
        try
        {
            string cacheDir = Path.Combine(PreviewTempFiles.CurrentSession, "edit-ext-cover-cache");
            Directory.CreateDirectory(cacheDir);
            coverPath = Path.Combine(cacheDir, $"ext_cover_{Guid.NewGuid():N}.jpg");
            var attempt = await NativeMediaService.TryExtractVideoFrameAsync(
                externalVideoPath,
                coverPath,
                ImageContainer.Jpeg,
                targetPtsUs: Math.Max(0L, picture.SourceUs),
                targetFrameIndex: -1,
                metadataSourceImagePath: null,
                maxDimension: 0,
                quality: 95,
                token: work.Token).ConfigureAwait(false);
            if (!attempt.Succeeded || !File.Exists(coverPath))
                throw new IOException(attempt.Diagnostic);

            _host.RunOnUi(() =>
            {
                if (_disposed || version != _coverReadVersion || !_host.HasDocument || !ReferenceEquals(before, CurrentDraft))
                {
                    DeleteCoverSnapshot(coverPath);
                    return;
                }

                _coverSnapshots.Add(coverPath);
                if (restore is { } edit)
                {
                    _host.Timeline.CommitFrameEdit(edit, coverPath);
                }
                else
                {
                    _draftStore.Commit(CurrentDraft.WithCoverSelection(new EditCoverSelection
                    {
                        Kind = EditCoverSourceKind.ExternalImage,
                        ImagePath = coverPath,
                        OccurrenceId = occurrenceId,
                        ClipId = picture.ClipId,
                        SourceUs = Math.Max(0L, picture.SourceUs),
                        ExternalVideoPath = externalVideoPath,
                        LinkedTimelineUs = picture.TimelineUs,
                        FollowsClip = true
                    }));
                    if (PlayheadPicture?.TimelineUs == picture.TimelineUs)
                        PreviewCover();
                }
            });
        }
        catch (Exception ex)
        {
            if (coverPath != null)
                DeleteCoverSnapshot(coverPath);
            if (version != _coverReadVersion)
                return;
            _host.RunOnUi(() => _host.Output.NotifyGuardError(ResourceService.GetString("EditPage_GuardCannotReadFrameCoverKept")));
            InsightsUpload.QueueDiagnostic("Editor", LocalInsights.Describe(ex, "ExternalCoverFrame"));
            LogService.Warn($"MarkExternalVideoFrameAsCoverAsync failed: {ex.Message}", source: LogSource.UI);
        }
    }

    // ══════════════════════════════════════════════════════════════
    //  槽位缩略图与 OPPO 原图缩略图（安全租约容器 + 零缓存污染）
    // ══════════════════════════════════════════════════════════════

    internal void StartOriginalCoverThumbnailLoad(EditDocument doc)
    {
        CancelOriginalCoverLoad();
        if (_disposed || _originalCoverThumbBox.HasBitmap)
            return;

        var ownedCts = new CancellationTokenSource();
        _originalCoverCts = ownedCts;
        _ = LoadOriginalCoverThumbnailAsync(doc, ownedCts);
    }

    private async Task LoadOriginalCoverThumbnailAsync(EditDocument doc, CancellationTokenSource ownedCts)
    {
        try
        {
            CancellationToken token = ownedCts.Token;
            var original = await EditTimingService.TryReadOriginalPhotoBytesAsync(doc.PrimaryPath, token).ConfigureAwait(false);
            if (original.Bytes is not { Length: > 0 } bytes || token.IsCancellationRequested)
                return;

            using var file = await ExportSourcePreparation.PrepareOriginalBytesAsync(bytes, token).ConfigureAwait(false);
            // Decode directly into an owned bitmap so transient temp paths NEVER pollute global ThumbnailCacheService!
            DecodedBitmapResult? decoded = await MediaImageDecoder.DecodeAsync(file.Path, ThumbnailBuckets.ListThumb, token).ConfigureAwait(false);
            if (decoded == null)
                return;

            var ownedLease = new OwnedBitmapLease(decoded.Bitmap);
            _host.RunOnUi(() =>
            {
                if (_disposed || token.IsCancellationRequested || !ReferenceEquals(doc, CurrentDocument))
                {
                    ownedLease.Dispose();
                    return;
                }
                _originalCoverThumbBox.Replace(ownedLease);
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            LogService.Warn(error.Message, source: LogSource.UI);
        }
        finally
        {
            Interlocked.CompareExchange(ref _originalCoverCts, null, ownedCts);
            try { ownedCts.Dispose(); }
            catch { }
        }
    }

    public void RefreshCoverFrameThumbnail()
    {
        if (_disposed)
            return;

        TimelineFrameCacheService.FilmstripBitmapLease? next =
            CurrentDraft.SelectedCoverFrameIndex is int index && CurrentDraft.ReplacedCoverPath == null
                ? _host.Timeline.FrameCache.TryAcquireFilmstripBitmap(index)
                : null;
        _coverFrameThumbBox.Replace(next);
    }

    public void ClearCoverFrameThumbnail() => _coverFrameThumbBox.Clear();

    public void ClearOriginalCoverThumbnail()
    {
        CancelOriginalCoverLoad();
        _originalCoverThumbBox.Clear();
    }

    public void RefreshCoverSlotThumbnails()
    {
        var doc = CurrentDocument;
        if (doc == null)
        {
            ReleaseCoverThumbnails();
            return;
        }

        RefreshCoverFrameThumbnail();
        if (CurrentDraft.SelectedCoverFrameIndex is int index &&
            !_coverFrameThumbBox.HasBitmap &&
            index >= 0 && index < _host.Timeline.TimelineFrames.Count)
        {
            _host.Timeline.FrameCache.RequestFilmstripRange(new TimelineFrameRange(index, index));
        }

        string? coverPath = !string.IsNullOrWhiteSpace(CurrentDraft.ReplacedCoverPath) && File.Exists(CurrentDraft.ReplacedCoverPath)
            ? CurrentDraft.ReplacedCoverPath
            : ResolveSelectedCoverClipImagePath()
              ?? (CurrentDraft.SelectedCoverFrameIndex == null && doc.MediaKind != EditMediaKind.Video && File.Exists(doc.PrimaryPath)
                  ? doc.PrimaryPath
                  : null);

        if (!string.Equals(_lastCoverThumbPath, coverPath, StringComparison.OrdinalIgnoreCase))
        {
            _lastCoverThumbPath = coverPath;
            _coverThumbBox.Clear();
            if (!string.IsNullOrWhiteSpace(coverPath))
                _ = LoadCoverThumbLeaseAsync(coverPath);
        }
    }

    private async Task LoadCoverThumbLeaseAsync(string path)
    {
        try
        {
            BitmapLease? lease = await ThumbnailCacheService.Instance
                .AcquireAsync(path, ThumbnailBuckets.ListThumb)
                .ConfigureAwait(false);
            if (lease == null)
                return;

            _host.RunOnUi(() =>
            {
                if (_disposed || !string.Equals(_lastCoverThumbPath, path, StringComparison.OrdinalIgnoreCase))
                {
                    lease.Dispose();
                    return;
                }
                _coverThumbBox.Replace(lease);
            });
        }
        catch
        {
            // Thumbnail failures are non-fatal.
        }
    }

    public void ReleaseCoverThumbnails()
    {
        CancelOriginalCoverLoad();
        _lastCoverThumbPath = null;
        _coverFrameThumbBox.Clear();
        _coverThumbBox.Clear();
        _originalCoverThumbBox.Clear();
    }

    private void CancelOriginalCoverLoad()
    {
        CancellationTokenSource? prev = Interlocked.Exchange(ref _originalCoverCts, null);
        if (prev != null)
        {
            try { prev.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    // ══════════════════════════════════════════════════════════════
    //  精确属性变更通知
    // ══════════════════════════════════════════════════════════════

    internal void NotifyPreviewKind()
    {
        OnPropertyChanged(nameof(ShowingCover));
        OnPropertyChanged(nameof(ShowPreviewSwitcher));
        OnPropertyChanged(nameof(ShowCanvasPreviewBadge));
        OnPropertyChanged(nameof(CanvasPreviewBadgeText));
    }

    internal void NotifyCoverActions()
    {
        OnPropertyChanged(nameof(SetCoverPositionLabel));
        OnPropertyChanged(nameof(MatchFrameActionText));
        OnPropertyChanged(nameof(SetCoverPositionHint));
        OnPropertyChanged(nameof(NoCoverPositionHint));
        OnPropertyChanged(nameof(HasCoverPosition));
        OnPropertyChanged(nameof(CanJumpToMatchedCoverFrame));
        OnPropertyChanged(nameof(CoverLocationLabel));
        OnPropertyChanged(nameof(CoverFollowsFrame));
        OnPropertyChanged(nameof(CurrentCoverStatusText));
        OnPropertyChanged(nameof(ShowCoverSlotResetButton));
        OnPropertyChanged(nameof(ShowVideoSlotResetButton));
        OnPropertyChanged(nameof(CoverSlotResetLabel));
        OnPropertyChanged(nameof(VideoSlotResetLabel));
        OnPropertyChanged(nameof(CanCompareOriginalCover));
        NotifyCoverSelection();
    }

    internal void NotifyCoverSelection()
    {
        OnPropertyChanged(nameof(IsCurrentCoverFrame));
        OnPropertyChanged(nameof(ShowCoverChooser));
        OnPropertyChanged(nameof(CoverActionText));
        OnPropertyChanged(nameof(InspectorExtractCoverLabel));
        OnPropertyChanged(nameof(CanSetCoverPosition));
        OnPropertyChanged(nameof(CanJumpToMatchedCoverFrame));
        OnPropertyChanged(nameof(CanUseVideoFrameAsCover));
        OnPropertyChanged(nameof(CanMarkSelectedFrameAsCover));
        OnPropertyChanged(nameof(SetCoverButtonLabel));
        OnPropertyChanged(nameof(SetCoverButtonTooltip));
        OnPropertyChanged(nameof(IsPlayheadOnEffectiveCover));
        NotifyPlayheadTargetCaptionChanged();
    }

    internal void NotifyPlayheadTargetCaptionChanged()
    {
        OnPropertyChanged(nameof(PlayheadTargetCaption));
        OnPropertyChanged(nameof(ShowPlayheadTargetCaption));
    }

    internal void NotifyCoverDimensionDetailsChanged()
    {
        OnPropertyChanged(nameof(CurrentCoverStatusText));
        OnPropertyChanged(nameof(SetCoverButtonTooltip));
    }

    public void NotifyExportBusyChanged()
    {
        OnPropertyChanged(nameof(CanMarkSelectedFrameAsCover));
        OnPropertyChanged(nameof(CanSetCoverPosition));
        OnPropertyChanged(nameof(CanUseVideoFrameAsCover));
        OnPropertyChanged(nameof(CanJumpToMatchedCoverFrame));
    }

    public void NotifyLanguageChanged()
    {
        NotifyPreviewKind();
        NotifyCoverActions();
    }

    private void NotifyCoverThumbProperties()
    {
        OnPropertyChanged(nameof(CurrentCoverThumbnail));
        OnPropertyChanged(nameof(HasCurrentCoverThumbnail));
        OnPropertyChanged(nameof(OriginalCoverThumbnail));
        OnPropertyChanged(nameof(HasOriginalCoverThumbnail));
    }

    private void NotifyOriginalCoverThumbProperties()
    {
        OnPropertyChanged(nameof(OriginalCoverThumbnail));
        OnPropertyChanged(nameof(HasOriginalCoverThumbnail));
    }

    private static string FormatResolutionWithHdr(uint width, uint height, bool hasGainMap)
    {
        if (width == 0 || height == 0)
            return hasGainMap ? "HDR" : string.Empty;
        return hasGainMap ? $"{width}×{height} · HDR" : $"{width}×{height}";
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        CancelOriginalCoverLoad();
        ClearCoverSnapshots();
        _coverFrameThumbBox.Dispose();
        _coverThumbBox.Dispose();
        _originalCoverThumbBox.Dispose();
    }
}
