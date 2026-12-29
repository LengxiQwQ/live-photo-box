using System;
using System.Collections.Generic;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using LivePhotoBox.Models;
using LivePhotoBox.Services;

namespace LivePhotoBox.ViewModels.Editor;

/// <summary>
/// 精细化草稿变更域标志位，用于按需局部派发子 ViewModel 的 PropertyChanged 通知，
/// 避免单次编辑触发全量属性广播风暴。
/// </summary>
[Flags]
public enum EditDraftChangeArea
{
    None = 0,
    Cover = 1 << 0,
    Video = 1 << 1,
    Transform = 1 << 2,
    TimelineClips = 1 << 3,
    Timing = 1 << 4,
    Audio = 1 << 5,
    Output = 1 << 6,
    Metadata = 1 << 7,
    Privacy = 1 << 8,
    All = Cover | Video | Transform | TimelineClips | Timing | Audio | Output | Metadata | Privacy
}

/// <summary>
/// 编辑页非破坏性草稿状态存储中心：
/// 独占 <see cref="EditHistoryStack"/>、已保存快照与记忆化 <see cref="EditDraftEvaluation"/>，
/// 并在每次提交/撤销/重做/重置时仅发射精确的 <see cref="EditDraftChangeArea"/> 差分事件。
/// </summary>
public sealed class EditDraftStore : ObservableObject
{
    private readonly EditHistoryStack _historyStack;
    private readonly Func<bool> _isExportBusy;
    private EditDocument? _document;
    private EditDraftState? _savedDraft;
    private EditDraftEvaluation? _cachedEvaluation;

    public EditDraftStore(Func<bool>? isExportBusy = null, int maxHistoryCapacity = 50)
    {
        _historyStack = new EditHistoryStack(maxHistoryCapacity);
        _isExportBusy = isExportBusy ?? (() => false);
    }

    public EditDocument? Document => _document;
    public EditDraftState CurrentDraft => _historyStack.Current;
    public EditDraftState BaselineDraft => _historyStack.Baseline;
    public EditDraftEvaluation Evaluation => _cachedEvaluation ??= CurrentDraft.Evaluate(_document);

    public bool CanUndo => _document != null && _historyStack.CanUndo && !_isExportBusy();
    public bool CanRedo => _document != null && _historyStack.CanRedo && !_isExportBusy();
    public bool HasActiveEdits => _document != null && Evaluation.IsDirty;
    public bool IsDirty => HasActiveEdits && (_savedDraft == null || !CurrentDraft.Equals(_savedDraft));
    public bool IsClean => !IsDirty;
    public bool IsSavedWithActiveEdits => HasActiveEdits && !IsDirty;
    public int PendingChangeCount => IsDirty ? Evaluation.ChangeKinds.Count : 0;

    /// <summary>
    /// 草稿变化事件：(Previous, Current, ChangedAreas)。
    /// </summary>
    public event Action<EditDraftState, EditDraftState, EditDraftChangeArea>? DraftChanged;

    /// <summary>
    /// 仅当已保存基线快照（<see cref="MarkSaved"/>）变化而草稿本身不变时触发。
    /// </summary>
    public event Action? DirtyStateChanged;

    public void AttachDocument(EditDocument? document)
    {
        if (ReferenceEquals(_document, document))
            return;
        _document = document;
        _cachedEvaluation = null;
        NotifyCoreProperties();
    }

    public void Reset(EditDocument? document, EditDraftState? initial = null)
    {
        EditDraftState previous = _historyStack.Current;
        _document = document;
        _savedDraft = null;
        _cachedEvaluation = null;
        _historyStack.Reset(initial ?? EditDraftState.CreateInitial(document));
        EditDraftState current = _historyStack.Current;
        NotifyCoreProperties();
        DraftChanged?.Invoke(previous, current, EditDraftChangeArea.All);
    }

    public bool Commit(EditDraftState next)
    {
        ArgumentNullException.ThrowIfNull(next);
        EditDraftState previous = _historyStack.Current;
        if (!_historyStack.Commit(next))
            return false;

        _cachedEvaluation = null;
        EditDraftChangeArea areas = ComputeChangedAreas(previous, next);
        NotifyCoreProperties();
        DraftChanged?.Invoke(previous, next, areas);
        return true;
    }

    public bool Undo()
    {
        EditDraftState previous = _historyStack.Current;
        if (!_historyStack.Undo())
            return false;

        EditDraftState current = _historyStack.Current;
        _cachedEvaluation = null;
        EditDraftChangeArea areas = ComputeChangedAreas(previous, current);
        NotifyCoreProperties();
        DraftChanged?.Invoke(previous, current, areas);
        return true;
    }

    public bool Redo()
    {
        EditDraftState previous = _historyStack.Current;
        if (!_historyStack.Redo())
            return false;

        EditDraftState current = _historyStack.Current;
        _cachedEvaluation = null;
        EditDraftChangeArea areas = ComputeChangedAreas(previous, current);
        NotifyCoreProperties();
        DraftChanged?.Invoke(previous, current, areas);
        return true;
    }

    public bool ResetToBaseline()
    {
        return Commit(_historyStack.Baseline);
    }

    public void MarkSaved(EditDraftState savedSnapshot)
    {
        ArgumentNullException.ThrowIfNull(savedSnapshot);
        _savedDraft = savedSnapshot;
        OnPropertyChanged(nameof(HasActiveEdits));
        OnPropertyChanged(nameof(IsDirty));
        OnPropertyChanged(nameof(IsClean));
        OnPropertyChanged(nameof(IsSavedWithActiveEdits));
        OnPropertyChanged(nameof(PendingChangeCount));
        DirtyStateChanged?.Invoke();
    }

    public void NotifyExportBusyChanged()
    {
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));
    }

    private void NotifyCoreProperties()
    {
        OnPropertyChanged(nameof(CurrentDraft));
        OnPropertyChanged(nameof(Evaluation));
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));
        OnPropertyChanged(nameof(HasActiveEdits));
        OnPropertyChanged(nameof(IsDirty));
        OnPropertyChanged(nameof(IsClean));
        OnPropertyChanged(nameof(IsSavedWithActiveEdits));
        OnPropertyChanged(nameof(PendingChangeCount));
    }

    public static EditDraftChangeArea ComputeChangedAreas(EditDraftState previous, EditDraftState current)
    {
        if (ReferenceEquals(previous, current))
            return EditDraftChangeArea.None;

        var areas = EditDraftChangeArea.None;

        bool coverChanged =
            !Equals(previous.CoverSelection, current.CoverSelection) ||
            previous.Position != current.Position ||
            previous.SelectedCoverFrameIndex != current.SelectedCoverFrameIndex ||
            previous.SelectedCoverTimestampUs != current.SelectedCoverTimestampUs ||
            previous.SelectedCoverClipId != current.SelectedCoverClipId ||
            !StringComparer.OrdinalIgnoreCase.Equals(previous.ReplacedCoverPath, current.ReplacedCoverPath);
        if (coverChanged)
            areas |= EditDraftChangeArea.Cover;

        bool replacedCoverChanged = !StringComparer.OrdinalIgnoreCase.Equals(previous.ReplacedCoverPath, current.ReplacedCoverPath);
        if (replacedCoverChanged)
            areas |= EditDraftChangeArea.Metadata | EditDraftChangeArea.Output;

        bool videoChanged = !StringComparer.OrdinalIgnoreCase.Equals(previous.ReplacedVideoPath, current.ReplacedVideoPath);
        if (videoChanged)
            areas |= EditDraftChangeArea.Video | EditDraftChangeArea.TimelineClips | EditDraftChangeArea.Timing | EditDraftChangeArea.Audio | EditDraftChangeArea.Output;

        if (previous.RotationDegrees != current.RotationDegrees || previous.FlipHorizontal != current.FlipHorizontal)
            areas |= EditDraftChangeArea.Transform;

        bool videoClipsChanged = !previous.VideoClips.SequenceEqual(current.VideoClips);
        bool audioClipsChanged = !previous.AudioClips.SequenceEqual(current.AudioClips);

        if (videoClipsChanged || audioClipsChanged ||
            previous.AudioTrackExplicitlyCleared != current.AudioTrackExplicitlyCleared ||
            previous.IsAudioLinked != current.IsAudioLinked)
        {
            areas |= EditDraftChangeArea.TimelineClips;
        }

        if (videoClipsChanged || previous.CanvasFitMode != current.CanvasFitMode)
            areas |= EditDraftChangeArea.Timing;

        if (audioClipsChanged ||
            previous.VolumePercent != current.VolumePercent ||
            previous.RemoveAudioTrack != current.RemoveAudioTrack ||
            previous.AudioTrackExplicitlyCleared != current.AudioTrackExplicitlyCleared ||
            previous.IsAudioLinked != current.IsAudioLinked)
        {
            areas |= EditDraftChangeArea.Audio;
        }

        if (previous.TargetProtocol != current.TargetProtocol ||
            previous.TargetMediaFormat != current.TargetMediaFormat ||
            previous.CanvasFitMode != current.CanvasFitMode)
        {
            areas |= EditDraftChangeArea.Output;
        }

        bool photoPatchChanged = !string.Equals(previous.PhotoMetadataChanges, current.PhotoMetadataChanges, StringComparison.Ordinal);
        bool privacyFlagsChanged =
            previous.StripGpsLocation != current.StripGpsLocation ||
            previous.StripCameraModel != current.StripCameraModel;

        if (previous.CaptureDateTimeOverride != current.CaptureDateTimeOverride ||
            photoPatchChanged ||
            privacyFlagsChanged)
        {
            areas |= EditDraftChangeArea.Metadata;
        }

        if (privacyFlagsChanged || (photoPatchChanged && DidPrivacyFieldsChange(previous.PhotoMetadataChanges, current.PhotoMetadataChanges)))
            areas |= EditDraftChangeArea.Privacy;

        return areas == EditDraftChangeArea.None ? EditDraftChangeArea.All : areas;
    }

    private static bool DidPrivacyFieldsChange(string prevPatch, string curPatch)
    {
        var prev = PhotoMetadata.ReadChanges(prevPatch);
        var cur = PhotoMetadata.ReadChanges(curPatch);

        foreach (PhotoField field in PhotoMetadata.GpsFields)
        {
            if (FieldDiffers(prev, cur, field))
                return true;
        }
        foreach (PhotoField field in PhotoMetadata.CameraFields)
        {
            if (FieldDiffers(prev, cur, field))
                return true;
        }
        return false;
    }

    private static bool FieldDiffers(
        SortedDictionary<PhotoField, string?> left,
        SortedDictionary<PhotoField, string?> right,
        PhotoField field)
    {
        bool hasLeft = left.TryGetValue(field, out string? leftVal);
        bool hasRight = right.TryGetValue(field, out string? rightVal);
        if (hasLeft != hasRight) return true;
        return hasLeft && !string.Equals(leftVal, rightVal, StringComparison.Ordinal);
    }
}
