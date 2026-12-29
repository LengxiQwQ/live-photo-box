#pragma once

#include <stddef.h>
#include <stdint.h>

#ifdef _WIN32
#define LPB_VIDEO_SIDECAR_CALL __cdecl
#else
#define LPB_VIDEO_SIDECAR_CALL
#endif

#define LPB_VIDEO_SIDECAR_ABI_MAJOR 1U
#define LPB_VIDEO_SIDECAR_ABI_MINOR 7U
#define LPB_VIDEO_SIDECAR_VERSION_CAPACITY 32U
#define LPB_VIDEO_SIDECAR_ENCODER_CAPACITY 32U

enum lpb_video_sidecar_status_code_v1
{
    LPB_VIDEO_SIDECAR_OK = 0,
    LPB_VIDEO_SIDECAR_INVALID_ARGUMENT = 1,
    LPB_VIDEO_SIDECAR_UNSUPPORTED = 2,
    LPB_VIDEO_SIDECAR_CANCELLED = 3,
    LPB_VIDEO_SIDECAR_IO_FAILURE = 4,
    LPB_VIDEO_SIDECAR_DECODE_FAILURE = 5,
    LPB_VIDEO_SIDECAR_ENCODE_FAILURE = 6,
    LPB_VIDEO_SIDECAR_MUX_FAILURE = 7,
    LPB_VIDEO_SIDECAR_ABI_MISMATCH = 8,
    LPB_VIDEO_SIDECAR_INTERNAL_ERROR = 9
};

enum lpb_video_sidecar_capability_v1
{
    LPB_VIDEO_SIDECAR_CAP_TRANSCODE = 1U << 0U,
    LPB_VIDEO_SIDECAR_CAP_H264 = 1U << 1U,
    LPB_VIDEO_SIDECAR_CAP_HEVC = 1U << 2U,
    LPB_VIDEO_SIDECAR_CAP_H264_10BIT = 1U << 3U,
    LPB_VIDEO_SIDECAR_CAP_HEVC_10BIT = 1U << 4U,
    LPB_VIDEO_SIDECAR_CAP_HW_H264_NVENC = 1U << 5U,
    LPB_VIDEO_SIDECAR_CAP_HW_HEVC_NVENC = 1U << 6U,
    LPB_VIDEO_SIDECAR_CAP_HW_H264_MF = 1U << 7U,
    LPB_VIDEO_SIDECAR_CAP_HW_HEVC_MF = 1U << 8U
};

enum lpb_video_sidecar_hw_encoder_flag_v1
{
    LPB_VIDEO_SIDECAR_HW_H264_NVENC = 1U << 0U,
    LPB_VIDEO_SIDECAR_HW_HEVC_NVENC = 1U << 1U,
    LPB_VIDEO_SIDECAR_HW_H264_MF = 1U << 2U,
    LPB_VIDEO_SIDECAR_HW_HEVC_MF = 1U << 3U
};

enum lpb_video_sidecar_codec_v1
{
    LPB_VIDEO_SIDECAR_CODEC_COPY = 0,
    LPB_VIDEO_SIDECAR_CODEC_H264 = 1,
    LPB_VIDEO_SIDECAR_CODEC_HEVC = 2
};

enum lpb_video_sidecar_request_flag_v1
{
    // Native has independently validated the source track and will transplant
    // its exact MEBX bytes/timing into the separately staged final container.
    LPB_VIDEO_SIDECAR_REQUEST_NATIVE_TRANSPLANTS_MEBX = 1U << 0U,
    // Source facts came from Native's strict ISO-BMFF profile inspection.
    LPB_VIDEO_SIDECAR_REQUEST_NATIVE_SOURCE_PROFILE = 1U << 1U,
    // Compatible profile: drop auxiliary video tracks/mebx, physically rotate pixels to 0
    LPB_VIDEO_SIDECAR_REQUEST_COMPATIBLE_PROFILE = 1U << 2U,
    // Private Native media preparation requirement: every video sample is independently decodable.
    LPB_VIDEO_SIDECAR_REQUEST_ALL_INTRA = 1U << 3U,
    LPB_VIDEO_SIDECAR_REQUEST_AAC_AUDIO = 1U << 4U,
    LPB_VIDEO_SIDECAR_REQUEST_FLIP_HORIZONTAL = 1U << 5U,
    LPB_VIDEO_SIDECAR_REQUEST_FLIP_VERTICAL = 1U << 6U,
    LPB_VIDEO_SIDECAR_REQUEST_DISPLAY_AREA = 1U << 7U,
    LPB_VIDEO_SIDECAR_REQUEST_KEEP_EDGES = 1U << 8U,
    // Prefer GPU hardware-accelerated video encoding (NVENC / MF HW) with automatic CPU fallback.
    LPB_VIDEO_SIDECAR_REQUEST_PREFER_HARDWARE = 1U << 9U
};

enum lpb_video_sidecar_result_flag_v1
{
    LPB_VIDEO_SIDECAR_RESULT_FLAG_STREAM_COPIED = 1U << 0U,
    // Set in lpb_video_sidecar_result_v1::reserved[3] and lpb_video_sidecar_edit_result_v1::reserved
    // when hardware encoding was requested but fell back to CPU software encoding.
    // The corresponding FFmpeg open/probe error code is reported in library_error.
    LPB_VIDEO_SIDECAR_RESULT_FLAG_HW_FALLBACK = 1U << 1U
};

enum lpb_video_sidecar_container_v1
{
    LPB_VIDEO_SIDECAR_CONTAINER_MOV = 1,
    LPB_VIDEO_SIDECAR_CONTAINER_MP4 = 2
};

enum lpb_video_sidecar_io_status_v1
{
    LPB_VIDEO_SIDECAR_IO_OK = 0,
    LPB_VIDEO_SIDECAR_IO_EOF = 1,
    LPB_VIDEO_SIDECAR_IO_CANCELLED = 2,
    LPB_VIDEO_SIDECAR_IO_ERROR = 3
};

typedef int32_t(LPB_VIDEO_SIDECAR_CALL* lpb_video_sidecar_read_v1)(
    void* context,
    uint8_t* destination,
    uint32_t capacity,
    uint32_t* bytes_read);
typedef int32_t(LPB_VIDEO_SIDECAR_CALL* lpb_video_sidecar_seek_v1)(
    void* context,
    int64_t offset,
    int32_t whence,
    int64_t* position);
typedef int32_t(LPB_VIDEO_SIDECAR_CALL* lpb_video_sidecar_size_v1)(
    void* context,
    uint64_t* size);
typedef int32_t(LPB_VIDEO_SIDECAR_CALL* lpb_video_sidecar_write_v1)(
    void* context,
    const uint8_t* source,
    uint32_t size,
    uint32_t* bytes_written);
typedef int32_t(LPB_VIDEO_SIDECAR_CALL* lpb_video_sidecar_cancelled_v1)(
    void* context,
    uint32_t* is_cancelled);

typedef struct lpb_video_sidecar_abi_info_v1
{
    uint32_t struct_size;
    uint32_t abi_major;
    uint32_t abi_minor;
    uint32_t capability_flags;
    uint32_t avformat_version;
    uint32_t avcodec_version;
    uint32_t avutil_version;
    uint32_t swscale_version;
    uint32_t maximum_pixel_depth;
    uint32_t reserved[3];
    char library_version[LPB_VIDEO_SIDECAR_VERSION_CAPACITY];
} lpb_video_sidecar_abi_info_v1;

typedef struct lpb_video_sidecar_io_v1
{
    uint32_t struct_size;
    uint32_t reserved;
    void* input_context;
    lpb_video_sidecar_read_v1 input_read;
    lpb_video_sidecar_seek_v1 input_seek;
    lpb_video_sidecar_size_v1 input_size;
    void* output_context;
    lpb_video_sidecar_write_v1 output_write;
    lpb_video_sidecar_seek_v1 output_seek;
    lpb_video_sidecar_size_v1 output_size;
    lpb_video_sidecar_cancelled_v1 is_cancelled;
    void* cancellation_context;
} lpb_video_sidecar_io_v1;

typedef struct lpb_video_sidecar_request_v1
{
    uint32_t struct_size;
    uint32_t target_codec;
    uint32_t target_container;
    int32_t crf;
    uint32_t flags;
    uint32_t reserved[3];
    int32_t source_color_range;
    int32_t source_color_primaries;
    int32_t source_color_transfer;
    int32_t source_color_matrix;
    uint32_t source_pixel_depth;
} lpb_video_sidecar_request_v1;

typedef struct lpb_video_sidecar_adapter_v1 {
    uint64_t luid;
    uint32_t vendor_id;
    uint32_t reserved;
} lpb_video_sidecar_adapter_v1;

typedef struct lpb_video_sidecar_request_v2 {
    lpb_video_sidecar_request_v1 base;
    lpb_video_sidecar_adapter_v1 adapter;
} lpb_video_sidecar_request_v2;

typedef struct lpb_video_sidecar_result_v1
{
    uint32_t struct_size;
    int32_t status;
    int32_t library_error;
    uint32_t selected_capability;
    uint32_t target_codec;
    uint32_t output_width;
    uint32_t output_height;
    uint32_t output_pixel_depth;
    uint64_t video_frames;
    uint64_t audio_packets;
    uint64_t other_packets;
    uint64_t output_bytes;
    int32_t color_range;
    int32_t color_primaries;
    int32_t color_transfer;
    int32_t color_matrix;
    int32_t time_base_numerator;
    int32_t time_base_denominator;
    uint32_t reserved[4];
    char encoder_name[LPB_VIDEO_SIDECAR_ENCODER_CAPACITY];
    char library_version[LPB_VIDEO_SIDECAR_VERSION_CAPACITY];
} lpb_video_sidecar_result_v1;

typedef struct lpb_video_sidecar_hardware_info_v1
{
    uint32_t struct_size;
    uint32_t compiled_hw_flags;
    uint32_t available_hw_flags;
    uint32_t reserved[5];
} lpb_video_sidecar_hardware_info_v1;

typedef int32_t(LPB_VIDEO_SIDECAR_CALL* lpb_video_sidecar_frame_callback_v1)(
    void* callback_context,
    uint32_t frame_index,
    int64_t pts_us,
    uint32_t width,
    uint32_t height,
    const uint8_t* rgb24_pixels,
    uint32_t stride_bytes);

typedef struct lpb_video_sidecar_extract_frames_request_v1
{
    uint32_t struct_size;
    uint32_t mode; // 0 = single target frame, 1 = all timeline frames
    int64_t target_pts_us;
    int32_t target_frame_index; // < 0 selects closest to target_pts_us
    uint32_t max_dimension;     // 0 = native size, > 0 bounds max(width, height)
    uint32_t max_frames;        // 0 = default (300)
    uint32_t reserved[3];
} lpb_video_sidecar_extract_frames_request_v1;

typedef struct lpb_video_sidecar_extract_frames_result_v1
{
    uint32_t struct_size;
    int32_t status;
    int32_t library_error;
    uint32_t output_width;
    uint32_t output_height;
    uint32_t selected_frame_index;
    int64_t selected_pts_us;
    uint64_t duration_us;
    uint32_t total_frames;
    uint32_t emitted_frames;
    uint32_t reserved[2];
} lpb_video_sidecar_extract_frames_result_v1;

typedef int32_t(LPB_VIDEO_SIDECAR_CALL* lpb_video_sidecar_query_fn_v1)(
    lpb_video_sidecar_abi_info_v1* info);
typedef int32_t(LPB_VIDEO_SIDECAR_CALL* lpb_video_sidecar_probe_hw_fn_v1)(
    lpb_video_sidecar_hardware_info_v1* info);
typedef int32_t(LPB_VIDEO_SIDECAR_CALL* lpb_video_sidecar_transcode_fn_v1)(
    const lpb_video_sidecar_request_v1* request,
    const lpb_video_sidecar_io_v1* io,
    lpb_video_sidecar_result_v1* result);
typedef int32_t(LPB_VIDEO_SIDECAR_CALL* lpb_video_sidecar_extract_frames_fn_v1)(
    const lpb_video_sidecar_extract_frames_request_v1* request,
    const lpb_video_sidecar_io_v1* io,
    lpb_video_sidecar_frame_callback_v1 frame_callback,
    void* frame_callback_context,
    lpb_video_sidecar_extract_frames_result_v1* result);

enum lpb_video_sidecar_edit_flag_v1
{
    LPB_VIDEO_SIDECAR_EDIT_FLAG_FIT_COVER_CROP = 1U
};

typedef struct lpb_video_sidecar_edit_request_v1
{
    uint32_t struct_size;
    uint32_t target_container;
    uint32_t target_codec;
    int32_t crf;
    int32_t rotation_degrees;
    uint32_t flip_horizontal;
    uint32_t remove_audio;
    uint32_t volume_percent;
    uint32_t prefer_hardware;
    uint32_t reserved;
    int64_t trim_start_us;
    int64_t trim_end_us;
} lpb_video_sidecar_edit_request_v1;

typedef struct lpb_video_sidecar_edit_request_v2 {
    lpb_video_sidecar_edit_request_v1 base;
    lpb_video_sidecar_adapter_v1 adapter;
} lpb_video_sidecar_edit_request_v2;

typedef struct lpb_video_sidecar_edit_result_v1
{
    uint32_t struct_size;
    int32_t status;
    int32_t library_error;
    uint32_t output_width;
    uint32_t output_height;
    uint32_t has_audio;
    uint32_t used_hardware;
    uint32_t reserved;
    uint64_t video_frames;
    uint64_t duration_us;
    char encoder_name[LPB_VIDEO_SIDECAR_ENCODER_CAPACITY];
} lpb_video_sidecar_edit_result_v1;

typedef int32_t(LPB_VIDEO_SIDECAR_CALL* lpb_video_sidecar_edit_fn_v1)(
    const lpb_video_sidecar_edit_request_v1* request,
    const lpb_video_sidecar_io_v1* io,
    lpb_video_sidecar_edit_result_v1* result);

enum lpb_video_frame_op_kind_v1
{
    LPB_VIDEO_FRAME_OP_DELETE = 1,
    LPB_VIDEO_FRAME_OP_REPLACE_RGB = 2,
    LPB_VIDEO_FRAME_OP_INSERT_RGB = 3,
    LPB_VIDEO_FRAME_OP_FREEZE_COPY = 4,
    LPB_VIDEO_FRAME_OP_MUTE_AUDIO_RANGE = 5,
    LPB_VIDEO_FRAME_OP_TIMELINE_VIDEO_SEGMENT = 6,
    LPB_VIDEO_FRAME_OP_TIMELINE_FREEZE_CLIP = 7,
    LPB_VIDEO_FRAME_OP_TIMELINE_IMAGE_CLIP = 8,
    LPB_VIDEO_FRAME_OP_TIMELINE_AUDIO_SEGMENT = 9,
    LPB_VIDEO_FRAME_OP_TIMELINE_EXTERNAL_VIDEO_CLIP = 10
};

typedef struct lpb_video_sidecar_frame_op_v1
{
    uint32_t struct_size;
    uint32_t kind;
    int32_t frame_index;
    uint32_t rgb_width;
    uint32_t rgb_height;
    uint32_t rgb_stride;
    int64_t duration_us;
    const uint8_t* rgb24_pixels;
} lpb_video_sidecar_frame_op_v1;

typedef int32_t(LPB_VIDEO_SIDECAR_CALL* lpb_video_sidecar_edit_frames_fn_v1)(
    const lpb_video_sidecar_edit_request_v1* request,
    const lpb_video_sidecar_frame_op_v1* ops,
    uint32_t op_count,
    const lpb_video_sidecar_io_v1* io,
    lpb_video_sidecar_edit_result_v1* result);

typedef int32_t(LPB_VIDEO_SIDECAR_CALL* lpb_video_sidecar_encode_images_fn_v1)(
    const lpb_video_sidecar_edit_request_v1* request,
    const lpb_video_sidecar_frame_op_v1* frames,
    uint32_t frame_count,
    const lpb_video_sidecar_io_v1* io,
    lpb_video_sidecar_edit_result_v1* result);

#ifdef __cplusplus
static_assert(offsetof(lpb_video_sidecar_abi_info_v1, library_version) == 48U);
static_assert(sizeof(lpb_video_sidecar_hardware_info_v1) == 32U);
static_assert(sizeof(lpb_video_sidecar_extract_frames_request_v1) == 40U);
static_assert(sizeof(lpb_video_sidecar_extract_frames_result_v1) == 56U);
static_assert(sizeof(lpb_video_sidecar_edit_request_v1) == 56U);
static_assert(offsetof(lpb_video_sidecar_edit_request_v1, reserved) == 36U);
static_assert(sizeof(lpb_video_sidecar_edit_result_v1) == 80U);
static_assert(sizeof(lpb_video_sidecar_frame_op_v1) == 40U);
static_assert(offsetof(lpb_video_sidecar_request_v1, crf) == 12U);
static_assert(sizeof(lpb_video_sidecar_request_v1) == 52U);
static_assert(offsetof(lpb_video_sidecar_result_v1, video_frames) == 32U);
static_assert(offsetof(lpb_video_sidecar_io_v1, input_context) == 8U);
#endif
