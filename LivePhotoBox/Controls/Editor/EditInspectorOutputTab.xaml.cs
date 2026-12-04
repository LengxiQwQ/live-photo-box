/*
 * EditInspectorOutputTab.xaml.cs
 *
 * 检查器 Tab 2（输出）：目标格式配置、精简导出方案预览与待保存更改清单。
 */

using LivePhotoBox.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LivePhotoBox.Controls.Editor;

public sealed partial class EditInspectorOutputTab : UserControl
{
    public EditViewModel ViewModel => AppViewModel.Instance.Edit;

    public EditInspectorOutputTab()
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
        OutputFormLabelCol.Width = labelWidth;
        OutputVideoLabelCol.Width = labelWidth;
    }
}
