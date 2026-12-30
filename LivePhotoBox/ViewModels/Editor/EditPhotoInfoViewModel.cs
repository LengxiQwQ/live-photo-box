using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LivePhotoBox.Interop;
using LivePhotoBox.Media;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Models;
using LivePhotoBox.Services;

namespace LivePhotoBox.ViewModels.Editor;

/// <summary>
/// 照片与视频元数据检视、拍摄时间/时区编辑、逆地理编码以及统一无损隐私抹除子 ViewModel。
/// 严格执行 Owned-CTS 生命周期（永不从外部同步 Dispose 在途异步任务的 CTS）。
/// </summary>
public sealed partial class EditPhotoInfoViewModel : ObservableObject, IDisposable
{
    private readonly EditViewModel _host;
    private readonly EditDraftStore _draftStore;
    private EditDocument? _infoDocument;
    private EditDraftState? _infoDraft;
    private string? _infoCoverPath;
    private PhotoMetadata.Snapshot? _infoReplacement;
    private EditorPhotoColor? _replacementPhotoColor;
    private EditorVideoMetadata? _replacementVideoMetadata;
    private CancellationTokenSource? _infoCoverCts;
    private CancellationTokenSource? _addressCts;
    private (EditDocument Document, string Coordinate, PhotoAddressRegion Region)? _addressRequest;
    private (uint Width, uint Height) _infoReplacementSize;
    private volatile bool _disposed;

    public EditPhotoInfoViewModel(EditViewModel host, EditDraftStore draftStore)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _draftStore = draftStore ?? throw new ArgumentNullException(nameof(draftStore));

        EditPhotoInfoRow Row(PhotoField field) => new(field, BeginPhotoField, CommitPhotoField);
        BasicPhotoFields =
        [
            Row(PhotoField.Coordinates),
            Row(PhotoField.Altitude),
            Row(PhotoField.CameraMake),
            Row(PhotoField.CameraModel)
        ];
        ShootingPhotoFields =
        [
            Row(PhotoField.LensMake),
            Row(PhotoField.LensModel),
            Row(PhotoField.FocalLength),
            Row(PhotoField.EquivalentFocalLength),
            Row(PhotoField.Aperture),
            Row(PhotoField.ExposureTime),
            Row(PhotoField.Iso),
            Row(PhotoField.ExposureBias),
            Row(PhotoField.WhiteBalance),
            Row(PhotoField.Metering),
            Row(PhotoField.Flash)
        ];
        DescriptionPhotoFields =
        [
            Row(PhotoField.Title),
            Row(PhotoField.Author),
            Row(PhotoField.Description),
            Row(PhotoField.Comment),
            Row(PhotoField.Keywords)
        ];
    }

    public IReadOnlyList<EditPhotoInfoRow> BasicPhotoFields { get; }
    public IReadOnlyList<EditPhotoInfoRow> ShootingPhotoFields { get; }
    public IReadOnlyList<EditPhotoInfoRow> DescriptionPhotoFields { get; }

    // 具名属性供 Wave 4 InspectorInfoTab 直接绑定，消除 BasicPhotoFields[0..3] 位置索引脆弱性。
    public EditPhotoInfoRow CoordinatesField => BasicPhotoFields[0];
    public EditPhotoInfoRow AltitudeField => BasicPhotoFields[1];
    public EditPhotoInfoRow CameraMakeField => BasicPhotoFields[2];
    public EditPhotoInfoRow CameraModelField => BasicPhotoFields[3];

    private IEnumerable<EditPhotoInfoRow> AllPhotoFields =>
        BasicPhotoFields.Concat(ShootingPhotoFields).Concat(DescriptionPhotoFields);

    [ObservableProperty] private string _photoAddress = string.Empty;

    internal PhotoMetadata.Snapshot? EffectivePhotoMetadata =>
        _infoCoverPath == null ? _host.CurrentDocument?.Metadata.Photo : _infoReplacement;

    internal (uint Width, uint Height) ReplacementPhotoSize => _infoReplacementSize;

    internal EditorVideoMetadata? ReplacementVideoMetadata
    {
        get => _replacementVideoMetadata;
        set
        {
            _replacementVideoMetadata = value;
            OnPropertyChanged(nameof(MotionAudioTrackDetail));
            OnPropertyChanged(nameof(VideoAudioFormatDetail));
            OnPropertyChanged(nameof(VideoColorDetail));
            OnPropertyChanged(nameof(InfoTimeDifference));
            OnPropertyChanged(nameof(InfoLocationDifference));
            OnPropertyChanged(nameof(InfoDirectionDifference));
        }
    }

    internal bool HasReplacementCoverPath => _infoCoverPath != null;

    private EditDraftState CurrentDraft => _draftStore.CurrentDraft;

    // ══════════════════════════════════════════════════════════════
    //  统一无损隐私抹除（单一事实源：PhotoMetadataChanges + 兼容读取旧旗标）
    // ══════════════════════════════════════════════════════════════

    public bool IsGpsPrivacyStripped =>
        _host.HasDocument && PhotoMetadata.IsGpsStripped(CurrentDraft, EffectivePhotoMetadata);

    public bool IsCameraPrivacyStripped =>
        _host.HasDocument && PhotoMetadata.IsCameraStripped(CurrentDraft, EffectivePhotoMetadata);

    public bool IsAnyPrivacyStripped => IsGpsPrivacyStripped || IsCameraPrivacyStripped;

    public string PrivacyStatusBadgeText
    {
        get
        {
            if (!IsAnyPrivacyStripped)
                return string.Empty;
            if (IsGpsPrivacyStripped && IsCameraPrivacyStripped)
                return ResourceService.GetString("EditPage_PrivacyStrippedBadge");
            if (IsGpsPrivacyStripped)
                return ResourceService.GetString("EditPage_DraftPillStripGps");
            return ResourceService.GetString("EditPage_DraftPillStripCamera");
        }
    }

    /// <summary>
    /// 兼容过渡属性（Wave 3/5 验证器或旧绑定直接读写）：统一路由至无损 PhotoMetadataChanges 事实模型。
    /// </summary>
    public bool StripGpsLocation
    {
        get => IsGpsPrivacyStripped;
        set
        {
            if (!_host.HasDocument || value == IsGpsPrivacyStripped)
                return;
            ApplySinglePrivacyToggle(isGps: true, enable: value);
        }
    }

    /// <summary>
    /// 兼容过渡属性（Wave 3/5 验证器或旧绑定直接读写）：统一路由至无损 PhotoMetadataChanges 事实模型。
    /// </summary>
    public bool StripCameraModel
    {
        get => IsCameraPrivacyStripped;
        set
        {
            if (!_host.HasDocument || value == IsCameraPrivacyStripped)
                return;
            ApplySinglePrivacyToggle(isGps: false, enable: value);
        }
    }

    [RelayCommand]
    public void StripAllPrivacy()
    {
        if (!_host.HasDocument || _host.Output.IsExportInProgress)
            return;

        string patch = PhotoMetadata.WithPrivacyStrip(
            CurrentDraft.PhotoMetadataChanges,
            EffectivePhotoMetadata,
            stripGps: true,
            stripCamera: true);

        _draftStore.Commit(CurrentDraft with
        {
            PhotoMetadataChanges = patch,
            StripGpsLocation = true,
            StripCameraModel = true
        });
    }

    [RelayCommand]
    public void ToggleStripGpsPrivacy()
    {
        if (!_host.HasDocument || _host.Output.IsExportInProgress)
            return;
        ApplySinglePrivacyToggle(isGps: true, enable: !IsGpsPrivacyStripped);
    }

    [RelayCommand]
    public void ToggleStripCameraPrivacy()
    {
        if (!_host.HasDocument || _host.Output.IsExportInProgress)
            return;
        ApplySinglePrivacyToggle(isGps: false, enable: !IsCameraPrivacyStripped);
    }

    [RelayCommand]
    public void RestorePrivacy()
    {
        if (!_host.HasDocument || _host.Output.IsExportInProgress || !IsAnyPrivacyStripped)
            return;

        string patch = PhotoMetadata.WithPrivacyStrip(
            CurrentDraft.PhotoMetadataChanges,
            EffectivePhotoMetadata,
            stripGps: false,
            stripCamera: false);

        _draftStore.Commit(CurrentDraft with
        {
            PhotoMetadataChanges = patch,
            StripGpsLocation = false,
            StripCameraModel = false
        });
    }

    private void ApplySinglePrivacyToggle(bool isGps, bool enable)
    {
        var originalChanges = PhotoMetadata.ReadChanges(CurrentDraft.PhotoMetadataChanges);
        bool nextGps = isGps ? enable : IsGpsPrivacyStripped;
        bool nextCamera = isGps ? IsCameraPrivacyStripped : enable;

        string patch = PhotoMetadata.WithPrivacyStrip(
            CurrentDraft.PhotoMetadataChanges,
            EffectivePhotoMetadata,
            stripGps: nextGps,
            stripCamera: nextCamera);

        // Preserve any unrelated manual field clears on the untouched privacy group when that group is not fully stripped.
        if (isGps && !nextCamera)
            patch = PreserveGroupEntries(patch, originalChanges, PhotoMetadata.CameraFields);
        else if (!isGps && !nextGps)
            patch = PreserveGroupEntries(patch, originalChanges, PhotoMetadata.GpsFields);

        _draftStore.Commit(CurrentDraft with
        {
            PhotoMetadataChanges = patch,
            StripGpsLocation = nextGps,
            StripCameraModel = nextCamera
        });
    }

    private static string PreserveGroupEntries(
        string updatedPatch,
        SortedDictionary<PhotoField, string?> originalChanges,
        PhotoField[] groupFields)
    {
        var merged = PhotoMetadata.ReadChanges(updatedPatch);
        bool mutated = false;
        foreach (PhotoField field in groupFields)
        {
            if (originalChanges.TryGetValue(field, out string? prevVal) && !merged.ContainsKey(field))
            {
                merged[field] = prevVal;
                mutated = true;
            }
        }

        if (!mutated)
            return updatedPatch;

        return merged.Count == 0 ? string.Empty : JsonSerializer.Serialize(merged);
    }

    // ══════════════════════════════════════════════════════════════
    //  拍摄时间与时区
    // ══════════════════════════════════════════════════════════════

    public bool HasCaptureDateTimeDraft => CurrentDraft.CaptureDateTimeOverride.HasValue;

    public DateTime? EffectiveCaptureDateTime => CurrentDraft.CaptureDateTimeOverride ??
        (_infoCoverPath == null ? _host.CurrentDocument?.Metadata.DateTaken : EffectivePhotoMetadata?.CaptureTime);

    public DateTime? EffectiveCaptureDisplayTime =>
        TryGetCaptureInstant(out var instant) ? instant.LocalDateTime : EffectiveCaptureDateTime;

    public string EditCaptureDateTimeSummaryText => EffectiveCaptureDisplayTime is { } time
        ? time.ToString("yyyy-MM-dd\nHH:mm:ss", CultureInfo.InvariantCulture)
        : ResourceService.GetString("EditPage_DateTimeNotRecorded");

    private bool TryGetCaptureInstant(out DateTimeOffset instant)
    {
        instant = default;
        if (EffectiveCaptureDateTime is not { } time ||
            !EditPhotoMetadataService.TryCaptureOffset(EffectivePhotoMetadata, out var offset))
        {
            return false;
        }
        long utcTicks = time.Ticks - offset.Ticks;
        if (utcTicks < 0 || utcTicks > DateTime.MaxValue.Ticks)
            return false;
        instant = new DateTimeOffset(DateTime.SpecifyKind(time, DateTimeKind.Unspecified), offset);
        return true;
    }

    internal bool TryCommitCaptureDateTimeDraft(DateTime candidate)
    {
        if (_host.CurrentDocument == null)
            return false;
        if (candidate == EffectiveCaptureDisplayTime)
            return true;

        DateTime normalized = DateTime.SpecifyKind(candidate, DateTimeKind.Unspecified);
        if (EditPhotoMetadataService.TryCaptureOffset(EffectivePhotoMetadata, out var offset))
        {
            var localZone = TimeZoneInfo.Local;
            if (localZone.IsInvalidTime(normalized) || localZone.IsAmbiguousTime(normalized))
                return false;
            long utcTicks = normalized.Ticks - localZone.GetUtcOffset(normalized).Ticks;
            long fileTicks = utcTicks + offset.Ticks;
            if (utcTicks < 0 || utcTicks > DateTime.MaxValue.Ticks ||
                fileTicks < 0 || fileTicks > DateTime.MaxValue.Ticks)
            {
                return false;
            }
            normalized = new DateTime(fileTicks);
        }

        DateTime? overrideVal = normalized;
        if (EffectivePhotoMetadata?.CaptureTime is DateTime src &&
            new DateTime(src.Year, src.Month, src.Day, src.Hour, src.Minute, src.Second, src.Kind) == normalized)
        {
            overrideVal = null;
        }

        if (overrideVal != CurrentDraft.CaptureDateTimeOverride)
        {
            _draftStore.Commit(CurrentDraft with { CaptureDateTimeOverride = overrideVal });
        }
        return true;
    }

    [RelayCommand]
    public void ResetCaptureDateTime()
    {
        if (_host.CurrentDocument == null || !CurrentDraft.CaptureDateTimeOverride.HasValue)
            return;
        _draftStore.Commit(CurrentDraft with { CaptureDateTimeOverride = null });
    }

    // ══════════════════════════════════════════════════════════════
    //  媒体规格、色彩与差异提示
    // ══════════════════════════════════════════════════════════════

    public string CoverTimingDetail
    {
        get
        {
            var mapping = _host.Cover.GetEffectiveCoverMapping();
            if (mapping is { } cover)
            {
                return _host.Timeline.CurrentTimelineProjection.GetCoverFrameOrdinal(
                    cover,
                    _host.Timeline.GetCachedTimelineFrameStartUs(),
                    _host.Timeline.TotalDurationUs,
                    _host.Timeline.EffectiveTimelineFps) is int ordinal
                    ? ResourceService.Format("EditPage_InfoFrameAndTime", ordinal, cover.TimelineUs / 1_000_000d)
                    : ResourceService.Format("EditPage_InfoFrameUnknownAt", cover.TimelineUs / 1_000_000d);
            }

            return _host.HasEffectiveMotionVideo
                ? ResourceService.GetString("EditPage_CoverLocationNone")
                : ResourceService.GetString("EditPage_InfoStaticCover");
        }
    }

    public string OriginalCoverDetail => _host.CurrentDocument is { OriginalKeyPhoto: { } cover } doc &&
        (doc.SourceProtocol == SourceProtocol.OppoLivePhoto ||
         (doc.SourceProtocol is SourceProtocol.VivoLivePhoto or SourceProtocol.VivoLegacyDualFile &&
          doc.CurrentKeyPhoto is { } current && current.TimestampUs != cover.TimestampUs))
        ? ResourceService.Format("EditPage_InfoDurationSeconds", cover.TimestampSeconds)
        : string.Empty;

    private EditorVideoMetadata? EffectiveEditorVideoMetadata =>
        string.IsNullOrEmpty(CurrentDraft.ReplacedVideoPath)
            ? _host.CurrentDocument?.Metadata.Video
            : _replacementVideoMetadata;

    public string MotionDurationDetail => _host.Timeline.EffectiveTimelineDurationUs > 0
        ? ResourceService.Format("EditPage_InfoDurationSeconds", _host.Timeline.EffectiveTimelineDurationUs / 1_000_000d)
        : _host.EffectiveVideoDurationSeconds > 0
            ? ResourceService.Format("EditPage_InfoDurationSeconds", _host.EffectiveVideoDurationSeconds)
            : ResourceService.GetString("EditPage_InfoUnknown");

    public string MotionAudioTrackDetail => EffectiveEditorVideoMetadata?.AudioTrackCount switch
    {
        0 => ResourceService.GetString("EditPage_BadgeNoAudio"),
        1 => ResourceService.GetString("EditPage_InfoOneAudioTrack"),
        uint count => ResourceService.Format("EditPage_InfoAudioTrackCount", count),
        _ => ResourceService.GetString("EditPage_InfoUnknown")
    };

    public string VideoAudioFormatDetail => EffectiveEditorVideoMetadata?.AudioFormats ?? string.Empty;

    public string PhotoColorDetail
    {
        get
        {
            var photo = string.IsNullOrEmpty(CurrentDraft.ReplacedCoverPath)
                ? _host.CurrentDocument?.Metadata.PhotoColor
                : _replacementPhotoColor;
            string display = DescribeColor(photo?.Primaries ?? 0, photo?.Transfer ?? 0, photo?.BitDepth ?? 0);
            var parts = new List<string>();
            if (display.Length > 0) parts.Add(display);
            if (photo?.HasIcc == true) parts.Add(ResourceService.GetString("EditPage_InfoIccProfile"));
            if (photo?.HasGainMap == true ||
                (photo == null && _host.CurrentDocument?.HasGainMap == true && string.IsNullOrEmpty(CurrentDraft.ReplacedCoverPath)))
            {
                parts.Add(ResourceService.GetString("EditPage_BadgeHdrGainMap"));
            }
            return parts.Count == 0 ? ResourceService.GetString("EditPage_InfoUnknown") : string.Join(" · ", parts);
        }
    }

    public string VideoColorDetail
    {
        get
        {
            var video = EffectiveEditorVideoMetadata;
            string display = DescribeColor(video?.Primaries ?? 0, video?.Transfer ?? 0, video?.BitDepth ?? 0);
            return display.Length == 0 ? ResourceService.GetString("EditPage_InfoUnknown") : display;
        }
    }

    private static string DescribeColor(uint primaries, uint transfer, uint depth)
    {
        var parts = new List<string>();
        string? space = primaries switch
        {
            1 => "BT.709",
            9 => "BT.2020",
            11 => "DCI-P3",
            12 => "Display P3",
            _ => null
        };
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
                return string.Empty;
            if (TryGetCaptureInstant(out var instant) &&
                instant.UtcTicks / TimeSpan.TicksPerSecond == video.UtcTicks / TimeSpan.TicksPerSecond)
            {
                return string.Empty;
            }
            DateTime localVideo = video.LocalDateTime;
            if (photo.Ticks / TimeSpan.TicksPerSecond == localVideo.Ticks / TimeSpan.TicksPerSecond)
                return string.Empty;
            return ResourceService.Format(
                "EditPage_InfoTimeSources",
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
                !PhotoMetadata.TryCoordinates(CoordinatesField.RawValue, out var pl, out var po) ||
                (Math.Abs(vl - pl) <= 0.00001m && Math.Abs(vo - po) <= 0.00001m))
            {
                return string.Empty;
            }
            return ResourceService.Format(
                "EditPage_InfoLocationSources",
                FormattableString.Invariant($"{pl:0.########}, {po:0.########}"),
                FormattableString.Invariant($"{vl:0.########}, {vo:0.########}"));
        }
    }

    public string InfoDirectionDifference
    {
        get
        {
            if (!_host.HasEffectiveMotionVideo || EffectivePhotoMetadata?.Orientation is not { } orientation)
                return string.Empty;
            int photo = orientation switch { 3 or 4 => 180, 5 or 6 => 90, 7 or 8 => 270, _ => 0 };
            int video = _host.Timeline.ReplacedVideoFacts?.RotationDegrees ?? _host.CurrentDocument?.RotationDegrees ?? 0;
            return photo == video ? string.Empty : ResourceService.Format("EditPage_InfoOrientationSources", photo, video);
        }
    }

    public string InfoPhotoEditScope
    {
        get
        {
            var changes = PhotoMetadata.ReadChanges(CurrentDraft.PhotoMetadataChanges);
            bool motionCoordinates =
                IsGpsPrivacyStripped ||
                changes.ContainsKey(PhotoField.Coordinates) ||
                (changes.ContainsKey(PhotoField.Altitude) && PhotoMetadata.TryCoordinates(CoordinatesField.RawValue, out _, out _));
            bool motionTime = CurrentDraft.CaptureDateTimeOverride.HasValue &&
                EditPhotoMetadataService.TryCaptureOffset(EffectivePhotoMetadata, out _);
            string scope = ResourceService.GetString(_host.HasEffectiveLivePhoto && (motionCoordinates || motionTime)
                ? "EditPage_InfoMotionMetadataScope"
                : "EditPage_InfoStaticMetadataScope");
            if (_host.HasEffectiveLivePhoto && CurrentDraft.CaptureDateTimeOverride.HasValue && !motionTime)
                scope += " " + ResourceService.GetString("EditPage_InfoTimeNoOffset");
            return scope;
        }
    }

    // ══════════════════════════════════════════════════════════════
    //  同步与异步探测
    // ══════════════════════════════════════════════════════════════

    public void Refresh(bool forceFieldSync = false)
    {
        if (_disposed)
            return;

        if (!ReferenceEquals(_infoDocument, _host.CurrentDocument))
        {
            _infoDocument = _host.CurrentDocument;
            _infoDraft = null;
            foreach (var row in AllPhotoFields)
                row.Cancel();
        }

        string? coverPath = CurrentDraft.ReplacedCoverPath;
        if (!string.Equals(coverPath, _infoCoverPath, StringComparison.OrdinalIgnoreCase))
        {
            _infoCoverPath = coverPath;
            _infoDraft = null;
            _infoReplacement = null;
            _replacementPhotoColor = null;
            _infoReplacementSize = default;
            CancelInfoCoverProbe();
            foreach (var row in AllPhotoFields)
                row.Cancel();

            if (!string.IsNullOrWhiteSpace(coverPath))
            {
                var ownedCts = new CancellationTokenSource();
                _infoCoverCts = ownedCts;
                _ = LoadReplacementPhotoInfoAsync(coverPath, ownedCts);
            }
        }

        if (forceFieldSync || !ReferenceEquals(_infoDraft, CurrentDraft))
        {
            _infoDraft = CurrentDraft;
            var changes = PhotoMetadata.ReadChanges(CurrentDraft.PhotoMetadataChanges);
            bool legacyStripGps = CurrentDraft.StripGpsLocation;
            bool legacyStripCamera = CurrentDraft.StripCameraModel;

            foreach (var row in AllPhotoFields)
            {
                string? effectiveValue;
                if (changes.TryGetValue(row.Field, out string? changedValue))
                    effectiveValue = changedValue;
                else if (legacyStripGps && PhotoMetadata.GpsFields.Contains(row.Field))
                    effectiveValue = null;
                else if (legacyStripCamera && PhotoMetadata.CameraFields.Contains(row.Field))
                    effectiveValue = null;
                else
                    effectiveValue = EffectivePhotoMetadata?.Fields.GetValueOrDefault(row.Field);

                row.SetValue(effectiveValue);
            }
        }

        bool canEdit = _host.HasEffectiveCoverPhoto;
        foreach (var row in AllPhotoFields)
            row.CanEdit = canEdit;

        RefreshPhotoAddress();
        NotifyAllInfoProperties();
    }

    public void NotifyLanguageChanged()
    {
        _infoDraft = null;
        Refresh(forceFieldSync: true);
        RefreshPhotoAddress(force: true);
        OnPropertyChanged(nameof(CoverTimingDetail));
        OnPropertyChanged(nameof(OriginalCoverDetail));
        OnPropertyChanged(nameof(MotionDurationDetail));
    }

    public void NotifyCoverAndTimingSummaryChanged()
    {
        OnPropertyChanged(nameof(CoverTimingDetail));
        OnPropertyChanged(nameof(OriginalCoverDetail));
        OnPropertyChanged(nameof(MotionDurationDetail));
    }

    public void RefreshPhotoAddress(bool force = false)
    {
        if (_disposed)
            return;

        string? coordinate = CoordinatesField.RawValue;
        var settings = SettingsViewModel.Instance;
        var region = (PhotoAddressRegion)Math.Clamp(settings.GeoLocationRegionIndex, 0, 2);
        bool valid = PhotoMetadata.TryCoordinates(coordinate, out decimal latitude, out decimal longitude);

        if (_host.CurrentDocument == null || !valid || !settings.IsGeoLocationEnabled)
        {
            CancelPhotoAddress();
            PhotoAddress = ResourceService.GetString(!valid ? "EditPage_DateTimeNotRecorded" : "EditPage_InfoLookupDisabled");
            return;
        }

        var request = (_host.CurrentDocument, coordinate!, region);
        if (!force && _addressRequest == request)
            return;

        CancelPhotoAddress();
        _addressRequest = request;
        var ownedCts = new CancellationTokenSource();
        _addressCts = ownedCts;
        PhotoAddress = ResourceService.GetString("EditPage_InfoLookupRunning");
        _ = LookupPhotoAddressAsync(latitude, longitude, region, ownedCts);
    }

    private void NotifyAllInfoProperties()
    {
        OnPropertyChanged(nameof(IsGpsPrivacyStripped));
        OnPropertyChanged(nameof(IsCameraPrivacyStripped));
        OnPropertyChanged(nameof(IsAnyPrivacyStripped));
        OnPropertyChanged(nameof(PrivacyStatusBadgeText));
        OnPropertyChanged(nameof(StripGpsLocation));
        OnPropertyChanged(nameof(StripCameraModel));
        OnPropertyChanged(nameof(HasCaptureDateTimeDraft));
        OnPropertyChanged(nameof(EffectiveCaptureDateTime));
        OnPropertyChanged(nameof(EffectiveCaptureDisplayTime));
        OnPropertyChanged(nameof(EditCaptureDateTimeSummaryText));
        OnPropertyChanged(nameof(InfoPhotoEditScope));
        OnPropertyChanged(nameof(InfoTimeDifference));
        OnPropertyChanged(nameof(InfoLocationDifference));
        OnPropertyChanged(nameof(InfoDirectionDifference));
        OnPropertyChanged(nameof(PhotoColorDetail));
        OnPropertyChanged(nameof(VideoColorDetail));
        OnPropertyChanged(nameof(MotionAudioTrackDetail));
        OnPropertyChanged(nameof(VideoAudioFormatDetail));
        OnPropertyChanged(nameof(CoverTimingDetail));
        OnPropertyChanged(nameof(OriginalCoverDetail));
        OnPropertyChanged(nameof(MotionDurationDetail));
    }

    private async Task LoadReplacementPhotoInfoAsync(string coverPath, CancellationTokenSource ownedCts)
    {
        try
        {
            CancellationToken token = ownedCts.Token;
            var photo = await NativeMediaService.ReadPhotoMetadataAsync(coverPath, token).ConfigureAwait(false);
            var size = await Task.Run(() => MediaImageDecoder.TryProbeImageDimensions(coverPath), token).ConfigureAwait(false);
            var format = Path.GetExtension(coverPath).ToLowerInvariant() switch
            {
                ".jpg" or ".jpeg" => ImageContainer.Jpeg,
                ".heic" or ".heif" => ImageContainer.Heic,
                _ => ImageContainer.Unknown
            };
            var color = await NativeMediaService.ReadEditorPhotoColorAsync(coverPath, SourceProtocol.NonLive, format, false, token).ConfigureAwait(false);

            _host.RunOnUi(() =>
            {
                if (_disposed || token.IsCancellationRequested ||
                    !string.Equals(_infoCoverPath, coverPath, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                _infoReplacement = photo;
                _replacementPhotoColor = color;
                _infoReplacementSize = size;
                _host.Cover.NotifyCoverDimensionDetailsChanged();
                _infoDraft = null;
                Refresh(forceFieldSync: true);
                _host.NotifyDocumentDimensionPropertiesChanged();
            });
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or UnauthorizedAccessException)
        {
            if (error is UnauthorizedAccessException)
                InsightsUpload.QueueDiagnostic("Editor", LocalInsights.Describe(error, "PreviewMetadata"));
        }
        finally
        {
            Interlocked.CompareExchange(ref _infoCoverCts, null, ownedCts);
            try { ownedCts.Dispose(); }
            catch { }
        }
    }

    private async Task LookupPhotoAddressAsync(
        decimal lat,
        decimal lon,
        PhotoAddressRegion region,
        CancellationTokenSource ownedCts)
    {
        try
        {
            CancellationToken token = ownedCts.Token;
            string language = CultureInfo.GetCultureInfo(LocalizationService.Instance.CurrentLanguage)
                .TwoLetterISOLanguageName;
            var result = await PhotoAddressLookup.Default.FindAsync(lat, lon, language, region, token).ConfigureAwait(false);
            _host.RunOnUi(() =>
            {
                if (_disposed || token.IsCancellationRequested)
                    return;
                PhotoAddress = result.Address ?? ResourceService.GetString(result.Status switch
                {
                    PhotoAddressStatus.NotFound => "EditPage_InfoLookupNotFound",
                    PhotoAddressStatus.NotConfigured => "EditPage_InfoLookupUnconfigured",
                    _ => "EditPage_InfoLookupUnavailable"
                });
            });
        }
        catch (OperationCanceledException)
        {
            // Expected on document switch or coordinate edit.
        }
        finally
        {
            Interlocked.CompareExchange(ref _addressCts, null, ownedCts);
            try { ownedCts.Dispose(); }
            catch { }
        }
    }

    private void BeginPhotoField(EditPhotoInfoRow selected)
    {
        foreach (var row in AllPhotoFields)
        {
            if (!ReferenceEquals(row, selected))
                row.Cancel();
        }
    }

    private void CommitPhotoField(PhotoField field, string? value)
    {
        if (!_host.HasEffectiveCoverPhoto)
            return;

        string? original = EffectivePhotoMetadata?.Fields.GetValueOrDefault(field);
        string patch = PhotoMetadata.WithChange(CurrentDraft.PhotoMetadataChanges, field, value, original);

        // If user explicitly enters a non-empty GPS or Camera/Lens value after privacy strip,
        // clear the corresponding strip flag so the user's intentional edit is never stripped.
        bool nextStripGps = CurrentDraft.StripGpsLocation;
        bool nextStripCamera = CurrentDraft.StripCameraModel;
        if (!string.IsNullOrWhiteSpace(value))
        {
            if (PhotoMetadata.GpsFields.Contains(field))
                nextStripGps = false;
            if (PhotoMetadata.CameraFields.Contains(field))
                nextStripCamera = false;
        }

        if (patch != CurrentDraft.PhotoMetadataChanges ||
            nextStripGps != CurrentDraft.StripGpsLocation ||
            nextStripCamera != CurrentDraft.StripCameraModel)
        {
            _draftStore.Commit(CurrentDraft with
            {
                PhotoMetadataChanges = patch,
                StripGpsLocation = nextStripGps,
                StripCameraModel = nextStripCamera
            });
        }
    }

    private void CancelInfoCoverProbe()
    {
        CancellationTokenSource? prev = Interlocked.Exchange(ref _infoCoverCts, null);
        if (prev != null)
        {
            try { prev.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    private void CancelPhotoAddress()
    {
        CancellationTokenSource? prev = Interlocked.Exchange(ref _addressCts, null);
        if (prev != null)
        {
            try { prev.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        _addressRequest = null;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        CancelPhotoAddress();
        CancelInfoCoverProbe();
    }
}
