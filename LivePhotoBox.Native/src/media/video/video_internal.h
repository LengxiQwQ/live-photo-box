#pragma once

#include "containers/isobmff_track_graph.h"
#include "media/video_converter.h"
#include "media/video_display_geometry.h"
#include "media/media_inspector.h"
#include "foundation/internal.h"
#include "foundation/sha256_core.h"
#include "binary/binary_io.h"
#include "containers/isobmff.h"
#include "containers/isobmff_mebx_transplant.h"
#include "containers/remux_byte_proof.h"
#include "containers/isobmff_video_profile.h"
#include "media/video_sidecar_bridge.h"
#include "media/video_sync_samples.h"
#include "media/video_sidecar_loader.h"
#include "media/video_presentation_timing.h"
#include "media/h264_order_proof.h"
#include "platform/windows_filesystem.h"
#include <filesystem>
#include <array>
#include <vector>
#include <string_view>
#include <cmath>
#include <algorithm>
#include <memory>
#include <limits>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <iterator>

#ifndef NOMINMAX
#define NOMINMAX
#endif

#include <windows.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mftransform.h>
#include <mfreadwrite.h>
#include <mferror.h>
#include <codecapi.h>

#pragma comment(lib, "mfplat.lib")
#pragma comment(lib, "mfreadwrite.lib")
#pragma comment(lib, "mfuuid.lib")

namespace lpb::target {
lpb_result apple_movie(lpb_context*, const std::vector<uint8_t>&, int64_t,
    const std::string&, std::vector<uint8_t>&);
}

namespace lpb::media {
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
}

namespace fs = std::filesystem;

namespace lpb::media::video_detail {

mf_deployment_probe preflight_mf_modules() noexcept;

struct mf_byte_stream_closer {
    void operator()(IMFByteStream* stream) const noexcept {
        if (stream) { static_cast<void>(stream->Close()); stream->Release(); }
    }
};

template <typename T>
class mf_owned_ptr final {
public:
    mf_owned_ptr() noexcept = default;
    explicit mf_owned_ptr(T* value) noexcept : value_(value) {}
    ~mf_owned_ptr() { reset(); }
    mf_owned_ptr(const mf_owned_ptr&) = delete;
    mf_owned_ptr& operator=(const mf_owned_ptr&) = delete;
    mf_owned_ptr(mf_owned_ptr&& other) noexcept : value_(other.detach()) {}
    mf_owned_ptr& operator=(mf_owned_ptr&& other) noexcept {
        if (this != &other) reset(other.detach());
        return *this;
    }

    T* get() const noexcept { return value_; }
    T** put() noexcept {
        reset();
        return &value_;
    }
    explicit operator bool() const noexcept { return value_ != nullptr; }
    T* operator->() const noexcept { return value_; }
    T* detach() noexcept {
        T* value = value_;
        value_ = nullptr;
        return value;
    }
    void reset(T* value = nullptr) noexcept {
        if (value_ != nullptr) value_->Release();
        value_ = value;
    }

private:
    T* value_{};
};

struct mf_activation_list final {
    IMFActivate** values{};
    UINT32 count{};
    ~mf_activation_list() {
        if (values != nullptr) {
            for (UINT32 index = 0U; index < count; ++index) {
                if (values[index] != nullptr) {
                    // ActivateObject retains the created encoder. Release of
                    // IMFActivate alone does not complete its shutdown protocol.
                    // Retire every activation before releasing the list, also
                    // on capability probes and failed negotiation exits.
                    static_cast<void>(values[index]->ShutdownObject());
                    values[index]->Release();
                }
            }
            CoTaskMemFree(values);
        }
    }
};

class mf_runtime_guard final {
public:
    mf_runtime_guard() noexcept = default;
    ~mf_runtime_guard() {
        if (mf_started_) static_cast<void>(MFShutdown());
        if (com_initialized_) CoUninitialize();
    }
    mf_runtime_guard(const mf_runtime_guard&) = delete;
    mf_runtime_guard& operator=(const mf_runtime_guard&) = delete;

    bool start(lpb_context* context) noexcept {
        probe_ = preflight_mf_modules();
        if (probe_.state != mf_deployment_state::available) {
            set_error(context, probe_.reason); return false;
        }
        const HRESULT com_hr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
        com_initialized_ = SUCCEEDED(com_hr);
        if (FAILED(com_hr) && com_hr != RPC_E_CHANGED_MODE) {
            probe_ = {mf_deployment_state::probe_failure, static_cast<uint32_t>(com_hr), "MFProbeFailure: COM initialization failed; no retry."};
            set_error(context, probe_.reason);
            return false;
        }
        const HRESULT mf_hr = MFStartup(MF_VERSION, MFSTARTUP_FULL);
        if (FAILED(mf_hr)) {
            probe_ = {mf_deployment_state::probe_failure, static_cast<uint32_t>(mf_hr), "MFProbeFailure: MFStartup failed; no retry."};
            set_error(context, probe_.reason);
            return false;
        }
        mf_started_ = true;
        return true;
    }
    mf_deployment_probe probe() const noexcept { return probe_; }

private:
    bool com_initialized_{};
    bool mf_started_{};
    mf_deployment_probe probe_{};
};

struct mf_retained_video_sample {
    mf_owned_ptr<IMFSample> sample;
    LONGLONG time_100ns{};
    LONGLONG duration_100ns{};
    DWORD buffer_count{};
    uint64_t byte_count{};
    UINT32 clean_point{};
    UINT64 decode_timestamp{};
    bool clean_point_present{};
    bool decode_timestamp_present{};
};

struct mf_retained_audio_sample {
    mf_owned_ptr<IMFSample> sample;
    LONGLONG time_100ns{};
    LONGLONG duration_100ns{};
    DWORD buffer_count{};
    DWORD byte_count{};
};

enum class mf_encoder_drain_status {
    need_input,
    failed,
    cancelled
};

struct mf_media_sink_owner final {
    IMFMediaSink* value{};
    mf_media_sink_owner() noexcept = default;
    mf_media_sink_owner(const mf_media_sink_owner&) = delete;
    mf_media_sink_owner& operator=(const mf_media_sink_owner&) = delete;
    ~mf_media_sink_owner() { static_cast<void>(close()); }
    HRESULT close() noexcept {
        IMFMediaSink* sink = value;
        value = nullptr;
        if (sink == nullptr) return S_OK;
        const HRESULT hr = sink->Shutdown();
        sink->Release();
        return hr;
    }
};

void set_backend_diagnostics(
    lpb_video_backend_diagnostics* diagnostics,
    lpb_video_backend_kind backend,
    lpb_video_hardware_mode hardware_mode,
    bool fallback_occurred,
    const char* selected_encoder,
    const char* fallback_reason) noexcept;
uint32_t diagnostic_fourcc(char a, char b, char c, char d) noexcept;
bool video_profile_token(
    const isobmff_video_profile& profile,
    char* destination,
    size_t capacity) noexcept;
bool profile_only_identity(
    const isobmff_video_profile& input,
    char* destination,
    size_t capacity) noexcept;
bool remux_identity(
    const isobmff_video_profile& input,
    const isobmff_video_profile& output,
    char* destination,
    size_t capacity) noexcept;
bool media_foundation_identity(
    const isobmff_video_profile& input,
    const isobmff_video_profile* output,
    lpb_video_codec encoder_codec,
    char* destination,
    size_t capacity) noexcept;
bool sidecar_identity(
    char phase,
    const char* runtime_version,
    const char* encoder,
    const isobmff_video_profile& input,
    const isobmff_video_profile* output,
    char* destination,
    size_t capacity) noexcept;
bool map_profile_color_to_media_foundation(
    const isobmff_video_profile& profile,
    UINT32& primaries,
    UINT32& transfer,
    UINT32& matrix,
    UINT32& nominal_range) noexcept;
bool read_all_bytes(const lpb::random_access_reader& source,
    std::vector<uint8_t>& output) noexcept;
bool read_metadata_bytes(const lpb::random_access_reader& reader,
    std::vector<uint8_t>& bytes, std::vector<isobmff_media_data_range>& mdats) noexcept;
bool read_moov_display_metadata_bytes(const lpb::random_access_reader& reader,
    std::vector<uint8_t>& bytes) noexcept;
bool record_static_preservation(std::span<const uint8_t> source,
    std::span<const uint8_t> output, lpb_video_preservation_result_v1* result,
    std::span<const isobmff_media_data_range> source_mdats = {},
    std::span<const isobmff_media_data_range> output_mdats = {}, bool auxiliary_copy = false,
    bool aperture_retired = false, bool hdr_degraded_to_sdr = false,
    bool compatible_source_extras = false) noexcept;
lpb_result remux_video_reader(
    lpb_context* context,
    const lpb::random_access_reader& source,
    const char* output_video_path,
    lpb_video_container target_container,
    windows_owned_output* consumed_stage = nullptr,
    std::span<const uint8_t> preservation_source = {},
    const std::vector<isobmff_mebx_track_facts>* preserved_mebx = nullptr,
    const isobmff_video_presentation_timeline* expected_timeline = nullptr,
    lpb_video_preservation_result_v1* out_preservation = nullptr,
    lpb_video_preservation_result_v2* out_complete_proof = nullptr) noexcept;
bool snapshot_mf_video_sample(
    IMFSample* sample,
    mf_retained_video_sample& facts) noexcept;
bool same_mf_video_sample_facts(
    const mf_retained_video_sample& left,
    const mf_retained_video_sample& right) noexcept;
bool snapshot_mf_audio_sample(
    IMFSample* sample,
    UINT32 block_alignment,
    mf_retained_audio_sample& facts) noexcept;
bool same_mf_audio_sample_facts(
    const mf_retained_audio_sample& left,
    const mf_retained_audio_sample& right) noexcept;
bool set_mf_video_color_attributes(
    IMFMediaType* type,
    UINT32 primaries,
    UINT32 transfer,
    UINT32 matrix,
    UINT32 nominal_range) noexcept;
bool copy_mf_type_with_optional_rate(
    IMFMediaType* source,
    bool include_rate,
    UINT32 fps_num,
    UINT32 fps_den,
    mf_owned_ptr<IMFMediaType>& result) noexcept;
bool try_set_mf_transform_type(
    IMFTransform* transform,
    bool input,
    DWORD stream,
    IMFMediaType* base_type,
    bool include_rate,
    UINT32 fps_num,
    UINT32 fps_den) noexcept;
bool set_mf_transform_type_with_source_rate_fallback(
    IMFTransform* transform,
    bool input,
    DWORD stream,
    IMFMediaType* base_type,
    bool source_rate_valid,
    UINT32 fps_num,
    UINT32 fps_den,
    bool& used_source_rate) noexcept;
bool create_mf_video_output_type(
    lpb_video_codec target_codec,
    UINT32 width,
    UINT32 height,
    UINT32 bitrate,
    UINT32 primaries,
    UINT32 transfer,
    UINT32 matrix,
    UINT32 nominal_range,
    mf_owned_ptr<IMFMediaType>& output) noexcept;
bool configure_software_video_mft(
    IMFTransform* transform,
    IMFMediaType* input_type,
    lpb_video_codec target_codec,
    UINT32 width,
    UINT32 height,
    UINT32 bitrate,
    UINT32 primaries,
    UINT32 transfer,
    UINT32 matrix,
    UINT32 nominal_range,
    bool source_rate_valid,
    UINT32 fps_num,
    UINT32 fps_den,
    DWORD& input_stream,
    DWORD& output_stream,
    bool& input_uses_source_rate,
    bool& output_uses_source_rate,
    MFT_OUTPUT_STREAM_INFO& output_info) noexcept;
bool normalize_baseline_end_timestamps(lpb_context* context,
    IMFMediaType* output_type, const isobmff_video_presentation_timeline& source,
    std::vector<mf_retained_video_sample>& encoded) noexcept;
mf_encoder_drain_status drain_software_video_mft(
    lpb_context* context,
    IMFTransform* transform,
    DWORD output_stream,
    const MFT_OUTPUT_STREAM_INFO& output_info,
    size_t maximum_samples,
    std::vector<mf_retained_video_sample>& output,
    bool& made_progress) noexcept;
bool validate_software_video_mft_timing(
    lpb_context* context,
    const isobmff_video_presentation_timeline& source,
    const std::vector<mf_retained_video_sample>& encoded) noexcept;
lpb_result run_software_video_mft(
    lpb_context* context,
    IMFSourceReader* reader,
    IMFMediaType* reader_video_type,
    UINT32 width,
    UINT32 height,
    UINT32 bitrate,
    UINT32 primaries,
    UINT32 transfer,
    UINT32 matrix,
    UINT32 nominal_range,
    bool source_rate_valid,
    UINT32 fps_num,
    UINT32 fps_den,
    lpb_video_codec target_codec,
    const isobmff_video_presentation_timeline& source_timeline,
    std::vector<mf_retained_video_sample>& encoded,
    mf_owned_ptr<IMFMediaType>& final_video_type);
bool mf_pcm_type_matches(
    IMFMediaType* type,
    UINT32 sample_rate,
    UINT32 channels) noexcept;
lpb_result read_software_pcm_audio(
    lpb_context* context,
    const fs::path& input_path,
    UINT32& output_rate,
    UINT32& output_channels,
    mf_owned_ptr<IMFMediaType>& verified_pcm_type,
    std::vector<mf_retained_audio_sample>& samples);
bool prove_sink_writer_has_no_video_transform(
    lpb_context* context,
    IMFSinkWriterEx* writer,
    DWORD stream_index) noexcept;
bool prove_sink_writer_has_audio_transform(
    lpb_context* context,
    IMFSinkWriterEx* writer,
    DWORD stream_index) noexcept;
lpb_result mux_retained_software_samples(
    lpb_context* context,
    const fs::path& output_path,
    IMFMediaType* video_type,
    bool has_audio,
    IMFMediaType* pcm_type,
    UINT32 audio_rate,
    UINT32 audio_channels,
    const std::vector<mf_retained_video_sample>& video_samples,
    const std::vector<mf_retained_audio_sample>& audio_samples);
bool disable_source_reader_video_frame_rate_conversion(
    lpb_context* context,
    IMFSourceReader* reader) noexcept;
lpb_result transcode_sdr_video_to_owned_staging(
    lpb_context* context,
    const fs::path& input_path,
    const fs::path& output_path,
    const lpb_video_item_facts& source_facts,
    const isobmff_video_profile& source_profile,
    lpb_video_codec target_codec,
    int32_t crf,
    const isobmff_video_presentation_timeline& source_timeline);

} // namespace lpb::media::video_detail
