using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using LivePhotoBox.Avalonia.ViewModels;

namespace LivePhotoBox.Avalonia.Views;

public partial class AboutPage : UserControl
{
    public AboutViewModel ViewModel { get; }

    public AboutPage()
    {
        ViewModel = new AboutViewModel();
        DataContext = ViewModel;
        InitializeComponent();
    }

    private async void OnCopyEmailClicked(object? sender, RoutedEventArgs e)
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard != null)
            await clipboard.SetTextAsync("me@lengxiqwq.com");
        await ViewModel.NotifyCopiedAsync();
    }

    private async void OnCopyQqClicked(object? sender, RoutedEventArgs e)
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard != null)
            await clipboard.SetTextAsync("3197635836");
        await ViewModel.NotifyCopiedAsync();
    }
}
