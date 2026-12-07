#pragma once

#include <stddef.h>
#include <stdint.h>

#ifdef _WIN32
#define LPB_VIDEO_PLAYER_CALL __cdecl
#else
#define LPB_VIDEO_PLAYER_CALL
#endif

#ifdef __cplusplus
extern "C" {
#endif

typedef struct lpb_video_player_handle lpb_video_player_handle;
typedef struct lpb_video_frame_session_handle lpb_video_frame_session_handle;

typedef enum lpb_video_player_status_v1
{
    LPB_VIDEO_PLAYER_OK = 0,
    LPB_VIDEO_PLAYER_INVALID_ARGUMENT = 1,
    LPB_VIDEO_PLAYER_UNSUPPORTED = 2,
    LPB_VIDEO_PLAYER_DECODE_FAILURE = 3,
    LPB_VIDEO_PLAYER_D3D11_FAILURE = 4,
    LPB_VIDEO_PLAYER_INTERNAL_ERROR = 5,
    LPB_VIDEO_PLAYER_CANCELLED = 6
} lpb_video_player_status_v1;

typedef enum lpb_video_waveform_status_v1
{
    LPB_VIDEO_WAVEFORM_OK = 0,
    LPB_VIDEO_WAVEFORM_NO_AUDIO = 1,
    LPB_VIDEO_WAVEFORM_SILENT = 2,
    LPB_VIDEO_WAVEFORM_ERROR = 3
} lpb_video_waveform_status_v1;

typedef enum lpb_video_player_state_enum_v1
{
    LPB_VIDEO_PLAYER_STATE_CLOSED = 0,
    LPB_VIDEO_PLAYER_STATE_OPENING = 1,
    LPB_VIDEO_PLAYER_STATE_READY = 2,
    LPB_VIDEO_PLAYER_STATE_PLAYING = 3,
    LPB_VIDEO_PLAYER_STATE_PAUSED = 4,
    LPB_VIDEO_PLAYER_STATE_ENDED = 5,
    LPB_VIDEO_PLAYER_STATE_ERROR = 6
} lpb_video_player_state_enum_v1;

typedef struct lpb_video_player_media_info_v1
{
    uint32_t struct_size;
    int32_t width;
    int32_t height;
    int32_t rotation_degrees;
    int32_t has_audio;
    int32_t used_hw_decode;
    int32_t is_hdr;
    int32_t reserved;
    int64_t duration_us;
    char codec_name[64];
    char pixel_format[32];
} lpb_video_player_media_info_v1;

typedef struct lpb_video_player_surface_v1
{
    uint32_t struct_size;
    int32_t is_nt_handle;
    uint64_t shared_handle;
    int32_t slot_index;
    int32_t width;
    int32_t height;
    int32_t used_gpu_blit;
    uint64_t surface_generation;
    uint64_t frame_serial;
    int64_t pts_us;
} lpb_video_player_surface_v1;

typedef void(LPB_VIDEO_PLAYER_CALL* lpb_video_player_frame_callback_v1)(
    void* context,
    uint64_t surface_generation,
    uint64_t frame_serial,
    int64_t pts_us,
    int32_t width,
    int32_t height);

#ifdef _WIN32
#define LPB_VIDEO_PLAYER_EXPORT __declspec(dllexport)
#else
#define LPB_VIDEO_PLAYER_EXPORT
#endif

LPB_VIDEO_PLAYER_EXPORT int32_t LPB_VIDEO_PLAYER_CALL lpb_video_player_create(
    uint64_t adapter_luid,
    int32_t headless,
    int32_t prefer_nt_handle,
    int32_t prefer_keyed_mutex,
    lpb_video_player_handle** out_handle);

LPB_VIDEO_PLAYER_EXPORT void LPB_VIDEO_PLAYER_CALL lpb_video_player_destroy(
    lpb_video_player_handle* handle);

LPB_VIDEO_PLAYER_EXPORT int32_t LPB_VIDEO_PLAYER_CALL lpb_video_player_open(
    lpb_video_player_handle* handle,
    const char* utf8_path,
    lpb_video_player_media_info_v1* out_info);

LPB_VIDEO_PLAYER_EXPORT int32_t LPB_VIDEO_PLAYER_CALL lpb_video_player_play(
    lpb_video_player_handle* handle);

LPB_VIDEO_PLAYER_EXPORT int32_t LPB_VIDEO_PLAYER_CALL lpb_video_player_pause(
    lpb_video_player_handle* handle);

LPB_VIDEO_PLAYER_EXPORT int32_t LPB_VIDEO_PLAYER_CALL lpb_video_player_stop(
    lpb_video_player_handle* handle);

LPB_VIDEO_PLAYER_EXPORT int32_t LPB_VIDEO_PLAYER_CALL lpb_video_player_seek(
    lpb_video_player_handle* handle,
    int64_t target_us,
    int32_t exact);

LPB_VIDEO_PLAYER_EXPORT int32_t LPB_VIDEO_PLAYER_CALL lpb_video_player_scrub_to(
    lpb_video_player_handle* handle,
    int64_t target_pts_us,
    int32_t prefer_fast_keyframe);

LPB_VIDEO_PLAYER_EXPORT int32_t LPB_VIDEO_PLAYER_CALL lpb_video_player_step_frame(
    lpb_video_player_handle* handle,
    int32_t delta);

LPB_VIDEO_PLAYER_EXPORT int32_t LPB_VIDEO_PLAYER_CALL lpb_video_player_set_loop(
    lpb_video_player_handle* handle,
    int32_t enabled,
    int64_t start_us,
    int64_t end_us);

LPB_VIDEO_PLAYER_EXPORT int32_t LPB_VIDEO_PLAYER_CALL lpb_video_player_set_audio(
    lpb_video_player_handle* handle,
    int32_t muted,
    float volume);

LPB_VIDEO_PLAYER_EXPORT int32_t LPB_VIDEO_PLAYER_CALL lpb_video_player_get_state(
    lpb_video_player_handle* handle,
    int32_t* out_state,
    int64_t* out_position_us,
    int64_t* out_duration_us);

LPB_VIDEO_PLAYER_EXPORT int32_t LPB_VIDEO_PLAYER_CALL lpb_video_player_get_shared_surface(
    lpb_video_player_handle* handle,
    lpb_video_player_surface_v1* out_surface);

LPB_VIDEO_PLAYER_EXPORT void LPB_VIDEO_PLAYER_CALL lpb_video_player_set_frame_callback(
    lpb_video_player_handle* handle,
    lpb_video_player_frame_callback_v1 callback,
    void* context);

LPB_VIDEO_PLAYER_EXPORT int32_t LPB_VIDEO_PLAYER_CALL lpb_video_player_verify_consumer_read(
    lpb_video_player_handle* handle,
    int32_t* out_non_black_pixels);

LPB_VIDEO_PLAYER_EXPORT int32_t LPB_VIDEO_PLAYER_CALL lpb_video_player_get_audio_stats(
    lpb_video_player_handle* handle,
    int32_t* out_queued_ms,
    uint64_t* out_submitted_frames,
    uint64_t* out_dropped_frames,
    uint64_t* out_underruns);

typedef struct lpb_video_frame_probe_v1
{
    uint32_t struct_size;
    int32_t display_width;
    int32_t display_height;
    int32_t rotation_degrees;
    int32_t is_hdr;
    int32_t has_audio;
    uint32_t total_frames;
    uint32_t reserved;
    int64_t duration_us;
    double fps;
} lpb_video_frame_probe_v1;

typedef int32_t(LPB_VIDEO_PLAYER_CALL* lpb_video_bgra_frame_callback_v1)(
    void* context,
    uint32_t emitted_index,
    int64_t pts_us,
    int32_t width,
    int32_t height,
    const uint8_t* bgra_pixels,
    int32_t stride_bytes);

LPB_VIDEO_PLAYER_EXPORT int32_t LPB_VIDEO_PLAYER_CALL lpb_video_probe_frame_timestamps(
    const char* utf8_path,
    int64_t* out_pts_us,
    uint32_t capacity,
    uint32_t* out_count,
    lpb_video_frame_probe_v1* out_probe);

LPB_VIDEO_PLAYER_EXPORT int32_t LPB_VIDEO_PLAYER_CALL lpb_video_extract_frame_bgra32(
    const char* utf8_path,
    int64_t target_pts_us,
    int32_t target_frame_index,
    uint32_t max_dimension,
    int32_t exact_seek,
    uint8_t* out_bgra,
    uint32_t out_capacity,
    int32_t* out_width,
    int32_t* out_height,
    int64_t* out_selected_pts_us);

LPB_VIDEO_PLAYER_EXPORT int32_t LPB_VIDEO_PLAYER_CALL lpb_video_extract_frame_batch_bgra32(
    const char* utf8_path,
    int64_t start_pts_us,
    int64_t end_pts_us,
    uint32_t max_dimension,
    uint32_t max_frames,
    lpb_video_bgra_frame_callback_v1 callback,
    void* context,
    uint32_t* out_emitted_count);

LPB_VIDEO_PLAYER_EXPORT int32_t LPB_VIDEO_PLAYER_CALL lpb_video_extract_waveform_v1(
    const char* utf8_path,
    uint32_t bucket_count,
    float* out_peaks,
    uint32_t* out_count,
    int32_t* out_waveform_status);

LPB_VIDEO_PLAYER_EXPORT int32_t LPB_VIDEO_PLAYER_CALL lpb_video_frame_session_open(
    const char* utf8_path,
    lpb_video_frame_probe_v1* out_probe,
    lpb_video_frame_session_handle** out_session);

LPB_VIDEO_PLAYER_EXPORT void LPB_VIDEO_PLAYER_CALL lpb_video_frame_session_destroy(
    lpb_video_frame_session_handle* session);

LPB_VIDEO_PLAYER_EXPORT int32_t LPB_VIDEO_PLAYER_CALL lpb_video_frame_session_get_timestamps(
    lpb_video_frame_session_handle* session,
    int64_t* out_pts_us,
    uint8_t* out_keyframe_flags,
    uint32_t capacity,
    uint32_t* out_count);

LPB_VIDEO_PLAYER_EXPORT int32_t LPB_VIDEO_PLAYER_CALL lpb_video_frame_session_extract_frame_bgra32(
    lpb_video_frame_session_handle* session,
    int32_t frame_index,
    int64_t target_pts_us,
    uint32_t max_dimension,
    const int32_t* cancel_flag,
    uint8_t* out_bgra,
    uint32_t out_capacity,
    int32_t* out_width,
    int32_t* out_height,
    int64_t* out_selected_pts_us);

LPB_VIDEO_PLAYER_EXPORT int32_t LPB_VIDEO_PLAYER_CALL lpb_video_frame_session_extract_indices_bgra32(
    lpb_video_frame_session_handle* session,
    const int32_t* frame_indices,
    uint32_t index_count,
    uint32_t max_dimension,
    const int32_t* cancel_flag,
    lpb_video_bgra_frame_callback_v1 callback,
    void* context,
    uint32_t* out_emitted_count);

#ifdef __cplusplus
}

static_assert(sizeof(lpb_video_player_media_info_v1) == 136U);
static_assert(sizeof(lpb_video_player_surface_v1) == 56U);
static_assert(sizeof(lpb_video_frame_probe_v1) == 48U);
#endif
