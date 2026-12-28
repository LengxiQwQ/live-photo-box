using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using FluentAvalonia.UI.Controls;
using LivePhotoBox.Models;
using LivePhotoBox.Services;

namespace LivePhotoBox.Services;

public static class ChangelogDialogService
{
    private const string RawUrlEn = "https://raw.githubusercontent.com/LengxiQwQ/live-photo-box/master/changelogs/CHANGELOG.en.md";
    private const string RawUrlZh = "https://raw.githubusercontent.com/LengxiQwQ/live-photo-box/master/changelogs/CHANGELOG.md";
    private const string BlobUrlEn = "https://github.com/LengxiQwQ/live-photo-box/blob/master/changelogs/CHANGELOG.en.md";
    private const string BlobUrlZh = "https://github.com/LengxiQwQ/live-photo-box/blob/master/changelogs/CHANGELOG.md";
    private const string BaseUrl = "https://github.com/LengxiQwQ/live-photo-box/blob/master/changelogs/";

    private static readonly HttpClient HttpClient = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient(new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate
        })
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("LivePhotoBox-Changelog/1.0");
        return client;
    }

    public static async Task ShowAsync()
    {
        bool isChinese = LocalizationService.Instance.IsChineseUi;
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
            Classes = { "lpb-section-title" },
            VerticalAlignment = VerticalAlignment.Center
        };
        var openBrowserBtn = new Button
        {
            Content = ResourceService.GetString("AboutPage_ChangelogDialog_OpenBrowser"),
            Classes = { "lpb-btn-text", "accent" },
            VerticalAlignment = VerticalAlignment.Center
        };
        openBrowserBtn.Click += (_, _) => _ = FilePickerService.Instance.OpenUriAsync(browserUrl);
        Grid.SetColumn(openBrowserBtn, 1);
        headerGrid.Children.Add(titleBlock);
        headerGrid.Children.Add(openBrowserBtn);

        var root = new StackPanel
        {
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        root.Children.Add(headerGrid);
        root.Children.Add(contentHost);

        var dialog = new FAContentDialog
        {
            Content = root,
            CloseButtonText = ResourceService.GetString("Msg_GotIt"),
            DefaultButton = FAContentDialogButton.Close
        };
        dialog.Resources["ContentDialogMinWidth"] = 580.0;
        dialog.Resources["ContentDialogMaxWidth"] = 820.0;

        using var cts = new CancellationTokenSource();
        dialog.Closed += (_, _) => { try { cts.Cancel(); } catch (ObjectDisposedException) { } };

        _ = LoadAsync(contentHost, isChinese, cts.Token);
        await DialogService.Instance.ShowCustomAsync(dialog);
        cts.Cancel();
    }

    private static async Task LoadAsync(Border host, bool isChinese, CancellationToken ct)
    {
        string? markdown = null;
        try
        {
            string url = isChinese ? RawUrlZh : RawUrlEn;
            markdown = await HttpClient.GetStringAsync(url, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            LogService.Warn($"Failed to fetch changelog: {ex.Message}", source: LogSource.System);
        }

        if (ct.IsCancellationRequested)
            return;

        UiDispatcher.Instance.Post(() =>
        {
            if (ct.IsCancellationRequested)
                return;

            if (string.IsNullOrWhiteSpace(markdown))
            {
                host.Child = BuildRetryErrorPanel(
                    ResourceService.GetString("AboutPage_ChangelogDialog_Error"),
                    () =>
                    {
                        if (ct.IsCancellationRequested) return;
                        host.Child = BuildLoadingPanel(ResourceService.GetString("AboutPage_ChangelogDialog_Loading"));
                        _ = LoadAsync(host, isChinese, ct);
                    });
            }
            else
            {
                host.Child = MarkdownRenderService.RenderToControl(markdown, BaseUrl);
            }
        });
    }

    internal static Control BuildRetryErrorPanel(string message, Action retryAction)
    {
        var retryBtn = new Button
        {
            Content = LocalizationService.Instance.IsChineseUi ? "重试" : "Retry",
            Classes = { "lpb-btn" },
            HorizontalAlignment = HorizontalAlignment.Center
        };
        retryBtn.Click += (_, _) => retryAction();

        return new StackPanel
        {
            Spacing = 12,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock
                {
                    Text = message,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    TextAlignment = TextAlignment.Center,
                    TextWrapping = TextWrapping.Wrap,
                    Classes = { "lpb-body-compact" }
                },
                retryBtn
            }
        };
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
                    Classes = { "lpb-body-compact" },
                    HorizontalAlignment = HorizontalAlignment.Center
                }
            }
        };
    }
}
