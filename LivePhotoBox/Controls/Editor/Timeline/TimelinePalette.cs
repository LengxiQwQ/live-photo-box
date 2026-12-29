using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;

namespace LivePhotoBox.Controls.Editor.Timeline;

/// <summary>
/// Theme-aware pre-cached brushes, pens, dash styles, geometries, typefaces, and DPI-scaled
/// directional bracket trim cursors. Guarantees zero per-frame brush/pen allocations during Render().
/// </summary>
internal sealed class TimelinePalette
{
    public IBrush TrackBg { get; }
    public IBrush RulerBg { get; }
    public IPen RulerBorderPen { get; }
    public IPen RulerMajorTickPen { get; }
    public IPen RulerMinorTickPen { get; }
    public IBrush RulerTextBrush { get; }
    public IBrush PlaceholderEven { get; }
    public IBrush PlaceholderOdd { get; }
    public IPen ClipIdleBorderPen { get; }
    public IPen ClipHoverBorderPen { get; }
    public IPen ClipSelectedBorderPen { get; }
    public IPen LinkedAudioBorderPen { get; }
    public IBrush ClipHandleBrush { get; }
    public IPen ClipHandleGripPen { get; }
    public IBrush StaticClipBadgeBg { get; }
    public IBrush StaticClipBadgeFg { get; }
    public IPen ChainLinkPen { get; }
    public IPen ReorderInsertPen { get; }
    public IBrush FloatingShadowBrush { get; }
    public IBrush FloatingAudioShadowBrush { get; }
    public IBrush CurrentPinFill { get; }
    public IPen PinStrokePen { get; }
    public IBrush StarFill { get; }
    public IPen StarOutlinePen { get; }
    public IBrush OriginalPinFill { get; }
    public IPen OriginalPinStrokePen { get; }
    public IBrush OriginalPinStarFill { get; }
    public IBrush AudioTrackBg { get; }
    public IBrush AudioMutedBg { get; }
    public IPen AudioGridLinePen { get; }
    public IBrush AudioEmptyTextBrush { get; }
    public IBrush WaveformActive { get; }
    public IBrush WaveformPeakCap { get; }
    public IBrush WaveformClipAccent { get; }
    public IBrush WaveformDimmed { get; }
    public IPen WaveformBaselinePen { get; }
    public IBrush UnplayedTailVeilBrush { get; }
    public IPen UnplayedTailHatchPen { get; }
    public IPen UnplayedTailCutPen { get; }
    public IBrush UnplayedTailPillBg { get; }
    public IPen HoverGhostPen { get; }
    public IPen SnapGuidePen { get; }
    public IBrush PlayheadSpanTint { get; }
    public IBrush PlayheadSpanBarBrush { get; }
    public IBrush PlayheadFill { get; }
    public IPen PlayheadLinePen { get; }
    public IPen PlayheadHaloPen { get; }
    public IPen PlayheadCapStrokePen { get; }
    public IBrush ReplacedBadgeBg { get; }
    public IBrush ReplacedBadgeFg { get; }
    public IBrush FrameAudioPillBg { get; }
    public IBrush FrameAudioPillFg { get; }
    public IPen DropInsertPen { get; }
    public IBrush FrameDropTintBrush { get; }
    public IBrush FrameSelectedTintBrush { get; }
    public IBrush FrameGhostStackBrush { get; }

    public static readonly Typeface UiTypeface = new(LpbTypography.UiFontFamily);
    public static readonly Typeface UiSemiBoldTypeface = new(LpbTypography.UiFontFamily, FontStyle.Normal, FontWeight.SemiBold);
    public static readonly StreamGeometry UnitPlayheadCapGeometry = CreateUnitPlayheadCapGeometry();
    public static readonly StreamGeometry UnitFivePointStarGeometry = CreateUnitFivePointStarGeometry();
    public static readonly Cursor HandCursor = new(StandardCursorType.Hand);
    public static readonly Cursor SizeAllCursor = new(StandardCursorType.SizeAll);
    private static readonly Cursor FallbackSizeWestEastCursor = new(StandardCursorType.SizeWestEast);

    private static TimelinePalette _light = Create(isDark: false);
    private static TimelinePalette _dark = Create(isDark: true);
    private static readonly Dictionary<(bool IsStartEdge, int ScaleBucketPct), Cursor> TrimCursorCache = new();

    static TimelinePalette()
    {
        LpbSystemAccent.AccentChanged += (_, _) =>
        {
            _light = Create(isDark: false);
            _dark = Create(isDark: true);
        };
    }

    public static TimelinePalette Get(bool isDark) => isDark ? _dark : _light;

    /// <summary>
    /// Returns a DPI-scaled PR-style directional bracket trim cursor ([→ or ←]),
    /// cached per (edge, quarter-scale DPI bucket) so 125%/150%/200%/4K displays stay razor-sharp.
    /// </summary>
    public static Cursor GetDirectionalTrimCursor(bool isStartEdge, double renderScaling)
    {
        double safeScale = double.IsFinite(renderScaling) && renderScaling > 0.0 ? renderScaling : 1.0;
        double bucket = Math.Clamp(Math.Round(safeScale * 4.0) / 4.0, 1.0, 3.0);
        int bucketPct = (int)Math.Round(bucket * 100.0);
        var key = (isStartEdge, bucketPct);

        if (TrimCursorCache.TryGetValue(key, out var cached))
            return cached;

        try
        {
            var created = CreateBracketTrimCursor(isStartEdge, bucket);
            TrimCursorCache[key] = created;
            return created;
        }
        catch
        {
            return FallbackSizeWestEastCursor;
        }
    }

    private TimelinePalette(
        IBrush trackBg,
        IBrush rulerBg,
        IPen rulerBorderPen,
        IPen rulerMajorTickPen,
        IPen rulerMinorTickPen,
        IBrush rulerTextBrush,
        IBrush placeholderEven,
        IBrush placeholderOdd,
        IPen clipIdleBorderPen,
        IPen clipHoverBorderPen,
        IPen clipSelectedBorderPen,
        IPen linkedAudioBorderPen,
        IBrush clipHandleBrush,
        IPen clipHandleGripPen,
        IBrush staticClipBadgeBg,
        IBrush staticClipBadgeFg,
        IPen chainLinkPen,
        IPen reorderInsertPen,
        IBrush floatingShadowBrush,
        IBrush floatingAudioShadowBrush,
        IBrush currentPinFill,
        IPen pinStrokePen,
        IBrush starFill,
        IPen starOutlinePen,
        IBrush originalPinFill,
        IPen originalPinStrokePen,
        IBrush originalPinStarFill,
        IBrush audioTrackBg,
        IBrush audioMutedBg,
        IPen audioGridLinePen,
        IBrush audioEmptyTextBrush,
        IBrush waveformActive,
        IBrush waveformPeakCap,
        IBrush waveformClipAccent,
        IBrush waveformDimmed,
        IPen waveformBaselinePen,
        IBrush unplayedTailVeilBrush,
        IPen unplayedTailHatchPen,
        IPen unplayedTailCutPen,
        IBrush unplayedTailPillBg,
        IPen hoverGhostPen,
        IPen snapGuidePen,
        IBrush playheadSpanTint,
        IBrush playheadSpanBarBrush,
        IBrush playheadFill,
        IPen playheadLinePen,
        IPen playheadHaloPen,
        IPen playheadCapStrokePen,
        IBrush replacedBadgeBg,
        IBrush replacedBadgeFg,
        IBrush frameAudioPillBg,
        IBrush frameAudioPillFg,
        IPen dropInsertPen,
        IBrush frameDropTintBrush,
        IBrush frameSelectedTintBrush,
        IBrush frameGhostStackBrush)
    {
        TrackBg = trackBg;
        RulerBg = rulerBg;
        RulerBorderPen = rulerBorderPen;
        RulerMajorTickPen = rulerMajorTickPen;
        RulerMinorTickPen = rulerMinorTickPen;
        RulerTextBrush = rulerTextBrush;
        PlaceholderEven = placeholderEven;
        PlaceholderOdd = placeholderOdd;
        ClipIdleBorderPen = clipIdleBorderPen;
        ClipHoverBorderPen = clipHoverBorderPen;
        ClipSelectedBorderPen = clipSelectedBorderPen;
        LinkedAudioBorderPen = linkedAudioBorderPen;
        ClipHandleBrush = clipHandleBrush;
        ClipHandleGripPen = clipHandleGripPen;
        StaticClipBadgeBg = staticClipBadgeBg;
        StaticClipBadgeFg = staticClipBadgeFg;
        ChainLinkPen = chainLinkPen;
        ReorderInsertPen = reorderInsertPen;
        FloatingShadowBrush = floatingShadowBrush;
        FloatingAudioShadowBrush = floatingAudioShadowBrush;
        CurrentPinFill = currentPinFill;
        PinStrokePen = pinStrokePen;
        StarFill = starFill;
        StarOutlinePen = starOutlinePen;
        OriginalPinFill = originalPinFill;
        OriginalPinStrokePen = originalPinStrokePen;
        OriginalPinStarFill = originalPinStarFill;
        AudioTrackBg = audioTrackBg;
        AudioMutedBg = audioMutedBg;
        AudioGridLinePen = audioGridLinePen;
        AudioEmptyTextBrush = audioEmptyTextBrush;
        WaveformActive = waveformActive;
        WaveformPeakCap = waveformPeakCap;
        WaveformClipAccent = waveformClipAccent;
        WaveformDimmed = waveformDimmed;
        WaveformBaselinePen = waveformBaselinePen;
        UnplayedTailVeilBrush = unplayedTailVeilBrush;
        UnplayedTailHatchPen = unplayedTailHatchPen;
        UnplayedTailCutPen = unplayedTailCutPen;
        UnplayedTailPillBg = unplayedTailPillBg;
        HoverGhostPen = hoverGhostPen;
        SnapGuidePen = snapGuidePen;
        PlayheadSpanTint = playheadSpanTint;
        PlayheadSpanBarBrush = playheadSpanBarBrush;
        PlayheadFill = playheadFill;
        PlayheadLinePen = playheadLinePen;
        PlayheadHaloPen = playheadHaloPen;
        PlayheadCapStrokePen = playheadCapStrokePen;
        ReplacedBadgeBg = replacedBadgeBg;
        ReplacedBadgeFg = replacedBadgeFg;
        FrameAudioPillBg = frameAudioPillBg;
        FrameAudioPillFg = frameAudioPillFg;
        DropInsertPen = dropInsertPen;
        FrameDropTintBrush = frameDropTintBrush;
        FrameSelectedTintBrush = frameSelectedTintBrush;
        FrameGhostStackBrush = frameGhostStackBrush;
    }

    private static readonly Color BadgeDarkFgColor = Color.FromRgb(0x0B, 0x0E, 0x14);
    private static readonly Color BadgeLightFgColor = Colors.White;

    private static TimelinePalette Create(bool isDark)
    {
        Color sysAccent = LpbSystemAccent.ResolveAccentColor(isDarkOverride: isDark);
        var accent = new SolidColorBrush(sysAccent);
        var (replacedBadgeBg, replacedBadgeFg) = ResolveReplacedBadgeColors(sysAccent, isDark);
        var dropInsertPen = new Pen(accent, 2.5);
        var frameDropTint = new SolidColorBrush(Color.FromArgb(64, sysAccent.R, sysAccent.G, sysAccent.B));
        var frameSelectedTint = new SolidColorBrush(Color.FromArgb(30, sysAccent.R, sysAccent.G, sysAccent.B));
        var staticBadgeBg = new SolidColorBrush(Color.FromArgb(195, 15, 23, 42));
        var chainLinkPen = new Pen(Brushes.White, 1.25);
        var starOutlinePen = new Pen(Brushes.White, 0.35);
        var origPinBrush = new SolidColorBrush(Color.FromRgb(100, 116, 139));
        var origPinFill = new SolidColorBrush(Color.FromArgb(46, 100, 116, 139));
        var origPinStroke = new Pen(origPinBrush, 1.4);
        var cutDash = new DashStyle(new[] { 3.0, 2.0 }, 0.0);

        if (isDark)
        {
            return new TimelinePalette(
                trackBg: new SolidColorBrush(Color.FromRgb(22, 24, 29)),
                rulerBg: new SolidColorBrush(Color.FromRgb(28, 31, 38)),
                rulerBorderPen: new Pen(new SolidColorBrush(Color.FromArgb(45, 255, 255, 255)), 1.0),
                rulerMajorTickPen: new Pen(new SolidColorBrush(Color.FromArgb(140, 255, 255, 255)), 1.0),
                rulerMinorTickPen: new Pen(new SolidColorBrush(Color.FromArgb(65, 255, 255, 255)), 1.0),
                rulerTextBrush: new SolidColorBrush(Color.FromArgb(190, 226, 232, 240)),
                placeholderEven: new SolidColorBrush(Color.FromRgb(38, 42, 50)),
                placeholderOdd: new SolidColorBrush(Color.FromRgb(33, 37, 44)),
                clipIdleBorderPen: new Pen(new SolidColorBrush(Color.FromArgb(55, 255, 255, 255)), 1.0),
                clipHoverBorderPen: new Pen(new SolidColorBrush(Color.FromArgb(145, 255, 255, 255)), 1.25),
                clipSelectedBorderPen: new Pen(accent, 2.0),
                linkedAudioBorderPen: new Pen(new SolidColorBrush(Color.FromArgb(150, sysAccent.R, sysAccent.G, sysAccent.B)), 1.25),
                clipHandleBrush: new SolidColorBrush(Color.FromRgb(248, 250, 252)),
                clipHandleGripPen: new Pen(new SolidColorBrush(Color.FromRgb(30, 41, 59)), 1.0),
                staticClipBadgeBg: staticBadgeBg,
                staticClipBadgeFg: Brushes.White,
                chainLinkPen: chainLinkPen,
                reorderInsertPen: dropInsertPen,
                floatingShadowBrush: new SolidColorBrush(Color.FromArgb(95, 0, 0, 0)),
                floatingAudioShadowBrush: new SolidColorBrush(Color.FromArgb(80, 0, 0, 0)),
                currentPinFill: new SolidColorBrush(Color.FromRgb(245, 158, 11)),
                pinStrokePen: new Pen(new SolidColorBrush(Color.FromRgb(24, 24, 27)), 1.2),
                starFill: Brushes.White,
                starOutlinePen: starOutlinePen,
                originalPinFill: origPinFill,
                originalPinStrokePen: origPinStroke,
                originalPinStarFill: origPinBrush,
                audioTrackBg: new SolidColorBrush(Color.FromRgb(27, 35, 44)),
                audioMutedBg: new SolidColorBrush(Color.FromRgb(34, 36, 42)),
                audioGridLinePen: new Pen(new SolidColorBrush(Color.FromArgb(28, 255, 255, 255)), 1.0),
                audioEmptyTextBrush: new SolidColorBrush(Color.FromArgb(140, 203, 213, 225)),
                waveformActive: new SolidColorBrush(Color.FromRgb(45, 212, 191)),
                waveformPeakCap: new SolidColorBrush(Color.FromRgb(153, 246, 228)),
                waveformClipAccent: new SolidColorBrush(Color.FromRgb(251, 146, 60)),
                waveformDimmed: new SolidColorBrush(Color.FromArgb(75, 148, 163, 184)),
                waveformBaselinePen: new Pen(new SolidColorBrush(Color.FromArgb(55, 148, 163, 184)), 1.0),
                unplayedTailVeilBrush: new SolidColorBrush(Color.FromArgb(155, 16, 18, 22)),
                unplayedTailHatchPen: new Pen(new SolidColorBrush(Color.FromArgb(65, 226, 232, 240)), 1.0),
                unplayedTailCutPen: new Pen(new SolidColorBrush(Color.FromArgb(175, 148, 163, 184)), 1.2, cutDash),
                unplayedTailPillBg: new SolidColorBrush(Color.FromArgb(185, 24, 27, 34)),
                hoverGhostPen: new Pen(new SolidColorBrush(Color.FromArgb(80, 255, 255, 255)), 1.0),
                snapGuidePen: new Pen(new SolidColorBrush(Color.FromArgb(220, 250, 204, 21)), 1.25),
                playheadSpanTint: new SolidColorBrush(Color.FromArgb(46, sysAccent.R, sysAccent.G, sysAccent.B)),
                playheadSpanBarBrush: accent,
                playheadFill: new SolidColorBrush(Color.FromRgb(248, 250, 252)),
                playheadLinePen: new Pen(new SolidColorBrush(Color.FromRgb(248, 250, 252)), 1.5),
                playheadHaloPen: new Pen(new SolidColorBrush(Color.FromArgb(150, 0, 0, 0)), 3.5),
                playheadCapStrokePen: new Pen(new SolidColorBrush(Color.FromRgb(15, 23, 42)), 1.0),
                replacedBadgeBg: replacedBadgeBg,
                replacedBadgeFg: replacedBadgeFg,
                frameAudioPillBg: new SolidColorBrush(Color.FromArgb(224, 28, 31, 38)),
                frameAudioPillFg: new SolidColorBrush(Color.FromRgb(186, 198, 214)),
                dropInsertPen: dropInsertPen,
                frameDropTintBrush: frameDropTint,
                frameSelectedTintBrush: frameSelectedTint,
                frameGhostStackBrush: new SolidColorBrush(Color.FromArgb(190, 44, 49, 58)));
        }

        return new TimelinePalette(
            trackBg: new SolidColorBrush(Color.FromRgb(243, 245, 248)),
            rulerBg: new SolidColorBrush(Color.FromRgb(249, 250, 252)),
            rulerBorderPen: new Pen(new SolidColorBrush(Color.FromArgb(28, 15, 23, 42)), 1.0),
            rulerMajorTickPen: new Pen(new SolidColorBrush(Color.FromArgb(110, 15, 23, 42)), 1.0),
            rulerMinorTickPen: new Pen(new SolidColorBrush(Color.FromArgb(48, 15, 23, 42)), 1.0),
            rulerTextBrush: new SolidColorBrush(Color.FromRgb(71, 85, 105)),
            placeholderEven: new SolidColorBrush(Color.FromRgb(226, 232, 240)),
            placeholderOdd: new SolidColorBrush(Color.FromRgb(217, 224, 233)),
            clipIdleBorderPen: new Pen(new SolidColorBrush(Color.FromArgb(48, 15, 23, 42)), 1.0),
            clipHoverBorderPen: new Pen(new SolidColorBrush(Color.FromArgb(130, 15, 23, 42)), 1.25),
            clipSelectedBorderPen: new Pen(accent, 2.0),
            linkedAudioBorderPen: new Pen(new SolidColorBrush(Color.FromArgb(145, sysAccent.R, sysAccent.G, sysAccent.B)), 1.25),
            clipHandleBrush: Brushes.White,
            clipHandleGripPen: new Pen(new SolidColorBrush(Color.FromRgb(51, 65, 85)), 1.0),
            staticClipBadgeBg: staticBadgeBg,
            staticClipBadgeFg: Brushes.White,
            chainLinkPen: chainLinkPen,
            reorderInsertPen: dropInsertPen,
            floatingShadowBrush: new SolidColorBrush(Color.FromArgb(90, 0, 0, 0)),
            floatingAudioShadowBrush: new SolidColorBrush(Color.FromArgb(75, 0, 0, 0)),
            currentPinFill: new SolidColorBrush(Color.FromRgb(217, 119, 6)),
            pinStrokePen: new Pen(Brushes.White, 1.2),
            starFill: Brushes.White,
            starOutlinePen: starOutlinePen,
            originalPinFill: origPinFill,
            originalPinStrokePen: origPinStroke,
            originalPinStarFill: origPinBrush,
            audioTrackBg: new SolidColorBrush(Color.FromRgb(233, 242, 247)),
            audioMutedBg: new SolidColorBrush(Color.FromRgb(234, 237, 241)),
            audioGridLinePen: new Pen(new SolidColorBrush(Color.FromArgb(24, 15, 23, 42)), 1.0),
            audioEmptyTextBrush: new SolidColorBrush(Color.FromRgb(100, 116, 139)),
            waveformActive: new SolidColorBrush(Color.FromRgb(13, 148, 136)),
            waveformPeakCap: new SolidColorBrush(Color.FromRgb(45, 212, 191)),
            waveformClipAccent: new SolidColorBrush(Color.FromRgb(234, 88, 12)),
            waveformDimmed: new SolidColorBrush(Color.FromArgb(80, 100, 116, 139)),
            waveformBaselinePen: new Pen(new SolidColorBrush(Color.FromArgb(55, 100, 116, 139)), 1.0),
            unplayedTailVeilBrush: new SolidColorBrush(Color.FromArgb(145, 210, 214, 222)),
            unplayedTailHatchPen: new Pen(new SolidColorBrush(Color.FromArgb(75, 71, 85, 105)), 1.0),
            unplayedTailCutPen: new Pen(new SolidColorBrush(Color.FromArgb(190, 100, 116, 139)), 1.2, cutDash),
            unplayedTailPillBg: new SolidColorBrush(Color.FromArgb(200, 241, 245, 249)),
            hoverGhostPen: new Pen(new SolidColorBrush(Color.FromArgb(70, 15, 23, 42)), 1.0),
            snapGuidePen: new Pen(new SolidColorBrush(Color.FromRgb(217, 119, 6)), 1.25),
            playheadSpanTint: new SolidColorBrush(Color.FromArgb(42, sysAccent.R, sysAccent.G, sysAccent.B)),
            playheadSpanBarBrush: accent,
            playheadFill: new SolidColorBrush(Color.FromRgb(15, 23, 42)),
            playheadLinePen: new Pen(new SolidColorBrush(Color.FromRgb(15, 23, 42)), 1.5),
            playheadHaloPen: new Pen(new SolidColorBrush(Color.FromArgb(170, 255, 255, 255)), 3.5),
            playheadCapStrokePen: new Pen(Brushes.White, 1.0),
            replacedBadgeBg: replacedBadgeBg,
            replacedBadgeFg: replacedBadgeFg,
            frameAudioPillBg: new SolidColorBrush(Color.FromArgb(232, 241, 245, 249)),
            frameAudioPillFg: new SolidColorBrush(Color.FromRgb(71, 85, 105)),
            dropInsertPen: dropInsertPen,
            frameDropTintBrush: frameDropTint,
            frameSelectedTintBrush: frameSelectedTint,
            frameGhostStackBrush: new SolidColorBrush(Color.FromArgb(215, 226, 232, 240)));
    }

    private static (IBrush Bg, IBrush Fg) ResolveReplacedBadgeColors(Color sysAccent, bool isDark)
    {
        Color? themeFg = TryResolveAccentForegroundColor(isDark);
        double darkRatio = ContrastRatio(sysAccent, BadgeDarkFgColor);
        double lightRatio = ContrastRatio(sysAccent, BadgeLightFgColor);

        Color fgColor;
        bool useDarkFg;
        if (themeFg is Color appFg && ContrastRatio(sysAccent, appFg) >= 7.0)
        {
            fgColor = appFg;
            useDarkFg = RelativeLuminance(appFg) < 0.5;
        }
        else
        {
            useDarkFg = darkRatio >= lightRatio;
            fgColor = useDarkFg ? BadgeDarkFgColor : BadgeLightFgColor;
        }

        // Target >= 7.5:1 opaque so even with alpha=238 (~93.3%) over arbitrary thumbnail pixels,
        // the rendered badge text consistently satisfies >= 7:1 WCAG AAA contrast.
        Color bgRgb = EnsureContrast(sysAccent, fgColor, targetRatio: 7.5, lighten: useDarkFg);
        IBrush bgBrush = new SolidColorBrush(Color.FromArgb(238, bgRgb.R, bgRgb.G, bgRgb.B));
        IBrush fgBrush = fgColor == BadgeLightFgColor ? Brushes.White : new SolidColorBrush(fgColor);
        return (bgBrush, fgBrush);
    }

    private static Color? TryResolveAccentForegroundColor(bool isDark)
    {
        var app = Application.Current;
        if (app == null) return null;

        ThemeVariant variant = isDark ? ThemeVariant.Dark : ThemeVariant.Light;
        if (app.TryGetResource("LpbAccentFgColor", variant, out object? cRes) && cRes is Color c && c.A > 0)
            return Color.FromRgb(c.R, c.G, c.B);
        if (app.TryGetResource("LpbAccentFgBrush", variant, out object? bRes) && bRes is ISolidColorBrush sb && sb.Color.A > 0)
            return Color.FromRgb(sb.Color.R, sb.Color.G, sb.Color.B);
        return null;
    }

    private static Color EnsureContrast(Color bg, Color fg, double targetRatio, bool lighten)
    {
        if (ContrastRatio(bg, fg) >= targetRatio)
            return bg;

        Color target = lighten ? Colors.White : Color.FromRgb(0x00, 0x00, 0x00);
        double lo = 0.0, hi = 1.0;
        Color best = target;
        for (int i = 0; i < 12; i++)
        {
            double mid = (lo + hi) * 0.5;
            Color candidate = Color.FromRgb(
                (byte)Math.Clamp(Math.Round(bg.R + (target.R - bg.R) * mid), 0, 255),
                (byte)Math.Clamp(Math.Round(bg.G + (target.G - bg.G) * mid), 0, 255),
                (byte)Math.Clamp(Math.Round(bg.B + (target.B - bg.B) * mid), 0, 255));
            if (ContrastRatio(candidate, fg) >= targetRatio)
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

    private static StreamGeometry CreateUnitPlayheadCapGeometry()
    {
        var g = new StreamGeometry();
        using var c = g.Open();
        c.BeginFigure(new Point(-5.0, 12.5), true);
        c.LineTo(new Point(5.0, 12.5));
        c.LineTo(new Point(5.0, 17.5));
        c.LineTo(new Point(0.0, 22.5));
        c.LineTo(new Point(-5.0, 17.5));
        c.EndFigure(true);
        return g;
    }

    private static StreamGeometry CreateUnitFivePointStarGeometry()
    {
        var g = new StreamGeometry();
        using var c = g.Open();
        const double innerR = 0.44;
        for (int i = 0; i < 10; i++)
        {
            double angle = -Math.PI * 0.5 + i * Math.PI / 5.0;
            double r = (i & 1) == 0 ? 1.0 : innerR;
            var pt = new Point(Math.Cos(angle) * r, Math.Sin(angle) * r);
            if (i == 0) c.BeginFigure(pt, true);
            else c.LineTo(pt);
        }
        c.EndFigure(true);
        return g;
    }

    private static Cursor CreateBracketTrimCursor(bool isStartEdge, double scale)
    {
        int size = Math.Max(24, (int)Math.Round(24.0 * scale));
        double dpi = 96.0 * scale;
        var wb = new WriteableBitmap(new PixelSize(size, size), new Vector(dpi, dpi), PixelFormat.Bgra8888, AlphaFormat.Premul);
        using (var fb = wb.Lock())
        {
            byte[] buf = new byte[size * size * 4];

            void FillScaledRect(double x0, double y0, double w, double h, byte r, byte g, byte b)
            {
                int px0 = Math.Clamp((int)Math.Round(x0 * scale), 0, size);
                int py0 = Math.Clamp((int)Math.Round(y0 * scale), 0, size);
                int px1 = Math.Clamp((int)Math.Round((x0 + w) * scale), Math.Min(size, px0 + 1), size);
                int py1 = Math.Clamp((int)Math.Round((y0 + h) * scale), Math.Min(size, py0 + 1), size);
                for (int y = py0; y < py1; y++)
                {
                    int rowOffset = y * size * 4;
                    for (int x = px0; x < px1; x++)
                    {
                        int off = rowOffset + x * 4;
                        buf[off] = b;
                        buf[off + 1] = g;
                        buf[off + 2] = r;
                        buf[off + 3] = 255;
                    }
                }
            }

            if (isStartEdge)
            {
                // White high-contrast outline
                FillScaledRect(6, 3, 4, 18, 255, 255, 255);
                FillScaledRect(6, 3, 9, 4, 255, 255, 255);
                FillScaledRect(6, 17, 9, 4, 255, 255, 255);
                // Red bracket [
                FillScaledRect(7, 4, 2, 16, 239, 68, 68);
                FillScaledRect(7, 4, 7, 2, 239, 68, 68);
                FillScaledRect(7, 18, 7, 2, 239, 68, 68);
                // Right arrow →
                FillScaledRect(12, 10.5, 7, 3, 255, 255, 255);
                FillScaledRect(15.5, 8.5, 2.5, 7, 255, 255, 255);
                FillScaledRect(17.5, 9.5, 2.5, 5, 255, 255, 255);
                FillScaledRect(13, 11, 6, 2, 239, 68, 68);
                FillScaledRect(16, 9.5, 1.5, 5, 239, 68, 68);
            }
            else
            {
                // White high-contrast outline
                FillScaledRect(14, 3, 4, 18, 255, 255, 255);
                FillScaledRect(9, 3, 9, 4, 255, 255, 255);
                FillScaledRect(9, 17, 9, 4, 255, 255, 255);
                // Red bracket ]
                FillScaledRect(15, 4, 2, 16, 239, 68, 68);
                FillScaledRect(10, 4, 7, 2, 239, 68, 68);
                FillScaledRect(10, 18, 7, 2, 239, 68, 68);
                // Left arrow ←
                FillScaledRect(5, 10.5, 7, 3, 255, 255, 255);
                FillScaledRect(6, 8.5, 2.5, 7, 255, 255, 255);
                FillScaledRect(4, 9.5, 2.5, 5, 255, 255, 255);
                FillScaledRect(5, 11, 6, 2, 239, 68, 68);
                FillScaledRect(6.5, 9.5, 1.5, 5, 239, 68, 68);
            }

            Marshal.Copy(buf, 0, fb.Address, buf.Length);
        }
        return new Cursor(wb, new PixelPoint(size / 2, size / 2));
    }
}
