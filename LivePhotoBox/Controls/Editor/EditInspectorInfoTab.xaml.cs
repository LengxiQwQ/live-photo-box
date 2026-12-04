/*
 * EditInspectorInfoTab.xaml.cs
 *
 * 检查器 Tab 1（信息）：文件概览、静图规格、动态视频规格、EXIF、属性隐私即刻编辑与封装详情。
 */

using LivePhotoBox.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LivePhotoBox.Controls.Editor;

public sealed partial class EditInspectorInfoTab : UserControl
{
    public EditViewModel ViewModel => AppViewModel.Instance.Edit;

    public EditInspectorInfoTab()
    {
        InitializeComponent();
    }

    public void SetCompactLayout(bool isCompact)
    {
        if (RootContentPanel is null)
            return;

        RootContentPanel.Padding = isCompact
            ? new Thickness(10, 8, 10, 12)
            : new Thickness(12, 10, 12, 14);
        RootContentPanel.Spacing = isCompact ? 10 : 12;

        GridLength labelWidth = new GridLength(isCompact ? 56 : 68);
        PhotoResLabelCol.Width = labelWidth;
        PhotoFmtLabelCol.Width = labelWidth;
        PhotoRangeLabelCol.Width = labelWidth;
        VideoSpecLabelCol.Width = labelWidth;
        VideoTimingLabelCol.Width = labelWidth;
        VideoSizeLabelCol.Width = labelWidth;
        VideoAudioLabelCol.Width = labelWidth;
        ExifCameraLabelCol.Width = labelWidth;
        ExifLensLabelCol.Width = labelWidth;
        ExifExposureLabelCol.Width = labelWidth;
        ExifTimeLabelCol.Width = labelWidth;
        ExifPlaceLabelCol.Width = labelWidth;
        ContainerStructLabelCol.Width = labelWidth;
        ContainerPairLabelCol.Width = labelWidth;
    }
}
