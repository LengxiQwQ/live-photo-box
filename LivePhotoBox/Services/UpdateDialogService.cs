using System;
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
    private const double UpdateDialogMinWidth = 580;
    private const double UpdateDialogMaxWidth = 780;
    private const double CompactDialogMinWidth = 440;
    private const double CompactDialogMaxWidth = 548;
    private static int _dialogActive;

    internal static async Task CheckAtStartupAsync()
    {
        if (!UpdateService.ShouldCheckForUpdate() || Volatile.Read(ref _dialogActive) != 0)
            return;

        ReleaseFetchResult fetch = await UpdateService.FetchLatestReleaseResultAsync();
        if (fetch.Release is not { } release)
            return;

        UpdateService.RecordCheckTime();
        if (!ApplicationShutdown.IsShuttingDown &&
            UpdateService.CompareWithLatest(release) == UpdateRelation.UpdateAvailable &&
            !UpdateService.IsVersionSkipped(release.TagName))
        {
            await PerformUpdateCheckAndShowDialogAsync(release);
        }
    }

    public static async Task PerformUpdateCheckAndShowDialogAsync(GitHubReleaseResponse? discovered = null)
    {
        if (Interlocked.CompareExchange(ref _dialogActive, 1, 0) != 0)
            return;

        try
        {
            bool isPackaged = UpdateService.IsPackagedMode;
            GitHubReleaseResponse? foundRelease = null;

            if (discovered != null)
            {
                UpdateRelation relation = UpdateService.CompareWithLatest(discovered);
                if (relation != UpdateRelation.UpdateAvailable)
                {
                    string msg = relation == UpdateRelation.Ahead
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
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    MinHeight = 180,
                    MaxHeight = 460,
                    Child = ChangelogDialogService.BuildLoadingPanel(ResourceService.GetString("Update_CheckLoading"))
                };

                var loadingDialog = CreateStyledDialog(UpdateDialogMinWidth, UpdateDialogMaxWidth);
                loadingDialog.Content = BuildDialogRoot(contentHost);
                loadingDialog.CloseButtonText = ResourceService.GetString("Msg_GotIt");
                loadingDialog.DefaultButton = FAContentDialogButton.Close;

                using var cts = new CancellationTokenSource();
                bool started = false;
                Task? checkTask = null;

                loadingDialog.Opened += (_, _) =>
                {
                    if (started)
                        return;
                    started = true;

                    checkTask = Task.Run(async () =>
                    {
                        ReleaseFetchResult fetch = await UpdateService.FetchLatestReleaseResultAsync(ct: cts.Token, manual: true).ConfigureAwait(false);
                        if (cts.IsCancellationRequested)
                            return;

                        GitHubReleaseResponse? release = fetch.Release;
                        if (release == null)
                        {
                            string message;
                            if (fetch.HttpStatusCode is 403 or 429)
                            {
                                message = LocalizationService.Instance.IsChineseUi
                                    ? "GitHub API 访问次数已达上限，请稍后再试，或在「设置 → 调试工具」中配置 GitHub Token。"
                                    : "GitHub API rate limit exceeded. Please try again later or configure a GitHub Token in Settings → Debug Tools.";
                            }
                            else
                            {
                                string key = fetch.IsNetworkError ? "Update_NetworkError_Message" : "Update_CheckFailed_Message";
                                message = ResourceService.GetString(key);
                            }
                            UiDispatcher.Instance.Post(() =>
                            {
                                if (!cts.IsCancellationRequested)
                                    contentHost.Child = BuildCenteredMessage(message);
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
                };

                loadingDialog.Closed += (_, _) =>
                {
                    if (foundRelease == null)
                        cts.Cancel();
                };

                await DialogService.Instance.ShowCustomAsync(loadingDialog);
                if (checkTask != null)
                {
                    try { await checkTask; }
                    catch { /* Handled inside task. */ }
                }

                if (foundRelease == null)
                    return;
            }

            bool isScoop = InstallChannelDetector.GetChannel() == GuiInstallChannel.Scoop;
            FAContentDialog updateDialog = BuildAvailableUpdateDialog(foundRelease, isPackaged, isScoop);
            InsightsUpload.QueueUpdateEvent("prompted", targetVersion: foundRelease.TagName);
            FAContentDialogResult result = await DialogService.Instance.ShowCustomAsync(updateDialog);
            if (result == FAContentDialogResult.Primary)
            {
                UpdateService.ClearSkippedVersion();
                if (isPackaged && !foundRelease.Prerelease)
                {
                    bool ok = await FilePickerService.Instance.OpenUriAsync(UpdateService.StorePageProtocolUri);
                    if (!ok) await FilePickerService.Instance.OpenUriAsync(UpdateService.StorePageUrl);
                }
                else if (isPackaged || isScoop)
                {
                    await FilePickerService.Instance.OpenUriAsync(
                        string.IsNullOrWhiteSpace(foundRelease.HtmlUrl) ? UpdateService.ReleasesUrl : foundRelease.HtmlUrl);
                }
                else
                {
                    await DownloadAndInstallUpdateAsync(foundRelease);
                }
            }
            else if (result == FAContentDialogResult.Secondary)
            {
                InsightsUpload.QueueUpdateEvent("skipped", targetVersion: foundRelease.TagName);
                UpdateService.SkipVersion(foundRelease.TagName);
            }
        }
        finally
        {
            Interlocked.Exchange(ref _dialogActive, 0);
        }
    }

    private static FAContentDialog CreateStyledDialog(double minWidth, double maxWidth)
    {
        var dialog = new FAContentDialog();
        dialog.Resources["ContentDialogMinWidth"] = minWidth;
        dialog.Resources["ContentDialogMaxWidth"] = maxWidth;
        return dialog;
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

        var root = new StackPanel
        {
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        root.Children.Add(headerGrid);
        root.Children.Add(contentHost);
        return root;
    }

    private static Task ShowSingleCloseDialogAsync(Control body)
    {
        var contentHost = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinHeight = 180,
            MaxHeight = 460,
            Child = body
        };
        var dialog = CreateStyledDialog(UpdateDialogMinWidth, UpdateDialogMaxWidth);
        dialog.Content = BuildDialogRoot(contentHost);
        dialog.CloseButtonText = ResourceService.GetString("Msg_GotIt");
        dialog.DefaultButton = FAContentDialogButton.Close;
        return DialogService.Instance.ShowCustomAsync(dialog);
    }

    private static FAContentDialog BuildAvailableUpdateDialog(GitHubReleaseResponse release, bool isPackaged, bool isScoop)
    {
        string latest = release.TagName.TrimStart('v', 'V');
        string baseUrl = $"https://github.com/LengxiQwQ/live-photo-box/blob/v{latest}/";
        bool useStore = isPackaged && !release.Prerelease;
        bool useGitHubBrowser = (isPackaged && release.Prerelease) || isScoop;

        var stack = new StackPanel
        {
            Spacing = 10,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        string headerKey = useStore ? "Update_NewVersion_Store_Message" :
            useGitHubBrowser ? "Update_NewVersion_GitHub_Message" : "Update_NewVersion_Message";
        string headerMsg = ResourceService.Format(headerKey, latest, AppInfo.DisplayVersion);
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
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Height = 360,
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(12, 8),
                ClipToBounds = true,
                Child = MarkdownRenderService.RenderToControl(release.Body, baseUrl)
            };
            mdHost.Bind(Border.BackgroundProperty, mdHost.GetResourceObservable("LpbSurfaceSubtleBrush"));
            mdHost.Bind(Border.BorderBrushProperty, mdHost.GetResourceObservable("LpbBorderBrush"));
            stack.Children.Add(mdHost);
        }

        var dialog = CreateStyledDialog(UpdateDialogMinWidth, UpdateDialogMaxWidth);
        dialog.Content = BuildDialogRoot(stack);
        dialog.PrimaryButtonText = ResourceService.GetString(
            useStore ? "Update_Btn_StoreUpdate" : useGitHubBrowser ? "Update_GitHubLink" : "Update_Btn_DownloadInstall");
        dialog.SecondaryButtonText = ResourceService.GetString("Update_Btn_SkipVersion");
        dialog.CloseButtonText = ResourceService.GetString("Msg_GotIt");
        dialog.DefaultButton = FAContentDialogButton.Primary;
        return dialog;
    }

    private static async Task DownloadAndInstallUpdateAsync(GitHubReleaseResponse release)
    {
        var mainWindow = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (mainWindow is MainWindow { CanInstallUpdate: false })
        {
            await DialogService.Instance.ShowInfoAsync(
                ResourceService.GetString("Update_CheckDialog_Title"),
                ResourceService.GetString("Update_FinishWorkFirst"));
            return;
        }

        long assetSizeBytes = UpdateService.GetAssetSize(release);
        double totalMb = assetSizeBytes / 1024.0 / 1024.0;

        var statusText = new TextBlock
        {
            Text = ResourceService.GetString("Update_Downloading_Message"),
            Classes = { "lpb-body-compact" },
            TextWrapping = TextWrapping.Wrap
        };

        var progressBar = new ProgressBar
        {
            Minimum = 0,
            Maximum = 100,
            Value = 0,
            IsIndeterminate = assetSizeBytes <= 0,
            Height = 6,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        var progressText = new TextBlock
        {
            Text = totalMb > 0 ? $"0.0 / {totalMb:F1} MB" : "0%",
            Classes = { "lpb-body-compact", "lpb-tabular", "lpb-text-secondary" },
            HorizontalAlignment = HorizontalAlignment.Center
        };

        var downloadContent = new StackPanel
        {
            Spacing = 10,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Children = { statusText, progressBar, progressText }
        };

        var downloadDialog = CreateStyledDialog(CompactDialogMinWidth, CompactDialogMaxWidth);
        downloadDialog.Title = ResourceService.GetString("Update_Downloading_Title");
        downloadDialog.Content = downloadContent;
        downloadDialog.SecondaryButtonText = ResourceService.GetString("Msg_Cancel");
        downloadDialog.DefaultButton = FAContentDialogButton.Secondary;

        using var userCts = new CancellationTokenSource();
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(userCts.Token, timeoutCts.Token);

        int lastPercent = -1;
        long lastUiTickMs = 0;
        long knownTotalBytes = assetSizeBytes;

        var progress = new Progress<UpdateDownloadProgress>(p =>
        {
            if (userCts.IsCancellationRequested)
                return;

            long nowMs = Environment.TickCount64;
            if (nowMs - lastUiTickMs < 40)
                return;
            lastUiTickMs = nowMs;

            long effectiveTotal = p.TotalBytes > 0 ? p.TotalBytes : assetSizeBytes;
            if (effectiveTotal > 0)
                knownTotalBytes = effectiveTotal;

            int percent = (int)Math.Round(p.Percent);
            if (effectiveTotal > 0)
            {
                if (progressBar.IsIndeterminate)
                    progressBar.IsIndeterminate = false;
                if (percent != lastPercent)
                {
                    lastPercent = percent;
                    progressBar.Value = p.Percent;
                }
                double recMb = p.BytesReceived / 1024.0 / 1024.0;
                double totMb = effectiveTotal / 1024.0 / 1024.0;
                progressText.Text = $"{recMb:F1} / {totMb:F1} MB ({percent}%)";
            }
            else
            {
                progressBar.IsIndeterminate = true;
                double recMb = p.BytesReceived / 1024.0 / 1024.0;
                progressText.Text = $"{recMb:F1} MB";
            }
        });

        string? downloadedPath = null;
        Exception? downloadError = null;
        bool userCancelled = false;
        bool programmaticClose = false;
        bool started = false;
        Task? downloadTask = null;

        downloadDialog.Opened += (_, _) =>
        {
            if (started)
                return;
            started = true;
            InsightsUpload.QueueUpdateEvent("download_started", targetVersion: release.TagName);

            downloadTask = Task.Run(async () =>
            {
                try
                {
                    downloadedPath = await UpdateService.DownloadAssetAsync(release, progress, linkedCts.Token, userCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (userCts.IsCancellationRequested)
                {
                    // Cancelled by user.
                }
                catch (OperationCanceledException)
                {
                    downloadError = new TimeoutException("Download timed out.");
                }
                catch (Exception ex)
                {
                    downloadError = ex;
                }

                if (userCts.IsCancellationRequested)
                    return;

                if (downloadedPath != null)
                {
                    await UiDispatcher.Instance.InvokeAsync(() =>
                    {
                        if (userCts.IsCancellationRequested)
                            return;
                        progressBar.IsIndeterminate = false;
                        progressBar.Value = 100;
                        long finalBytes = knownTotalBytes > 0 ? knownTotalBytes : new FileInfo(downloadedPath).Length;
                        double finalMb = finalBytes / 1024.0 / 1024.0;
                        progressText.Text = $"{finalMb:F1} / {finalMb:F1} MB (100%)";
                        statusText.Text = ResourceService.GetString("Update_DownloadComplete_Title");
                    }).ConfigureAwait(false);

                    try { await Task.Delay(600, userCts.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return; }
                }

                UiDispatcher.Instance.Post(() =>
                {
                    programmaticClose = true;
                    try { downloadDialog.Hide(); }
                    catch { /* Dialog may already be closed. */ }
                });
            });
        };

        downloadDialog.Closed += (_, _) =>
        {
            if (!programmaticClose)
            {
                userCancelled = true;
                userCts.Cancel();
            }
        };

        await DialogService.Instance.ShowCustomAsync(downloadDialog);
        if (downloadTask != null)
        {
            try { await downloadTask; }
            catch { /* Handled via downloadError / userCancelled. */ }
        }

        if (userCancelled)
        {
            if (downloadedPath != null)
                UpdateService.CleanupUpdateTempFiles(Path.GetDirectoryName(downloadedPath)!);
            LogService.Info("Update UI: User cancelled download.", LogSource.System);
            return;
        }

        if (downloadedPath == null)
        {
            string errorMsg = downloadError?.Message ?? ResourceService.GetString("Update_CheckFailed_Message");
            await DialogService.Instance.ShowInfoAsync(
                ResourceService.GetString("Update_DownloadFailed_Title"),
                ResourceService.Format("Update_DownloadFailed_Message", errorMsg));
            return;
        }

        bool isSetup = UpdateService.IsInnoSetupInstall();
        string restartMsg = ResourceService.GetString(
            isSetup ? "Update_DownloadComplete_Setup_Message" : "Update_DownloadComplete_Portable_Message");

        var restartDialog = CreateStyledDialog(CompactDialogMinWidth, CompactDialogMaxWidth);
        restartDialog.Title = ResourceService.GetString("Update_DownloadComplete_Title");
        restartDialog.Content = new TextBlock
        {
            Text = restartMsg,
            Classes = { "lpb-body" },
            TextWrapping = TextWrapping.Wrap
        };
        restartDialog.PrimaryButtonText = ResourceService.GetString("Update_Btn_RestartNow");
        restartDialog.CloseButtonText = ResourceService.GetString("Update_Btn_UpdateOnClose");
        restartDialog.DefaultButton = FAContentDialogButton.Primary;

        FAContentDialogResult restartResult = await DialogService.Instance.ShowCustomAsync(restartDialog);
        if (restartResult != FAContentDialogResult.Primary)
        {
            InsightsUpload.QueueUpdateEvent("install_deferred", targetVersion: release.TagName);
            LogService.Info("Update UI: User chose 'Update on close'. Preparing in background...", LogSource.System);
            Task<string> prepareTask = Task.Run(() =>
                UpdateService.PrepareInstaller(downloadedPath, isSetup));

            ApplicationShutdown.RegisterPendingExitHook(async restart =>
            {
                string preparedPath = await prepareTask.ConfigureAwait(false);
                UpdateService.ExecutePreparedInstaller(preparedPath, isSetup, restartAfterUpdate: restart);
            }, release.TagName);
            return;
        }

        LogService.Info("Update UI: User chose 'Restart now'.", LogSource.System);
        string prepared;
        try
        {
            prepared = await Task.Run(() =>
                UpdateService.PrepareInstaller(downloadedPath, isSetup));
        }
        catch (Exception ex)
        {
            var fault = LocalInsights.Describe(ex, "Install");
            InsightsUpload.QueueUpdateEvent("install_failed", targetVersion: release.TagName, errorCode: fault.Code, nativeCode: fault.NativeCode);
            LogService.Error($"Update UI: Failed to prepare installer: {ex.Message}", ex, LogSource.System);
            await DialogService.Instance.ShowInfoAsync(
                ResourceService.GetString("Update_DownloadFailed_Title"),
                ResourceService.Format("Update_DownloadFailed_Message", ex.Message));
            return;
        }

        if (mainWindow is not MainWindow window ||
            !window.TryRestartForUpdate(() => UpdateService.ExecutePreparedInstaller(prepared, isSetup, restartAfterUpdate: true), release.TagName))
        {
            if (!ApplicationShutdown.IsShuttingDown)
                await DialogService.Instance.ShowInfoAsync(
                    ResourceService.GetString("Update_CheckDialog_Title"),
                    ResourceService.GetString("Update_FinishWorkFirst"));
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
