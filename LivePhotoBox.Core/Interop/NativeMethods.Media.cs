using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Protocols.Cleaning;

namespace LivePhotoBox.Interop;

[StructLayout(LayoutKind.Sequential)]
internal struct NativeVideoEncoderAdapter
{
    public ulong Luid;
    public uint VendorId;
    public uint Reserved;
}

internal static partial class NativeMethods
{
    [LibraryImport(LibraryName, EntryPoint = "lpb_repair_huawei_v1", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial NativeResult RepairHuawei(nint context, string source, string? output,
        ref NativeSamsungRepairRequest request, ref NativeHuaweiRepairResult result);
    [LibraryImport(LibraryName, EntryPoint = "lpb_repair_samsung_v1", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial NativeResult RepairSamsung(nint context,string source,string workspace,string? output,
        ref NativeSamsungRepairRequest request,ref NativeSamsungRepairResult result);

    [LibraryImport(LibraryName, EntryPoint = "lpb_repair_image_exif", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial NativeResult RepairImageExif(
        nint context, string source, string? output, uint actions, out uint changed);

    [LibraryImport(LibraryName, EntryPoint = "lpb_get_hdr_gainmap_metadata_proof_v2")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial NativeResult GetHdrMetadataProofV2(nint context,ulong transactionToken,ref NativeHdrMetadataProofV2 proof);

    [LibraryImport(LibraryName, EntryPoint = "lpb_inspect_gainmap_metadata_v1", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial NativeResult InspectGainMapMetadataV1(nint context,
        string primaryImagePath, string? materializedGainMapPath, ref NativeGainMapMetadataV1 outMetadata);

    [LibraryImport(LibraryName, EntryPoint = "lpb_stage_hdr_gainmap_v1", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial NativeResult StageHdrGainMapV1(nint context,
        string sourcePath, string outputPath,
        ref NativeHdrGainMapConversionRequestV1 request,
        ref NativeHdrGainMapConversionResultV1 outResult);

    [LibraryImport(LibraryName, EntryPoint = "lpb_commit_hdr_gainmap_v1")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial NativeResult CommitHdrGainMapV1(nint context, ulong transactionToken);

    [LibraryImport(LibraryName, EntryPoint = "lpb_abort_hdr_gainmap_v1")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial NativeResult AbortHdrGainMapV1(nint context, ulong transactionToken);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl,
        EntryPoint = "lpb_inspect_hdr_gainmap_stage_v1", ExactSpelling = true)]
    internal static extern NativeResult InspectHdrGainMapStageV1(
        nint context,
        ulong transactionToken,
        ref NativeSourceMediaFacts outFacts,
        ref NativeGainMapMetadataV1 outMetadata,
        ref NativePreservationObservation outPreservation);

    [LibraryImport(LibraryName, EntryPoint = "lpb_inspect_heic_image", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial NativeResult InspectHeicImage(nint context, string inputImagePath,
        ref NativeHeicImageInfo outInfo);

    [LibraryImport(LibraryName, EntryPoint = "lpb_decode_heic_primary_image", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial NativeResult DecodeHeicPrimaryImage(nint context, string inputImagePath,
        ref NativeHeicPrimaryDecodeInfo outInfo);

    [LibraryImport(LibraryName, EntryPoint = "lpb_decode_heic_auxiliary_image", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial NativeResult DecodeHeicAuxiliaryImage(nint context, string inputImagePath,
        uint auxiliaryItemId, ref NativeHeicAuxiliaryInfo outInfo);

    [LibraryImport(LibraryName, EntryPoint = "lpb_encode_heic_primary_and_secondary_jpegs", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial NativeResult EncodeHeicPrimaryAndSecondaryJpegs(nint context,
        string primaryJpegPath, string secondaryJpegPath, string outputHeicPath, int quality,
        ref NativeHeicEncodedImagesInfo outInfo);

    [LibraryImport(LibraryName, EntryPoint = "lpb_inspect_media", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static unsafe partial NativeResult InspectMedia(
        nint context,
        string primaryPath,
        string? secondaryPath,
        ref NativeSourceMediaFacts outFacts);

    [LibraryImport(LibraryName, EntryPoint = "lpb_inspect_media_with_residues", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static unsafe partial NativeResult InspectMediaWithResidues(
        nint context,
        string primaryPath,
        string? secondaryPath,
        ref NativeSourceMediaFacts outFacts,
        NativeConfirmedResidue* outResidues,
        nuint residuesCapacity,
        out nuint outResiduesCount);

    [LibraryImport(LibraryName, EntryPoint = "lpb_inspect_media_with_plan", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static unsafe partial NativeResult InspectMediaWithPlan(
        nint context,
        string primaryPath,
        string? secondaryPath,
        ref NativeSourceMediaFacts outFacts,
        out nint extractionPlan,
        NativeConfirmedResidue* outResidues,
        nuint residuesCapacity,
        out nuint outResiduesCount,
        out ulong planGeneration);

    [LibraryImport(LibraryName, EntryPoint = "lpb_inspect_component_with_plan_v1", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static unsafe partial NativeResult InspectComponentWithPlan(
        nint context,
        uint component,
        string primaryPath,
        string? secondaryPath,
        ref NativeSourceMediaFacts outFacts,
        out nint extractionPlan,
        NativeConfirmedResidue* outResidues,
        nuint residuesCapacity,
        out nuint outResiduesCount,
        out ulong planGeneration);

    [LibraryImport(LibraryName, EntryPoint = "lpb_release_extraction_plan", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial NativeResult ReleaseExtractionPlan(nint context, nint extractionPlan);

    [LibraryImport(LibraryName, EntryPoint = "lpb_claim_extraction_plan")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial NativeResult ClaimExtractionPlan(
        nint context,
        nint extractionPlan,
        ulong generation);

    [LibraryImport(LibraryName, EntryPoint = "lpb_finish_extraction_plan")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial NativeResult FinishExtractionPlan(
        nint context,
        nint extractionPlan,
        ulong generation);

    [LibraryImport(LibraryName, EntryPoint = "lpb_extract_media_with_plan", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial NativeResult ExtractMediaWithPlan(
        nint context,
        nint extractionPlan,
        string primaryPath,
        string? secondaryPath,
        string? outputImagePath,
        string? outputVideoPath,
        string? outputGainmapPath);

    [LibraryImport(LibraryName, EntryPoint = "lpb_extract_media_with_plan_outputs", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static unsafe partial NativeResult ExtractMediaWithPlanOutputs(
        nint context,
        nint extractionPlan,
        string primaryPath,
        string? secondaryPath,
        string? outputImagePath,
        string? outputVideoPath,
        string? outputGainmapPath,
        NativeExtractionOutput* auxiliaryOutputs,
        nuint auxiliaryOutputCount);

    [LibraryImport(LibraryName, EntryPoint = "lpb_extract_media_with_plan_outputs_v2", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static unsafe partial NativeResult ExtractMediaWithPlanOutputsV2(
        nint context,
        nint extractionPlan,
        string primaryPath,
        string? secondaryPath,
        string? outputImagePath,
        string? outputVideoPath,
        string? outputGainmapPath,
        string? cleanupSourcePath,
        NativeExtractionOutput* auxiliaryOutputs,
        nuint auxiliaryOutputCount);

    [LibraryImport(LibraryName, EntryPoint = "lpb_extract_media_with_plan_outputs_v3", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static unsafe partial NativeResult ExtractMediaWithPlanOutputsV3(
        nint context,nint extractionPlan,string primaryPath,string? secondaryPath,
        string? outputImagePath,string? outputVideoPath,string? outputGainmapPath,string? cleanupSourcePath,
        NativeExtractionOutput* auxiliaryOutputs,nuint auxiliaryOutputCount,
        NativeCarrierExtractionOutputV1* carrierOutputs,nuint carrierOutputCount);

    [LibraryImport(LibraryName, EntryPoint = "lpb_rollback_extraction_outputs")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial NativeResult RollbackExtractionOutputs(
        nint context,
        nint extractionPlan,
        ulong generation);

    [LibraryImport(LibraryName, EntryPoint = "lpb_verify_extraction_outputs")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial NativeResult VerifyExtractionOutputs(
        nint context,
        nint extractionPlan,
        ulong generation);

    [LibraryImport(LibraryName, EntryPoint = "lpb_commit_extraction_outputs")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial NativeResult CommitExtractionOutputs(
        nint context,
        nint extractionPlan,
        ulong generation);

    [LibraryImport(LibraryName, EntryPoint = "lpb_probe_video_display_geometry_v1", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static unsafe partial NativeResult ProbeVideoDisplayGeometry(
        nint context, string path, uint* edges, uint count);

    [LibraryImport(LibraryName, EntryPoint = "lpb_probe_video_target_normalization_v1", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial NativeResult ProbeVideoTargetNormalization(
        nint context, string path, int requireMp4Ftyp, out int needsNormalization);

    [LibraryImport(LibraryName, EntryPoint = "lpb_probe_video_repair", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial NativeResult ProbeVideoRepair(
        nint context, string source, ref NativeVideoItemFacts facts, out uint reflection);

    [LibraryImport(LibraryName, EntryPoint = "lpb_probe_video", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static unsafe partial NativeResult ProbeVideo(
        nint context,
        string videoPath,
        ref NativeVideoItemFacts outVideoFacts);

    [LibraryImport(LibraryName, EntryPoint = "lpb_remux_video", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static unsafe partial NativeResult RemuxVideo(
        nint context,
        string inputVideoPath,
        string outputVideoPath,
        int targetContainer);

    [LibraryImport(LibraryName, EntryPoint = "lpb_convert_image", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static unsafe partial NativeResult ConvertImage(
        nint context,
        string inputImagePath,
        string outputImagePath,
        int targetContainer,
        int quality,
        out int outReencoded);

    [LibraryImport(LibraryName, EntryPoint = "lpb_transform_jpeg_losslessly", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial NativeResult TransformJpegLosslessly(
        nint context,
        string inputImagePath,
        string outputImagePath,
        int transform);

    [LibraryImport(LibraryName, EntryPoint = "lpb_normalize_jpeg_compatible", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial NativeResult NormalizeJpegCompatible(nint context, string input,
        string output, out int reencoded);

    [LibraryImport(LibraryName, EntryPoint = "lpb_extract_video_frame_v1", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial NativeResult ExtractVideoFrameV1(
        nint context,
        string inputVideoPath,
        string outputImagePath,
        string? metadataSourceImagePath,
        in NativeExtractVideoFrameRequestV1 request,
        ref NativeExtractedFrameInfoV1 outInfo);

    [LibraryImport(LibraryName, EntryPoint = "lpb_extract_video_timeline_frames_v1", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static unsafe partial NativeResult ExtractVideoTimelineFramesV1(
        nint context,
        string inputVideoPath,
        string outputDirectory,
        uint maxDimension,
        uint maxFrames,
        int quality,
        NativeTimelineFrameEntryV1* outEntries,
        uint entriesCapacity,
        out uint outCount);

    [LibraryImport(LibraryName, EntryPoint = "lpb_extract_audio_waveform_v1", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static unsafe partial NativeResult ExtractAudioWaveformV1(
        nint context,
        string inputVideoPath,
        uint bucketCount,
        float* outPeaks,
        uint peaksCapacity,
        out uint outCount);

    [LibraryImport(LibraryName, EntryPoint = "lpb_edit_video_v1", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial NativeResult EditVideoV1(
        nint context,
        string inputVideoPath,
        string outputVideoPath,
        ref NativeEditVideoRequestV1 request,
        ref NativeEditVideoResultV1 outResult);

    [LibraryImport(LibraryName, EntryPoint = "lpb_edit_video_v1", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial NativeResult EditVideoV2(
        nint context,
        string inputVideoPath,
        string outputVideoPath,
        ref NativeEditVideoRequestV2 request,
        ref NativeEditVideoResultV1 outResult);

    [LibraryImport(LibraryName, EntryPoint = "lpb_edit_image_v1", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial NativeResult EditImageV1(
        nint context,
        string inputImagePath,
        string outputImagePath,
        ref NativeEditImageRequestV1 request);

    [LibraryImport(LibraryName, EntryPoint = "lpb_edit_video_frames_v1", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static unsafe partial NativeResult EditVideoFramesV1(
        nint context,
        string inputVideoPath,
        string outputVideoPath,
        ref NativeEditVideoRequestV1 request,
        NativeEditVideoFrameOpV1* ops,
        uint opCount,
        ref NativeEditVideoResultV1 outResult);

    [LibraryImport(LibraryName, EntryPoint = "lpb_edit_video_frames_v1", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static unsafe partial NativeResult EditVideoFramesV2(
        nint context,
        string inputVideoPath,
        string outputVideoPath,
        ref NativeEditVideoRequestV2 request,
        NativeEditVideoFrameOpV1* ops,
        uint opCount,
        ref NativeEditVideoResultV1 outResult);

    [LibraryImport(LibraryName, EntryPoint = "lpb_encode_image_sequence_v1", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static unsafe partial NativeResult EncodeImageSequenceV1(
        nint context,
        string outputVideoPath,
        ref NativeEncodeImageSequenceRequestV1 request,
        NativeImageSequenceItemV1* items,
        uint itemCount,
        ref NativeEditVideoResultV1 outResult);

    [LibraryImport(LibraryName, EntryPoint = "lpb_encode_gif_v1", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static unsafe partial NativeResult EncodeGifV1(
        nint context,
        string outputGifPath,
        ref NativeEncodeGifRequestV1 request,
        NativeGifFrameV1* frames,
        uint frameCount);

    [Obsolete("Preserved for P5 legacy transcode verification")]
    [LibraryImport(LibraryName, EntryPoint = "lpb_transcode_video_v2", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial NativeResult TranscodeVideoV2(
        nint context,
        string inputVideoPath,
        string outputVideoPath,
        int targetContainer,
        int targetCodec,
        int crf,
        ref NativeVideoBackendDiagnostics outDiagnostics);

    [LibraryImport(LibraryName, EntryPoint = "lpb_set_video_encoder_adapters_v1")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static unsafe partial NativeResult SetVideoEncoderAdapters(nint context, NativeVideoEncoderAdapter* adapters, uint count);

    [LibraryImport(LibraryName, EntryPoint = "lpb_probe_video_hardware_encoders_v1")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial NativeResult ProbeVideoHardwareEncoders(
        nint context,
        ref NativeVideoHardwareEncodersV1 outInfo);

    [LibraryImport(LibraryName, EntryPoint = "lpb_transcode_video_v4", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial NativeResult TranscodeVideoV4(
        nint context, string inputVideoPath, string outputVideoPath,
        int targetContainer, int targetCodec, int crf,
        in NativeVideoPreservationRequestV1 request,
        ref NativeVideoBackendDiagnostics outDiagnostics,
        ref NativeVideoPreservationResultV2 outPreservation);

    [LibraryImport(LibraryName, EntryPoint = "lpb_transcode_video_v4", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial NativeResult TranscodeVideoV4WithAdapter(
        nint context, string inputVideoPath, string outputVideoPath,
        int targetContainer, int targetCodec, int crf,
        in NativeVideoPreservationRequestV1 request,
        ref NativeVideoBackendDiagnosticsV2 outDiagnostics,
        ref NativeVideoPreservationResultV2 outPreservation);

    [LibraryImport(LibraryName, EntryPoint = "lpb_reassemble_jpeg_gainmap", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial NativeResult lpb_reassemble_jpeg_gainmap(
        nint context,
        string primaryJpegPath,
        string gainmapJpegPath,
        string outputPath,
        string expectedGainMapSha256);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl,
        EntryPoint = "lpb_capture_preservation_observation", ExactSpelling = true)]
    internal static extern NativeResult lpb_capture_preservation_observation(
        nint context,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string mediaPath,
        int protocolHint,
        int containerHint,
        ref NativePreservationObservation outObservation);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl,
        EntryPoint = "lpb_observe_image_orientation_v1", ExactSpelling = true)]
    internal static extern NativeResult ObserveImageOrientationV1(
        nint context,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string imagePath,
        int containerHint,
        ref NativeImageOrientationObservationV1 outObservation);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl,
        EntryPoint = "lpb_verify_preservation", ExactSpelling = true)]
    internal static extern NativeResult lpb_verify_preservation(
        nint context,
        ref NativePreservationObservation pre,
        ref NativePreservationObservation post,
        int protocol,
        uint detachedGainmapState,
        [In, Out] NativePreservationVerdict[] outVerdicts,
        nuint maxVerdicts,
        out nuint outCount,
        out byte outOverallPassed);
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativePreservationObservation
{
    public uint StructSize;
    public uint Flags;

    private fixed byte _imageCodestreamSha256[65];
    private fixed byte _exifIfd0NonPtrSha256[65];
    private fixed byte _exifExifIfdSha256[65];
    private fixed byte _datetimeOriginal[32];
    public ushort Orientation;
    public ushort Pad0;
    private fixed byte _gpsSha256[65];
    private fixed byte _iccSha256[65];
    private fixed byte _makernoteNonliveSha256[65];
    private fixed byte _xmpNonprotocolSha256[65];
    private fixed byte _extendedXmpSha256[65];
    public uint HeicPrimaryItemId;
    public uint HeicAuxItemId;
    public uint HeicAuxFromItemId;
    public uint HeicAuxToItemId;
    private fixed byte _heicAuxItemSha256[65];
    private fixed byte _heicAuxType[128];
    private fixed byte _videoMdatSha256[65];

    public string ImageCodestreamSha256
    {
        readonly get => NativePreservationUtf8.Read(in _imageCodestreamSha256[0], 65);
        set { fixed (byte* p = _imageCodestreamSha256) NativePreservationUtf8.Write(p, 65, value); }
    }
    public string ExifIfd0NonPtrSha256
    {
        readonly get => NativePreservationUtf8.Read(in _exifIfd0NonPtrSha256[0], 65);
        set { fixed (byte* p = _exifIfd0NonPtrSha256) NativePreservationUtf8.Write(p, 65, value); }
    }
    public string ExifExifIfdSha256
    {
        readonly get => NativePreservationUtf8.Read(in _exifExifIfdSha256[0], 65);
        set { fixed (byte* p = _exifExifIfdSha256) NativePreservationUtf8.Write(p, 65, value); }
    }
    public string DatetimeOriginal
    {
        readonly get => NativePreservationUtf8.Read(in _datetimeOriginal[0], 32);
        set { fixed (byte* p = _datetimeOriginal) NativePreservationUtf8.Write(p, 32, value); }
    }
    public string GpsSha256
    {
        readonly get => NativePreservationUtf8.Read(in _gpsSha256[0], 65);
        set { fixed (byte* p = _gpsSha256) NativePreservationUtf8.Write(p, 65, value); }
    }
    public string IccSha256
    {
        readonly get => NativePreservationUtf8.Read(in _iccSha256[0], 65);
        set { fixed (byte* p = _iccSha256) NativePreservationUtf8.Write(p, 65, value); }
    }
    public string MakernoteNonliveSha256
    {
        readonly get => NativePreservationUtf8.Read(in _makernoteNonliveSha256[0], 65);
        set { fixed (byte* p = _makernoteNonliveSha256) NativePreservationUtf8.Write(p, 65, value); }
    }
    public string XmpNonprotocolSha256
    {
        readonly get => NativePreservationUtf8.Read(in _xmpNonprotocolSha256[0], 65);
        set { fixed (byte* p = _xmpNonprotocolSha256) NativePreservationUtf8.Write(p, 65, value); }
    }
    public string ExtendedXmpSha256
    {
        readonly get => NativePreservationUtf8.Read(in _extendedXmpSha256[0], 65);
        set { fixed (byte* p = _extendedXmpSha256) NativePreservationUtf8.Write(p, 65, value); }
    }
    public string HeicAuxItemSha256
    {
        readonly get => NativePreservationUtf8.Read(in _heicAuxItemSha256[0], 65);
        set { fixed (byte* p = _heicAuxItemSha256) NativePreservationUtf8.Write(p, 65, value); }
    }
    public string HeicAuxType
    {
        readonly get => NativePreservationUtf8.Read(in _heicAuxType[0], 128);
        set { fixed (byte* p = _heicAuxType) NativePreservationUtf8.Write(p, 128, value); }
    }
    public string VideoMdatSha256
    {
        readonly get => NativePreservationUtf8.Read(in _videoMdatSha256[0], 65);
        set { fixed (byte* p = _videoMdatSha256) NativePreservationUtf8.Write(p, 65, value); }
    }
}

internal static unsafe class NativePreservationUtf8
{
    internal static string Read(in byte first, int capacity)
    {
        var span = MemoryMarshal.CreateReadOnlySpan(ref Unsafe.AsRef(in first), capacity);
        int length = span.IndexOf((byte)0);
        if (length < 0) length = capacity;
        return length == 0 ? string.Empty : Encoding.UTF8.GetString(span[..length]);
    }

    internal static void Write(byte* dst, int capacity, string? value)
    {
        var span = new Span<byte>(dst, capacity);
        span.Clear();
        if (string.IsNullOrEmpty(value) || capacity <= 1) return;
        int maxBytes = capacity - 1;
        if (Encoding.UTF8.GetByteCount(value) <= maxBytes)
        {
            Encoding.UTF8.GetBytes(value, span);
            return;
        }
        Encoding.UTF8.GetEncoder().Convert(value.AsSpan(), span[..maxBytes], flush: true, out _, out int bytesUsed, out _);
        span[bytesUsed] = 0;
    }
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeImageOrientationObservationV1
{
    public uint StructSize;
    public uint ApiVersion;
    public NativeImageOrientationStatus Status;
    public int ClockwiseRotationDegrees;
    public NativeImageOrientationReflection Reflection;
    public NativeImageOrientationEvidence RotationEvidence;
    public NativeImageOrientationEvidence ReflectionEvidence;
    public uint Reserved0;
}

internal enum NativeImageOrientationStatus : uint
{
    Unknown = 0,
    Verified = 1
}

internal enum NativeImageOrientationReflection : uint
{
    None = 0,
    Horizontal = 1
}

internal enum NativeImageOrientationEvidence : uint
{
    Unknown = 0,
    Verified = 1
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativePreservationVerdict
{
    public uint Category;
    public uint Status;
    private fixed byte _details[256];

    public string Details
    {
        readonly get => NativePreservationUtf8.Read(in _details[0], 256);
        set { fixed (byte* p = _details) NativePreservationUtf8.Write(p, 256, value); }
    }
}

[Flags]
internal enum NativeExtractorFault
{
    None = 0,
    DiskFull = 1,
    WriteFail = 2,
    PublishFail = 3,
    ShortRead = 4,
    FlushDiskFull = 5,
    FlushWriteFail = 6,
    TempPublishBarrier = 7,
    PostPublishBarrier = 8,
    CleanupFail = 0x80
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeHeicImageInfo
{
    public uint StructSize;
    public uint PrimaryItemId;
    public uint Width;
    public uint Height;
    public uint SourceBitDepth;
    public uint AuxiliaryCount;
    public ushort NclxPrimaries;
    public ushort NclxTransfer;
    public ushort NclxMatrix;
    public byte HasAlpha;
    public byte HasIcc;
    public byte HasNclx;
    public byte IsHdrRelevant;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeHeicPrimaryDecodeInfo
{
    public uint StructSize;
    public uint PrimaryItemId;
    public uint Width;
    public uint Height;
    public uint SourceBitDepth;
    public uint DecodedSignalBitDepth;
    public uint DecodedStorageBitDepth;
    public ushort NclxPrimaries;
    public ushort NclxTransfer;
    public ushort NclxMatrix;
    public byte HasAlpha;
    public byte HasIcc;
    public byte HasNclx;
    public byte IsHdrRelevant;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeHeicAuxiliaryInfo
{
    public uint StructSize;
    public uint ItemId;
    public uint Width;
    public uint Height;
    public uint SourceBitDepth;
    public uint DecodedSignalBitDepth;
    public uint DecodedStorageBitDepth;
    public ushort NclxPrimaries;
    public ushort NclxTransfer;
    public ushort NclxMatrix;
    public byte HasAlpha;
    public byte HasIcc;
    public byte HasNclx;
    public byte IsHdrRelevant;

    public fixed byte AuxiliaryType[128];
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeHeicEncodedImagesInfo
{
    public uint StructSize;
    public uint PrimaryItemId;
    public uint SecondaryItemId;
    public uint PrimaryWidth;
    public uint PrimaryHeight;
    public uint SecondaryWidth;
    public uint SecondaryHeight;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeGainMapMetadataV1
{
    public uint StructSize;
    public uint ApiVersion;
    public int Kind;
    public uint Reserved;
    public fixed double GainMapMin[3];
    public fixed double GainMapMax[3];
    public fixed double Gamma[3];
    public fixed double OffsetSdr[3];
    public fixed double OffsetHdr[3];
    public double HdrCapacityMin;
    public double HdrCapacityMax;
    public int BaseRenditionIsHdr;
    public int Reserved2;
    public double AppleMakerNote33;
    public double AppleMakerNote48;

    public double GetGainMapMin(int channel) { fixed (double* p = GainMapMin) return p[channel]; }
    public double GetGainMapMax(int channel) { fixed (double* p = GainMapMax) return p[channel]; }
    public double GetGamma(int channel) { fixed (double* p = Gamma) return p[channel]; }
    public double GetOffsetSdr(int channel) { fixed (double* p = OffsetSdr) return p[channel]; }
    public double GetOffsetHdr(int channel) { fixed (double* p = OffsetHdr) return p[channel]; }

}

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
internal unsafe struct NativeHdrGainMapConversionRequestV1
{
    public uint StructSize;
    public uint ApiVersion;
    public int SourceContainer;
    public int TargetSemantic;
    public int Quality;
    public int HdrOutputPolicy;
    public uint ItemId;
    public uint AuxiliaryIndex;
    public int Representation;
    public int Ownership;
    public int OwnerArtifactRole;
    public uint Reserved;
    public NativeMediaRange SourceRange;
    public uint ExpectedVolumeSerial;
    public uint ExpectedLinkCount;
    public ulong ExpectedFileIndex;
    public ulong ExpectedFileSize;
    public fixed byte SourceSha256[32];
    public fixed byte PrimarySha256[32];
    public fixed byte GainMapSha256[32];
    public fixed byte StableIdentity[96];
    public fixed byte InspectedStableIdentity[96];
    public fixed byte Semantic[64];
    public fixed byte OwnerIdentity[96];
    public fixed byte InspectedOwnerIdentity[96];
    public fixed byte Relationship[64];
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeHdrGainMapConversionResultV1
{
    public uint StructSize;
    public uint ApiVersion;
    public int TargetSemantic;
    public int ActualContainer;
    public int GainMapOutcome;
    public int MetadataComplete;
    public uint PrimaryWidth;
    public uint PrimaryHeight;
    public uint GainMapWidth;
    public uint GainMapHeight;
    public NativeMediaRange GainMapRange;
    public fixed byte OutputSha256[32];
    public fixed byte GainMapSha256[32];
    public double HdrCapacityMin;
    public double HdrCapacityMax;
    public fixed double GainMapMin[3];
    public fixed double GainMapMax[3];
    public fixed double Gamma[3];
    public fixed double OffsetSdr[3];
    public fixed double OffsetHdr[3];
    public ulong TransactionToken;
    public fixed byte StagingPath[1024];

    public double GetGainMapMin(int channel) { fixed (double* p = GainMapMin) return p[channel]; }
    public double GetGainMapMax(int channel) { fixed (double* p = GainMapMax) return p[channel]; }
    public double GetGamma(int channel) { fixed (double* p = Gamma) return p[channel]; }
    public double GetOffsetSdr(int channel) { fixed (double* p = OffsetSdr) return p[channel]; }
    public double GetOffsetHdr(int channel) { fixed (double* p = OffsetHdr) return p[channel]; }
    public string GetOutputSha256Hex() { fixed (byte* p = OutputSha256) return Convert.ToHexString(new ReadOnlySpan<byte>(p, 32)); }
    public string GetGainMapSha256Hex() { fixed (byte* p = GainMapSha256) return Convert.ToHexString(new ReadOnlySpan<byte>(p, 32)); }
    public string GetStagingPath()
    {
        fixed (byte* p = StagingPath)
        {
            ReadOnlySpan<byte> bytes = new(p, 1024);
            int length = bytes.IndexOf((byte)0);
            if (length <= 0) throw new InvalidDataException("Native HDR/GainMap staging path is missing or truncated.");
            return Encoding.UTF8.GetString(bytes[..length]);
        }
    }
}

internal sealed class NativeHdrGainMapConversionTransaction : IDisposable
{
    private NativeContext? _context;
    private bool _completed;

    internal NativeHdrGainMapConversionTransaction(
        NativeContext context,
        NativeHdrGainMapConversionResultV1 result,
        string stagingPath)
    {
        _context = context;
        Result = result;
        StagingPath = stagingPath;
    }

    internal NativeHdrGainMapConversionResultV1 Result { get; }
    internal string StagingPath { get; }

    internal sealed record StageInspectionAttempt(SourceMediaFacts? Facts, NativeGainMapMetadataV1 Metadata, PreservationObservation? Preservation, Exception? Failure);
    internal sealed record MappingProofAttempt((string SourceSha256, string OutputSha256, uint Kind)? Proof, Exception? Failure);
    internal sealed record CompleteProofAttempt(NativeImageConversionProofV1 Proof, Exception? Failure);
    internal (SourceMediaFacts Facts, NativeGainMapMetadataV1 Metadata, PreservationObservation Preservation) Inspect()
    {
        var attempt = TryInspect();
        if (attempt.Failure is { } failure) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        return (attempt.Facts!, attempt.Metadata, attempt.Preservation!);
    }
    internal (string SourceSha256, string OutputSha256, uint Kind)? GetOrdinaryXmpProof()
    {
        var attempt = TryGetOrdinaryXmpProof();
        if (attempt.Failure is { } failure) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        return attempt.Proof;
    }
    internal NativeImageConversionProofV1 GetCompleteHdrImageProof()
    {
        var attempt = TryGetCompleteHdrImageProof();
        if (attempt.Failure is { } failure) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        return attempt.Proof;
    }

    internal StageInspectionAttempt TryInspect()
    {
        NativeContext context = _context ?? throw new ObjectDisposedException(nameof(NativeHdrGainMapConversionTransaction));
        if (_completed) throw new InvalidOperationException("HDR/GainMap conversion transaction is already finalized.");
        var facts = new NativeSourceMediaFacts
        {
            StructSize = checked((uint)Marshal.SizeOf<NativeSourceMediaFacts>())
        };
        var metadata = new NativeGainMapMetadataV1
        {
            StructSize = checked((uint)Marshal.SizeOf<NativeGainMapMetadataV1>()),
            ApiVersion = 1
        };
        var preservation = new NativePreservationObservation
        {
            StructSize = checked((uint)Marshal.SizeOf<NativePreservationObservation>())
        };
        using NativeContextLease lease = context.AcquireOperationLease();
        NativeResult result = NativeMethods.InspectHdrGainMapStageV1(
            lease.Handle, Result.TransactionToken, ref facts, ref metadata, ref preservation);
        if (result != NativeResult.Ok) return new(null, default, null, context.CreateFailure(result));
        return new(NativeMediaService.MapFromNativeFacts(facts), metadata, PreservationObservation.FromNative(in preservation), null);
    }

    internal unsafe MappingProofAttempt TryGetOrdinaryXmpProof()
    {
        NativeContext context=_context??throw new ObjectDisposedException(nameof(NativeHdrGainMapConversionTransaction));
        if(_completed)throw new InvalidOperationException("HDR/GainMap conversion transaction is already finalized.");
        if(sizeof(NativeHdrMetadataProofV2)!=80)throw new InvalidDataException("HDR metadata proof ABI layout mismatch.");
        var proof=new NativeHdrMetadataProofV2{StructSize=80,ApiVersion=2};
        using NativeContextLease lease=context.AcquireOperationLease();
        var result=NativeMethods.GetHdrMetadataProofV2(lease.Handle,Result.TransactionToken,ref proof);
        if(result!=NativeResult.Ok)return new(null, context.CreateFailure(result));
        if(proof.StructSize!=80||proof.ApiVersion!=2)return new(null, new InvalidDataException("Unsupported HDR metadata proof version."));
        if(proof.ProofKind==0&&proof.ProofFlags==0)return new(null, null);
        if(proof.ProofKind is not (2 or 3)||proof.ProofFlags!=1)return new(null, new InvalidDataException("Unsupported HDR metadata proof scope."));
        return new((Convert.ToHexString(new ReadOnlySpan<byte>(proof.SourceFileSha256,32)),
            Convert.ToHexString(new ReadOnlySpan<byte>(proof.OutputFileSha256,32)),proof.ProofKind), null);
    }

    internal unsafe CompleteProofAttempt TryGetCompleteHdrImageProof()
    {
        NativeContext context=_context??throw new ObjectDisposedException(nameof(NativeHdrGainMapConversionTransaction));
        if(_completed)throw new InvalidOperationException("HDR/GainMap conversion transaction is already finalized.");
        if(sizeof(NativeImageConversionProofV1)!=240)throw new InvalidDataException("Complete HDR image proof ABI layout mismatch.");
        var proof=new NativeImageConversionProofV1{StructSize=240,ApiVersion=1};
        using NativeContextLease lease=context.AcquireOperationLease();
        var result=NativeMethods.GetHdrImageConversionProofV1(lease.Handle,Result.TransactionToken,ref proof);
        if(result!=NativeResult.Ok)return new(default, context.CreateFailure(result));
        return new(proof, null);
    }

    internal void Commit()
    {
        if (TryCommit() is { } failure) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    internal Exception? TryCommit()
    {
        NativeContext context = _context ?? throw new ObjectDisposedException(nameof(NativeHdrGainMapConversionTransaction));
        if (_completed) throw new InvalidOperationException("HDR/GainMap conversion transaction is already finalized.");
        using NativeContextLease lease = context.AcquireOperationLease();
        NativeResult result = NativeMethods.CommitHdrGainMapV1(lease.Handle, Result.TransactionToken);
        if (result != NativeResult.Ok) return context.CreateFailure(result);
        _completed = true;
        return null;
    }

    internal NativeMediaService.NativeRegisteredOutputEvidence CaptureCommittedOutputEvidence(
        string outputPath)
    {
        NativeContext context = _context ?? throw new ObjectDisposedException(nameof(NativeHdrGainMapConversionTransaction));
        if (!_completed) throw new InvalidOperationException("HDR/GainMap output evidence is unavailable before commit.");
        NativeMediaService.NativeRegisteredOutputEvidence evidence =
            NativeMediaService.CaptureRegisteredOutputEvidence(
            context, outputPath, MediaArtifactKind.PrimaryImage);
        if (!string.Equals(evidence.Sha256, Result.GetOutputSha256Hex(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Committed HDR/GainMap output bytes differ from the Native validated output hash.");
        return evidence;
    }

    internal void Abort()
    {
        if (TryAbort() is { } failure) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    internal Exception? TryAbort()
    {
        NativeContext context = _context ?? throw new ObjectDisposedException(nameof(NativeHdrGainMapConversionTransaction));
        if (_completed) return null;
        using NativeContextLease lease = context.AcquireOperationLease();
        NativeResult result = NativeMethods.AbortHdrGainMapV1(lease.Handle, Result.TransactionToken);
        if (result != NativeResult.Ok) return context.CreateFailure(result);
        _completed = true;
        return null;
    }

    public void Dispose()
    {
        NativeContext? context = _context;
        if (context is null) return;
        try
        {
            if (!_completed) _ = TryAbort();
        }
        catch
        {
            // Context destruction releases any still-registered stage through
            // its Native-owned output handle; explicit callers use Abort() to
            // surface cleanup failure before reaching this safety path.
        }
        finally
        {
            _context = null;
            context.Dispose();
        }
    }
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeSamsungRepairRequest
{
    public uint StructSize, ApiVersion, Actions, Reserved;
    public NativeFileIdentity ExpectedIdentity;
    public fixed byte SourceSha256[32];
}
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeSamsungRepairResult
{
    public uint StructSize, ApiVersion, Changed, Reencoded;
    public uint ImageOrientation, MainRotation, AutoplayRotation, Flags;
    public fixed byte Details[2048];
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeHuaweiRepairResult
{
    public uint StructSize, ApiVersion, Changed, Pending;
    public uint ImageOrientation, MainRotation, Reflection, MetadataChanges;
    public fixed byte Details[2048];
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeExtractVideoFrameRequestV1
{
    public uint StructSize;
    public uint ApiVersion;
    public int TargetContainer;
    public int Quality;
    public long TargetPtsUs;
    public int TargetFrameIndex;
    public uint MaxDimension;
    public uint Reserved;
    public uint Reserved2;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeExtractedFrameInfoV1
{
    public uint StructSize;
    public uint ApiVersion;
    public uint Width;
    public uint Height;
    public long SelectedPtsUs;
    public int SelectedFrameIndex;
    public uint TotalFrames;
    public ulong DurationUs;
    public uint MetadataCopied;
    public uint Reserved;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeTimelineFrameEntryV1
{
    public uint FrameIndex;
    public uint Reserved;
    public long PtsUs;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeEditVideoRequestV1
{
    public uint StructSize;
    public uint ApiVersion;
    public int TargetContainer;
    public int TargetCodec;
    public int Crf;
    public int RotationDegrees;
    public uint FlipHorizontal;
    public uint RemoveAudio;
    public uint VolumePercent;
    public uint PreferHardware;
    public long TrimStartUs;
    public long TrimEndUs;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeEditVideoRequestV2
{
    public NativeEditVideoRequestV1 Base;
    public uint FitMode;
    public uint Reserved;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeEditVideoResultV1
{
    public uint StructSize;
    public uint ApiVersion;
    public uint Width;
    public uint Height;
    public uint HasAudio;
    public uint UsedHardware;
    public ulong VideoFrames;
    public ulong DurationUs;
    public fixed byte EncoderName[64];

    public string GetEncoderName()
    {
        fixed (byte* ptr = EncoderName)
        {
            int len = 0;
            while (len < 64 && ptr[len] != 0)
                len++;
            return len == 0 ? string.Empty : Encoding.UTF8.GetString(ptr, len);
        }
    }
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeEditImageRequestV1
{
    public uint StructSize;
    public uint ApiVersion;
    public int RotationDegrees;
    public uint FlipHorizontal;
    public uint StripGps;
    public uint StripCameraModel;
    public int Quality;
    public uint Reserved;
    public fixed byte CaptureDateTimeExif[24];
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeEditVideoFrameOpV1
{
    public uint StructSize;
    public uint Kind;
    public int FrameIndex;
    public uint Reserved;
    public long DurationUs;
    public nint ImagePathUtf8;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeEncodeImageSequenceRequestV1
{
    public uint StructSize;
    public uint ApiVersion;
    public uint TargetContainer;
    public uint TargetCodec;
    public int Crf;
    public uint OutputWidth;
    public uint OutputHeight;
    public uint FitMode;
    public int RotationDegrees;
    public uint FlipHorizontal;
    public uint PreferHardware;
    public uint Reserved;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeImageSequenceItemV1
{
    public uint StructSize;
    public uint Reserved;
    public long DurationUs;
    public nint ImagePathUtf8;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeEncodeGifRequestV1
{
    public uint StructSize;
    public uint ApiVersion;
    public uint OutputWidth;
    public uint OutputHeight;
    public uint MaxDimension;
    public uint FitMode;
    public int RotationDegrees;
    public uint FlipHorizontal;
    public uint LoopCount;
    public uint Dither;
    public uint MaxColors;
    public uint Reserved;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeGifFrameV1
{
    public uint StructSize;
    public uint Width;
    public uint Height;
    public uint Stride;
    public long DurationUs;
    public nint ImagePathUtf8;
    public nint Rgb24Pixels;
}
