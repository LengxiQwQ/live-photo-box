using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LivePhotoBox.Avalonia.Models;
using LivePhotoBox.Avalonia.Services;
using LivePhotoBox.Models;
using LivePhotoBox.Services;

namespace LivePhotoBox.Avalonia.ViewModels;

public sealed partial class SettingsViewModel : ObservableObject
{
    public static SettingsViewModel Instance { get; } = new();

    private bool _isInitializing;
    private readonly List<Bitmap?> _preloadedBanners = new();
    private string? _latestLogPath;
    private string? _latestDumpPath;

    public event EventHandler? SettingsRestored;
    public event EventHandler? RequestNavigateToHistory;
    public event EventHandler? RequestRestartApplication;
    public event EventHandler? RequestResetWindowLayout;
    public event EventHandler<Bitmap?>? BannerImageChanged;

    // ── Appearance ────────────────────────────────────────────────

    [ObservableProperty]
    private int _languageIndex;

    partial void OnLanguageIndexChanged(int value)
    {
        if (_isInitializing) return;
        AppSettingsService.SetValue(nameof(LanguageIndex), value);
        AvaloniaLocalizationService.Instance.ApplyLanguageIndex(value);
        LogService.Info($"Language index changed to: {value} ({AvaloniaLocalizationService.Instance.CurrentLanguage})", LogSource.Settings);
    }

    [ObservableProperty]
    private int _elementTheme; // 0 = System, 1 = Light, 2 = Dark

    partial void OnElementThemeChanged(int value)
    {
        if (_isInitializing) return;
        AppSettingsService.SetValue(nameof(ElementTheme), value);
        LogService.Info($"Theme changed to index: {value}", LogSource.Settings);
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAcrylicSelected))]
    private int _backdropIndex; // 0 = Mica, 1 = Acrylic, 2 = None

    public bool IsAcrylicSelected => BackdropIndex == 1;

    partial void OnBackdropIndexChanged(int value)
    {
        if (_isInitializing) return;
        int clamped = Math.Clamp(value, 0, 2);
        AppSettingsService.SetValue(nameof(BackdropIndex), clamped);
        LogService.Info($"Backdrop changed to index: {clamped}", LogSource.Settings);
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AcrylicTintOpacityText))]
    private double _acrylicTintOpacity = 0.2;

    public string AcrylicTintOpacityText => $"{AcrylicTintOpacity * 100:F0}%";

    partial void OnAcrylicTintOpacityChanged(double value)
    {
        if (_isInitializing) return;
        AppSettingsService.SetValue(nameof(AcrylicTintOpacity), value);
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WindowOpacityText))]
    private double _windowOpacity = 1.0;

    public string WindowOpacityText => $"{WindowOpacity * 100:F0}%";

    partial void OnWindowOpacityChanged(double value)
    {
        if (_isInitializing) return;
        AppSettingsService.SetValue(nameof(WindowOpacity), value);
    }

    [ObservableProperty]
    private bool _isRememberWindowLayout = true;

    partial void OnIsRememberWindowLayoutChanged(bool value)
    {
        if (_isInitializing) return;
        AppSettingsService.SetValue(nameof(IsRememberWindowLayout), value);
    }

    // ── Home Banner ───────────────────────────────────────────────

    public IReadOnlyList<BannerPreset> BannerPresets { get; } =
    [
        new BannerPreset { NameKey = "BannerPreset_Name_default", Key = "default", AssetUri = "avares://LivePhotoBox.Avalonia/Assets/Banners/banner_01.jpg" },
        new BannerPreset { NameKey = "BannerPreset_Name_scenic", Key = "scenic", AssetUri = "avares://LivePhotoBox.Avalonia/Assets/Banners/banner_02.jpg" },
        new BannerPreset { NameKey = "BannerPreset_Name_anime", Key = "anime", AssetUri = "avares://LivePhotoBox.Avalonia/Assets/Banners/banner_03.jpg" },
    ];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CurrentBannerPresetName))]
    [NotifyPropertyChangedFor(nameof(CurrentBannerIndexText))]
    [NotifyPropertyChangedFor(nameof(CurrentBannerBitmap))]
    private int _bannerPresetIndex;

    partial void OnBannerPresetIndexChanged(int value)
    {
        if (value < 0 || value >= BannerPresets.Count)
        {
            _bannerPresetIndex = 0;
            value = 0;
        }

        if (_isInitializing) return;
        AppSettingsService.SetValue(nameof(BannerPresetIndex), value);
        BannerImageChanged?.Invoke(this, CurrentBannerBitmap);
    }

    [ObservableProperty]
    private bool _isBannerRandomEnabled;

    partial void OnIsBannerRandomEnabledChanged(bool value)
    {
        if (_isInitializing) return;
        AppSettingsService.SetValue(nameof(IsBannerRandomEnabled), value);
    }

    public string CurrentBannerPresetName =>
        BannerPresetIndex >= 0 && BannerPresetIndex < BannerPresets.Count
            ? ResourceService.GetString(BannerPresets[BannerPresetIndex].NameKey)
            : string.Empty;

    public string CurrentBannerIndexText =>
        BannerPresets.Count > 0 ? $"{BannerPresetIndex + 1} / {BannerPresets.Count}" : "0 / 0";

    public Bitmap? CurrentBannerBitmap
    {
        get
        {
            EnsureBannersLoaded();
            if (BannerPresetIndex >= 0 && BannerPresetIndex < _preloadedBanners.Count)
                return _preloadedBanners[BannerPresetIndex];
            return _preloadedBanners.FirstOrDefault();
        }
    }

    public Bitmap? GetHomeBannerBitmap()
    {
        EnsureBannersLoaded();
        int idx = IsBannerRandomEnabled
            ? Random.Shared.Next(BannerPresets.Count)
            : Math.Clamp(BannerPresetIndex, 0, Math.Max(0, _preloadedBanners.Count - 1));
        return idx < _preloadedBanners.Count ? _preloadedBanners[idx] : null;
    }

    [RelayCommand]
    private void PrevBanner()
    {
        int next = BannerPresetIndex - 1;
        if (next < 0) next = BannerPresets.Count - 1;
        BannerPresetIndex = next;
    }

    [RelayCommand]
    private void NextBanner()
    {
        int next = BannerPresetIndex + 1;
        if (next >= BannerPresets.Count) next = 0;
        BannerPresetIndex = next;
    }

    // ── General & Workflow ────────────────────────────────────────

    [ObservableProperty]
    private bool _isRecursiveScanEnabled;

    partial void OnIsRecursiveScanEnabledChanged(bool value)
    {
        if (_isInitializing) return;
        AppSettingsService.SetValue(nameof(IsRecursiveScanEnabled), value);
    }

    [ObservableProperty]
    private bool _isOutputPreserveSubfolderStructure = true;

    partial void OnIsOutputPreserveSubfolderStructureChanged(bool value)
    {
        if (_isInitializing) return;
        AppSettingsService.SetValue(nameof(IsOutputPreserveSubfolderStructure), value);
    }

    [ObservableProperty]
    private bool _isDragDropAutoPairEnabled;

    partial void OnIsDragDropAutoPairEnabledChanged(bool value)
    {
        if (_isInitializing) return;
        AppSettingsService.SetValue(nameof(IsDragDropAutoPairEnabled), value);
    }

    // ── Transcode ─────────────────────────────────────────────────

    [ObservableProperty]
    private bool _keepVideoStabilizationEdges;

    partial void OnKeepVideoStabilizationEdgesChanged(bool value)
    {
        if (_isInitializing) return;
        AppSettingsService.SetValue(nameof(KeepVideoStabilizationEdges), value);
    }

    [ObservableProperty]
    private bool _isHardwareLoading;

    public ObservableCollection<HardwareService.HardwareInfo> AvailableHardware { get; } = new();

    [ObservableProperty]
    private HardwareService.HardwareInfo? _selectedHardware;

    partial void OnSelectedHardwareChanged(HardwareService.HardwareInfo? value)
    {
        if (_isInitializing || value == null) return;
        int idx = AvailableHardware.IndexOf(value);
        if (idx >= 0)
        {
            AppSettingsService.SetValue("SplitHardwareIndex", idx);
            AppSettingsService.SetValue("SplitHardwareEncoder", value.FfmpegEncoder ?? string.Empty);
            EncoderHelper.SaveEncoderForBothCodecs(value.FfmpegEncoder);
        }
    }

    [ObservableProperty]
    private int _threadCount = 4;

    partial void OnThreadCountChanged(int value)
    {
        if (_isInitializing) return;
        AppSettingsService.SetValue("SplitThreadCount", value);
    }

    [ObservableProperty]
    private int _maxThreadCount = 20;

    // ── Edit / Merge / Repair ─────────────────────────────────────

    [ObservableProperty]
    private bool _isGeoLocationEnabled = true;

    partial void OnIsGeoLocationEnabledChanged(bool value)
    {
        if (_isInitializing) return;
        AppSettingsService.SetValue(nameof(IsGeoLocationEnabled), value);
    }

    [ObservableProperty]
    private int _mergeThreadCount = 4;

    public int MaxMergeThreadCount => 10;

    partial void OnMergeThreadCountChanged(int value)
    {
        if (_isInitializing) return;
        AppSettingsService.SetValue("MergeThreadCount", value);
    }

    [ObservableProperty]
    private bool _isAppleOnlyScanEnabled = true;

    partial void OnIsAppleOnlyScanEnabledChanged(bool value)
    {
        if (_isInitializing) return;
        AppSettingsService.SetValue(nameof(IsAppleOnlyScanEnabled), value);
    }

    [ObservableProperty]
    private bool _isHeicRepairEnabled;

    partial void OnIsHeicRepairEnabledChanged(bool value)
    {
        if (_isInitializing) return;
        AppSettingsService.SetValue(nameof(IsHeicRepairEnabled), value);
    }

    [ObservableProperty]
    private bool _isNonLivePhotoVideoRepairEnabled;

    partial void OnIsNonLivePhotoVideoRepairEnabledChanged(bool value)
    {
        if (_isInitializing) return;
        AppSettingsService.SetValue(nameof(IsNonLivePhotoVideoRepairEnabled), value);
    }

    [ObservableProperty]
    private bool _isCopyPerfectToOutput;

    partial void OnIsCopyPerfectToOutputChanged(bool value)
    {
        if (_isInitializing) return;
        AppSettingsService.SetValue(nameof(IsCopyPerfectToOutput), value);
    }

    // ── Notifications ─────────────────────────────────────────────

    [ObservableProperty]
    private int _notificationFrequencyIndex;

    partial void OnNotificationFrequencyIndexChanged(int value)
    {
        if (_isInitializing) return;
        AppSettingsService.SetValue(nameof(NotificationFrequencyIndex), value);
    }

    [ObservableProperty]
    private int _notificationSoundIndex;

    partial void OnNotificationSoundIndexChanged(int value)
    {
        if (_isInitializing) return;
        AppSettingsService.SetValue(nameof(NotificationSoundIndex), value);
    }

    [ObservableProperty]
    private bool _isBackgroundOnlyNotification = true;

    partial void OnIsBackgroundOnlyNotificationChanged(bool value)
    {
        if (_isInitializing) return;
        AppSettingsService.SetValue(nameof(IsBackgroundOnlyNotification), value);
    }

    [RelayCommand]
    private void PreviewNotificationSound() => AvaloniaNotificationService.Instance.PreviewSound(NotificationSoundIndex);

    [RelayCommand]
    private void TestNotificationBanner()
    {
        AvaloniaNotificationService.Instance.ShowInAppBanner(
            ResourceService.GetString("Notif_BatchDone_Title"),
            AvaloniaLocalizationService.Instance.IsChineseUi
                ? "通知服务正常（支持 Windows 原生通知与便携版应用内横幅兜底）。"
                : "Notification service active (Windows toast + portable in-app banner fallback).",
            InAppBannerSeverity.Success);
    }

    // ── Debug & Diagnostics ───────────────────────────────────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TestToolsToggleButtonText))]
    [NotifyPropertyChangedFor(nameof(IsCrashNoticeVisible))]
    private bool _isTestToolsVisible;

    partial void OnIsTestToolsVisibleChanged(bool value)
    {
        if (!_isInitializing)
            AppSettingsService.SetValue(nameof(IsTestToolsVisible), value);
        if (value) RefreshCrashLogs();
    }

    public string TestToolsToggleButtonText => ResourceService.GetString(IsTestToolsVisible
        ? "SettingsPage_TestHide_Button_Text"
        : "SettingsPage_TestShow_Button_Text");

    public bool IsCrashNoticeVisible => IsTestToolsVisible && LogService.LastSessionCrashed;
    public string CrashNoticeText => ResourceService.GetString("SettingsPage_CrashNotice_Text");
    public bool IsGitHubTokenSectionVisible => !AppInfo.IsPackaged;

    [ObservableProperty]
    private string _gitHubTokenInput = string.Empty;

    [ObservableProperty]
    private string _gitHubTokenStatusText = string.Empty;

    [ObservableProperty]
    private bool _hasGitHubToken;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOpenHistoryShortcutVisible))]
    private bool _isHistoryPageVisible;

    public bool IsOpenHistoryShortcutVisible => !IsHistoryPageVisible;

    partial void OnIsHistoryPageVisibleChanged(bool value)
    {
        if (_isInitializing) return;
        AppSettingsService.SetValue(nameof(IsHistoryPageVisible), value);
    }

    [ObservableProperty]
    private bool _isDetailedHistoryEnabled;

    partial void OnIsDetailedHistoryEnabledChanged(bool value)
    {
        if (_isInitializing) return;
        AppSettingsService.SetValue(nameof(IsDetailedHistoryEnabled), value);
    }

    [ObservableProperty]
    private bool _isRepairScanLoadThumbnail;

    partial void OnIsRepairScanLoadThumbnailChanged(bool value)
    {
        if (_isInitializing) return;
        AppSettingsService.SetValue(nameof(IsRepairScanLoadThumbnail), value);
    }

    [ObservableProperty]
    private int _heicConcurrency = 8;

    public int MaxHeicConcurrency => 64;

    partial void OnHeicConcurrencyChanged(int value)
    {
        if (_isInitializing) return;
        AppSettingsService.SetValue("HeicConcurrency", value);
    }

    [ObservableProperty]
    private bool _isExperimentalMergeDualFileEnabled;

    partial void OnIsExperimentalMergeDualFileEnabledChanged(bool value)
    {
        if (_isInitializing) return;
        AppSettingsService.SetValue(AppSettingsService.KeyEnableExperimentalMergeDualFile, value);
    }

    public bool HasCurrentLog => !string.IsNullOrEmpty(LogService.CurrentLogPath) && File.Exists(LogService.CurrentLogPath);
    public bool HasCrashArtifacts => GetLatestCrashArtifactPath() != null;

    public string CurrentLogFileNameText =>
        HasCurrentLog ? Path.GetFileName(LogService.CurrentLogPath!) : ResourceService.GetString("SettingsPage_CrashNoCrashValue");

    public string PreviousLogFileNameText =>
        GetLatestCrashArtifactPath() is { } latest ? Path.GetFileName(latest) : ResourceService.GetString("SettingsPage_CrashNoCrashValue");

    // ── Constructor ───────────────────────────────────────────────

    private SettingsViewModel()
    {
        LoadSettings();
        RefreshCrashLogs();
        RefreshGitHubTokenStatus();

        AvaloniaLocalizationService.Instance.LanguageChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(CurrentBannerPresetName));
            OnPropertyChanged(nameof(TestToolsToggleButtonText));
            OnPropertyChanged(nameof(CrashNoticeText));
            OnPropertyChanged(nameof(CurrentLogFileNameText));
            OnPropertyChanged(nameof(PreviousLogFileNameText));
            RefreshGitHubTokenStatus();
        };

        _ = LoadHardwareInfoAsync();
    }

    private void EnsureBannersLoaded()
    {
        if (_preloadedBanners.Count > 0) return;
        foreach (var preset in BannerPresets)
        {
            try
            {
                using Stream stream = AssetLoader.Open(new Uri(preset.AssetUri));
                _preloadedBanners.Add(Bitmap.DecodeToWidth(stream, 960));
            }
            catch
            {
                _preloadedBanners.Add(null);
            }
        }
    }

    private void LoadSettings()
    {
        _isInitializing = true;
        try
        {
            LanguageIndex = AppSettingsService.GetValue(nameof(LanguageIndex), 0);
            ElementTheme = AppSettingsService.GetValue(nameof(ElementTheme), 0);
            int rawBackdrop = AppSettingsService.GetValue(nameof(BackdropIndex), 0);
            if (!AppSettingsService.GetValue("BackdropModeV2Migrated", false))
            {
                int migrated = rawBackdrop switch
                {
                    0 or 1 => 0, // old Mica / MicaAlt -> Mica
                    2 or 3 => 1, // old Desktop Acrylic / Acrylic Thin -> Acrylic
                    _ => 2       // old None -> None
                };
                BackdropIndex = migrated;
                AppSettingsService.SetValue(nameof(BackdropIndex), migrated);
                AppSettingsService.SetValue("BackdropModeV2Migrated", true);
            }
            else
            {
                BackdropIndex = Math.Clamp(rawBackdrop, 0, 2);
            }
            WindowOpacity = Math.Clamp(AppSettingsService.GetValue(nameof(WindowOpacity), 1.0), 0.1, 1.0);
            AcrylicTintOpacity = Math.Clamp(AppSettingsService.GetValue(nameof(AcrylicTintOpacity), 0.2), 0.0, 1.0);
            BannerPresetIndex = AppSettingsService.GetValue(nameof(BannerPresetIndex), 0);
            IsBannerRandomEnabled = AppSettingsService.GetValue(nameof(IsBannerRandomEnabled), false);
            IsRememberWindowLayout = AppSettingsService.GetValue(nameof(IsRememberWindowLayout), true);

            IsRecursiveScanEnabled = AppSettingsService.GetValue(nameof(IsRecursiveScanEnabled), false);
            IsOutputPreserveSubfolderStructure = AppSettingsService.GetValue(nameof(IsOutputPreserveSubfolderStructure), true);
            IsDragDropAutoPairEnabled = AppSettingsService.GetValue(nameof(IsDragDropAutoPairEnabled), false);

            KeepVideoStabilizationEdges = AppSettingsService.GetValue(nameof(KeepVideoStabilizationEdges), false);
            ThreadCount = Math.Clamp(AppSettingsService.GetValue("SplitThreadCount", 4), 1, Math.Min(Environment.ProcessorCount, 20));
            MaxThreadCount = Math.Clamp(Environment.ProcessorCount, 4, 20);

            IsGeoLocationEnabled = AppSettingsService.GetValue(nameof(IsGeoLocationEnabled), true);
            MergeThreadCount = Math.Clamp(AppSettingsService.GetValue("MergeThreadCount", 4), 1, MaxMergeThreadCount);

            IsAppleOnlyScanEnabled = AppSettingsService.GetValue(nameof(IsAppleOnlyScanEnabled), true);
            IsHeicRepairEnabled = AppSettingsService.GetValue(nameof(IsHeicRepairEnabled), false);
            IsNonLivePhotoVideoRepairEnabled = AppSettingsService.GetValue(nameof(IsNonLivePhotoVideoRepairEnabled), false);
            IsCopyPerfectToOutput = AppSettingsService.GetValue(nameof(IsCopyPerfectToOutput), false);

            NotificationFrequencyIndex = AppSettingsService.GetValue(nameof(NotificationFrequencyIndex), 0);
            NotificationSoundIndex = AppSettingsService.GetValue(nameof(NotificationSoundIndex), 0);
            IsBackgroundOnlyNotification = AppSettingsService.GetValue(nameof(IsBackgroundOnlyNotification), true);

            IsHistoryPageVisible = AppSettingsService.GetValue(nameof(IsHistoryPageVisible), false);
            IsDetailedHistoryEnabled = AppSettingsService.GetValue(nameof(IsDetailedHistoryEnabled), false);
            IsRepairScanLoadThumbnail = AppSettingsService.GetValue(nameof(IsRepairScanLoadThumbnail), false);
            HeicConcurrency = Math.Clamp(AppSettingsService.GetValue("HeicConcurrency", 8), 1, MaxHeicConcurrency);
            IsExperimentalMergeDualFileEnabled = AppSettingsService.GetValue(AppSettingsService.KeyEnableExperimentalMergeDualFile, false);
            IsTestToolsVisible = AppSettingsService.GetValue(nameof(IsTestToolsVisible), false) || LogService.LastSessionCrashed;
        }
        finally
        {
            _isInitializing = false;
        }
    }

    // ── Hardware ──────────────────────────────────────────────────

    private async Task LoadHardwareInfoAsync()
    {
        IsHardwareLoading = true;
        try
        {
            var hardware = await HardwareService.GetAvailableHardwareAsync().ConfigureAwait(false);
            await AvaloniaUiDispatcher.Instance.InvokeAsync(() =>
            {
                AvailableHardware.Clear();
                foreach (var h in hardware) AvailableHardware.Add(h);
                SelectInitialHardware(hardware);
                IsHardwareLoading = false;
            });
        }
        catch (Exception ex)
        {
            LogService.Warn($"Hardware detection failed: {ex.Message}", source: LogSource.Settings);
            AvaloniaUiDispatcher.Instance.Post(() => IsHardwareLoading = false);
        }
    }

    private void SelectInitialHardware(List<HardwareService.HardwareInfo> hardware)
    {
        if (AvailableHardware.Count == 0) return;

        HardwareService.HardwareInfo? pick = null;
        int savedIdx = AppSettingsService.GetValue("SplitHardwareIndex", -1);
        if (savedIdx >= 0 && savedIdx < AvailableHardware.Count)
        {
            pick = AvailableHardware[savedIdx];
        }
        else
        {
            var rec = HardwareService.GetRecommendedHardwareFromList(hardware);
            if (rec != null)
                pick = AvailableHardware.FirstOrDefault(h => h.Name == rec.Name && h.Type == rec.Type);
            pick ??= AvailableHardware.FirstOrDefault(h => h.Type == HardwareService.HardwareType.Gpu && h.IsHardwareEncodingSupported);
            pick ??= AvailableHardware[0];
        }

        _isInitializing = true;
        SelectedHardware = pick;
        _isInitializing = false;

        if (pick != null)
        {
            AppSettingsService.SetValue("SplitHardwareIndex", AvailableHardware.IndexOf(pick));
            AppSettingsService.SetValue("SplitHardwareEncoder", pick.FfmpegEncoder ?? string.Empty);
            EncoderHelper.SaveEncoderForBothCodecs(pick.FfmpegEncoder);
        }
    }

    [RelayCommand]
    private async Task RefreshHardwareAsync()
    {
        HardwareService.ClearHardwareCache();
        await LoadHardwareInfoAsync();
    }

    // ── Layout / Reset / Samples / Logs / Token Commands ──────────

    [RelayCommand]
    private async Task ResetWindowLayoutAsync()
    {
        string msg = ResourceService.GetString("SettingsPage_ResetLayout_DialogContent_Line1") +
                     "\n" +
                     ResourceService.GetString("SettingsPage_ResetLayout_DialogContent_Line2");
        bool confirmed = await AvaloniaDialogService.Instance.ShowConfirmAsync(
            ResourceService.GetString("SettingsPage_ResetLayout_DialogTitle"),
            msg);
        if (!confirmed) return;

        WindowLayoutMemoryService.ResetAllSavedLayoutKeys();

        RequestResetWindowLayout?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private async Task RestoreDefaultSettingsAsync()
    {
        bool confirmed = await AvaloniaDialogService.Instance.ShowConfirmAsync(
            ResourceService.GetString("SettingsPage_Restore_Confirm_Title"),
            ResourceService.GetString("SettingsPage_Restore_Confirm_Message"));
        if (!confirmed) return;

        AppSettingsService.ClearAll();
        ProcessingBackendSettingsService.Reset();
        LoadSettings();

        AvaloniaLocalizationService.Instance.ApplyLanguageIndex(LanguageIndex);
        OnPropertyChanged(nameof(ElementTheme));
        OnPropertyChanged(nameof(BackdropIndex));
        OnPropertyChanged(nameof(WindowOpacity));
        BannerImageChanged?.Invoke(this, CurrentBannerBitmap);

        if (AvailableHardware.Count > 0)
            SelectInitialHardware(AvailableHardware.ToList());

        RefreshGitHubTokenStatus();
        SettingsRestored?.Invoke(this, EventArgs.Empty);
        AvaloniaNotificationService.Instance.ShowInAppBanner(
            ResourceService.GetString("SettingsPage_Title.Text"),
            AvaloniaLocalizationService.Instance.IsChineseUi ? "所有设置已恢复默认值。" : "All settings restored to defaults.",
            InAppBannerSeverity.Informational);
    }

    [RelayCommand]
    private async Task DownloadSamplePhotosAsync()
    {
        await AvaloniaDialogService.Instance.ShowInfoAsync(
            ResourceService.GetString("SettingsPage_SampleContent_ComingSoon_Title"),
            ResourceService.GetString("SettingsPage_SampleContent_ComingSoon_Message"),
            ResourceService.GetString("Msg_Confirm"));
    }

    [RelayCommand]
    private async Task ClearLocalSamplesAsync()
    {
        string tempDemoRoot = Path.Combine(Path.GetTempPath(), "LivePhotoBox_Demo");
        if (!Directory.Exists(tempDemoRoot))
        {
            await AvaloniaDialogService.Instance.ShowInfoAsync(
                ResourceService.GetString("SettingsPage_SampleContent_Clear_NotFound_Title"),
                ResourceService.GetString("SettingsPage_SampleContent_Clear_NotFound_Message"),
                ResourceService.GetString("Msg_Confirm"));
            return;
        }

        bool confirmed = await AvaloniaDialogService.Instance.ShowConfirmAsync(
            ResourceService.GetString("SettingsPage_SampleContent_Clear_Confirm_Title"),
            ResourceService.GetString("SettingsPage_SampleContent_Clear_Confirm_Message"));
        if (!confirmed) return;

        try
        {
            Directory.Delete(tempDemoRoot, recursive: true);
            LogService.Info("Local sample files cleared.", LogSource.Settings);
        }
        catch (Exception ex)
        {
            LogService.Warn($"Failed to clear local samples: {ex.Message}", source: LogSource.Settings);
        }
    }

    [RelayCommand]
    private async Task RestartAppAsync()
    {
        bool confirmed = await AvaloniaDialogService.Instance.ShowConfirmAsync(
            ResourceService.GetString("SettingsPage_Restart_Confirm_Title"),
            ResourceService.GetString("SettingsPage_Restart_Confirm_Message"));
        if (confirmed)
            RequestRestartApplication?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void OpenHistoryPage() => RequestNavigateToHistory?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private void OpenGitHubTokenGuide() =>
        _ = AvaloniaFilePickerService.Instance.OpenUriAsync("https://github.com/settings/tokens/new?description=LivePhotoBox&scopes=");

    [RelayCommand]
    private void SaveGitHubToken()
    {
        string? token = GitHubTokenInput?.Trim();
        if (string.IsNullOrWhiteSpace(token))
        {
            GitHubTokenStatusText = ResourceService.GetString("SettingsPage_Debug_GitHubTokenEmpty");
            return;
        }

        if (!token.StartsWith("ghp_", StringComparison.Ordinal) &&
            !token.StartsWith("github_pat_", StringComparison.Ordinal) &&
            !token.StartsWith("gho_", StringComparison.Ordinal))
        {
            GitHubTokenStatusText = ResourceService.GetString("SettingsPage_Debug_GitHubTokenInvalidFormat");
            return;
        }

        UpdateService.SetApiToken(token);
        GitHubTokenInput = string.Empty;
        RefreshGitHubTokenStatus();
    }

    [RelayCommand]
    private void ClearGitHubToken()
    {
        UpdateService.SetApiToken(null);
        GitHubTokenInput = string.Empty;
        RefreshGitHubTokenStatus();
    }

    private void RefreshGitHubTokenStatus()
    {
        HasGitHubToken = UpdateService.HasApiToken;
        GitHubTokenStatusText = UpdateService.HasApiToken
            ? ResourceService.Format("SettingsPage_Debug_GitHubTokenSet", UpdateService.TokenDisplayText)
            : ResourceService.GetString("SettingsPage_Debug_GitHubTokenNotSet");
    }

    public void RefreshCrashLogs()
    {
        _latestLogPath = LogService.GetLatestLogPath();
        _latestDumpPath = LogService.GetLatestDumpPath();
        if (!string.IsNullOrWhiteSpace(_latestLogPath) && !File.Exists(_latestLogPath)) _latestLogPath = null;
        if (!string.IsNullOrWhiteSpace(_latestDumpPath) && !File.Exists(_latestDumpPath)) _latestDumpPath = null;

        OnPropertyChanged(nameof(HasCurrentLog));
        OnPropertyChanged(nameof(HasCrashArtifacts));
        OnPropertyChanged(nameof(CurrentLogFileNameText));
        OnPropertyChanged(nameof(PreviousLogFileNameText));
        OpenCurrentLogCommand.NotifyCanExecuteChanged();
        OpenPreviousLogCommand.NotifyCanExecuteChanged();
        ExportCurrentLogCommand.NotifyCanExecuteChanged();
        ExportPreviousLogCommand.NotifyCanExecuteChanged();
        ClearCrashLogsCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void OpenCrashLogFolder() => AvaloniaFilePickerService.Instance.OpenFolderInExplorer(LogService.LogDirectory);

    [RelayCommand(CanExecute = nameof(HasCurrentLog))]
    private async Task OpenCurrentLogAsync()
    {
        if (LogService.CurrentLogPath is { } p && File.Exists(p))
            await AvaloniaFilePickerService.Instance.OpenFileAsync(p);
    }

    [RelayCommand(CanExecute = nameof(HasCrashArtifacts))]
    private async Task OpenPreviousLogAsync()
    {
        if (GetLatestCrashArtifactPath() is { } p && File.Exists(p))
            await AvaloniaFilePickerService.Instance.OpenFileAsync(p);
    }

    [RelayCommand(CanExecute = nameof(HasCurrentLog))]
    private async Task ExportCurrentLogAsync()
    {
        if (LogService.CurrentLogPath is { } p && File.Exists(p))
            await AvaloniaFilePickerService.Instance.ExportFileCopyAsync(p, Path.GetFileName(p));
    }

    [RelayCommand(CanExecute = nameof(HasCrashArtifacts))]
    private async Task ExportPreviousLogAsync()
    {
        if (GetLatestCrashArtifactPath() is { } p && File.Exists(p))
            await AvaloniaFilePickerService.Instance.ExportFileCopyAsync(p, Path.GetFileName(p));
    }

    [RelayCommand(CanExecute = nameof(HasCrashArtifacts))]
    private void ClearCrashLogs()
    {
        LogService.DeleteAllLogFiles();
        RefreshCrashLogs();
    }

    [RelayCommand]
    private void OpenIssueFeedback() =>
        _ = AvaloniaFilePickerService.Instance.OpenUriAsync("https://github.com/LengxiQwQ/live-photo-box/issues");

    private string? GetLatestCrashArtifactPath()
    {
        if (!string.IsNullOrWhiteSpace(LogService.PreviousLogPath) && File.Exists(LogService.PreviousLogPath))
            return LogService.PreviousLogPath;

        string? current = LogService.CurrentLogPath;
        if (!string.IsNullOrEmpty(LogService.LogDirectory) && Directory.Exists(LogService.LogDirectory))
        {
            string? newest = Directory.GetFiles(LogService.LogDirectory, "app-*.log")
                .Where(f => !string.Equals(f, current, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
            if (newest != null) return newest;
        }

        return !string.IsNullOrWhiteSpace(_latestDumpPath) && File.Exists(_latestDumpPath)
            ? _latestDumpPath
            : null;
    }
}
