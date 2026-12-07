using System;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LivePhotoBox.Avalonia.Services;
using LivePhotoBox.Models;
using LivePhotoBox.Services;

namespace LivePhotoBox.Avalonia.ViewModels;

public sealed partial class AboutViewModel : ObservableObject
{
    public string AppVersion => AppInfo.DisplayVersion == "0.0.0"
        ? ResourceService.GetString("AboutPage_VersionUnknown")
        : AppInfo.DisplayVersionWithRevision;

    public string AppDistribution => InstallChannelDetector.GetDistributionDisplayText();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoAvatar))]
    private Bitmap? _avatarBitmap;

    public bool HasNoAvatar => AvatarBitmap == null;

    [ObservableProperty]
    private bool _isCheckingUpdate;

    [ObservableProperty]
    private bool _showCopiedFeedback;

    public AboutViewModel()
    {
        AvaloniaLocalizationService.Instance.LanguageChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(AppVersion));
            OnPropertyChanged(nameof(AppDistribution));
        };

        _ = LoadAvatarAsync();
    }

    [RelayCommand]
    private void OpenLink(string? url)
    {
        if (!string.IsNullOrWhiteSpace(url))
            _ = AvaloniaFilePickerService.Instance.OpenUriAsync(url);
    }

    [RelayCommand]
    private async Task ShowChangelogAsync() => await ChangelogDialogService.ShowAsync();

    [RelayCommand]
    private async Task ShowCliManualAsync() => await CliManualDialogService.ShowAsync();

    [RelayCommand]
    private async Task CheckUpdateAsync()
    {
        if (IsCheckingUpdate) return;
        IsCheckingUpdate = true;
        try
        {
            await UpdateDialogService.PerformUpdateCheckAndShowDialogAsync();
        }
        finally
        {
            IsCheckingUpdate = false;
        }
    }

    [RelayCommand]
    private void OpenInstallFolder() =>
        AvaloniaFilePickerService.Instance.OpenFolderInExplorer(AppContext.BaseDirectory);

    public async Task NotifyCopiedAsync()
    {
        ShowCopiedFeedback = true;
        await Task.Delay(2000);
        ShowCopiedFeedback = false;
    }

    private async Task LoadAvatarAsync()
    {
        try
        {
            string cacheDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "LivePhotoBox",
                "Cache");
            Directory.CreateDirectory(cacheDir);

            string avatarPath = Path.Combine(cacheDir, "avatar.png");
            string versionPath = Path.Combine(cacheDir, "avatar.version");

            string? cachedVersion = File.Exists(versionPath)
                ? await File.ReadAllTextAsync(versionPath).ConfigureAwait(false)
                : null;

            if (cachedVersion != AppInfo.DisplayVersion || !File.Exists(avatarPath))
                await DownloadAvatarAsync(avatarPath, versionPath).ConfigureAwait(false);

            if (File.Exists(avatarPath) && new FileInfo(avatarPath).Length > 0)
            {
                await AvaloniaUiDispatcher.Instance.InvokeAsync(() =>
                {
                    try
                    {
                        using FileStream fs = File.OpenRead(avatarPath);
                        AvatarBitmap = Bitmap.DecodeToWidth(fs, 160);
                    }
                    catch
                    {
                        TryDelete(avatarPath);
                        TryDelete(versionPath);
                    }
                });
            }
        }
        catch (Exception ex)
        {
            LogService.Debug($"LoadAvatar skipped: {ex.Message}", LogSource.UI);
        }
    }

    private static async Task DownloadAvatarAsync(string avatarPath, string versionPath)
    {
        string tempPath = avatarPath + ".tmp";
        try
        {
            TryDelete(tempPath);
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("LivePhotoBox-Avalonia");
            http.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/vnd.github.v3+json");

            string json = await http.GetStringAsync("https://api.github.com/users/LengxiQwQ").ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            string? avatarUrl = doc.RootElement.GetProperty("avatar_url").GetString();
            if (string.IsNullOrWhiteSpace(avatarUrl)) return;

            byte[] bytes = await http.GetByteArrayAsync(avatarUrl).ConfigureAwait(false);
            await File.WriteAllBytesAsync(tempPath, bytes).ConfigureAwait(false);
            await File.WriteAllTextAsync(versionPath, AppInfo.DisplayVersion).ConfigureAwait(false);
            File.Move(tempPath, avatarPath, overwrite: true);
        }
        catch
        {
            TryDelete(tempPath);
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
