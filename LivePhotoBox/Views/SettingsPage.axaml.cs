using Avalonia;
using Avalonia.Controls;
using LivePhotoBox.ViewModels;

namespace LivePhotoBox.Views;

public partial class SettingsPage : UserControl
{
    public SettingsViewModel ViewModel => SettingsViewModel.Instance;

    public SettingsPage()
    {
        DataContext = ViewModel;
        InitializeComponent();
        ViewModel.SettingsRestored += (_, _) => PageScrollViewer.Offset = new Vector(0, 0);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ViewModel.OnSettingsPageOpened();
    }
}
