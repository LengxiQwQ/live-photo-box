using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.VisualTree;

namespace LivePhotoBox.Avalonia.Controls;

/// <summary>
/// Provides WinUI 3 style "carousel" ComboBox dropdown positioning where the popup
/// opens directly over the ComboBox with the currently selected item aligned to the
/// selection box, rather than always dropping down below it.
/// </summary>
public static class LpbComboBoxAssist
{
    public static readonly AttachedProperty<bool> WinUiCarouselPlacementProperty =
        AvaloniaProperty.RegisterAttached<ComboBox, bool>("WinUiCarouselPlacement", typeof(LpbComboBoxAssist));

    private static readonly AttachedProperty<bool> IsHookedProperty =
        AvaloniaProperty.RegisterAttached<ComboBox, bool>("IsHooked", typeof(LpbComboBoxAssist));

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
    }

    private static void OnComboBoxDropDownOpened(object? sender, EventArgs e)
    {
        if (sender is not ComboBox comboBox || !GetWinUiCarouselPlacement(comboBox)) return;

        Popup? popup = comboBox.FindDescendantOfType<Popup>();
        if (popup == null) return;

        TryAlignPopupToSelectedItem(comboBox, popup);

        // Ensure alignment is also verified after the popup's layout/ScrollIntoView pass settles.
        if (popup.Child is not { } popupChild) return;

        void OnLayoutUpdated(object? _, EventArgs __)
        {
            if (!comboBox.IsDropDownOpen || TryAlignPopupToSelectedItem(comboBox, popup))
            {
                popupChild.LayoutUpdated -= OnLayoutUpdated;
            }
        }

        popupChild.LayoutUpdated += OnLayoutUpdated;
    }

    internal static bool TryAlignPopupToSelectedItem(ComboBox comboBox, Popup popup)
    {
        if (popup.Child is not Visual popupRoot) return false;
        if (popupRoot.Bounds.Height <= 0) return false;

        double comboHeight = comboBox.Bounds.Height;
        if (comboHeight <= 0) return false;

        int selectedIndex = comboBox.SelectedIndex;
        if (selectedIndex < 0)
        {
            // No selection: align popup border top with ComboBox top (compensating for shadow margin).
            double marginTop = popupRoot is Layoutable layoutable ? layoutable.Margin.Top : 4;
            popup.VerticalOffset = -marginTop;
            return true;
        }

        Control? container = comboBox.ContainerFromIndex(selectedIndex);
        if (container == null || container.Bounds.Height <= 0) return false;

        Point? topLeft = container.TranslatePoint(new Point(0, 0), popupRoot);
        if (topLeft == null) return false;

        double itemCenterY = topLeft.Value.Y + (container.Bounds.Height * 0.5);
        double comboCenterY = comboHeight * 0.5;
        popup.VerticalOffset = Math.Round(comboCenterY - itemCenterY);
        return true;
    }
}
