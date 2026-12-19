using System;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using LivePhotoBox.Services;
using LivePhotoBox.ViewModels;

namespace LivePhotoBox.Views;

public partial class SegmentPage : UserControl
{
    private string _committedSourcePath = string.Empty;

    public SegmentViewModel ViewModel { get; }

    public SegmentPage()
    {
        InitializeComponent();
        ViewModel = new SegmentViewModel();
        DataContext = ViewModel;
        DetachedFromVisualTree += (_, _) => ViewModel.CancelPreviewLoads();
    }

    private async void OnBrowseSourceClicked(object? sender, RoutedEventArgs e)
    {
        if (!ViewModel.CanEditInputs) return;

        var types = new[]
        {
            new FilePickerFileType(ResourceService.GetString("EditPage_InspectorInfoVideoLabel.Text"))
            {
                Patterns = ["*.mp4", "*.mov", "*.m4v"]
            }
        };

        string? path = await FilePickerService.Instance.PickFileAsync(
            ResourceService.GetString("SegmentPage_SourceVideoLabel.Text"),
            types);
        if (string.IsNullOrWhiteSpace(path)) return;

        await ViewModel.SetSourceVideoAsync(path);
        _committedSourcePath = ViewModel.SourceVideoPath ?? string.Empty;
    }

    private async void OnSourcePathLostFocus(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.IsProcessing || ViewModel.IsProbingVideo) return;

        string path = ViewModel.SourceVideoPath?.Trim() ?? string.Empty;

        // Cleared source commit must reset stale loaded state.
        if (string.IsNullOrWhiteSpace(path))
        {
            if (!string.IsNullOrWhiteSpace(_committedSourcePath) || ViewModel.IsVideoLoaded)
            {
                await ViewModel.CommitSourcePathAsync();
                _committedSourcePath = ViewModel.SourceVideoPath ?? string.Empty;
            }
            return;
        }

        if (string.Equals(path, _committedSourcePath, StringComparison.OrdinalIgnoreCase)) return;

        await ViewModel.CommitSourcePathAsync();
        _committedSourcePath = ViewModel.SourceVideoPath ?? string.Empty;
    }

    private async void OnBrowseOutputClicked(object? sender, RoutedEventArgs e)
    {
        if (!ViewModel.CanEditInputs) return;

        string? folder = await FilePickerService.Instance.PickFolderAsync(
            ResourceService.GetString("SegmentPage_OutputDirLabel.Text"));
        if (string.IsNullOrWhiteSpace(folder)) return;

        ViewModel.OutputDirectory = folder;
        ViewModel.Validate();
    }

    private void OnAddSegmentClicked(object? sender, RoutedEventArgs e) => ViewModel.AddSegment();

    private void OnRemoveSegmentClicked(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is SegmentItemViewModel item)
            ViewModel.RemoveSegment(item);
    }

    private void OnThumbnailClicked(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is SegmentThumbnailItem item)
            ViewModel.SetSelectedCover(item.PtsUs);
    }

    private void OnStartSliderValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (DataContext is not SegmentViewModel viewModel) return;
        if (Math.Abs(e.NewValue - viewModel.SelectedStartValueMs) < 0.0005) return;
        viewModel.SetSelectedStartValueMs(e.NewValue);
    }

    private void OnCoverSliderValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (DataContext is not SegmentViewModel viewModel) return;
        if (Math.Abs(e.NewValue - viewModel.SelectedCoverValueMs) < 0.0005) return;
        viewModel.SetSelectedCoverValueMs(e.NewValue);
    }

    private async void OnActionClicked(object? sender, RoutedEventArgs e) => await ViewModel.ToggleProcessingAsync();

    private async void OnOpenOutputClicked(object? sender, RoutedEventArgs e) => await ViewModel.OpenOutputFolderAsync();
}
