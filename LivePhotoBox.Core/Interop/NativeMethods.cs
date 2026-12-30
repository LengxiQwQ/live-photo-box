namespace LivePhotoBox.Interop
{
    using System;
    using System.Runtime.CompilerServices;
    using System.Runtime.InteropServices;

    internal enum NativeResult
    {
        Ok = 0,
        InvalidArgument = 1,
        AbiMismatch = 2,
        Cancelled = 3,
        BufferTooSmall = 4,
        InternalError = 5,
        AuthorityViolation = 6,
        PlanReplayed = 7,
        SourceChanged = 8,
        Unsupported = 9
    }

    internal enum NativeInspectionFailureCategory { None = 0, Unsupported = 1, Ambiguous = 2, Malformed = 3, InvalidArgument = 4, Io = 5 }
    internal enum NativeInspectionStage { None = 0, Read = 1, Container = 2, Metadata = 3, Protocol = 4, Pairing = 5 }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeFailureDiagnosticV1
    {
        public uint StructSize, Version, Reason, OriginalReason, SystemError, Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeInspectionStatus
    {
        public uint StructSize;
        public NativeInspectionFailureCategory Category;
        public NativeInspectionStage Stage;
        public ulong Capability;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeRuntimeInfoData
    {
        public uint StructSize;
        public uint AbiVersion;
        public ulong Capabilities;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct NativeRuntimeCapabilityIdentityData
    {
        public uint StructSize;
        public int Operation;
        public int Backend;
        public int Codec;
        public int IsAvailable;
        public int HardwareMode;
        public int FallbackOccurred;
        public fixed byte BackendVersion[96];
        public fixed byte FallbackReason[128];
    }

    internal static partial class NativeMethods
    {
        internal const string LibraryName = "LivePhotoBox.Native";
        // ABI20 adds read-only access to sealed content-rejected candidates; existing POD layouts remain unchanged.
        // Codec and platform implementation types remain entirely Native-private.
        internal const uint RequiredAbiVersion = 20;

        [LibraryImport(LibraryName, EntryPoint = "lpb_get_failure_diagnostic_v1")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static partial NativeResult GetFailureDiagnosticV1(nint context, ref NativeFailureDiagnosticV1 diagnostic);

        private static int s_failureDiagnosticV1Supported = -1;

        // This endpoint is additive within ABI19. Probe once instead of
        // loading/freeing the native library on every failure diagnostic read.
        internal static NativeResult TryGetFailureDiagnosticV1(nint context, ref NativeFailureDiagnosticV1 diagnostic)
        {
            int state = System.Threading.Volatile.Read(ref s_failureDiagnosticV1Supported);
            if (state == 0) return NativeResult.Unsupported;
            if (state < 0)
            {
                bool supported = false;
                if (NativeLibrary.TryLoad(LibraryName, typeof(NativeMethods).Assembly,
                    DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32, out nint library))
                {
                    try { supported = NativeLibrary.TryGetExport(library, "lpb_get_failure_diagnostic_v1", out _); }
                    finally { NativeLibrary.Free(library); }
                }
                System.Threading.Volatile.Write(ref s_failureDiagnosticV1Supported, supported ? 1 : 0);
                if (!supported) return NativeResult.Unsupported;
            }
            return GetFailureDiagnosticV1(context, ref diagnostic);
        }

        [LibraryImport(LibraryName, EntryPoint = "lpb_get_abi_version")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static partial uint GetAbiVersion();

        [LibraryImport(LibraryName, EntryPoint = "lpb_get_version")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static partial nint GetVersion();

        [LibraryImport(LibraryName, EntryPoint = "lpb_get_jpeg_backend_version")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static partial nint GetJpegBackendVersion();

        [LibraryImport(LibraryName, EntryPoint = "lpb_get_heic_backend_version")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static partial nint GetHeicBackendVersion();

        [LibraryImport(LibraryName, EntryPoint = "lpb_create_context")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static partial NativeResult CreateContext(nint options, out nint context);

        [LibraryImport(LibraryName, EntryPoint = "lpb_destroy_context")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static partial void DestroyContext(nint context);

        [LibraryImport(LibraryName, EntryPoint = "lpb_get_runtime_info")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static partial NativeResult GetRuntimeInfo(
            nint context,
            ref NativeRuntimeInfoData info);

        [LibraryImport(LibraryName, EntryPoint = "lpb_get_runtime_capability_identity")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static partial NativeResult GetRuntimeCapabilityIdentity(
            nint context,
            int operation,
            ref NativeRuntimeCapabilityIdentityData identity);

        [LibraryImport(LibraryName, EntryPoint = "lpb_get_last_error")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static partial NativeResult GetLastError(
            nint context,
            nint utf8Buffer,
            nuint bufferSize,
            out nuint requiredSize);

        [LibraryImport(LibraryName, EntryPoint = "lpb_get_last_inspection_status")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static partial NativeResult GetLastInspectionStatus(
            nint context, ref NativeInspectionStatus status);

        [LibraryImport(LibraryName, EntryPoint = "lpb_get_last_inspection_subcode_v1")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static partial NativeResult GetLastInspectionSubcodeV1(
            nint context, out uint subcode);

        private static int s_inspectionSubcodeV1Supported = -1;

        // Additive privacy-free inspection subcode endpoint within ABI20. Probe once so
        // older pre-rebuild Native DLLs cleanly report None without EntryPointNotFoundException.
        internal static NativeResult TryGetLastInspectionSubcodeV1(nint context, out uint subcode)
        {
            subcode = 0;
            int state = System.Threading.Volatile.Read(ref s_inspectionSubcodeV1Supported);
            if (state == 0) return NativeResult.Unsupported;
            if (state < 0)
            {
                bool supported = false;
                if (NativeLibrary.TryLoad(LibraryName, typeof(NativeMethods).Assembly,
                    DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32, out nint library))
                {
                    try { supported = NativeLibrary.TryGetExport(library, "lpb_get_last_inspection_subcode_v1", out _); }
                    finally { NativeLibrary.Free(library); }
                }
                System.Threading.Volatile.Write(ref s_inspectionSubcodeV1Supported, supported ? 1 : 0);
                if (!supported) return NativeResult.Unsupported;
            }
            return GetLastInspectionSubcodeV1(context, out subcode);
        }

        [LibraryImport(LibraryName, EntryPoint = "lpb_vivo_rewrite_image_metadata")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static unsafe partial NativeResult RewriteVivoImageMetadata(
            nint context,
            byte* input,
            nuint inputSize,
            byte* vivoJson,
            nuint vivoJsonSize,
            int replaceExisting,
            byte* output,
            nuint outputSize,
            out nuint requiredSize);

        [LibraryImport(LibraryName, EntryPoint = "lpb_vivo_rewrite_video_metadata")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static unsafe partial NativeResult RewriteVivoVideoMetadata(
            nint context,
            byte* input,
            nuint inputSize,
            byte* vivoJson,
            nuint vivoJsonSize,
            byte* output,
            nuint outputSize,
            out nuint requiredSize);

        [LibraryImport(LibraryName, EntryPoint = "lpb_huawei_build_tail", StringMarshalling = StringMarshalling.Utf8)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static unsafe partial NativeResult HuaweiBuildTail(
            nint context,
            int coverFrame,
            int totalFrames,
            ulong mp4Size,
            int originalCoverMs,
            int originalDurationMs,
            string prefix,
            byte* output,
            nuint outputSize,
            out nuint requiredSize);

        [LibraryImport(LibraryName, EntryPoint = "lpb_huawei_patch_heic_ftyp")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static unsafe partial NativeResult HuaweiPatchHeicFtyp(
            nint context,
            byte* data,
            nuint dataSize);

        [LibraryImport(LibraryName, EntryPoint = "lpb_huawei_patch_mp4")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static unsafe partial NativeResult HuaweiPatchMp4(
            nint context,
            byte* data,
            nuint dataSize);
    }
}
