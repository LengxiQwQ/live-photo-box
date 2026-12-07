using System;
using System.IO;

namespace LivePhotoBox.Avalonia.Media;

/// <summary>
/// Standard resolution buckets for thumbnails and previews.
/// Prevents loading 48MP full-resolution originals into list items or unscaled preview surfaces.
/// </summary>
public static class ThumbnailBuckets
{
    public const int StripThumb = 128;
    public const int ListThumb = 256;
    public const int GridThumb = 384;
    public const int PreviewMedium = 1280;
    public const int PreviewLarge = 1920;
    public const int PreviewUltra = 2560;

    /// <summary>
    /// Quantizes an arbitrary viewport target pixel edge into a discrete cache bucket
    /// so window resize does not thrash the cache with hundreds of distinct keys.
    /// </summary>
    public static int QuantizeViewport(double desiredEdgePx)
    {
        if (desiredEdgePx <= StripThumb) return StripThumb;
        if (desiredEdgePx <= ListThumb) return ListThumb;
        if (desiredEdgePx <= GridThumb) return GridThumb;
        if (desiredEdgePx <= PreviewMedium) return PreviewMedium;
        if (desiredEdgePx <= PreviewLarge) return PreviewLarge;
        return PreviewUltra;
    }
}

/// <summary>
/// Composite cache key: (NormalizedPath, LastWriteTimeUtcTicks, FileSize, BucketPx).
/// Automatically invalidates stale thumbnails whenever a file is edited or replaced on disk.
/// </summary>
public readonly struct ThumbnailCacheKey : IEquatable<ThumbnailCacheKey>
{
    public string NormalizedPath { get; }
    public long LastWriteTimeUtcTicks { get; }
    public long FileSize { get; }
    public int BucketPx { get; }

    public ThumbnailCacheKey(string normalizedPath, long lastWriteTimeUtcTicks, long fileSize, int bucketPx)
    {
        NormalizedPath = normalizedPath;
        LastWriteTimeUtcTicks = lastWriteTimeUtcTicks;
        FileSize = fileSize;
        BucketPx = bucketPx;
    }

    public static bool TryCreate(string filePath, int bucketPx, out ThumbnailCacheKey key)
    {
        key = default;
        if (string.IsNullOrWhiteSpace(filePath) || bucketPx <= 0)
            return false;

        try
        {
            string normalized = NormalizePath(filePath);
            var info = new FileInfo(normalized);
            if (!info.Exists)
                return false;

            key = new ThumbnailCacheKey(normalized, info.LastWriteTimeUtc.Ticks, info.Length, bucketPx);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static string NormalizePath(string path)
    {
        try
        {
            return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return path.Trim();
        }
    }

    public bool Equals(ThumbnailCacheKey other) =>
        BucketPx == other.BucketPx &&
        FileSize == other.FileSize &&
        LastWriteTimeUtcTicks == other.LastWriteTimeUtcTicks &&
        StringComparer.OrdinalIgnoreCase.Equals(NormalizedPath, other.NormalizedPath);

    public override bool Equals(object? obj) => obj is ThumbnailCacheKey other && Equals(other);

    public override int GetHashCode()
    {
        var hc = new HashCode();
        hc.Add(NormalizedPath, StringComparer.OrdinalIgnoreCase);
        hc.Add(LastWriteTimeUtcTicks);
        hc.Add(FileSize);
        hc.Add(BucketPx);
        return hc.ToHashCode();
    }

    public static bool operator ==(ThumbnailCacheKey left, ThumbnailCacheKey right) => left.Equals(right);
    public static bool operator !=(ThumbnailCacheKey left, ThumbnailCacheKey right) => !left.Equals(right);

    public override string ToString() => $"{Path.GetFileName(NormalizedPath)}@{BucketPx}px";
}

/// <summary>
/// Media file kind classification helpers shared across thumbnail decoding and preview controls.
/// </summary>
public static class MediaFileClassifier
{
    public static bool IsVideoFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        return Path.GetExtension(path).ToLowerInvariant() is
            ".mov" or ".mp4" or ".m4v" or ".mkv" or ".avi" or ".webm" or ".wmv" or ".3gp";
    }

    public static bool IsHeifLikeFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        return Path.GetExtension(path).ToLowerInvariant() is ".heic" or ".heif" or ".hif" or ".avif";
    }

    public static bool IsSkiaFastPathCandidate(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        return Path.GetExtension(path).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".bmp" or ".webp";
    }

    public static bool IsSupportedImageFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        return Path.GetExtension(path).ToLowerInvariant() is
            ".jpg" or ".jpeg" or ".png" or ".bmp" or ".webp" or ".gif" or ".tif" or ".tiff"
            or ".heic" or ".heif" or ".hif" or ".avif";
    }

    public static bool IsSupportedMediaFile(string? path) =>
        IsSupportedImageFile(path) || IsVideoFile(path);
}
