using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LivePhotoBox.Media;
using LivePhotoBox.Models;
using LivePhotoBox.Services;

namespace LivePhotoBox.ViewModels;

public sealed partial class SettingsViewModel : ObservableObject
{
    public static SettingsViewModel Instance { get; } = new();

    private bool _isInitializing;
    private readonly Bitmap?[] _bannerCache;
    private readonly bool[] _bannerLoaded;
    private string? _cachedLatestCrashArtifactPath;
    private bool _cachedHasCurrentLog;
    private int _crashRefreshGeneration;
    private bool _hasRefreshedGitHubToken;
    private CancellationTokenSource? _heicConcurrencyDebounceCts;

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
        LocalizationService.Instance.ApplyLanguageIndex(value);
        LogService.Info($"Language index changed to: {value} ({LocalizationService.Instance.CurrentLanguage})", LogSource.Settings);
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
        double clamped = Math.Clamp(value, 0.35, 1.0);
        if (Math.Abs(clamped - value) > 0.0001)
        {
            _windowOpacity = clamped;
            OnPropertyChanged(nameof(WindowOpacity));
            OnPropertyChanged(nameof(WindowOpacityText));
        }
        if (_isInitializing) return;
        AppSettingsService.SetValue(nameof(WindowOpacity), clamped);
    }

    [ObservableProperty]
    private bool _isRememberWindowLayout = true;

    partial void OnIsRememberWindowLayoutChanged(bool value)
    {
        if (_isInitializing) return;
        AppSettingsService.SetValue(nameof(IsRememberWindowLayout), value);
    }

    [ObservableProperty]
    private bool _showTimelineButtonLabels;

    partial void OnShowTimelineButtonLabelsChanged(bool value)
    {
        if (_isInitializing) return;
        AppSettingsService.SetValue(nameof(ShowTimelineButtonLabels), value);
    }

    // ── Home Banner ───────────────────────────────────────────────

    public IReadOnlyList<BannerPreset> BannerPresets { get; } =
    [
        new BannerPreset { NameKey = "BannerPreset_Name_default", Key = "default", AssetUri = "avares://LivePhotoBox/Assets/Banners/banner_01.jpg" },
        new BannerPreset { NameKey = "BannerPreset_Name_scenic", Key = "scenic", AssetUri = "avares://LivePhotoBox/Assets/Banners/banner_02.jpg" },
        new BannerPreset { NameKey = "BannerPreset_Name_anime", Key = "anime", AssetUri = "avares://LivePhotoBox/Assets/Banners/banner_03.jpg" },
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

    public Bitmap? CurrentBannerBitmap => GetOrLoadBanner(BannerPresetIndex);

    public Bitmap? GetHomeBannerBitmap()
    {
        if (BannerPresets.Count == 0) return null;
        int idx = IsBannerRandomEnabled
            ? Random.Shared.Next(BannerPresets.Count)
            : Math.Clamp(BannerPresetIndex, 0, BannerPresets.Count - 1);
        return GetOrLoadBanner(idx);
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
    private int _batchConcurrencyTierIndex; // 0 = Auto (Recommended), 1 = Eco, 2 = Performance

    partial void OnBatchConcurrencyTierIndexChanged(int value)
    {
        if (_isInitializing) return;
        int clamped = Math.Clamp(value, 0, 2);
        AppSettingsService.SetValue(BatchConcurrencyPolicy.SettingsKey, clamped);
        LogService.Info($"Batch concurrency tier changed to: {(BatchConcurrencyTier)clamped}", LogSource.Settings);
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
        if (AvailableHardware.Contains(value))
            HardwareService.SaveVideoHardwarePreference(value);
    }

    // ── Edit / Repair ─────────────────────────────────────────────

    [ObservableProperty]
    private bool _isGeoLocationEnabled;

    [ObservableProperty]
    private int _geoLocationRegionIndex;

    partial void OnGeoLocationRegionIndexChanged(int value)
    {
        if (!_isInitializing)
            AppSettingsService.SetValue(nameof(GeoLocationRegionIndex), Math.Clamp(value, 0, 2));
    }

    partial void OnIsGeoLocationEnabledChanged(bool value)
    {
        if (_isInitializing) return;
        AppSettingsService.SetValue(nameof(IsGeoLocationEnabled), value);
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
    private void PreviewNotificationSound()
    {
        if (!NotificationService.Instance.TryPreviewSound(NotificationSoundIndex))
            ShowSettingsFeedback("SettingsPage_NotifSound_PreviewFailed", InAppBannerSeverity.Warning);
    }

    [RelayCommand]
    private void TestNotificationBanner()
    {
        bool shown = NotificationService.Instance.ShowTestSystemNotification();
        if (!shown)
        {
            NotificationService.Instance.ShowInAppBanner(
                ResourceService.GetString("Notif_BatchDone_Title"),
                LocalizationService.Instance.IsChineseUi
                    ? "发送系统通知失败，请检查 Windows 系统设置中的通知权限是否已开启。"
                    : "Failed to send Windows system notification. Please check your Windows notification settings.",
                InAppBannerSeverity.Warning);
        }
    }

    // ── Debug & Diagnostics ───────────────────────────────────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TestToolsToggleButtonText))]
    [NotifyPropertyChangedFor(nameof(IsCrashNoticeVisible))]
    private bool _isTestToolsVisible;

    partial void OnIsTestToolsVisibleChanged(bool value)
    {
        if (_isInitializing) return;
        AppSettingsService.SetValue(nameof(IsTestToolsVisible), value);
        if (value)
        {
            RefreshCrashLogs();
            if (IsGitHubTokenSectionVisible)
                _ = RefreshGitHubTokenStatusAsync();
        }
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
        int clamped = Math.Clamp(value, 1, MaxHeicConcurrency);
        AppSettingsService.SetValue("HeicConcurrency", clamped);

        _heicConcurrencyDebounceCts?.Cancel();
        _heicConcurrencyDebounceCts?.Dispose();
        var cts = new CancellationTokenSource();
        _heicConcurrencyDebounceCts = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(250, cts.Token).ConfigureAwait(false);
                ThumbnailCacheService.Instance.SetStaticConcurrency(clamped);
            }
            catch (OperationCanceledException) { }
        });
    }

    [ObservableProperty]
    private bool _isDetailedInsightsEnabled = true;

    partial void OnIsDetailedInsightsEnabledChanged(bool value)
    {
        if (_isInitializing) return;
        InsightsUpload.SetDetailedEnabled(value);
        LogService.Info($"Detailed insights reporting set to: {value}", LogSource.Settings);
    }

    [ObservableProperty]
    private bool _isExperimentalMergeDualFileEnabled;

    partial void OnIsExperimentalMergeDualFileEnabledChanged(bool value)
    {
        if (_isInitializing) return;
        AppSettingsService.SetValue(AppSettingsService.KeyEnableExperimentalMergeDualFile, value);
    }

    public bool HasCurrentLog => _cachedHasCurrentLog && !string.IsNullOrEmpty(LogService.CurrentLogPath);
    public bool HasCrashArtifacts => !string.IsNullOrEmpty(_cachedLatestCrashArtifactPath);

    public string CurrentLogFileNameText =>
        HasCurrentLog ? Path.GetFileName(LogService.CurrentLogPath!) : ResourceService.GetString("SettingsPage_CrashNoCrashValue");

    public string PreviousLogFileNameText =>
        _cachedLatestCrashArtifactPath is { Length: > 0 } latest ? Path.GetFileName(latest) : ResourceService.GetString("SettingsPage_CrashNoCrashValue");

    // ── Constructor ───────────────────────────────────────────────

    private SettingsViewModel()
    {
        _bannerCache = new Bitmap?[BannerPresets.Count];
        _bannerLoaded = new bool[BannerPresets.Count];
        LoadSettings();

        LocalizationService.Instance.LanguageChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(CurrentBannerPresetName));
            OnPropertyChanged(nameof(TestToolsToggleButtonText));
            OnPropertyChanged(nameof(CrashNoticeText));
            OnPropertyChanged(nameof(CurrentLogFileNameText));
            OnPropertyChanged(nameof(PreviousLogFileNameText));
            if (_hasRefreshedGitHubToken)
                RefreshGitHubTokenStatus();
            if (AvailableHardware.Count > 0)
                ApplyHardwareChoices(AvailableHardware.Where(h => h.Type == HardwareService.HardwareType.Cpu || h.AdapterLuid != 0).ToArray());
        };

        _ = LoadHardwareInfoAsync();
    }

    public void OnSettingsPageOpened()
    {
        RefreshCrashLogs();
        if (IsGitHubTokenSectionVisible)
            _ = RefreshGitHubTokenStatusAsync();
    }

    private Bitmap? GetOrLoadBanner(int index)
    {
        if (BannerPresets.Count == 0) return null;
        int clamped = Math.Clamp(index, 0, BannerPresets.Count - 1);
        if (_bannerLoaded[clamped])
            return _bannerCache[clamped];

        _bannerLoaded[clamped] = true;
        try
        {
            using Stream stream = AssetLoader.Open(new Uri(BannerPresets[clamped].AssetUri));
            _bannerCache[clamped] = Bitmap.DecodeToWidth(stream, 960);
        }
        catch
        {
            _bannerCache[clamped] = null;
        }
        return _bannerCache[clamped];
    }

    private void LoadSettings()
    {
        _isInitializing = true;
        try
        {
            LanguageIndex = AppSettingsService.GetOptionIndex(nameof(LanguageIndex), 2);
            ElementTheme = AppSettingsService.GetOptionIndex(nameof(ElementTheme), 2);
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
            WindowOpacity = Math.Clamp(AppSettingsService.GetValue(nameof(WindowOpacity), 1.0), 0.35, 1.0);
            AcrylicTintOpacity = Math.Clamp(AppSettingsService.GetValue(nameof(AcrylicTintOpacity), 0.2), 0.0, 1.0);
            BannerPresetIndex = AppSettingsService.GetValue(nameof(BannerPresetIndex), 0);
            IsBannerRandomEnabled = AppSettingsService.GetValue(nameof(IsBannerRandomEnabled), false);
            IsRememberWindowLayout = AppSettingsService.GetValue(nameof(IsRememberWindowLayout), true);
            ShowTimelineButtonLabels = AppSettingsService.GetValue(nameof(ShowTimelineButtonLabels), false);

            IsRecursiveScanEnabled = AppSettingsService.GetValue(nameof(IsRecursiveScanEnabled), false);
            IsOutputPreserveSubfolderStructure = AppSettingsService.GetValue(nameof(IsOutputPreserveSubfolderStructure), true);
            BatchConcurrencyTierIndex = Math.Clamp(
                AppSettingsService.GetValue(BatchConcurrencyPolicy.SettingsKey, (int)BatchConcurrencyTier.Auto),
                0, 2);

            KeepVideoStabilizationEdges = AppSettingsService.GetValue(nameof(KeepVideoStabilizationEdges), false);

            IsGeoLocationEnabled = AppSettingsService.GetValue(nameof(IsGeoLocationEnabled), false);
            GeoLocationRegionIndex = Math.Clamp(AppSettingsService.GetValue(nameof(GeoLocationRegionIndex), 0), 0, 2);

            IsAppleOnlyScanEnabled = AppSettingsService.GetValue(nameof(IsAppleOnlyScanEnabled), true);
            IsHeicRepairEnabled = AppSettingsService.GetValue(nameof(IsHeicRepairEnabled), false);
            IsNonLivePhotoVideoRepairEnabled = AppSettingsService.GetValue(nameof(IsNonLivePhotoVideoRepairEnabled), false);
            IsCopyPerfectToOutput = AppSettingsService.GetValue(nameof(IsCopyPerfectToOutput), false);

            NotificationFrequencyIndex = AppSettingsService.GetOptionIndex(nameof(NotificationFrequencyIndex), 6);
            NotificationSoundIndex = AppSettingsService.GetOptionIndex(nameof(NotificationSoundIndex), 4);
            IsBackgroundOnlyNotification = AppSettingsService.GetValue(nameof(IsBackgroundOnlyNotification), true);

            IsHistoryPageVisible = AppSettingsService.GetValue(nameof(IsHistoryPageVisible), false);
            IsRepairScanLoadThumbnail = AppSettingsService.GetValue(nameof(IsRepairScanLoadThumbnail), false);
            HeicConcurrency = Math.Clamp(AppSettingsService.GetValue("HeicConcurrency", 8), 1, MaxHeicConcurrency);
            ThumbnailCacheService.Instance.SetStaticConcurrency(HeicConcurrency);
            IsExperimentalMergeDualFileEnabled = AppSettingsService.GetValue(AppSettingsService.KeyEnableExperimentalMergeDualFile, false);
            IsDetailedInsightsEnabled = InsightsUpload.IsDetailedEnabled;
            IsTestToolsVisible = AppSettingsService.GetValue(nameof(IsTestToolsVisible), false) ||
                LogService.LastSessionCrashed || LogService.LastSessionShutdownTimedOut;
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
            await UiDispatcher.Instance.InvokeAsync(() =>
            {
                ApplyHardwareChoices(hardware);
                IsHardwareLoading = false;
            });
        }
        catch (Exception ex)
        {
            LogService.Warn($"Hardware detection failed: {ex.Message}", source: LogSource.Settings);
            UiDispatcher.Instance.Post(() => IsHardwareLoading = false);
        }
    }

    private void ApplyHardwareChoices(IReadOnlyList<HardwareService.HardwareInfo> hardware)
    {
        bool wasInitializing = _isInitializing;
        _isInitializing = true;
        try
        {
            AvailableHardware.Clear();
            AvailableHardware.Add(new HardwareService.HardwareInfo
            {
                Name = ResourceService.GetString("SettingsPage_Transcode_Hardware_Automatic"),
                Type = HardwareService.HardwareType.Automatic
            });
            foreach (var device in hardware)
                AvailableHardware.Add(device);

            SelectInitialHardware();
        }
        finally
        {
            _isInitializing = wasInitializing;
        }
    }

    private void SelectInitialHardware()
    {
        if (AvailableHardware.Count == 0) return;

        string? preference = HardwareService.GetVideoHardwarePreference();
        var cpu = AvailableHardware.FirstOrDefault(h => h.Type == HardwareService.HardwareType.Cpu);
        bool wasInitializing = _isInitializing;
        _isInitializing = true;
        try
        {
            foreach (var unavailable in AvailableHardware.Where(h => h.DeviceInstanceId != null && h.AdapterLuid == 0).ToArray())
                AvailableHardware.Remove(unavailable);

            if (preference == null || preference == HardwareService.CpuVideoHardware)
            {
                SelectedHardware = preference == null ? AvailableHardware[0] : cpu ?? AvailableHardware[0];
                return;
            }

            var selected = AvailableHardware.FirstOrDefault(h =>
                string.Equals(h.DeviceInstanceId, preference, StringComparison.OrdinalIgnoreCase));
            if (selected == null)
            {
                selected = new HardwareService.HardwareInfo
                {
                    Name = ResourceService.GetString("SettingsPage_Transcode_Hardware_Unavailable"),
                    Type = HardwareService.HardwareType.Gpu,
                    DeviceInstanceId = preference
                };
                AvailableHardware.Add(selected);
            }
            SelectedHardware = selected;
        }
        finally
        {
            _isInitializing = wasInitializing;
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
        bool confirmed = await DialogService.Instance.ShowConfirmAsync(
            ResourceService.GetString("SettingsPage_ResetLayout_DialogTitle"),
            msg);
        if (!confirmed) return;

        RequestResetWindowLayout?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private async Task RestoreDefaultSettingsAsync()
    {
        bool confirmed = await DialogService.Instance.ShowConfirmAsync(
            ResourceService.GetString("SettingsPage_Restore_Confirm_Title"),
            ResourceService.GetString("SettingsPage_Restore_Confirm_Message"));
        if (!confirmed) return;

        if (BatchWorkCoordinator.Instance.IsAnyWorkbenchBusy)
        {
            ShowSettingsFeedback("SettingsPage_Restore_WaitForWork", InAppBannerSeverity.Warning);
            return;
        }

        bool tokenCleared = UpdateService.TrySetApiToken(null);
        GitHubTokenInput = string.Empty;
        AppSettingsService.ClearAll();
        ProcessingBackendSettingsService.Reset();
        LoadSettings();

        LocalizationService.Instance.ApplyLanguageIndex(LanguageIndex);
        OnPropertyChanged(nameof(ElementTheme));
        OnPropertyChanged(nameof(BackdropIndex));
        OnPropertyChanged(nameof(WindowOpacity));
        BannerImageChanged?.Invoke(this, CurrentBannerBitmap);

        if (AvailableHardware.Count > 0)
            SelectInitialHardware();

        RefreshGitHubTokenStatus();
        SettingsRestored?.Invoke(this, EventArgs.Empty);
        bool saved = AppSettingsService.TryFlush();
        ShowSettingsFeedback(
            !saved ? "SettingsPage_Restore_SaveFailed" :
                tokenCleared ? "SettingsPage_Restore_Completed" : "SettingsPage_Restore_TokenClearFailed",
            saved && tokenCleared ? InAppBannerSeverity.Informational : InAppBannerSeverity.Warning);
    }

    [RelayCommand]
    private async Task ClearLocalSamplesAsync()
    {
        string tempDemoRoot = Path.Combine(Path.GetTempPath(), "LivePhotoBox_Demo");
        if (!Directory.Exists(tempDemoRoot))
        {
            await DialogService.Instance.ShowInfoAsync(
                ResourceService.GetString("SettingsPage_SampleContent_Clear_NotFound_Title"),
                ResourceService.GetString("SettingsPage_SampleContent_Clear_NotFound_Message"),
                ResourceService.GetString("Msg_Confirm"));
            return;
        }

        bool confirmed = await DialogService.Instance.ShowConfirmAsync(
            ResourceService.GetString("SettingsPage_SampleContent_Clear_Confirm_Title"),
            ResourceService.GetString("SettingsPage_SampleContent_Clear_Confirm_Message"));
        if (!confirmed) return;

        try
        {
            Directory.Delete(tempDemoRoot, recursive: true);
            LogService.Info("Local sample files cleared.", LogSource.Settings);
            ShowSettingsFeedback("SettingsPage_SampleContent_Cleared", InAppBannerSeverity.Informational);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogService.Warn($"Failed to clear local samples: {ex.Message}", source: LogSource.Settings);
            ShowSettingsFeedback("SettingsPage_SampleContent_ClearFailed", InAppBannerSeverity.Warning);
        }
    }

    [RelayCommand]
    private async Task RestartAppAsync()
    {
        bool confirmed = await DialogService.Instance.ShowConfirmAsync(
            ResourceService.GetString("SettingsPage_Restart_Confirm_Title"),
            ResourceService.GetString("SettingsPage_Restart_Confirm_Message"));
        if (confirmed)
            RequestRestartApplication?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void OpenHistoryPage() => RequestNavigateToHistory?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private void OpenGitHubTokenGuide() =>
        _ = FilePickerService.Instance.OpenUriAsync("https://github.com/settings/tokens/new?description=LivePhotoBox&scopes=");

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

        if (!UpdateService.TrySetApiToken(token))
        {
            GitHubTokenStatusText = ResourceService.GetString("SettingsPage_Debug_GitHubTokenSaveFailed");
            return;
        }
        GitHubTokenInput = string.Empty;
        RefreshGitHubTokenStatus();
    }

    [RelayCommand]
    private void ClearGitHubToken()
    {
        if (!UpdateService.TrySetApiToken(null))
        {
            GitHubTokenStatusText = ResourceService.GetString("SettingsPage_Debug_GitHubTokenClearFailed");
            return;
        }
        GitHubTokenInput = string.Empty;
        RefreshGitHubTokenStatus();
    }

    private void RefreshGitHubTokenStatus()
    {
        _hasRefreshedGitHubToken = true;
        bool hasToken = UpdateService.HasApiToken;
        HasGitHubToken = hasToken;
        GitHubTokenStatusText = hasToken
            ? ResourceService.Format("SettingsPage_Debug_GitHubTokenSet", UpdateService.TokenDisplayText)
            : ResourceService.GetString("SettingsPage_Debug_GitHubTokenNotSet");
    }

    private async Task RefreshGitHubTokenStatusAsync()
    {
        try
        {
            var (hasToken, display) = await Task.Run(() =>
            {
                bool has = UpdateService.HasApiToken;
                return (has, has ? UpdateService.TokenDisplayText : string.Empty);
            }).ConfigureAwait(false);

            UiDispatcher.Instance.Post(() =>
            {
                _hasRefreshedGitHubToken = true;
                HasGitHubToken = hasToken;
                GitHubTokenStatusText = hasToken
                    ? ResourceService.Format("SettingsPage_Debug_GitHubTokenSet", display)
                    : ResourceService.GetString("SettingsPage_Debug_GitHubTokenNotSet");
            });
        }
        catch (Exception ex)
        {
            LogService.Debug($"GitHub token status refresh skipped: {ex.Message}", LogSource.Settings);
        }
    }

    public void RefreshCrashLogs() => _ = RefreshCrashLogsAsync();

    private async Task RefreshCrashLogsAsync()
    {
        int gen = Interlocked.Increment(ref _crashRefreshGeneration);
        var (hasCurrent, latestArtifact) = await Task.Run(() =>
        {
            string? current = LogService.CurrentLogPath;
            bool currentExists = !string.IsNullOrEmpty(current) && File.Exists(current);
            string? artifact = ResolveLatestCrashArtifactPathOnBackgroundThread();
            return (currentExists, artifact);
        }).ConfigureAwait(false);

        if (gen != Volatile.Read(ref _crashRefreshGeneration))
            return;

        await UiDispatcher.Instance.InvokeAsync(() =>
        {
            if (gen != Volatile.Read(ref _crashRefreshGeneration))
                return;

            _cachedHasCurrentLog = hasCurrent;
            _cachedLatestCrashArtifactPath = latestArtifact;
            OnPropertyChanged(nameof(HasCurrentLog));
            OnPropertyChanged(nameof(HasCrashArtifacts));
            OnPropertyChanged(nameof(CurrentLogFileNameText));
            OnPropertyChanged(nameof(PreviousLogFileNameText));
            OpenCurrentLogCommand.NotifyCanExecuteChanged();
            OpenPreviousLogCommand.NotifyCanExecuteChanged();
            ExportCurrentLogCommand.NotifyCanExecuteChanged();
            ExportPreviousLogCommand.NotifyCanExecuteChanged();
            ClearCrashLogsCommand.NotifyCanExecuteChanged();
        });
    }

    [RelayCommand]
    private void OpenCrashLogFolder()
    {
        try { Directory.CreateDirectory(LogService.LogDirectory); }
        catch { /* Best effort for own log directory */ }
        FilePickerService.Instance.OpenFolderInExplorer(LogService.LogDirectory);
    }

    [RelayCommand(CanExecute = nameof(HasCurrentLog))]
    private async Task OpenCurrentLogAsync()
    {
        if (LogService.CurrentLogPath is { } p && File.Exists(p))
            await FilePickerService.Instance.OpenFileAsync(p);
    }

    [RelayCommand(CanExecute = nameof(HasCrashArtifacts))]
    private async Task OpenPreviousLogAsync()
    {
        if (_cachedLatestCrashArtifactPath is { } p && File.Exists(p))
            await FilePickerService.Instance.OpenFileAsync(p);
    }

    [RelayCommand(CanExecute = nameof(HasCurrentLog))]
    private Task ExportCurrentLogAsync() => ExportLogAsync(LogService.CurrentLogPath);

    [RelayCommand(CanExecute = nameof(HasCrashArtifacts))]
    private Task ExportPreviousLogAsync() => ExportLogAsync(_cachedLatestCrashArtifactPath);

    private async Task ExportLogAsync(string? path)
    {
        FileCopyExportResult result = path == null
            ? FileCopyExportResult.Failed
            : await FilePickerService.Instance.ExportFileCopyAsync(path, Path.GetFileName(path));
        if (result == FileCopyExportResult.Saved)
            ShowSettingsFeedback("SettingsPage_CrashExport_Completed", InAppBannerSeverity.Success);
        else if (result == FileCopyExportResult.Failed)
            ShowSettingsFeedback("SettingsPage_CrashExport_Failed", InAppBannerSeverity.Warning);
    }

    private static void ShowSettingsFeedback(string key, InAppBannerSeverity severity) =>
        NotificationService.Instance.ShowInAppBanner(
            ResourceService.GetString("SettingsPage_Title.Text"), ResourceService.GetString(key), severity);

    [RelayCommand(CanExecute = nameof(HasCrashArtifacts))]
    private async Task ClearCrashLogsAsync()
    {
        if (!await DialogService.Instance.ShowConfirmAsync(
            ResourceService.GetString("SettingsPage_CrashClear_Button_Text.Text"),
            ResourceService.GetString("SettingsPage_CrashClear_Confirm")))
            return;

        await Task.Run(LogService.DeleteAllLogFiles);
        await RefreshCrashLogsAsync();
        ShowSettingsFeedback(HasCrashArtifacts ? "SettingsPage_CrashClear_Partial" : "SettingsPage_CrashClear_Completed",
            HasCrashArtifacts ? InAppBannerSeverity.Warning : InAppBannerSeverity.Informational);
    }

    [RelayCommand]
    private void OpenIssueFeedback() =>
        _ = FilePickerService.Instance.OpenUriAsync("https://github.com/LengxiQwQ/live-photo-box/issues");

    private static string? ResolveLatestCrashArtifactPathOnBackgroundThread()
    {
        if (!string.IsNullOrWhiteSpace(LogService.PreviousLogPath) && File.Exists(LogService.PreviousLogPath))
            return LogService.PreviousLogPath;

        string? current = LogService.CurrentLogPath;
        if (current != null && Directory.Exists(LogService.LogDirectory))
        {
            try
            {
                string? newest = Directory.GetFiles(LogService.LogDirectory, "app-*.log")
                    .Where(f => !string.Equals(f, current, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(File.GetLastWriteTimeUtc)
                    .FirstOrDefault();
                if (newest != null) return newest;
            }
            catch { }
        }

        string? latestDump = current == null ? null : LogService.GetLatestDumpPath();
        return !string.IsNullOrWhiteSpace(latestDump) && File.Exists(latestDump)
            ? latestDump
            : null;
    }
}
