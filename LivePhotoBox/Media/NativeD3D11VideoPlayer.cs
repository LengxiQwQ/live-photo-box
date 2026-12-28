using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace LivePhotoBox.Media;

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
    private readonly Timer? _statePollTimer;
    private readonly PlayerHandle _handle;
    [ThreadStatic] private static NativeD3D11VideoPlayer? s_callbackOwner;

    // Pin just the native lifetime: a lengthy seek must not serialize render and scrub calls.
    private sealed class PlayerHandle : SafeHandle
    {
        private readonly NativeD3D11PlayerInterop.FrameCallbackV1 _callback;
        internal PlayerHandle(nint value, NativeD3D11PlayerInterop.FrameCallbackV1 callback) : base(0, true)
        {
            SetHandle(value);
            _callback = callback;
            NativeD3D11PlayerInterop.lpb_video_player_set_frame_callback(value, Marshal.GetFunctionPointerForDelegate(callback), 0);
        }
        public override bool IsInvalid => handle == 0;
        protected override bool ReleaseHandle()
        {
            nint value = handle;
            // Always destroy off the caller thread (especially UI thread) so joining worker/WASAPI threads
            // never stalls hover-out, scroll recycling, or lightbox close.
            _ = Task.Run(() => Destroy(value));
            return true;
        }
        private void Destroy(nint value)
        {
            NativeD3D11PlayerInterop.lpb_video_player_set_frame_callback(value, 0, 0);
            NativeD3D11PlayerInterop.lpb_video_player_destroy(value);
            GC.KeepAlive(_callback);
        }
    }

    private readonly struct PlayerCall : IDisposable
    {
        private readonly PlayerHandle? _owner;
        public nint Handle => _owner?.DangerousGetHandle() ?? 0;
        public PlayerCall(PlayerHandle owner)
        {
            bool added = false;
            try { owner.DangerousAddRef(ref added); }
            catch (ObjectDisposedException) { }
            _owner = added ? owner : null;
        }
        public void Dispose() => _owner?.DangerousRelease();
    }

    private PlayerCall Borrow() => _disposed ? default : new PlayerCall(_handle);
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
            out nint handle);

        if (rc != NativeD3D11PlayerInterop.StatusOk || handle == nint.Zero)
            throw new InvalidOperationException($"lpb_video_player_create failed with code {rc}.");

        _handle = new PlayerHandle(handle, OnNativeFrameReady);

        if (!headless)
        {
            _statePollTimer = new Timer(_ => PollState(), null, Timeout.Infinite, Timeout.Infinite);
        }
    }

    private volatile bool _usedHardwareDecode;
    private volatile bool _usedGpuBlit;
    private volatile bool _isHdr;
    private volatile bool _hasAudio;
    private int _state = (int)VideoPlaybackState.Closed;
    private long _positionTicks;
    private long _durationTicks;

    public ulong AdapterLuid { get; }
    public bool UsedHardwareDecode { get => _usedHardwareDecode; private set => _usedHardwareDecode = value; }
    public bool UsedGpuBlit { get => _usedGpuBlit; private set => _usedGpuBlit = value; }
    public bool IsHdr { get => _isHdr; private set => _isHdr = value; }
    public bool HasAudio { get => _hasAudio; private set => _hasAudio = value; }

    public VideoPlaybackState State
    {
        get => (VideoPlaybackState)Volatile.Read(ref _state);
        private set => Volatile.Write(ref _state, (int)value);
    }
    public TimeSpan Position
    {
        get => TimeSpan.FromTicks(Interlocked.Read(ref _positionTicks));
        private set => Interlocked.Exchange(ref _positionTicks, value.Ticks);
    }
    public TimeSpan Duration
    {
        get => TimeSpan.FromTicks(Interlocked.Read(ref _durationTicks));
        private set => Interlocked.Exchange(ref _durationTicks, value.Ticks);
    }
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
                if (_disposed || ct.IsCancellationRequested || gen != Volatile.Read(ref _openGeneration))
                    return (false, default(NativeD3D11PlayerInterop.MediaInfoV1));

                using var call = Borrow();
                if (call.Handle == 0) return (false, default(NativeD3D11PlayerInterop.MediaInfoV1));

                var mediaInfo = new NativeD3D11PlayerInterop.MediaInfoV1
                {
                    StructSize = (uint)Marshal.SizeOf<NativeD3D11PlayerInterop.MediaInfoV1>()
                };
                int rc = NativeD3D11PlayerInterop.lpb_video_player_open(call.Handle, filePath, ref mediaInfo);
                if (rc == NativeD3D11PlayerInterop.StatusOk &&
                    (_disposed || ct.IsCancellationRequested || gen != Volatile.Read(ref _openGeneration)))
                {
                    NativeD3D11PlayerInterop.lpb_video_player_stop(call.Handle);
                    return (false, default(NativeD3D11PlayerInterop.MediaInfoV1));
                }
                return (rc == NativeD3D11PlayerInterop.StatusOk, mediaInfo);
            }
        }, ct).ConfigureAwait(false);

        if (_disposed || ct.IsCancellationRequested || gen != Volatile.Read(ref _openGeneration))
        {
            if (ok && !_disposed && gen == Volatile.Read(ref _openGeneration))
                Stop();
            return false;
        }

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
        using var call = Borrow();
        if (call.Handle == 0) return;
        NativeD3D11PlayerInterop.lpb_video_player_play(call.Handle);
        SetState(VideoPlaybackState.Playing);
        UpdatePollTimer(true);
    }

    public void Pause()
    {
        using var call = Borrow();
        if (call.Handle == 0) return;
        NativeD3D11PlayerInterop.lpb_video_player_pause(call.Handle);
        SetState(VideoPlaybackState.Paused);
        UpdatePollTimer(false);
    }

    public void Stop()
    {
        if (_disposed) return;
        long stopGen = Interlocked.Increment(ref _openGeneration);
        Position = TimeSpan.Zero;
        PositionChanged?.Invoke(this, TimeSpan.Zero);
        SetState(VideoPlaybackState.Closed);
        UpdatePollTimer(false);

        // Stop native media asynchronously off the UI thread, serialized under _sync and guarded by stopGen
        // so a subsequent OpenAsync() on a reused player can never be stopped by an earlier Stop().
        _ = Task.Run(() =>
        {
            lock (_sync)
            {
                if (stopGen != Volatile.Read(ref _openGeneration))
                    return;
                using var call = Borrow();
                if (call.Handle == 0) return;
                NativeD3D11PlayerInterop.lpb_video_player_stop(call.Handle);
            }
        });
    }

    public Task SeekAsync(TimeSpan position, bool exact = true, CancellationToken ct = default)
    {
        if (_disposed) return Task.CompletedTask;
        long targetUs = Math.Max(0L, position.Ticks / 10L);
        return Task.Run(() =>
        {
            int rc;
            lock (_sync)
            {
                using var call = Borrow();
                if (call.Handle == 0 || ct.IsCancellationRequested) return;
                rc = NativeD3D11PlayerInterop.lpb_video_player_seek(call.Handle, targetUs, exact ? 1 : 0);
            }
            if (_disposed || ct.IsCancellationRequested) return;
            if (rc != NativeD3D11PlayerInterop.StatusOk)
            {
                PlaybackError?.Invoke(this, $"Video seek failed ({rc}).");
                return;
            }
            PollState(); // Use the presented frame, not the requested timestamp.
            FrameReady?.Invoke(this, EventArgs.Empty);
        }, ct);
    }

    /// <summary>
    /// Non-blocking, zero-allocation coalesced scrub request.
    /// Atomically updates the latest target timestamp on the native D3D11VA + GOP Ring Cache worker.
    /// </summary>
    public void ScrubTo(TimeSpan position, bool preferFastKeyframe = false)
    {
        using var call = Borrow();
        if (call.Handle == 0) return;
        long targetUs = Math.Max(0L, position.Ticks / 10L);
        int rc = NativeD3D11PlayerInterop.lpb_video_player_scrub_to(call.Handle, targetUs, preferFastKeyframe ? 1 : 0);
        if (rc == NativeD3D11PlayerInterop.StatusOk)
        {
            Position = position;
            SetState(VideoPlaybackState.Paused);
        }
    }

    public void StepFrame(int delta)
    {
        if (delta == 0) return;
        int rc;
        lock (_sync)
        {
            using var call = Borrow();
            if (call.Handle == 0) return;
            rc = NativeD3D11PlayerInterop.lpb_video_player_step_frame(call.Handle, delta);
        }
        if (_disposed) return;
        if (rc != NativeD3D11PlayerInterop.StatusOk)
        {
            PlaybackError?.Invoke(this, $"Video frame step failed ({rc}).");
            return;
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
        using var call = Borrow();
        if (call.Handle == 0) return null;

        var surface = new NativeD3D11PlayerInterop.SurfaceV1
        {
            StructSize = (uint)Marshal.SizeOf<NativeD3D11PlayerInterop.SurfaceV1>()
        };
        int rc = NativeD3D11PlayerInterop.lpb_video_player_get_shared_surface(call.Handle, ref surface);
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
        using var call = Borrow();
        if (call.Handle == 0) return (false, 0);
        int rc = NativeD3D11PlayerInterop.lpb_video_player_verify_consumer_read(call.Handle, out int nonBlack);
        return (rc == NativeD3D11PlayerInterop.StatusOk, nonBlack);
    }

    public (int QueuedMs, ulong SubmittedFrames, ulong DroppedFrames, ulong Underruns) GetAudioStats()
    {
        using var call = Borrow();
        if (call.Handle == 0) return (0, 0, 0, 0);
        int rc = NativeD3D11PlayerInterop.lpb_video_player_get_audio_stats(
            call.Handle,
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
        using var call = Borrow();
        if (call.Handle == 0) return;
        long startUs = _loopStart.HasValue ? Math.Max(0L, _loopStart.Value.Ticks / 10L) : -1L;
        long endUs = _loopEnd.HasValue ? Math.Max(0L, _loopEnd.Value.Ticks / 10L) : -1L;
        NativeD3D11PlayerInterop.lpb_video_player_set_loop(call.Handle, _isLooping ? 1 : 0, startUs, endUs);
    }

    private void ApplyAudio()
    {
        using var call = Borrow();
        if (call.Handle == 0) return;
        NativeD3D11PlayerInterop.lpb_video_player_set_audio(call.Handle, _isMuted ? 1 : 0, (float)_volume);
    }

    private void OnNativeFrameReady(nint ctx, ulong surfaceGen, ulong frameSerial, long ptsUs, int width, int height)
    {
        if (_disposed) return;
        var previous = s_callbackOwner;
        s_callbackOwner = this;
        try
        {
            NotifyPositionIfDue(TimeSpan.FromTicks(Math.Max(0L, ptsUs) * 10L), force: true);
            FrameReady?.Invoke(this, EventArgs.Empty);
        }
        finally { s_callbackOwner = previous; }
    }

    private void PollState()
    {
        using var call = Borrow();
        if (call.Handle == 0) return;
        int rc = NativeD3D11PlayerInterop.lpb_video_player_get_state(call.Handle, out int st, out long posUs, out _);
        if (rc != NativeD3D11PlayerInterop.StatusOk || _disposed) return;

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
            // OnNativeFrameReady already delivers every presented frame's PTS immediately;
            // keep the backup state poll at 150ms solely to detect Ended/state transitions without 60Hz churn.
            _statePollTimer.Change(active ? 150 : Timeout.Infinite, active ? 150 : Timeout.Infinite);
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

        _handle.Dispose();
    }
}
