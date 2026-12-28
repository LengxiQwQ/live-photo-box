using System;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Extraction;
using LivePhotoBox.Media.Inspection;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Media.Workspace;
using LivePhotoBox.Services;
using LivePhotoBox.ViewModels;
using PhotoSauce.MagicScaler;
using PhotoSauce.MagicScaler.Transforms;
using PhotoSauce.NativeCodecs.Libheif;
using AvaloniaBitmap = Avalonia.Media.Imaging.Bitmap;
using AvaloniaPixelFormat = Avalonia.Platform.PixelFormat;
using MagicPixelFormats = PhotoSauce.MagicScaler.PixelFormats;

namespace LivePhotoBox.Media;

public sealed record DecodedBitmapResult(
    AvaloniaBitmap Bitmap,
    int PixelWidth,
    int PixelHeight,
    string Backend);

/// <summary>
/// Zero-reencode media thumbnail & preview decoder.
/// - Standard sRGB EXIF-Normal JPG/PNG/BMP/WebP: direct Skia Bitmap.DecodeToWidth in one pass.
/// - HEIC/HEIF/AVIF, rotated EXIF images, wide-gamut ICC/HDR photos: MagicScaler + Libheif
///   pipeline directly outputting sRGB BGRA32 pixels into Avalonia WriteableBitmap (zero JPEG re-encode,
///   zero temporary image files).
/// - Complex single-file composite HEIC fallback: SourceInspector + SourceExtractor primary image
///   fed into the same zero-reencode MagicScaler -> WriteableBitmap path.
/// - Videos (.mov/.mp4/...): LivePhotoBox.Native single-frame extraction (with rotation & HDR->SDR tone mapping).
/// </summary>
public static class MediaImageDecoder
{
    private static int _codecsConfigured;
    private static readonly object HeifDecodeLock = new();

    static MediaImageDecoder()
    {
        EnsureCodecsConfigured();
    }

    public static void EnsureCodecsConfigured()
    {
        if (Interlocked.Exchange(ref _codecsConfigured, 1) == 0)
        {
            CodecManager.Configure(codecs => codecs.UseLibheif());
        }
    }

    public static async Task<DecodedBitmapResult?> DecodeAsync(
        string filePath,
        int bucketPx,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        EnsureCodecsConfigured();

        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return null;

        if (MediaFileClassifier.IsVideoFile(filePath))
        {
            return await DecodeVideoFirstFrameAsync(filePath, bucketPx, ct).ConfigureAwait(false);
        }

        // Fast path for standard SDR images with Normal EXIF orientation and no wide-gamut ICC profile
        if (MediaFileClassifier.IsSkiaFastPathCandidate(filePath))
        {
            DecodedBitmapResult? skiaFast = TryDecodeWithSkiaFastPath(filePath, bucketPx, ct);
            if (skiaFast != null)
                return skiaFast;
        }

        ct.ThrowIfCancellationRequested();

        // Direct zero-reencode MagicScaler + Libheif -> BGRA32 WriteableBitmap.
        // Serialize Libheif native codec invocations to prevent concurrent libheif/libde265 heap corruption
        // when the same HEIC file is decoded simultaneously at different buckets (e.g., 1920px canvas + 256px slot).
        bool isHeif = MediaFileClassifier.IsHeifLikeFile(filePath);
        try
        {
            if (isHeif)
            {
                lock (HeifDecodeLock)
                {
                    return DecodeWithMagicScalerBgra32(filePath, bucketPx, ct, "MagicScaler-BGRA32");
                }
            }
            return DecodeWithMagicScalerBgra32(filePath, bucketPx, ct, "MagicScaler-BGRA32");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch when (isHeif)
        {
            // Fallback for composite single-file Live Photo HEIC containers where direct libheif open fails:
            // extract the inspector-verified primary image, then decode via zero-reencode MagicScaler -> BGRA32.
            return await DecodeInspectedPrimaryHeifAsync(filePath, bucketPx, ct).ConfigureAwait(false);
        }
        catch
        {
            // Final fallback to Skia if MagicScaler encountered an unusual codec variant
            return TryDecodeWithSkiaUnconditional(filePath, bucketPx, ct);
        }
    }

    private static DecodedBitmapResult? TryDecodeWithSkiaFastPath(string filePath, int bucketPx, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        try
        {
            ImageFileInfo info = ImageFileInfo.Load(filePath);
            if (info.Frames.Count == 0)
                return null;

            ImageFileInfo.FrameInfo frame = info.Frames[0];
            if (frame.Width <= 0 || frame.Height <= 0)
                return null;

            // Skia Bitmap.DecodeToWidth does not apply EXIF rotation or wide-gamut ICC -> sRGB tone mapping.
            // Delegate rotated images or wide-gamut JPEG ICC profiles to MagicScaler for exact color & orientation.
            if (frame.ExifOrientation != Orientation.Normal)
                return null;

            if (HasNonSrgbJpegIccProfile(filePath))
                return null;

            int targetWidth = ComputeTargetWidthForLongEdge(frame.Width, frame.Height, bucketPx);
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 32768);
            ct.ThrowIfCancellationRequested();

            AvaloniaBitmap bmp = targetWidth < frame.Width
                ? AvaloniaBitmap.DecodeToWidth(fs, targetWidth, BitmapInterpolationMode.MediumQuality)
                : new AvaloniaBitmap(fs);

            return new DecodedBitmapResult(bmp, bmp.PixelSize.Width, bmp.PixelSize.Height, "Skia-DecodeToWidth");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static DecodedBitmapResult? TryDecodeWithSkiaUnconditional(string filePath, int bucketPx, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            int targetWidth = bucketPx;
            try
            {
                var info = ImageFileInfo.Load(filePath);
                if (info.Frames.Count > 0 && info.Frames[0].Width > 0 && info.Frames[0].Height > 0)
                    targetWidth = ComputeTargetWidthForLongEdge(info.Frames[0].Width, info.Frames[0].Height, bucketPx);
            }
            catch { }

            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 32768);
            AvaloniaBitmap bmp = AvaloniaBitmap.DecodeToWidth(fs, targetWidth, BitmapInterpolationMode.MediumQuality);
            return new DecodedBitmapResult(bmp, bmp.PixelSize.Width, bmp.PixelSize.Height, "Skia-Fallback");
        }
        catch
        {
            return null;
        }
    }

    private static DecodedBitmapResult DecodeWithMagicScalerBgra32(
        string filePath,
        int bucketPx,
        CancellationToken ct,
        string backendName)
    {
        ct.ThrowIfCancellationRequested();

        bool? probedAlpha = null;
        int origMaxEdge = 0;

        try
        {
            ImageFileInfo info = ImageFileInfo.Load(filePath);
            if (info.Frames.Count > 0)
            {
                ImageFileInfo.FrameInfo frame = info.Frames[0];
                probedAlpha = frame.HasAlpha;
                origMaxEdge = Math.Max(frame.Width, frame.Height);
            }
        }
        catch
        {
            // Some HEIF files may not expose ImageFileInfo cleanly; proceed with settings directly.
        }

        var settings = new ProcessImageSettings
        {
            OrientationMode = OrientationMode.Normalize,
            ColorProfileMode = ColorProfileMode.ConvertToSrgb,
            HybridMode = HybridScaleMode.FavorSpeed,
            Sharpen = false
        };

        // Never upscale images smaller than the bucket
        if (origMaxEdge == 0 || origMaxEdge > bucketPx)
        {
            settings.Width = bucketPx;
            settings.Height = bucketPx;
            settings.ResizeMode = CropScaleMode.Max;
        }

        using ProcessingPipeline pipeline = MagicImageProcessor.BuildPipeline(filePath, settings);
        IPixelSource pixelSource = pipeline.PixelSource;

        int width = pixelSource.Width;
        int height = pixelSource.Height;
        if (width <= 0 || height <= 0)
            throw new InvalidDataException($"MagicScaler produced empty dimensions ({width}x{height}) for {filePath}.");

        ct.ThrowIfCancellationRequested();

        Guid srcFormat = pixelSource.Format;
        bool isBgra32 = srcFormat == MagicPixelFormats.Bgra32bpp;
        bool isBgr24 = srcFormat == MagicPixelFormats.Bgr24bpp;
        bool isGrey8 = srcFormat == MagicPixelFormats.Grey8bpp;
        if (!isBgra32 && !isBgr24 && !isGrey8)
        {
            throw new NotSupportedException($"Unsupported MagicScaler pixel format {srcFormat} for {filePath}.");
        }

        bool hasAlpha = probedAlpha ?? isBgra32;
        AlphaFormat alphaFormat = (isBgra32 && hasAlpha) ? AlphaFormat.Premul : AlphaFormat.Opaque;
        var writeable = new WriteableBitmap(
            new PixelSize(width, height),
            new global::Avalonia.Vector(96, 96),
            AvaloniaPixelFormat.Bgra8888,
            alphaFormat);

        try
        {
            using ILockedFramebuffer fb = writeable.Lock();
            unsafe
            {
                if (isBgra32)
                {
                    var dest = new Span<byte>((void*)fb.Address, checked(fb.RowBytes * height));
                    pixelSource.CopyPixels(new Rectangle(0, 0, width, height), fb.RowBytes, dest);
                    if (hasAlpha)
                    {
                        PremultiplyBgra32InPlace((byte*)fb.Address, width, height, fb.RowBytes);
                    }
                }
                else
                {
                    int srcBpp = isBgr24 ? 3 : 1;
                    int srcStride = checked(width * srcBpp);
                    byte[] rowBuf = System.Buffers.ArrayPool<byte>.Shared.Rent(srcStride);
                    try
                    {
                        byte* dstBase = (byte*)fb.Address;
                        for (int y = 0; y < height; y++)
                        {
                            pixelSource.CopyPixels(new Rectangle(0, y, width, 1), srcStride, rowBuf.AsSpan(0, srcStride));
                            byte* dstRow = dstBase + (y * fb.RowBytes);
                            if (isBgr24)
                            {
                                fixed (byte* srcPtr = rowBuf)
                                {
                                    byte* s = srcPtr;
                                    byte* d = dstRow;
                                    for (int x = 0; x < width; x++)
                                    {
                                        d[0] = s[0]; // B
                                        d[1] = s[1]; // G
                                        d[2] = s[2]; // R
                                        d[3] = 255;  // A
                                        s += 3;
                                        d += 4;
                                    }
                                }
                            }
                            else
                            {
                                // Grey8 -> BGRA32
                                for (int x = 0; x < width; x++)
                                {
                                    byte g = rowBuf[x];
                                    byte* d = dstRow + (x * 4);
                                    d[0] = g;
                                    d[1] = g;
                                    d[2] = g;
                                    d[3] = 255;
                                }
                            }
                        }
                    }
                    finally
                    {
                        System.Buffers.ArrayPool<byte>.Shared.Return(rowBuf);
                    }
                }
            }
        }
        catch
        {
            writeable.Dispose();
            throw;
        }

        return new DecodedBitmapResult(writeable, width, height, backendName);
    }

    /// <summary>
    /// Downsamples an already-decoded cached <see cref="AvaloniaBitmap"/> (including <see cref="WriteableBitmap"/>
    /// produced by MagicScaler/Libheif) into a smaller pyramid bucket in RAM using a zero-allocation
    /// 2D area-integrating box filter, avoiding redundant full-file HEIC/RAW codec passes.
    /// </summary>
    public static DecodedBitmapResult DownsampleCachedBitmap(
        AvaloniaBitmap source,
        int srcWidth,
        int srcHeight,
        string sourceBackend,
        int targetBucketPx)
    {
        int srcW = Math.Max(1, srcWidth);
        int srcH = Math.Max(1, srcHeight);
        int longEdge = Math.Max(srcW, srcH);
        int dstW = srcW;
        int dstH = srcH;
        if (longEdge > targetBucketPx)
        {
            double scale = (double)targetBucketPx / longEdge;
            dstW = Math.Max(1, (int)Math.Round(srcW * scale));
            dstH = Math.Max(1, (int)Math.Round(srcH * scale));
        }

        string mipBackend = $"{sourceBackend}+Mipmap";

        if (source is not WriteableBitmap srcWb)
        {
            AvaloniaBitmap scaled = source.CreateScaledBitmap(
                new PixelSize(dstW, dstH),
                BitmapInterpolationMode.MediumQuality);
            return new DecodedBitmapResult(scaled, scaled.PixelSize.Width, scaled.PixelSize.Height, mipBackend);
        }

        AlphaFormat alpha = srcWb.AlphaFormat ?? AlphaFormat.Opaque;
        var dstWb = new WriteableBitmap(
            new PixelSize(dstW, dstH),
            new global::Avalonia.Vector(96, 96),
            AvaloniaPixelFormat.Bgra8888,
            alpha);

        try
        {
            using ILockedFramebuffer srcFb = srcWb.Lock();
            using ILockedFramebuffer dstFb = dstWb.Lock();
            unsafe
            {
                byte* srcBase = (byte*)srcFb.Address;
                byte* dstBase = (byte*)dstFb.Address;
                int srcStride = srcFb.RowBytes;
                int dstStride = dstFb.RowBytes;

                if (dstW == srcW && dstH == srcH)
                {
                    int rowBytes = checked(dstW * 4);
                    for (int y = 0; y < dstH; y++)
                    {
                        Buffer.MemoryCopy(
                            srcBase + ((long)y * srcStride),
                            dstBase + ((long)y * dstStride),
                            dstStride,
                            rowBytes);
                    }
                }
                else
                {
                    Span<int> sxBounds = dstW <= 2048 ? stackalloc int[dstW * 2] : new int[dstW * 2];
                    for (int dx = 0; dx < dstW; dx++)
                    {
                        int sx0 = (int)((long)dx * srcW / dstW);
                        int sx1 = (int)(((long)(dx + 1) * srcW + dstW - 1) / dstW);
                        if (sx1 <= sx0) sx1 = sx0 + 1;
                        if (sx1 > srcW) sx1 = srcW;
                        sxBounds[dx * 2] = sx0;
                        sxBounds[dx * 2 + 1] = sx1;
                    }

                    fixed (int* pSx = sxBounds)
                    {
                        for (int dy = 0; dy < dstH; dy++)
                        {
                            int sy0 = (int)((long)dy * srcH / dstH);
                            int sy1 = (int)(((long)(dy + 1) * srcH + dstH - 1) / dstH);
                            if (sy1 <= sy0) sy1 = sy0 + 1;
                            if (sy1 > srcH) sy1 = srcH;
                            int ySpan = sy1 - sy0;

                            byte* dstRow = dstBase + ((long)dy * dstStride);
                            for (int dx = 0; dx < dstW; dx++)
                            {
                                int sx0 = pSx[dx * 2];
                                int sx1 = pSx[dx * 2 + 1];
                                uint count = (uint)(ySpan * (sx1 - sx0));
                                uint half = count >> 1;

                                uint bSum = 0, gSum = 0, rSum = 0, aSum = 0;
                                for (int sy = sy0; sy < sy1; sy++)
                                {
                                    byte* p = srcBase + ((long)sy * srcStride) + (sx0 * 4);
                                    byte* pEnd = srcBase + ((long)sy * srcStride) + (sx1 * 4);
                                    while (p < pEnd)
                                    {
                                        bSum += p[0];
                                        gSum += p[1];
                                        rSum += p[2];
                                        aSum += p[3];
                                        p += 4;
                                    }
                                }

                                byte* d = dstRow + (dx * 4);
                                d[0] = (byte)((bSum + half) / count);
                                d[1] = (byte)((gSum + half) / count);
                                d[2] = (byte)((rSum + half) / count);
                                d[3] = (byte)((aSum + half) / count);
                            }
                        }
                    }
                }
            }
        }
        catch
        {
            dstWb.Dispose();
            throw;
        }

        return new DecodedBitmapResult(dstWb, dstW, dstH, mipBackend);
    }

    /// <summary>
    /// Fast header-only image dimension probe (honors EXIF orientation and serializes Libheif safely).
    /// </summary>
    public static (uint Width, uint Height) TryProbeImageDimensions(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath) || MediaFileClassifier.IsVideoFile(filePath))
            return (0, 0);

        EnsureCodecsConfigured();
        try
        {
            ImageFileInfo info;
            if (MediaFileClassifier.IsHeifLikeFile(filePath))
            {
                lock (HeifDecodeLock)
                {
                    info = ImageFileInfo.Load(filePath);
                }
            }
            else
            {
                info = ImageFileInfo.Load(filePath);
            }

            if (info.Frames.Count > 0)
            {
                var f = info.Frames[0];
                if (f.Width > 0 && f.Height > 0)
                {
                    bool rotated = f.ExifOrientation is Orientation.Rotate90 or Orientation.Rotate270
                        or Orientation.Transverse or Orientation.Transpose;
                    return rotated ? ((uint)f.Height, (uint)f.Width) : ((uint)f.Width, (uint)f.Height);
                }
            }
        }
        catch
        {
            // Ignore probe errors on malformed headers.
        }
        return (0, 0);
    }

    private static async Task<DecodedBitmapResult?> DecodeInspectedPrimaryHeifAsync(
        string filePath,
        int bucketPx,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        using var inspected = await new SourceInspector()
            .InspectWithPlanAsync(filePath, null, ct)
            .ConfigureAwait(false);
        using var workspace = new MediaWorkspace();
        var extracted = await new SourceExtractor()
            .ExtractAsync(inspected.ExtractionPlan, filePath, null, workspace, ct)
            .ConfigureAwait(false);
        using var cleanup = extracted.CleanupPlan;

        lock (HeifDecodeLock)
        {
            return DecodeWithMagicScalerBgra32(extracted.PrimaryImage.Path, bucketPx, ct, "MagicScaler-InspectedHEIF");
        }
    }

    private static async Task<DecodedBitmapResult?> DecodeVideoFirstFrameAsync(
        string videoPath,
        int bucketPx,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        // Fast early-exit path (<100ms): pure-memory Libav single-frame decode with rotation & HDR->SDR tone mapping.
        ExtractedBgraFrame? fast = NativeVideoFrameExtractor.TryExtractFrameBgra32(
            videoPath,
            targetPtsUs: 0,
            targetFrameIndex: 0,
            maxDimension: Math.Clamp(bucketPx, 64, 2560),
            exactSeek: false,
            ct: ct);
        if (fast != null)
        {
            return new DecodedBitmapResult(fast.Bitmap, fast.Width, fast.Height, "NativeLibav-EarlyExitBGRA32");
        }

        var work = BatchWorkCoordinator.Instance.Work;
        using var lease = work.TryBegin("VideoThumbnailTemp");
        if (lease == null) return null;
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(ct, work.Token);
        ct = stopping.Token;

        string tempDir = Path.Combine(PreviewTempFiles.CurrentSession, "video-thumbs");
        Directory.CreateDirectory(tempDir);
        string tempFramePath = Path.Combine(tempDir, $"{Guid.NewGuid():N}.jpg");

        try
        {
            var attempt = await NativeMediaService.TryExtractVideoFrameAsync(
                videoPath,
                tempFramePath,
                ImageContainer.Jpeg,
                targetPtsUs: 0,
                targetFrameIndex: 0,
                metadataSourceImagePath: null,
                maxDimension: (uint)Math.Clamp(bucketPx, 64, 2560),
                quality: 84,
                token: ct).ConfigureAwait(false);

            if (!attempt.Succeeded || !File.Exists(tempFramePath))
                return null;

            ct.ThrowIfCancellationRequested();
            using var fs = new FileStream(tempFramePath, FileMode.Open, FileAccess.Read, FileShare.Read, 32768);
            var bmp = new AvaloniaBitmap(fs);
            return new DecodedBitmapResult(bmp, bmp.PixelSize.Width, bmp.PixelSize.Height, "NativeLibav-VideoFrame");
        }
        finally
        {
            try
            {
                if (File.Exists(tempFramePath))
                    File.Delete(tempFramePath);
            }
            catch
            {
                // Best-effort temp cleanup.
            }
        }
    }

    private static int ComputeTargetWidthForLongEdge(int width, int height, int maxEdgePx)
    {
        int longEdge = Math.Max(width, height);
        if (longEdge <= maxEdgePx)
            return width;

        double scale = (double)maxEdgePx / longEdge;
        return Math.Max(1, (int)Math.Round(width * scale));
    }

    /// <summary>
    /// Header-only JPEG marker walk (skipping large APP1 EXIF/XMP segments via Seek) up to SOS
    /// to detect wide-gamut ICC_PROFILE segments while keeping standard sRGB JPEGs on the Skia fast path.
    /// </summary>
    private static bool HasNonSrgbJpegIccProfile(string filePath)
    {
        string ext = Path.GetExtension(filePath);
        if (!ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) &&
            !ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096);
            Span<byte> hdr = stackalloc byte[4];
            Span<byte> icc = stackalloc byte[1024];
            if (fs.Read(hdr[..2]) < 2 || hdr[0] != 0xFF || hdr[1] != 0xD8)
                return false;

            const int maxMarkers = 64;
            for (int i = 0; i < maxMarkers && fs.Position < fs.Length; i++)
            {
                int b = fs.ReadByte();
                if (b < 0 || b != 0xFF) break;
                while (b == 0xFF)
                    b = fs.ReadByte();
                if (b < 0) break;

                byte marker = (byte)b;
                if (marker == 0xDA || marker == 0xD9) // SOS or EOI
                    break;
                if (marker is >= 0xD0 and <= 0xD7 or 0x01) // Standalone markers
                    continue;

                if (fs.Read(hdr[..2]) < 2)
                    break;
                int segLen = (hdr[0] << 8) | hdr[1];
                if (segLen < 2)
                    break;
                int payloadLen = segLen - 2;

                if (marker == 0xE2 && payloadLen >= 14)
                {
                    int inspectLen = Math.Min(payloadLen, icc.Length);
                    int read = fs.Read(icc[..inspectLen]);
                    if (read >= 14 &&
                        icc[0] == (byte)'I' && icc[1] == (byte)'C' && icc[2] == (byte)'C' && icc[3] == (byte)'_' &&
                        icc[4] == (byte)'P' && icc[5] == (byte)'R' && icc[6] == (byte)'O' && icc[7] == (byte)'F')
                    {
                        // Inspect ICC description/profile bytes for standard sRGB marker; route Display P3 / wide-gamut to MagicScaler.
                        string ascii = System.Text.Encoding.ASCII.GetString(icc[14..read]);
                        if (!ascii.Contains("sRGB", StringComparison.OrdinalIgnoreCase) ||
                            ascii.Contains("P3", StringComparison.OrdinalIgnoreCase) ||
                            ascii.Contains("Display", StringComparison.OrdinalIgnoreCase) ||
                            ascii.Contains("2020", StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }
                    }

                    int remaining = payloadLen - read;
                    if (remaining > 0)
                        fs.Seek(remaining, SeekOrigin.Current);
                }
                else
                {
                    fs.Seek(payloadLen, SeekOrigin.Current);
                }
            }
        }
        catch
        {
            // Ignore sniff error and allow default path.
        }

        return false;
    }

    private static unsafe void PremultiplyBgra32InPlace(byte* data, int width, int height, int rowBytes)
    {
        for (int y = 0; y < height; y++)
        {
            byte* row = data + (y * rowBytes);
            for (int x = 0; x < width; x++)
            {
                byte* px = row + (x * 4);
                byte a = px[3];
                if (a == 255) continue;
                if (a == 0)
                {
                    px[0] = 0;
                    px[1] = 0;
                    px[2] = 0;
                    continue;
                }

                px[0] = (byte)((px[0] * a + 127) / 255);
                px[1] = (byte)((px[1] * a + 127) / 255);
                px[2] = (byte)((px[2] * a + 127) / 255);
            }
        }
    }
}
