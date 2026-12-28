using System;
using System.Globalization;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using LivePhotoBox.Services;

namespace LivePhotoBox.Controls.Editor;

public partial class EditTimelineControl
{
    private bool _syncHold;
    private long[] _holdTimes = [];
    private long[] _originalTimes = [];
    private bool? _lastHoldUnitsZh;
    private static readonly string[] ZhHoldUnits = ["每帧 (ms)", "帧率 (FPS)", "原时长倍数", "合计 (ms)"];
    private static readonly string[] EnHoldUnits = ["Each (ms)", "Rate (FPS)", "Hold factor", "Total (ms)"];
    private bool HoldZh => LocalizationService.Instance.IsChineseUi;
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
        HoldTitle.Text = HoldZh ? $"停留时长 · 已选 {_holdTimes.Length} 帧" : $"Hold time · {_holdTimes.Length} selected";
        HoldOriginal.Text = HoldZh
            ? $"当前合计 {_holdTimes.Sum()/1000d:0.###} ms · 倍数按原时长计算"
            : $"Total {_holdTimes.Sum()/1000d:0.###} ms · Multipliers use original timing";
        if (_lastHoldUnitsZh != HoldZh)
        {
            _lastHoldUnitsZh = HoldZh;
            HoldUnit.ItemsSource = HoldZh ? ZhHoldUnits : EnHoldUnits;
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
            "fps" => 1000000m / _holdTimes[0], "factor" => 1,
            "total" => _holdTimes.Sum()/1000m, _ => _holdTimes[0]/1000m
        };
        HoldSlider.IsVisible = mode == "ms";
        HoldSlider.Maximum = Math.Clamp(_holdTimes.Max()/500d, 250, 10000);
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
        double change = total - _holdTimes.Sum()/1000d;
        HoldImpact.Text = HoldZh ? $"调整后 {total:0.###} ms · 总时长 {change:+0.###;-0.###;0} ms"
            : $"After {total:0.###} ms · Change {change:+0.###;-0.###;0} ms";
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
            LivePhotoBox.Services.LogService.Warn($"ApplyHold failed: {ex.Message}", source: LivePhotoBox.Models.LogSource.UI);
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
            if (double.TryParse(HoldValue.Text, out double parsed) && parsed >= (double)HoldValue.Minimum &&
                parsed <= (double)HoldValue.Maximum) ApplyHold(HoldMode, parsed);
            e.Handled = true;
        }
        else if (e.KeyModifiers.HasFlag(KeyModifiers.Shift) && e.Key is Key.Up or Key.Down)
        {
            HoldValue.Value = Math.Clamp((HoldValue.Value ?? 1) + (e.Key == Key.Up ? 10 : -10) * HoldValue.Increment,
                HoldValue.Minimum, HoldValue.Maximum);
            e.Handled = true;
        }
    }

    private void OnHoldFactor(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag }) ApplyHold("factor", double.Parse(tag, CultureInfo.InvariantCulture));
    }

    private void OnHoldReset(object? sender, RoutedEventArgs e) => ApplyHold("restore", 1);
}
