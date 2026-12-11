using System;
using System.IO;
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

public static class CliManualDialogService
{
    private const string LocalFileEn = "CLI-User-Guide.en.md";
    private const string LocalFileZh = "CLI-User-Guide.zh-CN.md";
    private const string RawUrlEn = "https://raw.githubusercontent.com/LengxiQwQ/live-photo-box/master/docs/CLI-User-Guide.en.md";
    private const string RawUrlZh = "https://raw.githubusercontent.com/LengxiQwQ/live-photo-box/master/docs/CLI-User-Guide.zh-CN.md";
    private const string BlobUrlEn = "https://github.com/LengxiQwQ/live-photo-box/blob/master/docs/CLI-User-Guide.en.md";
    private const string BlobUrlZh = "https://github.com/LengxiQwQ/live-photo-box/blob/master/docs/CLI-User-Guide.zh-CN.md";
    private const string BaseUrl = "https://github.com/LengxiQwQ/live-photo-box/blob/master/docs/";

    private static readonly HttpClient HttpClient = new() { Timeout = TimeSpan.FromSeconds(15) };

    static CliManualDialogService()
    {
        HttpClient.DefaultRequestHeaders.UserAgent.ParseAdd("LivePhotoBox-Avalonia-CliManual/1.0");
    }

    public static async Task ShowAsync()
    {
        bool isChinese = AvaloniaLocalizationService.Instance.IsChineseUi;
        string? localPath = TryGetLocalPath(isChinese);
        string? localMarkdown = localPath != null ? TryReadFile(localPath) : null;

        var contentHost = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Height = 440,
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 8),
            Child = localMarkdown != null
                ? MarkdownRenderService.RenderToControl(localMarkdown, BaseUrl)
                : ChangelogDialogService.BuildLoadingPanel(ResourceService.GetString("AboutPage_CliManualDialog_Loading"))
        };
        contentHost.Bind(Border.BackgroundProperty, contentHost.GetResourceObservable("LpbSurfaceSubtleBrush"));
        contentHost.Bind(Border.BorderBrushProperty, contentHost.GetResourceObservable("LpbBorderBrush"));

        var headerGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(0, 0, 0, 8)
        };
        headerGrid.Children.Add(new TextBlock
        {
            Text = ResourceService.GetString("AboutPage_CliManualDialog_Title"),
            FontSize = 17,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        });

        var openExternalBtn = new Button
        {
            Content = ResourceService.GetString(localPath != null
                ? "AboutPage_CliManualDialog_OpenExternal"
                : "AboutPage_CliManualDialog_OpenBrowser"),
            Classes = { "lpb-btn-text", "accent" },
            VerticalAlignment = VerticalAlignment.Center
        };
        openExternalBtn.Click += (_, _) =>
        {
            if (localPath != null)
                _ = AvaloniaFilePickerService.Instance.OpenFileAsync(localPath);
            else
                _ = AvaloniaFilePickerService.Instance.OpenUriAsync(isChinese ? BlobUrlZh : BlobUrlEn);
        };
        Grid.SetColumn(openExternalBtn, 1);
        headerGrid.Children.Add(openExternalBtn);

        var root = new StackPanel
        {
            Spacing = 6,
            MinWidth = 0,
            MaxWidth = 820
        };
        root.Children.Add(headerGrid);
        root.Children.Add(contentHost);

        var dialog = new FAContentDialog
        {
            Content = root,
            CloseButtonText = ResourceService.GetString("Msg_GotIt"),
            DefaultButton = FAContentDialogButton.Close
        };

        if (localMarkdown == null)
            _ = FetchAndRenderAsync(contentHost, isChinese);

        await AvaloniaDialogService.Instance.ShowCustomAsync(dialog);
    }

    private static async Task FetchAndRenderAsync(Border host, bool isChinese)
    {
        string? markdown = null;
        try
        {
            string url = isChinese ? RawUrlZh : RawUrlEn;
            markdown = await HttpClient.GetStringAsync(url).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogService.Warn($"Failed to fetch CLI manual: {ex.Message}", source: LogSource.System);
        }

        AvaloniaUiDispatcher.Instance.Post(() =>
        {
            if (string.IsNullOrWhiteSpace(markdown))
            {
                host.Child = new TextBlock
                {
                    Text = ResourceService.GetString("AboutPage_CliManualDialog_Error"),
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

    private static string? TryGetLocalPath(bool isChinese)
    {
        string path = Path.Combine(AppContext.BaseDirectory, isChinese ? LocalFileZh : LocalFileEn);
        return File.Exists(path) ? path : null;
    }

    private static string? TryReadFile(string path)
    {
        try { return File.ReadAllText(path); }
        catch { return null; }
    }
}
