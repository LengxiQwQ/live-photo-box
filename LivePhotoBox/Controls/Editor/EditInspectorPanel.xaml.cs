/*
 * EditInspectorPanel.xaml.cs
 *
 * 实况照片精修右侧 3 选项卡检查器薄壳（剪辑 / 信息 / 输出）。
 * 负责监听自身实际宽度并在宽态/紧凑态之间平滑切换子面板内边距与列宽。
 */

using LivePhotoBox.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LivePhotoBox.Controls.Editor;

public sealed partial class EditInspectorPanel : UserControl
{
    private const double CompactWidthThreshold = 304.0;
    private bool? _isCompactApplied;

    public EditViewModel ViewModel => AppViewModel.Instance.Edit;

    public EditInspectorPanel()
    {
        InitializeComponent();
    }

    public void SyncExportVolumeSlider()
    {
        EditTab?.SyncExportVolumeSlider();
    }

    private void InspectorRootGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width <= 0)
            return;

        bool isCompact = e.NewSize.Width < CompactWidthThreshold;
        if (_isCompactApplied == isCompact)
            return;

        _isCompactApplied = isCompact;
        TabSegmented.Margin = isCompact
            ? new Thickness(10, 8, 10, 8)
            : new Thickness(14, 10, 14, 10);

        EditTab.SetCompactLayout(isCompact);
        InfoTab.SetCompactLayout(isCompact);
        OutputTab.SetCompactLayout(isCompact);
    }
}
