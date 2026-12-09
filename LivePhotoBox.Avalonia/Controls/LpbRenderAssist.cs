using Avalonia;
using Avalonia.Media;

namespace LivePhotoBox.Avalonia.Controls;

/// <summary>
/// Bridges Avalonia 12's value-type TextOptions struct into styleable XAML AttachedProperties,
/// enabling grayscale antialiasing and physical-pixel baseline alignment.
/// </summary>
public static class LpbRenderAssist
{
    public static readonly AttachedProperty<bool> GrayscaleTextProperty =
        AvaloniaProperty.RegisterAttached<Visual, bool>("GrayscaleText", typeof(LpbRenderAssist));

    public static readonly AttachedProperty<bool> AlignBaselinesProperty =
        AvaloniaProperty.RegisterAttached<Visual, bool>("AlignBaselines", typeof(LpbRenderAssist));

    static LpbRenderAssist()
    {
        GrayscaleTextProperty.Changed.AddClassHandler<Visual>((visual, args) =>
        {
            TextOptions.SetTextRenderingMode(
                visual,
                args.GetNewValue<bool>() ? TextRenderingMode.Antialias : TextRenderingMode.Unspecified);
        });

        AlignBaselinesProperty.Changed.AddClassHandler<Visual>((visual, args) =>
        {
            TextOptions.SetBaselinePixelAlignment(
                visual,
                args.GetNewValue<bool>() ? BaselinePixelAlignment.Aligned : BaselinePixelAlignment.Unspecified);
        });
    }

    public static bool GetGrayscaleText(Visual element) => element.GetValue(GrayscaleTextProperty);
    public static void SetGrayscaleText(Visual element, bool value) => element.SetValue(GrayscaleTextProperty, value);

    public static bool GetAlignBaselines(Visual element) => element.GetValue(AlignBaselinesProperty);
    public static void SetAlignBaselines(Visual element, bool value) => element.SetValue(AlignBaselinesProperty, value);
}
