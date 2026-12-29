using System;
using System.Collections.Generic;
using System.IO;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LivePhotoBox.Models;
using LivePhotoBox.Media.Models;

namespace LivePhotoBox.Interop;

internal static partial class NativeMethods
{
    [LibraryImport(LibraryName, EntryPoint = "lpb_read_photo_tags_v1", StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static unsafe partial NativeResult ReadPhotoTags(nint context, string path, byte* bytes,
        uint capacity, out uint written);

    [LibraryImport(LibraryName, EntryPoint = "lpb_read_photo_tags_bytes_v1")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static unsafe partial NativeResult ReadPhotoTagsFromBytes(nint context, byte* image, uint length,
        byte* bytes, uint capacity, out uint written);

    [LibraryImport(LibraryName, EntryPoint = "lpb_write_photo_tags_v1", StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static unsafe partial NativeResult WritePhotoTags(nint context, string source, string target,
        byte* bytes, uint length);

    [LibraryImport(LibraryName, EntryPoint = "lpb_read_editor_movie_v1", StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static unsafe partial NativeResult ReadEditorMovie(nint context, string path, ulong offset, ulong length,
        byte* bytes, uint capacity);

    [LibraryImport(LibraryName, EntryPoint = "lpb_read_editor_movie_v2", StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static unsafe partial NativeResult ReadEditorMovieWithAudioTrackCount(nint context, string path,
        ulong offset, ulong length, byte* bytes, uint capacity);

    [LibraryImport(LibraryName, EntryPoint = "lpb_write_editor_movie_v1", StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial NativeResult WriteEditorMovie(nint context, string source, string target, string? time, string? location);

    [LibraryImport(LibraryName, EntryPoint = "lpb_write_editor_movie_v2", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial NativeResult WriteEditorMovieV2(nint context, string source, string target, string? time, string? location, uint stripCameraModel);

    [LibraryImport(LibraryName, EntryPoint = "lpb_read_editor_movie_tags_v1")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static unsafe partial NativeResult ReadEditorMovieTags(nint context, byte* movie, uint length, byte* output, uint capacity);
}

public static partial class NativeMediaService
{
    /// <summary>
    /// Sentinel tag in EXIF GPS directory (<c>dir = 2, tag = 0xFFFF, type = 0, count = 0</c>)
    /// for <c>lpb_write_photo_tags_v1</c> to losslessly strip the entire IFD0 GPS pointer (0x8825)
    /// and wipe all GPS IFD entries on JPEG (updating MPF) and HEIC (preserving GainMap &amp; aux items)
    /// without re-encoding pixels.
    /// </summary>
    internal const ushort GpsIfdWipeTag = 0xFFFF;
    internal static async Task<EditorPhotoColor?> ReadEditorPhotoColorAsync(string path, SourceProtocol protocol,
        ImageContainer container, bool gainMap, CancellationToken token)
    {
        EditorPhotoColor? color = null;
        if (container == ImageContainer.Heic)
        {
            var info = await Task.Run(() =>
            {
                using var context = NativeContext.Create(token);
                var nativeInfo = new NativeHeicImageInfo { StructSize = (uint)Marshal.SizeOf<NativeHeicImageInfo>() };
                return NativeMethods.InspectHeicImage(context.Handle, path, ref nativeInfo) == NativeResult.Ok
                    ? (NativeHeicImageInfo?)nativeInfo : null;
            }, token).ConfigureAwait(false);
            if (info is { } observed)
            {
                color = new EditorPhotoColor(observed.NclxPrimaries, observed.NclxTransfer,
                    observed.SourceBitDepth, observed.HasIcc != 0, gainMap);
                if (gainMap || observed.AuxiliaryCount == 0) return color;
            }
        }
        if (container is not (ImageContainer.Heic or ImageContainer.Jpeg)) return null;
        var observation = await TryCapturePreservationObservationAsync(path, protocol, container, token).ConfigureAwait(false);
        if (observation.Observation is not { } facts) return color;
        return (color ?? new EditorPhotoColor(0, 0, 0, facts.HasIcc && !facts.IccParseError, gainMap)) with
        {
            HasGainMap = gainMap || facts.HasGainMapMeta || facts.HasHeicGainMapSemantic
        };
    }
    internal static Task<EditorVideoMetadata?> ReadEditorVideoAsync(string path, long offset, long length, CancellationToken token) =>
        Task.Run(() => ReadEditorVideo(path, offset, length, token), token);

    private static unsafe EditorVideoMetadata? ReadEditorVideo(string path, long offset, long length, CancellationToken token)
    {
        using var context = NativeContext.Create(token);
        Span<byte> wire = stackalloc byte[1024];
        fixed (byte* buffer = wire)
        {
            NativeResult result;
            try
            {
                result = NativeMethods.ReadEditorMovieWithAudioTrackCount(context.Handle, path,
                    (ulong)offset, (ulong)length, buffer, (uint)wire.Length);
            }
            catch (EntryPointNotFoundException)
            {
                result = NativeMethods.ReadEditorMovie(context.Handle, path, (ulong)offset, (ulong)length, buffer, (uint)wire.Length);
            }
            token.ThrowIfCancellationRequested();
            if (result != NativeResult.Ok) return null;
        }
        int end = wire.IndexOf((byte)0);
        if (end < 0) return null;
        var rows = Encoding.ASCII.GetString(wire[..end]).Split('\n');
        uint? audioTracks = rows.Length == 8 && uint.TryParse(rows[6], NumberStyles.None, CultureInfo.InvariantCulture, out uint count) ? count : null;
        return rows.Length is 6 or 8 && ulong.TryParse(rows[2], NumberStyles.None, CultureInfo.InvariantCulture, out var epoch) &&
            uint.TryParse(rows[3], NumberStyles.None, CultureInfo.InvariantCulture, out uint primaries) &&
            uint.TryParse(rows[4], NumberStyles.None, CultureInfo.InvariantCulture, out uint transfer) &&
            uint.TryParse(rows[5], NumberStyles.None, CultureInfo.InvariantCulture, out uint depth)
            ? new EditorVideoMetadata(rows[0], rows[1], epoch, primaries, transfer, depth, audioTracks,
                rows.Length == 8 ? rows[7] : "") : null;
    }

    internal static Task WriteEditorVideoAsync(string source, string destination, string? time, string? position, CancellationToken token) =>
        WriteEditorVideoMetadataAsync(source, destination, time, position, token, stripCameraModel: false);

    internal static Task WriteEditorVideoMetadataAsync(
        string source,
        string destination,
        string? time,
        string? position,
        CancellationToken token,
        bool stripCameraModel = false) =>
        Task.Run(() =>
        {
            using var context = NativeContext.Create(token);
            NativeResult result;
            try
            {
                result = NativeMethods.WriteEditorMovieV2(
                    context.Handle, source, destination, time, position, stripCameraModel ? 1u : 0u);
            }
            catch (EntryPointNotFoundException)
            {
                if (time is null && position is null)
                {
                    throw new NotSupportedException(
                        "The loaded Native runtime does not export lpb_write_editor_movie_v2 required for camera metadata stripping.");
                }
                result = NativeMethods.WriteEditorMovie(context.Handle, source, destination, time, position);
            }
            RegisterEditorOutputs(context);
            token.ThrowIfCancellationRequested();
            if (result != NativeResult.Ok) throw context.CreateFailure(result);
            var observed = ReadEditorVideo(destination, 0, 0, token);
            if (observed == null || (time != null && observed.Time != time) || (position != null && observed.Location != position))
                throw new InvalidDataException("The edited motion video did not retain the requested metadata.");
        }, token);

    internal static unsafe void VerifyEditorVideo(Stream stream, ulong offset, ulong length,
        string? expectedTime, string? expectedLocation, CancellationToken token)
    {
        if (length == 0 && offset == 0) length = (ulong)stream.Length;
        if (length is < 8 or > 512 * 1024 * 1024 || offset > (ulong)stream.Length || length > (ulong)stream.Length - offset)
            throw new InvalidDataException("Could not locate the saved motion video for metadata verification.");
        token.ThrowIfCancellationRequested();
        stream.Position = (long)offset;
        var bytes = new byte[(int)length];
        stream.ReadExactly(bytes);
        Span<byte> wire = stackalloc byte[1024];
        using var context = NativeContext.Create(token);
        fixed (byte* movie = bytes, output = wire)
        {
            var result = NativeMethods.ReadEditorMovieTags(context.Handle, movie, (uint)length, output, (uint)wire.Length);
            if (result != NativeResult.Ok) throw context.CreateFailure(result);
        }
        int end = wire.IndexOf((byte)0);
        if (end < 0) throw new InvalidDataException("Invalid motion metadata readback.");
        string[] tags = Encoding.ASCII.GetString(wire[..end]).Split('\n');
        if (tags.Length != 2 || expectedTime != null && expectedTime != tags[0] ||
            expectedLocation != null && expectedLocation != tags[1])
            throw new InvalidDataException("The output motion video did not retain the edited time or location.");
    }

    internal static Task<PhotoMetadata.Snapshot?> ReadPhotoMetadataAsync(string path, CancellationToken token) =>
        Task.Run(() => ReadPhotoMetadata(path, token), token);

    private static PhotoMetadata.Snapshot? ReadPhotoMetadata(string path, CancellationToken token)
    {
        using var context = NativeContext.Create(token);
        var data = new byte[64 * 1024];
        var result = ReadPhotoTagBytes(context, path, data, out int length);
        token.ThrowIfCancellationRequested();
        return result == NativeResult.Ok ? PhotoMetadata.Decode(data.AsSpan(0, length)) : null;
    }

    private static unsafe NativeResult ReadPhotoTagBytes(NativeContext context, string path, byte[] data, out int length)
    {
        fixed (byte* buffer = data)
        {
            var result = NativeMethods.ReadPhotoTags(context.Handle, path, buffer, (uint)data.Length, out uint written);
            length = written <= data.Length ? (int)written : 0;
            return result;
        }
    }

    internal static Task WritePhotoTagPatchAsync(string source, string destination, byte[] patch, CancellationToken token) =>
        Task.Run(() =>
        {
            ArgumentNullException.ThrowIfNull(patch);
            using var context = NativeContext.Create(token);
            unsafe
            {
                fixed (byte* bytes = patch)
                {
                    var result = NativeMethods.WritePhotoTags(context.Handle, source, destination, bytes, (uint)patch.Length);
                    RegisterEditorOutputs(context);
                    token.ThrowIfCancellationRequested();
                    if (result != NativeResult.Ok) throw context.CreateFailure(result);
                }
            }
        }, token);

    internal static Task WritePhotoMetadataAsync(string source, string destination, string changes, DateTime? time,
        CancellationToken token) => Task.Run(() =>
    {
        using var context = NativeContext.Create(token);
        byte[] patch = PhotoMetadata.EncodePatch(changes, time);
        unsafe
        {
            fixed (byte* bytes = patch)
            {
                var result = NativeMethods.WritePhotoTags(context.Handle, source, destination, bytes, (uint)patch.Length);
                RegisterEditorOutputs(context);
                token.ThrowIfCancellationRequested();
                if (result != NativeResult.Ok) throw context.CreateFailure(result);
            }
        }
        VerifyPhotoMetadata(destination, changes, time, token);
    }, token);

    internal static void VerifyPhotoMetadata(string path, string changes, DateTime? time, CancellationToken token)
        => VerifyPhotoMetadata(ReadPhotoMetadata(path, token), changes, time);

    internal static unsafe void VerifyPhotoMetadata(Stream image, string changes, DateTime? time, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (image.Length is < 4 or > 128 * 1024 * 1024)
            throw new InvalidDataException("Edited photo exceeds the metadata verification size limit.");
        byte[] bytes = new byte[(int)image.Length];
        byte[] tags = new byte[64 * 1024];
        image.ReadExactly(bytes);
        using var context = NativeContext.Create(token);
        fixed (byte* input = bytes, output = tags)
        {
            var result = NativeMethods.ReadPhotoTagsFromBytes(context.Handle, input, (uint)bytes.Length,
                output, (uint)tags.Length, out uint written);
            if (result != NativeResult.Ok) throw context.CreateFailure(result);
            VerifyPhotoMetadata(PhotoMetadata.Decode(tags.AsSpan(0, (int)written)), changes, time);
        }
    }

    private static void VerifyPhotoMetadata(PhotoMetadata.Snapshot? observed, string changes, DateTime? time)
    {
        if (observed is null) throw new InvalidDataException("Could not read the edited photo metadata.");
        if (time is not null && observed.CaptureTime != time)
            throw new InvalidDataException("The output photo did not retain the edited capture time.");
        foreach (var (field, expected) in PhotoMetadata.ReadChanges(changes))
        {
            if (observed.Fields.GetValueOrDefault(field) != expected)
                throw new InvalidDataException($"The output photo did not retain the edited {field} value.");
        }
    }
}
