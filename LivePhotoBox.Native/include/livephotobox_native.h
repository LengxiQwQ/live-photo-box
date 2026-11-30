#ifndef LIVEPHOTOBOX_NATIVE_H
#define LIVEPHOTOBOX_NATIVE_H

#include <stddef.h>
#include <stdint.h>

#if defined(_WIN32)
#define LPB_CALL __cdecl
#if defined(LPB_NATIVE_BUILD)
#define LPB_API __declspec(dllexport)
#else
#define LPB_API __declspec(dllimport)
#endif
#else
#define LPB_CALL
#define LPB_API
#endif

#ifdef __cplusplus
extern "C" {
#endif

/* ABI20 adds read-only sealed-candidate access; existing POD layouts are unchanged. */
#define LPB_NATIVE_ABI_VERSION 20u

typedef struct lpb_context lpb_context;
typedef struct lpb_extraction_plan lpb_extraction_plan;
typedef struct lpb_cleanup_plan lpb_cleanup_plan;
typedef struct lpb_confirmed_residue lpb_confirmed_residue;

/* Additive diagnostic v1. Existing result values and public POD layouts stay
 * unchanged. Reasons are machine data; text remains display-only. */
typedef enum lpb_failure_reason_v1 {
    LPB_FAILURE_NONE = 0, LPB_FAILURE_AUTHORITY = 1, LPB_FAILURE_REPLAY = 2,
    LPB_FAILURE_INVALID_FACTS = 3, LPB_FAILURE_SOURCE_RANGE = 4, LPB_FAILURE_SOURCE_CHANGED = 5,
    LPB_FAILURE_CANCELLED = 6, LPB_FAILURE_DISK_FULL = 7, LPB_FAILURE_OUTPUT_WRITE = 8,
    LPB_FAILURE_OUTPUT_PUBLISH = 9, LPB_FAILURE_UNSUPPORTED = 10, LPB_FAILURE_ALIAS = 11,
    LPB_FAILURE_CLEANUP = 12, LPB_FAILURE_INTERNAL = 13
} lpb_failure_reason_v1;

typedef struct lpb_failure_diagnostic_v1 {
    uint32_t struct_size, version;
    lpb_failure_reason_v1 reason, original_reason;
    uint32_t system_error, reserved;
} lpb_failure_diagnostic_v1;

LPB_API int32_t LPB_CALL lpb_get_failure_diagnostic_v1(lpb_context*, lpb_failure_diagnostic_v1*);

typedef enum lpb_result
{
    LPB_RESULT_OK = 0,
    LPB_RESULT_INVALID_ARGUMENT = 1,
    LPB_RESULT_ABI_MISMATCH = 2,
    LPB_RESULT_CANCELLED = 3,
    LPB_RESULT_BUFFER_TOO_SMALL = 4,
    LPB_RESULT_INTERNAL_ERROR = 5,
    /* Typed extraction authority/status failures.  These values are appended
       to preserve the existing result-code meanings. */
    LPB_RESULT_AUTHORITY_VIOLATION = 6,
    LPB_RESULT_PLAN_REPLAYED = 7,
    LPB_RESULT_SOURCE_CHANGED = 8,
    LPB_RESULT_UNSUPPORTED = 9
} lpb_result;

typedef enum lpb_inspection_failure_category
{
    LPB_INSPECTION_FAILURE_NONE = 0,
    LPB_INSPECTION_FAILURE_UNSUPPORTED = 1,
    LPB_INSPECTION_FAILURE_AMBIGUOUS = 2,
    LPB_INSPECTION_FAILURE_MALFORMED = 3,
    LPB_INSPECTION_FAILURE_INVALID_ARGUMENT = 4,
    LPB_INSPECTION_FAILURE_IO = 5
} lpb_inspection_failure_category;

typedef enum lpb_inspection_stage
{
    LPB_INSPECTION_STAGE_NONE = 0,
    LPB_INSPECTION_STAGE_READ = 1,
    LPB_INSPECTION_STAGE_CONTAINER = 2,
    LPB_INSPECTION_STAGE_METADATA = 3,
    LPB_INSPECTION_STAGE_PROTOCOL = 4,
    LPB_INSPECTION_STAGE_PAIRING = 5
} lpb_inspection_stage;

typedef struct lpb_inspection_status
{
    uint32_t struct_size;
    lpb_inspection_failure_category category;
    lpb_inspection_stage stage;
    uint64_t capability;
} lpb_inspection_status;

typedef enum lpb_log_level
{
    LPB_LOG_TRACE = 0,
    LPB_LOG_DEBUG = 1,
    LPB_LOG_INFO = 2,
    LPB_LOG_WARNING = 3,
    LPB_LOG_ERROR = 4
} lpb_log_level;

typedef void(LPB_CALL* lpb_log_callback)(
    void* user_data,
    lpb_log_level level,
    const char* utf8_message,
    size_t message_length);

typedef int32_t(LPB_CALL* lpb_cancel_callback)(void* user_data);

typedef struct lpb_context_options
{
    uint32_t struct_size;
    uint32_t abi_version;
    lpb_log_callback log_callback;
    lpb_cancel_callback cancel_callback;
    void* user_data;
} lpb_context_options;

typedef struct lpb_runtime_info
{
    uint32_t struct_size;
    uint32_t abi_version;
    uint64_t capabilities;
} lpb_runtime_info;

/* Runtime identity is intentionally narrower than P5's ExecutionRecord. It
 * reports only the runtime capability owner and the factual selected path;
 * transform, preservation and quality outcomes remain P5 responsibilities. */
typedef enum lpb_runtime_operation_class
{
    LPB_RUNTIME_OPERATION_UNKNOWN = 0,
    LPB_RUNTIME_OPERATION_JPEG_CODEC = 1,
    LPB_RUNTIME_OPERATION_HEIC_CODEC = 2,
    LPB_RUNTIME_OPERATION_VIDEO_REMUX = 3,
    LPB_RUNTIME_OPERATION_VIDEO_TRANSCODE_SDR_H264 = 4,
    LPB_RUNTIME_OPERATION_VIDEO_TRANSCODE_SDR_HEVC = 5,
    LPB_RUNTIME_OPERATION_VIDEO_TRANSCODE_HDR_10BIT = 6
} lpb_runtime_operation_class;

typedef enum lpb_runtime_backend_kind
{
    LPB_RUNTIME_BACKEND_UNKNOWN = 0,
    LPB_RUNTIME_BACKEND_LIBJPEG_TURBO = 1,
    LPB_RUNTIME_BACKEND_LIBHEIF = 2,
    LPB_RUNTIME_BACKEND_PROJECT_ISOBMFF = 3,
    LPB_RUNTIME_BACKEND_WINDOWS_MEDIA_FOUNDATION = 4,
    /* Reserved for the frozen P5 dependency decision.  It is never reported
     * as available until it is linked and packaged by the production runtime. */
    LPB_RUNTIME_BACKEND_MINIMAL_LIBAV = 5
} lpb_runtime_backend_kind;

typedef enum lpb_runtime_codec_kind
{
    LPB_RUNTIME_CODEC_UNKNOWN = 0,
    LPB_RUNTIME_CODEC_JPEG = 1,
    LPB_RUNTIME_CODEC_HEIC_HEVC = 2,
    LPB_RUNTIME_CODEC_H264 = 3,
    LPB_RUNTIME_CODEC_HEVC = 4
} lpb_runtime_codec_kind;

typedef struct lpb_runtime_capability_identity
{
    uint32_t struct_size;
    lpb_runtime_operation_class operation;
    lpb_runtime_backend_kind backend;
    lpb_runtime_codec_kind codec;
    int32_t is_available;
    /* Numeric values intentionally match lpb_video_hardware_mode, which is
     * declared with the video operation ABI below. */
    int32_t hardware_mode;
    int32_t fallback_occurred;
    char backend_version[96];
    char fallback_reason[128];
} lpb_runtime_capability_identity;

enum lpb_capability
{
    LPB_CAPABILITY_FOUNDATION = 1ull << 0,
    LPB_CAPABILITY_GOOGLE_V1 = 1ull << 8,
    LPB_CAPABILITY_GOOGLE_V2 = 1ull << 9,
    LPB_CAPABILITY_OPPO = 1ull << 10,
    LPB_CAPABILITY_VIVO_X300 = 1ull << 11,
    LPB_CAPABILITY_VIVO_LEGACY = 1ull << 12,
    LPB_CAPABILITY_HUAWEI_HONOR = 1ull << 13,
    LPB_CAPABILITY_SAMSUNG_JPEG = 1ull << 14,
    LPB_CAPABILITY_SAMSUNG_HEIC = 1ull << 15,
    LPB_CAPABILITY_APPLE = 1ull << 16,
    /* R4: libjpeg-turbo is present behind project-owned Native contracts. */
    LPB_CAPABILITY_JPEG_BACKEND = 1ull << 17,
    /* R5: libheif is the generic HEIC codec gateway; project code retains
     * HEIF item/reference/vendor semantics. */
    LPB_CAPABILITY_HEIC_BACKEND = 1ull << 18,
    LPB_CAPABILITY_HEVC_DECODER = 1ull << 19,
    LPB_CAPABILITY_HEVC_ENCODER = 1ull << 20,
    LPB_CAPABILITY_HDR_PIXEL_SURFACE = 1ull << 21,
    /* R5 closeout: libheif/x265 can stage a primary and a second coded image
     * for project-owned auxiliary structural assembly. */
    LPB_CAPABILITY_HEIC_SECONDARY_IMAGE_ENCODER = 1ull << 22,
    /* Complete typed historical Original JPEG file inventory and guarded
     * transport. This low-level fact is not product/device protocol support. */
    LPB_CAPABILITY_HEIF_ORIGINAL_FILE_RESOURCE = 1ull << 23
};

LPB_API uint32_t LPB_CALL lpb_get_abi_version(void);
LPB_API const char* LPB_CALL lpb_get_version(void);
/* R4 codec identity. This is a project-owned diagnostic string, not a
 * libjpeg-turbo type or API contract. */
LPB_API const char* LPB_CALL lpb_get_jpeg_backend_version(void);
/* R5 codec identity. This is project-owned diagnostics, never a libheif ABI. */
LPB_API const char* LPB_CALL lpb_get_heic_backend_version(void);

LPB_API lpb_result LPB_CALL lpb_create_context(
    const lpb_context_options* options,
    lpb_context** context);

LPB_API void LPB_CALL lpb_destroy_context(lpb_context* context);

LPB_API lpb_result LPB_CALL lpb_get_runtime_info(
    lpb_context* context,
    lpb_runtime_info* info);

/* Queries a currently packaged runtime capability.  No operation is run and
 * unavailable means exactly that: callers must not infer a retry path. */
LPB_API lpb_result LPB_CALL lpb_get_runtime_capability_identity(
    lpb_context* context,
    lpb_runtime_operation_class operation,
    lpb_runtime_capability_identity* identity);

LPB_API lpb_result LPB_CALL lpb_context_check_cancelled(lpb_context* context);

LPB_API lpb_result LPB_CALL lpb_get_last_error(
    lpb_context* context,
    char* utf8_buffer,
    size_t buffer_size,
    size_t* required_size);

LPB_API lpb_result LPB_CALL lpb_get_last_inspection_status(
    lpb_context* context,
    lpb_inspection_status* status);

/*
 * Builds a vivo <= X200 JPEG payload from the complete UTF-8 `vivo{...}` JSON.
 * When replace_existing is non-zero, the last existing vivo tail within the
 * final 2 MiB is removed before the new tail is appended.
 */
LPB_API lpb_result LPB_CALL lpb_vivo_rewrite_image_metadata(
    lpb_context* context,
    const uint8_t* input,
    size_t input_size,
    const uint8_t* vivo_json,
    size_t vivo_json_size,
    int32_t replace_existing,
    uint8_t* output,
    size_t output_size,
    size_t* required_size);

/*
 * Replaces top-level vivoMediaExtInfo uuid boxes and appends the new vivo
 * metadata box, preserving the Legacy writer's stco/co64 adjustment behavior.
 */
LPB_API lpb_result LPB_CALL lpb_vivo_rewrite_video_metadata(
    lpb_context* context,
    const uint8_t* input,
    size_t input_size,
    const uint8_t* vivo_json,
    size_t vivo_json_size,
    uint8_t* output,
    size_t output_size,
    size_t* required_size);

/*
 * Builds the 60-byte HUAWEI Moving Photo tail marker.
 * prefix should be null-terminated (e.g. "v6_f").
 */
LPB_API lpb_result LPB_CALL lpb_huawei_build_tail(
    lpb_context* context,
    int32_t cover_frame,
    int32_t total_frames,
    uint64_t mp4_size,
    int32_t original_cover_ms,
    int32_t original_duration_ms,
    const char* prefix,
    uint8_t* output,
    size_t output_size,
    size_t* required_size);

/*
 * Patches a HEIC file's ftyp box to include the "tmap" compatible brand.
 * Modifies the data in-place. Requires at least 16 bytes.
 */
LPB_API lpb_result LPB_CALL lpb_huawei_patch_heic_ftyp(
    lpb_context* context,
    uint8_t* data,
    size_t data_size);

/*
 * Patches an MP4 file's ftyp brand and (c)too atom in-place for Huawei compatibility.
 * Modifies the data in-place without changing the size or offsets.
 */
LPB_API lpb_result LPB_CALL lpb_huawei_patch_mp4(
    lpb_context* context,
    uint8_t* data,
    size_t data_size);

/*
 * Locates the exact byte offset and length of an Exif item in a HEIF file's ISO-BMFF container.
 */
LPB_API lpb_result LPB_CALL lpb_heif_locate_exif_item(
    lpb_context* context,
    const uint8_t* input,
    size_t input_size,
    uint64_t* out_offset,
    uint64_t* out_length);

/*
 * Locates the exact byte offset and length of an XMP item in a HEIF file's ISO-BMFF container.
 * XMP items are identified by item_type 'mime' with content_type 'application/rdf+xml'.
 */
LPB_API lpb_result LPB_CALL lpb_heif_locate_xmp_item(
    lpb_context* context,
    const uint8_t* input,
    size_t input_size,
    uint64_t* out_offset,
    uint64_t* out_length);

LPB_API lpb_result LPB_CALL lpb_samsung_sef_parse(
    lpb_context* context,
    const uint8_t* input,
    size_t input_size,
    uint64_t* out_video_offset,
    uint64_t* out_video_size);

LPB_API int32_t LPB_CALL lpb_samsung_sef_has_tag(
    const uint8_t* input,
    size_t input_size,
    uint16_t target_marker);

/*
 * Builds a complete Samsung SEF trailer for appending after image data.
 * JPEG: returns [tag_data | SEFH/SEFT].
 * HEIC: returns [mpvd box containing video + sefd box with tag_data + SEFH/SEFT].
 * video_data: raw MP4 video bytes.
 * is_heic: non-zero for HEIC output, zero for JPEG.
 * image_size: retained for ABI compatibility; HEIC mpv2 offsets are relative
 * to the emitted mpvd box and therefore start at byte 8.
 */
LPB_API lpb_result LPB_CALL lpb_samsung_sef_build_trailer(
    lpb_context* context,
    const uint8_t* video_data,
    size_t video_size,
    int32_t is_heic,
    uint64_t image_size,
    uint8_t* output,
    size_t output_size,
    size_t* out_written);

LPB_API lpb_result LPB_CALL lpb_mp4_strip_uuid_box(
    lpb_context* context,
    const uint8_t* input,
    size_t input_size,
    const uint8_t* user_type_16,
    uint8_t* output,
    size_t output_size,
    size_t* out_written);

LPB_API lpb_result LPB_CALL lpb_mp4_strip_stsd_tracks(
    lpb_context* context,
    const uint8_t* input,
    size_t input_size,
    const char** key_fragments,
    size_t fragment_count,
    uint8_t* output,
    size_t output_size,
    size_t* out_written);

LPB_API lpb_result LPB_CALL lpb_mp4_strip_mdta_keys(
    lpb_context* context,
    const uint8_t* input,
    size_t input_size,
    const char** name_starts,
    size_t name_starts_count,
    const char** name_contains,
    size_t name_contains_count,
    const char** value_contains,
    size_t value_contains_count,
    uint8_t* output,
    size_t output_size,
    size_t* out_written);

LPB_API lpb_result LPB_CALL lpb_jpeg_inject_xmp(
    lpb_context* context,
    const uint8_t* input,
    size_t input_size,
    const uint8_t* xmp_xml,
    size_t xmp_xml_size,
    uint8_t* output,
    size_t output_size,
    size_t* out_written);

/*
 * Strips Apple Live Photo proprietary EXIF MakerNote entries (e.g. 0x0011, 0x0017, 0x002b)
 * in-place for both JPEG and HEIC files.
 * Returns LPB_RESULT_OK on success or if MakerNote does not exist.
 */
LPB_API lpb_result LPB_CALL lpb_apple_strip_live_photo_entries(
    lpb_context* context,
    uint8_t* data,
    size_t data_size);

/*
 * Selectively strips Apple Live Photo proprietary EXIF MakerNote entries (e.g. 0x0011, 0x0017, 0x0025, 0x002b)
 * in-place for both JPEG and HEIC files according to the supplied authorized_tags array.
 * Only tags present in authorized_tags are stripped; all other MakerNote tags are strictly preserved.
 * The stripped tags are returned in out_stripped_tags up to max_stripped_tags, and out_stripped_count
 * receives the total number of stripped tags.
 */
LPB_API lpb_result LPB_CALL lpb_apple_strip_live_photo_entries_selective(
    lpb_context* context,
    uint8_t* data,
    size_t data_size,
    const uint16_t* authorized_tags,
    size_t authorized_count,
    uint16_t* out_stripped_tags,
    size_t max_stripped_tags,
    size_t* out_stripped_count);

/*
 * Overwrites the Apple MakerNote in-place with a minimal 70-byte block containing
 * the provided content_id (UUID). Used during merge/split if MakerNote already exists.
 */
LPB_API lpb_result LPB_CALL lpb_apple_write_content_identifier(
    lpb_context* context,
    uint8_t* data,
    size_t data_size,
    const char* content_id);

/*
 * Injects a constructed MakerNote into a JPEG's APP1 Exif segment.
 * Adjusts all TIFF/ExifIFD pointers internally.
 */
LPB_API lpb_result LPB_CALL lpb_apple_inject_makernote_jpeg(
    lpb_context* context,
    const uint8_t* input,
    size_t input_size,
    const uint8_t* makernote,
    size_t makernote_size,
    uint8_t* output,
    size_t output_size,
    size_t* out_written);

/*
 * Injects a constructed MakerNote into a HEIC file's Exif item.
 * If the new Exif data is larger than the original item's extent, it relocates
 * the Exif item payload to the end of the mdat box.
 */
LPB_API lpb_result LPB_CALL lpb_apple_inject_makernote_heic(
    lpb_context* context,
    const uint8_t* input,
    size_t input_size,
    const uint8_t* makernote,
    size_t makernote_size,
    uint8_t* output,
    size_t output_size,
    size_t* out_written);

/**
 * Appends Apple mebx/ContentDescribes metadata tracks to an MP4/QuickTime file.
 */
LPB_API lpb_result LPB_CALL lpb_apple_append_mebx_tracks(
    lpb_context* context,
    const uint8_t* data, size_t data_size,
    double cover_seconds,
    uint8_t* output, size_t output_size, size_t* out_written);

/*
 * Appends Apple mebx/ContentDescribes metadata tracks and a QuickTime
 * ContentIdentifier metadata item to an MP4/QuickTime file.
 */
LPB_API lpb_result LPB_CALL lpb_apple_append_mebx_tracks_with_content_identifier(
    lpb_context* context,
    const uint8_t* data, size_t data_size,
    double cover_seconds,
    const char* content_id,
    uint8_t* output, size_t output_size, size_t* out_written);

/* ========================================================================= */
/* Phase 02A: Media Inspection, Extraction, and Native Media Conversion      */
/* ========================================================================= */

typedef enum lpb_image_container
{
    LPB_IMAGE_CONTAINER_UNKNOWN = 0,
    LPB_IMAGE_CONTAINER_JPEG = 1,
    LPB_IMAGE_CONTAINER_HEIC = 2
} lpb_image_container;

/* Native codec facts only: item graph, Exif/XMP placement and vendor semantics
 * remain the responsibility of the project HEIF structural engine. */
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

typedef struct lpb_media_range
{
    uint64_t offset;
    uint64_t length;
} lpb_media_range;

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

typedef enum lpb_video_container
{
    LPB_VIDEO_CONTAINER_UNKNOWN = 0,
    LPB_VIDEO_CONTAINER_MP4 = 1,
    LPB_VIDEO_CONTAINER_MOV = 2
} lpb_video_container;

typedef enum lpb_video_codec
{
    LPB_VIDEO_CODEC_UNKNOWN = 0,
    LPB_VIDEO_CODEC_COPY = 1,
    LPB_VIDEO_CODEC_H264 = 2,
    LPB_VIDEO_CODEC_HEVC = 3
} lpb_video_codec;

typedef enum lpb_source_protocol
{
    LPB_SOURCE_PROTOCOL_UNKNOWN = 0,
    LPB_SOURCE_PROTOCOL_NON_LIVE = 1,
    LPB_SOURCE_PROTOCOL_GOOGLE_MICRO_VIDEO_V1 = 2,
    LPB_SOURCE_PROTOCOL_GOOGLE_MOTION_PHOTO_V2 = 3,
    LPB_SOURCE_PROTOCOL_OPPO_LIVE_PHOTO = 4,
    LPB_SOURCE_PROTOCOL_VIVO_X300 = 5,
    LPB_SOURCE_PROTOCOL_VIVO_LEGACY_DUAL = 6,
    LPB_SOURCE_PROTOCOL_SAMSUNG_JPEG = 7,
    LPB_SOURCE_PROTOCOL_SAMSUNG_HEIC = 8,
    LPB_SOURCE_PROTOCOL_HUAWEI_MOVING_PHOTO = 9,
    LPB_SOURCE_PROTOCOL_HONOR_MOVING_PHOTO = 10,
    LPB_SOURCE_PROTOCOL_APPLE_LIVE_PHOTO = 11
} lpb_source_protocol;

/*
 * Enumerates all structurally located HEIF XMP item ranges.  A HEIF may
 * contain several RDF items; callers must inspect the returned packets and
 * select a unique protocol-authoritative one rather than assuming iinf order.
 */
LPB_API lpb_result LPB_CALL lpb_heif_enumerate_xmp_items(
    lpb_context* context,
    const uint8_t* input,
    size_t input_size,
    lpb_media_range* output_items,
    size_t output_capacity,
    size_t* output_count);

typedef struct lpb_image_item_facts
{
    uint32_t struct_size;
    int32_t is_present;
    lpb_image_container container;
    uint32_t width;
    uint32_t height;
    lpb_media_range file_range;
} lpb_image_item_facts;

typedef struct lpb_video_item_facts
{
    uint32_t struct_size;
    int32_t is_present;
    lpb_video_container container;
    lpb_video_codec codec;
    uint32_t width;
    uint32_t height;
    int32_t rotation_degrees;
    double duration_seconds;
    double fps;
    int32_t has_audio;
    lpb_media_range file_range;
    int32_t source_index;
} lpb_video_item_facts;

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
    LPB_VIDEO_HARDWARE_UNKNOWN = 2
} lpb_video_hardware_mode;

typedef struct lpb_video_backend_diagnostics
{
    uint32_t struct_size;
    lpb_video_backend_kind backend;
    lpb_video_hardware_mode hardware_mode;
    int32_t hardware_fallback_occurred;
    char selected_encoder[64];
    char fallback_reason[128];
} lpb_video_backend_diagnostics;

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
    uint32_t reserved; // v3 only: bit 0 retains stabilization margins; bit 1 encodes all intra frames for independently decodable targets.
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

typedef struct lpb_gainmap_item_facts
{
    uint32_t struct_size;
    int32_t is_present;
    lpb_image_container container;
    int32_t representation;
    int32_t ownership;
    int32_t owner_artifact_role;
    uint32_t auxiliary_index;
    uint32_t item_id;
    lpb_media_range file_range;
    char relationship[64];
} lpb_gainmap_item_facts;

/* A GainMap fact must point at exactly one entry in source_media_facts. */
#define LPB_AUXILIARY_INDEX_NONE UINT32_MAX

typedef enum lpb_auxiliary_representation { LPB_AUX_REPRESENTATION_EMBEDDED = 0, LPB_AUX_REPRESENTATION_DETACHED = 1, LPB_AUX_REPRESENTATION_MATERIALIZED = 2 } lpb_auxiliary_representation;
typedef enum lpb_auxiliary_ownership { LPB_AUX_OWNER_PRIMARY = 0, LPB_AUX_OWNER_AUXILIARY = 1 } lpb_auxiliary_ownership;
typedef enum lpb_auxiliary_codec { LPB_AUX_CODEC_UNKNOWN = 0, LPB_AUX_CODEC_JPEG = 1, LPB_AUX_CODEC_HEVC = 2, LPB_AUX_CODEC_H264 = 3, LPB_AUX_CODEC_COPY = 4 } lpb_auxiliary_codec;
typedef enum lpb_preservation_carrier_kind { LPB_PRESERVATION_CARRIER_UNKNOWN = 0, LPB_PRESERVATION_CARRIER_SAMSUNG_SEF = 1, LPB_PRESERVATION_CARRIER_PROTOCOL_TRAILER = 2, LPB_PRESERVATION_CARRIER_CONTAINER_METADATA = 3, LPB_PRESERVATION_CARRIER_OPAQUE_FRAGMENT = 4 } lpb_preservation_carrier_kind;

#define LPB_HEIF_MAX_DEPENDENCIES 64u
#define LPB_HEIF_GRAPH_COMPLETE 0x00000001u
#define LPB_HEIF_GRAPH_DERIVED 0x00000002u
#define LPB_HEIF_GRAPH_SUPPORTED_DERIVED 0x00000004u

typedef struct lpb_auxiliary_item_facts
{
    uint32_t struct_size;
    int32_t is_present;
    lpb_image_container container;
    lpb_auxiliary_representation representation;
    lpb_auxiliary_ownership ownership;
    uint32_t item_id;
    lpb_media_range file_range;
    char relationship[64];
    lpb_auxiliary_codec codec;
    int32_t source_index;
    uint8_t sha256[32];
    char stable_identity[96];
    char owner_identity[96];
    char semantic[64];
    /* HEIF graph facts are appended to preserve the ABI-v5 prefix.  A
       descriptor range is not a standalone artifact; dependencies carry the
       complete derived/grid item graph needed for truthful representation. */
    char item_type[8];
    uint32_t graph_flags;
    uint32_t dependency_count;
    uint32_t dependency_item_ids[LPB_HEIF_MAX_DEPENDENCIES];
    uint64_t dependency_offsets[LPB_HEIF_MAX_DEPENDENCIES];
    uint64_t dependency_lengths[LPB_HEIF_MAX_DEPENDENCIES];
    char dependency_item_types[LPB_HEIF_MAX_DEPENDENCIES][8];
} lpb_auxiliary_item_facts;

typedef struct lpb_preservation_carrier_facts
{
    uint32_t struct_size;
    int32_t is_present;
    lpb_preservation_carrier_kind kind;
    int32_t source_index;
    int32_t artifact_role;
    lpb_image_container container;
    lpb_auxiliary_codec codec;
    lpb_media_range file_range;
    uint8_t sha256[32];
    char stable_identity[96];
    char owner_identity[96];
    char relationship[96];
    char semantic[96];
} lpb_preservation_carrier_facts;

typedef struct lpb_timing_facts
{
    uint32_t struct_size;
    int64_t cover_timestamp_us;
    int64_t primary_timestamp_us;
    int32_t cover_frame_index;
    int32_t total_frames;
} lpb_timing_facts;

typedef struct lpb_source_media_facts
{
    uint32_t struct_size;
    lpb_source_protocol protocol;
    lpb_image_item_facts primary_image;
    lpb_video_item_facts motion_video;
    lpb_gainmap_item_facts gain_map;
    lpb_timing_facts timing;
    /* Validated source-only bytes after the extracted media ranges.  This is
       zero for formats without a protocol tail. */
    lpb_media_range protocol_tail_range;
    char pairing_identifier[128];
    uint8_t primary_sha256[32];
    uint8_t secondary_sha256[32];
    int32_t has_secondary_source;
    uint32_t auxiliary_count;
    lpb_auxiliary_item_facts auxiliary_items[8];
    uint32_t preservation_carrier_count;
    lpb_preservation_carrier_facts preservation_carriers[8];
} lpb_source_media_facts;

/* Enumerates all HEIF auxiliary items that are formally related to the
   primary item through the item-reference graph.  A zero-capacity call is a
   count query.  No magic-byte/string scan is used as an authority. */
LPB_API lpb_result LPB_CALL lpb_heif_enumerate_auxiliary_items(
    lpb_context* context,
    const uint8_t* input,
    size_t input_size,
    lpb_auxiliary_item_facts* output_items,
    size_t output_capacity,
    size_t* output_count);

/*
 * High-level Native inspection of source media files.
 * Performs deep container parsing (JPEG APP segments, ISOBMFF box trees,
 * SEF trailers, MakerNotes, XMP) in memory/file streams to identify
 * protocol and calculate exact, non-overlapping media ranges.
 */
LPB_API lpb_result LPB_CALL lpb_inspect_media(
    lpb_context* context,
    const char* primary_path,
    const char* secondary_path,
    lpb_source_media_facts* out_facts);

/*
 * Inspector-issued extraction authority.  The returned handle is owned by
 * `context`, contains the complete confirmed facts and source identities, and
 * is single-use.  It cannot be constructed by a managed caller.
 */
LPB_API lpb_result LPB_CALL lpb_inspect_media_with_plan(
    lpb_context* context,
    const char* primary_path,
    const char* secondary_path,
    lpb_source_media_facts* out_facts,
    lpb_extraction_plan** out_plan,
    lpb_confirmed_residue* out_residues,
    size_t residues_capacity,
    size_t* out_residues_count,
    uint64_t* out_plan_generation);
// Independent image (1) or video with already-neutral primary (2). Same opaque authority gates.
LPB_API lpb_result LPB_CALL lpb_inspect_component_with_plan_v1(
    lpb_context* context,
    uint32_t component,
    const char* primary_path,
    const char* secondary_path,
    lpb_source_media_facts* out_facts,
    lpb_extraction_plan** out_plan,
    lpb_confirmed_residue* out_residues,
    size_t residues_capacity,
    size_t* out_residues_count,
    uint64_t* out_plan_generation);

/* Claims an Inspector-issued plan before managed preflight begins.  The
   generation is returned at issuance and is part of the authority binding;
   callers cannot manufacture a valid generation for another token. */
LPB_API lpb_result LPB_CALL lpb_claim_extraction_plan(
    lpb_context* context,
    lpb_extraction_plan* plan,
    uint64_t generation);

/* Completes a managed extraction attempt.  This is also used when managed
   preflight or cancellation fails after the plan has already been claimed. */
LPB_API lpb_result LPB_CALL lpb_finish_extraction_plan(
    lpb_context* context,
    lpb_extraction_plan* plan,
    uint64_t generation);

/* Releases an Inspector-issued plan.  Releasing an already released plan is
   idempotent while its issuing context remains alive. */
LPB_API lpb_result LPB_CALL lpb_release_extraction_plan(
    lpb_context* context,
    lpb_extraction_plan* plan);

/*
 * Legacy caller-facts extraction ABI retained for binary compatibility only.
 * It always returns LPB_RESULT_AUTHORITY_VIOLATION; production extraction must
 * use lpb_extract_media_with_plan below.
 */
LPB_API lpb_result LPB_CALL lpb_extract_media(
    lpb_context* context,
    const char* primary_path,
    const char* secondary_path,
    const lpb_source_media_facts* facts,
    const char* output_image_path,
    const char* output_video_path,
    const char* output_gainmap_path);

/* Production extraction entry point.  The plan is the sole source of
   extraction facts and is consumed exactly once. */
LPB_API lpb_result LPB_CALL lpb_extract_media_with_plan(
    lpb_context* context,
    lpb_extraction_plan* plan,
    const char* primary_path,
    const char* secondary_path,
    const char* output_image_path,
    const char* output_video_path,
    const char* output_gainmap_path);

/* Extended production extraction entry point.  Each output descriptor names
   one Inspector-confirmed auxiliary item that is being materialized.  The
   descriptor is only a binding for an existing plan fact; it cannot create
   authority or change the source relationship graph. */
typedef struct lpb_extraction_output
{
    uint32_t struct_size;
    uint32_t auxiliary_index;
    const char* output_path;
} lpb_extraction_output;

LPB_API lpb_result LPB_CALL lpb_extract_media_with_plan_outputs(
    lpb_context* context,
    lpb_extraction_plan* plan,
    const char* primary_path,
    const char* secondary_path,
    const char* output_image_path,
    const char* output_video_path,
    const char* output_gainmap_path,
    const lpb_extraction_output* auxiliary_outputs,
    size_t auxiliary_output_count);

/* Authority-preserving extraction entry point used by the P2 -> P3 handoff.
 * cleanup_source_path is an optional full, byte-exact copy of the primary
 * source container.  When supplied it is created and published by the same
 * handle-owned transaction as the semantic media artifacts, so later cleanup
 * never has to infer ownership by reopening a path. */
LPB_API lpb_result LPB_CALL lpb_extract_media_with_plan_outputs_v2(
    lpb_context* context,
    lpb_extraction_plan* plan,
    const char* primary_path,
    const char* secondary_path,
    const char* output_image_path,
    const char* output_video_path,
    const char* output_gainmap_path,
    const char* cleanup_source_path,
    const lpb_extraction_output* auxiliary_outputs,
    size_t auxiliary_output_count);

/* Additive ordinary metadata handoff. Binds an existing Inspector-owned
 * preservation carrier, never caller ranges. Old extraction entrypoints
 * reject unrepresented ordinary records. All outputs share the same
 * source leases, one-shot plan, creator identities and rollback transaction. */
typedef struct lpb_carrier_extraction_output_v1 {
    uint32_t struct_size,version,carrier_index,reserved;
    const char* output_path;
} lpb_carrier_extraction_output_v1;
LPB_API lpb_result LPB_CALL lpb_extract_media_with_plan_outputs_v3(
    lpb_context*,lpb_extraction_plan*,const char* primary_path,const char* secondary_path,
    const char* output_image_path,const char* output_video_path,const char* output_gainmap_path,
    const char* cleanup_source_path,const lpb_extraction_output*,size_t auxiliary_output_count,
    const lpb_carrier_extraction_output_v1*,size_t carrier_output_count);

/* Rolls back only file objects whose identity was captured by Native while
 * the extraction transaction still owned their handles.  A different object
 * at the same path, even with identical bytes, is never deleted. */
LPB_API lpb_result LPB_CALL lpb_rollback_extraction_outputs(
    lpb_context* context,
    lpb_extraction_plan* plan,
    uint64_t generation);

/* Revalidates every published extraction artifact against the object identity
 * Native captured before closing its transaction handles. */
LPB_API lpb_result LPB_CALL lpb_verify_extraction_outputs(
    lpb_context* context,
    lpb_extraction_plan* plan,
    uint64_t generation);

/* Commits a successfully verified extraction.  Commit closes the
 * transaction-owned rollback handles without deleting the published files;
 * after this call the caller owns the output artifacts. */
LPB_API lpb_result LPB_CALL lpb_commit_extraction_outputs(
    lpb_context* context,
    lpb_extraction_plan* plan,
    uint64_t generation);

#if defined(LPB_NATIVE_TEST_HARNESS)
/* Test-harness-only resource accounting. These declarations are intentionally
   absent from production builds and are never part of the production export
   surface. The post-destruction queries use only an archived context id and
   integer token, never a freed native pointer. */
typedef struct lpb_test_plan_accounting
{
    uint64_t context_id;
    uint64_t issued;
    uint64_t claimed;
    uint64_t consumed;
    uint64_t released;
    uint64_t live_plan_count;
    uint64_t registry_record_count;
    uint64_t released_on_context_destroy;
    uint32_t context_destroyed;
    uint32_t reserved;
} lpb_test_plan_accounting;

LPB_API uint64_t LPB_CALL lpb_test_get_context_id(lpb_context* context);
LPB_API lpb_result LPB_CALL lpb_test_set_cleaner_publish_fault(
    lpb_context* context,
    int32_t swap_temp_source_before_publish,
    int32_t target_artifact_role);
LPB_API lpb_result LPB_CALL lpb_test_get_cleaner_publish_fault(
    lpb_context* context,
    int32_t* out_last_triggered_artifact_role,
    int32_t* out_trigger_count);
LPB_API lpb_result LPB_CALL lpb_test_get_plan_accounting(
    lpb_context* context,
    lpb_test_plan_accounting* out_accounting);
LPB_API lpb_result LPB_CALL lpb_test_get_destroyed_plan_accounting(
    uint64_t context_id,
    lpb_test_plan_accounting* out_accounting);
LPB_API lpb_result LPB_CALL lpb_test_probe_destroyed_plan(
    uint64_t context_id,
    uint64_t plan_token);

/* Test-only authority issuance for cleaner unit tests.  It mirrors what the
   production lpb_issue_cleanup_plan derives from a P2 extraction record, but
   the artifact identities are captured from the caller-supplied paths at
   issue time.  This symbol is absent from production builds; production
   destructive authority always originates from a trusted Native extraction
   plan. */
typedef struct lpb_test_cleanup_artifact_spec
{
    int32_t artifact_role;
    uint32_t auxiliary_index;
    const char* path;
} lpb_test_cleanup_artifact_spec;

LPB_API lpb_result LPB_CALL lpb_test_issue_cleanup_plan_from_facts(
    lpb_context* context,
    const lpb_source_media_facts* facts,
    const lpb_confirmed_residue* residues,
    size_t residue_count,
    const lpb_test_cleanup_artifact_spec* artifacts,
    size_t artifact_count,
    lpb_cleanup_plan** out_plan,
    uint64_t* out_generation);

/* Test-only introspection proving the public cleanup-plan token is not the
   address of the authoritative registry record. */
LPB_API uintptr_t LPB_CALL lpb_test_get_cleanup_plan_record_address(
    lpb_context* context,
    lpb_cleanup_plan* plan);

LPB_API lpb_result LPB_CALL lpb_test_get_cleanup_plan_accounting(
    lpb_context* context,
    lpb_test_plan_accounting* out_accounting);
#endif

typedef enum lpb_extractor_fault
{
    LPB_EXTRACTOR_FAULT_NONE = 0,
    LPB_EXTRACTOR_FAULT_DISK_FULL = 1,
    LPB_EXTRACTOR_FAULT_WRITE_FAIL = 2,
    LPB_EXTRACTOR_FAULT_PUBLISH_FAIL = 3,
    LPB_EXTRACTOR_FAULT_SHORT_READ = 4,
    LPB_EXTRACTOR_FAULT_FLUSH_DISK_FULL = 5,
    LPB_EXTRACTOR_FAULT_FLUSH_WRITE_FAIL = 6,
    /* Deterministic filesystem barriers for adversarial transaction tests. */
    LPB_EXTRACTOR_FAULT_TEMP_PUBLISH_BARRIER = 7,
    LPB_EXTRACTOR_FAULT_POST_PUBLISH_BARRIER = 8,
    LPB_EXTRACTOR_FAULT_CLEANUP_FAIL = 0x80
} lpb_extractor_fault;

typedef void(LPB_CALL* lpb_extractor_step_callback)(
    void* user_data,
    int32_t step,
    uint64_t bytes_processed);

/* Test-only hook for deterministic fault injection and mid-stream synchronization */
#if defined(LPB_NATIVE_TEST_HARNESS)
LPB_API lpb_result LPB_CALL lpb_test_set_extractor_fault(
    lpb_context* context,
    lpb_extractor_fault fault,
    int32_t target_artifact,
    uint64_t trigger_after_bytes,
    lpb_extractor_step_callback callback,
    void* user_data);
#endif

/* Test-only hook for verifying that cleaner consumes pinned in-memory snapshot and never reopens source path */
typedef void(LPB_CALL* lpb_cleaner_snapshot_callback)(void* user_data);

#if defined(LPB_NATIVE_TEST_HARNESS)
LPB_API lpb_result LPB_CALL lpb_test_set_cleaner_snapshot_hook(
    lpb_context* context,
    lpb_cleaner_snapshot_callback callback,
    void* user_data);

/* Test-only: replaces the context cancellation callback (used by re-entrancy
 * authority tests that attempt a raw destructive mutation from inside the
 * cancellation callback on the same thread). */
LPB_API lpb_result LPB_CALL lpb_test_set_cancel_callback(
    lpb_context* context,
    lpb_cancel_callback callback,
    void* user_data);

/* Test-only helper to verify native SHA-256 implementation against standard test vectors */
LPB_API lpb_result LPB_CALL lpb_test_sha256_buffer(
    const uint8_t* data,
    size_t length,
    uint8_t out_hash[32]);

/* Test-only helper to verify native SHA-256 streaming file hashing and error handling */
LPB_API lpb_result LPB_CALL lpb_test_sha256_file(
    void* file_handle,
    uint8_t out_hash[32]);
#endif

/*
 * Probes a video file natively (ISOBMFF box tree traversal: moov/trak/stsd/tkhd/stts/mvhd)
 * to populate format facts (dimensions, duration, fps, rotation, codec, audio).
 */
// Reflection is 0 for none, 1 for horizontal, or 2 for vertical.
// Five uint32 values: aperture present, top, bottom, left, right, in coded pixels.
LPB_API lpb_result LPB_CALL lpb_probe_video_display_geometry_v1(
    lpb_context* context, const char* path, uint32_t* edges, uint32_t count);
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

// Repair selected image metadata in a new output. Action and change
// bits: 1 removes confirmed thumbnails/previews, 2 aligns HEIF EXIF orientation.
// With null output the structural checks run in memory without writing.
LPB_API lpb_result LPB_CALL lpb_repair_image_exif(
    lpb_context* context, const char* source, const char* output,
    uint32_t actions, uint32_t* changed);

// Compatible JPEG direction repair; may reencode at quality 92 without cropping.
LPB_API lpb_result LPB_CALL lpb_normalize_jpeg_compatible(
    lpb_context*, const char* input_path, const char* output_path, int32_t* out_reencoded);

LPB_API lpb_result LPB_CALL lpb_transform_jpeg_losslessly(
    lpb_context* context,
    const char* input_image_path,
    const char* output_image_path,
    lpb_jpeg_transform transform);

/*
 * Transcodes video natively.
 * If target codec is COPY or matches source codec, performs native stream remuxing.
 * Otherwise uses Windows Media Foundation with a software-forced policy.  The
 * versioned v2 API returns a POD diagnostic record; it never guesses hardware
 * selection from an encoder display name.
 */
LPB_API lpb_result LPB_CALL lpb_transcode_video_v2(
    lpb_context* context,
    const char* input_video_path,
    const char* output_video_path,
    lpb_video_container target_container,
    lpb_video_codec target_codec,
    int32_t crf,
    lpb_video_backend_diagnostics* out_diagnostics);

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

typedef enum lpb_media_artifact_kind
{
    LPB_ARTIFACT_PRIMARY_IMAGE = 0,
    LPB_ARTIFACT_MOTION_VIDEO = 1,
    LPB_ARTIFACT_GAIN_MAP = 2,
    LPB_ARTIFACT_AUXILIARY_ITEM = 3,
    LPB_ARTIFACT_SOURCE_CONTAINER = 4,
    LPB_ARTIFACT_METADATA_CARRIER = 5
} lpb_media_artifact_kind;

typedef enum lpb_residue_structure_kind
{
    LPB_RESIDUE_XMP_PROPERTY = 0,
    LPB_RESIDUE_XMP_CONTAINER_ITEM = 1,
    LPB_RESIDUE_EXIF_MAKERNOTE_TAG = 2,
    LPB_RESIDUE_QUICKTIME_MDTA_KEY = 3,
    LPB_RESIDUE_QUICKTIME_METADATA_TRACK = 4,
    LPB_RESIDUE_ISOBMFF_BOX = 5,
    LPB_RESIDUE_HEIF_ITEM = 6,
    LPB_RESIDUE_HEIF_PROPERTY = 7,
    LPB_RESIDUE_SEF_ENTRY = 8,
    LPB_RESIDUE_PROTOCOL_TAIL_RANGE = 9,
    LPB_RESIDUE_UUID_BOX = 10
} lpb_residue_structure_kind;

typedef enum lpb_coordinate_space
{
    LPB_COORD_ORIGINAL_SOURCE_RANGE = 0,
    LPB_COORD_EXTRACTED_ARTIFACT_RANGE = 1,
    LPB_COORD_STRUCTURED_SELECTOR = 2
} lpb_coordinate_space;

typedef enum lpb_residue_removal_mode
{
    LPB_REMOVAL_DELETE = 0,
    LPB_REMOVAL_ZERO_FILL = 1,
    LPB_REMOVAL_REBUILD_CONTAINER = 2
} lpb_residue_removal_mode;

typedef struct lpb_confirmed_residue
{
    uint32_t struct_size;
    char residue_id[64];
    lpb_source_protocol owner_protocol;
    int32_t artifact_role;
    int32_t structure_kind;
    char selector[128];
    char expected_semantic[64];
    char expected_fingerprint[64];
    int32_t coordinate_space;
    int32_t removal_mode;
    int32_t required_after_extraction;
} lpb_confirmed_residue;

LPB_API lpb_result LPB_CALL lpb_inspect_media_with_residues(
    lpb_context* context,
    const char* primary_path,
    const char* secondary_path,
    lpb_source_media_facts* out_facts,
    lpb_confirmed_residue* out_residues,
    size_t residues_capacity,
    size_t* out_residues_count);

typedef struct lpb_cleanup_action
{
    uint32_t struct_size;
    char residue_id[64];
    lpb_source_protocol owner_protocol;
    int32_t artifact_role;
    int32_t structure_kind;
    char selector[128];
    char expected_semantic[64];
    char expected_fingerprint[64];
    int32_t coordinate_space;
    int32_t removal_mode;
    int32_t is_mandatory;
} lpb_cleanup_action;

/* Exact filesystem object identity (volume serial + file index + size + link
 * count).  Two different files can contain identical bytes; this identifies
 * the object itself. */
typedef struct lpb_file_identity
{
    uint32_t volume_serial;
    uint64_t file_index;
    uint64_t file_size;
    uint32_t link_count;
} lpb_file_identity;

/* Read-only candidate hint. Does not confirm a pair or grant any mutation
 * authority. All fields except struct_size/api_version are zero on failure. */
typedef struct lpb_pairing_hint_v1 {
    uint32_t struct_size, api_version, protocol, role;
    lpb_file_identity identity;
    uint8_t sha256[32];
    char identifier[128];
} lpb_pairing_hint_v1;
// Read-only candidate discovery. Always requires complete inspection before any
// processing; no hash, extraction plan, preservation proof or mutation authority.
// flags: 1=complete inspection required, 2=pairing candidate available.
typedef struct lpb_media_candidate_v1 {
    uint32_t struct_size, api_version, flags, protocol;
    uint32_t role, image_container, video_container, reserved;
    lpb_file_identity identity;
    uint64_t file_size, bytes_read, motion_offset, motion_length;
    char identifier[128];
} lpb_media_candidate_v1;
// v2 request: exactly one capability (1 Apple ID, 2 old vivo ID, 4 single-file marker).
// Same 224-byte POD; api_version=2; flags 4 marker, 8 incomplete, 16 read failure;
// reserved reports actual read calls. No fallback or execution authority.
LPB_API lpb_result LPB_CALL lpb_discover_media_candidate_v2(
    lpb_context*, const char* source, uint32_t capability, lpb_media_candidate_v1*);
LPB_API lpb_result LPB_CALL lpb_discover_media_candidate_v1(
    lpb_context*, const char* source, lpb_media_candidate_v1*);
LPB_API lpb_result LPB_CALL lpb_discover_pairing_hint_v1(
    lpb_context*, const char* source, lpb_pairing_hint_v1*);


// Repair-only Samsung single-file normalization. Actions follow the existing
// repair toggles: 1 JPEG direction, 2 thumbnail cleanup, 4 HEIF direction,
// 8 main plus autoplay video direction. Null output performs diagnosis only.
typedef struct lpb_samsung_repair_request_v1 {
    uint32_t struct_size, api_version, actions, reserved;
    lpb_file_identity expected_identity;
    uint8_t source_sha256[32];
} lpb_samsung_repair_request_v1;
typedef struct lpb_samsung_repair_result_v1 {
    uint32_t struct_size, api_version, changed, reencoded;
    uint32_t image_orientation, main_rotation, autoplay_rotation, flags;
    char details[2048];
} lpb_samsung_repair_result_v1;
LPB_API lpb_result LPB_CALL lpb_repair_samsung_v1(lpb_context*, const char* source,
    const char* workspace_directory, const char* output,
    const lpb_samsung_repair_request_v1*, lpb_samsung_repair_result_v1*);

/* Repair-only Huawei single-file normalization. Same action bits as Samsung;
 * video is inspected and retained byte-for-byte, never transcoded. Null output
 * diagnoses. pending identifies selected actions that could not complete.
 * Source identity/hash remain mandatory for diagnosis and execution. */
typedef struct lpb_huawei_repair_request_v1 {
    uint32_t struct_size, api_version, actions, reserved;
    lpb_file_identity expected_identity;
    uint8_t source_sha256[32];
} lpb_huawei_repair_request_v1;
typedef struct lpb_huawei_repair_result_v1 {
    uint32_t struct_size, api_version, changed, pending;
    uint32_t image_orientation, main_rotation, reflection, metadata_changes;
    char details[2048];
} lpb_huawei_repair_result_v1;
LPB_API lpb_result LPB_CALL lpb_repair_huawei_v1(lpb_context*, const char* source,
    const char* output, const lpb_huawei_repair_request_v1*, lpb_huawei_repair_result_v1*);


/* Target Writer v1: x64 alignment8 / managed Pack8. Existing PODs unchanged. */
typedef struct lpb_target_writer_plan lpb_target_writer_plan;

/* ABI14: synchronous read-only target observation. x64 alignment8 / Pack8.
 * Reader and user data are borrowed only until lpb_target_validate_v1 returns.
 * Generic status1 means structural media validity, not full bitstream decode.
 * Preservation/device remain NotEvaluated/NotRun (0). */
typedef lpb_result(LPB_CALL* lpb_target_read_at_v1)(void*,uint64_t,uint8_t*,uint32_t,uint32_t*);
typedef struct lpb_target_reader_v1 {
 uint32_t struct_size,version;
 uint64_t byte_length;
 void* user;
 lpb_target_read_at_v1 read_at;
 uint64_t reserved0,reserved1;
} lpb_target_reader_v1;
typedef struct lpb_target_validation_request_v1 {
 uint32_t struct_size,version,target_profile,target_version,media_format;
 uint32_t member_count,member_index,artifact_role;
 int64_t cover_timestamp_us;
 uint32_t cover_timestamp_present,expected_video_codec,expected_auxiliary_count,flags;
 uint64_t reserved;
} lpb_target_validation_request_v1;
typedef struct lpb_target_validation_result_v1 {
 uint32_t struct_size,version,structural_status,generic_media_status;
 uint32_t preservation_status,device_status,failure_category,failure_stage;
 uint32_t observed_target_profile,observed_target_version,observed_media_format,observed_video_codec;
 uint64_t observed_byte_length,primary_offset,primary_length,video_offset,video_length;
 int64_t observed_cover_timestamp_us;
 uint32_t cover_encoding,image_width,image_height,image_orientation;
 uint32_t video_width,video_height,video_orientation,observed_auxiliary_count,rule_id,reserved;
 uint64_t failure_byte_offset;
 uint8_t observed_sha256[32];
} lpb_target_validation_result_v1;
LPB_API lpb_result LPB_CALL lpb_target_validate_v1(lpb_context*,
 const lpb_target_validation_request_v1*,const lpb_target_reader_v1*,lpb_target_validation_result_v1*);

/* Explicit map from typed OutputProfile; never cast UI/source enum. */
typedef enum lpb_target_writer_profile_v1 {
 LPB_TARGET_GOOGLE_V1=1, LPB_TARGET_GOOGLE_V2=2, LPB_TARGET_OPPO=3,
 LPB_TARGET_VIVO_MODERN=4, LPB_TARGET_SAMSUNG=5, LPB_TARGET_HUAWEI=6,
 LPB_TARGET_APPLE=7, LPB_TARGET_VIVO_LEGACY=8, LPB_TARGET_FUSION=9
} lpb_target_writer_profile_v1;
/* format: 0 JpegMp4,1 JpegMov,2 HeicMp4,3 HeicMov,4 HeicMp4Hevc.
   role: 0 PrimaryImage,1 MotionVideo. Other roles unsupported in v1.
   container uses existing lpb_image_container / lpb_video_container by role.
   video_codec uses existing lpb_video_codec; PrimaryImage requires0 (actual
   primary image coding is observed Native, not guessed from a managed codec).
   identity/sha256 are expectations checked against actual full pinned file.
   No selectors, foreign temps, historical preservation flags or raw patches. */
typedef struct lpb_target_writer_artifact_v1 {
 uint32_t struct_size, version;                         /*0,4*/
 uint32_t role, container, video_codec, reserved;       /*8..20*/
 lpb_file_identity expected_identity;                  /*24,32 bytes*/
 uint8_t sha256[32];                                   /*56*/
 char path_utf8[1024];                                 /*88*/
} lpb_target_writer_artifact_v1;                        /*1112*/
typedef struct lpb_target_writer_request_v1 {
 uint32_t struct_size,version;                         /*0,4*/
 uint32_t target_profile,target_version,media_format;   /*8,12,16*/
 uint32_t artifact_count,reserved0,reserved1;           /*20,24,28*/
 const lpb_target_writer_artifact_v1* artifacts;        /*32*/
 int64_t cover_timestamp_us;                           /*40*/
 uint32_t cover_timestamp_present,reserved2;            /*48,52*/
 char staging_directory_utf8[1024];                    /*56*/
} lpb_target_writer_request_v1;                        /*1080*/
/* cover present0 requires value0, internally remains Unknown. present1 is a
   requested target cover which Native proves lies on observed video timeline.
   No historical VerifiedPreserved/Converted authority travels in this request.
   Foundation checks actual schedule/profile/structure and retains exact input
   leases/identities/hashes/fingerprint. Normalized semantic DTOs await family work.
   Strict preservation is the only v1 policy; no degradation flag is granted. */
typedef struct lpb_target_writer_output_v1 {
 uint32_t struct_size,version;                         /*0,4*/
 uint32_t artifact_role,artifact_index,target_profile,target_version; /*8..20*/
 uint64_t generation,stage_id,byte_length;              /*24,32,40*/
 lpb_file_identity identity;                           /*48*/
 uint8_t sha256[32],request_fingerprint[32];            /*80,112*/
} lpb_target_writer_output_v1;                         /*144*/
/* states Issued0,Claimed1,Succeeded2,Failed3,Cancelled4,ReleaseRequested5,ContentRejected6;
   failure None0,Unsupported1,Malformed2,Ambiguous3,Identity4,Io5,
   CleanupFailed6,Authority7,ContentRejected8. Failure details also in last_error. */
typedef struct lpb_target_writer_status_v1 {
 uint32_t struct_size,version,state,failure_category;
 uint32_t target_profile,output_count;
 uint64_t generation;
} lpb_target_writer_status_v1;                         /*32*/
/* ABI 20: state 6 / failure 8 is a sealed content-rejected candidate, never a
 * successful Writer proof. Only the candidate read-only APIs expose its bytes.
 * Existing output/read APIs continue to accept state 2 (validated) only. */
LPB_API lpb_result LPB_CALL lpb_target_writer_prepare_v1(lpb_context*,
 const lpb_target_writer_request_v1*,lpb_target_writer_plan**);
LPB_API lpb_result LPB_CALL lpb_target_writer_stage_v1(lpb_context*,lpb_target_writer_plan*);
LPB_API lpb_result LPB_CALL lpb_target_writer_get_outputs_v1(lpb_context*,lpb_target_writer_plan*,
 lpb_target_writer_output_v1*,uint32_t,uint32_t*,lpb_target_writer_status_v1*);
LPB_API lpb_result LPB_CALL lpb_target_writer_read_stage_v1(lpb_context*,lpb_target_writer_plan*,
 uint64_t,uint64_t,uint8_t*,uint32_t,uint32_t*);
LPB_API lpb_result LPB_CALL lpb_target_writer_get_candidates_v1(lpb_context*,lpb_target_writer_plan*,
 lpb_target_writer_output_v1*,uint32_t,uint32_t*,lpb_target_writer_status_v1*);
LPB_API lpb_result LPB_CALL lpb_target_writer_read_candidate_v1(lpb_context*,lpb_target_writer_plan*,
 uint64_t,uint64_t,uint8_t*,uint32_t,uint32_t*);
LPB_API lpb_result LPB_CALL lpb_target_writer_release_v1(lpb_context*,lpb_target_writer_plan*);

/* ABI15 additive target semantics. Old v1 PODs/entry signatures remain exact.
 * Aux representation1 Embedded,2 Detached,3 Both. Selector1 JPEG directory
 * ordinal,2 HEIF item ID; request0/id0 resolves a unique observed semantic
 * owner/range and freezes its actual selector before fingerprint/issuance.
 * Native re-observes owner/selector/semantic graph;
 * a caller range/hash never establishes semantic authority on its own.
 * materialized uses role0 image, whole-file identity/hash for Detached/Both;
 * Embedded requires its entire materialized record zero. owner_index is0.
 * Stable identity is diagnostic semantic identity, distinct from content SHA.
 * Strict preservation only, no arbitrary patch/strip/degradation permission. */
typedef struct lpb_target_auxiliary_v2 {
 uint32_t struct_size,version,representation,selector_kind,selector_id,owner_index;
 uint64_t embedded_offset,byte_length;
 uint8_t sha256[32];
 char stable_identity[128],owner_identity[128],semantic[32],relationship[96];
 lpb_target_writer_artifact_v1 materialized;
} lpb_target_auxiliary_v2;
typedef struct lpb_target_writer_request_v2 {
 uint32_t struct_size,version;
 lpb_target_writer_request_v1 base;
 int64_t primary_timestamp_us;
 uint32_t primary_timestamp_present,auxiliary_count;
 const lpb_target_auxiliary_v2* auxiliaries;
 char primary_identity[128];
 uint64_t reserved;
} lpb_target_writer_request_v2;
LPB_API lpb_result LPB_CALL lpb_target_writer_prepare_v2(lpb_context*,
 const lpb_target_writer_request_v2*,lpb_target_writer_plan**);

typedef struct lpb_target_auxiliary_expectation_v2 {
 uint32_t struct_size,version,semantic,container; /*1GainMap,2Original,3MiCameraSubimage,4MiCameraLensWatermark; container is owner format for embedded PNG*/
 uint64_t byte_length;
 uint8_t sha256[32];
} lpb_target_auxiliary_expectation_v2;
typedef struct lpb_target_validation_request_v2 {
 uint32_t struct_size,version;
 lpb_target_validation_request_v1 base;
 int64_t primary_timestamp_us;
 uint32_t primary_timestamp_present,auxiliary_count;
 const lpb_target_auxiliary_expectation_v2* auxiliaries;
 uint64_t reserved;
} lpb_target_validation_request_v2;
typedef struct lpb_target_auxiliary_observed_v2 {
 uint32_t semantic,container,selector_kind,selector_id;
 uint64_t byte_offset,byte_length;
 uint8_t sha256[32];
} lpb_target_auxiliary_observed_v2;
typedef struct lpb_target_validation_result_v2 {
 uint32_t struct_size,version;
 lpb_target_validation_result_v1 base;
 int64_t observed_primary_timestamp_us;
 uint32_t primary_timestamp_encoding,auxiliary_count;
 lpb_target_auxiliary_observed_v2 auxiliaries[2];
} lpb_target_validation_result_v2;
LPB_API lpb_result LPB_CALL lpb_target_validate_v2(lpb_context*,
 const lpb_target_validation_request_v2*,const lpb_target_reader_v1*,lpb_target_validation_result_v2*);
/* Writer callback destroy requests deferred destruction. Existing outer leases keep context alive; last lease finalizes once without callbacks, or transfers ownership to a synchronous external destroy waiter. Caller must not use context after outer operation returns from a callback that requested destroy. All five Writer APIs reject callback reentry. See native-design.md for exact lifetime-owner protocol. */


/* Cleaner staged-output ownership record.  The Native cleaner captures this
 * from the creating handle at publish time and returns it through
 * lpb_clean_get_staged_outputs after a clean succeeds OR fails, so managed
 * rollback only ever targets the exact objects this transaction created.
 * final_path is a UTF-8 path; records longer than the fixed buffer are
 * truncated and must be treated as identity-only by the caller. */
typedef struct lpb_clean_staged_output_record
{
    uint32_t struct_size;
    int32_t artifact_role;
    uint32_t auxiliary_index;
    lpb_file_identity identity;
    char final_path[1024];
} lpb_clean_staged_output_record;

typedef struct lpb_removed_protocol_fact
{
    uint32_t struct_size;
    char protocol_name[64];
    char component[64];
    char description[128];
    char residue_id[64];
    int32_t artifact_role;
    int32_t structure_kind;
    char operation[64];
    char before_fingerprint[64];
    char after_status[64];
} lpb_removed_protocol_fact;

typedef struct lpb_cleanup_artifact_binding
{
    uint32_t struct_size;
    int32_t artifact_role;
    uint64_t expected_length;
    uint8_t expected_sha256[32];
    int32_t has_expected_sha256;
    int32_t _reserved;
} lpb_cleanup_artifact_binding;

/*
 * Strips vendor-specific Live/Motion Photo protocol metadata and container markers
 * from extracted media artifacts according to an explicit plan.
 */
LPB_API lpb_result LPB_CALL lpb_clean_source_protocol_with_plan(
    lpb_context* context,
    const lpb_source_media_facts* facts,
    const lpb_cleanup_action* actions,
    size_t action_count,
    const lpb_cleanup_artifact_binding* targets,
    size_t target_count,
    const char* input_image_path,
    const char* input_video_path,
    const char* output_image_path,
    const char* output_video_path,
    lpb_removed_protocol_fact* out_facts,
    size_t facts_capacity,
    size_t* out_facts_count);

/* Same cleanup contract with an explicit full source-container snapshot for
 * protocols whose semantic PrimaryImage is only a slice of that container.
 * The separate SourceContainer target is mandatory when this entry point is
 * used; it is not interchangeable with the PrimaryImage target. */
LPB_API lpb_result LPB_CALL lpb_clean_source_protocol_with_plan_and_cleanup_source(
    lpb_context* context,
    const lpb_source_media_facts* facts,
    const lpb_cleanup_action* actions,
    size_t action_count,
    const lpb_cleanup_artifact_binding* targets,
    size_t target_count,
    const char* input_image_path,
    const char* input_video_path,
    const char* cleanup_source_path,
    const lpb_cleanup_artifact_binding* cleanup_source_target,
    const char* output_image_path,
    const char* output_video_path,
    lpb_removed_protocol_fact* out_facts,
    size_t facts_capacity,
    size_t* out_facts_count);

/* =========================================================================
 * P3 destructive authority: Native opaque CleanupPlan.
 *
 * The two DTO-based entries above are diagnostic/legacy-only: in production
 * builds they return LPB_RESULT_AUTHORITY_VIOLATION.  Destructive protocol
 * cleaning is authorized exclusively through a cleanup plan issued from a
 * trusted Native chain (an Inspector-issued extraction plan whose published
 * artifact identities were captured while the transaction owned the handles).
 * ========================================================================= */

/* Issues a cleanup-plan authority from a P2 extraction plan record.  The new
 * plan inherits the extraction record's published artifact identities (Windows
 * file id, captured path, byte length, SHA-256) plus the Inspector-confirmed
 * residues and protocol facts.  After issuance the extraction record can no
 * longer be rolled back: the artifacts are committed to the cleanup chain.
 *
 * Cross-context, stale-generation, and replay attempts fail closed. */
LPB_API lpb_result LPB_CALL lpb_issue_cleanup_plan(
    lpb_context* context,
    lpb_extraction_plan* plan,
    uint64_t generation,
    lpb_cleanup_plan** out_plan,
    uint64_t* out_generation);

LPB_API lpb_result LPB_CALL lpb_claim_cleanup_plan(
    lpb_context* context,
    lpb_cleanup_plan* plan,
    uint64_t generation);

LPB_API lpb_result LPB_CALL lpb_finish_cleanup_plan(
    lpb_context* context,
    lpb_cleanup_plan* plan,
    uint64_t generation);

LPB_API lpb_result LPB_CALL lpb_release_cleanup_plan(
    lpb_context* context,
    lpb_cleanup_plan* plan);

/* Plan-authorized destructive clean.  Before any bytes are read or written,
 * every input artifact is validated to be the exact filesystem object whose
 * identity the cleanup plan captured: same volume serial + file index, link
 * count == 1, non-reparse, recorded path, byte length and SHA-256.  A replaced
 * object with identical bytes still fails closed.  Outputs are written with
 * no-overwrite semantics (an existing destination fails closed). */
LPB_API lpb_result LPB_CALL lpb_clean_source_protocol_with_cleanup_plan(
    lpb_context* context,
    lpb_cleanup_plan* plan,
    uint64_t generation,
    const char* input_image_path,
    const char* input_video_path,
    const char* cleanup_source_path,
    const char* output_image_path,
    const char* output_video_path,
    lpb_removed_protocol_fact* out_facts,
    size_t facts_capacity,
    size_t* out_facts_count);

/* Opaque lineage can only be minted from a successfully consumed cleanup plan
 * and its Native creating-handle output registration. Ordinary manifest rows
 * or serialized observations cannot import this authority. */
typedef struct lpb_compound_primary_observation_v1 {
    uint32_t struct_size, version;
    uint64_t known_length, opaque_length;
    uint8_t opaque_sha256[32];
} lpb_compound_primary_observation_v1;
LPB_API lpb_result LPB_CALL lpb_compound_primary_from_cleanup_v1(lpb_context*,lpb_cleanup_plan*,
    uint64_t generation,const char* stage_path,uint64_t* proof_token);
// Additive v1 entry: materialize the proof-bound opaque suffix into a closed
// self-relative ordinary-record wrapper. The registered output evidence binds
// its exact file identity/length/hash; no old ABI structure layout changes.
LPB_API lpb_result LPB_CALL lpb_compound_primary_materialize_records_v1(lpb_context*,uint64_t proof_token,
    const char* source_path,const char* output_path);
LPB_API lpb_result LPB_CALL lpb_compound_primary_inspect_v1(lpb_context*,uint64_t proof_token,
    const char* path,lpb_source_media_facts*,lpb_compound_primary_observation_v1*);
LPB_API lpb_result LPB_CALL lpb_compound_primary_release_v1(uint64_t proof_token);
LPB_API lpb_result LPB_CALL lpb_compound_primary_gainmap_v1(lpb_context*,uint64_t proof_token,
    const char* path,const char* materialized_gainmap_path,lpb_gainmap_metadata_v1*);

typedef struct lpb_target_writer_request_v3 {
    uint32_t struct_size, version;
    lpb_target_writer_request_v2 base;
    uint64_t compound_primary_token;
    uint64_t reserved;
} lpb_target_writer_request_v3;
LPB_API lpb_result LPB_CALL lpb_target_writer_prepare_v3(lpb_context*,
    const lpb_target_writer_request_v3*,lpb_target_writer_plan**);

typedef struct lpb_target_validation_request_v3 {
    uint32_t struct_size, version;
    lpb_target_validation_request_v2 base;
    lpb_compound_primary_observation_v1 compound;
    uint64_t reserved;
} lpb_target_validation_request_v3;
LPB_API lpb_result LPB_CALL lpb_target_validate_v3(lpb_context*,
    const lpb_target_validation_request_v3*,const lpb_target_reader_v1*,lpb_target_validation_result_v2*);

/* Ordinary self-relative metadata is a separate actual artifact, not an
 * auxiliary media append instruction. Version one supports one primary-owned
 * complete record block. Existing Writer/Validator versions keep their scope. */
typedef struct lpb_target_ordinary_metadata_v1 {
    uint32_t struct_size,version,kind,owner_index,flags,reserved;
    char stable_identity[128],owner_identity[128],semantic[32],relationship[96];
    lpb_target_writer_artifact_v1 materialized;
} lpb_target_ordinary_metadata_v1;
typedef struct lpb_target_writer_request_v4 {
    uint32_t struct_size,version;
    lpb_target_writer_request_v3 base;
    uint32_t metadata_count,reserved;
    const lpb_target_ordinary_metadata_v1* metadata;
    uint64_t reserved_tail;
} lpb_target_writer_request_v4;
LPB_API lpb_result LPB_CALL lpb_target_writer_prepare_v4(lpb_context*,
    const lpb_target_writer_request_v4*,lpb_target_writer_plan**);

typedef struct lpb_target_ordinary_metadata_expectation_v1 {
    uint32_t struct_size,version,kind,owner_index,flags,reserved;
    uint64_t byte_length;
    uint8_t sha256[32];
} lpb_target_ordinary_metadata_expectation_v1;
typedef struct lpb_target_validation_request_v4 {
    uint32_t struct_size,version;
    lpb_target_validation_request_v3 base;
    uint32_t metadata_count,reserved;
    const lpb_target_ordinary_metadata_expectation_v1* metadata;
    uint64_t reserved_tail;
} lpb_target_validation_request_v4;
typedef struct lpb_target_ordinary_metadata_observed_v1 {
    uint32_t kind,owner_index;
    uint64_t byte_length;
    uint8_t sha256[32];
    uint32_t chunk_count,container;
} lpb_target_ordinary_metadata_observed_v1;
typedef struct lpb_target_validation_result_v3 {
    uint32_t struct_size,version;
    lpb_target_validation_result_v2 base;
    uint32_t metadata_preservation_status,metadata_count; /* 0 unknown, 1 verified */
    lpb_target_ordinary_metadata_observed_v1 metadata;
    uint64_t reserved;
} lpb_target_validation_result_v3;
LPB_API lpb_result LPB_CALL lpb_target_validate_v4(lpb_context*,
    const lpb_target_validation_request_v4*,const lpb_target_reader_v1*,lpb_target_validation_result_v3*);

/* Returns the cleaner-owned staged output records this context recorded while
 * the last plan-authorized clean ran (successful or failed).  Each record is
 * captured from the creating handle at publish time; managed code uses these
 * identities — never a pathname re-scan — as the rollback ownership basis.
 * Returns the number of records written (<= capacity). */
LPB_API size_t LPB_CALL lpb_clean_get_staged_outputs(
    lpb_context* context,
    lpb_clean_staged_output_record* out_records,
    size_t capacity);
/* ========================================================================= */
/* P3 Preservation Observation — Native media fact capture                   */
/* ========================================================================= */

/* Length of a null-terminated hex SHA256 string (64 chars + null) */
#define LPB_POBS_SHA256_LEN 65

/* Presence flags (low 16 bits of lpb_preservation_observation.flags) */
#define LPB_POBS_HAS_EXIF         0x00000001u
#define LPB_POBS_HAS_GPS          0x00000002u
#define LPB_POBS_HAS_ICC          0x00000004u
#define LPB_POBS_HAS_MAKERNOTE    0x00000008u
#define LPB_POBS_HAS_XMP          0x00000010u
#define LPB_POBS_HAS_EXTENDED_XMP 0x00000020u
#define LPB_POBS_HAS_HEIC_AUX     0x00000040u
#define LPB_POBS_HAS_VIDEO_MDAT   0x00000080u
#define LPB_POBS_HAS_GAINMAP_META 0x00000100u
#define LPB_POBS_HAS_HEIC_GAINMAP_SEMANTIC 0x00000200u

/* Error/status flags (high 16 bits) — presence of these → UnableToVerify in C# */
#define LPB_POBS_EXIF_PARSE_ERROR    0x00010000u
#define LPB_POBS_ICC_PARSE_ERROR     0x00020000u
#define LPB_POBS_MAKERNOTE_MALFORMED 0x00040000u
#define LPB_POBS_XMP_MALFORMED       0x00080000u
#define LPB_POBS_HEIC_AUX_AMBIGUOUS  0x00100000u
#define LPB_POBS_CODESTREAM_ERROR    0x00200000u

typedef struct lpb_preservation_observation
{
    uint32_t struct_size;
    uint32_t flags;                        /* LPB_POBS_HAS_* | LPB_POBS_*_ERROR */

    /* Image codestream SHA256:
       JPEG: entropy-coded scan (SOS payload before EOI)
       HEIC: primary item payload */
    char image_codestream_sha256[LPB_POBS_SHA256_LEN];

    /* SHA256 of canonical IFD0 tags (excluding pointers 0x8769, 0x8825):
       Each entry serialized as: u16_tag_BE u16_type_BE u32_count_BE <value_bytes>
       sorted ascending by tag, then hashed. */
    char exif_ifd0_nonptr_sha256[LPB_POBS_SHA256_LEN];

    /* SHA256 of canonical ExifIFD tags (excluding MakerNote 0x927C),
       same serialization as above. */
    char exif_exif_ifd_sha256[LPB_POBS_SHA256_LEN];

    /* DateTimeOriginal (tag 0x9003) as ASCII string, null-terminated.
       Empty string if absent. */
    char datetime_original[32];

    /* Orientation tag (0x0112) value; 0 if absent. */
    uint16_t orientation;
    uint16_t _pad0;

    /* SHA256 of canonical GPS IFD tags (all tags, same serialization). */
    char gps_sha256[LPB_POBS_SHA256_LEN];

    /* SHA256 of reassembled ICC profile bytes:
       JPEG: reassemble all APP2 ICC chunks in sequence order
       HEIC: colr property body payload for primary item */
    char icc_sha256[LPB_POBS_SHA256_LEN];

    /* SHA256 of non-live-protocol MakerNote content:
       Apple (protocol_hint == LPB_SOURCE_PROTOCOL_APPLE_LIVE_PHOTO):
         hash canonical IFD entries excluding tags 0x0011, 0x0017, 0x0025, 0x002b
       All others: hash full MakerNote bytes.
       Empty string if no MakerNote or MakerNote malformed. */
    char makernote_nonlive_sha256[LPB_POBS_SHA256_LEN];

    /* SHA256 of XMP non-protocol content:
       Extract XMP from JPEG APP1 or HEIC XMP item,
       remove properties from live-protocol namespaces (see implementation notes),
       serialize remaining properties canonically, hash.
       hdrgm/GainMap namespaces are preserved in this hash.
       Set LPB_POBS_HAS_GAINMAP_META if hdrgm or GainMap properties found. */
    char xmp_nonprotocol_sha256[LPB_POBS_SHA256_LEN];

    /* SHA256 of extended XMP APP1 payloads (JPEG only):
       Concatenate all extended XMP APP1 segment payloads in document order, hash.
       Empty string if none present. */
    char extended_xmp_sha256[LPB_POBS_SHA256_LEN];

    /* HEIC auxiliary item relationship:
       primary_item_id: from pitm box
       aux_item_id: ID of the auxl-referenced auxiliary item
       aux_from/to_item_id: raw iref auxl fromId/toId
       aux_item_sha256: SHA256 of auxiliary item payload
       aux_type: null-terminated aux_type string from infe (e.g. "urn:mpeg:hevc:2015:auxid:1")
       LPB_POBS_HEIC_AUX_AMBIGUOUS set if duplicate/shadow iref, self-reference,
         or multiple candidate relations found. */
    uint32_t heic_primary_item_id;
    uint32_t heic_aux_item_id;
    uint32_t heic_aux_from_item_id;
    uint32_t heic_aux_to_item_id;
    char heic_aux_item_sha256[LPB_POBS_SHA256_LEN];
    char heic_aux_type[128];

    /* SHA256 of mdat payload (video artifact: stream mdat box contents).
       Empty string if not a video or mdat not found. */
    char video_mdat_sha256[LPB_POBS_SHA256_LEN];
} lpb_preservation_observation;

/*
 * Captures preservation-relevant media facts from a file as SHA256 fingerprints.
 * protocol_hint: used for vendor-specific MakerNote semantics (which tags are "live").
 * container_hint: LPB_IMAGE_CONTAINER_JPEG or LPB_IMAGE_CONTAINER_HEIC for images;
 *   LPB_IMAGE_CONTAINER_UNKNOWN for video (triggers mdat SHA mode).
 * All fields in out_observation are zero-initialized by the caller via struct_size.
 * Returns LPB_RESULT_OK on success (even if some optional regions not found).
 * Returns error only for fatal I/O failures (file not found, etc.).
 */
LPB_API lpb_result LPB_CALL lpb_capture_preservation_observation(
    lpb_context* context,
    const char* media_path,
    lpb_source_protocol protocol_hint,
    lpb_image_container container_hint,
    lpb_preservation_observation* out_observation);

/* Normalized visual orientation of a final image artifact. This is a separate,
   versioned semantic observation; it does not extend or reinterpret the
   EXIF-only orientation field in lpb_preservation_observation. */
#define LPB_IMAGE_ORIENTATION_API_V1 1u
#define LPB_IMAGE_ORIENTATION_STATUS_UNKNOWN 0u
#define LPB_IMAGE_ORIENTATION_STATUS_VERIFIED 1u
#define LPB_IMAGE_ORIENTATION_REFLECTION_NONE 0u
#define LPB_IMAGE_ORIENTATION_REFLECTION_HORIZONTAL 1u
#define LPB_IMAGE_ORIENTATION_EVIDENCE_UNKNOWN 0u
#define LPB_IMAGE_ORIENTATION_EVIDENCE_VERIFIED 1u

typedef struct lpb_image_orientation_observation_v1
{
    uint32_t struct_size;
    uint32_t api_version;
    uint32_t status;
    int32_t clockwise_rotation_degrees;
    uint32_t reflection;
    uint32_t rotation_evidence;
    uint32_t reflection_evidence;
    uint32_t reserved0;
} lpb_image_orientation_observation_v1;

/* Reads orientation from the final image's media semantics only. JPEG uses
   EXIF Orientation; HEIC uses irot/imir properties associated with the pitm
   primary item. The normalized convention applies clockwise rotation first,
   then optional horizontal reflection in display coordinates. container_hint
   identifies the expected image container and is checked against the signature. */
LPB_API lpb_result LPB_CALL lpb_observe_image_orientation_v1(
    lpb_context* context,
    const char* image_path,
    lpb_image_container container_hint,
    lpb_image_orientation_observation_v1* out_observation);

/* Final video timeline facts. Presence is independent of numeric zero. Source
   protocol time is promoted only after source/final presentation validation. */
#define LPB_NEUTRAL_TIMING_COVER_PRESENT 1u
#define LPB_NEUTRAL_TIMING_PRIMARY_PRESENT 2u
#define LPB_NEUTRAL_TIMING_COVER_FRAME_PRESENT 4u
#define LPB_NEUTRAL_TIMING_TOTAL_FRAMES_PRESENT 8u
#define LPB_NEUTRAL_TIMING_DURATION_PRESENT 16u
#define LPB_NEUTRAL_TIMING_SECONDARY_PRESENT 32u
#define LPB_NEUTRAL_TIMING_UNKNOWN 0
#define LPB_NEUTRAL_TIMING_EXPLICIT 1
#define LPB_NEUTRAL_TIMING_PROTOCOL_DEFAULT 2
#define LPB_NEUTRAL_TIMING_NOT_APPLICABLE 3
#define LPB_NEUTRAL_TIMING_VERIFIED_PRESERVED 1
#define LPB_NEUTRAL_TIMING_MAPPED 2

typedef struct lpb_neutral_timing_observation_v1 {
    uint32_t struct_size;
    uint32_t presence_flags;
    int32_t source_evidence;
    int32_t final_applicability;
    int64_t cover_timestamp_us;
    int64_t primary_timestamp_us;
    int32_t cover_frame_index;
    int32_t total_frames;
    int64_t final_duration_us;
    uint8_t primary_sha256[32];
    uint8_t secondary_sha256[32];
    uint8_t final_video_sha256[32];
} lpb_neutral_timing_observation_v1;

LPB_API lpb_result LPB_CALL lpb_observe_final_first_frame_v1(lpb_context*,const char*,int64_t*,uint8_t* sha256);
// Independently selected video timing, bound to source and final hashes.
// Same observation layout; no factory pair is inferred and no authority issued.
LPB_API lpb_result LPB_CALL lpb_observe_composition_timing_v1(lpb_context*,const char* primary,
    const char* selected_video,const char* final_video,lpb_neutral_timing_observation_v1*);
LPB_API lpb_result LPB_CALL lpb_observe_neutral_timing_v1(
    lpb_context* context, const char* primary_path, const char* secondary_path,
    const char* final_video_path, lpb_neutral_timing_observation_v1* out_observation);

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

/* Preservation Check Outcomes (Maps to C# PreservationCheckStatus) */
#define LPB_PRESERVATION_STATUS_VERIFIED_PRESERVED     0
#define LPB_PRESERVATION_STATUS_FAILED                 1
#define LPB_PRESERVATION_STATUS_UNABLE_TO_VERIFY       2
#define LPB_PRESERVATION_STATUS_NOT_APPLICABLE         3
#define LPB_PRESERVATION_STATUS_SEMANTICALLY_PRESERVED 4

#define LPB_DETACHED_GAINMAP_NOT_EXPECTED                0u
#define LPB_DETACHED_GAINMAP_EXPECTED_AND_VERIFIED       1u
#define LPB_DETACHED_GAINMAP_EXPECTED_MISSING_OR_CHANGED 2u

/* Category of preservation check */
typedef enum lpb_preservation_check_category {
    LPB_PCHECK_MEDIA_PAYLOAD = 1,
    LPB_PCHECK_EXIF = 2,
    LPB_PCHECK_ORIENTATION = 3,
    LPB_PCHECK_GPS = 4,
    LPB_PCHECK_ICC = 5,
    LPB_PCHECK_MAKERNOTE = 6,
    LPB_PCHECK_XMP_NON_TARGET = 7,
    LPB_PCHECK_EXTENDED_XMP = 8,
    LPB_PCHECK_HDR_GAINMAP = 9,
    LPB_PCHECK_HDR = 9,
    LPB_PCHECK_GAINMAP = 10,
    LPB_PCHECK_VIDEO_STREAMS = 11,
    LPB_PCHECK_AUDIO_STREAMS = 12,
    LPB_PCHECK_TIMING = 13
} lpb_preservation_check_category;

/* A single verdict */
typedef struct lpb_preservation_verdict {
    uint32_t category; /* lpb_preservation_check_category */
    uint32_t status;   /* LPB_PRESERVATION_STATUS_* */
    char details[256]; /* Human readable detail string generated by Native */
} lpb_preservation_verdict;

/*
 * Compares pre and post observations based on protocol rules and outputs a list of verdicts.
 *
 * detached_gainmap_state: explicit state of the expected detached GainMap
 * working artifact.  NotExpected is distinct from a missing or changed
 * artifact so tampering cannot become NotApplicable.
 * out_verdicts: Caller-allocated array to receive verdicts.
 * max_verdicts: Capacity of out_verdicts (recommend >= 16).
 * out_count: Number of verdicts populated.
 * out_overall_passed: Returns 1 if all applicable checks passed, 0 if any failed.
 */
LPB_API lpb_result LPB_CALL lpb_verify_preservation(
    lpb_context* context,
    const lpb_preservation_observation* pre,
    const lpb_preservation_observation* post,
    lpb_source_protocol protocol,
    uint32_t detached_gainmap_state,
    lpb_preservation_verdict* out_verdicts,
    size_t max_verdicts,
    size_t* out_count,
    uint8_t* out_overall_passed);

/* Read-only UTF-8 JSON evidence. Query required byte count with NULL/0,
 * then copy into caller-owned memory. No terminator is included. */
LPB_API lpb_result LPB_CALL lpb_inspect_video_inventory_v1(lpb_context* context,
    const char* path, uint8_t* buffer, size_t capacity, size_t* required);

#ifdef __cplusplus
}

static_assert(sizeof(lpb_pairing_hint_v1) == 208, "pairing hint POD size mismatch");
static_assert(sizeof(lpb_media_candidate_v1) == 224, "media candidate POD size mismatch");
static_assert(offsetof(lpb_media_candidate_v1, identifier) == 96, "media candidate identifier offset mismatch");
static_assert(offsetof(lpb_pairing_hint_v1, identifier) == 80, "pairing hint identifier offset mismatch");
static_assert(sizeof(lpb_media_range) == 16, "lpb_media_range size mismatch");
static_assert(sizeof(lpb_image_item_facts) == 40, "lpb_image_item_facts size mismatch");
static_assert(sizeof(lpb_video_item_facts) == 80, "lpb_video_item_facts size mismatch");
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
static_assert(sizeof(lpb_gainmap_item_facts) == 112, "lpb_gainmap_item_facts size mismatch");
static_assert(sizeof(lpb_auxiliary_item_facts) == 2208, "lpb_auxiliary_item_facts size mismatch");
static_assert(sizeof(lpb_preservation_carrier_facts) == 464, "lpb_preservation_carrier_facts size mismatch");
static_assert(offsetof(lpb_gainmap_item_facts, file_range) == 32, "lpb_gainmap_item_facts.file_range offset mismatch");
static_assert(offsetof(lpb_gainmap_item_facts, relationship) == 48, "lpb_gainmap_item_facts.relationship offset mismatch");
static_assert(sizeof(lpb_timing_facts) == 32, "lpb_timing_facts size mismatch");
static_assert(sizeof(lpb_source_media_facts) == 21872, "lpb_source_media_facts size mismatch");
static_assert(sizeof(lpb_confirmed_residue) == 348, "lpb_confirmed_residue size mismatch");
static_assert(sizeof(lpb_cleanup_action) == 348, "lpb_cleanup_action size mismatch");
static_assert(sizeof(lpb_cleanup_artifact_binding) == 56, "lpb_cleanup_artifact_binding size mismatch");
static_assert(sizeof(lpb_removed_protocol_fact) == 524, "lpb_removed_protocol_fact size mismatch");
static_assert(offsetof(lpb_cleanup_action, coordinate_space) == 336, "lpb_cleanup_action.coordinate_space offset mismatch");
static_assert(offsetof(lpb_cleanup_action, removal_mode) == 340, "lpb_cleanup_action.removal_mode offset mismatch");
static_assert(offsetof(lpb_cleanup_action, is_mandatory) == 344, "lpb_cleanup_action.is_mandatory offset mismatch");
static_assert(offsetof(lpb_video_item_facts, source_index) == 72, "lpb_video_item_facts.source_index offset mismatch");
static_assert(offsetof(lpb_source_media_facts, gain_map) == 128, "lpb_source_media_facts.gain_map offset mismatch");
static_assert(offsetof(lpb_source_media_facts, timing) == 240, "lpb_source_media_facts.timing offset mismatch");
static_assert(offsetof(lpb_source_media_facts, primary_sha256) == 416, "lpb_source_media_facts.primary_sha256 offset mismatch");
static_assert(offsetof(lpb_source_media_facts, secondary_sha256) == 448, "lpb_source_media_facts.secondary_sha256 offset mismatch");
static_assert(offsetof(lpb_source_media_facts, has_secondary_source) == 480, "lpb_source_media_facts.has_secondary_source offset mismatch");
static_assert(offsetof(lpb_source_media_facts, auxiliary_count) == 484, "lpb_source_media_facts.auxiliary_count offset mismatch");
static_assert(offsetof(lpb_source_media_facts, preservation_carrier_count) == 18152, "lpb_source_media_facts.preservation_carrier_count offset mismatch");
static_assert(sizeof(lpb_extraction_output) == 16, "lpb_extraction_output size mismatch");
static_assert(sizeof(lpb_preservation_observation) == 844, "lpb_preservation_observation size mismatch");
static_assert(sizeof(lpb_image_orientation_observation_v1) == 32, "lpb_image_orientation_observation_v1 size mismatch");
static_assert(offsetof(lpb_image_orientation_observation_v1, api_version) == 4, "lpb_image_orientation_observation_v1.api_version offset mismatch");
static_assert(offsetof(lpb_image_orientation_observation_v1, status) == 8, "lpb_image_orientation_observation_v1.status offset mismatch");
static_assert(offsetof(lpb_image_orientation_observation_v1, clockwise_rotation_degrees) == 12, "lpb_image_orientation_observation_v1.clockwise_rotation_degrees offset mismatch");
static_assert(offsetof(lpb_image_orientation_observation_v1, reflection) == 16, "lpb_image_orientation_observation_v1.reflection offset mismatch");
static_assert(offsetof(lpb_image_orientation_observation_v1, rotation_evidence) == 20, "lpb_image_orientation_observation_v1.rotation_evidence offset mismatch");
static_assert(offsetof(lpb_image_orientation_observation_v1, reflection_evidence) == 24, "lpb_image_orientation_observation_v1.reflection_evidence offset mismatch");
static_assert(offsetof(lpb_image_orientation_observation_v1, reserved0) == 28, "lpb_image_orientation_observation_v1.reserved0 offset mismatch");
static_assert(sizeof(lpb_preservation_verdict) == 264, "lpb_preservation_verdict size mismatch");
#endif
#endif
