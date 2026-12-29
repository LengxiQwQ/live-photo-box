using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Workspace;
using LivePhotoBox.Models;

namespace LivePhotoBox.Services;

internal static class EditPhotoMetadataService
{
    private readonly record struct EffectivePhotoMetadataPlan(
        DateTime? CaptureTime,
        bool WipeAllGpsIfd,
        bool StripCameraAndSoftware,
        bool HasPatch,
        string ExpectedChangesJson);

    internal sealed record MotionEdit(
        string Path,
        string? Time = null,
        string? Location = null,
        bool CameraModelStripped = false)
    {
        internal Func<Stream, ulong, ulong, CancellationToken, Exception?>? GetValidator() =>
            Time == null && Location == null ? null : (stream, offset, length, token) =>
            {
                try
                {
                    NativeMediaService.VerifyEditorVideo(stream, offset, length, Time, Location, token);
                    return null;
                }
                catch (Exception failure) { return failure; }
            };
    }

    internal static DateTime? ChangedCaptureTime(EditDocument doc, EditDraftState draft) =>
        draft.CaptureDateTimeOverride is { } date && (date != doc.Metadata.DateTaken ||
            !string.IsNullOrWhiteSpace(draft.ReplacedCoverPath)) ? date : null;

    internal static bool TryCaptureOffset(PhotoMetadata.Snapshot? source, out TimeSpan offset)
    {
        offset = default;
        if (source?.TimeOffset is not { Length: 6 } value || value[0] is not ('+' or '-') ||
            !TimeSpan.TryParseExact(value[1..], "hh\\:mm", CultureInfo.InvariantCulture, out var magnitude) ||
            magnitude > TimeSpan.FromHours(14))
            return false;
        offset = value[0] == '-' ? -magnitude : magnitude;
        return true;
    }

    private static EffectivePhotoMetadataPlan BuildPhotoPlan(EditDocument doc, EditDraftState draft)
    {
        DateTime? captureTime = ChangedCaptureTime(doc, draft);
        var changes = PhotoMetadata.ReadChanges(draft.PhotoMetadataChanges);

        bool wipeAllGpsIfd = draft.StripGpsLocation ||
                             (changes.TryGetValue(PhotoField.Coordinates, out var coordVal) &&
                              coordVal is null &&
                              !(changes.TryGetValue(PhotoField.Altitude, out var altVal) && altVal is not null));

        bool stripCameraAndSoftware = PhotoMetadata.IsCameraStripped(draft, doc.Metadata.Photo);

        bool hasPatch = captureTime.HasValue || changes.Count > 0 || wipeAllGpsIfd || stripCameraAndSoftware;
        if (!hasPatch)
            return new EffectivePhotoMetadataPlan(null, false, false, false, string.Empty);

        var expected = new SortedDictionary<PhotoField, string?>(changes);
        if (wipeAllGpsIfd)
        {
            expected.TryAdd(PhotoField.Coordinates, null);
            expected.TryAdd(PhotoField.Altitude, null);
        }
        if (stripCameraAndSoftware)
        {
            foreach (var cameraField in PhotoMetadata.CameraFields)
                expected.TryAdd(cameraField, null);
        }

        string expectedJson = expected.Count == 0 ? string.Empty : JsonSerializer.Serialize(expected);
        return new EffectivePhotoMetadataPlan(
            captureTime,
            wipeAllGpsIfd,
            stripCameraAndSoftware,
            HasPatch: true,
            ExpectedChangesJson: expectedJson);
    }

    internal static async Task<MotionEdit> ApplyMotionAsync(string motion, string photo, EditDocument doc,
        EditDraftState draft, MediaWorkspace workspace, CancellationToken token)
    {
        var changes = PhotoMetadata.ReadChanges(draft.PhotoMetadataChanges);
        bool coordinateChanged = changes.ContainsKey(PhotoField.Coordinates);
        bool altitudeChanged = changes.ContainsKey(PhotoField.Altitude);
        bool stripGps = PhotoMetadata.IsGpsStripped(draft, doc.Metadata.Photo);
        bool stripCamera = PhotoMetadata.IsCameraStripped(draft, doc.Metadata.Photo);
        DateTime? capture = ChangedCaptureTime(doc, draft);
        if (capture == null && !coordinateChanged && !altitudeChanged && !stripGps && !stripCamera)
            return new(motion);

        bool needPhotoMetadata = capture != null || (!stripGps && (coordinateChanged || altitudeChanged));
        PhotoMetadata.Snapshot? photoMetadata = needPhotoMetadata && !string.IsNullOrWhiteSpace(photo) && File.Exists(photo)
            ? await NativeMediaService.ReadPhotoMetadataAsync(photo, token).ConfigureAwait(false)
            : null;

        string? time = null;
        if (capture is { } date)
        {
            TimeSpan offset;
            if (!TryCaptureOffset(photoMetadata, out offset))
            {
                var videoMeta = await NativeMediaService.ReadEditorVideoAsync(motion, 0, 0, token).ConfigureAwait(false);
                if (videoMeta != null && !string.IsNullOrWhiteSpace(videoMeta.Time) &&
                    DateTimeOffset.TryParse(videoMeta.Time, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var existingVideoTime))
                {
                    offset = existingVideoTime.Offset;
                }
                else
                {
                    offset = TimeZoneInfo.Local.GetUtcOffset(date);
                }
            }
            if (date.Ticks - offset.Ticks >= DateTime.MinValue.Ticks && date.Ticks - offset.Ticks <= DateTime.MaxValue.Ticks)
            {
                time = new DateTimeOffset(DateTime.SpecifyKind(date, DateTimeKind.Unspecified), offset)
                    .ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);
            }
        }

        string? location = null;
        if (stripGps)
        {
            location = string.Empty;
        }
        else if (coordinateChanged || altitudeChanged)
        {
            string? effectiveCoordinates = coordinateChanged
                ? changes[PhotoField.Coordinates]
                : photoMetadata?.Fields.GetValueOrDefault(PhotoField.Coordinates);
            string? effectiveAltitude = altitudeChanged
                ? changes[PhotoField.Altitude]
                : photoMetadata?.Fields.GetValueOrDefault(PhotoField.Altitude);

            if (PhotoMetadata.TryCoordinates(effectiveCoordinates, out var lat, out var lon))
            {
                location = EditorVideoMetadata.FormatPosition(lat, lon, decimal.TryParse(effectiveAltitude, NumberStyles.Number,
                    CultureInfo.InvariantCulture, out var meters) ? meters : null);
            }
            else if (coordinateChanged)
            {
                location = string.Empty;
            }
        }

        if (time == null && location == null && !stripCamera)
            return new(motion);

        string output = workspace.AllocateFilePath("editor-motion-metadata", Path.GetExtension(motion));
        await NativeMediaService.WriteEditorVideoMetadataAsync(
            motion, output, time, location, token, stripCameraModel: stripCamera).ConfigureAwait(false);
        return new(output, time, location, stripCamera);
    }

    internal static async Task<string> ApplyAsync(string image, EditDocument doc, EditDraftState draft,
        MediaWorkspace workspace, CancellationToken token, int transformQuality = 95)
    {
        string extension = Path.GetExtension(image);
        bool heic = extension.Equals(".heic", StringComparison.OrdinalIgnoreCase) ||
                    extension.Equals(".heif", StringComparison.OrdinalIgnoreCase);

        // Only re-encode pixels when geometric transforms (rotation / flip) are requested.
        // Privacy stripping and EXIF metadata edits are always applied losslessly via tag patching.
        if (draft.RotationDegrees != 0 || draft.FlipHorizontal)
        {
            string transformed = workspace.AllocateFilePath("editor-image-transform", heic ? ".heic" : ".jpg");
            var attempt = await NativeMediaService.TryEditImageAsync(image, transformed, new()
            {
                RotationDegrees = draft.RotationDegrees,
                FlipHorizontal = draft.FlipHorizontal,
                Quality = transformQuality,
                StripGps = false,
                StripCameraModel = false
            }, token).ConfigureAwait(false);
            if (!attempt.Succeeded)
                throw attempt.Failure ?? new InvalidOperationException(attempt.Diagnostic ?? "Image edit failed.");
            image = transformed;
        }

        var plan = BuildPhotoPlan(doc, draft);
        if (plan.HasPatch)
        {
            byte[] patch = PhotoMetadata.EncodePatch(
                draft.PhotoMetadataChanges,
                plan.CaptureTime,
                wipeAllGpsIfd: plan.WipeAllGpsIfd,
                stripCameraAndSoftware: plan.StripCameraAndSoftware);
            if (patch.Length > 0)
            {
                string edited = workspace.AllocateFilePath("editor-photo-metadata", heic ? ".heic" : ".jpg");
                await NativeMediaService.WritePhotoTagPatchAsync(image, edited, patch, token).ConfigureAwait(false);
                NativeMediaService.VerifyPhotoMetadata(edited, plan.ExpectedChangesJson, plan.CaptureTime, token);
                image = edited;
            }
        }

        return image;
    }

    internal static Func<Stream, CancellationToken, Exception?>? CreateValidator(EditDocument doc, EditDraftState draft)
    {
        var plan = BuildPhotoPlan(doc, draft);
        if (!plan.HasPatch)
            return null;

        return (image, token) =>
        {
            try
            {
                NativeMediaService.VerifyPhotoMetadata(image, plan.ExpectedChangesJson, plan.CaptureTime, token);
                return null;
            }
            catch (Exception failure) { return failure; }
        };
    }
}
