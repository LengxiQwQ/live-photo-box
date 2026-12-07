using Avalonia;
using Avalonia.Media;

namespace LivePhotoBox.Avalonia.Controls;

/// <summary>
/// Bridges Avalonia 12's value-type TextOptions struct into styleable XAML AttachedProperties,
/// enabling ClearType subpixel antialiasing on opaque surfaces and physical-pixel baseline alignment.
/// </summary>
public static class LpbRenderAssist
{
    public static readonly AttachedProperty<bool> ClearTypeSurfaceProperty =
        AvaloniaProperty.RegisterAttached<Visual, bool>("ClearTypeSurface", typeof(LpbRenderAssist));

    public static readonly AttachedProperty<bool> AlignBaselinesProperty =
        AvaloniaProperty.RegisterAttached<Visual, bool>("AlignBaselines", typeof(LpbRenderAssist));

    static LpbRenderAssist()
    {
        ClearTypeSurfaceProperty.Changed.AddClassHandler<Visual>((visual, args) =>
        {
            TextOptions.SetTextRenderingMode(
                visual,
                args.GetNewValue<bool>() ? TextRenderingMode.SubpixelAntialias : TextRenderingMode.Unspecified);
        });

        AlignBaselinesProperty.Changed.AddClassHandler<Visual>((visual, args) =>
        {
            TextOptions.SetBaselinePixelAlignment(
                visual,
                args.GetNewValue<bool>() ? BaselinePixelAlignment.Aligned : BaselinePixelAlignment.Unspecified);
        });
    }

    public static bool GetClearTypeSurface(Visual element) => element.GetValue(ClearTypeSurfaceProperty);
    public static void SetClearTypeSurface(Visual element, bool value) => element.SetValue(ClearTypeSurfaceProperty, value);

    public static bool GetAlignBaselines(Visual element) => element.GetValue(AlignBaselinesProperty);
    public static void SetAlignBaselines(Visual element, bool value) => element.SetValue(AlignBaselinesProperty, value);
}
