using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LivePhotoBox.Services;

/// <summary>
/// Single-instance activation guard using a named Mutex and NamedPipeServerStream IPC.
/// When a second GUI instance starts, it forwards CLI arguments (e.g. file paths) to the
/// primary instance so the primary window restores and opens the files cleanly.
/// </summary>
public sealed class SingleInstanceService : IDisposable
{
    // Keep the existing activation protocol so an older running Beta receives file-open requests.
    private const string MutexName = @"Local\LivePhotoBox_Avalonia_SingleInstance_v1";
    private const string PipeName = "LivePhotoBox_Avalonia_SingleInstance_Pipe_v1";

    private Mutex? _mutex;
    private CancellationTokenSource? _cts;
    private Task? _listenTask;
    private int _disposedInt;

    public bool IsPrimaryInstance { get; private set; }

    private readonly object _activationGate = new();
    private readonly Queue<string[]> _startupActivations = new();
    private Action<string[]>? _activate;

    internal void AttachActivationHandler(Action<string[]> activate)
    {
        lock (_activationGate)
        {
            _activate = activate;
            while (_startupActivations.TryDequeue(out var args))
                activate(args);
        }
    }

    private void DispatchActivation(string[] args)
    {
        lock (_activationGate)
        {
            if (_activate != null)
            {
                _activate(args);
                return;
            }

            // Buffer requests only while the primary window is being built.
            if (_startupActivations.Count == 32)
                _startupActivations.Dequeue();
            _startupActivations.Enqueue(args);
        }
    }

    public bool TryAcquireOrNotify(string[] args)
    {
        _mutex = new Mutex(initiallyOwned: true, MutexName, out bool createdNew);
        IsPrimaryInstance = createdNew;
        if (createdNew)
        {
            StartPipeListener();
            return true;
        }

        NotifyPrimaryInstance(args);
        _mutex.Dispose();
        _mutex = null;
        return false;
    }

    private const int MaxPayloadBytes = 64 * 1024;
    private const int PerConnectionReadTimeoutMs = 2000;

    private void StartPipeListener()
    {
        _cts = new CancellationTokenSource();
        CancellationToken ct = _cts.Token;
        _listenTask = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    using var server = new NamedPipeServerStream(
                        PipeName,
                        PipeDirection.In,
                        maxNumberOfServerInstances: 1,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                    await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                    using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    readCts.CancelAfter(PerConnectionReadTimeoutMs);

                    string? payload = await ReadBoundedUtf8Async(server, MaxPayloadBytes, readCts.Token).ConfigureAwait(false);
                    if (payload == null)
                        continue;

                    string[]? receivedArgs = null;
                    if (string.IsNullOrWhiteSpace(payload))
                    {
                        receivedArgs = [];
                    }
                    else
                    {
                        try
                        {
                            receivedArgs = JsonSerializer.Deserialize<string[]>(payload);
                        }
                        catch
                        {
                            // Reject malformed IPC payloads instead of synthesizing an activation.
                            continue;
                        }
                    }

                    if (receivedArgs != null)
                        DispatchActivation(receivedArgs);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (OperationCanceledException)
                {
                    // Per-connection read timeout — drop stalled client and resume listening.
                }
                catch
                {
                    try { await Task.Delay(200, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }
            }
        }, ct);
    }

    private static async Task<string?> ReadBoundedUtf8Async(Stream stream, int maxBytes, CancellationToken ct)
    {
        using var ms = new MemoryStream(capacity: 1024);
        byte[] buffer = new byte[4096];
        int total = 0;
        while (total <= maxBytes)
        {
            int toRead = Math.Min(buffer.Length, (maxBytes + 1) - total);
            int read = await stream.ReadAsync(buffer.AsMemory(0, toRead), ct).ConfigureAwait(false);
            if (read <= 0) break;
            total += read;
            if (total > maxBytes)
                return null; // Reject oversized payload instead of truncating and dispatching []
            ms.Write(buffer, 0, read);
        }
        return total == 0 ? string.Empty : Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private static void NotifyPrimaryInstance(string[] args)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            client.Connect(timeout: 1500);
            string json = JsonSerializer.Serialize(args ?? []);
            using var writer = new StreamWriter(client, new UTF8Encoding(false));
            writer.Write(json);
            writer.Flush();
        }
        catch
        {
            // Best-effort wake-up.
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposedInt, 1) != 0) return;
        var cts = _cts;
        var listenTask = _listenTask;
        _cts = null;
        _listenTask = null;
        try { cts?.Cancel(); } catch { }
        if (listenTask != null)
        {
            try { listenTask.Wait(TimeSpan.FromMilliseconds(250)); } catch { }
        }
        try { cts?.Dispose(); } catch { }
        if (IsPrimaryInstance && _mutex != null)
        {
            try { _mutex.ReleaseMutex(); } catch { }
        }
        try { _mutex?.Dispose(); } catch { }
        _mutex = null;
    }
}
