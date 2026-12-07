using System.IO;
using LivePhotoBox.Avalonia.Media;

namespace LivePhotoBox.Avalonia.Models;

/// <summary>
/// Media item descriptor for LightboxPreview and LiveMediaPreview.
/// Supports static images, pure videos, paired dual-file Live Photos (ImagePath + VideoPath),
/// and embedded single-file Live Photos (AppendedVideoLength > 0).
/// </summary>
public sealed class LightboxItem
{
    private bool _liveDetected;

    public required string ImagePath { get; init; }
    public string? VideoPath { get; init; }
    public long AppendedVideoLength { get; set; }
    public string? DisplayLabel { get; init; }

    public string FileName => DisplayLabel ?? Path.GetFileName(ImagePath);
    public bool IsPureVideo => MediaFileClassifier.IsVideoFile(ImagePath);

    public bool IsLivePhoto
    {
        get => !IsPureVideo && (_liveDetected || !string.IsNullOrWhiteSpace(VideoPath) || AppendedVideoLength > 0);
        set => _liveDetected = value;
    }

    public bool HasPlayableVideo => IsPureVideo || IsLivePhoto;
}
