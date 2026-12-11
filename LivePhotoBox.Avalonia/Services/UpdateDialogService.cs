using System;
using System.Diagnostics;
using System.IO;
using Avalonia.Controls.ApplicationLifetimes;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using FluentAvalonia.UI.Controls;
using LivePhotoBox.Avalonia.Models;
using LivePhotoBox.Avalonia.Views;
using LivePhotoBox.Services;

namespace LivePhotoBox.Avalonia.Services;

public static class UpdateDialogService
{
    internal static async Task CheckAtStartupAsync()
    {
        if (!UpdateService.ShouldCheckForUpdate()) return;
        var fetch = await UpdateService.FetchLatestReleaseResultAsync();
        if (fetch.Release is not { } release) return;
        UpdateService.RecordCheckTime();
        if (!AvaloniaApplicationShutdown.IsShuttingDown &&
            UpdateService.CompareWithLatest(release) == UpdateRelation.UpdateAvailable &&
            !UpdateService.IsVersionSkipped(release.TagName))
            await PerformUpdateCheckAndShowDialogAsync(release);
    }

    public static async Task PerformUpdateCheckAndShowDialogAsync(GitHubReleaseResponse? discovered = null)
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
        string updater = Path.Combine(AppContext.BaseDirectory, "livephotobox-boot.exe");
        bool localUpdater = !isPackaged && File.Exists(updater);

        _ = Task.Run(async () =>
        {
            ReleaseFetchResult fetch = discovered == null
                ? await UpdateService.FetchLatestReleaseResultAsync(manual: true).ConfigureAwait(false)
                : new(discovered, false, null);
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
                bool useStore = isPackaged && !release.Prerelease;
                dialog.PrimaryButtonText = ResourceService.GetString(useStore ? "Update_Btn_StoreUpdate" : localUpdater ? "Update_Btn_DownloadInstall" : "Update_GitHubLink");
                dialog.SecondaryButtonText = ResourceService.GetString("Update_Btn_SkipVersion");
                dialog.DefaultButton = FAContentDialogButton.Primary;

                var stack = new StackPanel { Spacing = 10 };
                string headerKey = useStore ? "Update_NewVersion_Store_Message" :
                    localUpdater ? "Update_NewVersion_Message" : "Update_NewVersion_GitHub_Message";
                string headerMsg = ResourceService.GetString(headerKey)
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
                if (isPackaged && !foundRelease.Prerelease)
                {
                    bool ok = await AvaloniaFilePickerService.Instance.OpenUriAsync(UpdateService.StorePageProtocolUri);
                    if (!ok) await AvaloniaFilePickerService.Instance.OpenUriAsync(UpdateService.StorePageUrl);
                }
                else if (localUpdater)
                {
                    await StartUpdateAsync(updater, foundRelease.TagName);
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

    private static async Task StartUpdateAsync(string updater, string tag)
    {
        var mainWindow = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (mainWindow is MainWindow { CanInstallUpdate: false })
        {
            await AvaloniaDialogService.Instance.ShowInfoAsync(ResourceService.GetString("Update_CheckDialog_Title"),
                ResourceService.GetString("Update_FinishWorkFirst"));
            return;
        }
        try
        {
            var start = new ProcessStartInfo(updater) { UseShellExecute = false, CreateNoWindow = true };
            foreach (string argument in new[] { "update", "--yes", "--release", tag })
                start.ArgumentList.Add(argument);
            using var child = Process.Start(start) ?? throw new InvalidOperationException();
            var progress = new FAContentDialog
            {
                Title = ResourceService.GetString("Update_Downloading_Title"),
                Content = ChangelogDialogService.BuildLoadingPanel(ResourceService.GetString("Update_Downloading_Message"))
            };
            var showing = AvaloniaDialogService.Instance.ShowCustomAsync(progress);
            try { await child.WaitForExitAsync(); }
            finally { progress.Hide(); }
            await showing;
            if (child.ExitCode != 0) throw new InvalidOperationException($"Updater exited with code {child.ExitCode}.");
            mainWindow?.Close();
        }
        catch (Exception error)
        {
            LogService.Warn($"Could not start update {tag}: {error.GetType().Name}.");
            await AvaloniaDialogService.Instance.ShowInfoAsync(ResourceService.GetString("Update_DownloadFailed_Title"),
                ResourceService.GetString("Update_NoAssetAvailable"));
        }
    }

    private static Control BuildCenteredMessage(string message)
    {
        return new TextBlock
        {
            Text = message,
            FontSize = 14,
            FontWeight = FontWeight.Normal,
            TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 32)
        };
    }
}
