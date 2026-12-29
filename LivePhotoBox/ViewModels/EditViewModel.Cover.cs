using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using LivePhotoBox.Models;

namespace LivePhotoBox.ViewModels;

/// <summary>
/// 封面属性与命令转发分片（逻辑位于 <see cref="Editor.EditCoverViewModel"/>）。
/// </summary>
public sealed partial class EditViewModel
{
    public bool ShowingCover => Cover.ShowingCover;
    public bool ShowPreviewSwitcher => Cover.ShowPreviewSwitcher;
    public bool IsComparingOriginalCover
    {
        get => Cover.IsComparingOriginalCover;
        set => Cover.IsComparingOriginalCover = value;
    }
    public bool CanCompareOriginalCover => Cover.CanCompareOriginalCover;
    public bool ShowCanvasPreviewBadge => Cover.ShowCanvasPreviewBadge;
    public string CanvasPreviewBadgeText => Cover.CanvasPreviewBadgeText;

    public bool CoverFollowsFrame => Cover.CoverFollowsFrame;
    public bool CanSetCoverPosition => Cover.CanSetCoverPosition;
    public bool CanJumpToMatchedCoverFrame => Cover.CanJumpToMatchedCoverFrame;
    public bool IsCurrentCoverFrame => Cover.IsCurrentCoverFrame;
    public bool CanMarkSelectedFrameAsCover => Cover.CanMarkSelectedFrameAsCover;
    public bool IsPlayheadOnEffectiveCover => Cover.IsPlayheadOnEffectiveCover;

    public string SetCoverPositionLabel => Cover.SetCoverPositionLabel;
    public string SetCoverButtonLabel => Cover.SetCoverButtonLabel;

    public IRelayCommand ExtractCurrentFrameAsCoverCommand => Cover.ExtractCurrentFrameAsCoverCommand;
    public IRelayCommand MatchCoverToPlayheadCommand => Cover.MatchCoverToPlayheadCommand;
    public IRelayCommand JumpToMatchedCoverFrameCommand => Cover.JumpToMatchedCoverFrameCommand;
    public IRelayCommand ShowPlayheadFrameCommand => Cover.ShowPlayheadFrameCommand;
    public IRelayCommand PreviewCoverCommand => Cover.PreviewCoverCommand;

    public TimelineCoverMapping? GetEffectiveCoverMapping() => Cover.GetEffectiveCoverMapping();
    public Task<bool> SetCoverPhotoFromSlotAsync(string imagePath) => Cover.SetCoverPhotoFromSlotAsync(imagePath);
    public Task<bool> SetMotionVideoFromSlotAsync(string videoPath) => Cover.SetMotionVideoFromSlotAsync(videoPath);
}
