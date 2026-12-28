using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using Avalonia.Data;
using Avalonia.Data.Core;
using Avalonia.Markup.Xaml;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Markup.Xaml.MarkupExtensions.CompiledBindings;
using LivePhotoBox.Models;

namespace LivePhotoBox.Services;

/// <summary>
/// Runtime localization provider for LivePhotoBox.
/// Bridges Core's IResourceProvider and exposes zero-reflection compiled XAML bindings
/// with lazy locale JSON loading and instant live language switching.
/// </summary>
public sealed class LocalizationService : IResourceProvider, INotifyPropertyChanged
{
    public static LocalizationService Instance { get; } = new();

    private readonly object _tableLock = new();
    private readonly Dictionary<string, IReadOnlyDictionary<string, string>> _tables = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, LocKeyBindingSource> _keySources = new(StringComparer.Ordinal);
    private string _currentLanguage = "zh-Hans";

    public event PropertyChangedEventHandler? PropertyChanged;
    public event EventHandler<string>? LanguageChanged;

    private LocalizationService()
    {
        int savedIndex = AppSettingsService.GetValue("LanguageIndex", 0);
        _currentLanguage = LanguageIndexToTag(savedIndex);
        EnsureLocaleLoaded(_currentLanguage);
        ApplyThreadCulture(_currentLanguage);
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
        {
            ApplyThreadCulture(normalized);
            return;
        }

        EnsureLocaleLoaded(normalized);
        _currentLanguage = normalized;
        ApplyThreadCulture(normalized);

        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrentLanguage)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsChineseUi)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
        foreach (var source in _keySources.Values)
            source.NotifyChanged();
        LanguageChanged?.Invoke(this, _currentLanguage);
    }

    internal LocKeyBindingSource GetKeySource(string key) =>
        _keySources.GetOrAdd(key, static k => new LocKeyBindingSource(k));

    private static void ApplyThreadCulture(string normalized)
    {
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
    }

    public string GetString(string key) => GetStringForLanguage(_currentLanguage, key);

    public string Format(string key, params object[] args)
    {
        string template = GetString(key);
        try
        {
            return string.Format(CultureInfo.CurrentUICulture, template, args);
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
        IReadOnlyDictionary<string, string>? table = EnsureLocaleLoaded(locale);
        if (table == null)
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

    private IReadOnlyDictionary<string, string>? EnsureLocaleLoaded(string locale)
    {
        lock (_tableLock)
        {
            if (_tables.TryGetValue(locale, out var existing))
                return existing;

            string path = Path.Combine(AppContext.BaseDirectory, "Assets", "Strings", $"{locale}.json");
            if (!File.Exists(path))
                return null;

            try
            {
                string json = File.ReadAllText(path);
                var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
                if (parsed != null)
                {
                    _tables[locale] = parsed;
                    return parsed;
                }
            }
            catch (Exception ex)
            {
                LogService.Warn($"LocalizationService: failed to load locale '{locale}': {ex.Message}", source: LogSource.System);
            }
            return null;
        }
    }

    private static string NormalizeLanguage(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag) || string.Equals(tag, "system", StringComparison.OrdinalIgnoreCase))
        {
            string ui = CultureInfo.CurrentUICulture.Name;
            if (string.IsNullOrEmpty(ui))
                ui = CultureInfo.InstalledUICulture.Name;
            return ui.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? "zh-Hans" : "en-US";
        }

        return tag.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? "zh-Hans" : "en-US";
    }

    internal sealed class LocKeyBindingSource(string key) : INotifyPropertyChanged
    {
        private static readonly PropertyChangedEventArgs ValueChangedArgs = new(nameof(Value));

        public string Value => Instance.GetString(key);
        public event PropertyChangedEventHandler? PropertyChanged;

        public void NotifyChanged() => PropertyChanged?.Invoke(this, ValueChangedArgs);
    }
}

/// <summary>
/// Zero-reflection compiled XAML MarkupExtension for live-updating localized strings: {loc:Loc Key}
/// </summary>
public sealed class LocExtension : MarkupExtension
{
    private static readonly CompiledBindingPath ValueBindingPath = new CompiledBindingPathBuilder()
        .Property(
            new ClrPropertyInfo(
                nameof(LocalizationService.LocKeyBindingSource.Value),
                static target => ((LocalizationService.LocKeyBindingSource)target).Value,
                null,
                typeof(string)),
            PropertyInfoAccessorFactory.CreateInpcPropertyAccessor)
        .Build();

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
        return new CompiledBindingExtension(ValueBindingPath)
        {
            Source = LocalizationService.Instance.GetKeySource(Key),
            Mode = BindingMode.OneWay
        };
    }
}
