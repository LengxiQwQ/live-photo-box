using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace LivePhotoBox.Interop;

/// <summary>
/// Test-assembly-only P/Invoke surface for the test-harness build of
/// LivePhotoBox.Native (LivePhotoBox.Native.TestHarness.dll).
/// Lives exclusively in the test assembly so production LivePhotoBox.Core.dll
/// carries zero references to the harness binary.
/// </summary>
internal static partial class TestHarnessNativeMethods
{
    internal const string LibraryName = "LivePhotoBox.Native.TestHarness";

    [LibraryImport(LibraryName, EntryPoint = "lpb_claim_cleanup_plan")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial NativeResult ClaimCleanupPlan(
        nint context,
        nint plan,
        ulong generation);

    [LibraryImport(LibraryName, EntryPoint = "lpb_finish_cleanup_plan")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial NativeResult FinishCleanupPlan(
        nint context,
        nint plan,
        ulong generation);

    [LibraryImport(LibraryName, EntryPoint = "lpb_release_cleanup_plan")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial NativeResult ReleaseCleanupPlan(
        nint context,
        nint plan);

    [LibraryImport(LibraryName, EntryPoint = "lpb_create_context")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial NativeResult CreateContext(nint options, out nint context);

    [LibraryImport(LibraryName, EntryPoint = "lpb_destroy_context")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial void DestroyContext(nint context);

    [LibraryImport(LibraryName, EntryPoint = "lpb_get_last_error")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial NativeResult GetLastError(
        nint context,
        nint utf8Buffer,
        nuint bufferSize,
        out nuint requiredSize);

    [LibraryImport(LibraryName, EntryPoint = "lpb_clean_source_protocol_with_cleanup_plan", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static unsafe partial NativeResult CleanSourceProtocolWithCleanupPlan(
        nint context,
        nint plan,
        ulong generation,
        string inputImagePath,
        string? inputVideoPath,
        string? cleanupSourcePath,
        string outputImagePath,
        string? outputVideoPath,
        NativeRemovedProtocolFact* outFacts,
        nuint factsCapacity,
        out nuint outFactsCount);

    [LibraryImport(LibraryName, EntryPoint = "lpb_clean_get_staged_outputs")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial nuint CleanGetStagedOutputs(
        nint context,
        nint records,
        nuint capacity);

    [LibraryImport(LibraryName, EntryPoint = "lpb_test_set_cancel_callback")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial NativeResult TestSetCancelCallback(
        nint context,
        nint callback,
        nint userData);

    [LibraryImport(LibraryName, EntryPoint = "lpb_test_set_cleaner_publish_fault")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial NativeResult SetCleanerPublishFault(
        nint context,
        int swapTempSourceBeforePublish,
        int targetArtifactRole);

    [LibraryImport(LibraryName, EntryPoint = "lpb_test_get_cleaner_publish_fault")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial NativeResult GetCleanerPublishFault(
        nint context,
        out int lastTriggeredArtifactRole,
        out int triggerCount);
}
