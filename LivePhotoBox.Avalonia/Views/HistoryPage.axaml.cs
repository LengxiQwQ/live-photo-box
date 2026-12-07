using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using LivePhotoBox.Avalonia.Services;
using LivePhotoBox.Avalonia.ViewModels;

namespace LivePhotoBox.Avalonia.Views;

public partial class HistoryPage : UserControl
{
    public HistoryViewModel ViewModel { get; }

    public HistoryPage()
    {
        ViewModel = new HistoryViewModel();
        DataContext = ViewModel;
        InitializeComponent();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ViewModel.CancelScan();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnRevealHistoryOutputClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string path } || string.IsNullOrWhiteSpace(path))
            return;

        if (File.Exists(path))
            AvaloniaFilePickerService.Instance.RevealFileInExplorer(path);
        else if (Directory.Exists(Path.GetDirectoryName(path)) && Path.GetDirectoryName(path) is { } dir)
            AvaloniaFilePickerService.Instance.OpenFolderInExplorer(dir);
    }
}
