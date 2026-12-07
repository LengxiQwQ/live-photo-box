using Avalonia;
using Avalonia.Controls;
using LivePhotoBox.Avalonia.ViewModels;

namespace LivePhotoBox.Avalonia.Views;

public partial class SettingsPage : UserControl
{
    public SettingsViewModel ViewModel => SettingsViewModel.Instance;

    public SettingsPage()
    {
        DataContext = ViewModel;
        InitializeComponent();
        ViewModel.SettingsRestored += (_, _) => PageScrollViewer.Offset = new Vector(0, 0);
    }
}
