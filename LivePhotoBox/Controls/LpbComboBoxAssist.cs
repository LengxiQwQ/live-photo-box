using System;
using System.Collections.Specialized;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace LivePhotoBox.Controls;

/// <summary>
/// Provides WinUI 3 style "carousel" ComboBox dropdown positioning and automatic
/// longest-item width fitting:
/// 1. For non-stretched ComboBoxes, measures the widest item in the dropdown list
///    (including async-populated ItemsSources) and sets MinWidth with comfortable
///    breathing room so the collapsed control already matches the expanded dropdown
///    without jumping or overflowing the window edge.
/// 2. Opens the popup cleanly centered over the ComboBox horizontally (+4 DIP WinUI 3
///    overhang on each side, clamped within the host window) and aligns the selected
///    item's center over the ComboBox center (expanding down, up, or both ways).
/// </summary>
public static class LpbComboBoxAssist
{
    private const double WinUiHorizontalOverhang = 4.0;
    private const double DefaultPopupShadowMarginLeft = 10.0;
    private const double ComboChromeAllowance = 48.0;
    private const double MaxAutoFitWidth = 340.0;
    private const double MaxCompactAutoFitWidth = 180.0;
    private const double WindowEdgePadding = 8.0;

    private sealed class PopupSessionState
    {
        public Control? Border;
        public EventHandler? LayoutHandler;
        public bool AutoWidthPending;
    }

    private static readonly ConditionalWeakTable<ComboBox, PopupSessionState> PopupStates = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, PropertyInfo?> TextPropertyCache = new();

    public static readonly AttachedProperty<bool> WinUiCarouselPlacementProperty =
        AvaloniaProperty.RegisterAttached<ComboBox, bool>("WinUiCarouselPlacement", typeof(LpbComboBoxAssist));

    private static readonly AttachedProperty<bool> IsHookedProperty =
        AvaloniaProperty.RegisterAttached<ComboBox, bool>("IsHooked", typeof(LpbComboBoxAssist));

    private static readonly AttachedProperty<double> BaseMinWidthProperty =
        AvaloniaProperty.RegisterAttached<ComboBox, double>("BaseMinWidth", typeof(LpbComboBoxAssist), double.NaN);

    static LpbComboBoxAssist()
    {
        WinUiCarouselPlacementProperty.Changed.AddClassHandler<ComboBox>((comboBox, args) =>
        {
            if (args.GetNewValue<bool>())
            {
                EnsureHooked(comboBox);
            }
        });
    }

    public static bool GetWinUiCarouselPlacement(ComboBox element) =>
        element.GetValue(WinUiCarouselPlacementProperty);

    public static void SetWinUiCarouselPlacement(ComboBox element, bool value) =>
        element.SetValue(WinUiCarouselPlacementProperty, value);

    private static void EnsureHooked(ComboBox comboBox)
    {
        if (comboBox.GetValue(IsHookedProperty)) return;
        comboBox.SetValue(IsHookedProperty, true);

        comboBox.DropDownOpened += OnComboBoxDropDownOpened;
        comboBox.DropDownClosed += OnComboBoxDropDownClosed;
        comboBox.AttachedToVisualTree += OnComboBoxAttachedToVisualTree;
        comboBox.DetachedFromVisualTree += OnComboBoxDetachedFromVisualTree;
        comboBox.PropertyChanged += OnComboBoxPropertyChanged;

        if (comboBox.Items is INotifyCollectionChanged itemsChanged)
        {
            itemsChanged.CollectionChanged += (_, _) => ScheduleUpdateAutoWidth(comboBox);
        }

        if (comboBox.IsAttachedToVisualTree())
        {
            ScheduleUpdateAutoWidth(comboBox);
        }
    }

    private static void OnComboBoxDetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is ComboBox comboBox)
            DetachPendingLayoutHandler(comboBox);
    }

    private static void OnComboBoxAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is ComboBox comboBox)
        {
            ScheduleUpdateAutoWidth(comboBox);
        }
    }

    private static void OnComboBoxPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (sender is not ComboBox comboBox) return;

        if (e.Property == ItemsControl.ItemsSourceProperty ||
            e.Property == TemplatedControl.FontSizeProperty ||
            e.Property == TemplatedControl.FontFamilyProperty)
        {
            ScheduleUpdateAutoWidth(comboBox);
        }
    }

    private static void ScheduleUpdateAutoWidth(ComboBox comboBox)
    {
        var state = PopupStates.GetOrCreateValue(comboBox);
        if (state.AutoWidthPending)
            return;
        state.AutoWidthPending = true;
        Dispatcher.UIThread.Post(() =>
        {
            state.AutoWidthPending = false;
            UpdateAutoWidthToLongestItem(comboBox);
        }, DispatcherPriority.Loaded);
    }

    private static void UpdateAutoWidthToLongestItem(ComboBox comboBox)
    {
        if (!comboBox.IsAttachedToVisualTree()) return;

        // Stretched ComboBoxes fill their parent column and trim long labels; do not force wider than their slot.
        if (comboBox.HorizontalAlignment == HorizontalAlignment.Stretch) return;
        if (!double.IsNaN(comboBox.Width)) return;

        double baseMinWidth = comboBox.GetValue(BaseMinWidthProperty);
        if (double.IsNaN(baseMinWidth))
        {
            baseMinWidth = comboBox.MinWidth;
            comboBox.SetValue(BaseMinWidthProperty, baseMinWidth);
        }

        if (comboBox.ItemCount <= 0) return;

        double fontSize = comboBox.FontSize > 0 ? comboBox.FontSize : 13.0;
        var typeface = new Typeface(comboBox.FontFamily, comboBox.FontStyle, comboBox.FontWeight);
        double maxTextWidth = 0;

        foreach (object? item in comboBox.Items)
        {
            string? label = ExtractItemText(item);
            if (string.IsNullOrWhiteSpace(label)) continue;

            var ft = new FormattedText(
                label,
                CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                typeface,
                fontSize,
                Brushes.Black);

            if (ft.WidthIncludingTrailingWhitespace > maxTextWidth)
            {
                maxTextWidth = ft.WidthIncludingTrailingWhitespace;
            }
        }

        if (maxTextWidth <= 0) return;

        double idealWidth = Math.Ceiling(maxTextWidth + ComboChromeAllowance);
        double maxWidthCap = comboBox.Classes.Contains("lpb-compact") ? MaxCompactAutoFitWidth : MaxAutoFitWidth;
        if (!double.IsNaN(comboBox.MaxWidth) && !double.IsInfinity(comboBox.MaxWidth))
        {
            maxWidthCap = Math.Min(maxWidthCap, comboBox.MaxWidth);
        }
        double clampedWidth = Math.Min(idealWidth, maxWidthCap);
        double targetMinWidth = Math.Max(baseMinWidth, clampedWidth);

        if (Math.Abs(comboBox.MinWidth - targetMinWidth) > 0.5)
        {
            comboBox.MinWidth = targetMinWidth;
        }
    }

    private static string? ExtractItemText(object? item)
    {
        if (item == null) return null;
        if (item is string s) return s;

        if (item is ComboBoxItem cbi)
        {
            if (cbi.Content is string cs) return cs;
            if (cbi.Content is TextBlock tb) return tb.Text;
            return ExtractItemText(cbi.Content);
        }

        Type type = item.GetType();
        PropertyInfo? prop = TextPropertyCache.GetOrAdd(type, static t =>
        {
            PropertyInfo? p =
                t.GetProperty("DisplayName", BindingFlags.Public | BindingFlags.Instance) ??
                t.GetProperty("Name", BindingFlags.Public | BindingFlags.Instance) ??
                t.GetProperty("Text", BindingFlags.Public | BindingFlags.Instance);
            return p != null && p.PropertyType == typeof(string) ? p : null;
        });

        if (prop != null)
        {
            return prop.GetValue(item) as string;
        }

        string? fallback = item.ToString();
        if (string.IsNullOrWhiteSpace(fallback)) return null;
        if (string.Equals(fallback, type.FullName, StringComparison.Ordinal) ||
            (fallback.Contains('.') && !fallback.Contains(' ')))
        {
            return null;
        }
        return fallback;
    }

    private static void DetachPendingLayoutHandler(ComboBox comboBox)
    {
        if (PopupStates.TryGetValue(comboBox, out var state) &&
            state.Border != null &&
            state.LayoutHandler != null)
        {
            state.Border.LayoutUpdated -= state.LayoutHandler;
            state.Border = null;
            state.LayoutHandler = null;
        }
    }

    private static double ComputeBaselineHorizontalOffset(Popup popup)
    {
        double marginLeft = popup.Child is Layoutable layoutable
            ? layoutable.Margin.Left
            : DefaultPopupShadowMarginLeft;
        return -(marginLeft + WinUiHorizontalOverhang);
    }

    private static void OnComboBoxDropDownClosed(object? sender, EventArgs e)
    {
        if (sender is not ComboBox comboBox) return;

        DetachPendingLayoutHandler(comboBox);

        Popup? popup = comboBox.FindDescendantOfType<Popup>();
        if (popup != null)
        {
            popup.HorizontalOffset = ComputeBaselineHorizontalOffset(popup);
            popup.VerticalOffset = 0.0;
        }
    }

    private static void OnComboBoxDropDownOpened(object? sender, EventArgs e)
    {
        if (sender is not ComboBox comboBox || !GetWinUiCarouselPlacement(comboBox)) return;

        DetachPendingLayoutHandler(comboBox);
        UpdateAutoWidthToLongestItem(comboBox);

        Popup? popup = comboBox.FindDescendantOfType<Popup>();
        if (popup?.Child is not Control popupBorder) return;

        SyncPopupWidth(comboBox, popup, popupBorder);

        // Pre-estimate vertical offset before layout settles to minimize post-open popup jump.
        if (comboBox.SelectedIndex > 0)
        {
            double estItemHeight = comboBox.Classes.Contains("lpb-compact") ? 28.0 : 34.0;
            popup.VerticalOffset = -Math.Round(comboBox.SelectedIndex * estItemHeight + 4.0);
        }

        int correctionPasses = 0;
        int totalCallbacks = 0;
        const int maxCorrectionPasses = 2;
        const int maxTotalCallbacks = 6;

        if (TryAlignPopupInScreenSpace(comboBox, popup, popupBorder))
            correctionPasses++;

        if (correctionPasses >= maxCorrectionPasses)
            return;

        EventHandler? onLayoutUpdated = null;
        onLayoutUpdated = (_, _) =>
        {
            if (!comboBox.IsDropDownOpen || !comboBox.IsAttachedToVisualTree())
            {
                DetachPendingLayoutHandler(comboBox);
                return;
            }

            totalCallbacks++;
            SyncPopupWidth(comboBox, popup, popupBorder);
            if (TryAlignPopupInScreenSpace(comboBox, popup, popupBorder))
                correctionPasses++;

            if (correctionPasses >= maxCorrectionPasses || totalCallbacks >= maxTotalCallbacks)
            {
                DetachPendingLayoutHandler(comboBox);
            }
        };

        var state = PopupStates.GetOrCreateValue(comboBox);
        state.Border = popupBorder;
        state.LayoutHandler = onLayoutUpdated;
        popupBorder.LayoutUpdated += onLayoutUpdated;
    }

    private static void SyncPopupWidth(ComboBox comboBox, Popup popup, Visual popupBorder)
    {
        double comboWidth = comboBox.Bounds.Width;
        if (comboWidth <= 0) return;

        if (popupBorder is Layoutable borderLayoutable)
        {
            Thickness margin = borderLayoutable.Margin;
            double targetBorderMinWidth = comboWidth + (WinUiHorizontalOverhang * 2.0);
            if (Math.Abs(borderLayoutable.MinWidth - targetBorderMinWidth) > 0.5)
                borderLayoutable.MinWidth = targetBorderMinWidth;

            double targetPopupMinWidth = targetBorderMinWidth + margin.Left + margin.Right;
            if (Math.Abs(popup.MinWidth - targetPopupMinWidth) > 0.5)
                popup.MinWidth = targetPopupMinWidth;
        }
    }

    internal static bool TryAlignPopupInScreenSpace(ComboBox comboBox, Popup popup, Visual popupBorder)
    {
        if (popupBorder.Bounds.Width <= 0 || popupBorder.Bounds.Height <= 0) return false;
        if (comboBox.Bounds.Width <= 0 || comboBox.Bounds.Height <= 0) return false;

        TopLevel? comboTopLevel = TopLevel.GetTopLevel(comboBox);
        TopLevel? popupTopLevel = TopLevel.GetTopLevel(popupBorder);
        if (comboTopLevel == null || popupTopLevel == null) return false;

        double scale = comboTopLevel.RenderScaling;
        if (scale <= 0) scale = 1.0;

        // 1. Horizontal alignment: align PopupBorder left edge to (ComboBox.Left - 4 DIP)
        //    and clamp within the host window's horizontal bounds so it never spills outside.
        PixelPoint comboTopLeftPx = comboBox.PointToScreen(new Point(0, 0));
        PixelPoint borderTopLeftPx = popupBorder.PointToScreen(new Point(0, 0));

        double desiredBorderLeftPx = comboTopLeftPx.X - (WinUiHorizontalOverhang * scale);

        PixelPoint windowTopLeftPx = comboTopLevel.PointToScreen(new Point(0, 0));
        double windowLeftLimitPx = windowTopLeftPx.X + (WindowEdgePadding * scale);
        double windowRightLimitPx = windowTopLeftPx.X + ((comboTopLevel.Bounds.Width - WindowEdgePadding) * scale);
        double borderWidthPx = popupBorder.Bounds.Width * scale;

        if (desiredBorderLeftPx + borderWidthPx > windowRightLimitPx)
        {
            desiredBorderLeftPx = Math.Max(windowLeftLimitPx, windowRightLimitPx - borderWidthPx);
        }
        else if (desiredBorderLeftPx < windowLeftLimitPx)
        {
            desiredBorderLeftPx = windowLeftLimitPx;
        }

        double deltaXDip = (desiredBorderLeftPx - borderTopLeftPx.X) / scale;
        if (Math.Abs(deltaXDip) >= 0.75)
        {
            popup.HorizontalOffset = Math.Round(popup.HorizontalOffset + deltaXDip);
        }

        // 2. Vertical alignment: align the selected ComboBoxItem's vertical center directly
        //    over the ComboBox's vertical center (WinUI 3 carousel behavior).
        int selectedIndex = comboBox.SelectedIndex;
        if (selectedIndex < 0)
        {
            double deltaYDip = (comboTopLeftPx.Y - borderTopLeftPx.Y) / scale;
            if (Math.Abs(deltaYDip) >= 0.75)
                popup.VerticalOffset = Math.Round(popup.VerticalOffset + deltaYDip);
            return true;
        }

        Control? container = comboBox.ContainerFromIndex(selectedIndex);
        if (container == null || container.Bounds.Height <= 0) return false;

        PixelPoint comboCenterPx = comboBox.PointToScreen(new Point(0, comboBox.Bounds.Height * 0.5));
        PixelPoint itemCenterPx = container.PointToScreen(new Point(0, container.Bounds.Height * 0.5));

        double desiredDeltaYPx = comboCenterPx.Y - itemCenterPx.Y;

        // Clamp vertical placement inside active monitor WorkingArea so we don't fight SlideY at screen edges.
        if (comboTopLevel is Window win && win.Screens.ScreenFromWindow(win) is { } screen)
        {
            PixelRect wa = screen.WorkingArea;
            double padPx = WindowEdgePadding * scale;
            double borderTopPx = borderTopLeftPx.Y + desiredDeltaYPx;
            double borderHeightPx = popupBorder.Bounds.Height * scale;
            double minTopPx = wa.Y + padPx;
            double maxTopPx = wa.Bottom - padPx - borderHeightPx;
            if (maxTopPx >= minTopPx)
            {
                double clampedTopPx = Math.Clamp(borderTopPx, minTopPx, maxTopPx);
                desiredDeltaYPx = clampedTopPx - borderTopLeftPx.Y;
            }
        }

        double deltaYCenterDip = desiredDeltaYPx / scale;
        if (Math.Abs(deltaYCenterDip) >= 0.75)
        {
            popup.VerticalOffset = Math.Round(popup.VerticalOffset + deltaYCenterDip);
        }

        return true;
    }
}
