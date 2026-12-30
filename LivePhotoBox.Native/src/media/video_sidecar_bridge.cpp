#include "media/video_sidecar_bridge.h"

#include "foundation/internal.h"
#include "media/video_sidecar_loader.h"

#include <algorithm>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <limits>

namespace lpb::media
{
namespace
{

struct callback_state
{
    lpb_context* context{};
    const lpb::random_access_reader* input{};
    windows_owned_output* output{};
    uint64_t input_position{};
    uint64_t output_position{};
};

void set_reason(video_sidecar_bridge_result& result, const char* format, int32_t status, int32_t library_error) noexcept
{
    if (format == nullptr) return;
    static_cast<void>(_snprintf_s(result.reason.data(), result.reason.size(), _TRUNCATE, format,
        static_cast<int>(status), static_cast<int>(library_error)));
}

bool seek_position(uint64_t current, uint64_t size, int64_t offset, int32_t whence, uint64_t& next) noexcept
{
    if (size > static_cast<uint64_t>((std::numeric_limits<int64_t>::max)()) || current > size) return false;
    int64_t base = 0;
    switch (whence)
    {
    case 0: base = 0; break; // SEEK_SET
    case 1: base = static_cast<int64_t>(current); break; // SEEK_CUR
    case 2: base = static_cast<int64_t>(size); break; // SEEK_END
    default: return false;
    }
    if ((offset > 0 && base > (std::numeric_limits<int64_t>::max)() - offset) ||
        (offset < 0 && base < (std::numeric_limits<int64_t>::min)() - offset)) return false;
    const int64_t candidate = base + offset;
    if (candidate < 0 || static_cast<uint64_t>(candidate) > size) return false;
    next = static_cast<uint64_t>(candidate);
    return true;
}

int32_t LPB_VIDEO_SIDECAR_CALL input_read(void* opaque, uint8_t* destination,
    uint32_t capacity, uint32_t* bytes_read) noexcept
{
    auto* state = static_cast<callback_state*>(opaque);
    if (bytes_read != nullptr) *bytes_read = 0U;
    if (state == nullptr || state->context == nullptr || state->input == nullptr ||
        destination == nullptr || bytes_read == nullptr || capacity == 0U) return LPB_VIDEO_SIDECAR_IO_ERROR;
    if (lpb_context_check_cancelled(state->context) == LPB_RESULT_CANCELLED) return LPB_VIDEO_SIDECAR_IO_CANCELLED;
    if (state->input_position > state->input->length) return LPB_VIDEO_SIDECAR_IO_ERROR;
    const uint64_t remaining = state->input->length - state->input_position;
    if (remaining == 0U) return LPB_VIDEO_SIDECAR_IO_EOF;
    const uint32_t count = static_cast<uint32_t>(std::min<uint64_t>(remaining, capacity));
    if (!state->input->read_exact(state->input_position,
            std::span<uint8_t>(destination, static_cast<size_t>(count)))) return LPB_VIDEO_SIDECAR_IO_ERROR;
    state->input_position += count;
    *bytes_read = count;
    return LPB_VIDEO_SIDECAR_IO_OK;
}

int32_t LPB_VIDEO_SIDECAR_CALL input_seek(void* opaque, int64_t offset,
    int32_t whence, int64_t* position) noexcept
{
    auto* state = static_cast<callback_state*>(opaque);
    if (state == nullptr || state->context == nullptr || state->input == nullptr || position == nullptr) return LPB_VIDEO_SIDECAR_IO_ERROR;
    if (lpb_context_check_cancelled(state->context) == LPB_RESULT_CANCELLED) return LPB_VIDEO_SIDECAR_IO_CANCELLED;
    uint64_t next = 0;
    if (!seek_position(state->input_position, state->input->length, offset, whence, next)) return LPB_VIDEO_SIDECAR_IO_ERROR;
    state->input_position = next;
    *position = static_cast<int64_t>(next);
    return LPB_VIDEO_SIDECAR_IO_OK;
}

int32_t LPB_VIDEO_SIDECAR_CALL input_size(void* opaque, uint64_t* size) noexcept
{
    auto* state = static_cast<callback_state*>(opaque);
    if (state == nullptr || state->input == nullptr || size == nullptr) return LPB_VIDEO_SIDECAR_IO_ERROR;
    *size = state->input->length;
    return LPB_VIDEO_SIDECAR_IO_OK;
}

int32_t LPB_VIDEO_SIDECAR_CALL output_write(void* opaque, const uint8_t* source,
    uint32_t size, uint32_t* bytes_written) noexcept
{
    auto* state = static_cast<callback_state*>(opaque);
    if (bytes_written != nullptr) *bytes_written = 0U;
    if (state == nullptr || state->context == nullptr || state->output == nullptr ||
        source == nullptr || bytes_written == nullptr) return LPB_VIDEO_SIDECAR_IO_ERROR;
    if (lpb_context_check_cancelled(state->context) == LPB_RESULT_CANCELLED) return LPB_VIDEO_SIDECAR_IO_CANCELLED;
    if (size == 0U)
    {
        *bytes_written = 0U;
        return LPB_VIDEO_SIDECAR_IO_OK;
    }
    if (size > static_cast<uint64_t>((std::numeric_limits<int64_t>::max)()) - state->output_position ||
        !state->output->write_at(state->output_position,
            std::span<const uint8_t>(source, static_cast<size_t>(size)))) return LPB_VIDEO_SIDECAR_IO_ERROR;
    state->output_position += size;
    *bytes_written = size;
    return LPB_VIDEO_SIDECAR_IO_OK;
}

int32_t LPB_VIDEO_SIDECAR_CALL output_seek(void* opaque, int64_t offset,
    int32_t whence, int64_t* position) noexcept
{
    auto* state = static_cast<callback_state*>(opaque);
    if (state == nullptr || state->context == nullptr || state->output == nullptr || position == nullptr) return LPB_VIDEO_SIDECAR_IO_ERROR;
    if (lpb_context_check_cancelled(state->context) == LPB_RESULT_CANCELLED) return LPB_VIDEO_SIDECAR_IO_CANCELLED;
    uint64_t size = 0;
    uint64_t next = 0;
    if (!state->output->size(size) || !seek_position(state->output_position, size, offset, whence, next)) return LPB_VIDEO_SIDECAR_IO_ERROR;
    state->output_position = next;
    *position = static_cast<int64_t>(next);
    return LPB_VIDEO_SIDECAR_IO_OK;
}

int32_t LPB_VIDEO_SIDECAR_CALL output_size(void* opaque, uint64_t* size) noexcept
{
    auto* state = static_cast<callback_state*>(opaque);
    if (state == nullptr || state->output == nullptr || size == nullptr) return LPB_VIDEO_SIDECAR_IO_ERROR;
    return state->output->size(*size) ? LPB_VIDEO_SIDECAR_IO_OK : LPB_VIDEO_SIDECAR_IO_ERROR;
}

int32_t LPB_VIDEO_SIDECAR_CALL is_cancelled(void* opaque, uint32_t* cancelled) noexcept
{
    auto* state = static_cast<callback_state*>(opaque);
    if (state == nullptr || state->context == nullptr || cancelled == nullptr) return LPB_VIDEO_SIDECAR_IO_ERROR;
    *cancelled = lpb_context_check_cancelled(state->context) == LPB_RESULT_CANCELLED ? 1U : 0U;
    return LPB_VIDEO_SIDECAR_IO_OK;
}

bool valid_string(const char* value, size_t capacity) noexcept
{
    return value != nullptr && std::memchr(value, '\0', capacity) != nullptr && value[0] != '\0';
}

lpb_result map_status(int32_t status) noexcept
{
    if (status == LPB_VIDEO_SIDECAR_CANCELLED) return LPB_RESULT_CANCELLED;
    if (status == LPB_VIDEO_SIDECAR_INVALID_ARGUMENT || status == LPB_VIDEO_SIDECAR_UNSUPPORTED) return LPB_RESULT_INVALID_ARGUMENT;
    return LPB_RESULT_INTERNAL_ERROR;
}

} // namespace

video_encoder_attempts::video_encoder_attempts(lpb_context* context, bool prefer_hardware) noexcept
    : prefer_hardware_(prefer_hardware)
{
    if (context != nullptr && prefer_hardware_) {
        std::lock_guard guard(context->video_encoder_adapters_mutex);
        adapters_ = context->video_encoder_adapters;
    }
}

const lpb_video_encoder_adapter_v1* video_encoder_attempts::adapter(size_t index) const noexcept
{
    return adapters_ && index < adapters_->size() ? &(*adapters_)[index] : nullptr;
}

void log_encoder_adapter(lpb_context* context, const lpb_video_encoder_adapter_v1* adapter,
    const char* encoder, const char* failure) noexcept
{
    char message[384]{};
    if (adapter != nullptr && failure != nullptr) {
        std::snprintf(message, sizeof(message), "Video encoder adapter %04X/%016llX failed: %s",
            static_cast<unsigned>(adapter->vendor_id), static_cast<unsigned long long>(adapter->luid), failure);
    } else if (adapter != nullptr) {
        std::snprintf(message, sizeof(message), "Video encoder %s used adapter %04X/%016llX.",
            encoder, static_cast<unsigned>(adapter->vendor_id), static_cast<unsigned long long>(adapter->luid));
    } else {
        std::snprintf(message, sizeof(message), "Retrying video encode in software after hardware fallback: %s",
            failure != nullptr ? failure : "no preferred adapter was available");
    }
    log_message(context, adapter != nullptr && failure == nullptr ? LPB_LOG_INFO : LPB_LOG_WARNING, message);
}

template <typename Extended>
static void bind_encoder_adapter(Extended& request, const lpb_video_encoder_adapter_v1* adapter) noexcept
{
    request.base.struct_size = static_cast<uint32_t>(adapter != nullptr ? sizeof(Extended) : sizeof(request.base));
    if (adapter != nullptr)
        request.adapter = {adapter->luid, adapter->vendor_id, 0U};
}

bool is_sidecar_hardware_encoder_name(const char* name) noexcept
{
    if (name == nullptr || name[0] == '\0') return false;
    return std::strcmp(name, "h264_nvenc") == 0 ||
        std::strcmp(name, "hevc_nvenc") == 0 ||
        std::strcmp(name, "h264_mf") == 0 ||
        std::strcmp(name, "hevc_mf") == 0;
}

bool probe_video_sidecar_hardware(uint32_t& compiled_flags, uint32_t& available_flags) noexcept
{
    compiled_flags = 0U;
    available_flags = 0U;
    VideoSidecarModule sidecar;
    if (!sidecar.load() || sidecar.probe_hardware() == nullptr)
    {
        return false;
    }
    lpb_video_sidecar_hardware_info_v1 hw_info{};
    hw_info.struct_size = sizeof(hw_info);
    if (sidecar.probe_hardware()(&hw_info) != LPB_VIDEO_SIDECAR_OK)
    {
        return false;
    }
    compiled_flags = hw_info.compiled_hw_flags;
    available_flags = hw_info.available_hw_flags;
    return true;
}

video_sidecar_bridge_result run_video_sidecar_transcode(
    lpb_context* context,
    const lpb::random_access_reader& input,
    windows_owned_output& output,
    lpb_video_container target_container,
    lpb_video_codec target_codec,
    int32_t crf,
    bool native_transplants_mebx,
    const isobmff_video_profile& source_profile,
    bool compatible_profile, bool all_intra, bool aac_audio, uint32_t reflection,
    bool display_area_policy, bool keep_stabilization_edges,
    bool prefer_hardware, const lpb_video_encoder_adapter_v1* adapter) noexcept
{
    video_sidecar_bridge_result outcome{};
    const uint32_t expected_pixel_depth = source_profile.bit_depth_luma;
    if (context == nullptr || input.length == 0U || input.read_at == nullptr ||
        crf < 0 || crf > 51 || (expected_pixel_depth != 8U && expected_pixel_depth != 10U) ||
        (target_container != LPB_VIDEO_CONTAINER_MOV && target_container != LPB_VIDEO_CONTAINER_MP4) ||
        (target_codec != LPB_VIDEO_CODEC_H264 && target_codec != LPB_VIDEO_CODEC_HEVC &&
         (!compatible_profile || target_codec != LPB_VIDEO_CODEC_COPY)))
    {
        outcome.native_result = LPB_RESULT_INVALID_ARGUMENT;
        set_reason(outcome, "The Native-to-sidecar request was invalid (status=%d, library_error=%d).", LPB_VIDEO_SIDECAR_INVALID_ARGUMENT, 0);
        return outcome;
    }

    VideoSidecarModule sidecar;
    if (!sidecar.load() || sidecar.transcode() == nullptr || sidecar.info() == nullptr)
    {
        outcome.native_result = LPB_RESULT_INTERNAL_ERROR;
        static_cast<void>(_snprintf_s(outcome.reason.data(), outcome.reason.size(), _TRUNCATE,
            "BackendUnavailable: %s; no Media Foundation retry.", sidecar.failure_reason()));
        return outcome;
    }

    callback_state state{context, &input, &output, 0U, 0U};
    lpb_video_sidecar_io_v1 io{};
    io.struct_size = sizeof(io);
    io.input_context = &state;
    io.input_read = input_read;
    io.input_seek = input_seek;
    io.input_size = input_size;
    io.output_context = &state;
    io.output_write = output_write;
    io.output_seek = output_seek;
    io.output_size = output_size;
    io.is_cancelled = is_cancelled;
    io.cancellation_context = &state;

    lpb_video_sidecar_request_v2 extended{};
    bind_encoder_adapter(extended, adapter);
    auto& request = extended.base;
    request.target_codec = target_codec == LPB_VIDEO_CODEC_HEVC
        ? LPB_VIDEO_SIDECAR_CODEC_HEVC
        : (target_codec == LPB_VIDEO_CODEC_COPY ? LPB_VIDEO_SIDECAR_CODEC_COPY : LPB_VIDEO_SIDECAR_CODEC_H264);
    request.target_container = target_container == LPB_VIDEO_CONTAINER_MOV
        ? LPB_VIDEO_SIDECAR_CONTAINER_MOV
        : LPB_VIDEO_SIDECAR_CONTAINER_MP4;
    request.crf = crf;
    request.flags = native_transplants_mebx
        ? LPB_VIDEO_SIDECAR_REQUEST_NATIVE_TRANSPLANTS_MEBX
        : 0U;
    request.flags |= LPB_VIDEO_SIDECAR_REQUEST_NATIVE_SOURCE_PROFILE;
    if (compatible_profile) request.flags |= LPB_VIDEO_SIDECAR_REQUEST_COMPATIBLE_PROFILE;
    if (reflection == 1) request.flags |= LPB_VIDEO_SIDECAR_REQUEST_FLIP_HORIZONTAL;
    if (reflection == 2) request.flags |= LPB_VIDEO_SIDECAR_REQUEST_FLIP_VERTICAL;
    if (display_area_policy) request.flags |= LPB_VIDEO_SIDECAR_REQUEST_DISPLAY_AREA;
    if (keep_stabilization_edges) request.flags |= LPB_VIDEO_SIDECAR_REQUEST_KEEP_EDGES;
    if (all_intra) request.flags |= LPB_VIDEO_SIDECAR_REQUEST_ALL_INTRA;
    if (aac_audio) request.flags |= LPB_VIDEO_SIDECAR_REQUEST_AAC_AUDIO;
    if (prefer_hardware) request.flags |= LPB_VIDEO_SIDECAR_REQUEST_PREFER_HARDWARE;
    request.source_color_range = source_profile.full_range != 0U ? 2 : 1;
    request.source_color_primaries = source_profile.color_primaries;
    request.source_color_transfer = source_profile.transfer_characteristics;
    request.source_color_matrix = source_profile.matrix_coefficients;
    request.source_pixel_depth = expected_pixel_depth;

    outcome.sidecar_result.struct_size = sizeof(outcome.sidecar_result);
    const int32_t status = sidecar.transcode()(&request, &io, &outcome.sidecar_result);
    if (lpb_context_check_cancelled(context) == LPB_RESULT_CANCELLED) {
        outcome.native_result = LPB_RESULT_CANCELLED;
        set_reason(outcome, "Video sidecar conversion was cancelled (status=%d, library_error=%d).",
            LPB_VIDEO_SIDECAR_CANCELLED, outcome.sidecar_result.library_error);
        return outcome;
    }
    if (status != outcome.sidecar_result.status || status != LPB_VIDEO_SIDECAR_OK ||
        outcome.sidecar_result.struct_size != static_cast<uint32_t>(sizeof(outcome.sidecar_result)))
    {
        outcome.native_result = map_status(status);
        if (adapter != nullptr) {
            set_reason(outcome, "Selected GPU could not encode this video (status=%d, library_error=%d).",
                status, outcome.sidecar_result.library_error);
        } else if (status == LPB_VIDEO_SIDECAR_UNSUPPORTED) {
            set_reason(outcome, "Unsupported: minimal-libav cannot preserve the selected video request (status=%d, library_error=%d); no Media Foundation retry.",
                status, outcome.sidecar_result.library_error);
        } else {
            set_reason(outcome, "Minimal-libav sidecar conversion failed (status=%d, library_error=%d); no Media Foundation retry.",
                status, outcome.sidecar_result.library_error);
        }
        return outcome;
    }

    const uint32_t result_flags = outcome.sidecar_result.reserved[3];
    const uint32_t hw_fallback_flag = static_cast<uint32_t>(LPB_VIDEO_SIDECAR_RESULT_FLAG_HW_FALLBACK);
    const bool strict_reserved_ok =
        outcome.sidecar_result.reserved[0] == 0U &&
        outcome.sidecar_result.reserved[1] == 0U &&
        outcome.sidecar_result.reserved[2] == 0U &&
        (result_flags & ~hw_fallback_flag) == 0U &&
        (prefer_hardware || (result_flags & hw_fallback_flag) == 0U);
    if (!compatible_profile && !strict_reserved_ok)
    {
        outcome.native_result = LPB_RESULT_INTERNAL_ERROR;
        set_reason(outcome, "Minimal-libav sidecar returned non-zero reserved fields in strict mode (status=%d, library_error=%d).", outcome.sidecar_result.status, outcome.sidecar_result.library_error);
        return outcome;
    }
    if (compatible_profile)
    {
        outcome.dropped_aux_video = outcome.sidecar_result.reserved[0];
        outcome.dropped_mebx = outcome.sidecar_result.reserved[1];
        outcome.dropped_other = outcome.sidecar_result.reserved[2];
        outcome.stream_copied = (result_flags & static_cast<uint32_t>(LPB_VIDEO_SIDECAR_RESULT_FLAG_STREAM_COPIED)) != 0U;
    }
    outcome.hardware_fallback = (result_flags & hw_fallback_flag) != 0U;
    outcome.hardware_fallback_error = outcome.hardware_fallback ? outcome.sidecar_result.library_error : 0;
    const auto* sidecar_info = sidecar.info();
    if (!compatible_profile)
    {
        const uint32_t required_codec_capability = target_codec == LPB_VIDEO_CODEC_HEVC
            ? LPB_VIDEO_SIDECAR_CAP_HEVC
            : LPB_VIDEO_SIDECAR_CAP_H264;
        const uint32_t required_depth_capability = expected_pixel_depth > 8U
            ? (target_codec == LPB_VIDEO_CODEC_HEVC
                ? LPB_VIDEO_SIDECAR_CAP_HEVC_10BIT : LPB_VIDEO_SIDECAR_CAP_H264_10BIT)
            : 0U;
        if (sidecar_info == nullptr ||
            (sidecar_info->capability_flags & (required_codec_capability | required_depth_capability)) !=
                (required_codec_capability | required_depth_capability) ||
            outcome.sidecar_result.selected_capability != (required_codec_capability | required_depth_capability) ||
            outcome.sidecar_result.target_codec != request.target_codec)
        {
            outcome.native_result = LPB_RESULT_INTERNAL_ERROR;
            set_reason(outcome, "Minimal-libav sidecar returned an inconsistent strict capability record (status=%d, library_error=%d).",
                LPB_VIDEO_SIDECAR_INTERNAL_ERROR, outcome.sidecar_result.library_error);
            return outcome;
        }
    }
    const bool hdr_to_sdr = compatible_profile && target_codec == LPB_VIDEO_CODEC_H264 &&
        source_profile.bit_depth_luma == 10U && source_profile.bit_depth_chroma == 10U &&
        source_profile.color_primaries == 9U &&
        (source_profile.transfer_characteristics == 18U || source_profile.transfer_characteristics == 16U) &&
        source_profile.matrix_coefficients == 9U;
    const bool output_color_valid = !hdr_to_sdr ||
        (outcome.sidecar_result.color_range == 1 && outcome.sidecar_result.color_primaries == 1 &&
         outcome.sidecar_result.color_transfer == 1 && outcome.sidecar_result.color_matrix == 1);
    if (outcome.sidecar_result.output_width == 0U || outcome.sidecar_result.output_height == 0U ||
        !output_color_valid || outcome.sidecar_result.output_pixel_depth != (hdr_to_sdr ? 8U : expected_pixel_depth) || outcome.sidecar_result.video_frames == 0U ||
        outcome.sidecar_result.output_bytes == 0U ||
        outcome.sidecar_result.time_base_numerator <= 0 || outcome.sidecar_result.time_base_denominator <= 0 ||
        !valid_string(outcome.sidecar_result.encoder_name, sizeof(outcome.sidecar_result.encoder_name)) ||
        std::strncmp(outcome.sidecar_result.library_version, "9.0.1", sizeof(outcome.sidecar_result.library_version)) != 0)
    {
        outcome.native_result = LPB_RESULT_INTERNAL_ERROR;
        set_reason(outcome, "Minimal-libav sidecar returned an incomplete or inconsistent success record (status=%d, library_error=%d).",
            LPB_VIDEO_SIDECAR_INTERNAL_ERROR, outcome.sidecar_result.library_error);
        return outcome;
    }

    outcome.used_hardware = is_sidecar_hardware_encoder_name(outcome.sidecar_result.encoder_name);
    outcome.native_result = LPB_RESULT_OK;
    const bool fell_back_to_cpu = !outcome.stream_copied &&
        (outcome.hardware_fallback || (prefer_hardware && !outcome.used_hardware));
    if (fell_back_to_cpu)
    {
        outcome.hardware_fallback = true;
        static_cast<void>(_snprintf_s(outcome.reason.data(), outcome.reason.size(), _TRUNCATE,
            "Minimal-libav sidecar completed with %s using FFmpeg %s; hardware-to-CPU fallback (library_error=%d).",
            outcome.sidecar_result.encoder_name, outcome.sidecar_result.library_version,
            static_cast<int>(outcome.hardware_fallback_error)));
        log_message(context, LPB_LOG_WARNING, outcome.reason.data());
    }
    else
    {
        static_cast<void>(_snprintf_s(outcome.reason.data(), outcome.reason.size(), _TRUNCATE,
            outcome.used_hardware
                ? "Minimal-libav sidecar completed with %s using FFmpeg %s; hardware-accelerated, no fallback."
                : "Minimal-libav sidecar completed with %s using FFmpeg %s; software-forced, no fallback.",
            outcome.sidecar_result.encoder_name, outcome.sidecar_result.library_version));
    }
    return outcome;
}

video_sidecar_extract_frames_bridge_result run_video_sidecar_extract_frames(
    lpb_context* context,
    const lpb::random_access_reader& input,
    const lpb_video_sidecar_extract_frames_request_v1& request,
    lpb_video_sidecar_frame_callback_v1 frame_callback,
    void* frame_callback_context) noexcept
{
    video_sidecar_extract_frames_bridge_result outcome{};
    if (context == nullptr || input.length == 0U || input.read_at == nullptr ||
        frame_callback == nullptr || request.struct_size < sizeof(lpb_video_sidecar_extract_frames_request_v1))
    {
        outcome.native_result = LPB_RESULT_INVALID_ARGUMENT;
        static_cast<void>(_snprintf_s(outcome.reason.data(), outcome.reason.size(), _TRUNCATE,
            "Invalid video frame extraction request."));
        return outcome;
    }

    VideoSidecarModule sidecar;
    if (!sidecar.load() || sidecar.extract_frames() == nullptr)
    {
        outcome.native_result = LPB_RESULT_INTERNAL_ERROR;
        static_cast<void>(_snprintf_s(outcome.reason.data(), outcome.reason.size(), _TRUNCATE,
            "BackendUnavailable: %s", sidecar.failure_reason()));
        return outcome;
    }

    callback_state state{context, &input, nullptr, 0U, 0U};
    lpb_video_sidecar_io_v1 io{};
    io.struct_size = sizeof(io);
    io.input_context = &state;
    io.input_read = input_read;
    io.input_seek = input_seek;
    io.input_size = input_size;
    io.is_cancelled = is_cancelled;
    io.cancellation_context = &state;

    outcome.sidecar_result.struct_size = sizeof(outcome.sidecar_result);
    const int32_t status = sidecar.extract_frames()(
        &request, &io, frame_callback, frame_callback_context, &outcome.sidecar_result);
    if (lpb_context_check_cancelled(context) == LPB_RESULT_CANCELLED ||
        status == LPB_VIDEO_SIDECAR_CANCELLED)
    {
        outcome.native_result = LPB_RESULT_CANCELLED;
        static_cast<void>(_snprintf_s(outcome.reason.data(), outcome.reason.size(), _TRUNCATE,
            "Video frame extraction was cancelled."));
        return outcome;
    }
    if (status != outcome.sidecar_result.status || status != LPB_VIDEO_SIDECAR_OK)
    {
        outcome.native_result = map_status(status);
        static_cast<void>(_snprintf_s(outcome.reason.data(), outcome.reason.size(), _TRUNCATE,
            "Minimal-libav frame extraction failed (status=%d, library_error=%d).",
            status, outcome.sidecar_result.library_error));
        return outcome;
    }

    outcome.native_result = LPB_RESULT_OK;
    return outcome;
}

video_sidecar_edit_bridge_result run_video_sidecar_edit(
    lpb_context* context,
    const lpb::random_access_reader& input,
    windows_owned_output& output,
    const lpb_video_sidecar_edit_request_v1& request,
    const lpb_video_encoder_adapter_v1* adapter) noexcept
{
    video_sidecar_edit_bridge_result outcome{};
    if (context == nullptr || input.length == 0U || input.read_at == nullptr ||
        output.path().empty() || request.struct_size < sizeof(lpb_video_sidecar_edit_request_v1))
    {
        outcome.native_result = LPB_RESULT_INVALID_ARGUMENT;
        static_cast<void>(_snprintf_s(outcome.reason.data(), outcome.reason.size(), _TRUNCATE,
            "Invalid video edit request."));
        return outcome;
    }

    VideoSidecarModule sidecar;
    if (!sidecar.load() || sidecar.edit() == nullptr)
    {
        outcome.native_result = LPB_RESULT_INTERNAL_ERROR;
        static_cast<void>(_snprintf_s(outcome.reason.data(), outcome.reason.size(), _TRUNCATE,
            "BackendUnavailable: %s", sidecar.failure_reason()));
        return outcome;
    }

    callback_state state{context, &input, &output, 0U, 0U};
    lpb_video_sidecar_io_v1 io{};
    io.struct_size = sizeof(io);
    io.input_context = &state;
    io.input_read = input_read;
    io.input_seek = input_seek;
    io.input_size = input_size;
    io.output_context = &state;
    io.output_write = output_write;
    io.output_seek = output_seek;
    io.output_size = output_size;
    io.is_cancelled = is_cancelled;
    io.cancellation_context = &state;

    outcome.sidecar_result.struct_size = sizeof(outcome.sidecar_result);
    lpb_video_sidecar_edit_request_v2 extended{request, {}};
    bind_encoder_adapter(extended, adapter);
    const int32_t status = sidecar.edit()(&extended.base, &io, &outcome.sidecar_result);
    if (lpb_context_check_cancelled(context) == LPB_RESULT_CANCELLED ||
        status == LPB_VIDEO_SIDECAR_CANCELLED)
    {
        outcome.native_result = LPB_RESULT_CANCELLED;
        static_cast<void>(_snprintf_s(outcome.reason.data(), outcome.reason.size(), _TRUNCATE,
            "Video edit operation was cancelled."));
        return outcome;
    }
    if (status != outcome.sidecar_result.status || status != LPB_VIDEO_SIDECAR_OK)
    {
        outcome.native_result = map_status(status);
        static_cast<void>(_snprintf_s(outcome.reason.data(), outcome.reason.size(), _TRUNCATE,
            "Minimal-libav video edit failed (status=%d, library_error=%d).",
            status, outcome.sidecar_result.library_error));
        return outcome;
    }

    const bool edit_hw_fallback =
        (outcome.sidecar_result.reserved & static_cast<uint32_t>(LPB_VIDEO_SIDECAR_RESULT_FLAG_HW_FALLBACK)) != 0U ||
        (request.prefer_hardware != 0U && outcome.sidecar_result.used_hardware == 0U);
    if (edit_hw_fallback)
    {
        char msg[256]{};
        static_cast<void>(_snprintf_s(msg, sizeof(msg), _TRUNCATE,
            "Minimal-libav video edit fell back from hardware to CPU encoder %s (library_error=%d).",
            outcome.sidecar_result.encoder_name[0] != '\0' ? outcome.sidecar_result.encoder_name : "unknown",
            static_cast<int>(outcome.sidecar_result.library_error)));
        log_message(context, LPB_LOG_WARNING, msg);
    }

    outcome.native_result = LPB_RESULT_OK;
    return outcome;
}

video_sidecar_edit_bridge_result run_video_sidecar_edit_frames(
    lpb_context* context,
    const lpb::random_access_reader& input,
    windows_owned_output& output,
    const lpb_video_sidecar_edit_request_v1& request,
    const lpb_video_sidecar_frame_op_v1* ops,
    uint32_t op_count, const lpb_video_encoder_adapter_v1* adapter) noexcept
{
    video_sidecar_edit_bridge_result outcome{};
    if (context == nullptr || input.length == 0U || input.read_at == nullptr ||
        output.path().empty() || request.struct_size < sizeof(lpb_video_sidecar_edit_request_v1) ||
        (op_count > 0U && ops == nullptr))
    {
        outcome.native_result = LPB_RESULT_INVALID_ARGUMENT;
        static_cast<void>(_snprintf_s(outcome.reason.data(), outcome.reason.size(), _TRUNCATE,
            "Invalid frame-level video edit request."));
        return outcome;
    }

    VideoSidecarModule sidecar;
    if (!sidecar.load() || sidecar.edit_frames() == nullptr)
    {
        outcome.native_result = LPB_RESULT_INTERNAL_ERROR;
        static_cast<void>(_snprintf_s(outcome.reason.data(), outcome.reason.size(), _TRUNCATE,
            "BackendUnavailable: %s", sidecar.failure_reason()));
        return outcome;
    }

    callback_state state{context, &input, &output, 0U, 0U};
    lpb_video_sidecar_io_v1 io{};
    io.struct_size = sizeof(io);
    io.input_context = &state;
    io.input_read = input_read;
    io.input_seek = input_seek;
    io.input_size = input_size;
    io.output_context = &state;
    io.output_write = output_write;
    io.output_seek = output_seek;
    io.output_size = output_size;
    io.is_cancelled = is_cancelled;
    io.cancellation_context = &state;

    outcome.sidecar_result.struct_size = sizeof(outcome.sidecar_result);
    lpb_video_sidecar_edit_request_v2 extended{request, {}};
    bind_encoder_adapter(extended, adapter);
    const int32_t status = sidecar.edit_frames()(&extended.base, ops, op_count, &io, &outcome.sidecar_result);
    if (lpb_context_check_cancelled(context) == LPB_RESULT_CANCELLED ||
        status == LPB_VIDEO_SIDECAR_CANCELLED)
    {
        outcome.native_result = LPB_RESULT_CANCELLED;
        static_cast<void>(_snprintf_s(outcome.reason.data(), outcome.reason.size(), _TRUNCATE,
            "Frame-level video edit operation was cancelled."));
        return outcome;
    }
    if (status != outcome.sidecar_result.status || status != LPB_VIDEO_SIDECAR_OK)
    {
        outcome.native_result = map_status(status);
        if (status == LPB_VIDEO_SIDECAR_DECODE_FAILURE)
            static_cast<void>(_snprintf_s(outcome.reason.data(), outcome.reason.size(), _TRUNCATE,
                "Cannot decode the selected timeline video or audio (library_error=%d).", outcome.sidecar_result.library_error));
        else
            static_cast<void>(_snprintf_s(outcome.reason.data(), outcome.reason.size(), _TRUNCATE,
                "Minimal-libav frame edit failed (status=%d, library_error=%d).", status, outcome.sidecar_result.library_error));
        return outcome;
    }

    const bool edit_hw_fallback =
        (outcome.sidecar_result.reserved & static_cast<uint32_t>(LPB_VIDEO_SIDECAR_RESULT_FLAG_HW_FALLBACK)) != 0U ||
        (request.prefer_hardware != 0U && outcome.sidecar_result.used_hardware == 0U);
    if (edit_hw_fallback)
    {
        char msg[256]{};
        static_cast<void>(_snprintf_s(msg, sizeof(msg), _TRUNCATE,
            "Minimal-libav frame-level video edit fell back from hardware to CPU encoder %s (library_error=%d).",
            outcome.sidecar_result.encoder_name[0] != '\0' ? outcome.sidecar_result.encoder_name : "unknown",
            static_cast<int>(outcome.sidecar_result.library_error)));
        log_message(context, LPB_LOG_WARNING, msg);
    }

    outcome.native_result = LPB_RESULT_OK;
    return outcome;
}

video_sidecar_edit_bridge_result run_video_sidecar_encode_images(
    lpb_context* context,
    windows_owned_output& output,
    const lpb_video_sidecar_edit_request_v1& request,
    const lpb_video_sidecar_frame_op_v1* frames,
    uint32_t frame_count, const lpb_video_encoder_adapter_v1* adapter) noexcept
{
    video_sidecar_edit_bridge_result outcome{};
    if (context == nullptr || output.path().empty() ||
        request.struct_size < sizeof(lpb_video_sidecar_edit_request_v1) ||
        frame_count == 0U || frames == nullptr)
    {
        outcome.native_result = LPB_RESULT_INVALID_ARGUMENT;
        static_cast<void>(_snprintf_s(outcome.reason.data(), outcome.reason.size(), _TRUNCATE,
            "Invalid arguments for minimal-libav image sequence encode."));
        return outcome;
    }

    VideoSidecarModule sidecar;
    if (!sidecar.load() || sidecar.encode_images() == nullptr)
    {
        outcome.native_result = LPB_RESULT_INTERNAL_ERROR;
        static_cast<void>(_snprintf_s(outcome.reason.data(), outcome.reason.size(), _TRUNCATE,
            "BackendUnavailable: %s", sidecar.failure_reason()));
        return outcome;
    }

    callback_state state{context, nullptr, &output, 0U, 0U};
    lpb_video_sidecar_io_v1 io{};
    io.struct_size = sizeof(io);
    io.output_context = &state;
    io.output_write = output_write;
    io.output_seek = output_seek;
    io.output_size = output_size;
    io.is_cancelled = is_cancelled;
    io.cancellation_context = &state;

    outcome.sidecar_result.struct_size = sizeof(outcome.sidecar_result);
    lpb_video_sidecar_edit_request_v2 extended{request, {}};
    bind_encoder_adapter(extended, adapter);
    const int32_t status = sidecar.encode_images()(&extended.base, frames, frame_count, &io, &outcome.sidecar_result);
    if (lpb_context_check_cancelled(context) == LPB_RESULT_CANCELLED ||
        status == LPB_VIDEO_SIDECAR_CANCELLED)
    {
        outcome.native_result = LPB_RESULT_CANCELLED;
        static_cast<void>(_snprintf_s(outcome.reason.data(), outcome.reason.size(), _TRUNCATE,
            "Image sequence encode operation was cancelled."));
        return outcome;
    }
    if (status != outcome.sidecar_result.status || status != LPB_VIDEO_SIDECAR_OK)
    {
        outcome.native_result = map_status(status);
        static_cast<void>(_snprintf_s(outcome.reason.data(), outcome.reason.size(), _TRUNCATE,
            "Minimal-libav image sequence encode failed (status=%d, library_error=%d).",
            status, outcome.sidecar_result.library_error));
        return outcome;
    }

    const bool hw_fallback =
        (outcome.sidecar_result.reserved & static_cast<uint32_t>(LPB_VIDEO_SIDECAR_RESULT_FLAG_HW_FALLBACK)) != 0U ||
        (request.prefer_hardware != 0U && outcome.sidecar_result.used_hardware == 0U);
    if (hw_fallback)
    {
        char msg[256]{};
        static_cast<void>(_snprintf_s(
            msg, sizeof(msg), _TRUNCATE,
            "Image sequence hardware encoder unavailable (liberr=%d); fell back to software encoder '%s'.",
            outcome.sidecar_result.library_error,
            outcome.sidecar_result.encoder_name));
        log_message(context, LPB_LOG_WARNING, msg);
    }

    outcome.native_result = LPB_RESULT_OK;
    return outcome;
}

} // namespace lpb::media
