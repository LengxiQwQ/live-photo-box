#pragma once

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

#define LPB_NATIVE_ABI_VERSION 20u

typedef struct lpb_context lpb_context;
typedef struct lpb_extraction_plan lpb_extraction_plan;
typedef struct lpb_cleanup_plan lpb_cleanup_plan;
typedef struct lpb_confirmed_residue lpb_confirmed_residue;
typedef struct lpb_preservation_observation lpb_preservation_observation;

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


typedef struct lpb_media_range
{
    uint64_t offset;
    uint64_t length;
} lpb_media_range;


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


/* Test-only hook for verifying that cleaner consumes pinned in-memory snapshot and never reopens source path */
typedef void(LPB_CALL* lpb_cleaner_snapshot_callback)(void* user_data);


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

#ifdef __cplusplus
}

static_assert(sizeof(lpb_media_range) == 16, "lpb_media_range size mismatch");
#endif
