using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LivePhotoBox.Avalonia.Media;
using LivePhotoBox.Avalonia.Services;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Models;
using LivePhotoBox.Services;

namespace LivePhotoBox.Avalonia.ViewModels;

public sealed partial class EditViewModel
{
    private EditDocument? _infoDocument;
    private EditDraftState? _infoDraft;
    private string? _infoCoverPath;
    private PhotoMetadata.Snapshot? _infoReplacement;
    private EditorPhotoColor? _replacementPhotoColor;
    private EditorVideoMetadata? _replacementVideoMetadata;
    private CancellationTokenSource? _infoCoverCancellation;
    private CancellationTokenSource? _addressCancellation;
    private (EditDocument Document, string Coordinate, PhotoAddressRegion Region)? _addressRequest;
    private (uint Width, uint Height) _infoReplacementSize;

    public IReadOnlyList<EditPhotoInfoRow> BasicPhotoFields { get; private set; } = [];
    public IReadOnlyList<EditPhotoInfoRow> ShootingPhotoFields { get; private set; } = [];
    public IReadOnlyList<EditPhotoInfoRow> DescriptionPhotoFields { get; private set; } = [];
    [ObservableProperty] private string _photoAddress = "";

    public string CoverTimingDetail
    {
        get
        {
            if (!string.IsNullOrEmpty(CurrentDraft.ReplacedCoverPath) ||
                (CurrentDocument?.MediaKind == EditMediaKind.Photo && !CurrentDraft.SelectedCoverFrameIndex.HasValue))
                return ResourceService.GetString("EditPage_InfoStaticCover");
            if (CurrentDocument?.CurrentKeyPhoto == null && !CurrentDraft.SelectedCoverFrameIndex.HasValue &&
                !CurrentDraft.SelectedCoverTimestampUs.HasValue)
                return ResourceService.GetString("EditPage_InfoFrameUnknown");
            var mapping = GetEffectiveCoverMapping();
            if (mapping is { } cover)
                return CurrentTimelineProjection.GetCoverFrameOrdinal(cover, GetCachedTimelineFrameStartUs(),
                    TotalDurationUs, EffectiveTimelineFps) is int ordinal
                    ? ResourceService.Format("EditPage_InfoFrameAndTime", ordinal, cover.TimelineUs / 1_000_000d)
                    : ResourceService.Format("EditPage_InfoFrameUnknownAt", cover.TimelineUs / 1_000_000d);
            return CurrentDocument?.CurrentKeyPhoto is { } source
                ? ResourceService.Format("EditPage_InfoFrameUnknownAt", source.TimestampSeconds)
                : ResourceService.GetString("EditPage_InfoFrameUnknown");
        }
    }

    public string OriginalCoverDetail => CurrentDocument is { SourceProtocol: SourceProtocol.OppoLivePhoto, OriginalKeyPhoto: { } cover }
        ? ResourceService.Format("EditPage_InfoDurationSeconds", cover.TimestampSeconds)
        : "";

    private EditorVideoMetadata? EffectiveEditorVideoMetadata => string.IsNullOrEmpty(CurrentDraft.ReplacedVideoPath)
        ? CurrentDocument?.Metadata.Video : _replacementVideoMetadata;

    public string MotionDurationDetail => EffectiveTimelineDurationUs > 0
        ? ResourceService.Format("EditPage_InfoDurationSeconds", EffectiveTimelineDurationUs / 1_000_000d)
        : EffectiveVideoDurationSeconds > 0
            ? ResourceService.Format("EditPage_InfoDurationSeconds", EffectiveVideoDurationSeconds)
            : ResourceService.GetString("EditPage_InfoUnknown");

    public string MotionAudioTrackDetail => EffectiveEditorVideoMetadata?.AudioTrackCount switch
    {
        0 => ResourceService.GetString("EditPage_BadgeNoAudio"),
        1 => ResourceService.GetString("EditPage_InfoOneAudioTrack"),
        uint count => ResourceService.Format("EditPage_InfoAudioTrackCount", count),
        _ => ResourceService.GetString("EditPage_InfoUnknown")
    };

    public string PhotoColorDetail
    {
        get
        {
            var photo = string.IsNullOrEmpty(CurrentDraft.ReplacedCoverPath)
                ? CurrentDocument?.Metadata.PhotoColor : _replacementPhotoColor;
            string display = DescribeColor(photo?.Primaries ?? 0, photo?.Transfer ?? 0, photo?.BitDepth ?? 0);
            var parts = new List<string>();
            if (display.Length > 0) parts.Add(display);
            if (photo?.HasIcc == true) parts.Add(ResourceService.GetString("EditPage_InfoIccProfile"));
            if (photo?.HasGainMap == true || (photo == null && CurrentDocument?.HasGainMap == true &&
                string.IsNullOrEmpty(CurrentDraft.ReplacedCoverPath)))
                parts.Add(ResourceService.GetString("EditPage_BadgeHdrGainMap"));
            return parts.Count == 0 ? ResourceService.GetString("EditPage_InfoUnknown") : string.Join(" · ", parts);
        }
    }

    public string VideoColorDetail
    {
        get
        {
            var video = EffectiveEditorVideoMetadata;
            var display = DescribeColor(video?.Primaries ?? 0, video?.Transfer ?? 0, video?.BitDepth ?? 0);
            return display.Length == 0 ? ResourceService.GetString("EditPage_InfoUnknown") : display;
        }
    }

    private static string DescribeColor(uint primaries, uint transfer, uint depth)
    {
        var parts = new List<string>();
        string? space = primaries switch { 1 => "BT.709", 9 => "BT.2020", 11 => "DCI-P3", 12 => "Display P3", _ => null };
        if (space != null) parts.Add(space);
        if (transfer is 16 or 18) parts.Add(transfer == 16 ? "HDR (PQ)" : "HDR (HLG)");
        else if (transfer is 1 or 6 or 13 or 14 or 15) parts.Add("SDR");
        if (depth > 0) parts.Add(ResourceService.Format("EditPage_InfoBitDepth", depth));
        return string.Join(" · ", parts);
    }

    public string InfoTimeDifference
    {
        get
        {
            if (EffectiveCaptureDisplayTime is not { } photo || EffectiveEditorVideoMetadata?.CaptureTime is not { } video)
                return "";
            if (TryGetCaptureInstant(out var instant) &&
                instant.UtcTicks / TimeSpan.TicksPerSecond == video.UtcTicks / TimeSpan.TicksPerSecond)
                return "";
            DateTime localVideo = video.LocalDateTime;
            if (photo.Ticks / TimeSpan.TicksPerSecond == localVideo.Ticks / TimeSpan.TicksPerSecond)
                return "";
            return ResourceService.Format("EditPage_InfoTimeSources",
                photo.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                localVideo.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
        }
    }

    public string InfoLocationDifference
    {
        get
        {
            var video = EffectiveEditorVideoMetadata;
            if (video == null || !video.TryPosition(out var vl, out var vo, out _) ||
                !PhotoMetadata.TryCoordinates(BasicPhotoFields.FirstOrDefault()?.RawValue, out var pl, out var po) ||
                (Math.Abs(vl - pl) <= 0.00001m && Math.Abs(vo - po) <= 0.00001m)) return "";
            return ResourceService.Format("EditPage_InfoLocationSources",
                FormattableString.Invariant($"{pl:0.########}, {po:0.########}"),
                FormattableString.Invariant($"{vl:0.########}, {vo:0.########}"));
        }
    }

    public string InfoDirectionDifference
    {
        get
        {
            if (!HasEffectiveMotionVideo || EffectivePhotoMetadata?.Orientation is not { } orientation) return "";
            int photo = orientation switch { 3 or 4 => 180, 5 or 6 => 90, 7 or 8 => 270, _ => 0 };
            int video = _replacedVideoFacts?.RotationDegrees ?? CurrentDocument?.RotationDegrees ?? 0;
            return photo == video ? "" : ResourceService.Format("EditPage_InfoOrientationSources", photo, video);
        }
    }

    public string InfoPhotoEditScope
    {
        get
        {
            var changes = PhotoMetadata.ReadChanges(CurrentDraft.PhotoMetadataChanges);
            bool motionCoordinates = changes.ContainsKey(PhotoField.Coordinates) ||
                (changes.ContainsKey(PhotoField.Altitude) && PhotoMetadata.TryCoordinates(BasicPhotoFields.FirstOrDefault()?.RawValue, out _, out _));
            bool motionTime = CurrentDraft.CaptureDateTimeOverride.HasValue &&
                EditPhotoMetadataService.TryCaptureOffset(EffectivePhotoMetadata, out _);
            string scope = ResourceService.GetString(HasEffectiveLivePhoto && (motionCoordinates || motionTime)
                ? "EditPage_InfoMotionMetadataScope" : "EditPage_InfoStaticMetadataScope");
            if (HasEffectiveLivePhoto && CurrentDraft.CaptureDateTimeOverride.HasValue && !motionTime)
                scope += " " + ResourceService.GetString("EditPage_InfoTimeNoOffset");
            return scope;
        }
    }

    private void InitializePhotoInfoRows()
    {
        EditPhotoInfoRow Row(PhotoField field) => new(field, BeginPhotoField, CommitPhotoField);
        BasicPhotoFields = [Row(PhotoField.Coordinates), Row(PhotoField.Altitude), Row(PhotoField.CameraMake), Row(PhotoField.CameraModel)];
        ShootingPhotoFields = [
            Row(PhotoField.LensMake), Row(PhotoField.LensModel), Row(PhotoField.FocalLength),
            Row(PhotoField.EquivalentFocalLength), Row(PhotoField.Aperture), Row(PhotoField.ExposureTime),
            Row(PhotoField.Iso), Row(PhotoField.ExposureBias), Row(PhotoField.WhiteBalance), Row(PhotoField.Metering), Row(PhotoField.Flash)];
        DescriptionPhotoFields = [Row(PhotoField.Title), Row(PhotoField.Author), Row(PhotoField.Description),
            Row(PhotoField.Comment), Row(PhotoField.Keywords)];
    }

    private IEnumerable<EditPhotoInfoRow> AllPhotoFields => BasicPhotoFields.Concat(ShootingPhotoFields).Concat(DescriptionPhotoFields);
    private PhotoMetadata.Snapshot? EffectivePhotoMetadata => _infoCoverPath == null ? CurrentDocument?.Metadata.Photo : _infoReplacement;

    private void RefreshPhotoInfo()
    {
        if (!ReferenceEquals(_infoDocument, CurrentDocument))
        {
            _infoDocument = CurrentDocument;
            _infoDraft = null;
            foreach (var row in AllPhotoFields) row.Cancel();
        }
        string? coverPath = CurrentDraft.ReplacedCoverPath;
        if (!string.Equals(coverPath, _infoCoverPath, StringComparison.OrdinalIgnoreCase))
        {
            _infoCoverPath = coverPath;
            _infoDraft = null;
            _infoReplacement = null;
            _replacementPhotoColor = null;
            _infoReplacementSize = default;
            _infoCoverCancellation?.Cancel();
            _infoCoverCancellation?.Dispose();
            _infoCoverCancellation = null;
            foreach (var row in AllPhotoFields) row.Cancel();
            if (!string.IsNullOrWhiteSpace(coverPath))
            {
                _infoCoverCancellation = new CancellationTokenSource();
                _ = LoadReplacementPhotoInfoAsync(coverPath, _infoCoverCancellation.Token);
            }
        }
        if (!ReferenceEquals(_infoDraft, CurrentDraft))
        {
            _infoDraft = CurrentDraft;
            var changes = PhotoMetadata.ReadChanges(CurrentDraft.PhotoMetadataChanges);
            foreach (var row in AllPhotoFields)
                row.SetValue(changes.TryGetValue(row.Field, out var value)
                    ? value : EffectivePhotoMetadata?.Fields.GetValueOrDefault(row.Field));
        }
        foreach (var row in AllPhotoFields) row.CanEdit = HasEffectiveCoverPhoto;
        RefreshPhotoAddress();
        OnPropertyChanged(nameof(InfoPhotoEditScope));
        OnPropertyChanged(nameof(InfoTimeDifference));
        OnPropertyChanged(nameof(InfoLocationDifference));
        OnPropertyChanged(nameof(InfoDirectionDifference));
        OnPropertyChanged(nameof(PhotoColorDetail));
        OnPropertyChanged(nameof(VideoColorDetail));
        OnPropertyChanged(nameof(MotionAudioTrackDetail));
        OnPropertyChanged(nameof(VideoAudioFormatDetail));
    }

    private async Task LoadReplacementPhotoInfoAsync(string coverPath, CancellationToken token)
    {
        try
        {
            var photo = await NativeMediaService.ReadPhotoMetadataAsync(coverPath, token).ConfigureAwait(false);
            var size = await Task.Run(() => MediaImageDecoder.TryProbeImageDimensions(coverPath), token).ConfigureAwait(false);
            var format = Path.GetExtension(coverPath).ToLowerInvariant() switch
            {
                ".jpg" or ".jpeg" => ImageContainer.Jpeg,
                ".heic" or ".heif" => ImageContainer.Heic,
                _ => ImageContainer.Unknown
            };
            var color = await NativeMediaService.ReadEditorPhotoColorAsync(coverPath, SourceProtocol.NonLive, format, false, token).ConfigureAwait(false);
            RunOnUi(() =>
            {
                if (token.IsCancellationRequested) return;
                _infoReplacement = photo;
                _replacementPhotoColor = color;
                _infoReplacementSize = size;
                _infoDraft = null;
                RefreshPhotoInfo();
                OnPropertyChanged(nameof(PhotoResolutionDetail));
                OnPropertyChanged(nameof(PhotoPixelCountDetail));
                OnPropertyChanged(nameof(EditCaptureDateTimeSummaryText));
            });
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or UnauthorizedAccessException)
        {
            if (error is UnauthorizedAccessException)
                InsightsUpload.QueueDiagnostic("Editor", LocalInsights.Describe(error, "PreviewMetadata"));
            // A replacement can disappear while probing. The inspector retains its unknown values.
        }
    }

    private void BeginPhotoField(EditPhotoInfoRow selected)
    {
        foreach (var row in AllPhotoFields)
            if (!ReferenceEquals(row, selected)) row.Cancel();
    }

    private void CommitPhotoField(PhotoField field, string? value)
    {
        if (!HasEffectiveCoverPhoto) return;
        string? original = EffectivePhotoMetadata?.Fields.GetValueOrDefault(field);
        string patch = PhotoMetadata.WithChange(CurrentDraft.PhotoMetadataChanges, field, value, original);
        if (patch != CurrentDraft.PhotoMetadataChanges)
            _historyStack.Commit(CurrentDraft with { PhotoMetadataChanges = patch });
    }

    private void RefreshPhotoAddress(bool force = false)
    {
        string? coordinate = BasicPhotoFields.FirstOrDefault()?.RawValue;
        var settings = SettingsViewModel.Instance;
        var region = (PhotoAddressRegion)Math.Clamp(settings.GeoLocationRegionIndex, 0, 2);
        bool valid = PhotoMetadata.TryCoordinates(coordinate, out decimal latitude, out decimal longitude);
        if (CurrentDocument == null || !valid || !settings.IsGeoLocationEnabled)
        {
            CancelPhotoAddress();
            PhotoAddress = ResourceService.GetString(!valid ? "EditPage_DateTimeNotRecorded" : "EditPage_InfoLookupDisabled");
            return;
        }
        var request = (CurrentDocument, coordinate!, region);
        if (!force && _addressRequest == request) return;
        CancelPhotoAddress();
        _addressRequest = request;
        _addressCancellation = new CancellationTokenSource();
        PhotoAddress = ResourceService.GetString("EditPage_InfoLookupRunning");
        _ = LookupPhotoAddressAsync(latitude, longitude, region, _addressCancellation.Token);
    }

    private async Task LookupPhotoAddressAsync(decimal lat, decimal lon, PhotoAddressRegion region, CancellationToken token)
    {
        try
        {
            string language = CultureInfo.GetCultureInfo(AvaloniaLocalizationService.Instance.CurrentLanguage)
                .TwoLetterISOLanguageName;
            var result = await PhotoAddressLookup.Default.FindAsync(lat, lon, language, region, token).ConfigureAwait(false);
            RunOnUi(() =>
            {
                if (token.IsCancellationRequested) return;
                PhotoAddress = result.Address ?? ResourceService.GetString(result.Status switch
                {
                    PhotoAddressStatus.NotFound => "EditPage_InfoLookupNotFound",
                    PhotoAddressStatus.NotConfigured => "EditPage_InfoLookupUnconfigured",
                    _ => "EditPage_InfoLookupUnavailable"
                });
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private void CancelPhotoAddress()
    {
        _addressCancellation?.Cancel();
        _addressCancellation?.Dispose();
        _addressCancellation = null;
        _addressRequest = null;
    }
}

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
    public string Display => RawValue is not { } value ? ResourceService.GetString("EditPage_DateTimeNotRecorded")
        : IsCoordinate && PhotoMetadata.TryCoordinates(value, out var lat, out var lon)
            ? FormattableString.Invariant($"{Math.Abs(lat):0.########}° {(lat < 0 ? "S" : "N")}\n{Math.Abs(lon):0.########}° {(lon < 0 ? "W" : "E")}")
            : IsChoice ? Choices.FirstOrDefault(x => x.Value == value)?.Text ?? value
            : Field == PhotoField.Aperture ? $"ƒ/{value}" : Unit != null ? $"{value} {Unit}" : value;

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
            if (IsChoice && RawValue is { } raw && !codes.Contains(raw)) codes = [.. codes, raw];
            return [new("", ResourceService.GetString("EditPage_DateTimeNotRecorded")), .. codes.Select(code =>
            {
                var key = $"PhotoField_{Field}_{code}";
                string text = ResourceService.GetString(key);
                return new Choice(code, text == key && Field == PhotoField.Flash && int.TryParse(code, out int flags)
                    ? ResourceService.Format("PhotoField_FlashAdditional", ResourceService.GetString($"PhotoField_Flash_{flags & 1}"), code)
                    : text);
            })];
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
        OnPropertyChanged(nameof(Choices));
    }

    [RelayCommand]
    private void Begin()
    {
        if (!CanEdit) return;
        if (IsEditing) { Cancel(); return; }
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
        var text = IsCoordinate && !(string.IsNullOrWhiteSpace(Input) && string.IsNullOrWhiteSpace(SecondInput))
            ? $"{Input},{SecondInput}" : IsChoice ? SelectedChoice?.Value ?? "" : Input ?? "";
        if (!PhotoMetadata.TryNormalize(Field, text, out string? normalized))
        {
            Error = ResourceService.GetString(IsCoordinate ? "PhotoField_CoordinateError" :
                Field == PhotoField.Altitude ? "PhotoField_AltitudeError" :
                IsMultiline || Field is PhotoField.Title or PhotoField.Author or PhotoField.Keywords or
                    PhotoField.CameraMake or PhotoField.CameraModel or PhotoField.LensMake or PhotoField.LensModel
                    ? "PhotoField_TextError" : "PhotoField_NumberError");
            return;
        }
        _commit(Field, normalized);
        Cancel();
    }
}
