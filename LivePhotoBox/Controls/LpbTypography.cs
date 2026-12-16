using Avalonia.Media;

namespace LivePhotoBox.Controls;

internal static class LpbTypography
{
    // Shared DIP scale for AXAML, programmatic dialogs and custom drawing.
    public const double Display = 24;
    public const double PageTitle = 20;
    public const double ArticleTitle = 18;
    public const double SectionTitle = 16;
    public const double Reading = 15;
    public const double ReadingLineHeight = 26;
    public const double Body = 14;
    public const double Compact = 13;
    public const double Caption = 12;
    public const double Micro = 11;

    private const string Inter = "avares://Avalonia.Fonts.Inter/Assets#Inter";
    private const string NotoSansSc = "avares://LivePhotoBox/Assets/Fonts#LPB Noto Sans SC";

    // WinUI reading face, with the packaged font as fallback on non-Chinese systems.
    public static FontFamily ReadingFontFamily { get; } = new($"Segoe UI, Microsoft YaHei UI, {NotoSansSc}, Segoe UI Emoji");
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
