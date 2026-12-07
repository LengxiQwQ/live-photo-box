using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace LivePhotoBox.Avalonia.Controls;

/// <summary>
/// Attached property for TextBlock that applies width-adaptive middle ellipsis ("prefix…tail.ext"),
/// preserving file extensions and trailing stem characters while using a bounded measurement cache.
/// </summary>
public static class AdaptiveFileName
{
    private const int KeepTailChars = 4;
    private const int FallbackTailChars = 9;
    private const double WidthChangeThreshold = 1.0;
    private const int MaxCacheEntries = 2048;

    private static readonly Dictionary<FitKey, string> FitCache = new(MaxCacheEntries);
    private static readonly object CacheLock = new();

    private readonly record struct FitKey(
        string Full,
        int QuantizedWidth,
        string FontFamily,
        double FontSize,
        int FontWeight);

    private sealed class TrimState
    {
        public double LastWidth = double.NaN;
        public Control? WidthSource;
        public EventHandler<SizeChangedEventArgs>? WidthSourceHandler;
    }

    public static readonly AttachedProperty<string?> FileNameProperty =
        AvaloniaProperty.RegisterAttached<TextBlock, string?>(
            "FileName",
            typeof(AdaptiveFileName));

    private static readonly AttachedProperty<TrimState?> StateProperty =
        AvaloniaProperty.RegisterAttached<TextBlock, TrimState?>(
            "TrimState",
            typeof(AdaptiveFileName));

    static AdaptiveFileName()
    {
        FileNameProperty.Changed.AddClassHandler<TextBlock>(OnFileNameChanged);
    }

    public static string? GetFileName(TextBlock obj) => obj.GetValue(FileNameProperty);
    public static void SetFileName(TextBlock obj, string? value) => obj.SetValue(FileNameProperty, value);

    private static void OnFileNameChanged(TextBlock tb, AvaloniaPropertyChangedEventArgs e)
    {
        TrimState? state = tb.GetValue(StateProperty);
        if (state == null)
        {
            state = new TrimState();
            tb.SetValue(StateProperty, state);
            tb.TextTrimming = TextTrimming.None;
            tb.TextWrapping = TextWrapping.NoWrap;
            tb.MaxLines = 1;
            tb.Loaded += OnTextBlockLoaded;
            tb.Unloaded += OnTextBlockUnloaded;
        }

        Refresh(tb, state);
    }

    private static void OnTextBlockLoaded(object? sender, RoutedEventArgs e)
    {
        if (sender is TextBlock tb && tb.GetValue(StateProperty) is TrimState state)
        {
            SyncWidthSource(tb, state);
            Refresh(tb, state);
        }
    }

    private static void OnTextBlockUnloaded(object? sender, RoutedEventArgs e)
    {
        if (sender is TextBlock tb && tb.GetValue(StateProperty) is TrimState state)
        {
            DetachWidthSource(state);
            state.LastWidth = double.NaN;
        }
    }

    private static void SyncWidthSource(TextBlock tb, TrimState state)
    {
        // Prefer an enclosing stretched Button or parent container whose width comes from Grid column allocation,
        // avoiding any shrink-wrap feedback loop from TextBlock's own desired width.
        Control target = tb.FindAncestorOfType<Button>() as Control
            ?? tb.Parent as Control
            ?? tb;
        if (ReferenceEquals(target, state.WidthSource))
            return;

        DetachWidthSource(state);
        state.WidthSource = target;
        state.WidthSourceHandler = (_, _) =>
        {
            double available = GetAvailableWidth(tb, state);
            if (double.IsNaN(state.LastWidth) || Math.Abs(available - state.LastWidth) > WidthChangeThreshold)
                Refresh(tb, state);
        };
        target.SizeChanged += state.WidthSourceHandler;
    }

    private static void DetachWidthSource(TrimState state)
    {
        if (state.WidthSource != null && state.WidthSourceHandler != null)
            state.WidthSource.SizeChanged -= state.WidthSourceHandler;
        state.WidthSource = null;
        state.WidthSourceHandler = null;
    }

    private static double GetAvailableWidth(TextBlock tb, TrimState state)
    {
        if (state.WidthSource is { Bounds.Width: > 0 } source && !ReferenceEquals(source, tb))
        {
            double rightInset = source is Button b ? b.Padding.Right + 2.0 : 2.0;
            Point? topLeft = tb.TranslatePoint(new Point(0, 0), source);
            if (topLeft is { X: >= 0 } pt && double.IsFinite(pt.X))
                return Math.Max(0, source.Bounds.Width - pt.X - rightInset);
            return Math.Max(0, source.Bounds.Width - rightInset - 22.0);
        }
        return tb.Bounds.Width > 0 ? tb.Bounds.Width : 0;
    }

    private static void Refresh(TextBlock tb, TrimState state)
    {
        SyncWidthSource(tb, state);

        string full = GetFileName(tb) ?? string.Empty;
        double available = GetAvailableWidth(tb, state);
        if (full.Length == 0)
        {
            if (tb.Text != string.Empty) tb.Text = string.Empty;
            state.LastWidth = available;
            return;
        }

        if (available <= 4)
        {
            if (tb.Text != full) tb.Text = full;
            state.LastWidth = available;
            return;
        }

        int quantized = Math.Max(1, (int)Math.Floor(available));
        var key = new FitKey(
            full,
            quantized,
            tb.FontFamily.Name ?? string.Empty,
            tb.FontSize,
            (int)tb.FontWeight);

        string fitted;
        lock (CacheLock)
        {
            if (!FitCache.TryGetValue(key, out fitted!))
            {
                fitted = ComputeMiddleEllipsis(full, available, tb);
                if (FitCache.Count >= MaxCacheEntries)
                    FitCache.Clear();
                FitCache[key] = fitted;
            }
        }

        if (!string.Equals(tb.Text, fitted, StringComparison.Ordinal))
            tb.Text = fitted;
        state.LastWidth = available;
    }

    private static string ComputeMiddleEllipsis(string full, double available, TextBlock tb)
    {
        var typeface = new Typeface(tb.FontFamily, tb.FontStyle, tb.FontWeight, tb.FontStretch);
        double fontSize = tb.FontSize > 0 ? tb.FontSize : 12.0;

        if (MeasureWidth(full, typeface, fontSize) <= available)
            return full;

        string tail = BuildTail(full);
        string minCandidate = "…" + tail;
        if (MeasureWidth(minCandidate, typeface, fontSize) > available)
        {
            // Narrower than even "…tail": keep as many tail chars as fit after ellipsis
            int loTail = 1, hiTail = tail.Length, bestTail = 0;
            while (loTail <= hiTail)
            {
                int mid = (loTail + hiTail) >> 1;
                string cand = "…" + tail[^mid..];
                if (MeasureWidth(cand, typeface, fontSize) <= available)
                {
                    bestTail = mid;
                    loTail = mid + 1;
                }
                else
                {
                    hiTail = mid - 1;
                }
            }
            return bestTail > 0 ? "…" + tail[^bestTail..] : "…";
        }

        int maxPrefix = Math.Max(0, full.Length - tail.Length - 1);
        int lo = 1, hi = maxPrefix, best = 0;
        while (lo <= hi)
        {
            int mid = (lo + hi) >> 1;
            string cand = string.Concat(full.AsSpan(0, mid), "…", tail);
            if (MeasureWidth(cand, typeface, fontSize) <= available)
            {
                best = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return best > 0 ? string.Concat(full.AsSpan(0, best), "…", tail) : minCandidate;
    }

    private static string BuildTail(string full)
    {
        string ext = Path.GetExtension(full);
        if (!string.IsNullOrEmpty(ext) && ext.Length <= 10 && full.Length > ext.Length)
        {
            int stemLen = full.Length - ext.Length;
            int keepStem = Math.Min(KeepTailChars, stemLen);
            return full.Substring(stemLen - keepStem, keepStem + ext.Length);
        }

        int fallbackKeep = Math.Min(FallbackTailChars, Math.Max(1, full.Length - 2));
        return full[^fallbackKeep..];
    }

    private static double MeasureWidth(string text, Typeface typeface, double fontSize)
    {
        var formatted = new FormattedText(
            text,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            typeface,
            fontSize,
            Brushes.Black);
        return formatted.WidthIncludingTrailingWhitespace;
    }
}
