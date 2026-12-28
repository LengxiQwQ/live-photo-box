using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using LivePhotoBox.Media.Models;

namespace LivePhotoBox.Services;

// Windows 10+ shell operation, explicitly recycle-only. No permanent-delete
// fallback. GUI and CLI share this boundary and its final identity check.
internal static class SourceRecycleBinService
{
    private const uint DriveFixed = 3;
    private const uint TsfDeleteRecycleIfPossible = 0x0080;
    private const int HResultOk = 0;
    private const int HResultNoInterface = unchecked((int)0x80004002);
    private const int HResultAbort = unchecked((int)0x80004004);
    private static readonly Guid IidIUnknown = new("00000000-0000-0000-c000-000000000046");
    private static readonly Guid IidIFileOperationProgressSink = new("04b0f1a7-9490-44bc-96e1-4296a31252e2");

    internal static void Recycle(ProductOperationOutcome outcome, string path)
    {
        if (TryRecycle(outcome, path) is { } failure) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    internal static Exception? TryRecycle(ProductOperationOutcome outcome, string path)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            try { return TryRecycleCore(outcome, path); }
            catch (Exception ex) { return ex; }
        }
        Exception? failure = null;
        var thread = new Thread(() => { try { failure = TryRecycleCore(outcome, path); } catch (Exception ex) { failure = ex; } })
            { IsBackground = true, Name = "LivePhotoBox source recycle" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start(); thread.Join();
        return failure;
    }

    private static unsafe Exception? TryRecycleCore(ProductOperationOutcome outcome, string path)
    {
        var guard = outcome.SourceActionGuard;
        if (guard is null) return new IOException("Missing source identity receipt; original retained.");
        string fullPath = Path.GetFullPath(path);
        if (fullPath.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            return new IOException("UNC/network paths do not support Recycle Bin; original retained.");
        if (fullPath.StartsWith(@"\\?\", StringComparison.Ordinal) &&
            fullPath.Length >= 7 && char.IsAsciiLetter(fullPath[4]) && fullPath[5] == ':' && fullPath[6] == '\\')
            fullPath = fullPath[4..];
        if (fullPath.StartsWith(@"\\", StringComparison.Ordinal))
            return new IOException("UNC/network paths do not support Recycle Bin; original retained.");
        string? volumeRoot = TryGetVolumeMountRoot(fullPath) ?? Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(volumeRoot) || GetDriveTypeW(volumeRoot) != DriveFixed)
            return new IOException("Target volume does not guarantee Recycle Bin support; original retained.");
        if (guard.SourceValidationFailure(outcome, fullPath) is { } sourceFailure) return sourceFailure;
        if (Failure(CoInitializeEx(IntPtr.Zero, 2 /* COINIT_APARTMENTTHREADED */)) is { } initializationFailure) return initializationFailure;
        IntPtr operation = IntPtr.Zero, item = IntPtr.Zero;
        RecycleOnlyProgressSink* sink = null;
        try
        {
            Guid clsid = new("3ad05575-8857-4850-9277-11b85bdb8e09");
            Guid iid = new("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8");
            if (Failure(CoCreateInstance(ref clsid, IntPtr.Zero, 1, ref iid, out operation)) is { } creationFailure) return creationFailure;
            // FOFX_RECYCLEONDELETE | FOFX_EARLYFAILURE | FOF_ALLOWUNDO |
            // FOF_NOERRORUI | FOF_NOCONFIRMATION | FOF_SILENT.
            const uint flags = 0x00080000 | 0x00100000 | 0x0040 | 0x0400 | 0x0010 | 0x0004;
            if (Failure(Method<SetFlags>(operation, 5)(operation, flags)) is { } flagsFailure) return flagsFailure;
            Guid shellItem = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");
            if (Failure(SHCreateItemFromParsingName(fullPath, IntPtr.Zero, ref shellItem, out item)) is { } itemFailure) return itemFailure;
            sink = CreateProgressSink();
            if (Failure(Method<DeleteItem>(operation, 18)(operation, item, (IntPtr)sink)) is { } queueFailure) return queueFailure;
            if (guard.SourceValidationFailure(outcome, fullPath) is { } changedFailure) return changedFailure;
            int performHr = Method<Perform>(operation, 21)(operation);
            if (sink->RefusedPermanentDelete != 0)
                return new IOException("Recycle Bin is unavailable or bypassed for this item; refused permanent delete and retained original.");
            if (Failure(performHr) is { } operationFailure) return operationFailure;
            if (Failure(Method<Aborted>(operation, 22)(operation, out int aborted)) is { } statusFailure) return statusFailure;
            if (aborted != 0 || sink->RecycledConfirmed == 0 || File.Exists(fullPath))
                return new IOException("Recycle operation did not confirm moving to Recycle Bin; no permanent-delete fallback was used.");
            return null;
        }
        finally
        {
            if (item != IntPtr.Zero) Marshal.Release(item);
            if (operation != IntPtr.Zero) Marshal.Release(operation);
            if (sink != null) ReleaseSinkCore((IntPtr)sink);
            CoUninitialize();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct RecycleOnlyProgressSink
    {
        public IntPtr Vtbl;
        public int RefCount;
        public int RefusedPermanentDelete;
        public int RecycledConfirmed;
    }

    private static readonly IntPtr ProgressSinkVtbl = CreateProgressSinkVtbl();

    private static unsafe IntPtr CreateProgressSinkVtbl()
    {
        IntPtr* vtbl = (IntPtr*)NativeMemory.AllocZeroed(19, (nuint)sizeof(IntPtr));
        vtbl[0] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)&QueryInterface;
        vtbl[1] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint>)&AddRef;
        vtbl[2] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint>)&ReleaseSink;
        vtbl[3] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int>)&NoOp0;
        vtbl[4] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int, int>)&NoOp1;
        vtbl[5] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, int>)&NoOpPre3;
        vtbl[6] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, int, IntPtr, int>)&NoOpPost5;
        vtbl[7] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, IntPtr, int>)&NoOpPre4;
        vtbl[8] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, IntPtr, int, IntPtr, int>)&NoOpPost6;
        vtbl[9] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, IntPtr, int>)&NoOpPre4;
        vtbl[10] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, IntPtr, int, IntPtr, int>)&NoOpPost6;
        vtbl[11] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, int>)&PreDeleteItem;
        vtbl[12] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, int, IntPtr, int>)&PostDeleteItem;
        vtbl[13] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, int>)&NoOpPre3;
        vtbl[14] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, IntPtr, uint, int, IntPtr, int>)&NoOpPost7;
        vtbl[15] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint, uint, int>)&NoOpUpdateProgress;
        vtbl[16] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int>)&NoOp0;
        vtbl[17] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int>)&NoOp0;
        vtbl[18] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int>)&NoOp0;
        return (IntPtr)vtbl;
    }

    private static unsafe RecycleOnlyProgressSink* CreateProgressSink()
    {
        var sink = (RecycleOnlyProgressSink*)NativeMemory.AllocZeroed((nuint)sizeof(RecycleOnlyProgressSink));
        sink->Vtbl = ProgressSinkVtbl;
        sink->RefCount = 1;
        return sink;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe int QueryInterface(IntPtr self, Guid* riid, IntPtr* ppv)
    {
        if (ppv == null) return unchecked((int)0x80004003);
        *ppv = IntPtr.Zero;
        if (riid == null) return unchecked((int)0x80004003);
        if (*riid == IidIUnknown || *riid == IidIFileOperationProgressSink)
        {
            *ppv = self;
            AddRefCore(self);
            return HResultOk;
        }
        return HResultNoInterface;
    }

    private static unsafe uint AddRefCore(IntPtr self)
    {
        var sink = (RecycleOnlyProgressSink*)self;
        return (uint)Interlocked.Increment(ref sink->RefCount);
    }

    private static unsafe uint ReleaseSinkCore(IntPtr self)
    {
        var sink = (RecycleOnlyProgressSink*)self;
        int remaining = Interlocked.Decrement(ref sink->RefCount);
        if (remaining == 0) NativeMemory.Free(sink);
        return (uint)Math.Max(0, remaining);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe uint AddRef(IntPtr self) => AddRefCore(self);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe uint ReleaseSink(IntPtr self) => ReleaseSinkCore(self);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe int PreDeleteItem(IntPtr self, uint dwFlags, IntPtr psiItem)
    {
        var sink = (RecycleOnlyProgressSink*)self;
        if ((dwFlags & TsfDeleteRecycleIfPossible) == 0)
        {
            Volatile.Write(ref sink->RefusedPermanentDelete, 1);
            return HResultAbort;
        }
        return HResultOk;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe int PostDeleteItem(IntPtr self, uint dwFlags, IntPtr psiItem, int hrDelete, IntPtr psiNewlyCreated)
    {
        var sink = (RecycleOnlyProgressSink*)self;
        if (hrDelete >= 0 && psiNewlyCreated != IntPtr.Zero)
            Volatile.Write(ref sink->RecycledConfirmed, 1);
        return HResultOk;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int NoOp0(IntPtr self) => HResultOk;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int NoOp1(IntPtr self, int a) => HResultOk;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int NoOpUpdateProgress(IntPtr self, uint a, uint b) => HResultOk;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int NoOpPre3(IntPtr self, uint a, IntPtr b, IntPtr c) => HResultOk;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int NoOpPre4(IntPtr self, uint a, IntPtr b, IntPtr c, IntPtr d) => HResultOk;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int NoOpPost5(IntPtr self, uint a, IntPtr b, IntPtr c, int d, IntPtr e) => HResultOk;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int NoOpPost6(IntPtr self, uint a, IntPtr b, IntPtr c, IntPtr d, int e, IntPtr f) => HResultOk;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int NoOpPost7(IntPtr self, uint a, IntPtr b, IntPtr c, IntPtr d, uint e, int f, IntPtr g) => HResultOk;

    private static Exception? Failure(int result) => result < 0 ? Marshal.GetExceptionForHR(result) : null;

    // Slots/signatures follow IFileOperationVtbl in the Windows SDK's
    // ShObjIdl_core.h; unused shell operations are deliberately not exposed.
    private static T Method<T>(IntPtr instance, int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * IntPtr.Size));
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate int SetFlags(IntPtr self, uint flags);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate int DeleteItem(IntPtr self, IntPtr item, IntPtr sink);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate int Perform(IntPtr self);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate int Aborted(IntPtr self, out int aborted);
    private static unsafe string? TryGetVolumeMountRoot(string fullPath)
    {
        int capacity = Math.Max(260, fullPath.Length + 16);
        char[] buffer = new char[capacity];
        fixed (char* ptr = buffer)
        {
            if (!GetVolumePathNameW(fullPath, ptr, (uint)buffer.Length))
                return null;
            int len = Array.IndexOf(buffer, '\0');
            return len > 0 ? new string(buffer, 0, len) : null;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern uint GetDriveTypeW(string lpRootPathName);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool GetVolumePathNameW(string lpszFileName, char* lpszVolumePathName, uint cchBufferLength);
    [DllImport("ole32.dll")] private static extern int CoInitializeEx(IntPtr reserved, uint mode);
    [DllImport("ole32.dll")] private static extern void CoUninitialize();
    [DllImport("ole32.dll")] private static extern int CoCreateInstance(ref Guid clsid, IntPtr outer, uint context, ref Guid iid, out IntPtr instance);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern int SHCreateItemFromParsingName(string path, IntPtr bindContext, ref Guid iid, out IntPtr item);
}
