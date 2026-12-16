using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;
using FluentAvalonia.UI.Controls;
using LivePhotoBox.Models;
using LivePhotoBox.Views;

namespace LivePhotoBox.Services;

public static class UpdateDialogService
{
    internal static async Task CheckAtStartupAsync()
    {
        if (!UpdateService.ShouldCheckForUpdate()) return;
        var fetch = await UpdateService.FetchLatestReleaseResultAsync();
        if (fetch.Release is not { } release) return;
        UpdateService.RecordCheckTime();
        if (!ApplicationShutdown.IsShuttingDown &&
            UpdateService.CompareWithLatest(release) == UpdateRelation.UpdateAvailable &&
            !UpdateService.IsVersionSkipped(release.TagName))
            await PerformUpdateCheckAndShowDialogAsync(release);
    }

    public static async Task PerformUpdateCheckAndShowDialogAsync(GitHubReleaseResponse? discovered = null)
    {
        bool isPackaged = UpdateService.IsPackagedMode;
        string updater = Path.Combine(AppContext.BaseDirectory, "livephotobox-boot.exe");
        bool localUpdater = !isPackaged && File.Exists(updater);

        GitHubReleaseResponse? foundRelease = null;
        if (discovered != null)
        {
            if (UpdateService.CompareWithLatest(discovered) != UpdateRelation.UpdateAvailable)
            {
                string msg = UpdateService.CompareWithLatest(discovered) == UpdateRelation.Ahead
                    ? ResourceService.Format("Update_AheadVersion_Message", AppInfo.DisplayVersion, discovered.TagName.TrimStart('v', 'V'))
                    : ResourceService.Format("Update_NoNewVersion_Message", AppInfo.DisplayVersion);
                await ShowSingleCloseDialogAsync(BuildCenteredMessage(msg));
                return;
            }

            UpdateService.ClearSkippedVersion();
            foundRelease = discovered;
        }
        else
        {
            var contentHost = new Border
            {
                MinWidth = 560,
                MaxWidth = 740,
                MinHeight = 180,
                MaxHeight = 460,
                Child = ChangelogDialogService.BuildLoadingPanel(ResourceService.GetString("Update_CheckLoading"))
            };

            var loadingDialog = new FAContentDialog
            {
                Content = BuildDialogRoot(contentHost),
                CloseButtonText = ResourceService.GetString("Msg_GotIt"),
                DefaultButton = FAContentDialogButton.Close
            };

            using var cts = new CancellationTokenSource();
            loadingDialog.Closed += (_, _) =>
            {
                if (foundRelease == null)
                    cts.Cancel();
            };

            _ = Task.Run(async () =>
            {
                ReleaseFetchResult fetch = await UpdateService.FetchLatestReleaseResultAsync(ct: cts.Token, manual: true).ConfigureAwait(false);
                if (cts.IsCancellationRequested)
                    return;

                GitHubReleaseResponse? release = fetch.Release;
                if (release == null)
                {
                    string key = fetch.IsNetworkError ? "Update_NetworkError_Message" : "Update_CheckFailed_Message";
                    UiDispatcher.Instance.Post(() =>
                    {
                        if (!cts.IsCancellationRequested)
                            contentHost.Child = BuildCenteredMessage(ResourceService.GetString(key));
                    });
                    return;
                }

                UpdateRelation relation = UpdateService.CompareWithLatest(release);
                if (relation != UpdateRelation.UpdateAvailable)
                {
                    string msg = relation == UpdateRelation.Ahead
                        ? ResourceService.Format("Update_AheadVersion_Message", AppInfo.DisplayVersion, release.TagName.TrimStart('v', 'V'))
                        : ResourceService.Format("Update_NoNewVersion_Message", AppInfo.DisplayVersion);
                    UiDispatcher.Instance.Post(() =>
                    {
                        if (!cts.IsCancellationRequested)
                            contentHost.Child = BuildCenteredMessage(msg);
                    });
                    return;
                }

                UpdateService.ClearSkippedVersion();
                UiDispatcher.Instance.Post(() =>
                {
                    if (cts.IsCancellationRequested)
                        return;
                    // FAContentDialog only evaluates Primary/Secondary button visibility on initial load,
                    // so transition cleanly to a fresh dialog with all action buttons configured upfront.
                    foundRelease = release;
                    loadingDialog.Hide();
                });
            });

            await DialogService.Instance.ShowCustomAsync(loadingDialog);
            if (foundRelease == null)
                return;
        }

        FAContentDialog updateDialog = BuildAvailableUpdateDialog(foundRelease, isPackaged, localUpdater);
        FAContentDialogResult result = await DialogService.Instance.ShowCustomAsync(updateDialog);
        if (result == FAContentDialogResult.Primary)
        {
            if (isPackaged && !foundRelease.Prerelease)
            {
                bool ok = await FilePickerService.Instance.OpenUriAsync(UpdateService.StorePageProtocolUri);
                if (!ok) await FilePickerService.Instance.OpenUriAsync(UpdateService.StorePageUrl);
            }
            else if (localUpdater)
            {
                await StartUpdateAsync(updater, foundRelease.TagName);
            }
            else
            {
                await FilePickerService.Instance.OpenUriAsync(
                    string.IsNullOrWhiteSpace(foundRelease.HtmlUrl) ? UpdateService.ReleasesUrl : foundRelease.HtmlUrl);
            }
        }
        else if (result == FAContentDialogResult.Secondary)
        {
            UpdateService.SkipVersion(foundRelease.TagName);
        }
    }

    private static StackPanel BuildDialogRoot(Control contentHost)
    {
        var headerGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(0, 0, 0, 8)
        };
        headerGrid.Children.Add(new TextBlock
        {
            Text = ResourceService.GetString("Update_CheckDialog_Title"),
            Classes = { "lpb-section-title" },
            VerticalAlignment = VerticalAlignment.Center
        });
        var releasesBtn = new Button
        {
            Content = ResourceService.GetString("Update_GitHubLink"),
            Classes = { "lpb-btn-text", "accent" },
            VerticalAlignment = VerticalAlignment.Center
        };
        releasesBtn.Click += (_, _) => _ = FilePickerService.Instance.OpenUriAsync(UpdateService.ReleasesUrl);
        Grid.SetColumn(releasesBtn, 1);
        headerGrid.Children.Add(releasesBtn);

        var root = new StackPanel { Spacing = 8 };
        root.Children.Add(headerGrid);
        root.Children.Add(contentHost);
        return root;
    }

    private static Task ShowSingleCloseDialogAsync(Control body)
    {
        var contentHost = new Border
        {
            MinWidth = 560,
            MaxWidth = 740,
            MinHeight = 180,
            MaxHeight = 460,
            Child = body
        };
        var dialog = new FAContentDialog
        {
            Content = BuildDialogRoot(contentHost),
            CloseButtonText = ResourceService.GetString("Msg_GotIt"),
            DefaultButton = FAContentDialogButton.Close
        };
        return DialogService.Instance.ShowCustomAsync(dialog);
    }

    private static FAContentDialog BuildAvailableUpdateDialog(GitHubReleaseResponse release, bool isPackaged, bool localUpdater)
    {
        string latest = release.TagName.TrimStart('v', 'V');
        string baseUrl = $"https://github.com/LengxiQwQ/live-photo-box/blob/v{latest}/";
        bool useStore = isPackaged && !release.Prerelease;

        var stack = new StackPanel { Spacing = 10 };
        string headerKey = useStore ? "Update_NewVersion_Store_Message" :
            localUpdater ? "Update_NewVersion_Message" : "Update_NewVersion_GitHub_Message";
        string headerMsg = ResourceService.GetString(headerKey)
            .Replace("{0}", latest, StringComparison.Ordinal)
            .Replace("{1}", AppInfo.DisplayVersion, StringComparison.Ordinal);
        stack.Children.Add(new TextBlock
        {
            Text = headerMsg,
            Classes = { "lpb-body-compact" },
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

        var contentHost = new Border
        {
            MinWidth = 560,
            MaxWidth = 740,
            MinHeight = 180,
            MaxHeight = 460,
            Child = stack
        };

        return new FAContentDialog
        {
            Content = BuildDialogRoot(contentHost),
            PrimaryButtonText = ResourceService.GetString(useStore ? "Update_Btn_StoreUpdate" : localUpdater ? "Update_Btn_DownloadInstall" : "Update_GitHubLink"),
            SecondaryButtonText = ResourceService.GetString("Update_Btn_SkipVersion"),
            CloseButtonText = ResourceService.GetString("Msg_GotIt"),
            DefaultButton = FAContentDialogButton.Primary
        };
    }

    private static async Task StartUpdateAsync(string updater, string tag)
    {
        var mainWindow = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (mainWindow is MainWindow { CanInstallUpdate: false })
        {
            await DialogService.Instance.ShowInfoAsync(ResourceService.GetString("Update_CheckDialog_Title"),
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
            var showing = DialogService.Instance.ShowCustomAsync(progress);
            try { await child.WaitForExitAsync(); }
            finally { progress.Hide(); }
            await showing;
            if (child.ExitCode != 0) throw new InvalidOperationException($"Updater exited with code {child.ExitCode}.");
            mainWindow?.Close();
        }
        catch (Exception error)
        {
            LogService.Warn($"Could not start update {tag}: {error.GetType().Name}.");
            await DialogService.Instance.ShowInfoAsync(ResourceService.GetString("Update_DownloadFailed_Title"),
                ResourceService.GetString("Update_NoAssetAvailable"));
        }
    }

    private static Control BuildCenteredMessage(string message)
    {
        return new TextBlock
        {
            Text = message,
            Classes = { "lpb-body" },
            TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 32)
        };
    }
}
