using System;
using System.IO;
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

public static class CliManualDialogService
{
    private const string LocalFileEn = "CLI-User-Guide.en.md";
    private const string LocalFileZh = "CLI-User-Guide.zh-CN.md";
    private const string RawUrlEn = "https://raw.githubusercontent.com/LengxiQwQ/live-photo-box/master/docs/CLI-User-Guide.en.md";
    private const string RawUrlZh = "https://raw.githubusercontent.com/LengxiQwQ/live-photo-box/master/docs/CLI-User-Guide.zh-CN.md";
    private const string BlobUrlEn = "https://github.com/LengxiQwQ/live-photo-box/blob/master/docs/CLI-User-Guide.en.md";
    private const string BlobUrlZh = "https://github.com/LengxiQwQ/live-photo-box/blob/master/docs/CLI-User-Guide.zh-CN.md";
    private const string BaseUrl = "https://github.com/LengxiQwQ/live-photo-box/blob/master/docs/";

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
        client.DefaultRequestHeaders.UserAgent.ParseAdd("LivePhotoBox-CliManual/1.0");
        return client;
    }

    public static async Task ShowAsync()
    {
        bool isChinese = LocalizationService.Instance.IsChineseUi;
        string? localPath = TryGetLocalPath(isChinese);

        var contentHost = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Height = 440,
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 8),
            Child = ChangelogDialogService.BuildLoadingPanel(ResourceService.GetString("AboutPage_CliManualDialog_Loading"))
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
            Classes = { "lpb-section-title" },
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
                _ = FilePickerService.Instance.OpenFileAsync(localPath);
            else
                _ = FilePickerService.Instance.OpenUriAsync(isChinese ? BlobUrlZh : BlobUrlEn);
        };
        Grid.SetColumn(openExternalBtn, 1);
        headerGrid.Children.Add(openExternalBtn);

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

        _ = LoadAndRenderAsync(contentHost, localPath, isChinese, cts.Token);
        await DialogService.Instance.ShowCustomAsync(dialog);
        cts.Cancel();
    }

    private static async Task LoadAndRenderAsync(Border host, string? localPath, bool isChinese, CancellationToken ct)
    {
        string? markdown = null;
        try
        {
            if (localPath != null)
            {
                try
                {
                    markdown = await File.ReadAllTextAsync(localPath, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    LogService.Warn($"Failed to read local CLI manual: {ex.Message}", source: LogSource.System);
                }
            }

            if (string.IsNullOrWhiteSpace(markdown))
            {
                string url = isChinese ? RawUrlZh : RawUrlEn;
                markdown = await HttpClient.GetStringAsync(url, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            LogService.Warn($"Failed to fetch CLI manual: {ex.Message}", source: LogSource.System);
        }

        if (ct.IsCancellationRequested)
            return;

        UiDispatcher.Instance.Post(() =>
        {
            if (ct.IsCancellationRequested)
                return;

            if (string.IsNullOrWhiteSpace(markdown))
            {
                host.Child = ChangelogDialogService.BuildRetryErrorPanel(
                    ResourceService.GetString("AboutPage_CliManualDialog_Error"),
                    () =>
                    {
                        if (ct.IsCancellationRequested) return;
                        host.Child = ChangelogDialogService.BuildLoadingPanel(ResourceService.GetString("AboutPage_CliManualDialog_Loading"));
                        _ = LoadAndRenderAsync(host, localPath, isChinese, ct);
                    });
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
}
