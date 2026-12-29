using System;
using System.Globalization;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using LivePhotoBox.Models;
using LivePhotoBox.Services;

namespace LivePhotoBox.Controls.Editor;

public partial class EditTimelineControl
{
    private bool _syncHold;
    private long[] _holdTimes = [];
    private long[] _originalTimes = [];
    private string? _lastHoldUnitsLanguage;

    private string HoldMode => HoldUnit.SelectedIndex switch { 1 => "fps", 2 => "factor", 3 => "total", _ => "ms" };

    private void ShowHoldFlyout() => FrameDurationButton.Flyout?.ShowAt(FrameDurationButton);

    private void OnHoldOpened(object? sender, EventArgs e)
    {
        if (_vm == null) return;
        UserSeekStarted?.Invoke();
        _holdTimes = _vm.SelectedPictureTimes();
        _originalTimes = _vm.SelectedPictureTimes(true);
        if (_holdTimes.Length == 0) return;

        _syncHold = true;
        HoldTitle.Text = ResourceService.Format("EditTimeline_HoldTitleFmt", _holdTimes.Length);
        HoldOriginal.Text = ResourceService.Format("EditTimeline_HoldOriginalFmt", _holdTimes.Sum() / 1000d);

        string currentLang = LocalizationService.Instance.CurrentLanguage;
        if (!string.Equals(_lastHoldUnitsLanguage, currentLang, StringComparison.OrdinalIgnoreCase))
        {
            _lastHoldUnitsLanguage = currentLang;
            HoldUnit.ItemsSource = new[]
            {
                ResourceService.GetString("EditTimeline_HoldUnitEachMs"),
                ResourceService.GetString("EditTimeline_HoldUnitFps"),
                ResourceService.GetString("EditTimeline_HoldUnitFactor"),
                ResourceService.GetString("EditTimeline_HoldUnitTotalMs")
            };
        }

        HoldUnit.SelectedIndex = _holdTimes.Max() - _holdTimes.Min() > 1 ? 3 : 0;
        _syncHold = false;
        InitHoldValue();
    }

    private void OnHoldUnitChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_syncHold && _holdTimes.Length > 0) InitHoldValue();
    }

    private void InitHoldValue()
    {
        _syncHold = true;
        var mode = HoldMode;
        HoldValue.Minimum = mode switch { "fps" => .1m, "factor" => .001m, "total" => _holdTimes.Length, _ => 1 };
        HoldValue.Maximum = mode switch { "fps" => 1000, "total" => 10000m * _holdTimes.Length, _ => 10000 };
        HoldValue.Increment = mode == "factor" ? .05m : 1;
        HoldValue.Value = mode switch
        {
            "fps" => 1000000m / _holdTimes[0],
            "factor" => 1,
            "total" => _holdTimes.Sum() / 1000m,
            _ => _holdTimes[0] / 1000m
        };
        HoldSlider.IsVisible = mode == "ms";
        HoldSlider.Maximum = Math.Clamp(_holdTimes.Max() / 500d, 250, 10000);
        _syncHold = false;
        RefreshImpact();
    }

    private void OnHoldSlide(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_syncHold || _holdTimes.Length == 0 || HoldMode != "ms") return;
        HoldValue.Value = (decimal)Math.Round(e.NewValue);
    }

    private void OnHoldValueChanged(object? sender, NumericUpDownValueChangedEventArgs e)
    {
        if (!_syncHold && _holdTimes.Length > 0) RefreshImpact();
    }

    private void RefreshImpact()
    {
        if (HoldValue.Value is not decimal raw || raw <= 0) return;
        double value = (double)raw;
        _syncHold = true;
        if (HoldMode == "ms")
        {
            if (value > HoldSlider.Maximum)
                HoldSlider.Maximum = Math.Clamp(value, 250, 10000);
            HoldSlider.Value = Math.Clamp(value, HoldSlider.Minimum, HoldSlider.Maximum);
        }
        _syncHold = false;
        double total = HoldMode switch
        {
            "fps" => _holdTimes.Length * 1000 / value,
            "total" => value,
            "factor" => _originalTimes.Sum(t => Math.Clamp(t * value / 1000, 1, 10000)),
            _ => value * _holdTimes.Length
        };
        double change = total - _holdTimes.Sum() / 1000d;
        HoldImpact.Text = ResourceService.Format("EditTimeline_HoldImpactFmt", total, change);
    }

    private async void ApplyHold(string mode, double value)
    {
        if (_vm == null) return;
        try
        {
            FrameDurationButton.Flyout?.Hide();
            await _vm.ApplyPictureTimingAsync(mode, value);
        }
        catch (Exception ex)
        {
            LogService.Warn($"ApplyHold failed: {ex.Message}", source: LogSource.UI);
        }
    }

    private void OnHoldApply(object? sender, RoutedEventArgs e)
    {
        if (HoldValue.Value is decimal value && value > 0) ApplyHold(HoldMode, (double)value);
    }

    private void OnHoldKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            if (double.TryParse(HoldValue.Text, out double parsed) &&
                parsed >= (double)HoldValue.Minimum &&
                parsed <= (double)HoldValue.Maximum)
            {
                ApplyHold(HoldMode, parsed);
            }
            e.Handled = true;
        }
        else if (e.KeyModifiers.HasFlag(KeyModifiers.Shift) && e.Key is Key.Up or Key.Down)
        {
            HoldValue.Value = Math.Clamp(
                (HoldValue.Value ?? 1) + (e.Key == Key.Up ? 10 : -10) * HoldValue.Increment,
                HoldValue.Minimum,
                HoldValue.Maximum);
            e.Handled = true;
        }
    }

    private void OnHoldFactor(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag })
            ApplyHold("factor", double.Parse(tag, CultureInfo.InvariantCulture));
    }

    private void OnHoldReset(object? sender, RoutedEventArgs e) => ApplyHold("restore", 1);
}
