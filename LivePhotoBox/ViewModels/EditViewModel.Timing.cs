using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using LivePhotoBox.ViewModels.Editor;

namespace LivePhotoBox.ViewModels;

/// <summary>
/// 时长与节奏属性/命令转发分片（逻辑位于 <see cref="EditTimingViewModel"/>）。
/// </summary>
public sealed partial class EditViewModel
{
    public string RestoreTimingLabel => Timing.RestoreTimingLabel;
    public string FrameTimeLabel => Timing.FrameTimeLabel;
    public string SelectedFrameDurationDisplay => Timing.SelectedFrameDurationDisplay;

    public bool ShowCanvasFitModeOption => Timing.ShowCanvasFitModeOption;

    public int SelectedCanvasFitModeIndex
    {
        get => Timing.SelectedCanvasFitModeIndex;
        set => Timing.SelectedCanvasFitModeIndex = value;
    }

    public bool CanSortFrameSequence => Timing.CanSortFrameSequence;
    public bool CanReverseFrameSequence => Timing.CanReverseFrameSequence;

    public IRelayCommand SortFrameSequenceByNameCommand => Timing.SortFrameSequenceByNameCommand;
    public IRelayCommand ReverseFrameSequenceOrderCommand => Timing.ReverseFrameSequenceOrderCommand;

    public static string FormatHold(long us) => EditTimingViewModel.FormatHold(us);
    public long[] SelectedPictureTimes(bool original = false) => Timing.SelectedPictureTimes(original);
    public Task ApplyPictureTimingAsync(string mode, double value, bool entireTimeline = false) =>
        Timing.ApplyPictureTimingAsync(mode, value, entireTimeline);
}
