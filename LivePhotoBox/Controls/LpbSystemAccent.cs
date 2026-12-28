using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;

namespace LivePhotoBox.Controls;

/// <summary>
/// Synchronizes all LpbAccent* semantic tokens with Windows 11's live system accent color
/// (via PlatformSettings / FluentAvalonia), guaranteeing cohesive Accent color across native
/// FluentAvalonia controls and custom LPB surfaces, with automatic WCAG AA contrast enforcement.
/// </summary>
public static class LpbSystemAccent
{
    private static readonly Color FallbackAccent = Color.FromRgb(0x00, 0x78, 0xD4);
    private static bool _attached;

    public static event EventHandler? AccentChanged;

    public static void Attach(Application app)
    {
        if (!_attached)
        {
            _attached = true;
            app.ActualThemeVariantChanged += (_, _) => Sync(app);
            if (app.PlatformSettings is { } ps)
            {
                ps.ColorValuesChanged += (_, _) =>
                    Dispatcher.UIThread.Post(() => Sync(app), DispatcherPriority.Normal);
            }
        }

        Sync(app);
    }

    public static void Sync(Application? app = null)
    {
        app ??= Application.Current;
        if (app == null)
            return;

        Color baseAccent = ResolveSystemBaseAccent(app);

        var lightPalette = BuildLightPalette(app, baseAccent);
        var darkPalette = BuildDarkPalette(app, baseAccent);

        ApplyPaletteToThemeDictionaries(app, ThemeVariant.Light, lightPalette);
        ApplyPaletteToThemeDictionaries(app, ThemeVariant.Dark, darkPalette);

        Models.BatchVisualSemantics.SyncThemeBrushes(app);
        AccentChanged?.Invoke(null, EventArgs.Empty);
    }

    public static Color ResolveAccentColor(Visual? visual = null, bool? isDarkOverride = null)
    {
        var app = Application.Current;
        ThemeVariant variant = isDarkOverride.HasValue
            ? (isDarkOverride.Value ? ThemeVariant.Dark : ThemeVariant.Light)
            : (visual?.ActualThemeVariant ?? app?.ActualThemeVariant ?? ThemeVariant.Light);

        if (visual != null &&
            visual.TryFindResource("LpbAccentColor", variant, out object? vc) &&
            vc is Color c1)
            return c1;

        if (app != null &&
            app.TryGetResource("LpbAccentColor", variant, out object? ac) &&
            ac is Color c2)
            return c2;

        return variant == ThemeVariant.Dark ? Color.FromRgb(0x60, 0xCD, 0xFF) : Color.FromRgb(0x00, 0x5F, 0xB8);
    }

    public static IBrush ResolveAccentBrush(Visual? visual = null, bool? isDarkOverride = null)
    {
        var app = Application.Current;
        ThemeVariant variant = isDarkOverride.HasValue
            ? (isDarkOverride.Value ? ThemeVariant.Dark : ThemeVariant.Light)
            : (visual?.ActualThemeVariant ?? app?.ActualThemeVariant ?? ThemeVariant.Light);

        if (visual != null &&
            visual.TryFindResource("LpbAccentBrush", variant, out object? vb) &&
            vb is IBrush b1)
            return b1;

        if (app != null &&
            app.TryGetResource("LpbAccentBrush", variant, out object? ab) &&
            ab is IBrush b2)
            return b2;

        return new SolidColorBrush(ResolveAccentColor(visual, isDarkOverride));
    }

    private static Color ResolveSystemBaseAccent(Application app)
    {
        try
        {
            if (app.PlatformSettings?.GetColorValues() is { AccentColor1: { A: > 0 } c })
                return Color.FromRgb(c.R, c.G, c.B);
        }
        catch
        {
            // PlatformSettings may be unavailable in offscreen headless tests.
        }

        if (TryGetColor(app, "SystemAccentColor", ThemeVariant.Default, out Color faAccent))
            return Color.FromRgb(faAccent.R, faAccent.G, faAccent.B);

        return FallbackAccent;
    }

    private sealed record AccentPalette(
        Color Accent,
        Color Hover,
        Color Press,
        Color Text,
        Color Soft,
        Color SoftHover,
        Color BorderSoft,
        Color Foreground,
        Color TourGlow);

    private static AccentPalette BuildLightPalette(Application app, Color baseAccent)
    {
        Color accent = TryGetBrushOrColor(app, "AccentFillColorDefaultBrush", "SystemAccentColorDark1", ThemeVariant.Light, out Color c)
            ? FlattenAlpha(c, Color.FromRgb(0xFF, 0xFF, 0xFF))
            : AdjustLightness(baseAccent, -0.06);

        Color hover = TryGetBrushOrColor(app, "AccentFillColorSecondaryBrush", "SystemAccentColor", ThemeVariant.Light, out Color h)
            ? FlattenAlpha(h, Color.FromRgb(0xFF, 0xFF, 0xFF))
            : Blend(accent, Color.FromRgb(0xFF, 0xFF, 0xFF), 0.10);

        Color press = TryGetBrushOrColor(app, "AccentFillColorTertiaryBrush", "SystemAccentColorDark2", ThemeVariant.Light, out Color p)
            ? FlattenAlpha(p, Color.FromRgb(0xFF, 0xFF, 0xFF))
            : Blend(accent, Color.FromRgb(0x00, 0x00, 0x00), 0.14);

        Color text = TryGetBrushOrColor(app, "AccentTextFillColorPrimaryBrush", "SystemAccentColorDark2", ThemeVariant.Light, out Color t)
            ? FlattenAlpha(t, Color.FromRgb(0xFF, 0xFF, 0xFF))
            : AdjustLightness(baseAccent, -0.14);

        // Enforce WCAG AA (>= 4.5:1) for accent text on Light card surface (#FFFFFF).
        text = EnsureContrast(text, Color.FromRgb(0xFF, 0xFF, 0xFF), targetRatio: 4.5, darken: true);

        Color fg = PickReadableForeground(accent);

        return new AccentPalette(
            Accent: accent,
            Hover: hover,
            Press: press,
            Text: text,
            Soft: Color.FromArgb(0x18, accent.R, accent.G, accent.B),
            SoftHover: Color.FromArgb(0x28, accent.R, accent.G, accent.B),
            BorderSoft: Color.FromArgb(0x4A, accent.R, accent.G, accent.B),
            Foreground: fg,
            TourGlow: Color.FromArgb(0x2A, accent.R, accent.G, accent.B));
    }

    private static AccentPalette BuildDarkPalette(Application app, Color baseAccent)
    {
        Color accent = TryGetBrushOrColor(app, "AccentFillColorDefaultBrush", "SystemAccentColorLight2", ThemeVariant.Dark, out Color c)
            ? FlattenAlpha(c, Color.FromRgb(0x26, 0x27, 0x2B))
            : AdjustLightness(baseAccent, +0.20);

        // Keep dark-mode accent vibrant/visible even if user picked a very dark Windows accent color.
        accent = EnsureContrast(accent, Color.FromRgb(0x26, 0x27, 0x2B), targetRatio: 3.6, darken: false);

        Color hover = TryGetBrushOrColor(app, "AccentFillColorSecondaryBrush", "SystemAccentColorLight3", ThemeVariant.Dark, out Color h)
            ? FlattenAlpha(h, Color.FromRgb(0x26, 0x27, 0x2B))
            : Blend(accent, Color.FromRgb(0xFF, 0xFF, 0xFF), 0.12);
        hover = EnsureContrast(hover, Color.FromRgb(0x26, 0x27, 0x2B), targetRatio: 3.8, darken: false);

        Color press = TryGetBrushOrColor(app, "AccentFillColorTertiaryBrush", "SystemAccentColorLight1", ThemeVariant.Dark, out Color p)
            ? FlattenAlpha(p, Color.FromRgb(0x26, 0x27, 0x2B))
            : Blend(accent, Color.FromRgb(0x00, 0x00, 0x00), 0.12);

        Color text = TryGetBrushOrColor(app, "AccentTextFillColorPrimaryBrush", "SystemAccentColorLight3", ThemeVariant.Dark, out Color t)
            ? FlattenAlpha(t, Color.FromRgb(0x26, 0x27, 0x2B))
            : AdjustLightness(baseAccent, +0.26);

        // Enforce WCAG AA (>= 4.5:1) for accent text on Dark card surface (#26272B).
        text = EnsureContrast(text, Color.FromRgb(0x26, 0x27, 0x2B), targetRatio: 4.5, darken: false);

        Color fg = PickReadableForeground(accent);

        return new AccentPalette(
            Accent: accent,
            Hover: hover,
            Press: press,
            Text: text,
            Soft: Color.FromArgb(0x24, accent.R, accent.G, accent.B),
            SoftHover: Color.FromArgb(0x36, accent.R, accent.G, accent.B),
            BorderSoft: Color.FromArgb(0x5C, accent.R, accent.G, accent.B),
            Foreground: fg,
            TourGlow: Color.FromArgb(0x34, accent.R, accent.G, accent.B));
    }

    private static void ApplyPaletteToThemeDictionaries(Application app, ThemeVariant variant, AccentPalette palette)
    {
        foreach (IStyle style in app.Styles)
        {
            VisitStyleResources(style, variant, palette);
        }

        if (app.Resources.ThemeDictionaries.TryGetValue(variant, out IThemeVariantProvider? appProvider) &&
            appProvider is ResourceDictionary appDict)
        {
            ApplyPaletteToDictionary(appDict, palette);
        }
    }

    private static void VisitStyleResources(IStyle style, ThemeVariant variant, AccentPalette palette)
    {
        if (style is Styles styles)
        {
            if (styles.Resources is ResourceDictionary rd &&
                rd.ThemeDictionaries.TryGetValue(variant, out IThemeVariantProvider? provider) &&
                provider is ResourceDictionary themeDict &&
                themeDict.ContainsKey("LpbAccentBrush"))
            {
                ApplyPaletteToDictionary(themeDict, palette);
            }

            foreach (IStyle child in styles)
                VisitStyleResources(child, variant, palette);
        }
        else if (style is Avalonia.Markup.Xaml.Styling.StyleInclude include && include.Loaded is IStyle loaded)
        {
            VisitStyleResources(loaded, variant, palette);
        }
    }

    private static void ApplyPaletteToDictionary(IResourceDictionary dict, AccentPalette palette)
    {
        SetColorAndBrush(dict, "LpbAccentColor", "LpbAccentBrush", palette.Accent);
        SetColorAndBrush(dict, "LpbAccentHoverColor", "LpbAccentHoverBrush", palette.Hover);
        SetColorAndBrush(dict, "LpbAccentPressColor", "LpbAccentPressBrush", palette.Press);
        SetColorAndBrush(dict, "LpbAccentTextColor", "LpbAccentTextBrush", palette.Text);
        SetColorAndBrush(dict, "LpbAccentSoftColor", "LpbAccentSoftBrush", palette.Soft);
        SetColorAndBrush(dict, "LpbAccentSoftHoverColor", "LpbAccentSoftHoverBrush", palette.SoftHover);
        SetColorAndBrush(dict, "LpbAccentBorderSoftColor", "LpbAccentBorderSoftBrush", palette.BorderSoft);
        SetColorAndBrush(dict, "LpbAccentFgColor", "LpbAccentFgBrush", palette.Foreground);
        SetColorAndBrush(dict, "LpbTourGlowColor", "LpbTourGlowBrush", palette.TourGlow);
    }

    private static void SetColorAndBrush(IResourceDictionary dict, string colorKey, string brushKey, Color color)
    {
        dict[colorKey] = color;
        dict[brushKey] = new SolidColorBrush(color);
    }

    private static bool TryGetBrushOrColor(Application app, string brushKey, string colorFallbackKey, ThemeVariant variant, out Color color)
    {
        if (app.TryGetResource(brushKey, variant, out object? bRes) && bRes is ISolidColorBrush sb)
        {
            byte alpha = (byte)Math.Clamp(Math.Round(sb.Color.A * Math.Clamp(sb.Opacity, 0.0, 1.0)), 0, 255);
            if (alpha > 0)
            {
                color = Color.FromArgb(alpha, sb.Color.R, sb.Color.G, sb.Color.B);
                return true;
            }
        }
        return TryGetColor(app, colorFallbackKey, variant, out color);
    }

    private static bool TryGetColor(Application app, string key, ThemeVariant variant, out Color color)
    {
        if (app.TryGetResource(key, variant, out object? res))
        {
            if (res is Color c && c.A > 0) { color = c; return true; }
            if (res is ISolidColorBrush sb && sb.Color.A > 0) { color = sb.Color; return true; }
        }
        color = default;
        return false;
    }

    private static Color FlattenAlpha(Color fg, Color bg)
    {
        if (fg.A == 255) return fg;
        double a = fg.A / 255.0;
        byte r = (byte)Math.Clamp(Math.Round(fg.R * a + bg.R * (1.0 - a)), 0, 255);
        byte g = (byte)Math.Clamp(Math.Round(fg.G * a + bg.G * (1.0 - a)), 0, 255);
        byte b = (byte)Math.Clamp(Math.Round(fg.B * a + bg.B * (1.0 - a)), 0, 255);
        return Color.FromRgb(r, g, b);
    }

    private static Color Blend(Color a, Color b, double t)
    {
        t = Math.Clamp(t, 0.0, 1.0);
        return Color.FromRgb(
            (byte)Math.Clamp(Math.Round(a.R + (b.R - a.R) * t), 0, 255),
            (byte)Math.Clamp(Math.Round(a.G + (b.G - a.G) * t), 0, 255),
            (byte)Math.Clamp(Math.Round(a.B + (b.B - a.B) * t), 0, 255));
    }

    private static Color AdjustLightness(Color c, double delta)
    {
        return delta >= 0
            ? Blend(c, Color.FromRgb(0xFF, 0xFF, 0xFF), delta)
            : Blend(c, Color.FromRgb(0x00, 0x00, 0x00), -delta);
    }

    private static Color PickReadableForeground(Color background)
    {
        Color white = Color.FromRgb(0xFF, 0xFF, 0xFF);
        Color dark = Color.FromRgb(0x0A, 0x0D, 0x14);
        return ContrastRatio(white, background) >= ContrastRatio(dark, background) ? white : dark;
    }

    private static Color EnsureContrast(Color fg, Color bg, double targetRatio, bool darken)
    {
        if (ContrastRatio(fg, bg) >= targetRatio)
            return fg;

        Color target = darken ? Color.FromRgb(0x00, 0x00, 0x00) : Color.FromRgb(0xFF, 0xFF, 0xFF);
        double lo = 0.0, hi = 1.0;
        Color best = target;
        for (int i = 0; i < 10; i++)
        {
            double mid = (lo + hi) * 0.5;
            Color candidate = Blend(fg, target, mid);
            if (ContrastRatio(candidate, bg) >= targetRatio)
            {
                best = candidate;
                hi = mid;
            }
            else
            {
                lo = mid;
            }
        }
        return best;
    }

    private static double ContrastRatio(Color a, Color b)
    {
        double l1 = RelativeLuminance(a);
        double l2 = RelativeLuminance(b);
        if (l2 > l1) (l1, l2) = (l2, l1);
        return (l1 + 0.05) / (l2 + 0.05);
    }

    private static double RelativeLuminance(Color c)
    {
        static double Linear(byte v)
        {
            double s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Linear(c.R) + 0.7152 * Linear(c.G) + 0.0722 * Linear(c.B);
    }
}
