using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LivePhotoBox.Models;
using LivePhotoBox.Services;

namespace LivePhotoBox.ViewModels;

public sealed partial class HomeViewModel : ObservableObject
{
    public event EventHandler<string>? RequestNavigateToTag;

    [ObservableProperty]
    private Bitmap? _bannerImage;

    [ObservableProperty] private int _periodIndex;
    [ObservableProperty] private int _exported;
    [ObservableProperty] private int _failed;
    [ObservableProperty] private int _tasks;
    [ObservableProperty] private bool _isEmpty = true;
    [ObservableProperty] private HomeStatBar[] _chart = [];
    [ObservableProperty] private HomeStatRow[] _recent = [];
    private int _refreshGeneration;
    private bool _skipFirstAttachRefresh;

    public HomeViewModel()
    {
        BannerImage = SettingsViewModel.Instance.GetHomeBannerBitmap();
        SettingsViewModel.Instance.BannerImageChanged += (_, bmp) => BannerImage = bmp;
        LocalizationService.Instance.LanguageChanged += (_, _) => Refresh();

        // Pre-populate initial 7-day summary synchronously before first frame so the
        // home page height and scrollbar state are stable on launch (no post-open jump).
        try
        {
            ApplySummary(LocalInsights.GetSummary(7));
            _skipFirstAttachRefresh = true;
        }
        catch
        {
            // Keep default empty state if local insights store is unavailable.
        }
    }

    partial void OnPeriodIndexChanged(int value) => Refresh();

    public void RefreshOnAttached()
    {
        if (_skipFirstAttachRefresh)
        {
            _skipFirstAttachRefresh = false;
            return;
        }
        Refresh();
    }

    public void Refresh() => _ = RefreshAsync();

    private async Task RefreshAsync()
    {
        int generation = ++_refreshGeneration;
        int days = PeriodIndex == 1 ? 30 : 7;
        try
        {
            var summary = await Task.Run(() => LocalInsights.GetSummary(days)).ConfigureAwait(false);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (generation != _refreshGeneration) return;
                ApplySummary(summary);
            });
        }
        catch (Exception ex)
        {
            LogService.Debug($"Home stats refresh skipped: {ex.Message}", LogSource.UI);
        }
    }

    private void ApplySummary(LocalInsights.Summary summary)
    {
        Exported = summary.Days.Sum(day => day.Exported);
        Failed = summary.Days.Sum(day => day.Failed);
        Tasks = summary.Days.Sum(day => day.Tasks);
        IsEmpty = Tasks == 0;
        double peak = Math.Max(1, summary.Days.Max(day => day.Exported));
        Chart = summary.Days.Select(day => new HomeStatBar(day.Date.ToString("M/d"), day.Exported,
            Math.Max(2, day.Exported / peak * 48))).ToArray();
        Recent = summary.Recent.Select(task =>
        {
            string label = task.Operation.ToLowerInvariant() switch
            {
                "merge" => ResourceService.GetString("HomePage_MergeTitle.Text"),
                "split" => ResourceService.GetString("HomePage_SplitTitle.Text"),
                "repair" or "quickrepair" => ResourceService.GetString("HomePage_RepairTitle.Text"),
                "convert" => ResourceService.GetString("HomeStats_Convert"),
                "cover" => ResourceService.GetString("HomeStats_Cover"),
                "editsave" => ResourceService.GetString("HomeStats_EditSave"),
                "exportframe" or "exportframes" => ResourceService.GetString("HomeStats_ExportFrames"),
                "exportvideo" => ResourceService.GetString("HomeStats_ExportVideo"),
                "exportgif" => ResourceService.GetString("EditPage_ExportGif.Text"),
                _ => task.Operation
            };
            var targets = task.Routes.Where(route => route.Target != null)
                .Select(route => route.Source == null ? ProtocolLabel(route.Target) :
                    $"{ProtocolLabel(route.Source)} → {ProtocolLabel(route.Target)}")
                .Distinct().ToArray();
            int pictures = task.Routes.Sum(route => route.Images);
            int videos = task.Routes.Sum(route => route.Videos);
            int errors = task.Routes.Sum(route => route.Failed);
            int livePhotos = task.Routes.Sum(route => route.Exported);
            int cancelled = task.Routes.Sum(route => route.Cancelled);
            string verdict = (pictures != 0 || videos != 0, livePhotos != 0) switch
            {
                (true, true) => ResourceService.Format("HomeStats_MixedResult", livePhotos, pictures, videos, errors),
                (true, false) => ResourceService.Format("HomeStats_LooseResult", pictures, videos, errors),
                _ => ResourceService.Format("HomeStats_Result", livePhotos, errors)
            };
            if (cancelled > 0) verdict += " · " + ResourceService.Format("HomeStats_CancelledResult", cancelled);
            return new HomeStatRow(targets.Length == 0 ? label : $"{label} · {string.Join(", ", targets)}",
                task.Completed.LocalDateTime.ToString("g"), verdict);
        }).ToArray();
    }

    private static string? ProtocolLabel(string? value) => value switch
    {
        "AppleLivePhoto" => "Apple",
        "OppoLivePhoto" => "OPPO",
        "SamsungMotionPhoto" or "SamsungMotionPhotoHeic" or "SamsungMotionPhotoJpeg" => "Samsung",
        "HuaweiMovingPhoto" => "HUAWEI",
        "HonorMovingPhoto" => "HONOR",
        "VivoLivePhoto" => "vivo",
        "VivoLegacyDualFile" => LocalizationService.Instance.IsChineseUi ? "vivo（双文件）" : "vivo (2 files)",
        "GoogleMicroVideoV1" => "Google v1",
        "GoogleMotionPhotoV2" => "Google v2",
        _ => value
    };

    [RelayCommand]
    private void NavigateTo(string tag)
    {
        if (!string.IsNullOrWhiteSpace(tag))
            RequestNavigateToTag?.Invoke(this, tag);
    }
}

public sealed record HomeStatBar(string Date, int Count, double Height);
public sealed record HomeStatRow(string Operation, string Timestamp, string Outcome);
