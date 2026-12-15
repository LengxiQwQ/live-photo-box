using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Threading;

namespace LivePhotoBox.Controls;

/// <summary>
/// Configures the native PopupRoot behind elevated popovers (ComboBox, MenuFlyout, Flyout)
/// to use clean window transparency (without DWM AcrylicBlur) so rounded corners and drop
/// shadows render cleanly without an outer rectangular glass halo.
/// </summary>
public static class LpbPopoverMaterial
{
    public static readonly AttachedProperty<bool> EnabledProperty =
        AvaloniaProperty.RegisterAttached<Border, bool>("Enabled", typeof(LpbPopoverMaterial));

    static LpbPopoverMaterial()
    {
        EnabledProperty.Changed.AddClassHandler<Border>((border, args) =>
        {
            if (args.GetNewValue<bool>())
                border.AttachedToVisualTree += OnAttached;
            else
                border.AttachedToVisualTree -= OnAttached;
        });
    }

    public static bool GetEnabled(Border border) => border.GetValue(EnabledProperty);
    public static void SetEnabled(Border border, bool value) => border.SetValue(EnabledProperty, value);

    private static void OnAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is not Border border) return;
        ApplyTransparentPopupRoot(border);
        Dispatcher.UIThread.Post(() => ApplyTransparentPopupRoot(border), DispatcherPriority.Loaded);
    }

    private static void ApplyTransparentPopupRoot(Border border)
    {
        if (!GetEnabled(border))
            return;

        if (TopLevel.GetTopLevel(border) is PopupRoot root)
        {
            root.Background = Brushes.Transparent;
            root.TransparencyLevelHint = [WindowTransparencyLevel.Transparent, WindowTransparencyLevel.None];
        }
    }
}
