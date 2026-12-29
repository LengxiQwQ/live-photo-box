using System;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentIcons.Common;
using LivePhotoBox.Services;
using LivePhotoBox.ViewModels;

namespace LivePhotoBox.Controls.Editor;

/// <summary>
/// 检查器「信息」标签页：封装 6 段拍摄时间编辑器、EXIF 字段内联编辑焦点/键盘流、
/// 隐私清理浮层收敛与拍摄/描述分段折叠控制。
/// </summary>
public partial class InspectorInfoTab : UserControl
{
    private readonly TextBox[] _captureTimeSegments;
    private EditViewModel? _vm;

    public InspectorInfoTab()
    {
        InitializeComponent();
        _captureTimeSegments =
        [
            CaptureYearBox, CaptureMonthBox, CaptureDayBox,
            CaptureHourBox, CaptureMinuteBox, CaptureSecondBox
        ];

        foreach (TextBox segment in _captureTimeSegments)
        {
            segment.AddHandler(InputElement.TextInputEvent, OnCaptureDigitsInput, RoutingStrategies.Tunnel);
            segment.TextChanged += OnCaptureSegmentChanged;
        }

        DataContextChanged += OnDataContextChanged;
        AttachedToVisualTree += OnAttachedToVisualTree;
        DetachedFromVisualTree += OnDetachedFromVisualTree;
    }

    public void CloseTransientEditors()
    {
        CloseCaptureTimeEditor(restoreFocus: false);
        PrivacyStripButton.Flyout?.Hide();

        if (_vm != null)
        {
            foreach (EditPhotoInfoRow row in _vm.PhotoInfo.BasicPhotoFields
                         .Concat(_vm.PhotoInfo.ShootingPhotoFields)
                         .Concat(_vm.PhotoInfo.DescriptionPhotoFields))
            {
                if (row.IsEditing)
                    row.Cancel();
            }
        }
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        RebindViewModel(DataContext as EditViewModel);
    }

    private void OnAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        RebindViewModel(DataContext as EditViewModel);
    }

    private void OnDetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        CloseTransientEditors();
        RebindViewModel(null);
    }

    private void RebindViewModel(EditViewModel? next)
    {
        if (ReferenceEquals(_vm, next))
            return;

        if (_vm != null)
            _vm.PropertyChanged -= OnViewModelPropertyChanged;

        _vm = next;

        if (_vm != null)
            _vm.PropertyChanged += OnViewModelPropertyChanged;

        CloseCaptureTimeEditor(restoreFocus: false);
        PrivacyStripButton.Flyout?.Hide();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(EditViewModel.CurrentDocument) ||
            (e.PropertyName == nameof(EditViewModel.HasEffectiveCoverPhoto) && _vm is { HasEffectiveCoverPhoto: false }) ||
            (e.PropertyName == nameof(EditViewModel.IsInfoTabVisible) && _vm is { IsInfoTabVisible: false }))
        {
            if (CaptureTimeEditor.IsVisible)
                CloseCaptureTimeEditor(restoreFocus: false);
            PrivacyStripButton.Flyout?.Hide();
        }
    }

    private void OnPrivacyStripAllClicked(object? sender, RoutedEventArgs e)
    {
        Dispatcher.UIThread.Post(() => PrivacyStripButton.Flyout?.Hide());
    }

    private void OnShootingSectionToggled(object? sender, RoutedEventArgs e)
    {
        if (ShootingFieldsList is null || ShootingSectionChevron is null)
            return;

        bool expanded = ShootingSectionToggle.IsChecked == true;
        ShootingFieldsList.IsVisible = expanded;
        ShootingSectionChevron.Symbol = expanded ? Symbol.ChevronDown : Symbol.ChevronRight;
        if (!expanded && _vm != null)
        {
            foreach (EditPhotoInfoRow row in _vm.PhotoInfo.ShootingPhotoFields)
            {
                if (row.IsEditing)
                    row.Cancel();
            }
        }
    }

    private void OnDescriptionSectionToggled(object? sender, RoutedEventArgs e)
    {
        if (DescriptionFieldsList is null || DescriptionSectionChevron is null)
            return;

        bool expanded = DescriptionSectionToggle.IsChecked == true;
        DescriptionFieldsList.IsVisible = expanded;
        DescriptionSectionChevron.Symbol = expanded ? Symbol.ChevronDown : Symbol.ChevronRight;
        if (!expanded && _vm != null)
        {
            foreach (EditPhotoInfoRow row in _vm.PhotoInfo.DescriptionPhotoFields)
            {
                if (row.IsEditing)
                    row.Cancel();
            }
        }
    }

    private void OnEditCaptureTime(object? sender, RoutedEventArgs e)
    {
        if (CaptureTimeEditor.IsVisible)
        {
            CloseCaptureTimeEditor(restoreFocus: true);
            return;
        }

        if (DataContext is not EditViewModel vm || !vm.HasEffectiveCoverPhoto)
            return;

        FillCaptureSegments(vm.PhotoInfo.EffectiveCaptureDisplayTime);
        CaptureTimeEditor.IsVisible = true;
        FocusCaptureSegment(CaptureYearBox);
    }

    private void FillCaptureSegments(DateTime? value)
    {
        string[] formats = ["yyyy", "MM", "dd", "HH", "mm", "ss"];
        for (int i = 0; i < _captureTimeSegments.Length; i++)
            _captureTimeSegments[i].Text = value?.ToString(formats[i], CultureInfo.InvariantCulture) ?? string.Empty;
    }

    private void OnCaptureDigitsInput(object? sender, TextInputEventArgs e)
    {
        if (e.Text?.Any(c => !char.IsAsciiDigit(c)) == true)
            e.Handled = true;
    }

    private void OnCaptureSegmentChanged(object? sender, TextChangedEventArgs e)
    {
        if (sender is not TextBox { IsFocused: true } box || !CaptureTimeEditor.IsVisible)
            return;

        if (!string.IsNullOrEmpty(box.Text) && box.Text.Any(c => !char.IsAsciiDigit(c)))
        {
            string digitsOnly = new string(box.Text.Where(char.IsAsciiDigit).ToArray());
            if (digitsOnly.Length > box.MaxLength)
                digitsOnly = digitsOnly[..box.MaxLength];
            box.Text = digitsOnly;
            box.CaretIndex = digitsOnly.Length;
            return;
        }

        CaptureTimeError.IsVisible = false;
        int index = Array.IndexOf(_captureTimeSegments, box);
        if (index >= 0 &&
            index < _captureTimeSegments.Length - 1 &&
            box.Text is { } text &&
            text.Length == box.MaxLength &&
            box.CaretIndex == text.Length &&
            text.All(char.IsAsciiDigit))
        {
            FocusCaptureSegment(_captureTimeSegments[index + 1]);
        }
    }

    private static void FocusCaptureSegment(TextBox box)
    {
        box.Focus();
        box.SelectAll();
    }

    private void OnCaptureTimeNow(object? sender, RoutedEventArgs e)
    {
        FillCaptureSegments(DateTime.Now);
        CaptureTimeError.IsVisible = false;
    }

    private void OnCloseCaptureTimeEditor(object? sender, RoutedEventArgs e) =>
        CloseCaptureTimeEditor(restoreFocus: true);

    private void CloseCaptureTimeEditor(bool restoreFocus)
    {
        CaptureTimeEditor.IsVisible = false;
        CaptureTimeError.IsVisible = false;
        if (restoreFocus)
            EditCaptureTimeButton.Focus();
    }

    private void OnCaptureEditorKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
            CloseCaptureTimeEditor(restoreFocus: true);
        else if (e.Key == Key.Enter && e.Source is TextBox)
            ApplyCaptureTime();
        else
            return;

        e.Handled = true;
    }

    private void OnApplyCaptureTime(object? sender, RoutedEventArgs e) => ApplyCaptureTime();

    private void ApplyCaptureTime()
    {
        if (DataContext is not EditViewModel vm || !vm.HasEffectiveCoverPhoto)
            return;

        Span<int> values = stackalloc int[6];
        for (int i = 0; i < _captureTimeSegments.Length; i++)
        {
            string? text = _captureTimeSegments[i].Text;
            if (string.IsNullOrEmpty(text) ||
                (i == 0 && text.Length != 4) ||
                !int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out values[i]))
            {
                ShowCaptureError(i, ResourceService.GetString(i == 0
                    ? "EditPage_InfoYearDigits"
                    : "EditPage_InfoRequiredDigits"));
                return;
            }
        }

        Span<int> minimum = [1, 1, 1, 0, 0, 0];
        Span<int> maximum = [9999, 12, 31, 23, 59, 59];
        for (int i = 0; i < values.Length; i++)
        {
            if (i == 2)
                maximum[i] = DateTime.DaysInMonth(values[0], values[1]);
            if (values[i] < minimum[i] || values[i] > maximum[i])
            {
                ShowCaptureError(i, ResourceService.Format("EditPage_InfoTimeRange", minimum[i], maximum[i]));
                return;
            }
        }

        var captureTime = new DateTime(values[0], values[1], values[2], values[3], values[4], values[5]);
        if (!vm.PhotoInfo.TryCommitCaptureDateTimeDraft(captureTime))
        {
            ShowCaptureError(3, ResourceService.GetString("EditPage_InfoTimeZoneRange"));
            return;
        }

        CloseCaptureTimeEditor(restoreFocus: true);
    }

    private void ShowCaptureError(int index, string message)
    {
        CaptureTimeError.Text = message;
        CaptureTimeError.IsVisible = true;
        FocusCaptureSegment(_captureTimeSegments[index]);
    }

    private void OnPhotoInfoEditClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: EditPhotoInfoRow row } button ||
            button.Parent is not Grid { Parent: StackPanel field })
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (!row.IsEditing)
                return;

            if (field.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(x => x.IsEffectivelyVisible) is { } input)
                FocusCaptureSegment(input);
            else
                field.GetVisualDescendants().OfType<ComboBox>().FirstOrDefault(x => x.IsEffectivelyVisible)?.Focus();
        });
    }

    private void OnPhotoInfoEditorKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is not StackPanel { DataContext: EditPhotoInfoRow row })
            return;

        if (e.Key == Key.Escape)
            row.Cancel();
        else if (e.Key == Key.Enter && e.Source is TextBox { AcceptsReturn: false })
            row.Apply();
        else
            return;

        e.Handled = true;
    }
}
