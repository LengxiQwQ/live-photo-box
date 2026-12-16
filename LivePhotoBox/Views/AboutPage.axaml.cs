using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.TextFormatting;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using LivePhotoBox.ViewModels;

namespace LivePhotoBox.Views;

public partial class AboutPage : UserControl
{
    public AboutViewModel ViewModel { get; }

    public AboutPage()
    {
        ViewModel = new AboutViewModel();
        DataContext = ViewModel;
        InitializeComponent();
        VersionLine.LayoutUpdated += UpdateVersionLink;
    }

    private TextLayout? _versionLayout;

    // 整行共用同一条文字基线，透明按钮只覆盖版本号实际排版的范围。
    private void UpdateVersionLink(object? sender, EventArgs e)
    {
        var layout = VersionLine.TextLayout;
        if (ReferenceEquals(layout, _versionLayout)) return;
        _versionLayout = layout;
        string version = ViewModel.AppVersion;
        int start = VersionLine.Text?.IndexOf(version, StringComparison.Ordinal) ?? -1;
        if (start < 0 || version.Length == 0)
        {
            VersionLink.IsVisible = false;
            return;
        }

        var bounds = default(Rect);
        foreach (var rect in layout.HitTestTextRange(start, version.Length))
            bounds = bounds.Width == 0 ? rect : bounds.Union(rect);
        VersionLink.IsVisible = bounds.Width > 0;
        VersionLink.Margin = new Thickness(bounds.X, 0, 0, 0);
        VersionLink.Width = bounds.Width;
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
