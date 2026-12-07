using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using FluentAvalonia.UI.Controls;
using LivePhotoBox.Avalonia.Models;
using LivePhotoBox.Services;

namespace LivePhotoBox.Avalonia.Services;

public static class UpdateDialogService
{
    public static async Task PerformUpdateCheckAndShowDialogAsync()
    {
        var contentHost = new Border
        {
            MinWidth = 560,
            MaxWidth = 740,
            MinHeight = 180,
            MaxHeight = 460,
            Child = ChangelogDialogService.BuildLoadingPanel(ResourceService.GetString("Update_CheckLoading"))
        };

        var headerGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(0, 0, 0, 8)
        };
        headerGrid.Children.Add(new TextBlock
        {
            Text = ResourceService.GetString("Update_CheckDialog_Title"),
            FontSize = 17,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        });
        var releasesBtn = new Button
        {
            Content = ResourceService.GetString("Update_GitHubLink"),
            Classes = { "lpb-btn-text", "accent" },
            VerticalAlignment = VerticalAlignment.Center
        };
        releasesBtn.Click += (_, _) => _ = AvaloniaFilePickerService.Instance.OpenUriAsync(UpdateService.ReleasesUrl);
        Grid.SetColumn(releasesBtn, 1);
        headerGrid.Children.Add(releasesBtn);

        var root = new StackPanel { Spacing = 8 };
        root.Children.Add(headerGrid);
        root.Children.Add(contentHost);

        var dialog = new FAContentDialog
        {
            Content = root,
            CloseButtonText = ResourceService.GetString("Msg_GotIt"),
            DefaultButton = FAContentDialogButton.Close
        };

        GitHubReleaseResponse? foundRelease = null;
        bool isPackaged = UpdateService.IsPackagedMode;

        _ = Task.Run(async () =>
        {
            ReleaseFetchResult fetch = await UpdateService.FetchLatestReleaseResultAsync().ConfigureAwait(false);
            GitHubReleaseResponse? release = fetch.Release;
            if (release == null)
            {
                string key = fetch.IsNetworkError ? "Update_NetworkError_Message" : "Update_CheckFailed_Message";
                AvaloniaUiDispatcher.Instance.Post(() => contentHost.Child = BuildCenteredMessage(ResourceService.GetString(key)));
                return;
            }

            UpdateRelation relation = UpdateService.CompareWithLatest(release);
            if (relation != UpdateRelation.UpdateAvailable)
            {
                string msg = relation == UpdateRelation.Ahead
                    ? ResourceService.Format("Update_AheadVersion_Message", AppInfo.DisplayVersion, release.TagName.TrimStart('v', 'V'))
                    : ResourceService.Format("Update_NoNewVersion_Message", AppInfo.DisplayVersion);
                AvaloniaUiDispatcher.Instance.Post(() => contentHost.Child = BuildCenteredMessage(msg));
                return;
            }

            UpdateService.ClearSkippedVersion();
            foundRelease = release;
            string latest = release.TagName.TrimStart('v', 'V');
            string baseUrl = $"https://github.com/LengxiQwQ/live-photo-box/blob/v{latest}/";

            AvaloniaUiDispatcher.Instance.Post(() =>
            {
                dialog.PrimaryButtonText = ResourceService.GetString(isPackaged ? "Update_Btn_StoreUpdate" : "Update_GitHubLink");
                dialog.SecondaryButtonText = ResourceService.GetString("Update_Btn_SkipVersion");
                dialog.DefaultButton = FAContentDialogButton.Primary;

                var stack = new StackPanel { Spacing = 10 };
                string headerMsg = ResourceService.GetString(isPackaged ? "Update_NewVersion_Store_Message" : "Update_NewVersion_Message")
                    .Replace("{0}", latest, StringComparison.Ordinal)
                    .Replace("{1}", AppInfo.DisplayVersion, StringComparison.Ordinal);
                stack.Children.Add(new TextBlock
                {
                    Text = headerMsg,
                    FontSize = 13,
                    TextWrapping = TextWrapping.Wrap
                });

                if (!string.IsNullOrWhiteSpace(release.Body))
                {
                    var mdHost = new Border
                    {
                        Height = 360,
                        CornerRadius = new CornerRadius(6),
                        BorderThickness = new Thickness(1),
                        Padding = new Thickness(12, 8),
                        Child = MarkdownRenderService.RenderToControl(release.Body, baseUrl)
                    };
                    mdHost.Bind(Border.BackgroundProperty, mdHost.GetResourceObservable("LpbSurfaceSubtleBrush"));
                    mdHost.Bind(Border.BorderBrushProperty, mdHost.GetResourceObservable("LpbBorderBrush"));
                    stack.Children.Add(mdHost);
                }

                contentHost.Child = stack;
            });
        });

        FAContentDialogResult result = await AvaloniaDialogService.Instance.ShowCustomAsync(dialog);
        if (foundRelease != null)
        {
            if (result == FAContentDialogResult.Primary)
            {
                if (isPackaged)
                {
                    bool ok = await AvaloniaFilePickerService.Instance.OpenUriAsync(UpdateService.StorePageProtocolUri);
                    if (!ok) await AvaloniaFilePickerService.Instance.OpenUriAsync(UpdateService.StorePageUrl);
                }
                else
                {
                    await AvaloniaFilePickerService.Instance.OpenUriAsync(
                        string.IsNullOrWhiteSpace(foundRelease.HtmlUrl) ? UpdateService.ReleasesUrl : foundRelease.HtmlUrl);
                }
            }
            else if (result == FAContentDialogResult.Secondary)
            {
                UpdateService.SkipVersion(foundRelease.TagName);
            }
        }
    }

    private static Control BuildCenteredMessage(string message)
    {
        return new TextBlock
        {
            Text = message,
            FontSize = 14,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 32)
        };
    }
}
