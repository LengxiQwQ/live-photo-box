using System;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace LivePhotoBox.Avalonia.ViewModels;

public sealed partial class HomeViewModel : ObservableObject
{
    public event EventHandler<string>? RequestNavigateToTag;

    [ObservableProperty]
    private Bitmap? _bannerImage;

    public HomeViewModel()
    {
        BannerImage = SettingsViewModel.Instance.GetHomeBannerBitmap();
        SettingsViewModel.Instance.BannerImageChanged += (_, bmp) => BannerImage = bmp;
    }

    [RelayCommand]
    private void NavigateTo(string tag)
    {
        if (!string.IsNullOrWhiteSpace(tag))
            RequestNavigateToTag?.Invoke(this, tag);
    }
}
