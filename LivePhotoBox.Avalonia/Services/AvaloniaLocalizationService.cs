using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using Avalonia.Data;
using Avalonia.Markup.Xaml;
using LivePhotoBox.Services;

namespace LivePhotoBox.Avalonia.Services;

/// <summary>
/// Runtime localization provider for LivePhotoBox.Avalonia.
/// Bridges Core's IResourceProvider and exposes an observable indexer + XAML markup extension
/// for instant live language switching without app restart.
/// </summary>
public sealed class AvaloniaLocalizationService : IResourceProvider, INotifyPropertyChanged
{
    public static AvaloniaLocalizationService Instance { get; } = new();

    private readonly Dictionary<string, IReadOnlyDictionary<string, string>> _tables = new(StringComparer.OrdinalIgnoreCase);
    private string _currentLanguage = "zh-Hans";

    public event PropertyChangedEventHandler? PropertyChanged;
    public event EventHandler<string>? LanguageChanged;

    private AvaloniaLocalizationService()
    {
        LoadLocale("zh-Hans");
        LoadLocale("en-US");
        int savedIndex = AppSettingsService.GetValue("LanguageIndex", 0);
        _currentLanguage = LanguageIndexToTag(savedIndex);
    }

    public string CurrentLanguage => _currentLanguage;

    public bool IsChineseUi => _currentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);

    public string this[string key] => GetString(key);

    public static string LanguageIndexToTag(int languageIndex) => languageIndex switch
    {
        1 => "en-US",
        2 => "zh-Hans",
        _ => NormalizeLanguage("system")
    };

    public void ApplyLanguageIndex(int languageIndex)
    {
        SetLanguage(LanguageIndexToTag(languageIndex));
    }

    public void SetLanguage(string languageTag)
    {
        string normalized = NormalizeLanguage(languageTag);
        if (string.Equals(_currentLanguage, normalized, StringComparison.OrdinalIgnoreCase))
            return;

        _currentLanguage = normalized;
        try
        {
            var culture = new CultureInfo(normalized);
            CultureInfo.DefaultThreadCurrentUICulture = culture;
            CultureInfo.CurrentUICulture = culture;
        }
        catch
        {
            // Ignore culture switch errors.
        }

        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrentLanguage)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsChineseUi)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item"));
        LanguageChanged?.Invoke(this, _currentLanguage);
    }

    public string GetString(string key) => GetStringForLanguage(_currentLanguage, key);

    public string Format(string key, params object[] args)
    {
        string template = GetString(key);
        try
        {
            return string.Format(CultureInfo.CurrentCulture, template, args);
        }
        catch
        {
            return template;
        }
    }

    public string GetStringForLanguage(string languageTag, string key)
    {
        if (string.IsNullOrEmpty(key)) return string.Empty;
        string normalized = NormalizeLanguage(languageTag);

        if (TryLookup(normalized, key, out string value))
            return value;

        if (!string.Equals(normalized, "en-US", StringComparison.OrdinalIgnoreCase) &&
            TryLookup("en-US", key, out string fallbackValue))
        {
            return fallbackValue;
        }

        return key;
    }

    private bool TryLookup(string locale, string key, out string value)
    {
        value = string.Empty;
        if (!_tables.TryGetValue(locale, out var table))
            return false;

        if (table.TryGetValue(key, out var exact))
        {
            value = exact;
            return true;
        }

        // Support referencing resw keys with or without .Text / .Content suffixes.
        if (!key.Contains('.'))
        {
            if (table.TryGetValue(key + ".Text", out var textVal))
            {
                value = textVal;
                return true;
            }
            if (table.TryGetValue(key + ".Content", out var contentVal))
            {
                value = contentVal;
                return true;
            }
        }
        else
        {
            int dotIdx = key.IndexOf('.');
            string stem = key[..dotIdx];
            if (table.TryGetValue(stem, out var stemVal))
            {
                value = stemVal;
                return true;
            }
        }

        return false;
    }

    private void LoadLocale(string locale)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Assets", "Strings", $"{locale}.json");
        if (!File.Exists(path))
            return;

        try
        {
            string json = File.ReadAllText(path);
            var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            if (parsed != null)
            {
                _tables[locale] = parsed;
            }
        }
        catch
        {
            // Keep fallback behavior if locale JSON fails to load.
        }
    }

    private static string NormalizeLanguage(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag) || string.Equals(tag, "system", StringComparison.OrdinalIgnoreCase))
        {
            string ui = CultureInfo.InstalledUICulture.Name;
            if (string.IsNullOrEmpty(ui))
                ui = CultureInfo.CurrentUICulture.Name;
            return ui.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? "zh-Hans" : "en-US";
        }

        return tag.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? "zh-Hans" : "en-US";
    }
}

/// <summary>
/// XAML MarkupExtension for live-updating localized strings: {loc:Loc Key}
/// </summary>
public sealed class LocExtension : MarkupExtension
{
    public LocExtension()
    {
    }

    public LocExtension(string key)
    {
        Key = key;
    }

    public string Key { get; set; } = string.Empty;

    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        return new Binding($"[{Key}]")
        {
            Source = AvaloniaLocalizationService.Instance,
            Mode = BindingMode.OneWay
        };
    }
}
