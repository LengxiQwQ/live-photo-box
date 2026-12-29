using Avalonia.Controls;

namespace LivePhotoBox.Controls.Editor;

/// <summary>
/// 右侧 3-Tab 检查器容器（编辑 / 信息 / 输出），向编辑页暴露槽位拖放目标桥接与瞬态编辑器收敛接口。
/// </summary>
public partial class EditInspectorPanel : UserControl
{
    public EditInspectorPanel()
    {
        InitializeComponent();
    }

    public Border CoverSlotDropTarget => EditTab.CoverSlotDropTarget;

    public Border VideoSlotDropTarget => EditTab.VideoSlotDropTarget;

    public void SetCoverSlotDropHighlight(bool highlighted) =>
        EditTab.SetCoverSlotDropHighlight(highlighted);

    public void SetVideoSlotDropHighlight(bool highlighted) =>
        EditTab.SetVideoSlotDropHighlight(highlighted);

    public void CloseTransientEditors()
    {
        EditTab.CloseTransientEditors();
        InfoTab.CloseTransientEditors();
    }
}
