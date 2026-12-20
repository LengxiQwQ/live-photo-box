using System;
using System.IO;
using System.Net.Http;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LivePhotoBox.Services;
using LivePhotoBox.Models;

namespace LivePhotoBox.ViewModels;

public sealed partial class AboutViewModel : ObservableObject
{
    private const int AvatarSize = 256;
    private static readonly string AvatarUrl = $"https://weavatar.com/avatar/20ac1fc492bcd37c6f1e6435250a00a490403efd468f632c11fcbe87c1c3287b?s={AvatarSize}";
    private static string AvatarCacheKey => $"{AppInfo.DisplayVersion}|{AvatarUrl}";

    public string AppVersion => AppInfo.DisplayVersion == "0.0.0"
        ? ResourceService.GetString("AboutPage_VersionUnknown")
        : AppInfo.AboutVersion;

    public string VersionLine => $"{ResourceService.GetString("AboutPage_VersionLabel.Text").TrimEnd()} {AppVersion} · {AppDistribution}";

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
        LocalizationService.Instance.LanguageChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(AppVersion));
            OnPropertyChanged(nameof(AppDistribution));
            OnPropertyChanged(nameof(VersionLine));
        };

        _ = LoadAvatarAsync();
    }

    [RelayCommand]
    private void OpenLink(string? url)
    {
        if (!string.IsNullOrWhiteSpace(url))
            _ = FilePickerService.Instance.OpenUriAsync(url);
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
        FilePickerService.Instance.OpenFolderInExplorer(AppContext.BaseDirectory);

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

            // WeAvatar 可返回 WebP 等格式，由解码器按文件内容识别。
            string avatarPath = Path.Combine(cacheDir, "weavatar.image");
            string versionPath = Path.Combine(cacheDir, "weavatar.version");

            string? cachedVersion = File.Exists(versionPath)
                ? await File.ReadAllTextAsync(versionPath).ConfigureAwait(false)
                : null;

            if (cachedVersion != AvatarCacheKey || !File.Exists(avatarPath))
                await DownloadAvatarAsync(avatarPath, versionPath).ConfigureAwait(false);

            if (AvatarBitmap == null && File.Exists(avatarPath))
            {
                await UiDispatcher.Instance.InvokeAsync(() =>
                {
                    try
                    {
                        using FileStream fs = File.OpenRead(avatarPath);
                        AvatarBitmap = Bitmap.DecodeToWidth(fs, AvatarSize);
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

    private async Task DownloadAvatarAsync(string avatarPath, string versionPath)
    {
        string tempPath = avatarPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("LivePhotoBox");
            byte[] bytes = await http.GetByteArrayAsync(AvatarUrl).ConfigureAwait(false);
            await UiDispatcher.Instance.InvokeAsync(() =>
            {
                using var stream = new MemoryStream(bytes);
                AvatarBitmap = Bitmap.DecodeToWidth(stream, AvatarSize);
            });
            await File.WriteAllBytesAsync(tempPath, bytes).ConfigureAwait(false);
            File.Move(tempPath, avatarPath, overwrite: true);
            await File.WriteAllTextAsync(versionPath, AvatarCacheKey).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            TryDelete(tempPath);
            LogService.Debug($"Avatar refresh skipped: {ex.Message}", LogSource.UI);
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
