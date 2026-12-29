#pragma once

#include "lpb/lpb_inspect.h"

#ifdef __cplusplus
extern "C" {
#endif

typedef struct lpb_heic_image_info
{
    uint32_t struct_size;
    uint32_t primary_item_id;
    uint32_t width;
    uint32_t height;
    uint32_t source_bit_depth;
    uint32_t auxiliary_count;
    uint16_t nclx_primaries;
    uint16_t nclx_transfer;
    uint16_t nclx_matrix;
    uint8_t has_alpha;
    uint8_t has_icc;
    uint8_t has_nclx;
    uint8_t is_hdr_relevant;
} lpb_heic_image_info;

/* Codec facts after decoding the primary image into the Native pixel host.
 * This is deliberately separate from HEIF structural/vendor interpretation:
 * it proves the decoded pixel representation without assigning GainMap
 * semantics to the primary item. */
typedef struct lpb_heic_primary_decode_info
{
    uint32_t struct_size;
    uint32_t primary_item_id;
    uint32_t width;
    uint32_t height;
    uint32_t source_bit_depth;
    uint32_t decoded_signal_bit_depth;
    uint32_t decoded_storage_bit_depth;
    uint16_t nclx_primaries;
    uint16_t nclx_transfer;
    uint16_t nclx_matrix;
    uint8_t has_alpha;
    uint8_t has_icc;
    uint8_t has_nclx;
    uint8_t is_hdr_relevant;
} lpb_heic_primary_decode_info;

/* Codec facts for one auxiliary selected by its project-owned item identity.
 * Calling lpb_decode_heic_auxiliary_image proves the item can be decoded into
 * the Native pixel host; it does not assign vendor or GainMap semantics. */
typedef struct lpb_heic_auxiliary_info
{
    uint32_t struct_size;
    uint32_t item_id;
    uint32_t width;
    uint32_t height;
    uint32_t source_bit_depth;
    uint32_t decoded_signal_bit_depth;
    uint32_t decoded_storage_bit_depth;
    uint16_t nclx_primaries;
    uint16_t nclx_transfer;
    uint16_t nclx_matrix;
    uint8_t has_alpha;
    uint8_t has_icc;
    uint8_t has_nclx;
    uint8_t is_hdr_relevant;
    char auxiliary_type[128];
} lpb_heic_auxiliary_info;

/* Codec-only identifiers for a two-image HEIF staging output. The second
 * image has no auxiliary/vendor meaning until project-owned structural code
 * explicitly validates and links it. */
typedef struct lpb_heic_encoded_images_info
{
    uint32_t struct_size;
    uint32_t primary_item_id;
    uint32_t secondary_item_id;
    uint32_t primary_width;
    uint32_t primary_height;
    uint32_t secondary_width;
    uint32_t secondary_height;
} lpb_heic_encoded_images_info;


typedef enum lpb_gainmap_metadata_kind
{
    LPB_GAINMAP_METADATA_UNKNOWN = 0,
    LPB_GAINMAP_METADATA_APPLE = 1,
    LPB_GAINMAP_METADATA_ISO = 2
} lpb_gainmap_metadata_kind;

/* Versioned, read-only metadata projection for a freshly inspected GainMap.
   The caller still must bind it to the exact artifact and source identity
   before requesting any conversion. */
typedef struct lpb_gainmap_metadata_v1
{
    uint32_t struct_size;
    uint32_t api_version;
    lpb_gainmap_metadata_kind kind;
    uint32_t reserved;
    double gain_map_min[3];
    double gain_map_max[3];
    double gamma[3];
    double offset_sdr[3];
    double offset_hdr[3];
    double hdr_capacity_min;
    double hdr_capacity_max;
    int32_t base_rendition_is_hdr;
    int32_t reserved2;
    double apple_maker_note_33;
    double apple_maker_note_48;
} lpb_gainmap_metadata_v1;

typedef enum lpb_hdr_gainmap_target_semantic
{
    LPB_HDR_GAINMAP_TARGET_UNKNOWN = 0,
    LPB_HDR_GAINMAP_TARGET_JPEG_ISO_GAINMAP = 1,
    LPB_HDR_GAINMAP_TARGET_HEIC_GAINMAP_AUXILIARY = 2
} lpb_hdr_gainmap_target_semantic;

/* Versioned Native-owned semantic conversion authority. Hashes are raw
 * SHA-256 bytes; all identity strings are fixed UTF-8 buffers. No codec or
 * pixel types cross this ABI. */
typedef struct lpb_hdr_gainmap_conversion_request_v1
{
    uint32_t struct_size;
    uint32_t api_version;
    int32_t source_container;
    lpb_hdr_gainmap_target_semantic target_semantic;
    int32_t quality;
    int32_t hdr_output_policy;
    uint32_t item_id;
    uint32_t auxiliary_index;
    int32_t representation;
    int32_t ownership;
    int32_t owner_artifact_role;
    uint32_t reserved;
    lpb_media_range source_range;
    uint32_t expected_volume_serial;
    uint32_t expected_link_count;
    uint64_t expected_file_index;
    uint64_t expected_file_size;
    uint8_t source_sha256[32];
    uint8_t primary_sha256[32];
    uint8_t gainmap_sha256[32];
    char stable_identity[96];
    char inspected_stable_identity[96];
    char semantic[64];
    char owner_identity[96];
    char inspected_owner_identity[96];
    char relationship[64];
} lpb_hdr_gainmap_conversion_request_v1;

typedef enum lpb_hdr_gainmap_conversion_outcome
{
    LPB_HDR_GAINMAP_OUTCOME_UNKNOWN = 0,
    LPB_HDR_GAINMAP_OUTCOME_REENCODED = 1
} lpb_hdr_gainmap_conversion_outcome;

typedef struct lpb_hdr_gainmap_conversion_result_v1
{
    uint32_t struct_size;
    uint32_t api_version;
    lpb_hdr_gainmap_target_semantic target_semantic;
    int32_t actual_container;
    lpb_hdr_gainmap_conversion_outcome gainmap_outcome;
    int32_t metadata_complete;
    uint32_t primary_width;
    uint32_t primary_height;
    uint32_t gainmap_width;
    uint32_t gainmap_height;
    lpb_media_range gainmap_range;
    uint8_t output_sha256[32];
    uint8_t gainmap_sha256[32];
    double hdr_capacity_min;
    double hdr_capacity_max;
    double gain_map_min[3];
    double gain_map_max[3];
    double gamma[3];
    double offset_sdr[3];
    double offset_hdr[3];
    uint64_t transaction_token;
    char staging_path[1024];
} lpb_hdr_gainmap_conversion_result_v1;

LPB_API lpb_result LPB_CALL lpb_inspect_heic_image(
    lpb_context* context,
    const char* input_image_path,
    lpb_heic_image_info* out_info);

LPB_API lpb_result LPB_CALL lpb_inspect_gainmap_metadata_v1(
    lpb_context* context,
    const char* primary_image_path,
    const char* materialized_gainmap_path,
    lpb_gainmap_metadata_v1* out_metadata);

LPB_API lpb_result LPB_CALL lpb_stage_hdr_gainmap_v1(
    lpb_context* context,
    const char* source_path,
    const char* output_path,
    const lpb_hdr_gainmap_conversion_request_v1* request,
    lpb_hdr_gainmap_conversion_result_v1* out_result);

LPB_API lpb_result LPB_CALL lpb_commit_hdr_gainmap_v1(lpb_context* context, uint64_t transaction_token);
LPB_API lpb_result LPB_CALL lpb_abort_hdr_gainmap_v1(lpb_context* context, uint64_t transaction_token);

LPB_API lpb_result LPB_CALL lpb_decode_heic_primary_image(
    lpb_context* context,
    const char* input_image_path,
    lpb_heic_primary_decode_info* out_info);

LPB_API lpb_result LPB_CALL lpb_decode_heic_auxiliary_image(
    lpb_context* context,
    const char* input_image_path,
    uint32_t auxiliary_item_id,
    lpb_heic_auxiliary_info* out_info);

/* Encodes two 8-bit RGB JPEG sources through the approved Native codecs into
 * one HEIF file. It creates two coded image items only; auxC/auxl and vendor
 * semantics must be added by the project structural authority afterwards. */
LPB_API lpb_result LPB_CALL lpb_encode_heic_primary_and_secondary_jpegs(
    lpb_context* context,
    const char* primary_jpeg_path,
    const char* secondary_jpeg_path,
    const char* output_heic_path,
    int32_t quality,
    lpb_heic_encoded_images_info* out_info);


/* The transcode backend is reported as a versioned POD result so managed code
 * never infers hardware state from a human-readable encoder name. */
typedef enum lpb_video_backend_kind
{
    LPB_VIDEO_BACKEND_UNKNOWN = 0,
    LPB_VIDEO_BACKEND_PROJECT_ISOBMFF_REMUX = 1,
    LPB_VIDEO_BACKEND_WINDOWS_MEDIA_FOUNDATION = 2,
    LPB_VIDEO_BACKEND_MINIMAL_LIBAV = 3
} lpb_video_backend_kind;

typedef enum lpb_video_hardware_mode
{
    LPB_VIDEO_HARDWARE_NOT_APPLICABLE = 0,
    LPB_VIDEO_HARDWARE_SOFTWARE_FORCED = 1,
    LPB_VIDEO_HARDWARE_UNKNOWN = 2,
    LPB_VIDEO_HARDWARE_ACCELERATED = 3
} lpb_video_hardware_mode;

enum lpb_video_hardware_encoder_flag
{
    LPB_VIDEO_HW_ENCODER_H264_NVENC = 1u << 0u,
    LPB_VIDEO_HW_ENCODER_HEVC_NVENC = 1u << 1u,
    LPB_VIDEO_HW_ENCODER_H264_MF = 1u << 2u,
    LPB_VIDEO_HW_ENCODER_HEVC_MF = 1u << 3u
};

typedef struct lpb_video_hardware_encoders_v1
{
    uint32_t struct_size;
    uint32_t compiled_flags;
    uint32_t available_flags;
    uint32_t reserved[5];
} lpb_video_hardware_encoders_v1;

typedef struct lpb_video_backend_diagnostics
{
    uint32_t struct_size;
    lpb_video_backend_kind backend;
    lpb_video_hardware_mode hardware_mode;
    int32_t hardware_fallback_occurred;
    char selected_encoder[64];
    char fallback_reason[128];
} lpb_video_backend_diagnostics;

/* Optional extended output for lpb_transcode_video_v4. Use sizeof(v2) in
 * base.struct_size. A zero adapter LUID means software or no adapter proof. */
typedef struct lpb_video_backend_diagnostics_v2 {
    lpb_video_backend_diagnostics base;
    uint64_t selected_adapter_luid;
} lpb_video_backend_diagnostics_v2;

/* API v1 scoped metadata carriage. Policy 0/1/2 = Strict/BestEffort/AllowDiscard.
 * None authorizes implicit loss of non-live metadata. Status 1 means actual
 * source/staged-output scoped inventories were compared byte for byte before
 * publication; 0 is unverified. Digests cover scopes 0..4 + complete source boxes,
 * then scopes 5..13 for mvhd, video tkhd/mdhd/mdia-hdlr/minf-hdlr, audio equivalents.
 * Timed headers use canonical v1 boxes with target-owned IDs, timebase/duration
 * and mvhd next-track-ID zeroed; all other source fields are compared. Handler
 * names use canonical ISO NUL encoding, with all other handler bytes retained.
 * Not coded A/V, codec config or whole-file identity. */
typedef struct lpb_video_preservation_request_v1 {
    uint32_t struct_size;
    uint32_t api_version; // 1: conversion; 2: orientation repair; 3: explicit display-area / all-intra encoding policy.
    uint32_t policy;
    uint32_t reserved; // v3: bit 0 retains stabilization margins; bit 1 encodes all intra frames; v2/v3: bit 2 prefers GPU hardware encoding with automatic CPU fallback.
} lpb_video_preservation_request_v1;
typedef struct lpb_video_preservation_result_v1 {
    uint32_t struct_size;
    uint32_t api_version;
    uint32_t policy;
    uint32_t status;
    uint32_t source_box_count;
    uint32_t verified_box_count;
    uint32_t opaque_box_count;
    uint32_t audio_box_count;
    uint8_t source_sha256[32];
    uint8_t output_sha256[32];
} lpb_video_preservation_result_v1;

/* Additive v2 proof. Existing v1 scoped-metadata semantics are unchanged.
 * kind=1/flags=1: successful original Copy remux, complete actual source/output
 * transport compared before publication. Only structurally derived ftyp,
 * relocated chunk addresses, equivalent handler-name encoding and ctts signed
 * version representation may differ. The exact presentation schedule must match.
 * Every other byte, including media/config/timing/ordinary metadata, is exact.
 * Never emitted for codec transforms or their final-container staging.
 * SHA256 values identify the complete pinned source and owned output objects.
 * kind/flags=0: no complete Copy proof; metadata may still be independently valid.
 * Unknown version/kind/flags must not authorize a preservation-success claim. */
typedef struct lpb_video_preservation_result_v2 {
    uint32_t struct_size;
    uint32_t api_version;
    uint32_t proof_kind;
    uint32_t proof_flags;
    lpb_video_preservation_result_v1 metadata;
    uint64_t source_length;
    uint64_t output_length;
    uint8_t source_file_sha256[32];
    uint8_t output_file_sha256[32];
} lpb_video_preservation_result_v2;


/*
 * Probes a video file natively (ISOBMFF box tree traversal: moov/trak/stsd/tkhd/stts/mvhd)
 * to populate format facts (dimensions, duration, fps, rotation, codec, audio).
 */
// Reflection is 0 for none, 1 for horizontal, or 2 for vertical.
// Five uint32 values: aperture present, top, bottom, left, right, in coded pixels.
LPB_API lpb_result LPB_CALL lpb_probe_video_display_geometry_v1(
    lpb_context* context, const char* path, uint32_t* edges, uint32_t count);
LPB_API lpb_result LPB_CALL lpb_probe_video_target_normalization_v1(
    lpb_context* context, const char* path, int32_t require_mp4_ftyp, int32_t* out_needs_normalization);
LPB_API lpb_result LPB_CALL lpb_probe_video_repair(
    lpb_context* context, const char* path, lpb_video_item_facts* facts, uint32_t* reflection);

LPB_API lpb_result LPB_CALL lpb_probe_video(
    lpb_context* context,
    const char* video_path,
    lpb_video_item_facts* out_video_facts);

/*
 * Stream remuxes between MP4 and MOV containers natively (modifies ftyp and box headers
 * without re-encoding video/audio samples).
 */
LPB_API lpb_result LPB_CALL lpb_remux_video(
    lpb_context* context,
    const char* input_video_path,
    const char* output_video_path,
    lpb_video_container target_container);

/*
 * Converts image formats natively.
 * If target matches source container, performs structure copy (out_reencoded = 0).
 * Result-affecting JPEG decode/encode uses the project-owned libjpeg-turbo
 * backend; HEIC decode/encode uses the project-owned libheif backend.
 */
LPB_API lpb_result LPB_CALL lpb_convert_image(
    lpb_context* context,
    const char* input_image_path,
    const char* output_image_path,
    lpb_image_container target_container,
    int32_t quality,
    int32_t* out_reencoded);

/* DCT-domain transforms only. The operation never falls back to pixel
 * decode/re-encode: non-perfect MCU alignment, appended live-photo/GainMap
 * payloads, or non-default/unverifiable EXIF Orientation fail closed. */
typedef enum lpb_jpeg_transform
{
    LPB_JPEG_TRANSFORM_ROTATE_90 = 0,
    LPB_JPEG_TRANSFORM_ROTATE_180 = 1,
    LPB_JPEG_TRANSFORM_ROTATE_270 = 2,
    LPB_JPEG_TRANSFORM_FLIP_HORIZONTAL = 3,
    LPB_JPEG_TRANSFORM_FLIP_VERTICAL = 4,
    LPB_JPEG_TRANSFORM_TRANSPOSE = 5,
    LPB_JPEG_TRANSFORM_TRANSVERSE = 6,
    LPB_JPEG_TRANSFORM_NORMALIZE_EXIF = 7
} lpb_jpeg_transform;


// Compatible JPEG direction repair; may reencode at quality 92 without cropping.
LPB_API lpb_result LPB_CALL lpb_normalize_jpeg_compatible(
    lpb_context*, const char* input_path, const char* output_path, int32_t* out_reencoded);

LPB_API lpb_result LPB_CALL lpb_transform_jpeg_losslessly(
    lpb_context* context,
    const char* input_image_path,
    const char* output_image_path,
    lpb_jpeg_transform transform);


/* Ordered encoding adapters for one context. An empty list requests software
 * if no preferred hardware can be attempted. Callers that never set a list
 * retain the legacy hardware-preference behavior. Only a Windows LUID and
 * PCI vendor ID cross this boundary. */
typedef struct lpb_video_encoder_adapter_v1 {
    uint64_t luid;
    uint32_t vendor_id;
    uint32_t reserved;
} lpb_video_encoder_adapter_v1;

LPB_API lpb_result LPB_CALL lpb_set_video_encoder_adapters_v1(
    lpb_context* context, const lpb_video_encoder_adapter_v1* adapters, uint32_t count);

LPB_API lpb_result LPB_CALL lpb_probe_video_hardware_encoders_v1(
    lpb_context* context,
    lpb_video_hardware_encoders_v1* out_info);

LPB_API lpb_result LPB_CALL lpb_transcode_video_v4(
    lpb_context* context, const char* input_video_path, const char* output_video_path,
    lpb_video_container target_container, lpb_video_codec target_codec, int32_t crf,
    const lpb_video_preservation_request_v1* preservation_request,
    lpb_video_backend_diagnostics* out_diagnostics,
    lpb_video_preservation_result_v2* out_preservation);

/// Reassemble a JPEG primary image with an appended GainMap JPEG into a single
/// multi-picture JPEG file. Validates JPEG magic bytes on both inputs before
/// writing. Fails closed if either input is invalid or output cannot be written.
LPB_API lpb_result LPB_CALL lpb_reassemble_jpeg_gainmap(
    lpb_context* context,
    const char* primary_jpeg_path,
    const char* gainmap_jpeg_path,
    const char* output_path,
    const char* expected_gainmap_sha256);


/* Versioned proof of ordinary-primary XMP carriage through a bound HDR stage.
 * kind2/flags1 permits only the verified target GainMap description addition;
 * original ordinary XML is retained. Not an Exif/pixel/ICC preservation claim.
 * kind3/flags1 instead permits only an already bound HEIC Primary+GainMap
 * directory's two Mime values, Primary Padding and GainMap Length to map to
 * the actual JPEG layout. All other XML bytes remain exact; kind2 is unchanged.
 * Source and exact stage hashes must match the consuming transaction. */
typedef struct lpb_hdr_gainmap_metadata_proof_v2 {
    uint32_t struct_size, api_version, proof_kind, proof_flags;
    uint8_t source_file_sha256[32], output_file_sha256[32];
} lpb_hdr_gainmap_metadata_proof_v2;
LPB_API lpb_result LPB_CALL lpb_get_hdr_gainmap_metadata_proof_v2(
    lpb_context* context, uint64_t transaction_token, lpb_hdr_gainmap_metadata_proof_v2* proof);

/* Additive bound image transaction. Existing lpb_convert_image and HDR proof
 * kinds retain their meanings. orientation_policy1 means physical pixel
 * normalization; the output never relies on an active orientation transform.
 * No public raw metadata rewrite authority is supplied by the caller. */
typedef struct lpb_image_conversion_request_v2 {
    uint32_t struct_size, api_version, source_container, target_container;
    int32_t quality;
    uint32_t orientation_policy;
    lpb_file_identity expected_identity;
    uint8_t source_sha256[32];
    uint32_t reserved0, reserved1;
} lpb_image_conversion_request_v2;
/* kind1/flags1 proves the complete supported ordinary metadata inventory,
 * exact/absent ICC, and normal physical output orientation. It is not an HDR
 * or auxiliary graph proof. operation1 exact copy,2 lossless DCT,3 reencode.
 * The mapped-source digest includes only authorized orientation/dimension
 * normalization; source_sha256 always hashes the actual original source.
 * status1 verified applicable,2 proven absent. A non-null proof must point to
 * at least its4-byte size header. Failures clear min(supplied capacity,240)
 * bytes, preserving size/version only when those headers fit. No fields beyond
 * declared capacity are touched; only exact240B/version1 can ever succeed. */
typedef struct lpb_image_conversion_proof_v1 {
    uint32_t struct_size, api_version, proof_kind, proof_flags;
    uint8_t source_sha256[32], output_sha256[32];
    uint8_t mapped_source_metadata_sha256[32], output_metadata_sha256[32];
    uint64_t source_length, output_length;
    uint32_t source_orientation, output_orientation, operation;
    uint32_t metadata_status, icc_status, orientation_status;
    uint32_t source_width, source_height, output_width, output_height;
    uint32_t metadata_count, reserved;
    lpb_file_identity output_identity;
} lpb_image_conversion_proof_v1;
LPB_API lpb_result LPB_CALL lpb_convert_image_v2(lpb_context*,
    const char* input_path, const char* output_path,
    const lpb_image_conversion_request_v2*, lpb_image_conversion_proof_v1*);
/* Explicit user choice only: keep stored pixels of a neutral JPEG with one
 * IFD0 SHORT/LONG Orientation=count1/value0. No pixel transform or reencode;
 * all bytes outside that typed field are exact. Existing entry points/kinds
 * retain their semantics. Request80B/v1 handling1/reserved0; proof240B/v1
 * kind3/flags1/operation4 (metadata-only), sourceOrientation0/output1. The
 * metadata digests hash the mapped and re-observed complete Exif payload.
 * No missing, already valid, malformed or other unknown value is accepted. */
typedef struct lpb_unspecified_jpeg_orientation_request_v1 {
    uint32_t struct_size,api_version,handling,reserved;
    lpb_file_identity expected_identity;
    uint8_t source_sha256[32];
} lpb_unspecified_jpeg_orientation_request_v1;
LPB_API lpb_result LPB_CALL lpb_resolve_unspecified_jpeg_orientation_v1(lpb_context*,
    const char*,const char*,const lpb_unspecified_jpeg_orientation_request_v1*,lpb_image_conversion_proof_v1*);
/* Compatible HDR-stage metadata proof: this getter's kind2 is the complete
 * eight-carrier mapped image inventory and physical direction scope. It is
 * independent of ordinary image kind1 and the old 80B HDR XMP proof kinds2/3.
 * Only a live, uncommitted owned stage with exact v1/240B layout can succeed. */
LPB_API lpb_result LPB_CALL lpb_get_hdr_image_conversion_proof_v1(
    lpb_context*, uint64_t transaction_token, lpb_image_conversion_proof_v1*);

LPB_API lpb_result LPB_CALL lpb_inspect_hdr_gainmap_stage_v1(
    lpb_context* context,
    uint64_t transaction_token,
    lpb_source_media_facts* out_facts,
    lpb_gainmap_metadata_v1* out_metadata,
    lpb_preservation_observation* out_preservation);

typedef struct lpb_extract_video_frame_request_v1 {
    uint32_t struct_size;
    uint32_t api_version;
    lpb_image_container target_container;
    int32_t quality;
    int64_t target_pts_us;
    int32_t target_frame_index;
    uint32_t max_dimension;
    uint32_t reserved;
    uint32_t reserved2;
} lpb_extract_video_frame_request_v1;

typedef struct lpb_extracted_frame_info_v1 {
    uint32_t struct_size;
    uint32_t api_version;
    uint32_t width;
    uint32_t height;
    int64_t selected_pts_us;
    int32_t selected_frame_index;
    uint32_t total_frames;
    uint64_t duration_us;
    uint32_t metadata_copied;
    uint32_t reserved;
} lpb_extracted_frame_info_v1;

typedef struct lpb_timeline_frame_entry_v1 {
    uint32_t frame_index;
    uint32_t reserved;
    int64_t pts_us;
} lpb_timeline_frame_entry_v1;

LPB_API lpb_result LPB_CALL lpb_extract_video_frame_v1(
    lpb_context* context,
    const char* input_video_path,
    const char* output_image_path,
    const char* metadata_source_image_path,
    const lpb_extract_video_frame_request_v1* request,
    lpb_extracted_frame_info_v1* out_info);

LPB_API lpb_result LPB_CALL lpb_extract_video_timeline_frames_v1(
    lpb_context* context,
    const char* input_video_path,
    const char* output_directory_utf8,
    uint32_t max_dimension,
    uint32_t max_frames,
    int32_t quality,
    lpb_timeline_frame_entry_v1* out_entries,
    uint32_t entries_capacity,
    uint32_t* out_count);

LPB_API lpb_result LPB_CALL lpb_extract_audio_waveform_v1(
    lpb_context* context,
    const char* input_video_path,
    uint32_t bucket_count,
    float* out_peaks,
    uint32_t peaks_capacity,
    uint32_t* out_count);

typedef struct lpb_edit_video_request_v1 {
    uint32_t struct_size;
    uint32_t api_version;
    int32_t target_container;
    int32_t target_codec;
    int32_t crf;
    int32_t rotation_degrees;
    uint32_t flip_horizontal;
    uint32_t remove_audio;
    uint32_t volume_percent;
    uint32_t prefer_hardware;
    int64_t trim_start_us;
    int64_t trim_end_us;
} lpb_edit_video_request_v1;

typedef struct lpb_edit_video_request_v2 {
    lpb_edit_video_request_v1 base;
    uint32_t fit_mode; /* 0 = ContainLetterbox, 1 = CoverCrop */
    uint32_t reserved;
} lpb_edit_video_request_v2;

typedef struct lpb_edit_video_result_v1 {
    uint32_t struct_size;
    uint32_t api_version;
    uint32_t width;
    uint32_t height;
    uint32_t has_audio;
    uint32_t used_hardware;
    uint64_t video_frames;
    uint64_t duration_us;
    char encoder_name[64];
} lpb_edit_video_result_v1;

typedef struct lpb_edit_image_request_v1 {
    uint32_t struct_size;
    uint32_t api_version;
    int32_t rotation_degrees;
    uint32_t flip_horizontal;
    uint32_t strip_gps;
    uint32_t strip_camera_model;
    int32_t quality;
    uint32_t reserved;
    char capture_datetime_exif[24];
} lpb_edit_image_request_v1;

LPB_API lpb_result LPB_CALL lpb_edit_video_v1(
    lpb_context* context,
    const char* input_video_path,
    const char* output_video_path,
    const lpb_edit_video_request_v1* request,
    lpb_edit_video_result_v1* out_result);

LPB_API lpb_result LPB_CALL lpb_edit_image_v1(
    lpb_context* context,
    const char* input_image_path,
    const char* output_image_path,
    const lpb_edit_image_request_v1* request);

typedef struct lpb_edit_video_frame_op_v1 {
    uint32_t struct_size;
    uint32_t kind;
    int32_t frame_index;
    uint32_t reserved;
    int64_t duration_us;
    const char* image_path_utf8;
} lpb_edit_video_frame_op_v1;

LPB_API lpb_result LPB_CALL lpb_edit_video_frames_v1(
    lpb_context* context,
    const char* input_video_path,
    const char* output_video_path,
    const lpb_edit_video_request_v1* request,
    const lpb_edit_video_frame_op_v1* ops,
    uint32_t op_count,
    lpb_edit_video_result_v1* out_result);

typedef struct lpb_encode_image_sequence_request_v1 {
    uint32_t struct_size;
    uint32_t api_version;
    uint32_t target_container;  /* LPB_VIDEO_CONTAINER_MP4 / LPB_VIDEO_CONTAINER_MOV */
    uint32_t target_codec;      /* LPB_VIDEO_CODEC_H264 / LPB_VIDEO_CODEC_HEVC */
    int32_t crf;
    uint32_t output_width;      /* 0 = infer from first image (clamped <= 2160, even) */
    uint32_t output_height;     /* 0 = infer from first image (clamped <= 2160, even) */
    uint32_t fit_mode;          /* 0 = ContainLetterbox, 1 = CoverCrop */
    int32_t rotation_degrees;   /* 0, 90, 180, 270 */
    uint32_t flip_horizontal;   /* 0 or 1 */
    uint32_t prefer_hardware;   /* 0 or 1 */
    uint32_t reserved;
} lpb_encode_image_sequence_request_v1;

typedef struct lpb_image_sequence_item_v1 {
    uint32_t struct_size;
    uint32_t reserved;
    int64_t duration_us;
    const char* image_path_utf8;
} lpb_image_sequence_item_v1;

LPB_API lpb_result LPB_CALL lpb_encode_image_sequence_v1(
    lpb_context* context,
    const char* output_video_path,
    const lpb_encode_image_sequence_request_v1* request,
    const lpb_image_sequence_item_v1* items,
    uint32_t item_count,
    lpb_edit_video_result_v1* out_result);

typedef struct lpb_encode_gif_request_v1 {
    uint32_t struct_size;
    uint32_t api_version;
    uint32_t output_width;      /* 0 = infer from first frame (clamped <= max_dimension) */
    uint32_t output_height;     /* 0 = infer from first frame */
    uint32_t max_dimension;     /* 0 = original (capped at 1920), or e.g. 720, 480 */
    uint32_t fit_mode;          /* 0 = ContainLetterbox, 1 = CoverCrop */
    int32_t rotation_degrees;   /* 0, 90, 180, 270 */
    uint32_t flip_horizontal;   /* 0 or 1 */
    uint32_t loop_count;        /* 0 = infinite loop, 1 = play once (no NETSCAPE2.0), N = N repeats */
    uint32_t dither;            /* 0 = nearest palette, 1 = Floyd-Steinberg dithering */
    uint32_t max_colors;        /* 0 or 256 -> 256 colors; clamped [16..256] */
    uint32_t reserved;
} lpb_encode_gif_request_v1;

typedef struct lpb_gif_frame_v1 {
    uint32_t struct_size;
    uint32_t width;             /* >0 if rgb24_pixels is provided; 0 if image_path_utf8 is used */
    uint32_t height;
    uint32_t stride;
    int64_t duration_us;        /* >= 20000us (2 centiseconds) */
    const char* image_path_utf8;
    const uint8_t* rgb24_pixels;
} lpb_gif_frame_v1;

LPB_API lpb_result LPB_CALL lpb_encode_gif_v1(
    lpb_context* context,
    const char* output_gif_path,
    const lpb_encode_gif_request_v1* request,
    const lpb_gif_frame_v1* frames,
    uint32_t frame_count);

LPB_API lpb_result LPB_CALL lpb_write_editor_movie_v2(
    lpb_context* context,
    const char* source_path,
    const char* output_path,
    const char* time,
    const char* location,
    uint32_t strip_camera_model);

#ifdef __cplusplus
}

static_assert(sizeof(lpb_heic_image_info) == 36, "lpb_heic_image_info size mismatch");
static_assert(offsetof(lpb_heic_image_info, nclx_primaries) == 24, "lpb_heic_image_info.nclx_primaries offset mismatch");
static_assert(offsetof(lpb_heic_image_info, has_alpha) == 30, "lpb_heic_image_info.has_alpha offset mismatch");
static_assert(sizeof(lpb_heic_primary_decode_info) == 40, "lpb_heic_primary_decode_info size mismatch");
static_assert(offsetof(lpb_heic_primary_decode_info, nclx_primaries) == 28, "lpb_heic_primary_decode_info.nclx_primaries offset mismatch");
static_assert(offsetof(lpb_heic_primary_decode_info, has_alpha) == 34, "lpb_heic_primary_decode_info.has_alpha offset mismatch");
static_assert(sizeof(lpb_heic_auxiliary_info) == 168, "lpb_heic_auxiliary_info size mismatch");
static_assert(offsetof(lpb_heic_auxiliary_info, nclx_primaries) == 28, "lpb_heic_auxiliary_info.nclx_primaries offset mismatch");
static_assert(offsetof(lpb_heic_auxiliary_info, auxiliary_type) == 38, "lpb_heic_auxiliary_info.auxiliary_type offset mismatch");
static_assert(sizeof(lpb_heic_encoded_images_info) == 28, "lpb_heic_encoded_images_info size mismatch");
static_assert(offsetof(lpb_heic_encoded_images_info, secondary_item_id) == 8, "lpb_heic_encoded_images_info.secondary_item_id offset mismatch");
static_assert(offsetof(lpb_heic_encoded_images_info, secondary_width) == 20, "lpb_heic_encoded_images_info.secondary_width offset mismatch");
static_assert(sizeof(lpb_gainmap_metadata_v1) == 176, "lpb_gainmap_metadata_v1 size mismatch");
static_assert(offsetof(lpb_gainmap_metadata_v1, gain_map_min) == 16, "lpb_gainmap_metadata_v1.gain_map_min offset mismatch");
static_assert(offsetof(lpb_gainmap_metadata_v1, apple_maker_note_33) == 160, "lpb_gainmap_metadata_v1.apple_maker_note_33 offset mismatch");
static_assert(sizeof(lpb_hdr_gainmap_conversion_request_v1) == 696, "lpb_hdr_gainmap_conversion_request_v1 size mismatch");
static_assert(offsetof(lpb_hdr_gainmap_conversion_request_v1, source_range) == 48, "lpb_hdr_gainmap_conversion_request_v1.source_range offset mismatch");
static_assert(offsetof(lpb_hdr_gainmap_conversion_request_v1, source_sha256) == 88, "lpb_hdr_gainmap_conversion_request_v1.source_sha256 offset mismatch");
static_assert(offsetof(lpb_hdr_gainmap_conversion_request_v1, stable_identity) == 184, "lpb_hdr_gainmap_conversion_request_v1.stable_identity offset mismatch");
static_assert(offsetof(lpb_hdr_gainmap_conversion_request_v1, relationship) == 632, "lpb_hdr_gainmap_conversion_request_v1.relationship offset mismatch");
static_assert(sizeof(lpb_hdr_gainmap_conversion_result_v1) == 1288, "lpb_hdr_gainmap_conversion_result_v1 size mismatch");
static_assert(offsetof(lpb_hdr_gainmap_conversion_result_v1, gainmap_range) == 40, "lpb_hdr_gainmap_conversion_result_v1.gainmap_range offset mismatch");
static_assert(offsetof(lpb_hdr_gainmap_conversion_result_v1, output_sha256) == 56, "lpb_hdr_gainmap_conversion_result_v1.output_sha256 offset mismatch");
static_assert(offsetof(lpb_hdr_gainmap_conversion_result_v1, hdr_capacity_min) == 120, "lpb_hdr_gainmap_conversion_result_v1.hdr_capacity_min offset mismatch");
static_assert(offsetof(lpb_hdr_gainmap_conversion_result_v1, gain_map_min) == 136, "lpb_hdr_gainmap_conversion_result_v1.gain_map_min offset mismatch");
static_assert(offsetof(lpb_hdr_gainmap_conversion_result_v1, gain_map_max) == 160, "lpb_hdr_gainmap_conversion_result_v1.gain_map_max offset mismatch");
static_assert(offsetof(lpb_hdr_gainmap_conversion_result_v1, gamma) == 184, "lpb_hdr_gainmap_conversion_result_v1.gamma offset mismatch");
static_assert(offsetof(lpb_hdr_gainmap_conversion_result_v1, offset_sdr) == 208, "lpb_hdr_gainmap_conversion_result_v1.offset_sdr offset mismatch");
static_assert(offsetof(lpb_hdr_gainmap_conversion_result_v1, offset_hdr) == 232, "lpb_hdr_gainmap_conversion_result_v1.offset_hdr offset mismatch");
static_assert(offsetof(lpb_hdr_gainmap_conversion_result_v1, transaction_token) == 256, "lpb_hdr_gainmap_conversion_result_v1.transaction_token offset mismatch");
static_assert(offsetof(lpb_hdr_gainmap_conversion_result_v1, staging_path) == 264, "lpb_hdr_gainmap_conversion_result_v1.staging_path offset mismatch");
static_assert(sizeof(lpb_extract_video_frame_request_v1) == 40, "lpb_extract_video_frame_request_v1 size mismatch");
static_assert(sizeof(lpb_extracted_frame_info_v1) == 48, "lpb_extracted_frame_info_v1 size mismatch");
static_assert(sizeof(lpb_timeline_frame_entry_v1) == 16, "lpb_timeline_frame_entry_v1 size mismatch");
static_assert(sizeof(lpb_edit_video_request_v1) == 56, "lpb_edit_video_request_v1 size mismatch");
static_assert(sizeof(lpb_edit_video_request_v2) == 64U, "lpb_edit_video_request_v2 size mismatch");
static_assert(offsetof(lpb_edit_video_request_v2, fit_mode) == 56U, "lpb_edit_video_request_v2.fit_mode offset mismatch");
static_assert(sizeof(lpb_edit_video_result_v1) == 104, "lpb_edit_video_result_v1 size mismatch");
static_assert(sizeof(lpb_edit_image_request_v1) == 56, "lpb_edit_image_request_v1 size mismatch");
static_assert(sizeof(lpb_edit_video_frame_op_v1) == 32, "lpb_edit_video_frame_op_v1 size mismatch");
static_assert(sizeof(lpb_encode_image_sequence_request_v1) == 48, "lpb_encode_image_sequence_request_v1 size mismatch");
static_assert(sizeof(lpb_image_sequence_item_v1) == 24, "lpb_image_sequence_item_v1 size mismatch");
static_assert(sizeof(lpb_encode_gif_request_v1) == 48, "lpb_encode_gif_request_v1 size mismatch");
static_assert(sizeof(lpb_gif_frame_v1) == 40, "lpb_gif_frame_v1 size mismatch");
#endif
