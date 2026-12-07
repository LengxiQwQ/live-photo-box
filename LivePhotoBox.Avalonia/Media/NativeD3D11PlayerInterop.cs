using System;
using System.Runtime.InteropServices;

namespace LivePhotoBox.Avalonia.Media;

/// <summary>
/// Pure C ABI P/Invoke bindings to LivePhotoBox.Video.Libav.dll's D3D11VA + Direct3D 11 preview player.
/// </summary>
internal static unsafe class NativeD3D11PlayerInterop
{
    public const string LibraryName = "LivePhotoBox.Video.Libav";

    public const int StatusOk = 0;
    public const int StatusCancelled = 6;

    public const int WaveformStatusOk = 0;
    public const int WaveformStatusNoAudio = 1;
    public const int WaveformStatusSilent = 2;
    public const int WaveformStatusError = 3;

    public const int StateClosed = 0;
    public const int StateOpening = 1;
    public const int StateReady = 2;
    public const int StatePlaying = 3;
    public const int StatePaused = 4;
    public const int StateEnded = 5;
    public const int StateError = 6;

    [StructLayout(LayoutKind.Sequential)]
    public struct MediaInfoV1
    {
        public uint StructSize;
        public int Width;
        public int Height;
        public int RotationDegrees;
        public int HasAudio;
        public int UsedHwDecode;
        public int IsHdr;
        public int Reserved;
        public long DurationUs;
        public fixed byte CodecName[64];
        public fixed byte PixelFormat[32];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SurfaceV1
    {
        public uint StructSize;
        public int IsNtHandle;
        public ulong SharedHandle;
        public int SlotIndex;
        public int Width;
        public int Height;
        public int UsedGpuBlit;
        public ulong SurfaceGeneration;
        public ulong FrameSerial;
        public long PtsUs;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate void FrameCallbackV1(
        nint context,
        ulong surfaceGeneration,
        ulong frameSerial,
        long ptsUs,
        int width,
        int height);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int lpb_video_player_create(
        ulong adapterLuid,
        int headless,
        int preferNtHandle,
        int preferKeyedMutex,
        out nint handle);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void lpb_video_player_destroy(nint handle);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int lpb_video_player_open(
        nint handle,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string utf8Path,
        ref MediaInfoV1 outInfo);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int lpb_video_player_play(nint handle);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int lpb_video_player_pause(nint handle);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int lpb_video_player_stop(nint handle);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int lpb_video_player_seek(nint handle, long targetUs, int exact);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int lpb_video_player_scrub_to(nint handle, long targetPtsUs, int preferFastKeyframe);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int lpb_video_player_step_frame(nint handle, int delta);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int lpb_video_player_set_loop(nint handle, int enabled, long startUs, long endUs);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int lpb_video_player_set_audio(nint handle, int muted, float volume);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int lpb_video_player_get_state(
        nint handle,
        out int state,
        out long positionUs,
        out long durationUs);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int lpb_video_player_get_shared_surface(
        nint handle,
        ref SurfaceV1 outSurface);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void lpb_video_player_set_frame_callback(
        nint handle,
        nint callback,
        nint context);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int lpb_video_player_verify_consumer_read(
        nint handle,
        out int nonBlackPixels);

    [StructLayout(LayoutKind.Sequential)]
    public struct VideoFrameProbeV1
    {
        public uint StructSize;
        public int DisplayWidth;
        public int DisplayHeight;
        public int RotationDegrees;
        public int IsHdr;
        public int HasAudio;
        public uint TotalFrames;
        public uint Reserved;
        public long DurationUs;
        public double Fps;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int BgraFrameCallbackV1(
        nint context,
        uint emittedIndex,
        long ptsUs,
        int width,
        int height,
        byte* bgraPixels,
        int strideBytes);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int lpb_video_player_get_audio_stats(
        nint handle,
        out int queuedMs,
        out ulong submittedFrames,
        out ulong droppedFrames,
        out ulong underruns);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int lpb_video_probe_frame_timestamps(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string utf8Path,
        long* outPtsUs,
        uint capacity,
        out uint outCount,
        ref VideoFrameProbeV1 outProbe);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int lpb_video_extract_frame_bgra32(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string utf8Path,
        long targetPtsUs,
        int targetFrameIndex,
        uint maxDimension,
        int exactSeek,
        byte* outBgra,
        uint outCapacity,
        out int outWidth,
        out int outHeight,
        out long outSelectedPtsUs);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int lpb_video_extract_frame_batch_bgra32(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string utf8Path,
        long startPtsUs,
        long endPtsUs,
        uint maxDimension,
        uint maxFrames,
        nint callback,
        nint context,
        out uint outEmittedCount);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int lpb_video_extract_waveform_v1(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string utf8Path,
        uint bucketCount,
        float* outPeaks,
        out uint outCount,
        out int outWaveformStatus);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int lpb_video_frame_session_open(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string utf8Path,
        ref VideoFrameProbeV1 outProbe,
        out nint outSession);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void lpb_video_frame_session_destroy(nint session);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int lpb_video_frame_session_get_timestamps(
        nint session,
        long* outPtsUs,
        byte* outKeyframeFlags,
        uint capacity,
        out uint outCount);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int lpb_video_frame_session_extract_frame_bgra32(
        nint session,
        int frameIndex,
        long targetPtsUs,
        uint maxDimension,
        int* cancelFlag,
        byte* outBgra,
        uint outCapacity,
        out int outWidth,
        out int outHeight,
        out long outSelectedPtsUs);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int lpb_video_frame_session_extract_indices_bgra32(
        nint session,
        int* frameIndices,
        uint indexCount,
        uint maxDimension,
        int* cancelFlag,
        nint callback,
        nint context,
        out uint outEmittedCount);

    public static string ReadFixedUtf8(byte* ptr, int capacity)
    {
        int len = 0;
        while (len < capacity && ptr[len] != 0) len++;
        return Marshal.PtrToStringUTF8((nint)ptr, len) ?? string.Empty;
    }
}
