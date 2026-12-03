#pragma once

#include "binary/portable_io.h"
#include "livephotobox_native.h"
#include "media/video_sidecar_abi.h"
#include "containers/isobmff_video_profile.h"
#include "platform/windows_filesystem.h"

#include <array>

struct lpb_context;

namespace lpb::media
{

struct video_sidecar_bridge_result
{
    lpb_result native_result{LPB_RESULT_INTERNAL_ERROR};
    lpb_video_sidecar_result_v1 sidecar_result{};
    std::array<char, 256> reason{};
    uint32_t dropped_aux_video{};
    uint32_t dropped_mebx{};
    uint32_t dropped_other{};
    bool stream_copied{};
    bool used_hardware{};
    bool hardware_fallback{};
    int32_t hardware_fallback_error{};
};

bool is_sidecar_hardware_encoder_name(const char* name) noexcept;

bool probe_video_sidecar_hardware(uint32_t& compiled_flags, uint32_t& available_flags) noexcept;

video_sidecar_bridge_result run_video_sidecar_transcode(
    lpb_context* context,
    const lpb::random_access_reader& input,
    windows_owned_output& output,
    lpb_video_container target_container,
    lpb_video_codec target_codec,
    int32_t crf,
    bool native_transplants_mebx,
    const isobmff_video_profile& source_profile,
    bool compatible_profile = false, bool all_intra = false, bool aac_audio = false, uint32_t reflection = 0,
    bool display_area_policy = false, bool keep_stabilization_edges = false,
    bool prefer_hardware = false) noexcept;

struct video_sidecar_extract_frames_bridge_result
{
    lpb_result native_result{LPB_RESULT_INTERNAL_ERROR};
    lpb_video_sidecar_extract_frames_result_v1 sidecar_result{};
    std::array<char, 256> reason{};
};

video_sidecar_extract_frames_bridge_result run_video_sidecar_extract_frames(
    lpb_context* context,
    const lpb::random_access_reader& input,
    const lpb_video_sidecar_extract_frames_request_v1& request,
    lpb_video_sidecar_frame_callback_v1 frame_callback,
    void* frame_callback_context) noexcept;

struct video_sidecar_edit_bridge_result
{
    lpb_result native_result{LPB_RESULT_INTERNAL_ERROR};
    lpb_video_sidecar_edit_result_v1 sidecar_result{};
    std::array<char, 256> reason{};
};

video_sidecar_edit_bridge_result run_video_sidecar_edit(
    lpb_context* context,
    const lpb::random_access_reader& input,
    windows_owned_output& output,
    const lpb_video_sidecar_edit_request_v1& request) noexcept;

video_sidecar_edit_bridge_result run_video_sidecar_edit_frames(
    lpb_context* context,
    const lpb::random_access_reader& input,
    windows_owned_output& output,
    const lpb_video_sidecar_edit_request_v1& request,
    const lpb_video_sidecar_frame_op_v1* ops,
    uint32_t op_count) noexcept;

} // namespace lpb::media
