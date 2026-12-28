using Avalonia.Controls;
using LivePhotoBox.ViewModels;

namespace LivePhotoBox.Views;

public partial class HomePage : UserControl
{
    public HomeViewModel ViewModel { get; } = new();

    public HomePage()
    {
        DataContext = ViewModel;
        InitializeComponent();
    }

    protected override void OnAttachedToVisualTree(global::Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ViewModel.RefreshOnAttached();
    }
}
