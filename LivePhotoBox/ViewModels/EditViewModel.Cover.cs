using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using LivePhotoBox.Media;
using LivePhotoBox.Models;
using LivePhotoBox.Services;

namespace LivePhotoBox.ViewModels;

public sealed partial class EditViewModel
{
    private static bool CoverZh => LocalizationService.Instance.IsChineseUi;
    private int _sourceCoverIndex = -1;
    private bool _showingCover;
    internal bool ShowingCover => _showingCover;
    private TimelineFrameCacheService.FilmstripBitmapLease? _coverFrameThumbnail;

    private TimelineCoverMapping? PlayheadPicture => HasDocument && HasTimelineFrames
        ? CurrentTimelineProjection.PictureAt(Math.Min(_playheadEffectiveUs, EffectiveTimelineDurationUs - 1),
            GetCachedTimelineFrameStartUs(), TotalDurationUs, EffectiveTimelineFps) : null;

    public bool CoverFollowsFrame => CurrentDraft.Position?.FollowsFrame ??
        (IsImageSequenceDocument && CurrentDraft.ReplacedCoverPath == null);
    public bool HasCoverPosition => GetEffectiveCoverMapping().HasValue;
    public bool CanSetCoverPosition => CanPickPicture && HasEffectiveCoverPhoto && !IsPlayheadOnEffectiveCover;
    private bool CanPickPicture => HasDocument && HasEffectiveMotionVideo && !IsMultiFrameSelection &&
        !HasMultiFrameSliceSelection && !IsExportInProgress && PlayheadPicture.HasValue;
    public bool CanMarkSelectedFrameAsCover => CanPickPicture && !(CoverFollowsFrame && IsPlayheadOnEffectiveCover);

    public string RestoreCoverLabel => IsSelectedFileVideo ? (CoverZh ? "移除封面照片" : "Remove cover photo") :
        (CoverZh ? "还原导入时的封面" : "Restore imported cover");
    public string SetCoverPositionLabel => CoverZh ? "仅设置封面对应位置" : "Set position only";
    public string SetCoverPositionHint => CoverZh ? "对应到当前画面，保留封面照片" : "Keep the photo and match it to the current frame";
    public string NoCoverPositionHint => CoverZh
        ? "未指定对应画面。导出时可能使用首帧时间，封面照片不变。"
        : "No position set. Export may use the first frame time and keep the still photo.";
    public string PreviewCoverHint => CoverZh ? "预览封面照片" : "Preview cover photo";
    public string PreviewMotionHint => CoverZh ? "查看当前视频画面" : "Show current video frame";
    public string CoverLocationLabel => HasCoverPosition ? CoverTimingDetail :
        CurrentDraft.Position is { TimelineUs: null }
            ? (CoverZh ? "照片已保留 · 未关联画面" : "Photo kept · No matching frame")
            : (CoverZh ? "未指定对应画面" : "No matching frame set");
    public string CurrentCoverStatusText
    {
        get
        {
            if (!HasEffectiveCoverPhoto) return string.Empty;
            string source = CoverFollowsFrame
                ? (IsImageSequenceDocument || (CurrentDraft.ReplacedCoverPath != null && !IsSnapshotCover)
                    ? (CoverZh ? "来自时间轴" : "Timeline picture") : (CoverZh ? "来自视频" : "Video frame"))
                : CurrentDraft.SelectedCoverFrameIndex.HasValue || IsSnapshotCover
                    ? (CoverZh ? "已保留的画面" : "Saved frame")
                : CurrentDraft.ReplacedCoverPath != null ? (CoverZh ? "自定义照片" : "Custom photo")
                : (CoverZh ? "原始照片" : "Original photo");
            var (w, h) = EffectivePhotoDimensions;
            return w > 0 && h > 0 ? $"{source} · {w} × {h}" : source;
        }
    }

    private bool IsSnapshotCover => CurrentDraft.ReplacedCoverPath is { } path && _coverSnapshots.Contains(path);

    private void RestorePicture(TimelineVideoClip clip, int index, long time)
    {
        var edit = new TimelineEditResult(EffectiveVideoClips.SetItem(index, clip with { FrameImagePath = null }),
            EffectiveAudioClips, clip.ClipId, null, time, Changed: true);
        if (clip.Kind == TimelineClipKind.ExternalVideo && CoverFollowsFrame &&
            GetEffectiveCoverMapping() is { } position && position.ClipIndex == index)
            _ = MarkExternalVideoFrameAsCoverAsync(clip.AssetPath!, position, edit);
        else
            CommitFrameEdit(edit);
    }

    private EditDraftState UsePicture(EditDraftState draft, TimelineProjection projection, TimelineCoverMapping picture)
    {
        var clip = projection.VideoClips[picture.ClipIndex].Clip;
        if (clip.DisplayImagePath is { } image)
            draft = draft.WithReplacedCover(image);
        else if (picture.SourceFrameIndex >= 0)
        {
            int index = picture.SourceFrameIndex;
            draft = draft.ExternallyEditedFrames.TryGetValue(index, out string? edited)
                ? draft.WithReplacedCover(edited)
                : draft.WithCoverFrame(index, GetCachedTimelineFrameStartUs()[index], picture.ClipId);
        }
        return draft with { Position = new(picture.TimelineUs, true) };
    }

    private EditDraftState FollowCoverAfterEdit(EditDraftState next, TimelineProjection projection)
    {
        if (GetEffectiveCoverMapping() is not { } picture) return next;
        if (CurrentDraft.Position == null && IsImageSequenceDocument && CurrentDraft.ReplacedCoverPath == null &&
            projection.VideoClips.FirstOrDefault().Clip?.OccurrenceId == CurrentTimelineProjection.VideoClips[picture.ClipIndex].Clip.OccurrenceId)
            return next;
        var old = CurrentTimelineProjection.VideoClips[picture.ClipIndex];
        var moved = projection.FollowPicture(old, picture, GetCachedTimelineFrameStartUs(), TotalDurationUs, EffectiveTimelineFps);
        if (moved is { } current && CoverFollowsFrame)
            return UsePicture(next, projection, current);

        // A location change must never silently choose a different photograph.
        if (CurrentDraft.Position == null && moved?.TimelineUs == picture.TimelineUs &&
            !CoverFollowsFrame) return next;
        if (CoverFollowsFrame && old.Clip.DisplayImagePath is { } path)
            next = next.WithReplacedCover(path);

        return next with { SelectedCoverClipId = null, Position = new(moved?.TimelineUs, false) };
    }

    [RelayCommand]
    private void SetCoverPosition()
    {
        if (!CanSetCoverPosition || PlayheadPicture is not { } picture) return;
        StopPlaybackRequested?.Invoke();
        var draft = CurrentDraft;
        if (ResolveSelectedCoverClipImagePath() is { } image && draft.ReplacedCoverPath == null)
            draft = draft.WithReplacedCover(image);
        _historyStack.Commit(draft with { SelectedCoverClipId = null, Position = new(picture.TimelineUs, false) });
        PreviewMotion();
    }

    [RelayCommand]
    private void PreviewMotion()
    {
        if (!HasTimelineFrames) return;
        StopPlaybackRequested?.Invoke();
        _playheadEffectiveFrameEndUs = -1;
        SeekEffectiveTimelineUs(_playheadEffectiveUs);
    }

    [RelayCommand]
    private void PreviewCover()
    {
        if (!HasEffectiveCoverPhoto || CurrentDocument == null) return;
        StopPlaybackRequested?.Invoke();
        _showingCover = true;
        _playheadEffectiveFrameEndUs = -1;
        var path = CurrentDraft.ReplacedCoverPath ?? ResolveSelectedCoverClipImagePath();
        if (path == null && CurrentDraft.SelectedCoverFrameIndex is int index)
            RequestCanvasPreview(new(CanvasPreviewKind.VideoFrameIndex, FrameIndex: index));
        else
            RequestCanvasPreview(new(CanvasPreviewKind.StaticImagePath, path ?? CurrentDocument.PrimaryPath));
        NotifyPreviewKind();
    }

    private void NotifyPreviewKind()
    {
        OnPropertyChanged(nameof(ShowCanvasPreviewBadge));
        OnPropertyChanged(nameof(CanvasPreviewBadgeText));
    }

    // OPPO can carry a separate original still. Never use the user's new
    // cover thumbnail as the reference photo.
    private async Task LoadOriginalCoverThumbnailAsync(EditDocument doc, CancellationToken token)
    {
        try
        {
            var original = await EditTimingService.TryReadOriginalPhotoBytesAsync(doc.PrimaryPath, token).ConfigureAwait(false);
            if (original.Bytes is not { Length: > 0 } bytes || token.IsCancellationRequested) return;
            using var file = await ExportSourcePreparation.PrepareOriginalBytesAsync(bytes, token).ConfigureAwait(false);
            var lease = await ThumbnailCacheService.Instance.AcquireAsync(file.Path, ThumbnailBuckets.ListThumb, token)
                .ConfigureAwait(false);
            if (lease == null) return;
            RunOnUi(() =>
            {
                if (_disposed || token.IsCancellationRequested || !ReferenceEquals(doc, CurrentDocument))
                {
                    lease.Dispose();
                    return;
                }
                var previous = _originalCoverThumbLease;
                _originalCoverThumbLease = lease;
                OnPropertyChanged(nameof(OriginalCoverThumbnail));
                OnPropertyChanged(nameof(HasOriginalCoverThumbnail));
                previous?.Dispose();
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { LogService.Warn(error.Message, source: LogSource.UI); }
    }

    private void RefreshCoverFrameThumbnail()
    {
        if (_disposed) return;
        var previous = _coverFrameThumbnail;
        _coverFrameThumbnail = CurrentDraft.SelectedCoverFrameIndex is int index && CurrentDraft.ReplacedCoverPath == null
            ? _frameCache.TryAcquireFilmstripBitmap(index) : null;
        OnPropertyChanged(nameof(CurrentCoverThumbnail));
        OnPropertyChanged(nameof(HasCurrentCoverThumbnail));
        previous?.Dispose();
    }

    private void NotifyCoverActions()
    {
        OnPropertyChanged(nameof(RestoreCoverLabel));
        OnPropertyChanged(nameof(HasCoverPosition));
        OnPropertyChanged(nameof(CoverLocationLabel));
        OnPropertyChanged(nameof(CoverFollowsFrame));
        OnPropertyChanged(nameof(CanSetCoverPosition));
        OnPropertyChanged(nameof(CanUseVideoFrameAsCover));
        OnPropertyChanged(nameof(CanMarkSelectedFrameAsCover));
        OnPropertyChanged(nameof(SetCoverButtonLabel));
        OnPropertyChanged(nameof(SetCoverButtonTooltip));
        OnPropertyChanged(nameof(IsPlayheadOnEffectiveCover));
    }
}
