using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Controls;
using FluentAvalonia.UI.Windowing;
using FluentIcons.Common;
using FluentSymbolIconSource = FluentIcons.Avalonia.Fluent.SymbolIconSource;
using LivePhotoBox.Controls;
using LivePhotoBox.Media;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using LivePhotoBox.ViewModels;

namespace LivePhotoBox.Views;

public partial class MainWindow : FAAppWindow
{
    private const double DefaultWindowWidth = WindowLayoutMemoryService.DefaultWindowWidth;
    private const double DefaultWindowHeight = WindowLayoutMemoryService.DefaultWindowHeight;
    private const double NavCompactThresholdWidth = 1008;
    private const string WndKeyW = WindowLayoutMemoryService.WndKeyWidth;
    private const string WndKeyH = WindowLayoutMemoryService.WndKeyHeight;
    private const string WndKeyMax = WindowLayoutMemoryService.WndKeyMaximized;
    private const string NavPaneKey = WindowLayoutMemoryService.NavPaneOpenKey;

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_LAYERED = 0x80000;
    private const uint LWA_ALPHA = 0x2;
    private const int SW_SHOWNORMAL = 1;
    private const int SW_SHOWMINIMIZED = 2;
    private const int SW_MAXIMIZE = 3;
    private const int SW_RESTORE = 9;
    private const int WPF_RESTORETOMAXIMIZED = 0x0002;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPLACEMENT
    {
        public int Length;
        public int Flags;
        public int ShowCmd;
        public POINT MinPosition;
        public POINT MaxPosition;
        public RECT NormalPosition;
    }

    private const uint RDW_INVALIDATE = 0x0001;
    private const uint RDW_ERASE = 0x0004;
    private const uint RDW_ALLCHILDREN = 0x0080;
    private const uint RDW_FRAME = 0x0400;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern nint GetWindowLongPtr(nint hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern nint SetWindowLongPtr(nint hWnd, int nIndex, nint dwNewLong);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RedrawWindow(nint hWnd, nint lprcUpdate, nint hrgnUpdate, uint flags);

    [DllImport("user32.dll")]
    private static extern bool SetLayeredWindowAttributes(nint hwnd, uint crKey, byte bAlpha, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsZoomed(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowPlacement(nint hWnd, ref WINDOWPLACEMENT lpwndpl);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPlacement(nint hWnd, [In] ref WINDOWPLACEMENT lpwndpl);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    private readonly SettingsViewModel _settings = SettingsViewModel.Instance;
    private HomePage? _homePage;
    private HistoryPage? _historyPage;
    private SettingsPage? _settingsPage;
    private AboutPage? _aboutPage;
    private EditPage? _editPage;
    private SplitPage? _splitPage;
    private MergePage? _mergePage;
    private RepairPage? _repairPage;
    private string _activeTag = "Home";

    private Size _lastNormalSize = new(DefaultWindowWidth, DefaultWindowHeight);
    private bool _userPreferredPaneOpen = true;
    private bool _wasAboveNavCompactThreshold = true;
    private bool _isUpdatingPaneProgrammatically;
    private bool _isWindowOpened;
    private global::Avalonia.Animation.IPageTransition? _configuredPageTransition;
    internal bool CanInstallUpdate => _editPage?.ViewModel.IsDraftDirty != true &&
        _editPage?.ViewModel.IsExportInProgress != true && !BatchWorkCoordinator.Instance.IsAnyWorkbenchBusy;
    private bool _skipLayoutSaveOnClose;
    private bool _isOffscreenAuditMode;
    private bool _isCloseConfirmationOpen;
    private bool _pendingRestartOnClose;
    private bool _uiResourcesCleaned;
    private readonly Queue<InAppBannerMessage> _bannerQueue = new();
    private DispatcherTimer? _bannerDismissTimer;
    private int _bannerGeneration;
    private CancellationTokenSource? _dropScanCts;

    public MainWindow() : this(isOffscreenAuditMode: false)
    {
    }

    internal MainWindow(bool isOffscreenAuditMode)
    {
        _isOffscreenAuditMode = isOffscreenAuditMode;
        if (isOffscreenAuditMode)
            _skipLayoutSaveOnClose = true;

        InitializeComponent();
        RenderOptions.SetBitmapInterpolationMode(this, global::Avalonia.Media.Imaging.BitmapInterpolationMode.MediumQuality);

        // Configure native Win11 custom title bar with Snap Layouts
        TitleBar.ExtendsContentIntoTitleBar = true;
        TitleBar.Height = 36;

        try
        {
            using Stream icoStream = AssetLoader.Open(new Uri("avares://LivePhotoBox/Assets/Icons/AppIcon.ico"));
            ((Window)this).Icon = new WindowIcon(icoStream);
            using Stream pngStream = AssetLoader.Open(new Uri("avares://LivePhotoBox/Assets/Icons/AppIcon-2D-Translucence.png"));
            Icon = new global::Avalonia.Media.Imaging.Bitmap(pngStream);
        }
        catch
        {
            // Optional icon resource.
        }

        // Attach host window to base UI services
        DialogService.Instance.AttachHostWindow(this);
        FilePickerService.Instance.AttachHostWindow(this);

        // Restore NavView pane preference before first render
        _userPreferredPaneOpen = WindowLayoutMemoryService.ReadSaved(NavPaneKey, true);
        NavHistoryItem.IsVisible = _settings.IsHistoryPageVisible;

        // Wire drag-drop handlers
        AddHandler(DragDrop.DragEnterEvent, OnWindowDragEnter);
        AddHandler(DragDrop.DragOverEvent, OnWindowDragOver, handledEventsToo: true);
        AddHandler(DragDrop.DragLeaveEvent, OnWindowDragLeave);
        AddHandler(DragDrop.DropEvent, OnWindowDrop);

        // Wire keyboard shortcuts (Ctrl+, for Settings)
        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, OnWindowKeyUp, RoutingStrategies.Tunnel);

        // Wire Settings & Notification events
        _settings.PropertyChanged += OnSettingsPropertyChanged;
        _settings.SettingsRestored += OnSettingsRestored;
        _settings.RequestNavigateToHistory += OnRequestNavigateToHistory;
        _settings.RequestRestartApplication += OnRequestRestart;
        _settings.RequestResetWindowLayout += OnRequestResetLayout;
        NotificationService.Instance.InAppBannerRequested += ShowInAppBanner;
        NotificationService.Instance.SystemNotificationActivated += OnSystemNotificationActivated;
        LocalizationService.Instance.LanguageChanged += OnLanguageChanged;
        ActualThemeVariantChanged += (_, _) => ApplyBackdrop();
        Activated += (_, _) =>
        {
            LpbSystemMotion.InvalidateCache();
            AppTitleBar.Opacity = 1.0;
        };
        Deactivated += (_, _) =>
        {
            AppTitleBar.Opacity = 0.56;
            _editPage?.ReleaseHeldShortcuts();
        };
        InAppNotificationBar.Closed += OnInAppBannerClosed;
        InAppNotificationBar.PointerEntered += (_, _) => _bannerDismissTimer?.Stop();
        InAppNotificationBar.PointerExited += (_, _) =>
        {
            if (InAppNotificationBar.IsOpen)
                _bannerDismissTimer?.Start();
        };

        Resized += OnWindowResized;
        Opened += OnWindowOpened;
        Closing += OnWindowClosing;
        Closed += OnWindowClosed;

        RestoreWindowLayout();
        ApplyBackdrop();
        UpdateLocalizedShellChrome();
        NavView.TemplateApplied += (_, e) =>
        {
            // In Left mode FluentAvalonia applies CompactInline and the pane lengths
            // after first measure. Avoid laying out home with the default 320/0 widths.
            if (NavView.PaneDisplayMode == FANavigationViewPaneDisplayMode.Left &&
                e.NameScope.Find<SplitView>("RootSplitView") is { } split)
            {
                split.SetCurrentValue(SplitView.OpenPaneLengthProperty, NavView.OpenPaneLength);
                split.SetCurrentValue(SplitView.CompactPaneLengthProperty, NavView.CompactPaneLength);
                split.SetCurrentValue(SplitView.DisplayModeProperty, SplitViewDisplayMode.CompactInline);
            }
            UpdateSettingsItemLabel();
        };

        // Keep PageTransition disabled until after the first frame is presented so
        // TransitioningContentControl never plays a cold-start +8px entrance twitch.
        _configuredPageTransition = PageHost.PageTransition;
        PageHost.PageTransition = null;
        NavigateToTag("Home");
        ApplyResponsiveNavPane(Width);
    }

    private void OnWindowOpened(object? sender, EventArgs e)
    {
        nint? hwnd = TryGetPlatformHandle()?.Handle;
        if (hwnd is { } handle && handle != nint.Zero)
            NotificationService.Instance.SetWindowHandle(handle);

        if (!_isOffscreenAuditMode && WindowState == WindowState.Normal)
        {
            // Only adjust position after show if the window landed significantly off-center
            // (e.g. cross-DPI launch), avoiding a visible 7-14px post-show twitch from Win11 invisible borders.
            CenterWindowOnActiveWorkArea(hwnd ?? nint.Zero, onlyIfSignificantlyOff: true);
        }
        else if (!_isOffscreenAuditMode && WindowState == WindowState.Maximized && hwnd is { } maxHandle && maxHandle != nint.Zero)
        {
            EnsureMaximizedNormalPositionCentered(maxHandle);
        }

        ApplyResponsiveNavPane(ClientSize.Width > 0 ? ClientSize.Width : Width);
        _isWindowOpened = true;
        ApplyWindowOpacity();
        UpdateSettingsItemLabel();

        if (!_isOffscreenAuditMode)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_isOffscreenAuditMode)
                    return;

                bool needsMicaRetry = _settings.BackdropIndex == 0 && ActualTransparencyLevel != WindowTransparencyLevel.Mica;
                bool needsAcrylicRetry = _settings.BackdropIndex == 1 && ActualTransparencyLevel != WindowTransparencyLevel.AcrylicBlur;
                if (needsMicaRetry || needsAcrylicRetry)
                    ApplyBackdrop();
            }, DispatcherPriority.Loaded);
        }

        if (!_isOffscreenAuditMode && _configuredPageTransition != null)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!_isOffscreenAuditMode && PageHost.PageTransition == null)
                    PageHost.PageTransition = _configuredPageTransition;
            }, DispatcherPriority.Background);
        }
    }

    private void OnWindowResized(object? sender, WindowResizedEventArgs e)
    {
        ApplyResponsiveNavPane(e.ClientSize.Width);

        nint hwnd = TryGetPlatformHandle()?.Handle ?? nint.Zero;
        bool isNativeNormal = hwnd == nint.Zero || (!IsZoomed(hwnd) && !IsIconic(hwnd));
        if (WindowState == WindowState.Normal &&
            isNativeNormal &&
            e.ClientSize.Width >= MinWidth &&
            e.ClientSize.Height >= MinHeight)
        {
            _lastNormalSize = e.ClientSize;
        }
    }

    private void OnRequestNavigateToHistory(object? sender, EventArgs e) => NavigateToTag("History");
    private void OnRequestRestart(object? sender, EventArgs e) => RestartApplication(skipLayoutSave: false);
    private void OnRequestResetLayout(object? sender, EventArgs e) => RestartApplication(skipLayoutSave: true);
    private void OnLanguageChanged(object? sender, string language) => UpdateLocalizedShellChrome();

    private void OnSettingsRestored(object? sender, EventArgs e)
    {
        _repairPage?.ViewModel.RestoreOutputMode();
        if (_isOffscreenAuditMode) return;
        _userPreferredPaneOpen = true;
        _lastNormalSize = new Size(DefaultWindowWidth, DefaultWindowHeight);
        if (WindowState == WindowState.Maximized)
            WindowState = WindowState.Normal;
        Width = DefaultWindowWidth;
        Height = DefaultWindowHeight;
        ApplyResponsiveNavPane(DefaultWindowWidth);
        if (_editPage != null)
            _editPage.ViewModel.IsInspectorOpen = true;
        CenterWindowOnActiveWorkArea(TryGetPlatformHandle()?.Handle ?? nint.Zero);
    }

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_isOffscreenAuditMode)
            return;

        if (ApplicationShutdown.ReadyToClose)
            return;

        // Defer close so we can confirm unsaved edits / drain active batch jobs cleanly
        e.Cancel = true;

        if (ApplicationShutdown.IsShuttingDown || _isCloseConfirmationOpen)
            return;

        if (e.CloseReason == WindowCloseReason.OSShutdown)
        {
            BeginWindowShutdown();
            return;
        }

        bool hasDirtyDraft = _editPage?.ViewModel.IsDraftDirty == true;
        bool isEditExporting = _editPage?.ViewModel.IsExportInProgress == true;
        bool isBatchBusy = BatchWorkCoordinator.Instance.IsAnyWorkbenchBusy;

        if (hasDirtyDraft || isEditExporting || isBatchBusy)
        {
            _ = ConfirmAndBeginShutdownAsync(hasDirtyDraft, isEditExporting || isBatchBusy);
            return;
        }

        BeginWindowShutdown();
    }

    private void BeginWindowShutdown()
    {
        if (_skipLayoutSaveOnClose)
            WindowLayoutMemoryService.ResetAllSavedLayoutKeys();

        ApplicationShutdown.BeginShutdown(
            this,
            skipLayoutSave: _skipLayoutSaveOnClose,
            restartAfterDrain: _pendingRestartOnClose,
            saveLayoutAction: SaveWindowLayout,
            cleanupUiResourcesAction: CleanupWindowResources);
    }

    private async Task ConfirmAndBeginShutdownAsync(bool hasDirtyDraft, bool hasActiveWork)
    {
        _isCloseConfirmationOpen = true;
        try
        {
            string title = ResourceService.GetString(_pendingRestartOnClose
                ? "MainWindow_RestartUnsavedTitle"
                : "MainWindow_CloseUnsavedTitle");

            string message;
            if (hasDirtyDraft && hasActiveWork)
            {
                message = ResourceService.GetString("MainWindow_CloseUnsavedAndBusyBody");
            }
            else if (hasDirtyDraft)
            {
                message = ResourceService.GetString("MainWindow_CloseUnsavedBody");
            }
            else
            {
                message = ResourceService.GetString("MainWindow_CloseActiveWorkBody");
            }

            bool confirmed = await DialogService.Instance.ShowConfirmAsync(
                title,
                message,
                primaryText: ResourceService.GetString("MainWindow_CloseUnsavedConfirm"),
                closeText: ResourceService.GetString("MainWindow_CloseUnsavedCancel"));
            if (!confirmed)
            {
                _pendingRestartOnClose = false;
                _skipLayoutSaveOnClose = false;
                return;
            }

            BeginWindowShutdown();
        }
        finally
        {
            _isCloseConfirmationOpen = false;
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        if (!ApplicationShutdown.IsShuttingDown)
            CleanupWindowResources();
        if (_isOffscreenAuditMode)
        {
            BatchWorkCoordinator.Instance.RequestStopAll();
        }
    }

    private void CleanupWindowResources()
    {
        if (_uiResourcesCleaned)
            return;
        _uiResourcesCleaned = true;

        _bannerDismissTimer?.Stop();
        _bannerDismissTimer = null;
        _bannerQueue.Clear();

        _dropScanCts?.Cancel();
        _dropScanCts?.Dispose();
        _dropScanCts = null;

        _settings.PropertyChanged -= OnSettingsPropertyChanged;
        _settings.SettingsRestored -= OnSettingsRestored;
        _settings.RequestNavigateToHistory -= OnRequestNavigateToHistory;
        _settings.RequestRestartApplication -= OnRequestRestart;
        _settings.RequestResetWindowLayout -= OnRequestResetLayout;
        LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;
        NotificationService.Instance.InAppBannerRequested -= ShowInAppBanner;
        NotificationService.Instance.SystemNotificationActivated -= OnSystemNotificationActivated;

        if (_editPage != null)
        {
            _editPage.ViewModel.PropertyChanged -= OnEditViewModelPropertyChanged;
            _editPage.CleanupResources();
        }
        GlobalLightbox.Close();
        ThumbnailCacheService.Instance.AdvanceGeneration();
        ThumbnailCacheService.Instance.Clear();
        LiveMediaSourceResolver.CleanupSessionTempFiles();
        PreviewTempFiles.ClearCurrentSession();
    }

    // ── Single-instance activation & external file/folder routing ──

    public void HandleExternalActivation(string[] args)
    {
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;

        Activate();
        nint? hwnd = TryGetPlatformHandle()?.Handle;
        if (hwnd is { } handle && handle != nint.Zero)
        {
            ShowWindow(handle, SW_RESTORE);
            SetForegroundWindow(handle);
        }

        string[] paths = args
            .Where(a => !string.IsNullOrWhiteSpace(a) && !a.StartsWith("--", StringComparison.Ordinal))
            .Where(a => File.Exists(a) || Directory.Exists(a))
            .ToArray();

        if (paths.Length > 0)
            RouteDroppedPaths(paths);
    }

    // ── Navigation ────────────────────────────────────────────────

    private void OnNavPaneOpened(FANavigationView sender, EventArgs args)
    {
        if (!_isWindowOpened || _isUpdatingPaneProgrammatically || _isOffscreenAuditMode) return;
        double effectiveWidth = ClientSize.Width > 0 ? ClientSize.Width : Width;
        if (effectiveWidth < NavCompactThresholdWidth) return;
        _userPreferredPaneOpen = true;
        if (_settings.IsRememberWindowLayout)
            AppSettingsService.SetValue(NavPaneKey, true);
    }

    private void OnNavPaneClosed(FANavigationView sender, EventArgs args)
    {
        if (!_isWindowOpened || _isUpdatingPaneProgrammatically || _isOffscreenAuditMode) return;
        double effectiveWidth = ClientSize.Width > 0 ? ClientSize.Width : Width;
        if (effectiveWidth < NavCompactThresholdWidth) return;
        _userPreferredPaneOpen = false;
        if (_settings.IsRememberWindowLayout)
            AppSettingsService.SetValue(NavPaneKey, false);
    }

    internal void ApplyResponsiveNavPane(double windowWidth)
    {
        bool isWide = windowWidth >= NavCompactThresholdWidth;
        if (_isWindowOpened && !isWide && !_wasAboveNavCompactThreshold && NavView.IsPaneOpen)
        {
            // User manually opened the pane in narrow mode; don't slam it shut on minor narrow resizes.
            return;
        }
        _wasAboveNavCompactThreshold = isWide;

        bool shouldOpen = isWide && _userPreferredPaneOpen;
        if (NavView.IsPaneOpen == shouldOpen)
            return;

        _isUpdatingPaneProgrammatically = true;
        try
        {
            NavView.IsPaneOpen = shouldOpen;
        }
        finally
        {
            _isUpdatingPaneProgrammatically = false;
        }
    }

    private bool _isUpdatingNavSelectionProgrammatically;

    private void OnNavSelectionChanged(object? sender, FANavigationViewSelectionChangedEventArgs e)
    {
        if (_isUpdatingNavSelectionProgrammatically) return;
        if (e.IsSettingsSelected)
        {
            ShowPageForTag("Settings");
            return;
        }

        if (e.SelectedItem is FANavigationViewItem { Tag: string tag })
            ShowPageForTag(tag);
    }

    public void NavigateToTag(string tag)
    {
        if (string.Equals(tag, "Settings", StringComparison.OrdinalIgnoreCase))
        {
            if (NavView.SettingsItem != null)
            {
                _isUpdatingNavSelectionProgrammatically = true;
                try { NavView.SelectedItem = NavView.SettingsItem; }
                finally { _isUpdatingNavSelectionProgrammatically = false; }
            }
            ShowPageForTag("Settings");
            return;
        }

        FANavigationViewItem? match = NavView.MenuItems
            .Concat(NavView.FooterMenuItems)
            .OfType<FANavigationViewItem>()
            .FirstOrDefault(item => string.Equals(item.Tag as string, tag, StringComparison.OrdinalIgnoreCase));

        if (match != null)
        {
            _isUpdatingNavSelectionProgrammatically = true;
            try { NavView.SelectedItem = match.IsVisible ? match : null; }
            finally { _isUpdatingNavSelectionProgrammatically = false; }
        }

        ShowPageForTag(tag);
    }

    private void ShowPageForTag(string tag)
    {
        // Pause EditPage video and release held shortcuts when navigating away so audio/compare state never sticks.
        if (string.Equals(_activeTag, "Edit", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(tag, "Edit", StringComparison.OrdinalIgnoreCase))
        {
            _editPage?.ReleaseHeldShortcuts();
            _editPage?.PauseIfPlaying();
        }

        _activeTag = tag;
        LogService.Info($"Navigate: {tag}", LogSource.UI);

        Control nextPage = tag switch
        {
            "Home" => GetOrCreateHomePage(),
            "Edit" => GetOrCreateEditPage(),
            "History" => GetOrCreateHistoryPage(),
            "Settings" => GetOrCreateSettingsPage(),
            "About" => GetOrCreateAboutPage(),
            "Split" => GetOrCreateSplitPage(),
            "Merge" => GetOrCreateMergePage(),
            "Repair" => GetOrCreateRepairPage(),
            _ => GetOrCreateHomePage()
        };

        if (!ReferenceEquals(PageHost.Content, nextPage))
        {
            // Detach a cached page if TransitioningContentControl still holds it as an outgoing
            // presenter child during rapid A->B->A switching, preventing InvalidOperationException.
            if (nextPage.Parent is ContentPresenter oldPresenter)
                oldPresenter.Content = null;
            else if (nextPage.Parent is ContentControl oldHost)
                oldHost.Content = null;
            if (nextPage.GetVisualParent() is ContentPresenter visualPresenter)
                visualPresenter.Content = null;
            else if (nextPage.GetVisualParent() is ContentControl visualHost)
                visualHost.Content = null;
            PageHost.Content = nextPage;
        }

        if (string.Equals(tag, "History", StringComparison.OrdinalIgnoreCase))
            _historyPage?.ViewModel.RefreshProductHistory();

        UpdateTitleBarDocumentState();
        UpdateNavPaneVisibilityForEditMaximize();
    }

    private HomePage GetOrCreateHomePage()
    {
        if (_homePage == null)
        {
            _homePage = new HomePage();
            _homePage.ViewModel.RequestNavigateToTag += (_, tag) => NavigateToTag(tag);
        }
        return _homePage;
    }

    private HistoryPage GetOrCreateHistoryPage() => _historyPage ??= new HistoryPage();

    private SettingsPage GetOrCreateSettingsPage() => _settingsPage ??= new SettingsPage();

    private AboutPage GetOrCreateAboutPage() => _aboutPage ??= new AboutPage();

    private EditPage GetOrCreateEditPage()
    {
        if (_editPage == null)
        {
            _editPage = new EditPage();
            _editPage.ViewModel.PropertyChanged += OnEditViewModelPropertyChanged;
        }
        return _editPage;
    }

    private void OnEditViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(EditViewModel.CurrentDocument)
            or nameof(EditViewModel.HasDocument)
            or nameof(EditViewModel.FullPhotoFileName)
            or nameof(EditViewModel.IsDraftDirty))
        {
            UpdateTitleBarDocumentState();
        }
        else if (e.PropertyName == nameof(EditViewModel.IsCanvasMaximized))
        {
            UpdateNavPaneVisibilityForEditMaximize();
        }
    }

    private void UpdateNavPaneVisibilityForEditMaximize()
    {
        bool hideNavPane = string.Equals(_activeTag, "Edit", StringComparison.OrdinalIgnoreCase)
                           && _editPage?.ViewModel.IsCanvasMaximized == true;
        NavView.IsPaneVisible = !hideNavPane;
    }

    private void UpdateTitleBarDocumentState()
    {
        string baseTitle = ResourceService.GetString("MainWindow_Title.Text");
        if (string.IsNullOrWhiteSpace(baseTitle) || baseTitle == "MainWindow_Title.Text")
            baseTitle = "Live Photo Box";

        bool showDoc = string.Equals(_activeTag, "Edit", StringComparison.OrdinalIgnoreCase)
                       && _editPage?.ViewModel is { HasDocument: true } vm
                       && !string.IsNullOrWhiteSpace(vm.FullPhotoFileName);

        if (showDoc && _editPage?.ViewModel is { } editVm)
        {
            TitleBarDocumentText.Text = editVm.FullPhotoFileName;
            TitleBarDirtyDot.IsVisible = editVm.IsDraftDirty;
            TitleBarDocumentHost.IsVisible = true;
            Title = $"{(editVm.IsDraftDirty ? "● " : string.Empty)}{editVm.FullPhotoFileName} — {baseTitle}";
        }
        else
        {
            TitleBarDocumentHost.IsVisible = false;
            TitleBarDirtyDot.IsVisible = false;
            TitleBarDocumentText.Text = string.Empty;
            Title = baseTitle;
        }
    }

    private SplitPage GetOrCreateSplitPage()
    {
        if (_splitPage == null)
        {
            _splitPage = new SplitPage();
            _splitPage.RequestOpenLightbox += (items, index) => GlobalLightbox.ShowAsync(items, index);
            _splitPage.RequestNavigateToTag += (_, tag) => NavigateToTag(tag);
        }
        return _splitPage;
    }

    private MergePage GetOrCreateMergePage()
    {
        if (_mergePage == null)
        {
            _mergePage = new MergePage();
            _mergePage.RequestOpenLightbox += (items, index) => GlobalLightbox.ShowAsync(items, index);
            _mergePage.RequestNavigateToTag += (_, tag) => NavigateToTag(tag);
        }
        return _mergePage;
    }

    private RepairPage GetOrCreateRepairPage()
    {
        if (_repairPage == null)
        {
            _repairPage = new RepairPage();
            _repairPage.RequestOpenLightbox += (items, index) => GlobalLightbox.ShowAsync(items, index);
            _repairPage.RequestNavigateToTag += (_, tag) => NavigateToTag(tag);
        }
        return _repairPage;
    }

    public Task OpenLightboxAsync(IReadOnlyList<LightboxItem> items, int startIndex = 0)
    {
        _editPage?.ReleaseHeldShortcuts();
        return GlobalLightbox.ShowAsync(items, startIndex);
    }

    /// <summary>
    /// Prepares this window instance for offscreen --ui-audit rendering without stealing focus,
    /// appearing on screen, or overwriting the user's saved window geometry.
    /// </summary>
    internal void EnableOffscreenAuditMode()
    {
        _isOffscreenAuditMode = true;
        _skipLayoutSaveOnClose = true;
        PageHost.PageTransition = null;
        GlobalLightbox.SuppressTransitions = true;
        AcrylicBackdropLayer.IsVisible = false;
        ShowActivated = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        WindowState = WindowState.Normal;
        Position = new PixelPoint(-20000, -20000);
    }

    // ── Theme, Backdrop, Opacity & Language Sync ──────────────────

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(SettingsViewModel.ElementTheme):
                App.ApplyThemeIndex(_settings.ElementTheme);
                break;
            case nameof(SettingsViewModel.BackdropIndex):
                ApplyBackdrop();
                break;
            case nameof(SettingsViewModel.AcrylicTintOpacity):
                ApplyAcrylicTintFastPath(_settings.AcrylicTintOpacity);
                break;
            case nameof(SettingsViewModel.WindowOpacity):
                ApplyWindowOpacity();
                break;
            case nameof(SettingsViewModel.IsHistoryPageVisible):
                NavHistoryItem.IsVisible = _settings.IsHistoryPageVisible;
                break;
        }
    }

    private void ApplyAcrylicTintFastPath(double acrylicTintOpacity)
    {
        if (_isOffscreenAuditMode || _settings.BackdropIndex != 1 || !AcrylicBackdropLayer.IsVisible)
        {
            ApplyBackdrop();
            return;
        }

        if (AcrylicBackdropLayer.Material is { } mat)
        {
            mat.TintOpacity = Math.Clamp(acrylicTintOpacity, 0.0, 1.0);
            AcrylicBackdropLayer.Opacity = AcrylicBackdropLayer.Opacity >= 1.0 ? 0.9999 : 1.0;
            AcrylicBackdropLayer.InvalidateVisual();
        }
    }

    private void ApplyBackdrop() =>
        ApplyBackdropCore(_settings.BackdropIndex, _settings.AcrylicTintOpacity);

    internal void ApplyBackdropCore(int idx, double acrylicTintOpacity, bool ignoreAuditGuard = false)
    {
        if (_isOffscreenAuditMode && !ignoreAuditGuard)
        {
            AcrylicBackdropLayer.IsVisible = false;
            return;
        }

        bool isDark = ActualThemeVariant == ThemeVariant.Dark;

        switch (idx)
        {
            case 0: // Mica (official Avalonia WindowTransparencyLevel.Mica)
                TransparencyLevelHint = [WindowTransparencyLevel.Mica, WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.None];
                Background = Brushes.Transparent;
                AcrylicBackdropLayer.IsVisible = false;
                InvalidateVisual();
                break;

            case 1: // Acrylic (official Avalonia WindowTransparencyLevel.AcrylicBlur + ExperimentalAcrylicMaterial)
            {
                TransparencyLevelHint = [WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.Blur, WindowTransparencyLevel.None];
                Background = Brushes.Transparent;
                if (AcrylicBackdropLayer.Material is { } mat)
                {
                    mat.BackgroundSource = AcrylicBackgroundSource.Digger;
                    mat.TintColor = isDark ? Color.FromRgb(0x00, 0x00, 0x00) : Color.FromRgb(0xFF, 0xFF, 0xFF);
                    mat.TintOpacity = Math.Clamp(acrylicTintOpacity, 0.0, 1.0);
                    mat.FallbackColor = isDark ? Color.FromRgb(0x1C, 0x1D, 0x20) : Color.FromRgb(0xF2, 0xF4, 0xF8);
                }
                AcrylicBackdropLayer.IsVisible = true;
                // Avalonia 12's ServerCompositionExperimentalAcrylicVisual.set_Material does not always dirty its full bounds;
                // toggling a sub-1/255 opacity delta + InvalidateVisual forces full-window compositor damage in the same batch.
                AcrylicBackdropLayer.Opacity = AcrylicBackdropLayer.Opacity >= 1.0 ? 0.9999 : 1.0;
                AcrylicBackdropLayer.InvalidateVisual();
                break;
            }

            default: // None (official opaque solid background)
                TransparencyLevelHint = [WindowTransparencyLevel.None];
                AcrylicBackdropLayer.IsVisible = false;
                if (Application.Current?.TryGetResource("LpbMicaBrush", ActualThemeVariant, out object? res) == true && res is IBrush b)
                    Background = b;
                InvalidateVisual();
                break;
        }
    }

    internal (WindowTransparencyLevel ActualLevel, IReadOnlyList<WindowTransparencyLevel> Hints, bool AcrylicLayerVisible, double TintOpacity) GetBackdropStateForDiagnostics()
    {
        double tintOpacity = AcrylicBackdropLayer.Material is { } mat ? mat.TintOpacity : 0.0;
        return (ActualTransparencyLevel, TransparencyLevelHint, AcrylicBackdropLayer.IsVisible, tintOpacity);
    }

    private void ApplyWindowOpacity()
    {
        nint? hwnd = TryGetPlatformHandle()?.Handle;
        if (hwnd is not { } handle || handle == nint.Zero) return;

        double opacity = Math.Clamp(_settings.WindowOpacity, 0.35, 1.0);
        nint exStyle = GetWindowLongPtr(handle, GWL_EXSTYLE);
        if (opacity >= 0.999)
        {
            if ((exStyle & WS_EX_LAYERED) != 0)
            {
                SetLayeredWindowAttributes(handle, 0, 255, LWA_ALPHA);
                SetWindowLongPtr(handle, GWL_EXSTYLE, exStyle & ~((nint)WS_EX_LAYERED));
                RedrawWindow(handle, nint.Zero, nint.Zero, RDW_ERASE | RDW_INVALIDATE | RDW_FRAME | RDW_ALLCHILDREN);
            }
        }
        else
        {
            if ((exStyle & WS_EX_LAYERED) == 0)
                SetWindowLongPtr(handle, GWL_EXSTYLE, exStyle | WS_EX_LAYERED);
            byte alpha = (byte)Math.Clamp((int)Math.Round(opacity * 255), 89, 255);
            SetLayeredWindowAttributes(handle, 0, alpha, LWA_ALPHA);
        }
    }

    private void UpdateLocalizedShellChrome()
    {
        DragDropOverlayText.Text = ResourceService.GetString("MainWindow_DropOverlayHint");
        UpdateSettingsItemLabel();
        UpdateTitleBarDocumentState();
        UpdateNavPaneVisibilityForEditMaximize();
    }

    private void UpdateSettingsItemLabel()
    {
        if (NavView.SettingsItem is FANavigationViewItem settingsItem)
        {
            settingsItem.Content = ResourceService.GetString("Nav_Settings");
            if (settingsItem.IconSource is not FluentSymbolIconSource)
                settingsItem.IconSource = new FluentSymbolIconSource { Symbol = Symbol.Settings, FontSize = 16 };
        }
    }

    // ── Keyboard Shortcuts ────────────────────────────────────────

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (GlobalLightbox.IsOpen)
        {
            GlobalLightbox.HandleWindowKeyDown(e);
            if (e.Handled)
                return;
        }

        if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.OemComma)
        {
            NavigateToTag("Settings");
            e.Handled = true;
            return;
        }

        if (string.Equals(_activeTag, "Edit", StringComparison.OrdinalIgnoreCase))
        {
            _editPage?.HandleWindowKeyDown(e);
        }
    }

    private void OnWindowKeyUp(object? sender, KeyEventArgs e)
    {
        if (!GlobalLightbox.IsOpen && string.Equals(_activeTag, "Edit", StringComparison.OrdinalIgnoreCase))
        {
            _editPage?.HandleWindowKeyUp(e);
        }
    }

    // ── Drag & Drop Entry ─────────────────────────────────────────

    private bool IsEditPageActive => string.Equals(_activeTag, "Edit", StringComparison.OrdinalIgnoreCase);

    private void HideDragDropOverlay()
    {
        DragDropOverlay.Opacity = 0.0;
        DragDropOverlay.IsVisible = false;
    }

    private void OnWindowDragEnter(object? sender, DragEventArgs e)
    {
        if (IsEditPageActive)
        {
            // EditPage owns its own stage/slot/timeline visuals; never flash the full-window overlay here.
            HideDragDropOverlay();
            if (!e.Handled)
            {
                e.DragEffects = (_editPage?.ViewModel.HasDocument != true && HasFileDrop(e))
                    ? DragDropEffects.Copy
                    : DragDropEffects.None;
            }
            return;
        }

        if (HasFileDrop(e))
        {
            e.DragEffects = DragDropEffects.Copy;
            DragDropOverlay.IsVisible = true;
            DragDropOverlay.Opacity = 1.0;
        }
        else
        {
            HideDragDropOverlay();
            e.DragEffects = DragDropEffects.None;
        }
    }

    private void OnWindowDragOver(object? sender, DragEventArgs e)
    {
        if (e.Handled || IsEditPageActive)
        {
            HideDragDropOverlay();
            if (!e.Handled)
            {
                e.DragEffects = (_editPage?.ViewModel.HasDocument != true && HasFileDrop(e))
                    ? DragDropEffects.Copy
                    : DragDropEffects.None;
            }
            return;
        }

        if (HasFileDrop(e))
        {
            e.DragEffects = DragDropEffects.Copy;
            DragDropOverlay.IsVisible = true;
            DragDropOverlay.Opacity = 1.0;
        }
        else
        {
            HideDragDropOverlay();
            e.DragEffects = DragDropEffects.None;
        }
    }

    private void OnWindowDragLeave(object? sender, DragEventArgs e)
    {
        HideDragDropOverlay();
    }

    private void OnWindowDrop(object? sender, DragEventArgs e)
    {
        HideDragDropOverlay();
        if (e.Handled)
            return;

        // When EditPage has an open document, non-target window chrome must never hijack or replace it.
        if (IsEditPageActive && _editPage?.ViewModel.HasDocument == true)
            return;

        IStorageItem[]? items = e.DataTransfer.TryGetFiles();
        if (items == null || items.Length == 0) return;

        string[] paths = items
            .Select(i => i.TryGetLocalPath())
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Cast<string>()
            .ToArray();

        if (paths.Length > 0)
            RouteDroppedPaths(paths);
    }

    private static bool HasFileDrop(DragEventArgs e)
    {
        IStorageItem[]? files = e.DataTransfer.TryGetFiles();
        if (files is not { Length: > 0 })
            return false;

        foreach (IStorageItem item in files)
        {
            string? path = item.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(path))
                continue;
            if (Directory.Exists(path) || EditOpenPipeline.IsSupportedMedia(Path.GetExtension(path)))
                return true;
        }

        return false;
    }

    private void RouteDroppedPaths(string[] paths)
    {
        if (string.Equals(_activeTag, "Split", StringComparison.OrdinalIgnoreCase))
        {
            _ = GetOrCreateSplitPage().ImportDroppedPathsAsync(paths);
            return;
        }
        if (string.Equals(_activeTag, "Merge", StringComparison.OrdinalIgnoreCase))
        {
            _ = GetOrCreateMergePage().ImportDroppedPathsAsync(paths);
            return;
        }
        if (string.Equals(_activeTag, "Repair", StringComparison.OrdinalIgnoreCase))
        {
            string? droppedDir = paths.FirstOrDefault(Directory.Exists);
            if (!string.IsNullOrWhiteSpace(droppedDir))
            {
                GetOrCreateRepairPage().ImportDroppedFolder(droppedDir);
                return;
            }
        }

        string first = paths[0];
        if (Directory.Exists(first))
        {
            if (string.Equals(_activeTag, "History", StringComparison.OrdinalIgnoreCase))
            {
                var hp = GetOrCreateHistoryPage();
                hp.ViewModel.SelectedFolder = first;
                _ = hp.ViewModel.ScanFolderAsync();
                return;
            }

            // Probe directory off the UI thread so large/inaccessible/network folders never freeze the window
            if (string.Equals(_activeTag, "Edit", StringComparison.OrdinalIgnoreCase))
                ObserveDropOpenAsync(GetOrCreateEditPage().OpenExternalFilesAsync(paths));
            else _ = RouteDroppedFolderAsync(first);
            return;
        }

        string[] mediaFiles = paths.Where(IsSupportedMediaFile).ToArray();
        if (mediaFiles.Length > 0)
        {
            NavigateToTag("Edit");
            string summary = mediaFiles.Length == 1
                ? Path.GetFileName(mediaFiles[0])
                : $"{Path.GetFileName(mediaFiles[0])} (+{mediaFiles.Length - 1})";
            _ = OpenDroppedMediaInEditPageAsync(mediaFiles, summary);
        }
    }

    private async Task OpenDroppedMediaInEditPageAsync(string[] mediaFiles, string summary)
    {
        try
        {
            bool opened = await GetOrCreateEditPage().OpenExternalFilesAsync(mediaFiles);
            if (!opened || ApplicationShutdown.IsShuttingDown)
                return;

            ShowInAppBanner(new InAppBannerMessage(
                ResourceService.GetString("Nav_KeyPhoto.Content"),
                summary,
                InAppBannerSeverity.Informational));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            LogService.Warn($"Dropped media open failed: {ex.Message}", source: LogSource.UI);
            if (!ApplicationShutdown.IsShuttingDown)
            {
                ShowInAppBanner(new InAppBannerMessage(
                    ResourceService.GetString("MainWindow_DropOpenFailedTitle"),
                    ex.Message,
                    InAppBannerSeverity.Error));
            }
        }
    }

    private static bool IsSupportedMediaFile(string path) =>
        EditOpenPipeline.IsSupportedMedia(Path.GetExtension(path));

    private async Task RouteDroppedFolderAsync(string folderPath)
    {
        _dropScanCts?.Cancel();
        _dropScanCts?.Dispose();
        var cts = new CancellationTokenSource();
        _dropScanCts = cts;
        CancellationToken ct = cts.Token;

        IReadOnlyList<EditOpenCandidate>? candidates = null;
        string? errorMessage = null;

        try
        {
            candidates = await Task.Run(async () =>
            {
                if (!Directory.Exists(folderPath))
                    return Array.Empty<EditOpenCandidate>();

                // Surface folder access errors explicitly before EditOpenPipeline swallows enumeration errors.
                using var probeEnum = Directory.EnumerateFileSystemEntries(folderPath).GetEnumerator();
                _ = probeEnum.MoveNext();
                ct.ThrowIfCancellationRequested();

                using var pipeline = new EditOpenPipeline();
                return await pipeline.DiscoverCandidatesAsync([folderPath], ct).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            errorMessage = ex.Message;
            LogService.Warn($"Dropped folder scan failed for '{folderPath}': {ex.Message}", source: LogSource.UI);
        }

        if (ct.IsCancellationRequested || ApplicationShutdown.IsShuttingDown)
            return;

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (ct.IsCancellationRequested || ApplicationShutdown.IsShuttingDown)
                return;

            if (!string.IsNullOrWhiteSpace(errorMessage))
            {
                ShowInAppBanner(new InAppBannerMessage(
                    ResourceService.GetString("MainWindow_DropFolderReadFailedTitle"),
                    errorMessage,
                    InAppBannerSeverity.Warning));
                return;
            }

            if (candidates is { Count: > 0 })
            {
                IReadOnlyList<string> pathsToOpen = ResolveDroppedFolderPaths(folderPath, candidates);
                NavigateToTag("Edit");
                ObserveDropOpenAsync(GetOrCreateEditPage().OpenExternalFilesAsync(pathsToOpen));
                return;
            }

            NavigateToTag("History");
            var history = GetOrCreateHistoryPage();
            history.ViewModel.SelectedFolder = folderPath;
            _ = history.ViewModel.ScanFolderAsync();
        });
    }

    private static IReadOnlyList<string> ResolveDroppedFolderPaths(
        string folderPath,
        IReadOnlyList<EditOpenCandidate> candidates)
    {
        if (candidates.Count > 1)
            return [folderPath];

        EditOpenCandidate single = candidates[0];
        if (single.SequenceImagePaths is { Count: >= 2 } sequence)
            return sequence;

        if (!string.IsNullOrWhiteSpace(single.MotionPath))
            return [single.PrimaryPath, single.MotionPath];

        if (!string.IsNullOrWhiteSpace(single.ComposedVideoPath))
            return [single.PrimaryPath, single.ComposedVideoPath];

        return [single.PrimaryPath];
    }

    private static async void ObserveDropOpenAsync(Task task)
    {
        try
        {
            await task;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            LogService.Warn($"Dropped folder open failed: {ex.Message}", source: LogSource.UI);
        }
    }

    // ── In-App Notification Banner ────────────────────────────────

    private void OnSystemNotificationActivated(string? pageTag)
    {
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
        if (!string.IsNullOrWhiteSpace(pageTag))
            NavigateToTag(pageTag);
    }

    private void ShowInAppBanner(InAppBannerMessage msg)
    {
        if (InAppNotificationBar.IsOpen)
        {
            if (_bannerQueue.Count >= 4)
                _bannerQueue.Dequeue();
            _bannerQueue.Enqueue(msg);
            return;
        }

        DisplayInAppBannerNow(msg);
    }

    private void OnInAppBannerClosed(FAInfoBar sender, FAInfoBarClosedEventArgs args)
    {
        _bannerDismissTimer?.Stop();
        if (_bannerQueue.Count > 0)
        {
            InAppBannerMessage next = _bannerQueue.Dequeue();
            Dispatcher.UIThread.Post(() => DisplayInAppBannerNow(next), DispatcherPriority.Normal);
        }
    }

    private void DisplayInAppBannerNow(InAppBannerMessage msg)
    {
        int generation = ++_bannerGeneration;
        _bannerDismissTimer?.Stop();

        InAppNotificationBar.Title = msg.Title;
        InAppNotificationBar.Message = msg.Message;
        InAppNotificationBar.Severity = msg.Severity switch
        {
            InAppBannerSeverity.Success => FAInfoBarSeverity.Success,
            InAppBannerSeverity.Warning => FAInfoBarSeverity.Warning,
            InAppBannerSeverity.Error => FAInfoBarSeverity.Error,
            _ => FAInfoBarSeverity.Informational
        };

        if (!string.IsNullOrWhiteSpace(msg.ActionText) && msg.ActionCallback != null)
        {
            var btn = new Button
            {
                Content = msg.ActionText,
                Classes = { "lpb-btn" }
            };
            btn.Click += (_, _) =>
            {
                msg.ActionCallback();
                InAppNotificationBar.IsOpen = false;
            };
            InAppNotificationBar.ActionButton = btn;
        }
        else
        {
            InAppNotificationBar.ActionButton = null;
        }

        InAppNotificationBar.IsOpen = true;

        bool highPriority = msg.Severity is InAppBannerSeverity.Warning or InAppBannerSeverity.Error
                            || !string.IsNullOrWhiteSpace(msg.ActionText);
        TimeSpan duration = highPriority ? TimeSpan.FromSeconds(8) : TimeSpan.FromSeconds(5);

        _bannerDismissTimer ??= new DispatcherTimer();
        _bannerDismissTimer.Interval = duration;
        _bannerDismissTimer.Tick -= OnBannerDismissTimerTick;
        _bannerDismissTimer.Tick += OnBannerDismissTimerTick;
        _bannerDismissTimer.Tag = generation;
        _bannerDismissTimer.Start();
    }

    private void OnBannerDismissTimerTick(object? sender, EventArgs e)
    {
        _bannerDismissTimer?.Stop();
        if (_bannerDismissTimer?.Tag is int gen && gen == _bannerGeneration && !InAppNotificationBar.IsPointerOver)
        {
            InAppNotificationBar.IsOpen = false;
        }
    }

    // ── Window Layout Persistence (Always Center on Launch + Remember Size/Max/Pane) ──

    private void RestoreWindowLayout()
    {
        if (_isOffscreenAuditMode)
        {
            ApplyResponsiveNavPane(Width);
            return;
        }

        // Purge legacy MainWindow_X / MainWindow_Y (-32000 minimized poison) so window never traps at (0, 0)
        WindowLayoutMemoryService.PurgeLegacyPositionKeys();

        double w = WindowLayoutMemoryService.ReadSaved(WndKeyW, (int)DefaultWindowWidth);
        double h = WindowLayoutMemoryService.ReadSaved(WndKeyH, (int)DefaultWindowHeight);
        if (w < MinWidth) w = DefaultWindowWidth;
        if (h < MinHeight) h = DefaultWindowHeight;

        Screen? screen = ResolveTargetLaunchScreen();
        if (screen != null)
        {
            double scale = screen.Scaling > 0 ? screen.Scaling : 1.0;
            PixelRect wa = screen.WorkingArea;
            double maxLogicalW = Math.Max(MinWidth, wa.Width / scale);
            double maxLogicalH = Math.Max(MinHeight, wa.Height / scale);
            w = Math.Clamp(w, MinWidth, maxLogicalW);
            h = Math.Clamp(h, MinHeight, maxLogicalH);
        }

        Width = w;
        Height = h;
        _lastNormalSize = new Size(w, h);
        ApplyResponsiveNavPane(w);

        CenterWindowOnActiveWorkArea(nint.Zero);
        if (WindowLayoutMemoryService.ReadSaved(WndKeyMax, false))
            WindowState = WindowState.Maximized;
    }

    internal void CenterWindowOnActiveWorkArea(nint hwnd, bool onlyIfSignificantlyOff = false)
    {
        Screen? screen = (hwnd != nint.Zero ? Screens.ScreenFromWindow(this) : null)
                         ?? ResolveTargetLaunchScreen();
        if (screen == null)
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            return;
        }

        PixelRect wa = screen.WorkingArea;
        double scale = screen.Scaling > 0 ? screen.Scaling : (RenderScaling > 0 ? RenderScaling : 1.0);

        int physW;
        int physH;
        if (hwnd != nint.Zero && GetWindowRect(hwnd, out RECT rect) &&
            rect.Right > rect.Left && rect.Bottom > rect.Top &&
            !IsZoomed(hwnd) && !IsIconic(hwnd))
        {
            physW = rect.Right - rect.Left;
            physH = rect.Bottom - rect.Top;
        }
        else
        {
            physW = (int)Math.Round(_lastNormalSize.Width * scale);
            physH = (int)Math.Round(_lastNormalSize.Height * scale);
        }

        int x = wa.X + Math.Max(0, (wa.Width - physW) / 2);
        int y = wa.Y + Math.Max(0, (wa.Height - physH) / 2);

        if (onlyIfSignificantlyOff && Math.Abs(Position.X - x) <= 24 && Math.Abs(Position.Y - y) <= 24)
            return;

        WindowStartupLocation = WindowStartupLocation.Manual;
        Position = new PixelPoint(x, y);
    }

    private void EnsureMaximizedNormalPositionCentered(nint hwnd)
    {
        Screen? screen = Screens.ScreenFromWindow(this) ?? ResolveTargetLaunchScreen();
        if (screen == null)
            return;

        var placement = new WINDOWPLACEMENT { Length = Marshal.SizeOf<WINDOWPLACEMENT>() };
        if (!GetWindowPlacement(hwnd, ref placement) || placement.ShowCmd != SW_MAXIMIZE)
            return;

        PixelRect wa = screen.WorkingArea;
        double scale = screen.Scaling > 0 ? screen.Scaling : (RenderScaling > 0 ? RenderScaling : 1.0);
        int physW = (int)Math.Round(_lastNormalSize.Width * scale);
        int physH = (int)Math.Round(_lastNormalSize.Height * scale);

        // WINDOWPLACEMENT.NormalPosition uses workspace coordinates relative to the primary monitor's work-area origin.
        PixelRect primaryWa = Screens.Primary?.WorkingArea ?? wa;
        PixelRect primaryBounds = Screens.Primary?.Bounds ?? screen.Bounds;
        int offsetX = primaryWa.X - primaryBounds.X;
        int offsetY = primaryWa.Y - primaryBounds.Y;
        int workspaceX = wa.X - offsetX + Math.Max(0, (wa.Width - physW) / 2);
        int workspaceY = wa.Y - offsetY + Math.Max(0, (wa.Height - physH) / 2);

        RECT cur = placement.NormalPosition;
        int curW = cur.Right - cur.Left;
        int curH = cur.Bottom - cur.Top;

        if (Math.Abs(cur.Left - workspaceX) <= 24 &&
            Math.Abs(cur.Top - workspaceY) <= 24 &&
            Math.Abs(curW - physW) <= 32 &&
            Math.Abs(curH - physH) <= 32)
        {
            return;
        }

        placement.NormalPosition = new RECT
        {
            Left = workspaceX,
            Top = workspaceY,
            Right = workspaceX + physW,
            Bottom = workspaceY + physH
        };
        SetWindowPlacement(hwnd, ref placement);
    }

    private Screen? ResolveTargetLaunchScreen()
    {
        if (GetCursorPos(out POINT pt))
        {
            Screen? fromCursor = Screens.ScreenFromPoint(new PixelPoint(pt.X, pt.Y));
            if (fromCursor != null)
                return fromCursor;
        }
        return Screens.Primary ?? Screens.All.FirstOrDefault();
    }

    internal void SaveWindowLayout()
    {
        if (_skipLayoutSaveOnClose || _isOffscreenAuditMode || !_settings.IsRememberWindowLayout)
            return;

        try
        {
            int saveW = (int)Math.Round(Math.Max(MinWidth, _lastNormalSize.Width));
            int saveH = (int)Math.Round(Math.Max(MinHeight, _lastNormalSize.Height));
            bool isMaximized = WindowState == WindowState.Maximized;

            nint hwnd = TryGetPlatformHandle()?.Handle ?? nint.Zero;
            if (hwnd != nint.Zero)
            {
                var placement = new WINDOWPLACEMENT { Length = Marshal.SizeOf<WINDOWPLACEMENT>() };
                if (GetWindowPlacement(hwnd, ref placement))
                {
                    isMaximized = placement.ShowCmd == SW_MAXIMIZE ||
                                  (placement.ShowCmd == SW_SHOWMINIMIZED && (placement.Flags & WPF_RESTORETOMAXIMIZED) != 0);
                }
            }

            AppSettingsService.SetValue(WndKeyW, saveW);
            AppSettingsService.SetValue(WndKeyH, saveH);
            AppSettingsService.SetValue(WndKeyMax, isMaximized);
            LogService.Info($"Window layout saved: {saveW}x{saveH}, max={isMaximized}", LogSource.UI);
        }
        catch (Exception ex)
        {
            LogService.Warn($"SaveWindowLayout failed: {ex.Message}", source: LogSource.UI);
        }
    }

    internal bool TryRestartForUpdate(Action launchInstaller, string? updateVersion = null)
    {
        if (!CanInstallUpdate || _isCloseConfirmationOpen || ApplicationShutdown.IsShuttingDown)
            return false;

        // Queue before BeginShutdown stops background scheduling so FinishAsync flushes it cleanly.
        if (!string.IsNullOrWhiteSpace(updateVersion))
            InsightsUpload.QueueUpdateEvent("install_launched", targetVersion: updateVersion);

        // The update dialog has already asked to restart. Do not start its process until the
        // window accepts shutdown and its active work has finished.
        ApplicationShutdown.RegisterPendingExitHook(_ =>
        {
            launchInstaller();
            return Task.CompletedTask;
        }, updateVersion);
        ApplicationShutdown.BeginShutdown(this, skipLayoutSave: false, restartAfterDrain: false,
            saveLayoutAction: SaveWindowLayout, cleanupUiResourcesAction: CleanupWindowResources);
        return true;
    }

    private void RestartApplication(bool skipLayoutSave)
    {
        _skipLayoutSaveOnClose = skipLayoutSave;
        _pendingRestartOnClose = true;
        Close();
    }
}
