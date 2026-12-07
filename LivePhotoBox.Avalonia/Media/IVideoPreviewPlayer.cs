using System;
using System.Threading;
using System.Threading.Tasks;

namespace LivePhotoBox.Avalonia.Media;

public enum VideoPlaybackState
{
    Closed = 0,
    Opening = 1,
    Ready = 2,
    Playing = 3,
    Paused = 4,
    Ended = 5,
    Error = 6
}

public sealed record VideoMediaOpenedEventArgs(
    string FilePath,
    TimeSpan Duration,
    int Width,
    int Height,
    int RotationDegrees,
    string VideoCodec,
    string PixelFormat);

/// <summary>
/// Backend-agnostic Live Photo video preview player contract.
/// </summary>
public interface IVideoPreviewPlayer : IDisposable
{
    VideoPlaybackState State { get; }
    TimeSpan Position { get; }
    TimeSpan Duration { get; }
    int VideoWidth { get; }
    int VideoHeight { get; }
    int RotationDegrees { get; }
    string VideoCodec { get; }
    string PixelFormat { get; }

    bool IsLooping { get; set; }
    bool IsMuted { get; set; }
    double Volume { get; set; } // 0.0 .. 1.0 (or up to 2.0 where backend allows)

    event EventHandler<TimeSpan>? PositionChanged;
    event EventHandler<VideoPlaybackState>? StateChanged;
    event EventHandler<VideoMediaOpenedEventArgs>? MediaOpened;
    event EventHandler<string>? PlaybackError;

    Task<bool> OpenAsync(string filePath, CancellationToken ct = default);
    void Play();
    void Pause();
    void Stop();
    Task SeekAsync(TimeSpan position, bool exact = true, CancellationToken ct = default);
    void StepFrame(int delta);
    void SetLoopRange(TimeSpan? start, TimeSpan? end);
}
