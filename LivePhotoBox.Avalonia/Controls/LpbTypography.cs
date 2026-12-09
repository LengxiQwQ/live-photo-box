using Avalonia.Media;

namespace LivePhotoBox.Avalonia.Controls;

internal static class LpbTypography
{
    private const string Inter = "avares://Avalonia.Fonts.Inter/Assets#Inter";
    private const string NotoSansSc = "avares://LivePhotoBox.Avalonia/Assets/Fonts#LPB Noto Sans SC";

    internal static FontFamily UiFontFamily { get; } = new($"{Inter}, {NotoSansSc}, Segoe UI Emoji");
    internal static FontFamily MonospaceFontFamily { get; } = new($"Cascadia Code, Consolas, {NotoSansSc}");

    internal static FontManagerOptions CreateFontOptions() => new()
    {
        DefaultFamilyName = Inter,
        FontFallbacks =
        [
            new FontFallback { FontFamily = new FontFamily(NotoSansSc) },
            new FontFallback { FontFamily = new FontFamily("Segoe UI Emoji") },
            new FontFallback { FontFamily = new FontFamily("Segoe UI Symbol") }
        ]
    };
}
