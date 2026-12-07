using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace LivePhotoBox.Avalonia.Media;

public sealed record SharedD3D11SurfaceSnapshot(
    nint SharedHandle,
    bool IsNtHandle,
    int SlotIndex,
    int Width,
    int Height,
    bool UsedGpuBlit,
    ulong SurfaceGeneration,
    ulong FrameSerial,
    long PtsUs);

/// <summary>
/// Pure Direct3D 11 + LivePhotoBox.Video.Libav (D3D11VA hardware decode + CPU fallback + WASAPI audio)
/// implementation of IVideoPreviewPlayer. Zero OpenGL and zero third-party player DLLs.
/// </summary>
public sealed class NativeD3D11VideoPlayer : IVideoPreviewPlayer
{
    private readonly object _sync = new();
    private readonly NativeD3D11PlayerInterop.FrameCallbackV1 _frameCallbackDelegate;
    private readonly Timer? _statePollTimer;
    private nint _handle;
    private volatile bool _disposed;
    private long _openGeneration;
    // 零节流：每呈现一帧画面立即把该帧精确 ptsUs 报给 UI，做到画面与指针 1:1 锁死同步

    private TimeSpan? _loopStart;
    private TimeSpan? _loopEnd;
    private bool _isLooping = true;
    private bool _isMuted;
    private double _volume = 1.0;

    public NativeD3D11VideoPlayer(
        ulong adapterLuid = 0,
        bool headless = false,
        bool preferNtHandle = true,
        bool preferKeyedMutex = true)
    {
        AdapterLuid = adapterLuid;

        int rc = NativeD3D11PlayerInterop.lpb_video_player_create(
            adapterLuid,
            headless ? 1 : 0,
            preferNtHandle ? 1 : 0,
            preferKeyedMutex ? 1 : 0,
            out _handle);

        if (rc != NativeD3D11PlayerInterop.StatusOk || _handle == nint.Zero)
            throw new InvalidOperationException($"lpb_video_player_create failed with code {rc}.");

        _frameCallbackDelegate = OnNativeFrameReady;
        nint cbPtr = Marshal.GetFunctionPointerForDelegate(_frameCallbackDelegate);
        NativeD3D11PlayerInterop.lpb_video_player_set_frame_callback(_handle, cbPtr, nint.Zero);

        if (!headless)
        {
            _statePollTimer = new Timer(_ => PollState(), null, Timeout.Infinite, Timeout.Infinite);
        }
    }

    public ulong AdapterLuid { get; }
    public bool UsedHardwareDecode { get; private set; }
    public bool UsedGpuBlit { get; private set; }
    public bool IsHdr { get; private set; }
    public bool HasAudio { get; private set; }

    public VideoPlaybackState State { get; private set; } = VideoPlaybackState.Closed;
    public TimeSpan Position { get; private set; }
    public TimeSpan Duration { get; private set; }
    public int VideoWidth { get; private set; }
    public int VideoHeight { get; private set; }
    public int RotationDegrees { get; private set; }
    public string VideoCodec { get; private set; } = string.Empty;
    public string PixelFormat { get; private set; } = string.Empty;

    public bool IsLooping
    {
        get => _isLooping;
        set
        {
            _isLooping = value;
            ApplyLoop();
        }
    }

    public bool IsMuted
    {
        get => _isMuted;
        set
        {
            _isMuted = value;
            ApplyAudio();
        }
    }

    public double Volume
    {
        get => _volume;
        set
        {
            _volume = Math.Clamp(value, 0.0, 2.0);
            ApplyAudio();
        }
    }

    public event EventHandler<TimeSpan>? PositionChanged;
    public event EventHandler<VideoPlaybackState>? StateChanged;
    public event EventHandler<VideoMediaOpenedEventArgs>? MediaOpened;
    public event EventHandler<string>? PlaybackError;
    public event EventHandler? FrameReady;

    public Task<bool> OpenAsync(string filePath, CancellationToken ct = default) =>
        OpenAsync(filePath, autoPlay: true, ct);

    public async Task<bool> OpenAsync(string filePath, bool autoPlay, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(filePath)) return false;

        long gen = Interlocked.Increment(ref _openGeneration);
        SetState(VideoPlaybackState.Opening);

        var (ok, info) = await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            lock (_sync)
            {
                if (_disposed || _handle == nint.Zero)
                    return (false, default(NativeD3D11PlayerInterop.MediaInfoV1));

                var mediaInfo = new NativeD3D11PlayerInterop.MediaInfoV1
                {
                    StructSize = (uint)Marshal.SizeOf<NativeD3D11PlayerInterop.MediaInfoV1>()
                };
                int rc = NativeD3D11PlayerInterop.lpb_video_player_open(_handle, filePath, ref mediaInfo);
                return (rc == NativeD3D11PlayerInterop.StatusOk, mediaInfo);
            }
        }, ct).ConfigureAwait(false);

        if (_disposed || ct.IsCancellationRequested || gen != Volatile.Read(ref _openGeneration))
            return false;

        if (!ok)
        {
            SetState(VideoPlaybackState.Error);
            PlaybackError?.Invoke(this, $"Failed to open video: {filePath}");
            return false;
        }

        ApplyInfo(info);
        ApplyLoop();
        ApplyAudio();

        SetState(VideoPlaybackState.Ready);
        MediaOpened?.Invoke(this, new VideoMediaOpenedEventArgs(
            filePath, Duration, VideoWidth, VideoHeight, RotationDegrees, VideoCodec, PixelFormat));

        if (autoPlay)
        {
            Play();
        }
        else
        {
            Pause();
            FrameReady?.Invoke(this, EventArgs.Empty);
        }
        return true;
    }

    public void Play()
    {
        if (_disposed || _handle == nint.Zero) return;
        NativeD3D11PlayerInterop.lpb_video_player_play(_handle);
        SetState(VideoPlaybackState.Playing);
        UpdatePollTimer(true);
    }

    public void Pause()
    {
        if (_disposed || _handle == nint.Zero) return;
        NativeD3D11PlayerInterop.lpb_video_player_pause(_handle);
        SetState(VideoPlaybackState.Paused);
        UpdatePollTimer(false);
    }

    public void Stop()
    {
        if (_disposed || _handle == nint.Zero) return;
        NativeD3D11PlayerInterop.lpb_video_player_stop(_handle);
        Position = TimeSpan.Zero;
        PositionChanged?.Invoke(this, TimeSpan.Zero);
        SetState(VideoPlaybackState.Closed);
        UpdatePollTimer(false);
    }

    public Task SeekAsync(TimeSpan position, bool exact = true, CancellationToken ct = default)
    {
        if (_disposed || _handle == nint.Zero) return Task.CompletedTask;
        long targetUs = Math.Max(0L, (long)(position.TotalMilliseconds * 1000.0));
        return Task.Run(() =>
        {
            if (_disposed || _handle == nint.Zero || ct.IsCancellationRequested) return;
            lock (_sync)
            {
                if (_disposed || _handle == nint.Zero) return;
                NativeD3D11PlayerInterop.lpb_video_player_seek(_handle, targetUs, exact ? 1 : 0);
            }
            Position = position;
            PositionChanged?.Invoke(this, position);
            FrameReady?.Invoke(this, EventArgs.Empty);
        }, ct);
    }

    /// <summary>
    /// Non-blocking, zero-allocation coalesced scrub request.
    /// Atomically updates the latest target timestamp on the native D3D11VA + GOP Ring Cache worker.
    /// </summary>
    public void ScrubTo(TimeSpan position, bool preferFastKeyframe = false)
    {
        if (_disposed || _handle == nint.Zero) return;
        long targetUs = Math.Max(0L, position.Ticks / 10L);
        int rc = NativeD3D11PlayerInterop.lpb_video_player_scrub_to(_handle, targetUs, preferFastKeyframe ? 1 : 0);
        if (rc == NativeD3D11PlayerInterop.StatusOk)
        {
            Position = position;
            SetState(VideoPlaybackState.Paused);
        }
    }

    public void StepFrame(int delta)
    {
        if (_disposed || _handle == nint.Zero || delta == 0) return;
        lock (_sync)
        {
            if (_disposed || _handle == nint.Zero) return;
            NativeD3D11PlayerInterop.lpb_video_player_step_frame(_handle, delta);
        }
        SetState(VideoPlaybackState.Paused);
        PollState();
        FrameReady?.Invoke(this, EventArgs.Empty);
    }

    public void SetLoopRange(TimeSpan? start, TimeSpan? end)
    {
        _loopStart = start;
        _loopEnd = end;
        ApplyLoop();
    }

    public SharedD3D11SurfaceSnapshot? GetSharedSurface()
    {
        if (_disposed || _handle == nint.Zero) return null;

        var surface = new NativeD3D11PlayerInterop.SurfaceV1
        {
            StructSize = (uint)Marshal.SizeOf<NativeD3D11PlayerInterop.SurfaceV1>()
        };
        int rc = NativeD3D11PlayerInterop.lpb_video_player_get_shared_surface(_handle, ref surface);
        if (rc != NativeD3D11PlayerInterop.StatusOk || surface.SharedHandle == 0 || surface.Width <= 0 || surface.Height <= 0)
            return null;

        return new SharedD3D11SurfaceSnapshot(
            (nint)surface.SharedHandle,
            surface.IsNtHandle != 0,
            surface.SlotIndex,
            surface.Width,
            surface.Height,
            UsedGpuBlit = surface.UsedGpuBlit != 0,
            surface.SurfaceGeneration,
            surface.FrameSerial,
            surface.PtsUs);
    }

    public (bool Ok, int NonBlackPixels) VerifyCrossDeviceConsumerRead()
    {
        if (_disposed || _handle == nint.Zero) return (false, 0);
        int rc = NativeD3D11PlayerInterop.lpb_video_player_verify_consumer_read(_handle, out int nonBlack);
        return (rc == NativeD3D11PlayerInterop.StatusOk, nonBlack);
    }

    public (int QueuedMs, ulong SubmittedFrames, ulong DroppedFrames, ulong Underruns) GetAudioStats()
    {
        if (_disposed || _handle == nint.Zero) return (0, 0, 0, 0);
        int rc = NativeD3D11PlayerInterop.lpb_video_player_get_audio_stats(
            _handle,
            out int queuedMs,
            out ulong submittedFrames,
            out ulong droppedFrames,
            out ulong underruns);
        return rc == NativeD3D11PlayerInterop.StatusOk
            ? (queuedMs, submittedFrames, droppedFrames, underruns)
            : (0, 0, 0, 0);
    }

    private unsafe void ApplyInfo(NativeD3D11PlayerInterop.MediaInfoV1 info)
    {
        VideoWidth = info.Width;
        VideoHeight = info.Height;
        RotationDegrees = info.RotationDegrees;
        HasAudio = info.HasAudio != 0;
        UsedHardwareDecode = info.UsedHwDecode != 0;
        IsHdr = info.IsHdr != 0;
        Duration = TimeSpan.FromTicks(Math.Max(0L, info.DurationUs) * 10L);
        VideoCodec = NativeD3D11PlayerInterop.ReadFixedUtf8(info.CodecName, 64);
        PixelFormat = NativeD3D11PlayerInterop.ReadFixedUtf8(info.PixelFormat, 32);
    }

    private void ApplyLoop()
    {
        if (_disposed || _handle == nint.Zero) return;
        long startUs = _loopStart.HasValue ? Math.Max(0L, _loopStart.Value.Ticks / 10L) : -1L;
        long endUs = _loopEnd.HasValue ? Math.Max(0L, _loopEnd.Value.Ticks / 10L) : -1L;
        NativeD3D11PlayerInterop.lpb_video_player_set_loop(_handle, _isLooping ? 1 : 0, startUs, endUs);
    }

    private void ApplyAudio()
    {
        if (_disposed || _handle == nint.Zero) return;
        NativeD3D11PlayerInterop.lpb_video_player_set_audio(_handle, _isMuted ? 1 : 0, (float)_volume);
    }

    private void OnNativeFrameReady(nint ctx, ulong surfaceGen, ulong frameSerial, long ptsUs, int width, int height)
    {
        if (_disposed) return;
        var pos = TimeSpan.FromTicks(Math.Max(0L, ptsUs) * 10L);
        NotifyPositionIfDue(pos, force: true);
        FrameReady?.Invoke(this, EventArgs.Empty);
    }

    private void PollState()
    {
        if (_disposed || _handle == nint.Zero) return;
        int rc = NativeD3D11PlayerInterop.lpb_video_player_get_state(_handle, out int st, out long posUs, out _);
        if (rc != NativeD3D11PlayerInterop.StatusOk) return;

        var mapped = st switch
        {
            NativeD3D11PlayerInterop.StateOpening => VideoPlaybackState.Opening,
            NativeD3D11PlayerInterop.StateReady => VideoPlaybackState.Ready,
            NativeD3D11PlayerInterop.StatePlaying => VideoPlaybackState.Playing,
            NativeD3D11PlayerInterop.StatePaused => VideoPlaybackState.Paused,
            NativeD3D11PlayerInterop.StateEnded => VideoPlaybackState.Ended,
            NativeD3D11PlayerInterop.StateError => VideoPlaybackState.Error,
            _ => VideoPlaybackState.Closed
        };

        // 先推送最新真实帧位置，再触发 StateChanged（避免收到 Ended 时位置落后）
        var pos = TimeSpan.FromTicks(Math.Max(0L, posUs) * 10L);
        if (pos != Position || mapped == VideoPlaybackState.Ended)
        {
            NotifyPositionIfDue(pos, force: true);
        }

        SetState(mapped);
    }

    private void NotifyPositionIfDue(TimeSpan pos, bool force)
    {
        _ = force;
        Position = pos;
        PositionChanged?.Invoke(this, pos);
    }

    private void SetState(VideoPlaybackState state)
    {
        if (State == state) return;
        State = state;
        UpdatePollTimer(state == VideoPlaybackState.Playing);
        StateChanged?.Invoke(this, state);
    }

    private void UpdatePollTimer(bool active)
    {
        if (_disposed || _statePollTimer == null) return;
        try
        {
            _statePollTimer.Change(active ? 16 : Timeout.Infinite, active ? 16 : Timeout.Infinite);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            _statePollTimer?.Change(Timeout.Infinite, Timeout.Infinite);
        }
        catch (ObjectDisposedException)
        {
        }
        _statePollTimer?.Dispose();

        nint h = Interlocked.Exchange(ref _handle, nint.Zero);
        if (h != nint.Zero)
        {
            NativeD3D11PlayerInterop.lpb_video_player_set_frame_callback(h, nint.Zero, nint.Zero);
            NativeD3D11PlayerInterop.lpb_video_player_destroy(h);
        }
    }
}
