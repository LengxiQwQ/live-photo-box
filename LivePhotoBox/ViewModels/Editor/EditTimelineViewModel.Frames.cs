using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.Input;
using LivePhotoBox.Models;
using LivePhotoBox.Services;

namespace LivePhotoBox.ViewModels.Editor;

public sealed partial class EditTimelineViewModel
{
    public bool IsFrameContext(TimelineVideoClip clip) => _frameContextGroup == clip.LogicalClipId;
    public bool HasTransferredFrames => !IsFrameGridMode && _selectedFrameSliceIndices.Count > 1;
    public IReadOnlySet<int> SelectedFrameSliceIndices => _selectedFrameSliceIndices;
    public int PrimarySelectedSliceIndex => _primarySelectedSliceIndex;
    public bool HasMultiFrameSliceSelection => IsFrameGridMode && _selectedFrameSliceIndices.Count > 1;

    public bool IsFrameGridMode
    {
        get => _isFrameGridMode;
        set
        {
            if (!SetProperty(ref _isFrameGridMode, value))
                return;

            if (value)
            {
                _frameContextGroup = _selectedVideoClipId is Guid selected
                    ? CurrentTimelineProjection.FindVideoClip(selected)?.Clip.LogicalClipId
                    : null;
                _rememberedAudio = !HasSelectedVideoClip ? _selectedAudioClipId : null;
                _rememberedAudioTime = _playheadEffectiveUs;
                _rememberedDraft = CurrentDraft;
                ClearClipSelection();
                if (_selectedFrameSliceIndices.Count <= 1)
                    EnsurePlayheadSliceSelected();
            }
            else if (!HasTransferredFrames)
            {
                _selectedFrameSliceIndices.Clear();
                _primarySelectedSliceIndex = _anchorSelectedSliceIndex = -1;
                if (_rememberedAudio.HasValue && _rememberedAudioTime == _playheadEffectiveUs &&
                    ReferenceEquals(_rememberedDraft, CurrentDraft))
                {
                    SelectAudioClip(_rememberedAudio);
                }
                else
                {
                    SelectClipAtCurrentTime();
                }
            }

            if (value && _host.Cover.ShowingCover && HasTimelineFrames)
                _host.Cover.PreviewMotion();
            NotifyClipBindingsChanged();
            NotifyTimelineVisualChanged();
        }
    }

    private void DropTransferredSelection()
    {
        if (!HasTransferredFrames)
            return;
        _selectedFrameSliceIndices.Clear();
        _primarySelectedSliceIndex = _anchorSelectedSliceIndex = -1;
        NotifyClipBindingsChanged();
    }

    internal IReadOnlyList<(long TimelineStartUs, long TimelineEndUs, int SourceFrameIndex, int ClipIndex)> GetCurrentEffectiveSlices()
    {
        return CurrentTimelineProjection.ComputeEffectiveFrameSlices(
            GetCachedTimelineFrameStartUs(), TotalDurationUs, EffectiveTimelineFps);
    }

    internal int FindCurrentEffectiveSliceIndex(
        IReadOnlyList<(long TimelineStartUs, long TimelineEndUs, int SourceFrameIndex, int ClipIndex)> slices)
    {
        if (slices.Count == 0)
            return -1;
        for (int i = 0; i < slices.Count; i++)
        {
            if (_playheadEffectiveUs < slices[i].TimelineEndUs || i == slices.Count - 1)
                return i;
        }
        return slices.Count - 1;
    }

    internal void EnsurePlayheadSliceSelected()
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
        if (cur < 0 || cur >= slices.Count)
            cur = 0;
        _selectedFrameSliceIndices.Clear();
        _selectedFrameSliceIndices.Add(cur);
        _primarySelectedSliceIndex = cur;
        _anchorSelectedSliceIndex = cur;
    }

    internal void RestoreFrameSliceSelectionAfterEdit(int[] selected, int focus)
    {
        _selectedFrameSliceIndices.UnionWith(selected);
        _primarySelectedSliceIndex = focus;
        NotifyClipBindingsChanged();
        NotifyTimelineVisualChanged();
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

        _host.RequestStopPlayback();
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

        int cur = _primarySelectedSliceIndex >= 0 && _primarySelectedSliceIndex < slices.Count
            ? _primarySelectedSliceIndex
            : Math.Max(0, FindCurrentEffectiveSliceIndex(slices));
        int next = Math.Clamp(cur + delta, 0, slices.Count - 1);
        SelectFrameSlice(next, additive: false, range: extendRange);
        RequestScrollToPlayhead?.Invoke();
    }

    public bool IsCurrentFrameReplacedOrEdited
    {
        get
        {
            var slices = GetCurrentEffectiveSlices();
            if (slices.Count == 0)
                return false;

            int cur = IsFrameGridMode && _primarySelectedSliceIndex >= 0 && _primarySelectedSliceIndex < slices.Count
                ? _primarySelectedSliceIndex
                : FindCurrentEffectiveSliceIndex(slices);
            if (cur >= 0 && cur < slices.Count)
            {
                var slice = slices[cur];
                if (CurrentTimelineProjection.VideoClips[slice.ClipIndex].Clip.FrameImagePath is not null)
                    return true;
            }
            return false;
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

    public bool CanSwapSelectedFrames => IsFrameGridMode && !IsExportInProgress && _selectedFrameSliceIndices.Count == 2;

    public string FrameGridDeleteTooltip =>
        IsFrameGridMode && _selectedFrameSliceIndices.Count > 1
            ? ResourceService.Format("EditTimeline_DeleteFrameMultiTooltipFmt", _selectedFrameSliceIndices.Count)
            : ResourceService.GetString("EditTimeline_DeleteFrameSingleTooltip");

    public string FrameGridReplaceTooltip => ResourceService.GetString("EditTimeline_ReplaceFrameTooltip");
    public string FrameGridRevertTooltip => ResourceService.GetString("EditTimeline_RevertFrameTooltip");
    public string FrameGridJumpToCoverTooltip => ResourceService.GetString("EditTimeline_JumpToCoverTooltip");
    public string OrderedFrameInsertLabel => ResourceService.GetString("EditTimeline_OrderedInsert");
    public string AppendFrameInsertLabel => ResourceService.GetString("EditTimeline_AppendImages");
    public string DuplicateFrameLabel => ResourceService.GetString("EditTimeline_DuplicateFrame");

    [RelayCommand]
    public void RippleDeleteCurrentFrame()
    {
        if (!HasDocument || !HasEffectiveMotionVideo || TimelineFrames.Count == 0)
            return;

        _host.RequestStopPlayback();
        var res = TimelineProjection.RippleDeleteSingleFrameAt(
            EffectiveVideoClips,
            EffectiveAudioClips,
            _playheadEffectiveUs,
            GetCachedTimelineFrameStartUs(),
            TotalDurationUs,
            false);

        if (res.Changed)
            CommitFrameEdit(res);
    }

    [RelayCommand]
    public Task ReplaceSelectedFrameWithImageAsync() => ReplaceFrameSliceWithImageAsync(sliceIndex: null, imagePath: null);

    /// <summary>
    /// 在逐帧模式和连续片段模式下统一通过单帧隔离写入 per-occurrence EDL 的 <c>FrameImagePath</c>。
    /// </summary>
    public async Task ReplaceFrameSliceWithImageAsync(int? sliceIndex, string? imagePath)
    {
        if (!HasDocument || !HasEffectiveMotionVideo || TimelineFrames.Count == 0 || IsExportInProgress)
            return;

        var slices = GetCurrentEffectiveSlices();
        if (slices.Count == 0)
            return;

        int resolvedSlice = sliceIndex ?? (IsFrameGridMode && _primarySelectedSliceIndex >= 0 && _primarySelectedSliceIndex < slices.Count
            ? _primarySelectedSliceIndex
            : FindCurrentEffectiveSliceIndex(slices));
        if (resolvedSlice < 0 || resolvedSlice >= slices.Count)
            resolvedSlice = 0;

        var document = CurrentDocument;
        var originalVideos = EffectiveVideoClips;
        var sourceTimestamps = GetCachedTimelineFrameStartUs();
        bool inFrameMode = IsFrameGridMode;
        int[] selected = inFrameMode && !sliceIndex.HasValue && HasMultiFrameSliceSelection
            ? _selectedFrameSliceIndices.Order().ToArray()
            : [resolvedSlice];

        string? picked = imagePath;
        if (string.IsNullOrWhiteSpace(picked))
        {
            _host.RequestStopPlayback();
            picked = await FilePickerService.Instance.PickFileAsync(
                ResourceService.GetString("EditPage_PickerReplaceFrameImageTitle"),
                [new FilePickerFileType(ResourceService.GetString("EditPage_PickerFilterImages"))
                {
                    Patterns = ["*.jpg", "*.jpeg", "*.png", "*.bmp", "*.webp", "*.heic", "*.heif"]
                }]);
        }

        if (string.IsNullOrWhiteSpace(picked) || !await _host.ValidateIncomingImagesAsync([picked]))
            return;
        if (!IsFrameArtTargetCurrent(document, originalVideos, sourceTimestamps, inFrameMode))
            return;
        if (!File.Exists(picked))
        {
            ShowFrameImageUnavailable(picked);
            return;
        }

        var video = EffectiveVideoClips;
        var audio = EffectiveAudioClips;
        Guid? selectedClipId = null;
        foreach (int index in selected)
        {
            var slice = slices[index];
            var result = TimelineProjection.IsolateFrame(video, audio, slice.TimelineStartUs, slice.TimelineEndUs, isAudioLinked: false);
            int clipIndex = result.VideoClips.FindIndex(clip => clip.ClipId == result.NextSelectedVideoClipId);
            if (clipIndex < 0)
                continue;
            var clip = result.VideoClips[clipIndex];
            video = result.VideoClips.SetItem(clipIndex, clip with { FrameImagePath = picked });
            audio = result.AudioClips;
            selectedClipId ??= clip.ClipId;
        }

        if (selectedClipId.HasValue)
            CommitFrameEdit(new TimelineEditResult(video, audio, selectedClipId, null, slices[resolvedSlice].TimelineStartUs, Changed: true));
    }

    public void MoveFrameSlice(int from, int boundary)
    {
        var slices = GetCurrentEffectiveSlices();
        if (!IsFrameGridMode || IsExportInProgress || from < 0 || from >= slices.Count || boundary < 0 || boundary > slices.Count)
            return;
        int[] indices = _selectedFrameSliceIndices.Contains(from)
            ? _selectedFrameSliceIndices.Where(i => i >= 0 && i < slices.Count).Order().ToArray()
            : [from];
        long destination = boundary == slices.Count ? slices[^1].TimelineEndUs : slices[boundary].TimelineStartUs;
        int focus = Array.IndexOf(indices, from);
        var edit = TimelineProjection.MovePictures(
            EffectiveVideoClips,
            EffectiveAudioClips,
            indices.Select(i => (slices[i].TimelineStartUs, slices[i].TimelineEndUs)).ToArray(),
            destination,
            focus);
        if (!CommitFrameEdit(edit) || indices.Length < 2)
            return;
        int start = _primarySelectedSliceIndex - focus;
        for (int i = 0; i < indices.Length; i++)
            _selectedFrameSliceIndices.Add(start + i);
        NotifyClipBindingsChanged();
        NotifyTimelineVisualChanged();
    }

    [RelayCommand]
    public void SwapSelectedFrames()
    {
        if (!CanSwapSelectedFrames)
            return;
        var slices = GetCurrentEffectiveSlices();
        int[] selected = _selectedFrameSliceIndices.Order().ToArray();
        if (selected[^1] >= slices.Count)
            return;
        var first = slices[selected[0]];
        var second = slices[selected[1]];
        CommitFrameEdit(TimelineProjection.MoveFrame(
            EffectiveVideoClips,
            EffectiveAudioClips,
            first.TimelineStartUs,
            first.TimelineEndUs,
            second.TimelineStartUs,
            IsAudioLinked,
            second.TimelineEndUs));
    }

    internal bool CommitFrameEdit(TimelineEditResult result, string? restoredCover = null)
    {
        if (!result.Changed)
            return false;
        _host.RequestStopPlayback();
        _frameContextGroup = null;
        result = TimelineProjection.FinishFrameEdit(EffectiveVideoClips, EffectiveAudioClips, result);
        long lastUs = Math.Max(0, result.VideoClips.Sum(c => c.DurationUs) - 1);
        if (result.NextPlayheadTimelineUs > lastUs)
            result = result with { NextPlayheadTimelineUs = lastUs };
        if (!CommitTimelineClipEdit(result, restoredCover))
            return false;
        ClearClipSelection();
        if (IsFrameGridMode)
            EnsurePlayheadSliceSelected();
        else
            SelectClipAtCurrentTime();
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

        _host.RequestStopPlayback();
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

        var res = TimelineProjection.RippleDeleteFrameSpans(EffectiveVideoClips, EffectiveAudioClips, spans, false);
        CommitFrameEdit(res);
    }

    [RelayCommand]
    public Task InsertExternalImageAfterSelectedFrameAsync() => PickImagesForInsertionAsync();

    [RelayCommand]
    public Task InsertOrderedImagesAfterSelectedFrameAsync() => PickImagesForInsertionAsync(editOrder: true);

    [RelayCommand]
    public Task AppendImageFramesAsync() => PickImagesForInsertionAsync(append: true);

    private Task PickImagesForInsertionAsync(bool append = false, bool editOrder = false) =>
        InsertPickedImagesAsync(
            () => FilePickerService.Instance.PickFilesAsync(
                ResourceService.GetString("EditPage_PickerInsertImagesTitle"),
                [new FilePickerFileType(ResourceService.GetString("EditPage_PickerFilterImages"))
                {
                    Patterns = ["*.jpg", "*.jpeg", "*.png", "*.bmp", "*.webp", "*.heic", "*.heif"]
                }]),
            append,
            editOrder
                ? async paths => (await _dialogService.ShowFrameInsertionOrderDialogAsync(paths))?.ToArray()
                : null);

    internal async Task InsertPickedImagesAsync(
        Func<Task<IReadOnlyList<string>>> pickFiles,
        bool append,
        Func<string[], Task<string[]?>>? editOrder = null)
    {
        var slices = GetCurrentEffectiveSlices();
        if (!IsFrameGridMode || slices.Count == 0 || IsExportInProgress)
            return;

        var document = CurrentDocument;
        var originalVideos = EffectiveVideoClips;
        var sourceTimestamps = GetCachedTimelineFrameStartUs();
        int current = _primarySelectedSliceIndex >= 0 && _primarySelectedSliceIndex < slices.Count
            ? _primarySelectedSliceIndex
            : FindCurrentEffectiveSliceIndex(slices);

        var paths = await pickFiles();
        if (paths.Count == 0 || !IsFrameArtTargetCurrent(document, originalVideos, sourceTimestamps, inFrameMode: true))
            return;

        string[] ordered = EditTimingViewModel.SortFrameImagePaths(paths);
        if (editOrder != null && ordered.Length > 1)
        {
            string[]? confirmed = await editOrder(ordered);
            if (confirmed == null)
                return;
            ordered = confirmed;
        }

        if (IsFrameArtTargetCurrent(document, originalVideos, sourceTimestamps, inFrameMode: true))
            InsertImagesAtFrameBoundary(ordered, append ? slices.Count : current + 1, preserveOrder: true);
    }

    private bool IsFrameArtTargetCurrent(
        EditDocument? document,
        ImmutableList<TimelineVideoClip> videos,
        long[] sourceTimestamps,
        bool inFrameMode)
    {
        if (!IsExportInProgress &&
            IsFrameGridMode == inFrameMode &&
            ReferenceEquals(document, CurrentDocument) &&
            ReferenceEquals(videos, EffectiveVideoClips) &&
            ReferenceEquals(sourceTimestamps, GetCachedTimelineFrameStartUs()))
        {
            return true;
        }

        NotificationService.Instance.ShowInAppBanner(
            ResourceService.GetString("EditPage_BannerTimelineChangedTitle"),
            ResourceService.GetString("EditPage_BannerTimelineChangedBody"),
            InAppBannerSeverity.Warning);
        return false;
    }

    internal static void ShowFrameImageUnavailable(string path)
    {
        NotificationService.Instance.ShowInAppBanner(
            ResourceService.GetString("EditPage_BannerImageUnavailableTitle"),
            ResourceService.Format("EditPage_BannerImageUnavailableBodyFmt", Path.GetFileName(path)),
            InAppBannerSeverity.Warning);
    }

    public void InsertImagesAtTime(IReadOnlyList<string> paths, long time)
    {
        var slices = GetCurrentEffectiveSlices();
        int boundary = 0;
        while (boundary < slices.Count && slices[boundary].TimelineStartUs < time)
            boundary++;
        InsertImagesAtFrameBoundary(paths, boundary);
    }

    internal void InsertImagesAtFrameBoundary(IReadOnlyList<string> paths, int boundary, bool preserveOrder = false)
    {
        var slices = GetCurrentEffectiveSlices();
        if (IsExportInProgress || slices.Count == 0 || paths.Count == 0 || boundary < 0 || boundary > slices.Count)
            return;

        string? missing = paths.FirstOrDefault(path => !File.Exists(path));
        if (missing != null)
        {
            ShowFrameImageUnavailable(missing);
            return;
        }

        long time = boundary == slices.Count ? slices[^1].TimelineEndUs : slices[boundary].TimelineStartUs;
        var neighbor = EffectiveVideoClips[slices[Math.Max(0, boundary - 1)].ClipIndex];
        double period = neighbor.Kind == TimelineClipKind.ExternalImage
            ? neighbor.DefaultPeriodUs
            : Math.Clamp(1_000_000.0 / EffectiveTimelineFps, TimelineVideoClip.MinPictureUs, TimelineVideoClip.MaxStaticClipDurationUs);

        var ordered = preserveOrder ? paths : EditTimingViewModel.SortFrameImagePaths(paths);
        var images = ordered
            .Select((path, i) => TimelineVideoClip.CreateExternalImage(path, TimelineProjection.PeriodAt(period, boundary + i)) with { BasePeriodUs = period })
            .ToArray();

        var result = TimelineProjection.InsertFrameClips(EffectiveVideoClips, EffectiveAudioClips, time, images, IsAudioLinked);
        if (neighbor.Kind == TimelineClipKind.ExternalImage && result.Changed)
        {
            var inserted = images.Select(c => c.ClipId).ToHashSet();
            result = result with
            {
                VideoClips = result.VideoClips.ConvertAll(c => inserted.Contains(c.ClipId)
                    ? c with { EditGroupId = neighbor.LogicalClipId, FrameOrigin = neighbor.FrameOrigin }
                    : c)
            };
        }

        if (!CommitFrameEdit(result))
            return;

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
            OccurrenceId = Guid.NewGuid(),
            SourceStartUs = sourceStart,
            SourceEndUs = sourceStart + duration
        };

        CommitFrameEdit(TimelineProjection.InsertFrameClip(
            EffectiveVideoClips, EffectiveAudioClips, slice.TimelineEndUs, duplicate, IsAudioLinked));
    }

    [RelayCommand]
    public void InsertFreezeFrameAfterSelectedFrame()
    {
        if (!HasDocument || !HasEffectiveMotionVideo || TimelineFrames.Count == 0)
            return;

        _host.RequestStopPlayback();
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

        var res = TimelineProjection.InsertFrameClip(EffectiveVideoClips, EffectiveAudioClips, insertAtUs, freezeClip, false);
        if (res.Changed)
        {
            CommitFrameEdit(res);
            if (IsFrameGridMode)
                EnsurePlayheadSliceSelected();
        }
    }

    [RelayCommand]
    public void FrameGridJumpToCover()
    {
        if (!HasDocument || !HasEffectiveMotionVideo || TimelineFrames.Count == 0)
            return;

        _host.RequestStopPlayback();
        GoToKeyPhoto();
        if (IsFrameGridMode)
        {
            EnsurePlayheadSliceSelected();
            NotifyClipBindingsChanged();
            NotifyTimelineVisualChanged();
        }
        RequestScrollToPlayhead?.Invoke();
    }

    // ══════════════════════════════════════════════════════════════
    //  帧导航与单帧预览路由（V2 EDL 单一事实源）
    // ══════════════════════════════════════════════════════════════

    public bool CanNavigatePreviousFrame
    {
        get
        {
            var slices = GetCurrentEffectiveSlices();
            if (slices.Count <= 1)
                return false;
            return FindCurrentEffectiveSliceIndex(slices) > 0;
        }
    }

    public bool CanNavigateNextFrame
    {
        get
        {
            var slices = GetCurrentEffectiveSlices();
            if (slices.Count <= 1)
                return false;
            int curSliceIdx = FindCurrentEffectiveSliceIndex(slices);
            return curSliceIdx >= 0 && curSliceIdx < slices.Count - 1;
        }
    }

    public bool IsFrameRenderedViaVideoMonitor(TimelineFrame? frame)
    {
        if (frame == null || _host.Cover.ShowingCover ||
            (_host.Cover.PlayheadPicture is { } picture &&
             CurrentTimelineProjection.VideoClips[picture.ClipIndex].Clip.DisplayImagePath != null))
        {
            return false;
        }
        if (_host.Cover.IsComparingOriginalCover && CurrentDocument != null && !_host.IsSelectedFileVideo && File.Exists(CurrentDocument.PrimaryPath))
            return false;
        return true;
    }

    public void EmitCanvasPreviewForFrame(TimelineFrame frame)
    {
        if (_host.Cover.IsComparingOriginalCover && CurrentDocument != null && !_host.IsSelectedFileVideo && File.Exists(CurrentDocument.PrimaryPath))
        {
            _host.RequestCanvasPreview(new CanvasPreviewRequest(CanvasPreviewKind.StaticImagePath, CurrentDocument.PrimaryPath, ResetTransform: false));
            return;
        }
        _host.RequestCanvasPreview(new CanvasPreviewRequest(CanvasPreviewKind.VideoFrameIndex, null, frame.FrameIndex, ResetTransform: false));
    }

    internal void EmitClipPreview(TimelineVideoClip clip, long sourceUs, int? mappedFrameIndex = null)
    {
        if (clip.DisplayImagePath is { Length: > 0 } imagePath)
        {
            _host.RequestCanvasPreview(new CanvasPreviewRequest(CanvasPreviewKind.StaticImagePath, imagePath, ResetTransform: false));
            return;
        }
        if (clip.Kind == TimelineClipKind.ExternalVideo &&
            !string.IsNullOrWhiteSpace(clip.AssetPath) && File.Exists(clip.AssetPath))
        {
            _host.RequestCanvasPreview(new CanvasPreviewRequest(
                CanvasPreviewKind.ExternalVideoFrame, clip.AssetPath, FrameIndex: -1, ResetTransform: false, TimestampUs: sourceUs));
            return;
        }
        if (mappedFrameIndex is int index && index >= 0 && index < TimelineFrames.Count)
        {
            EmitCanvasPreviewForFrame(TimelineFrames[index]);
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
            int idx = TimelineMath.FindNearestFrameIndex(pts, sourceUs);
            if (idx >= 0 && idx < TimelineFrames.Count)
                EmitCanvasPreviewForFrame(TimelineFrames[idx]);
        }
    }

    private void UpdateFramePositionSummaryText()
    {
        int total = TimelineFrames.Count;
        if (total <= 0)
        {
            CurrentFramePositionText = string.Empty;
            return;
        }

        var ph = PlayheadTimelineFrame;
        if (ph == null)
            CurrentFramePositionText = $"#1 / {total}";
        else if (ph.IsOriginalPhoto)
            CurrentFramePositionText = ResourceService.Format("EditPage_TimelineFrameOriginalPhoto", total);
        else if (_host.Cover.IsPlayheadOnEffectiveCover)
            CurrentFramePositionText = ResourceService.Format("EditPage_TimelineFrameKeyPhoto", total);
        else
            CurrentFramePositionText = $"#{ph.FrameIndex + 1} / {total}";
    }

    private void SyncStateAfterPlayheadOrSelectionChange(
        bool emitPlayheadPreview,
        bool requestScrollToTarget = false,
        TimelineFrame? scrollTargetOverride = null)
    {
        TimelineFrame? effectiveActionTarget = PlayheadTimelineFrame;
        if (!ReferenceEquals(SelectedTimelineFrame, effectiveActionTarget))
            SelectedTimelineFrame = effectiveActionTarget;
        else
            RefreshSelectionAndPlayheadBindings();

        UpdateFramePositionSummaryText();

        if (requestScrollToTarget)
        {
            var scrollTarget = scrollTargetOverride ?? PlayheadTimelineFrame;
            if (scrollTarget != null)
                RequestScrollToFrame?.Invoke(scrollTarget);
        }

        if (emitPlayheadPreview && !IsTimelinePlaying && PlayheadTimelineFrame is { } playheadFrame)
        {
            _host.Cover.SetShowingCover(false, notify: true);
            EmitCanvasPreviewForFrame(playheadFrame);
        }

        NotifyTimelineVisualChanged();
    }

    public void SelectTimelineFrameProgrammatically(TimelineFrame frame)
    {
        if (frame == null || TimelineFrames.Count == 0)
            return;
        int idx = Math.Clamp(frame.FrameIndex, 0, TimelineFrames.Count - 1);
        _playheadFrameIndex = idx;
        _playheadTimestampUs = TimelineFrames[idx].TimestampUs;

        EnsureProjectionUpToDate();
        var proj = CurrentTimelineProjection;
        long[] pts = GetCachedTimelineFrameStartUs();
        double fps = EffectiveTimelineFps;
        var coverMap = proj.MapSourceFrameToTimeline(idx, pts, TotalDurationUs, CurrentDraft.SelectedCoverClipId);
        long targetEffUs = coverMap.HasValue ? coverMap.Value.TimelineUs : 0L;
        if (proj.TrySnapEffectiveUsToFrameSpan(targetEffUs, pts, TotalDurationUs, fps, out long fStart, out long fEnd, out _))
        {
            _playheadEffectiveUs = fStart;
            _playheadEffectiveFrameEndUs = fEnd;
        }
        else
        {
            long maxUs = Math.Max(0L, proj.EffectiveVideoDurationUs > 0L ? proj.EffectiveVideoDurationUs : TotalDurationUs);
            _playheadEffectiveUs = Math.Clamp(targetEffUs, 0L, maxUs);
            long stepUs = Math.Max(16_667L, (long)Math.Round(1_000_000.0 / fps));
            _playheadEffectiveFrameEndUs = Math.Min(maxUs, _playheadEffectiveUs + stepUs);
        }

        OnPropertyChanged(nameof(PlayheadEffectiveUs));
        OnPropertyChanged(nameof(PlayheadEffectiveFrameEndUs));
        OnPropertyChanged(nameof(FormattedCurrentTimecode));
        OnPropertyChanged(nameof(CanSplitAtPlayhead));
        OnPropertyChanged(nameof(CanTrimClipStartToPlayhead));
        OnPropertyChanged(nameof(CanTrimClipEndToPlayhead));
        OnPropertyChanged(nameof(CanNavigatePreviousFrame));
        OnPropertyChanged(nameof(CanNavigateNextFrame));
        NotifyTimelineTelemetryChanged();

        SyncStateAfterPlayheadOrSelectionChange(emitPlayheadPreview: true, requestScrollToTarget: true, scrollTargetOverride: TimelineFrames[idx]);
    }

    [RelayCommand]
    public void NavigatePreviousFrame()
    {
        if (!CanNavigatePreviousFrame)
            return;
        StepEffectiveFrame(-1);
    }

    [RelayCommand]
    public void NavigateNextFrame()
    {
        if (!CanNavigateNextFrame)
            return;
        StepEffectiveFrame(1);
    }

    [RelayCommand]
    public void GoToKeyPhoto()
    {
        if (_host.Cover.GetEffectiveCoverMapping() is { } covMap)
        {
            SeekEffectiveTimelineUs(covMap.TimelineUs, emitPreview: true, snapToFrameBoundary: true);
            if (IsFrameGridMode)
                EnsurePlayheadSliceSelected();
            RequestScrollToPlayhead?.Invoke();
        }
    }

    [RelayCommand]
    public void GoToOriginalPhoto()
    {
        if (CurrentTimelineProjection.MapSourceFrameToTimeline(
                OriginalCoverFrameIndex, GetCachedTimelineFrameStartUs(), TotalDurationUs) is not { } target)
        {
            return;
        }
        _host.RequestStopPlayback();
        SeekEffectiveTimelineUs(target.TimelineUs);
        RequestScrollToPlayhead?.Invoke();
    }

    [RelayCommand]
    public void RevertExternalFrameEdit()
    {
        TryRestoreCurrentSliceFrameImage();
    }

    private bool TryRestoreCurrentSliceFrameImage()
    {
        var slices = GetCurrentEffectiveSlices();
        if (slices.Count == 0)
            return false;
        int current = IsFrameGridMode && _primarySelectedSliceIndex >= 0 && _primarySelectedSliceIndex < slices.Count
            ? _primarySelectedSliceIndex
            : FindCurrentEffectiveSliceIndex(slices);
        if (current < 0 || current >= slices.Count)
            return false;
        var slice = slices[current];
        var clip = CurrentTimelineProjection.VideoClips[slice.ClipIndex].Clip;
        if (clip.FrameImagePath is null)
            return false;
        _host.Cover.RestorePicture(clip, slice.ClipIndex, slice.TimelineStartUs);
        return true;
    }

    internal void SyncTimelineCoverMarkersFromDraft()
    {
        if (TimelineFrames.Count == 0)
        {
            _cachedCurrentCoverFrameIndex = -1;
            return;
        }

        _cachedCurrentCoverFrameIndex = _host.Cover.GetEffectiveCoverMapping()?.SourceFrameIndex ?? -1;
        for (int i = 0; i < TimelineFrames.Count; i++)
            TimelineFrames[i].IsStillPhoto = i == _cachedCurrentCoverFrameIndex;

        UpdateFramePositionSummaryText();
        _host.Cover.NotifyCoverSelection();
        OnPropertyChanged(nameof(CurrentCoverFrameIndex));
        OnPropertyChanged(nameof(ShowCurrentCoverMarker));
        OnPropertyChanged(nameof(ShowOriginalCoverMarker));
        OnPropertyChanged(nameof(CurrentCoverMarkerLabel));
        NotifyTimelineVisualChanged();
    }

    internal void RefreshSelectionAndPlayheadBindings()
    {
        OnPropertyChanged(nameof(PlayheadFrameIndex));
        OnPropertyChanged(nameof(PlayheadTimestampUs));
        OnPropertyChanged(nameof(CanNavigatePreviousFrame));
        OnPropertyChanged(nameof(CanNavigateNextFrame));
        OnPropertyChanged(nameof(HasSelectedTimelineFrame));
        _host.NotifyTimelineCollectionStateChanged();
        _host.Cover.NotifyCoverSelection();
        OnPropertyChanged(nameof(IsGoToOriginalPhotoEnabled));
        OnPropertyChanged(nameof(FormattedCurrentTimecode));
        _host.Cover.NotifyPreviewKind();
        NotifyTimelineTelemetryChanged();
    }

    internal void RefreshTimelineAndCanvasBindings()
    {
        RefreshSelectionAndPlayheadBindings();
        _host.Cover.NotifyCoverActions();
        OnPropertyChanged(nameof(CurrentCoverFrameIndex));
        OnPropertyChanged(nameof(OriginalCoverFrameIndex));
        OnPropertyChanged(nameof(ShowCurrentCoverMarker));
        OnPropertyChanged(nameof(ShowOriginalCoverMarker));
        OnPropertyChanged(nameof(OriginalCoverMarkerLabel));
        OnPropertyChanged(nameof(CurrentCoverMarkerLabel));
        OnPropertyChanged(nameof(HasOriginalPhotoFrame));
        _host.NotifyTransformCanvasChanged();
        OnPropertyChanged(nameof(TotalDurationUs));
        OnPropertyChanged(nameof(HasTrimDraft));
        OnPropertyChanged(nameof(CanEditTrim));
        OnPropertyChanged(nameof(TrimSummaryText));
        OnPropertyChanged(nameof(TrimDurationText));
        OnPropertyChanged(nameof(FormattedTotalDuration));
        SyncTimelineClipsBindings();
        NotifyTimelineVisualChanged();
    }
}
