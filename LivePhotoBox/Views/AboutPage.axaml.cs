using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.TextFormatting;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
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
        VersionLine.SizeChanged += OnVersionLineSizeChanged;
        VersionLine.PropertyChanged += OnVersionLinePropertyChanged;
    }

    private TextLayout? _versionLayout;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Dispatcher.UIThread.Post(UpdateVersionLink, DispatcherPriority.Loaded);
    }

    private void OnVersionLineSizeChanged(object? sender, SizeChangedEventArgs e) => UpdateVersionLink();

    private void OnVersionLinePropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == TextBlock.TextProperty)
            Dispatcher.UIThread.Post(UpdateVersionLink, DispatcherPriority.Loaded);
    }

    // 整行共用同一条文字基线，透明按钮只覆盖版本号实际排版的范围。
    private void UpdateVersionLink()
    {
        var layout = VersionLine.TextLayout;
        if (layout == null || ReferenceEquals(layout, _versionLayout)) return;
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
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard != null)
                await clipboard.SetTextAsync("me@lengxiqwq.com");
            await ViewModel.NotifyCopiedAsync();
        }
        catch (Exception ex)
        {
            LogService.Warn($"Copy email failed: {ex.Message}", source: LogSource.UI);
        }
    }

    private async void OnCopyQqClicked(object? sender, RoutedEventArgs e)
    {
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard != null)
                await clipboard.SetTextAsync("3197635836");
            await ViewModel.NotifyCopiedAsync();
        }
        catch (Exception ex)
        {
            LogService.Warn($"Copy QQ failed: {ex.Message}", source: LogSource.UI);
        }
    }
}
