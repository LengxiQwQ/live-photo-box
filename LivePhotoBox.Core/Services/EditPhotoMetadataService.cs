using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Workspace;
using LivePhotoBox.Models;

namespace LivePhotoBox.Services;

internal static class EditPhotoMetadataService
{
    internal sealed record MotionEdit(string Path, string? Time = null, string? Location = null)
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

    internal static async Task<MotionEdit> ApplyMotionAsync(string motion, string photo, EditDocument doc,
        EditDraftState draft, MediaWorkspace workspace, CancellationToken token)
    {
        var changes = PhotoMetadata.ReadChanges(draft.PhotoMetadataChanges);
        bool coordinateChanged = changes.ContainsKey(PhotoField.Coordinates);
        bool altitudeChanged = changes.ContainsKey(PhotoField.Altitude);
        bool stripGps = draft.StripGpsLocation;
        DateTime? capture = ChangedCaptureTime(doc, draft);
        if (capture == null && !coordinateChanged && !altitudeChanged && !stripGps) return new(motion);
        var photoMetadata = await NativeMediaService.ReadPhotoMetadataAsync(photo, token).ConfigureAwait(false);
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
        if (coordinateChanged || altitudeChanged)
        {
            if (PhotoMetadata.TryCoordinates(photoMetadata?.Fields.GetValueOrDefault(PhotoField.Coordinates), out var lat, out var lon))
            {
                string? rawAltitude = photoMetadata?.Fields.GetValueOrDefault(PhotoField.Altitude);
                location = EditorVideoMetadata.FormatPosition(lat, lon, decimal.TryParse(rawAltitude, NumberStyles.Number,
                    CultureInfo.InvariantCulture, out var meters) ? meters : null);
            }
            else if (coordinateChanged || stripGps)
                location = string.Empty;
        }
        else if (stripGps)
        {
            location = string.Empty;
        }
        if (time == null && location == null) return new(motion);
        string output = workspace.AllocateFilePath("editor-motion-metadata", Path.GetExtension(motion));
        await NativeMediaService.WriteEditorVideoAsync(motion, output, time, location, token).ConfigureAwait(false);
        return new(output, time, location);
    }

    internal static async Task<string> ApplyAsync(string image, EditDocument doc, EditDraftState draft,
        MediaWorkspace workspace, CancellationToken token, int transformQuality = 95)
    {
        string extension = Path.GetExtension(image);
        bool heic = extension.Equals(".heic", StringComparison.OrdinalIgnoreCase) ||
                    extension.Equals(".heif", StringComparison.OrdinalIgnoreCase);
        if (draft.Evaluate(doc).HasTransformChange || draft.StripGpsLocation || draft.StripCameraModel)
        {
            string transformed = workspace.AllocateFilePath("editor-image-transform", heic ? ".heic" : ".jpg");
            var attempt = await NativeMediaService.TryEditImageAsync(image, transformed, new()
            {
                RotationDegrees = draft.RotationDegrees,
                FlipHorizontal = draft.FlipHorizontal,
                Quality = transformQuality,
                StripGps = draft.StripGpsLocation,
                StripCameraModel = draft.StripCameraModel
            }, token).ConfigureAwait(false);
            if (!attempt.Succeeded)
                throw attempt.Failure ?? new InvalidOperationException(attempt.Diagnostic ?? "Image edit failed.");
            image = transformed;
        }
        var time = ChangedCaptureTime(doc, draft);
        if (time.HasValue || draft.PhotoMetadataChanges.Length != 0)
        {
            string edited = workspace.AllocateFilePath("editor-photo-metadata", heic ? ".heic" : ".jpg");
            await NativeMediaService.WritePhotoMetadataAsync(image, edited, draft.PhotoMetadataChanges, time, token)
                .ConfigureAwait(false);
            image = edited;
        }
        return image;
    }

    internal static Func<Stream, CancellationToken, Exception?>? CreateValidator(EditDocument doc, EditDraftState draft)
    {
        var time = ChangedCaptureTime(doc, draft);
        if (time == null && draft.PhotoMetadataChanges.Length == 0) return null;
        return (image, token) =>
        {
            try
            {
                NativeMediaService.VerifyPhotoMetadata(image, draft.PhotoMetadataChanges, time, token);
                return null;
            }
            catch (Exception failure) { return failure; }
        };
    }
}
