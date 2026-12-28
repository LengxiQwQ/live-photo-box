#pragma once

#include "livephotobox_native.h"
#include "containers/isobmff.h"

namespace lpb::media {

lpb_result probe_video_reader(lpb_context*, const lpb::random_access_reader&,
    lpb_video_item_facts*, uint32_t* reflection = nullptr) noexcept;

// Internal deployment facts; not a public C ABI or request-specific promise.
enum class mf_deployment_state { available, component_missing, encoder_absent, probe_failure };
struct mf_deployment_probe {
    mf_deployment_state state{mf_deployment_state::probe_failure};
    uint32_t error_code{};
    const char* reason{"MFProbeFailure: deployment query did not complete."};
    bool permits_h264_fallback() const noexcept {
        return state == mf_deployment_state::component_missing || state == mf_deployment_state::encoder_absent;
    }
};
mf_deployment_probe probe_software_video_encoder(lpb_context* context, lpb_video_codec codec) noexcept;
// Only an exact required-file open error can establish component absence.
mf_deployment_state classify_mf_component_open_error(uint32_t error) noexcept;
#if defined(LPB_P8_MF_TEST_SEAM)
// Compiled into the standalone synthetic smoke executable only. No DLL export.
void set_synthetic_mf_probe(mf_deployment_state state) noexcept;
void clear_synthetic_mf_probe() noexcept;
#endif

// Deployment availability only: enumerate/activate approved synchronous software
// NV12 encoders. Request-specific type negotiation remains in conversion.
bool software_video_encoder_available(lpb_context* context, lpb_video_codec codec) noexcept;

lpb_result probe_video_file(
    lpb_context* context,
    const char* video_path,
    lpb_video_item_facts* out_video_facts, uint32_t* reflection = nullptr) noexcept;

lpb_result remux_video_file(
    lpb_context* context,
    const char* input_video_path,
    const char* output_video_path,
    lpb_video_container target_container,
    lpb_video_preservation_result_v1* out_preservation = nullptr,
    lpb_video_preservation_result_v2* out_complete_proof = nullptr) noexcept;

lpb_result transcode_video_file(
    lpb_context* context,
    const char* input_video_path,
    const char* output_video_path,
    lpb_video_container target_container,
    lpb_video_codec target_codec,
    int32_t crf,
    char* out_encoder_used,
    size_t encoder_buf_len,
    lpb_video_backend_diagnostics* out_diagnostics = nullptr,
    lpb_video_preservation_result_v1* out_preservation = nullptr,
    lpb_video_preservation_result_v2* out_complete_proof = nullptr,
    bool repair_orientation = false, bool display_area_policy = false, bool keep_stabilization_edges = false,
    bool all_intra = false, bool prefer_hardware = false) noexcept;

lpb_result probe_video_display_geometry(lpb_context*, const char*, uint32_t* edges) noexcept;
lpb_result probe_video_target_normalization(lpb_context*, const char*, int32_t require_mp4_ftyp, int32_t* out_needs_normalization) noexcept;

lpb_result extract_video_frame(
    lpb_context* context,
    const char* input_video_path,
    const char* output_image_path,
    const char* metadata_source_image_path,
    const lpb_extract_video_frame_request_v1* request,
    lpb_extracted_frame_info_v1* out_info) noexcept;

lpb_result extract_video_timeline_frames(
    lpb_context* context,
    const char* input_video_path,
    const char* output_directory_utf8,
    uint32_t max_dimension,
    uint32_t max_frames,
    int32_t quality,
    lpb_timeline_frame_entry_v1* out_entries,
    uint32_t entries_capacity,
    uint32_t* out_count) noexcept;

lpb_result extract_audio_waveform(
    lpb_context* context,
    const char* input_video_path,
    uint32_t bucket_count,
    float* out_peaks,
    uint32_t peaks_capacity,
    uint32_t* out_count) noexcept;

lpb_result edit_video(
    lpb_context* context,
    const char* input_video_path,
    const char* output_video_path,
    const lpb_edit_video_request_v1* request,
    lpb_edit_video_result_v1* out_result) noexcept;

lpb_result edit_image(
    lpb_context* context,
    const char* input_image_path,
    const char* output_image_path,
    const lpb_edit_image_request_v1* request) noexcept;

lpb_result edit_video_frames(
    lpb_context* context,
    const char* input_video_path,
    const char* output_video_path,
    const lpb_edit_video_request_v1* request,
    const lpb_edit_video_frame_op_v1* ops,
    uint32_t op_count,
    lpb_edit_video_result_v1* out_result) noexcept;

bool decode_image_file_to_upright_rgb24(
    lpb_context* context,
    const char* image_path_utf8,
    std::vector<uint8_t>& out_rgb,
    uint32_t& out_w,
    uint32_t& out_h) noexcept;

void compose_rgb24_to_canvas(
    const uint8_t* src_rgb,
    uint32_t src_w,
    uint32_t src_h,
    uint32_t dst_w,
    uint32_t dst_h,
    uint32_t fit_mode,
    std::vector<uint8_t>& out_rgb);

lpb_result encode_image_sequence(
    lpb_context* context,
    const char* output_video_path,
    const lpb_encode_image_sequence_request_v1* request,
    const lpb_image_sequence_item_v1* items,
    uint32_t item_count,
    lpb_edit_video_result_v1* out_result) noexcept;

} // namespace lpb::media
