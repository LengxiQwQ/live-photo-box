using System;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.VisualTree;
using LivePhotoBox.ViewModels;
using LivePhotoBox.Services;

namespace LivePhotoBox.Services;

/// <summary>
/// Centralized persistence contract for MainWindow size/state, sidebar pane state,
/// and dual-mode (Windowed vs Maximized) panel splitter ratios across Split, Merge, and Edit pages.
/// Startup position is intentionally always centered on the active monitor's work area (matching WinUI 3 design),
/// eliminating Win32 minimized (-32000, -32000) or off-screen top-left (0, 0) traps.
/// </summary>
internal static class WindowLayoutMemoryService
{
    public const double DefaultWindowWidth = 1222;
    public const double DefaultWindowHeight = 731;

    public const string WndKeyWidth = "MainWindow_Width";
    public const string WndKeyHeight = "MainWindow_Height";
    public const string WndKeyMaximized = "MainWindow_Maximized";
    public const string NavPaneOpenKey = "MainWindow_NavPaneOpen";

    // Legacy keys cleaned up on startup / layout reset
    public const string LegacyWndKeyX = "MainWindow_X";
    public const string LegacyWndKeyY = "MainWindow_Y";
    public const string LegacySplitLeftWidthKey = "SplitPage_LeftPanelWidth";
    public const string LegacySplitBetaLeftWidthKey = "SplitPage_Avalonia_LeftPanelWidth";
    public const string LegacyMergeLeftWidthKey = "MergePage_LeftPanelWidth";
    public const string LegacyMergeBetaLeftWidthKey = "MergePage_Avalonia_LeftPanelWidth";

    // Dual-mode (Windowed / Fullscreen-Maximized) panel ratio keys (100% aligned with WinUI 3)
    public const string SplitRatioWindowKey = "SplitPage_LeftPanelRatio_Window";
    public const string SplitRatioFullscreenKey = "SplitPage_LeftPanelRatio_Fullscreen";

    public const string MergeRatioWindowKey = "MergePage_LeftPanelRatio_Window";
    public const string MergeRatioFullscreenKey = "MergePage_LeftPanelRatio_Fullscreen";

    public const string EditRatioWindowKey = "EditPage_InfoRatio_Window";
    public const string EditRatioFullscreenKey = "EditPage_InfoRatio_Fullscreen";
    public const string EditInspectorOpenKey = "EditPage_InspectorOpen";

    public static readonly string[] AllLayoutKeys =
    [
        WndKeyWidth,
        WndKeyHeight,
        WndKeyMaximized,
        NavPaneOpenKey,
        LegacyWndKeyX,
        LegacyWndKeyY,
        LegacySplitLeftWidthKey,
        LegacySplitBetaLeftWidthKey,
        LegacyMergeLeftWidthKey,
        LegacyMergeBetaLeftWidthKey,
        SplitRatioWindowKey,
        SplitRatioFullscreenKey,
        MergeRatioWindowKey,
        MergeRatioFullscreenKey,
        EditRatioWindowKey,
        EditRatioFullscreenKey,
        EditInspectorOpenKey
    ];

    public static void PurgeLegacyPositionKeys()
    {
        AppSettingsService.RemoveValue(LegacyWndKeyX);
        AppSettingsService.RemoveValue(LegacyWndKeyY);
    }

    private static int _layoutResetEpoch;
    internal static int LayoutResetEpoch => System.Threading.Volatile.Read(ref _layoutResetEpoch);

    public static void ResetAllSavedLayoutKeys()
    {
        System.Threading.Interlocked.Increment(ref _layoutResetEpoch);
        foreach (string key in AllLayoutKeys)
        {
            AppSettingsService.RemoveValue(key);
        }
    }

    internal static T ReadSaved<T>(string key, T defaultValue) =>
        SettingsViewModel.Instance.IsRememberWindowLayout
            ? AppSettingsService.GetValue(key, defaultValue)
            : defaultValue;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsZoomed(nint hWnd);

    public static bool IsWindowMaximized(Window? win)
    {
        if (win == null) return false;
        if (win.WindowState is WindowState.Maximized or WindowState.FullScreen)
            return true;

        nint hwnd = win.TryGetPlatformHandle()?.Handle ?? nint.Zero;
        return hwnd != nint.Zero && IsZoomed(hwnd);
    }
}

/// <summary>
/// Manages dual-mode (Windowed vs Maximized) splitter ratio memory, narrow-window safe clamping,
/// and double-tap reset for a 3-column Grid where either Column 0 (left panel) or Column 2 (right panel) is resizable.
/// </summary>
internal sealed class DualModeSplitterPersistence
{
    private readonly Grid _grid;
    private readonly GridSplitter _splitter;
    private readonly int _targetColumnIndex; // 0 = left panel (Split/Merge), 2 = right inspector (Edit)
    private readonly string _windowRatioKey;
    private readonly string _fullscreenRatioKey;
    private readonly string? _legacyPixelKey;
    private readonly double _defaultWindowRatio;
    private readonly double _defaultFullscreenRatio;
    private readonly double _minPanelWidth;
    private readonly double _maxWindowPanelWidth;
    private readonly double _maxFullscreenPanelWidth;
    private readonly double _minOppositeStarWidth;
    private readonly Func<bool>? _isPanelVisible;

    private Window? _attachedWindow;
    private IDisposable? _windowStateSub;
    private bool _lastMaximized;

    public DualModeSplitterPersistence(
        Grid grid,
        GridSplitter splitter,
        int targetColumnIndex,
        string windowRatioKey,
        string fullscreenRatioKey,
        string? legacyPixelKey,
        double defaultWindowRatio,
        double defaultFullscreenRatio,
        double minPanelWidth,
        double maxWindowPanelWidth,
        double maxFullscreenPanelWidth,
        double minOppositeStarWidth,
        Func<bool>? isPanelVisible = null)
    {
        _grid = grid;
        _splitter = splitter;
        _targetColumnIndex = targetColumnIndex;
        _windowRatioKey = windowRatioKey;
        _fullscreenRatioKey = fullscreenRatioKey;
        _legacyPixelKey = legacyPixelKey;
        _defaultWindowRatio = defaultWindowRatio;
        _defaultFullscreenRatio = defaultFullscreenRatio;
        _minPanelWidth = minPanelWidth;
        _maxWindowPanelWidth = maxWindowPanelWidth;
        _maxFullscreenPanelWidth = maxFullscreenPanelWidth;
        _minOppositeStarWidth = minOppositeStarWidth;
        _isPanelVisible = isPanelVisible;

        _splitter.AddHandler(Thumb.DragCompletedEvent, OnSplitterDragCompleted);
        _splitter.DoubleTapped += OnSplitterDoubleTapped;
        _grid.SizeChanged += OnGridSizeChanged;
        _grid.AttachedToVisualTree += OnGridAttached;
        _grid.DetachedFromVisualTree += OnGridDetached;
    }

    private string CurrentRatioKey => _lastMaximized ? _fullscreenRatioKey : _windowRatioKey;

    private double CurrentDefaultRatio => _lastMaximized ? _defaultFullscreenRatio : _defaultWindowRatio;
    private double? _windowSessionRatio;
    private double? _fullscreenSessionRatio;
    private bool _settingsRestoredHooked;
    private int _appliedResetEpoch = WindowLayoutMemoryService.LayoutResetEpoch;

    private void OnGridAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        DetachWindowSubscription();
        int currentEpoch = WindowLayoutMemoryService.LayoutResetEpoch;
        if (_appliedResetEpoch != currentEpoch)
        {
            _appliedResetEpoch = currentEpoch;
            _windowSessionRatio = null;
            _fullscreenSessionRatio = null;
        }
        if (!_settingsRestoredHooked)
        {
            SettingsViewModel.Instance.SettingsRestored += OnSettingsRestored;
            _settingsRestoredHooked = true;
        }
        _attachedWindow = _grid.FindAncestorOfType<Window>();
        if (_attachedWindow != null)
        {
            _lastMaximized = WindowLayoutMemoryService.IsWindowMaximized(_attachedWindow);
            _windowStateSub = _attachedWindow.GetObservable(Window.WindowStateProperty).Subscribe(new ActionObserver<WindowState>(_ =>
            {
                bool nowMax = WindowLayoutMemoryService.IsWindowMaximized(_attachedWindow);
                if (nowMax != _lastMaximized)
                {
                    _lastMaximized = nowMax;
                    ApplySavedRatioForCurrentMode();
                }
            }));
        }

        ApplySavedRatioForCurrentMode();
    }

    private void OnGridDetached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        DetachWindowSubscription();
        if (_settingsRestoredHooked)
        {
            SettingsViewModel.Instance.SettingsRestored -= OnSettingsRestored;
            _settingsRestoredHooked = false;
        }
    }

    private void DetachWindowSubscription()
    {
        _windowStateSub?.Dispose();
        _windowStateSub = null;
        _attachedWindow = null;
    }

    private void OnSettingsRestored(object? sender, EventArgs e)
    {
        _appliedResetEpoch = WindowLayoutMemoryService.LayoutResetEpoch;
        _windowSessionRatio = null;
        _fullscreenSessionRatio = null;
        ApplySavedRatioForCurrentMode();
    }

    private void OnGridSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (_isPanelVisible != null && !_isPanelVisible())
            return;

        double total = e.NewSize.Width;
        if (total <= 0 || _grid.ColumnDefinitions.Count <= _targetColumnIndex)
            return;

        bool nowMax = WindowLayoutMemoryService.IsWindowMaximized(_attachedWindow);
        if (nowMax != _lastMaximized)
        {
            _lastMaximized = nowMax;
        }

        ApplySavedRatioForCurrentMode(total);
    }

    private void OnSplitterDragCompleted(object? sender, VectorEventArgs e)
    {
        if (_grid.ColumnDefinitions.Count <= _targetColumnIndex)
            return;

        double total = _grid.Bounds.Width;
        if (total <= 6)
            return;

        double currentPx = _grid.ColumnDefinitions[_targetColumnIndex].ActualWidth;
        double clampedPx = ClampWidth(currentPx, total);
        _grid.ColumnDefinitions[_targetColumnIndex].Width = new GridLength(Math.Round(clampedPx), GridUnitType.Pixel);

        SaveRatioIfEnabled(clampedPx / total);
    }

    private void OnSplitterDoubleTapped(object? sender, TappedEventArgs e)
    {
        double total = _grid.Bounds.Width;
        double ratio = CurrentDefaultRatio;
        if (total > 6 && _grid.ColumnDefinitions.Count > _targetColumnIndex)
        {
            double px = ClampWidth(total * ratio, total);
            _grid.ColumnDefinitions[_targetColumnIndex].Width = new GridLength(Math.Round(px), GridUnitType.Pixel);
            SaveRatioIfEnabled(ratio);
        }
        e.Handled = true;
    }

    public void ApplySavedRatioForCurrentMode(double? explicitTotalWidth = null)
    {
        if (_isPanelVisible != null && !_isPanelVisible())
            return;

        if (_grid.ColumnDefinitions.Count <= _targetColumnIndex)
            return;

        double total = explicitTotalWidth ?? _grid.Bounds.Width;
        if (total <= 8)
            total = _lastMaximized ? 1920 : 1020;

        SyncColumnBounds(total);

        double ratio = ReadSavedOrLegacyRatio(total);
        double px = Math.Round(ClampWidth(total * ratio, total));
        var col = _grid.ColumnDefinitions[_targetColumnIndex];
        if (!col.Width.IsAbsolute || Math.Abs(col.Width.Value - px) >= 0.5)
            col.Width = new GridLength(px, GridUnitType.Pixel);
    }

    private void SyncColumnBounds(double totalWidth)
    {
        var col = _grid.ColumnDefinitions[_targetColumnIndex];
        double effectiveMax = ComputeEffectiveMaxWidth(totalWidth);
        if (Math.Abs(col.MinWidth - _minPanelWidth) >= 0.5)
            col.MinWidth = _minPanelWidth;
        if (Math.Abs(col.MaxWidth - effectiveMax) >= 0.5)
            col.MaxWidth = effectiveMax;
    }

    private double ReadSavedOrLegacyRatio(double total)
    {
        double? sessionRatio = _lastMaximized ? _fullscreenSessionRatio : _windowSessionRatio;
        if (sessionRatio.HasValue)
            return sessionRatio.Value;

        double savedRatio = WindowLayoutMemoryService.ReadSaved(CurrentRatioKey, -1.0);
        if (savedRatio > 0.08 && savedRatio < 0.85)
            return savedRatio;

        if (!_lastMaximized && !string.IsNullOrEmpty(_legacyPixelKey))
        {
            int legacyPx = WindowLayoutMemoryService.ReadSaved(_legacyPixelKey, -1);
            if (legacyPx >= 200 && legacyPx <= 600 && total > 400)
                return Math.Clamp(legacyPx / total, 0.15, 0.60);
        }

        return CurrentDefaultRatio;
    }

    private double ComputeEffectiveMaxWidth(double totalWidth)
    {
        double splitterW = _grid.ColumnDefinitions.Count > 1 ? 8 : 0;
        double maxByOpposite = Math.Max(_minPanelWidth, totalWidth - splitterW - _minOppositeStarWidth);
        double modeCap = _lastMaximized ? _maxFullscreenPanelWidth : _maxWindowPanelWidth;
        return Math.Max(_minPanelWidth, Math.Min(modeCap, maxByOpposite));
    }

    private double ClampWidth(double desiredPx, double totalWidth) =>
        Math.Clamp(desiredPx, _minPanelWidth, ComputeEffectiveMaxWidth(totalWidth));

    private void SaveRatioIfEnabled(double ratio)
    {
        double clampedRatio = Math.Clamp(Math.Round(ratio, 4), 0.12, 0.75);
        if (_lastMaximized)
            _fullscreenSessionRatio = clampedRatio;
        else
            _windowSessionRatio = clampedRatio;

        if (SettingsViewModel.Instance.IsRememberWindowLayout)
            AppSettingsService.SetValue(CurrentRatioKey, clampedRatio);
    }

    private sealed class ActionObserver<T>(Action<T> onNext) : IObserver<T>
    {
        public void OnCompleted() { }
        public void OnError(Exception error) { }
        public void OnNext(T value) => onNext(value);
    }
}
