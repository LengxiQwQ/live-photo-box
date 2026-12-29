using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace LivePhotoBox.Media;

public enum TimelineWaveformState
{
    None = 0,
    Loading = 1,
    Ready = 2,
    NoAudio = 3,
    Silent = 4,
    Unavailable = 5
}

public sealed record ExtractedWaveformResult(
    TimelineWaveformState State,
    float[] Peaks);

public sealed record VideoFrameIndexProbeResult(
    int DisplayWidth,
    int DisplayHeight,
    int RotationDegrees,
    bool IsHdr,
    bool HasAudio,
    int TotalFrames,
    long DurationUs,
    double Fps,
    long[] FramePtsUs,
    bool[]? KeyframeFlags = null);

public sealed record ExtractedBgraFrame(
    WriteableBitmap Bitmap,
    int Width,
    int Height,
    long PtsUs);

/// <summary>
/// Persistent Libav frame-extraction session keeping AVFormatContext + slice-threaded AVCodecContext
/// + SwsContext alive across timeline tile batches and interactive scrubbing, with GOP forward-cursor
/// reuse and sub-millisecond native cancellation.
/// </summary>
public sealed unsafe class NativeVideoFrameSession : IDisposable
{
    private readonly object _sync = new();
    private nint _handle;
    private bool _disposed;

    public VideoFrameIndexProbeResult Probe { get; }

    private NativeVideoFrameSession(nint handle, VideoFrameIndexProbeResult probe)
    {
        _handle = handle;
        Probe = probe;
    }

    public static NativeVideoFrameSession? TryOpen(string videoPath)
    {
        if (string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath))
            return null;

        nint handle = nint.Zero;
        try
        {
            var probeStruct = new NativeD3D11PlayerInterop.VideoFrameProbeV1
            {
                StructSize = (uint)Marshal.SizeOf<NativeD3D11PlayerInterop.VideoFrameProbeV1>()
            };

            int rc = NativeD3D11PlayerInterop.lpb_video_frame_session_open(videoPath, ref probeStruct, out handle);
            if (rc != NativeD3D11PlayerInterop.StatusOk || handle == nint.Zero || probeStruct.TotalFrames == 0)
            {
                if (handle != nint.Zero)
                    NativeD3D11PlayerInterop.lpb_video_frame_session_destroy(handle);
                return null;
            }

            int cap = (int)Math.Clamp(probeStruct.TotalFrames, 1u, (uint)NativeVideoFrameExtractor.MaxProbeFrames);
            long[] pts = new long[cap];
            byte[] keyBytes = new byte[cap];
            uint actualCount;
            int tsRc;
            fixed (long* pPts = pts)
            fixed (byte* pKeys = keyBytes)
            {
                tsRc = NativeD3D11PlayerInterop.lpb_video_frame_session_get_timestamps(
                    handle, pPts, pKeys, (uint)cap, out actualCount);
            }

            if (tsRc != NativeD3D11PlayerInterop.StatusOk || actualCount == 0)
            {
                NativeD3D11PlayerInterop.lpb_video_frame_session_destroy(handle);
                return null;
            }

            int n = (int)Math.Min(actualCount, (uint)cap);
            if (n != pts.Length)
                Array.Resize(ref pts, n);

            bool[] keyFlags = new bool[n];
            for (int i = 0; i < n; i++)
                keyFlags[i] = keyBytes[i] != 0;

            var probe = new VideoFrameIndexProbeResult(
                probeStruct.DisplayWidth,
                probeStruct.DisplayHeight,
                probeStruct.RotationDegrees,
                probeStruct.IsHdr != 0,
                probeStruct.HasAudio != 0,
                n,
                probeStruct.DurationUs,
                probeStruct.Fps,
                pts,
                keyFlags);

            return new NativeVideoFrameSession(handle, probe);
        }
        catch
        {
            if (handle != nint.Zero)
                NativeD3D11PlayerInterop.lpb_video_frame_session_destroy(handle);
            return null;
        }
    }

    private static bool TryRegisterCancelFlag(
        CancellationToken ct,
        int[] cancelBox,
        out CancellationTokenRegistration registration)
    {
        registration = default;
        if (ct.IsCancellationRequested)
        {
            Volatile.Write(ref cancelBox[0], 1);
            return false;
        }
        if (!ct.CanBeCanceled)
            return true;

        try
        {
            registration = ct.Register(
                static state => Volatile.Write(ref ((int[])state!)[0], 1),
                cancelBox);
            if (ct.IsCancellationRequested || Volatile.Read(ref cancelBox[0]) != 0)
            {
                registration.Dispose();
                registration = default;
                return false;
            }
            return true;
        }
        catch (ObjectDisposedException)
        {
            Volatile.Write(ref cancelBox[0], 1);
            registration = default;
            return false;
        }
    }

    public ExtractedBgraFrame? TryExtractFrameBgra32(
        int frameIndex,
        long targetPtsUs,
        int maxDimension,
        CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested)
            return null;

        int[] cancelBox = [0];
        if (!TryRegisterCancelFlag(ct, cancelBox, out CancellationTokenRegistration reg))
            return null;

        using (reg)
        {
            int boundedDim = Math.Clamp(maxDimension, 32, 2560);
            int initialCapacity = checked(boundedDim * boundedDim * 4);
            byte[] buffer = NativeVideoFrameExtractor.RentFrameBuffer(initialCapacity);

            try
            {
                lock (_sync)
                {
                    if (_disposed || _handle == nint.Zero || Volatile.Read(ref cancelBox[0]) != 0)
                        return null;

                    int width;
                    int height;
                    long selectedPts;
                    int rc;
                    fixed (int* pCancel = cancelBox)
                    fixed (byte* ptr = buffer)
                    {
                        rc = NativeD3D11PlayerInterop.lpb_video_frame_session_extract_frame_bgra32(
                            _handle,
                            frameIndex,
                            targetPtsUs,
                            (uint)boundedDim,
                            pCancel,
                            ptr,
                            (uint)buffer.Length,
                            out width,
                            out height,
                            out selectedPts);
                    }

                    if (rc != NativeD3D11PlayerInterop.StatusOk &&
                        rc != NativeD3D11PlayerInterop.StatusCancelled &&
                        width > 0 && height > 0)
                    {
                        int needed = checked(width * height * 4);
                        if (needed > buffer.Length && needed <= 64 * 1024 * 1024)
                        {
                            NativeVideoFrameExtractor.ReturnFrameBuffer(buffer);
                            buffer = NativeVideoFrameExtractor.RentFrameBuffer(needed);
                            fixed (int* pCancel = cancelBox)
                            fixed (byte* ptr = buffer)
                            {
                                rc = NativeD3D11PlayerInterop.lpb_video_frame_session_extract_frame_bgra32(
                                    _handle,
                                    frameIndex,
                                    targetPtsUs,
                                    (uint)boundedDim,
                                    pCancel,
                                    ptr,
                                    (uint)buffer.Length,
                                    out width,
                                    out height,
                                    out selectedPts);
                            }
                        }
                    }

                    if (rc != NativeD3D11PlayerInterop.StatusOk || width <= 0 || height <= 0 || ct.IsCancellationRequested)
                        return null;

                    WriteableBitmap wb = NativeVideoFrameExtractor.CreateWriteableBitmapFromBgra(buffer, width, height, width * 4);
                    return new ExtractedBgraFrame(wb, width, height, selectedPts);
                }
            }
            catch
            {
                return null;
            }
            finally
            {
                NativeVideoFrameExtractor.ReturnFrameBuffer(buffer);
            }
        }
    }

    public int ExtractIndicesBgra32(
        int[] sortedFrameIndices,
        int maxDimension,
        Func<int, ExtractedBgraFrame, bool> onFrameDecoded,
        CancellationToken ct = default)
    {
        if (sortedFrameIndices == null || sortedFrameIndices.Length == 0 || ct.IsCancellationRequested)
            return 0;

        int[] cancelBox = [0];
        if (!TryRegisterCancelFlag(ct, cancelBox, out CancellationTokenRegistration reg))
            return 0;

        using (reg)
        {
            int boundedDim = Math.Clamp(maxDimension, 32, 1024);
            int emittedTotal = 0;

            NativeD3D11PlayerInterop.BgraFrameCallbackV1 callback = (ctx, frameIndex, ptsUs, width, height, pixels, stride) =>
            {
                if (ct.IsCancellationRequested || Volatile.Read(ref cancelBox[0]) != 0)
                    return 1;
                if (pixels == null || width <= 0 || height <= 0 || stride < width * 4)
                    return 0;

                try
                {
                    WriteableBitmap wb = NativeVideoFrameExtractor.CreateWriteableBitmapFromBgraPointer(pixels, width, height, stride);
                    bool keepGoing = onFrameDecoded((int)frameIndex, new ExtractedBgraFrame(wb, width, height, ptsUs));
                    emittedTotal++;
                    return keepGoing ? 0 : 1;
                }
                catch
                {
                    return 1;
                }
            };

            lock (_sync)
            {
                if (_disposed || _handle == nint.Zero || Volatile.Read(ref cancelBox[0]) != 0)
                    return 0;

                try
                {
                    nint cbPtr = Marshal.GetFunctionPointerForDelegate(callback);
                    fixed (int* pIndices = sortedFrameIndices)
                    fixed (int* pCancel = cancelBox)
                    {
                        _ = NativeD3D11PlayerInterop.lpb_video_frame_session_extract_indices_bgra32(
                            _handle,
                            pIndices,
                            (uint)sortedFrameIndices.Length,
                            (uint)boundedDim,
                            pCancel,
                            cbPtr,
                            nint.Zero,
                            out _);
                    }
                    GC.KeepAlive(callback);
                }
                catch
                {
                }
            }

            return emittedTotal;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            if (_handle != nint.Zero)
            {
                NativeD3D11PlayerInterop.lpb_video_frame_session_destroy(_handle);
                _handle = nint.Zero;
            }
        }
    }
}

/// <summary>
/// Pure-memory Libav frame index prober, audio waveform extractor, and BGRA32 extractor
/// (zero disk temp files, zero JPEG re-encode, zero Media Foundation dependency).
/// </summary>
public static unsafe class NativeVideoFrameExtractor
{
    public const int MaxProbeFrames = 36_000;

    /// <summary>
    /// Fast pure-Libav audio waveform extraction (zero Media Foundation dependency).
    /// Distinguishes Ready / NoAudio / Silent / Unavailable states cleanly.
    /// </summary>
    public static ExtractedWaveformResult ExtractWaveformLibav(string videoPath, int bucketCount = 480)
    {
        if (string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath))
            return new ExtractedWaveformResult(TimelineWaveformState.Unavailable, Array.Empty<float>());

        int safeBuckets = Math.Clamp(bucketCount, 16, 1024);
        float[] peaks = new float[safeBuckets];
        try
        {
            uint outCount;
            int wfStatus;
            int rc;
            fixed (float* ptr = peaks)
            {
                rc = NativeD3D11PlayerInterop.lpb_video_extract_waveform_v1(
                    videoPath,
                    (uint)safeBuckets,
                    ptr,
                    out outCount,
                    out wfStatus);
            }

            if (wfStatus == NativeD3D11PlayerInterop.WaveformStatusNoAudio)
                return new ExtractedWaveformResult(TimelineWaveformState.NoAudio, Array.Empty<float>());

            if (rc != NativeD3D11PlayerInterop.StatusOk)
                return new ExtractedWaveformResult(TimelineWaveformState.Unavailable, Array.Empty<float>());

            if (wfStatus == NativeD3D11PlayerInterop.WaveformStatusSilent)
            {
                int silentLen = (int)Math.Min(outCount, (uint)safeBuckets);
                if (silentLen != peaks.Length)
                    Array.Resize(ref peaks, silentLen);
                return new ExtractedWaveformResult(TimelineWaveformState.Silent, peaks);
            }

            if (outCount == 0)
                return new ExtractedWaveformResult(TimelineWaveformState.Unavailable, Array.Empty<float>());

            int actual = (int)Math.Min(outCount, (uint)safeBuckets);
            if (actual != peaks.Length)
                Array.Resize(ref peaks, actual);

            return new ExtractedWaveformResult(TimelineWaveformState.Ready, peaks);
        }
        catch
        {
            return new ExtractedWaveformResult(TimelineWaveformState.Unavailable, Array.Empty<float>());
        }
    }

    /// <summary>
    /// Demux-only scan of video packets to retrieve sorted per-frame PTS timestamps in microseconds.
    /// Zero frame pixels are decoded.
    /// </summary>
    public static VideoFrameIndexProbeResult? TryProbeFrameTimestamps(string videoPath)
    {
        if (string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath))
            return null;

        long[] ptsBuffer = ArrayPool<long>.Shared.Rent(MaxProbeFrames);
        try
        {
            var probe = new NativeD3D11PlayerInterop.VideoFrameProbeV1
            {
                StructSize = (uint)Marshal.SizeOf<NativeD3D11PlayerInterop.VideoFrameProbeV1>()
            };

            uint count;
            int rc;
            fixed (long* ptsPtr = ptsBuffer)
            {
                rc = NativeD3D11PlayerInterop.lpb_video_probe_frame_timestamps(
                    videoPath,
                    ptsPtr,
                    (uint)MaxProbeFrames,
                    out count,
                    ref probe);
            }

            if (rc != NativeD3D11PlayerInterop.StatusOk || count == 0)
                return null;

            int safeCount = (int)Math.Min(count, (uint)MaxProbeFrames);
            long[] trimmed = new long[safeCount];
            Array.Copy(ptsBuffer, trimmed, safeCount);
            return new VideoFrameIndexProbeResult(
                probe.DisplayWidth,
                probe.DisplayHeight,
                probe.RotationDegrees,
                probe.IsHdr != 0,
                probe.HasAudio != 0,
                (int)probe.TotalFrames,
                probe.DurationUs,
                probe.Fps,
                trimmed);
        }
        catch
        {
            return null;
        }
        finally
        {
            ArrayPool<long>.Shared.Return(ptsBuffer);
        }
    }

    private static readonly ArrayPool<byte> LargeFramePool =
        ArrayPool<byte>.Create(maxArrayLength: 32 * 1024 * 1024, maxArraysPerBucket: 4);

    internal static byte[] RentFrameBuffer(int minLength) => LargeFramePool.Rent(minLength);
    internal static void ReturnFrameBuffer(byte[] buffer) => LargeFramePool.Return(buffer);

    /// <summary>
    /// Early-exit single-frame BGRA32 extraction directly into an Avalonia WriteableBitmap.
    /// Ideal for one-off video first-frame thumbnails (&lt;100ms).
    /// </summary>
    public static ExtractedBgraFrame? TryExtractFrameBgra32(
        string videoPath,
        long targetPtsUs,
        int targetFrameIndex,
        int maxDimension,
        bool exactSeek = true,
        CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested || string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath))
            return null;

        int boundedDim = Math.Clamp(maxDimension, 32, 2560);
        int initialCapacity = checked(boundedDim * boundedDim * 4);
        byte[] buffer = RentFrameBuffer(initialCapacity);
        try
        {
            int width;
            int height;
            long selectedPts;
            int rc;
            fixed (byte* ptr = buffer)
            {
                rc = NativeD3D11PlayerInterop.lpb_video_extract_frame_bgra32(
                    videoPath,
                    targetPtsUs,
                    targetFrameIndex,
                    (uint)boundedDim,
                    exactSeek ? 1 : 0,
                    ptr,
                    (uint)buffer.Length,
                    out width,
                    out height,
                    out selectedPts);
            }

            if (rc != NativeD3D11PlayerInterop.StatusOk && width > 0 && height > 0)
            {
                int needed = checked(width * height * 4);
                if (needed > buffer.Length && needed <= 64 * 1024 * 1024)
                {
                    ReturnFrameBuffer(buffer);
                    buffer = RentFrameBuffer(needed);
                    fixed (byte* ptr = buffer)
                    {
                        rc = NativeD3D11PlayerInterop.lpb_video_extract_frame_bgra32(
                            videoPath,
                            targetPtsUs,
                            targetFrameIndex,
                            (uint)boundedDim,
                            exactSeek ? 1 : 0,
                            ptr,
                            (uint)buffer.Length,
                            out width,
                            out height,
                            out selectedPts);
                    }
                }
            }

            if (rc != NativeD3D11PlayerInterop.StatusOk || width <= 0 || height <= 0 || ct.IsCancellationRequested)
                return null;

            WriteableBitmap wb = CreateWriteableBitmapFromBgra(buffer, width, height, width * 4);
            return new ExtractedBgraFrame(wb, width, height, selectedPts);
        }
        catch
        {
            return null;
        }
        finally
        {
            ReturnFrameBuffer(buffer);
        }
    }

    public static List<ExtractedBgraFrame> ExtractFrameBatchBgra32(
        string videoPath,
        long startPtsUs,
        long endPtsUs,
        int maxDimension,
        int maxFrames,
        CancellationToken ct = default)
    {
        var results = new List<ExtractedBgraFrame>();
        if (ct.IsCancellationRequested || string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath))
            return results;

        int boundedDim = Math.Clamp(maxDimension, 32, 1024);
        int boundedMax = Math.Clamp(maxFrames, 1, 256);

        NativeD3D11PlayerInterop.BgraFrameCallbackV1 callback = (ctx, emittedIndex, ptsUs, width, height, pixels, stride) =>
        {
            if (ct.IsCancellationRequested)
                return 1;
            if (pixels == null || width <= 0 || height <= 0 || stride < width * 4)
                return 0;

            try
            {
                WriteableBitmap wb = CreateWriteableBitmapFromBgraPointer(pixels, width, height, stride);
                results.Add(new ExtractedBgraFrame(wb, width, height, ptsUs));
                return 0;
            }
            catch
            {
                return 1;
            }
        };

        try
        {
            nint cbPtr = Marshal.GetFunctionPointerForDelegate(callback);
            _ = NativeD3D11PlayerInterop.lpb_video_extract_frame_batch_bgra32(
                videoPath,
                Math.Max(0L, startPtsUs),
                endPtsUs,
                (uint)boundedDim,
                (uint)boundedMax,
                cbPtr,
                nint.Zero,
                out _);
            GC.KeepAlive(callback);
        }
        catch
        {
        }

        if (ct.IsCancellationRequested)
        {
            foreach (var item in results)
                item.Bitmap.Dispose();
            results.Clear();
        }

        return results;
    }

    internal static WriteableBitmap CreateWriteableBitmapFromBgra(byte[] src, int width, int height, int srcStride)
    {
        fixed (byte* p = src)
        {
            return CreateWriteableBitmapFromBgraPointer(p, width, height, srcStride);
        }
    }

    internal static WriteableBitmap CreateWriteableBitmapFromBgraPointer(byte* src, int width, int height, int srcStride)
    {
        var wb = new WriteableBitmap(
            new PixelSize(width, height),
            new Vector(96, 96),
            PixelFormat.Bgra8888,
            AlphaFormat.Opaque);
        try
        {
            using ILockedFramebuffer fb = wb.Lock();
            int rowBytes = width * 4;
            byte* dstBase = (byte*)fb.Address;
            if (fb.RowBytes == srcStride && srcStride == rowBytes)
            {
                Buffer.MemoryCopy(src, dstBase, (long)fb.RowBytes * height, (long)rowBytes * height);
            }
            else
            {
                for (int y = 0; y < height; y++)
                {
                    Buffer.MemoryCopy(
                        src + (long)y * srcStride,
                        dstBase + (long)y * fb.RowBytes,
                        fb.RowBytes,
                        rowBytes);
                }
            }
            return wb;
        }
        catch
        {
            wb.Dispose();
            throw;
        }
    }
}
