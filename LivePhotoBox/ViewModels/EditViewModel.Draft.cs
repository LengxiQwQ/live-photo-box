using CommunityToolkit.Mvvm.Input;
using LivePhotoBox.Models;

namespace LivePhotoBox.ViewModels;

/// <summary>
/// 草稿存储、撤销/重做与全部重置转发分片（逻辑位于 <see cref="Editor.EditDraftStore"/>）。
/// </summary>
public sealed partial class EditViewModel
{
    public EditDraftState CurrentDraft => DraftStore.CurrentDraft;
    public EditDraftEvaluation DraftEvaluation => DraftStore.Evaluation;
    public bool CanUndo => DraftStore.CanUndo;
    public bool CanRedo => DraftStore.CanRedo;
    public bool IsDraftDirty => DraftStore.IsDirty;
    public bool IsDraftClean => DraftStore.IsClean;

    // ── 撤销 / 重做 / 重置全部草稿 ──

    [RelayCommand]
    public void Undo() => Timeline.HandleHistoryMove(redo: false);

    [RelayCommand]
    public void Redo() => Timeline.HandleHistoryMove(redo: true);

    [RelayCommand]
    public void ResetAllDraftChanges()
    {
        if (Output.IsExportInProgress)
            return;

        RequestStopPlayback();
        DraftStore.ResetToBaseline();
        if (HasEffectiveCoverPhoto)
            Cover.PreviewCover();
        else
            RefreshCurrentCanvasPreview();
    }
}
