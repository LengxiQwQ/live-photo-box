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
    private bool _disposed;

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
                        PipeOptions.Asynchronous);

                    await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                    using var reader = new StreamReader(server, Encoding.UTF8);
                    string payload = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
                    string[] receivedArgs = [];
                    if (!string.IsNullOrWhiteSpace(payload))
                    {
                        try
                        {
                            receivedArgs = JsonSerializer.Deserialize<string[]>(payload) ?? [];
                        }
                        catch
                        {
                            receivedArgs = [];
                        }
                    }

                    DispatchActivation(receivedArgs);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    await Task.Delay(200, ct).ConfigureAwait(false);
                }
            }
        }, ct);
    }

    private static void NotifyPrimaryInstance(string[] args)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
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
        if (_disposed) return;
        _disposed = true;
        try { _cts?.Cancel(); } catch { }
        try { _cts?.Dispose(); } catch { }
        if (IsPrimaryInstance && _mutex != null)
        {
            try { _mutex.ReleaseMutex(); } catch { }
        }
        try { _mutex?.Dispose(); } catch { }
        _mutex = null;
    }
}
