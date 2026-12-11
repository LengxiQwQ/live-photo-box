using System;
using System.Net.Http;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using FluentAvalonia.UI.Controls;
using LivePhotoBox.Models;
using LivePhotoBox.Services;

namespace LivePhotoBox.Avalonia.Services;

public static class ChangelogDialogService
{
    private const string RawUrlEn = "https://raw.githubusercontent.com/LengxiQwQ/live-photo-box/master/changelogs/CHANGELOG.en.md";
    private const string RawUrlZh = "https://raw.githubusercontent.com/LengxiQwQ/live-photo-box/master/changelogs/CHANGELOG.md";
    private const string BlobUrlEn = "https://github.com/LengxiQwQ/live-photo-box/blob/master/changelogs/CHANGELOG.en.md";
    private const string BlobUrlZh = "https://github.com/LengxiQwQ/live-photo-box/blob/master/changelogs/CHANGELOG.md";
    private const string BaseUrl = "https://github.com/LengxiQwQ/live-photo-box/blob/master/changelogs/";

    private static readonly HttpClient HttpClient = new() { Timeout = TimeSpan.FromSeconds(15) };

    static ChangelogDialogService()
    {
        HttpClient.DefaultRequestHeaders.UserAgent.ParseAdd("LivePhotoBox-Avalonia-Changelog/1.0");
    }

    public static async Task ShowAsync()
    {
        bool isChinese = AvaloniaLocalizationService.Instance.IsChineseUi;
        string browserUrl = isChinese ? BlobUrlZh : BlobUrlEn;

        var contentHost = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Height = 430,
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 8),
            Child = BuildLoadingPanel(ResourceService.GetString("AboutPage_ChangelogDialog_Loading"))
        };
        contentHost.Bind(Border.BackgroundProperty, contentHost.GetResourceObservable("LpbSurfaceSubtleBrush"));
        contentHost.Bind(Border.BorderBrushProperty, contentHost.GetResourceObservable("LpbBorderBrush"));

        var headerGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(0, 0, 0, 8)
        };
        var titleBlock = new TextBlock
        {
            Text = ResourceService.GetString("AboutPage_ChangelogDialog_Title"),
            FontSize = 17,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        var openBrowserBtn = new Button
        {
            Content = ResourceService.GetString("AboutPage_ChangelogDialog_OpenBrowser"),
            Classes = { "lpb-btn-text", "accent" },
            VerticalAlignment = VerticalAlignment.Center
        };
        openBrowserBtn.Click += (_, _) => _ = AvaloniaFilePickerService.Instance.OpenUriAsync(browserUrl);
        Grid.SetColumn(openBrowserBtn, 1);
        headerGrid.Children.Add(titleBlock);
        headerGrid.Children.Add(openBrowserBtn);

        var root = new StackPanel
        {
            Spacing = 6,
            MinWidth = 0,
            MaxWidth = 760
        };
        root.Children.Add(headerGrid);
        root.Children.Add(contentHost);

        var dialog = new FAContentDialog
        {
            Content = root,
            CloseButtonText = ResourceService.GetString("Msg_GotIt"),
            DefaultButton = FAContentDialogButton.Close
        };

        _ = LoadAsync(contentHost, isChinese);
        await AvaloniaDialogService.Instance.ShowCustomAsync(dialog);
    }

    private static async Task LoadAsync(Border host, bool isChinese)
    {
        string? markdown = null;
        try
        {
            string url = isChinese ? RawUrlZh : RawUrlEn;
            markdown = await HttpClient.GetStringAsync(url).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogService.Warn($"Failed to fetch changelog: {ex.Message}", source: LogSource.System);
        }

        AvaloniaUiDispatcher.Instance.Post(() =>
        {
            if (string.IsNullOrWhiteSpace(markdown))
            {
                host.Child = new TextBlock
                {
                    Text = ResourceService.GetString("AboutPage_ChangelogDialog_Error"),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 13
                };
            }
            else
            {
                host.Child = MarkdownRenderService.RenderToControl(markdown, BaseUrl);
            }
        });
    }

    internal static Control BuildLoadingPanel(string message)
    {
        return new StackPanel
        {
            Spacing = 12,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new FAProgressRing
                {
                    IsIndeterminate = true,
                    Width = 28,
                    Height = 28,
                    HorizontalAlignment = HorizontalAlignment.Center
                },
                new TextBlock
                {
                    Text = message,
                    FontSize = 13,
                    HorizontalAlignment = HorizontalAlignment.Center
                }
            }
        };
    }
}
