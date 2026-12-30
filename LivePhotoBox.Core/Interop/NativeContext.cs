using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using LivePhotoBox.Models;
using LivePhotoBox.Services;

namespace LivePhotoBox.Interop;

[StructLayout(LayoutKind.Sequential)]
internal struct NativeContextOptions
{
    public uint StructSize;
    public uint AbiVersion;
    public nint LogCallback;
    public nint CancelCallback;
    public nint UserData;
}

/// <summary>
/// Safe managed wrapper for native lpb_context lifecycle, cancellation callbacks, and error retrieval.
/// </summary>
internal sealed class NativeContext : IDisposable
{
    private CancellationToken _cancellationToken;
    private readonly object _lifecycleGate = new();
    private GCHandle _selfHandle;
    private nint _contextHandle;
    private int _activeOperations;
    private bool _disposeRequested;
    private static long s_logCallbackFailures;

    internal static long LogCallbackFailures => Interlocked.Read(ref s_logCallbackFailures);

    private NativeContext(CancellationToken cancellationToken)
    {
        _cancellationToken = cancellationToken;
        _selfHandle = GCHandle.Alloc(this);

        unsafe
        {
            delegate* unmanaged[Cdecl]<nint, int> cancelFunc = &CheckCancelledCallback;
            delegate* unmanaged[Cdecl]<nint, int, nint, nuint, void> logFunc = &LogCallback;
            var options = new NativeContextOptions
            {
                StructSize = (uint)sizeof(NativeContextOptions),
                AbiVersion = NativeRuntime.SupportedAbiVersion,
                LogCallback = (nint)logFunc,
                CancelCallback = (nint)cancelFunc,
                UserData = GCHandle.ToIntPtr(_selfHandle)
            };

            NativeResult res;
            try
            {
                res = NativeMethods.CreateContext((nint)(&options), out _contextHandle);
            }
            catch
            {
                _selfHandle.Free();
                throw;
            }
            if (res != NativeResult.Ok || _contextHandle == nint.Zero)
            {
                _selfHandle.Free();
                throw new InvalidOperationException($"Failed to create native context: {res}");
            }
        }
    }

    public nint Handle
    {
        get
        {
            lock (_lifecycleGate)
            {
                return _contextHandle;
            }
        }
    }

    internal NativeContextLease AcquireOperationLease(bool allowDisposeRequested = false)
    {
        lock (_lifecycleGate)
        {
            if (_contextHandle == nint.Zero || (_disposeRequested && !allowDisposeRequested))
            {
                throw new ObjectDisposedException(nameof(NativeContext));
            }

            checked { _activeOperations++; }
            return new NativeContextLease(this, _contextHandle);
        }
    }

    internal void ReleaseOperationForLease()
    {
        nint context = nint.Zero;
        GCHandle self = default;
        lock (_lifecycleGate)
        {
            if (_activeOperations > 0)
            {
                _activeOperations--;
            }

            if (_disposeRequested && _activeOperations == 0 && _contextHandle != nint.Zero)
            {
                context = _contextHandle;
                _contextHandle = nint.Zero;
                self = _selfHandle;
                _selfHandle = default;
            }
        }

        DestroyDetachedContext(context, self);
    }

    private static void DestroyDetachedContext(nint context, GCHandle self)
    {
        if (context != nint.Zero)
        {
            NativeMethods.DestroyContext(context);
        }
        if (self.IsAllocated)
        {
            self.Free();
        }
    }

    internal void BindOperationCancellation(CancellationToken cancellationToken)
    {
        lock (_lifecycleGate)
        {
            if (_contextHandle == nint.Zero)
            {
                throw new ObjectDisposedException(nameof(NativeContext));
            }

            _cancellationToken = cancellationToken;
        }
    }

    private bool IsOperationCancellationRequested()
    {
        lock (_lifecycleGate)
        {
            return _cancellationToken.IsCancellationRequested;
        }
    }

    public static NativeContext Create(CancellationToken cancellationToken = default)
    {
        return new NativeContext(cancellationToken);
    }

    public string? GetLastError()
    {
        NativeContextLease lease;
        try
        {
            lease = AcquireOperationLease(allowDisposeRequested: true);
        }
        catch (ObjectDisposedException)
        {
            return null;
        }

        try
        {
            Span<byte> buf = stackalloc byte[512];
            for (int attempt = 0; attempt < 3; attempt++)
            {
                NativeResult result;
                nuint required;
                unsafe
                {
                    fixed (byte* pBuf = buf)
                    {
                        result = NativeMethods.GetLastError(lease.Handle, (nint)pBuf, (nuint)buf.Length, out required);
                    }
                }
                if (result == NativeResult.Ok && required > 0 && required <= (nuint)buf.Length)
                {
                    int terminator = buf[..(int)required].IndexOf((byte)0);
                    return Encoding.UTF8.GetString(buf[..(terminator >= 0 ? terminator : (int)required)]);
                }
                if (result != NativeResult.BufferTooSmall || required == 0)
                    return null;
                if (required > (nuint)Array.MaxLength)
                    throw new InvalidDataException("Native error diagnostic exceeds the supported buffer size.");

                // Cleanup diagnostics include exact owned paths and identities and
                // can exceed the initial stack buffer. Losing the message here
                // would mask CleanupFailed as cancellation when the token is set.
                buf = new byte[(int)required];
            }
            throw new InvalidOperationException("Native error diagnostic changed repeatedly while being read.");
        }
        finally
        {
            lease.Dispose();
        }
    }

    internal LivePhotoBox.Media.Inspection.SourceInspectionFailure? ReadInspectionFailure()
    {
        NativeContextLease lease;
        try
        {
            lease = AcquireOperationLease(allowDisposeRequested: true);
        }
        catch (ObjectDisposedException)
        {
            return null;
        }

        try
        {
            unsafe
            {
                var status = new NativeInspectionStatus
                {
                    StructSize = checked((uint)sizeof(NativeInspectionStatus))
                };
                if (NativeMethods.GetLastInspectionStatus(lease.Handle, ref status) == NativeResult.Ok &&
                    status.Category != NativeInspectionFailureCategory.None)
                {
                    string? diagnostic = GetLastError();
                    var subcode = LivePhotoBox.Media.Inspection.SourceInspectionSubcode.None;
                    if (NativeMethods.TryGetLastInspectionSubcodeV1(lease.Handle, out uint rawSubcode) == NativeResult.Ok &&
                        rawSubcode != 0)
                    {
                        subcode = (LivePhotoBox.Media.Inspection.SourceInspectionSubcode)rawSubcode;
                    }
                    return new LivePhotoBox.Media.Inspection.SourceInspectionFailure(
                        status.Category switch
                        {
                            NativeInspectionFailureCategory.Unsupported => LivePhotoBox.Media.Inspection.SourceInspectionFailureCategory.Unsupported,
                            NativeInspectionFailureCategory.Ambiguous => LivePhotoBox.Media.Inspection.SourceInspectionFailureCategory.Ambiguous,
                            NativeInspectionFailureCategory.Malformed => LivePhotoBox.Media.Inspection.SourceInspectionFailureCategory.Malformed,
                            NativeInspectionFailureCategory.InvalidArgument => LivePhotoBox.Media.Inspection.SourceInspectionFailureCategory.InvalidArgument,
                            _ => LivePhotoBox.Media.Inspection.SourceInspectionFailureCategory.Io
                        },
                        status.Stage switch
                        {
                            NativeInspectionStage.Read => LivePhotoBox.Media.Inspection.SourceInspectionStage.Read,
                            NativeInspectionStage.Container => LivePhotoBox.Media.Inspection.SourceInspectionStage.Container,
                            NativeInspectionStage.Metadata => LivePhotoBox.Media.Inspection.SourceInspectionStage.Metadata,
                            NativeInspectionStage.Pairing => LivePhotoBox.Media.Inspection.SourceInspectionStage.Pairing,
                            _ => LivePhotoBox.Media.Inspection.SourceInspectionStage.Protocol
                        },
                        status.Capability,
                        diagnostic ?? "Native source inspection failed.",
                        subcode);
                }
            }
            return null;
        }
        finally
        {
            lease.Dispose();
        }
    }

    public void ThrowIfFailed(NativeResult res)
    {
        if (res != NativeResult.Ok) throw CreateStrictFailure(res);
    }

    internal Exception CreateFailure(NativeResult res)
    {
        string message = GetLastError() ?? $"Native media operation failed ({res}).";
        using var lease = AcquireOperationLease(allowDisposeRequested: true);
        var diagnostic = new NativeFailureDiagnosticV1 { StructSize = 24, Version = 1 };
        if (NativeMethods.TryGetFailureDiagnosticV1(lease.Handle, ref diagnostic) == NativeResult.Ok &&
            diagnostic.StructSize == 24 && diagnostic.Version == 1 && diagnostic.Reserved == 0 && diagnostic.Reason is >= 1 and <= 13)
        {
            var category = (LivePhotoBox.Media.Extraction.ExtractionFailureCategory)(diagnostic.Reason - 1);
            if (category == LivePhotoBox.Media.Extraction.ExtractionFailureCategory.Cancelled)
                return new OperationCanceledException(message, _cancellationToken);
            LivePhotoBox.Media.Extraction.ExtractionFailureCategory? original = diagnostic.OriginalReason is >= 1 and <= 13
                ? (LivePhotoBox.Media.Extraction.ExtractionFailureCategory)(diagnostic.OriginalReason - 1) : null;
            Exception? originalFailure = original is { } cause
                ? cause == LivePhotoBox.Media.Extraction.ExtractionFailureCategory.Cancelled
                    ? new OperationCanceledException(message, _cancellationToken)
                    : new LivePhotoBox.Media.Extraction.ExtractionException(cause, message)
                : null;
            return new LivePhotoBox.Media.Extraction.ExtractionException(category, message, innerException: originalFailure, originalCategory: original);
        }
        if (res == NativeResult.Cancelled || _cancellationToken.IsCancellationRequested)
            return new OperationCanceledException(message, _cancellationToken);
        if (res is NativeResult.AuthorityViolation or NativeResult.PlanReplayed or NativeResult.SourceChanged)
            return new LivePhotoBox.Media.Extraction.ExtractionException(res switch
            {
                NativeResult.AuthorityViolation => LivePhotoBox.Media.Extraction.ExtractionFailureCategory.AuthorityViolation,
                NativeResult.PlanReplayed => LivePhotoBox.Media.Extraction.ExtractionFailureCategory.PlanReplay,
                _ => LivePhotoBox.Media.Extraction.ExtractionFailureCategory.SourceChanged
            }, message);
        if (res == NativeResult.InvalidArgument && ReadInspectionFailure() is { } inspectionFailure)
            return inspectionFailure.ToException();
        if (res == NativeResult.Unsupported) return new NotSupportedException(message);
        return new InvalidOperationException(message);
    }

    // Kept for strict legacy API contracts. Product attempts use CreateFailure,
    // whose recovery categories never depend on diagnostic English text.
    internal Exception CreateStrictFailure(NativeResult res)
    {
        using (var lease = AcquireOperationLease(allowDisposeRequested: true))
        {
            var diagnostic = new NativeFailureDiagnosticV1 { StructSize = 24, Version = 1 };
            if (NativeMethods.TryGetFailureDiagnosticV1(lease.Handle, ref diagnostic) == NativeResult.Ok && diagnostic.Reason != 0)
                return CreateFailure(res);
        }
        if (res == NativeResult.Ok) return new InvalidOperationException("An OK Native result has no failure.");

        if (res == NativeResult.AuthorityViolation)
        {
            return new LivePhotoBox.Media.Extraction.ExtractionException(
                LivePhotoBox.Media.Extraction.ExtractionFailureCategory.AuthorityViolation,
                GetLastError() ?? "Native extraction authority validation failed.");
        }

        if (res == NativeResult.PlanReplayed)
        {
            return new LivePhotoBox.Media.Extraction.ExtractionException(
                LivePhotoBox.Media.Extraction.ExtractionFailureCategory.PlanReplay,
                GetLastError() ?? "The Native extraction plan was already consumed or released.");
        }

        if (res == NativeResult.SourceChanged)
        {
            return new LivePhotoBox.Media.Extraction.ExtractionException(
                LivePhotoBox.Media.Extraction.ExtractionFailureCategory.SourceChanged,
                GetLastError() ?? "The source no longer matches the Inspector-issued extraction plan.");
        }

        if (res == NativeResult.InvalidArgument && ReadInspectionFailure() is { } failure)
            return failure.ToException();

        string? msg = GetLastError();
        if (!string.IsNullOrWhiteSpace(msg))
        {
            if (msg.StartsWith("[CleanupFailed]", StringComparison.OrdinalIgnoreCase))
            {
                LivePhotoBox.Media.Extraction.ExtractionFailureCategory? origCat = null;
                Exception? inner = null;
                if (msg.Contains("Original failure: [DiskFull]", StringComparison.OrdinalIgnoreCase))
                {
                    origCat = LivePhotoBox.Media.Extraction.ExtractionFailureCategory.DiskFull;
                    inner = new LivePhotoBox.Media.Extraction.ExtractionException(origCat.Value, "Disk full occurred prior to rollback failure.");
                }
                else if (msg.Contains("Original failure: [OutputWriteFailed]", StringComparison.OrdinalIgnoreCase))
                {
                    origCat = LivePhotoBox.Media.Extraction.ExtractionFailureCategory.OutputWriteFailed;
                    inner = new LivePhotoBox.Media.Extraction.ExtractionException(origCat.Value, "Output write failed prior to rollback failure.");
                }
                else if (msg.Contains("Original failure: [OutputPublishFailed]", StringComparison.OrdinalIgnoreCase))
                {
                    origCat = LivePhotoBox.Media.Extraction.ExtractionFailureCategory.OutputPublishFailed;
                    inner = new LivePhotoBox.Media.Extraction.ExtractionException(origCat.Value, "Output publish failed prior to rollback failure.");
                }
                else if (msg.Contains("Original failure: [SourceRangeUnreadable]", StringComparison.OrdinalIgnoreCase))
                {
                    origCat = LivePhotoBox.Media.Extraction.ExtractionFailureCategory.SourceRangeUnreadable;
                    inner = new LivePhotoBox.Media.Extraction.ExtractionException(origCat.Value, "Source range became unreadable prior to rollback failure.");
                }
                else if (msg.Contains("Original failure: [Cancelled]", StringComparison.OrdinalIgnoreCase))
                {
                    origCat = LivePhotoBox.Media.Extraction.ExtractionFailureCategory.Cancelled;
                    inner = new OperationCanceledException("Operation was cancelled prior to rollback failure.", _cancellationToken);
                }

                return new LivePhotoBox.Media.Extraction.ExtractionException(
                    LivePhotoBox.Media.Extraction.ExtractionFailureCategory.CleanupFailed,
                    msg,
                    innerException: inner,
                    originalCategory: origCat);
            }

            if (res == NativeResult.Cancelled || _cancellationToken.IsCancellationRequested || msg.StartsWith("[Cancelled]", StringComparison.OrdinalIgnoreCase))
            {
                return new OperationCanceledException(msg, _cancellationToken);
            }

            if (msg.StartsWith("[DiskFull]", StringComparison.OrdinalIgnoreCase))
                return new LivePhotoBox.Media.Extraction.ExtractionException(LivePhotoBox.Media.Extraction.ExtractionFailureCategory.DiskFull, msg);
            if (msg.StartsWith("[SourceRangeUnreadable]", StringComparison.OrdinalIgnoreCase))
                return new LivePhotoBox.Media.Extraction.ExtractionException(LivePhotoBox.Media.Extraction.ExtractionFailureCategory.SourceRangeUnreadable, msg);
            if (msg.StartsWith("[OutputWriteFailed]", StringComparison.OrdinalIgnoreCase))
                return new LivePhotoBox.Media.Extraction.ExtractionException(LivePhotoBox.Media.Extraction.ExtractionFailureCategory.OutputWriteFailed, msg);
            if (msg.StartsWith("[OutputPublishFailed]", StringComparison.OrdinalIgnoreCase))
                return new LivePhotoBox.Media.Extraction.ExtractionException(LivePhotoBox.Media.Extraction.ExtractionFailureCategory.OutputPublishFailed, msg);
            if (msg.StartsWith("[UnsupportedLayout]", StringComparison.OrdinalIgnoreCase))
                return new LivePhotoBox.Media.Extraction.ExtractionException(LivePhotoBox.Media.Extraction.ExtractionFailureCategory.UnsupportedLayout, msg);
            if (msg.StartsWith("[InvalidFacts]", StringComparison.OrdinalIgnoreCase))
                return new LivePhotoBox.Media.Extraction.ExtractionException(LivePhotoBox.Media.Extraction.ExtractionFailureCategory.InvalidFacts, msg);
            if (msg.StartsWith("[InvalidAlias]", StringComparison.OrdinalIgnoreCase))
                return new LivePhotoBox.Media.Extraction.ExtractionException(LivePhotoBox.Media.Extraction.ExtractionFailureCategory.InvalidAlias, msg);
            if (msg.StartsWith("[SourceChanged]", StringComparison.OrdinalIgnoreCase))
                return new LivePhotoBox.Media.Extraction.ExtractionException(LivePhotoBox.Media.Extraction.ExtractionFailureCategory.SourceChanged, msg);
        }

        if (res == NativeResult.Cancelled || _cancellationToken.IsCancellationRequested)
        {
            return new OperationCanceledException(_cancellationToken);
        }

        return new InvalidOperationException(string.IsNullOrWhiteSpace(msg)
            ? $"Native media operation failed with result: {res}"
            : $"Native media operation failed ({res}): {msg}");
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    internal static unsafe void LogCallback(nint userData, int level, nint message, nuint length)
    {
        // A static unmanaged entry point cannot be collected. Copy the borrowed
        // UTF-8 bytes synchronously; never retain the native pointer or dispatch
        // to the UI. LogService queues entries safely from any native thread.
        // Logging is observational and must never throw across the C ABI.
        try
        {
            if (message == nint.Zero || length > int.MaxValue)
                throw new InvalidDataException("Invalid Native log message buffer.");
            string text = Encoding.UTF8.GetString(new ReadOnlySpan<byte>((void*)message, (int)length));
            LogService.Log(LogSource.System, level switch
            {
                0 => LogLevel.Trace,
                1 => LogLevel.Debug,
                2 => LogLevel.Info,
                3 => LogLevel.Warning,
                _ => LogLevel.Error
            }, text, details: $"NativeContext={userData}; NativeLevel={level}",
                filePath: "LivePhotoBox.Native", memberName: "lpb_log_callback");
        }
        catch
        {
            // A failed diagnostic is observable, but cannot change a media
            // operation's result or overwrite its Native last-error state.
            Interlocked.Increment(ref s_logCallbackFailures);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    internal static int CheckCancelledCallback(nint userData)
    {
        if (userData == nint.Zero) return 1;
        try
        {
            var handle = GCHandle.FromIntPtr(userData);
            if (handle.IsAllocated && handle.Target is NativeContext ctx)
            {
                return ctx.IsOperationCancellationRequested() ? 1 : 0;
            }
        }
        catch
        {
            // An unavailable cancellation owner must stop, never authorize
            // continued work after losing the managed operation state.
            return 1;
        }
        return 1;
    }

    public void Dispose()
    {
        nint context = nint.Zero;
        GCHandle self = default;
        lock (_lifecycleGate)
        {
            if (_disposeRequested)
            {
                return;
            }

            _disposeRequested = true;
            if (_activeOperations == 0 && _contextHandle != nint.Zero)
            {
                context = _contextHandle;
                _contextHandle = nint.Zero;
                self = _selfHandle;
                _selfHandle = default;
            }
        }

        DestroyDetachedContext(context, self);
    }
}

internal sealed class NativeContextLease : IDisposable
{
    private NativeContext? _owner;

    internal NativeContextLease(NativeContext owner, nint handle)
    {
        _owner = owner;
        Handle = handle;
    }

    internal nint Handle { get; }

    public void Dispose()
    {
        NativeContext? owner = Interlocked.Exchange(ref _owner, null);
        if (owner is not null)
        {
            owner.ReleaseOperationForLease();
        }
    }
}
