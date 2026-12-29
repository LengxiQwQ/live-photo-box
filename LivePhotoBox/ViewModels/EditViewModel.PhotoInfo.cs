using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LivePhotoBox.Models;
using LivePhotoBox.Services;

namespace LivePhotoBox.ViewModels;

public sealed partial class EditPhotoInfoRow : ObservableObject
{
    private readonly Action<EditPhotoInfoRow> _begin;
    private readonly Action<PhotoField, string?> _commit;

    internal PhotoField Field { get; }
    internal string? RawValue { get; private set; }

    public string Label => ResourceService.GetString("PhotoField_" + Field);

    public string? Unit => Field switch
    {
        PhotoField.Altitude => ResourceService.GetString("PhotoField_Meters"),
        PhotoField.FocalLength or PhotoField.EquivalentFocalLength => "mm",
        PhotoField.ExposureTime => ResourceService.GetString("PhotoField_Seconds"),
        PhotoField.ExposureBias => "EV",
        _ => null
    };

    public string Display => RawValue is not { } value
        ? ResourceService.GetString("EditPage_DateTimeNotRecorded")
        : IsCoordinate && PhotoMetadata.TryCoordinates(value, out var lat, out var lon)
            ? FormattableString.Invariant($"{Math.Abs(lat):0.########}° {(lat < 0 ? "S" : "N")}\n{Math.Abs(lon):0.########}° {(lon < 0 ? "W" : "E")}")
            : IsChoice
                ? Choices.FirstOrDefault(x => x.Value == value)?.Text ?? value
                : Field == PhotoField.Aperture
                    ? $"ƒ/{value}"
                    : Unit != null
                        ? $"{value} {Unit}"
                        : value;

    public bool IsCoordinate => Field == PhotoField.Coordinates;
    public bool IsChoice => Field is PhotoField.WhiteBalance or PhotoField.Metering or PhotoField.Flash;
    public bool IsTextInput => !IsCoordinate && !IsChoice;
    public bool IsMultiline => Field is PhotoField.Comment or PhotoField.Description;
    public string InputLabel => Unit == null ? Label : $"{Label} ({Unit})";
    public string EditLabel => ResourceService.Format("PhotoField_Edit", Label);

    [ObservableProperty] private bool _canEdit;
    [ObservableProperty] private bool _isEditing;
    [ObservableProperty] private string? _input;
    [ObservableProperty] private string? _secondInput;
    [ObservableProperty] private string? _error;
    [ObservableProperty] private Choice? _selectedChoice;

    public sealed record Choice(string Value, string Text);

    public IReadOnlyList<Choice> Choices
    {
        get
        {
            string[] codes = Field switch
            {
                PhotoField.WhiteBalance => ["0", "1"],
                PhotoField.Metering => ["0", "1", "2", "3", "4", "5", "6", "255"],
                PhotoField.Flash => ["0", "1", "5", "7", "9", "16", "24", "25", "32", "65"],
                _ => []
            };
            if (IsChoice && RawValue is { } raw && !codes.Contains(raw))
                codes = [.. codes, raw];

            return
            [
                new Choice("", ResourceService.GetString("EditPage_DateTimeNotRecorded")),
                .. codes.Select(code =>
                {
                    string key = $"PhotoField_{Field}_{code}";
                    string text = ResourceService.GetString(key);
                    return new Choice(code, text == key && Field == PhotoField.Flash && int.TryParse(code, out int flags)
                        ? ResourceService.Format("PhotoField_FlashAdditional", ResourceService.GetString($"PhotoField_Flash_{flags & 1}"), code)
                        : text);
                })
            ];
        }
    }

    internal EditPhotoInfoRow(PhotoField field, Action<EditPhotoInfoRow> begin, Action<PhotoField, string?> commit)
    {
        Field = field;
        _begin = begin;
        _commit = commit;
    }

    internal void SetValue(string? value)
    {
        RawValue = value;
        OnPropertyChanged(nameof(Display));
        OnPropertyChanged(nameof(Label));
        OnPropertyChanged(nameof(Unit));
        OnPropertyChanged(nameof(InputLabel));
        OnPropertyChanged(nameof(EditLabel));
        OnPropertyChanged(nameof(Choices));
    }

    [RelayCommand]
    private void Begin()
    {
        if (!CanEdit)
            return;
        if (IsEditing)
        {
            Cancel();
            return;
        }

        _begin(this);
        Input = RawValue;
        SecondInput = null;
        if (IsCoordinate && PhotoMetadata.TryCoordinates(RawValue, out decimal lat, out decimal lon))
        {
            Input = lat.ToString(CultureInfo.InvariantCulture);
            SecondInput = lon.ToString(CultureInfo.InvariantCulture);
        }
        SelectedChoice = IsChoice ? Choices.FirstOrDefault(choice => choice.Value == (RawValue ?? "")) : null;
        Error = null;
        IsEditing = true;
    }

    [RelayCommand]
    internal void Cancel()
    {
        IsEditing = false;
        Error = null;
    }

    [RelayCommand]
    internal void Apply()
    {
        string text = IsCoordinate && !(string.IsNullOrWhiteSpace(Input) && string.IsNullOrWhiteSpace(SecondInput))
            ? $"{Input},{SecondInput}"
            : IsChoice
                ? SelectedChoice?.Value ?? ""
                : Input ?? "";
        if (!PhotoMetadata.TryNormalize(Field, text, out string? normalized))
        {
            Error = ResourceService.GetString(IsCoordinate
                ? "PhotoField_CoordinateError"
                : Field == PhotoField.Altitude
                    ? "PhotoField_AltitudeError"
                    : IsMultiline || Field is PhotoField.Title or PhotoField.Author or PhotoField.Keywords or
                        PhotoField.CameraMake or PhotoField.CameraModel or PhotoField.LensMake or PhotoField.LensModel
                        ? "PhotoField_TextError"
                        : "PhotoField_NumberError");
            return;
        }
        _commit(Field, normalized);
        Cancel();
    }
}
