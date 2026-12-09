using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace LivePhotoBox.Avalonia.Controls;

/// <summary>Installs the same acrylic surface behind the existing popup template content.</summary>
public static class LpbPopoverMaterial
{
    public static readonly AttachedProperty<bool> EnabledProperty =
        AvaloniaProperty.RegisterAttached<Border, bool>("Enabled", typeof(LpbPopoverMaterial));

    private static readonly AttachedProperty<bool> InstalledProperty =
        AvaloniaProperty.RegisterAttached<Border, bool>("Installed", typeof(LpbPopoverMaterial));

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
        if (sender is not Border border || border.GetValue(InstalledProperty)) return;
        // Wait until the control template has finished creating its content.
        Dispatcher.UIThread.Post(() => Install(border), DispatcherPriority.Loaded);
    }

    private static void Install(Border border)
    {
        if (!GetEnabled(border) || border.GetValue(InstalledProperty) || border.Child is not { } content)
            return;

        if (TopLevel.GetTopLevel(border) is PopupRoot root)
        {
            root.Background = Brushes.Transparent;
            root.TransparencyLevelHint = [WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.Transparent, WindowTransparencyLevel.None];
        }

        var material = new ExperimentalAcrylicMaterial
        {
            BackgroundSource = AcrylicBackgroundSource.Digger,
            TintOpacity = 0.80,
            MaterialOpacity = 0.72
        };
        var surface = new ExperimentalAcrylicBorder
        {
            IsHitTestVisible = false,
            Material = material,
            Margin = new Thickness(-border.Padding.Left, -border.Padding.Top, -border.Padding.Right, -border.Padding.Bottom)
        };
        surface.Bind(ExperimentalAcrylicBorder.CornerRadiusProperty, new Binding(nameof(Border.CornerRadius)) { Source = border });
        void UpdateTheme()
        {
            bool dark = border.ActualThemeVariant == ThemeVariant.Dark;
            material.TintColor = dark ? Color.Parse("#2C2C2C") : Color.Parse("#FCFCFC");
            material.FallbackColor = dark ? Color.Parse("#2C2C2C") : Color.Parse("#FFFFFF");
        }
        UpdateTheme();
        border.ActualThemeVariantChanged += (_, _) => UpdateTheme();
        border.Child = null;
        var grid = new Grid();
        grid.Children.Add(surface);
        grid.Children.Add(content);
        border.Child = grid;
        border.SetValue(InstalledProperty, true);
    }
}
