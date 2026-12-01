#include "media/video/video_internal.h"

namespace lpb::media {
using namespace video_detail;

namespace video_detail {
bool snapshot_mf_video_sample(
    IMFSample* sample,
    mf_retained_video_sample& facts) noexcept
{
    if (sample == nullptr) return false;
    LONGLONG time = 0;
    LONGLONG duration = 0;
    HRESULT hr = sample->GetSampleTime(&time);
    if (FAILED(hr) || time < 0) return false;
    hr = sample->GetSampleDuration(&duration);
    if (FAILED(hr) || duration <= 0) return false;

    DWORD buffer_count = 0U;
    hr = sample->GetBufferCount(&buffer_count);
    if (FAILED(hr) || buffer_count == 0U) return false;
    uint64_t total_bytes = 0U;
    for (DWORD index = 0U; index < buffer_count; ++index) {
        mf_owned_ptr<IMFMediaBuffer> buffer;
        hr = sample->GetBufferByIndex(index, buffer.put());
        if (FAILED(hr) || !buffer) return false;
        DWORD length = 0U;
        hr = buffer->GetCurrentLength(&length);
        if (FAILED(hr) || total_bytes > (std::numeric_limits<uint64_t>::max)() - length) return false;
        total_bytes += length;
    }
    if (total_bytes == 0U) return false;

    UINT32 clean_point = 0U;
    const HRESULT clean_hr = sample->GetUINT32(MFSampleExtension_CleanPoint, &clean_point);
    if (FAILED(clean_hr) && clean_hr != MF_E_ATTRIBUTENOTFOUND) return false;
    UINT64 decode_timestamp = 0U;
    const HRESULT decode_hr = sample->GetUINT64(MFSampleExtension_DecodeTimestamp, &decode_timestamp);
    if (FAILED(decode_hr) && decode_hr != MF_E_ATTRIBUTENOTFOUND) return false;

    facts.time_100ns = time;
    facts.duration_100ns = duration;
    facts.buffer_count = buffer_count;
    facts.byte_count = total_bytes;
    facts.clean_point = clean_point;
    facts.decode_timestamp = decode_timestamp;
    facts.clean_point_present = SUCCEEDED(clean_hr);
    facts.decode_timestamp_present = SUCCEEDED(decode_hr);
    return true;
}

bool same_mf_video_sample_facts(
    const mf_retained_video_sample& left,
    const mf_retained_video_sample& right) noexcept
{
    return left.time_100ns == right.time_100ns &&
        left.duration_100ns == right.duration_100ns &&
        left.buffer_count == right.buffer_count &&
        left.byte_count == right.byte_count &&
        left.clean_point_present == right.clean_point_present &&
        left.clean_point == right.clean_point &&
        left.decode_timestamp_present == right.decode_timestamp_present &&
        left.decode_timestamp == right.decode_timestamp;
}

bool snapshot_mf_audio_sample(
    IMFSample* sample,
    UINT32 block_alignment,
    mf_retained_audio_sample& facts) noexcept
{
    if (sample == nullptr || block_alignment == 0U) return false;
    LONGLONG time = 0;
    LONGLONG duration = 0;
    HRESULT hr = sample->GetSampleTime(&time);
    if (FAILED(hr) || time < 0) return false;
    hr = sample->GetSampleDuration(&duration);
    if (FAILED(hr) || duration <= 0) return false;

    DWORD buffer_count = 0U;
    hr = sample->GetBufferCount(&buffer_count);
    if (FAILED(hr) || buffer_count == 0U) return false;
    uint64_t total_bytes = 0U;
    for (DWORD index = 0U; index < buffer_count; ++index) {
        mf_owned_ptr<IMFMediaBuffer> buffer;
        hr = sample->GetBufferByIndex(index, buffer.put());
        if (FAILED(hr) || !buffer) return false;
        DWORD length = 0U;
        hr = buffer->GetCurrentLength(&length);
        if (FAILED(hr) || total_bytes > (std::numeric_limits<uint64_t>::max)() - length) return false;
        total_bytes += length;
    }
    if (total_bytes == 0U || total_bytes > (std::numeric_limits<DWORD>::max)() ||
        total_bytes % block_alignment != 0U) return false;

    facts.time_100ns = time;
    facts.duration_100ns = duration;
    facts.buffer_count = buffer_count;
    facts.byte_count = static_cast<DWORD>(total_bytes);
    return true;
}

bool same_mf_audio_sample_facts(
    const mf_retained_audio_sample& left,
    const mf_retained_audio_sample& right) noexcept
{
    return left.time_100ns == right.time_100ns &&
        left.duration_100ns == right.duration_100ns &&
        left.buffer_count == right.buffer_count &&
        left.byte_count == right.byte_count;
}

bool set_mf_video_color_attributes(
    IMFMediaType* type,
    UINT32 primaries,
    UINT32 transfer,
    UINT32 matrix,
    UINT32 nominal_range) noexcept
{
    return type != nullptr &&
        SUCCEEDED(type->SetUINT32(MF_MT_VIDEO_PRIMARIES, primaries)) &&
        SUCCEEDED(type->SetUINT32(MF_MT_TRANSFER_FUNCTION, transfer)) &&
        SUCCEEDED(type->SetUINT32(MF_MT_YUV_MATRIX, matrix)) &&
        SUCCEEDED(type->SetUINT32(MF_MT_VIDEO_NOMINAL_RANGE, nominal_range));
}

bool copy_mf_type_with_optional_rate(
    IMFMediaType* source,
    bool include_rate,
    UINT32 fps_num,
    UINT32 fps_den,
    mf_owned_ptr<IMFMediaType>& result) noexcept
{
    if (source == nullptr) return false;
    HRESULT hr = MFCreateMediaType(result.put());
    if (SUCCEEDED(hr)) hr = source->CopyAllItems(result.get());
    if (SUCCEEDED(hr) && include_rate) {
        if (fps_num == 0U || fps_den == 0U) return false;
        hr = MFSetAttributeRatio(result.get(), MF_MT_FRAME_RATE, fps_num, fps_den);
    } else if (SUCCEEDED(hr)) {
        const HRESULT delete_hr = result->DeleteItem(MF_MT_FRAME_RATE);
        if (FAILED(delete_hr) && delete_hr != MF_E_ATTRIBUTENOTFOUND) hr = delete_hr;
    }
    return SUCCEEDED(hr);
}

bool try_set_mf_transform_type(
    IMFTransform* transform,
    bool input,
    DWORD stream,
    IMFMediaType* base_type,
    bool include_rate,
    UINT32 fps_num,
    UINT32 fps_den) noexcept
{
    mf_owned_ptr<IMFMediaType> type;
    if (!copy_mf_type_with_optional_rate(base_type, include_rate, fps_num, fps_den, type)) return false;
    HRESULT hr = input
        ? transform->SetInputType(stream, type.get(), MFT_SET_TYPE_TEST_ONLY)
        : transform->SetOutputType(stream, type.get(), MFT_SET_TYPE_TEST_ONLY);
    if (FAILED(hr)) return false;
    hr = input
        ? transform->SetInputType(stream, type.get(), 0U)
        : transform->SetOutputType(stream, type.get(), 0U);
    return SUCCEEDED(hr);
}

bool set_mf_transform_type_with_source_rate_fallback(
    IMFTransform* transform,
    bool input,
    DWORD stream,
    IMFMediaType* base_type,
    bool source_rate_valid,
    UINT32 fps_num,
    UINT32 fps_den,
    bool& used_source_rate) noexcept
{
    used_source_rate = false;
    // The encoder's documented nominal rate is the source cadence hint,
    // never a requested FPS conversion. Native per-picture timing remains
    // authoritative and is validated again after muxing.
    if (!source_rate_valid || !try_set_mf_transform_type(
            transform, input, stream, base_type, true, fps_num, fps_den)) return false;
    used_source_rate = true;
    return true;
}

bool create_mf_video_output_type(
    lpb_video_codec target_codec,
    UINT32 width,
    UINT32 height,
    UINT32 bitrate,
    UINT32 primaries,
    UINT32 transfer,
    UINT32 matrix,
    UINT32 nominal_range,
    mf_owned_ptr<IMFMediaType>& output) noexcept
{
    HRESULT hr = MFCreateMediaType(output.put());
    if (SUCCEEDED(hr)) hr = output->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
    if (SUCCEEDED(hr)) hr = output->SetGUID(
        MF_MT_SUBTYPE, target_codec == LPB_VIDEO_CODEC_HEVC ? MFVideoFormat_HEVC : MFVideoFormat_H264);
    if (SUCCEEDED(hr)) hr = output->SetUINT32(MF_MT_AVG_BITRATE, bitrate);
    if (SUCCEEDED(hr)) hr = MFSetAttributeSize(output.get(), MF_MT_FRAME_SIZE, width, height);
    if (SUCCEEDED(hr)) hr = MFSetAttributeRatio(output.get(), MF_MT_PIXEL_ASPECT_RATIO, 1U, 1U);
    if (SUCCEEDED(hr)) hr = output->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
    if (SUCCEEDED(hr) && target_codec == LPB_VIDEO_CODEC_H264)
        hr = output->SetUINT32(MF_MT_MPEG2_PROFILE, eAVEncH264VProfile_Base);
    if (SUCCEEDED(hr) && !set_mf_video_color_attributes(
            output.get(), primaries, transfer, matrix, nominal_range)) hr = E_INVALIDARG;
    return SUCCEEDED(hr);
}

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
    MFT_OUTPUT_STREAM_INFO& output_info) noexcept
{
    DWORD input_count = 0U;
    DWORD output_count = 0U;
    HRESULT hr = transform->GetStreamIDs(1U, &input_stream, 1U, &output_stream);
    if (hr == E_NOTIMPL) {
        input_stream = 0U;
        output_stream = 0U;
    } else if (FAILED(hr)) {
        return false;
    }
    hr = transform->GetStreamCount(&input_count, &output_count);
    if (FAILED(hr) || input_count != 1U || output_count != 1U) return false;

    mf_owned_ptr<IMFMediaType> output_type;
    if (!create_mf_video_output_type(target_codec, width, height, bitrate,
            primaries, transfer, matrix, nominal_range, output_type)) return false;
    if (!set_mf_transform_type_with_source_rate_fallback(
            transform, false, output_stream, output_type.get(), source_rate_valid,
            fps_num, fps_den, output_uses_source_rate)) return false;

    mf_owned_ptr<IMFMediaType> encoder_input;
    if (!copy_mf_type_with_optional_rate(input_type, false, fps_num, fps_den, encoder_input) ||
        !set_mf_video_color_attributes(encoder_input.get(), primaries, transfer, matrix, nominal_range) ||
        !set_mf_transform_type_with_source_rate_fallback(
            transform, true, input_stream, encoder_input.get(), source_rate_valid,
            fps_num, fps_den, input_uses_source_rate)) return false;

    hr = transform->GetOutputStreamInfo(output_stream, &output_info);
    return SUCCEEDED(hr);
}


bool normalize_baseline_end_timestamps(lpb_context* context,
    IMFMediaType* output_type, const isobmff_video_presentation_timeline& source,
    std::vector<mf_retained_video_sample>& encoded) noexcept {
    UINT32 profile = 0U;
    if (FAILED(output_type->GetUINT32(MF_MT_MPEG2_PROFILE, &profile)) ||
        profile != eAVEncH264VProfile_Base || encoded.size() != source.visible_sample_count) return true;
    // Baseline forbids B pictures. All visible inputs were accepted exactly
    // once, all outputs were retained, and their count must match. Only the
    // exact per-picture end-stamp convention is normalized; arbitrary shifts,
    // missing pictures, reordering and changed durations are never repaired.
    size_t index = 0U;
    unsigned dts_convention = 0U;
    for (const auto& input : source.presentation_order) {
        if (!input.visible) continue;
        if (index >= encoded.size() || input.normalized_time_100ns < 0 || input.duration_100ns <= 0 ||
            input.normalized_time_100ns > (std::numeric_limits<int64_t>::max)() - input.duration_100ns) return true;
        const auto& output = encoded[index++];
        const int64_t end = input.normalized_time_100ns + input.duration_100ns;
        const unsigned current_dts_convention = !output.decode_timestamp_present ? 1U :
            output.decode_timestamp == static_cast<UINT64>(input.normalized_time_100ns) ? 2U :
            output.decode_timestamp == static_cast<UINT64>(end) ? 3U : 0U;
        if (current_dts_convention == 0U ||
            (dts_convention != 0U && current_dts_convention != dts_convention)) return true;
        dts_convention = current_dts_convention;
        if (output.time_100ns != end || output.duration_100ns != input.duration_100ns ||
            (output.decode_timestamp_present && output.decode_timestamp != static_cast<UINT64>(end) &&
                output.decode_timestamp != static_cast<UINT64>(input.normalized_time_100ns))) return true;
    }
    if (index != encoded.size() || index == 0U) return true;
    // Media-type declarations alone do not prove actual coded picture order.
    // Read the actual SPS/PPS and every retained access unit before changing
    // any timestamp. Unsupported syntax leaves timing unchanged and fails the
    // original strict gate, rather than assuming the encoder honored Base.
    try {
        UINT32 header_size = 0U;
        if (FAILED(output_type->GetBlobSize(MF_MT_MPEG_SEQUENCE_HEADER, &header_size)) ||
            header_size == 0U || header_size > 65536U) return true;
        std::vector<uint8_t> header(header_size);
        UINT32 actual_size = 0U;
        h264_order_proof order;
        if (FAILED(output_type->GetBlob(MF_MT_MPEG_SEQUENCE_HEADER, header.data(), header_size, &actual_size)) ||
            actual_size != header_size || !order.configure(header)) return true;
        for (const auto& output : encoded) {
            mf_owned_ptr<IMFMediaBuffer> buffer;
            if (FAILED(output.sample->ConvertToContiguousBuffer(buffer.put()))) return true;
            BYTE* data = nullptr; DWORD length = 0U;
            if (FAILED(buffer->Lock(&data, nullptr, &length))) return true;
            bool valid = false;
            try { valid = data != nullptr && order.access_unit(std::span<const uint8_t>(data, length)); }
            catch (...) { static_cast<void>(buffer->Unlock()); throw; }
            const HRESULT unlock_hr = buffer->Unlock();
            if (!valid || FAILED(unlock_hr)) return true;
        }
    } catch (...) { return true; }
    index = 0U;
    for (const auto& input : source.presentation_order) {
        if (!input.visible) continue;
        auto& output = encoded[index++];
        HRESULT hr = output.sample->SetSampleTime(input.normalized_time_100ns);
        if (SUCCEEDED(hr)) hr = output.sample->SetUINT64(MFSampleExtension_DecodeTimestamp,
            static_cast<UINT64>(input.normalized_time_100ns));
        if (FAILED(hr) || !snapshot_mf_video_sample(output.sample.get(), output)) {
            set_error(context, "OutputValidation: could not apply the proven Baseline picture-to-input timing map.");
            return false;
        }
    }
    return true;
}

mf_encoder_drain_status drain_software_video_mft(
    lpb_context* context,
    IMFTransform* transform,
    DWORD output_stream,
    const MFT_OUTPUT_STREAM_INFO& output_info,
    size_t maximum_samples,
    std::vector<mf_retained_video_sample>& output,
    bool& made_progress) noexcept
{
    made_progress = false;
    for (size_t iteration = 0U; iteration < 256U; ++iteration) {
        if (lpb_context_check_cancelled(context) == LPB_RESULT_CANCELLED) {
            set_error(context, "Video conversion was cancelled while draining the software encoder.");
            return mf_encoder_drain_status::cancelled;
        }

        mf_owned_ptr<IMFSample> caller_sample;
        MFT_OUTPUT_DATA_BUFFER data{};
        data.dwStreamID = output_stream;
        const bool transform_allocates =
            (output_info.dwFlags & MFT_OUTPUT_STREAM_PROVIDES_SAMPLES) != 0U ||
            (output_info.dwFlags & MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES) != 0U;
        if (!transform_allocates) {
            if (output_info.cbSize == 0U) {
                set_error(context, "Software video encoder requires an unusable empty output buffer.");
                return mf_encoder_drain_status::failed;
            }
            mf_owned_ptr<IMFMediaBuffer> buffer;
            HRESULT create_hr = MFCreateSample(caller_sample.put());
            if (SUCCEEDED(create_hr)) create_hr = MFCreateMemoryBuffer(output_info.cbSize, buffer.put());
            if (SUCCEEDED(create_hr)) create_hr = caller_sample->AddBuffer(buffer.get());
            if (FAILED(create_hr)) {
                set_error(context, "Failed to allocate a software video encoder output sample.");
                return mf_encoder_drain_status::failed;
            }
            data.pSample = caller_sample.get();
        }

        DWORD process_status = 0U;
        const HRESULT hr = transform->ProcessOutput(0U, 1U, &data, &process_status);
        IMFSample* produced_sample = data.pSample;
        if (data.pEvents != nullptr) data.pEvents->Release();
        mf_owned_ptr<IMFSample> produced_owner;
        if (produced_sample != nullptr && produced_sample != caller_sample.get()) {
            produced_owner.reset(produced_sample);
        }

        if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT) {
            return mf_encoder_drain_status::need_input;
        }
        if (hr == MF_E_TRANSFORM_STREAM_CHANGE || FAILED(hr)) {
            set_error(context, "Software video encoder output failed or changed media type.");
            return mf_encoder_drain_status::failed;
        }
        if ((process_status & MFT_PROCESS_OUTPUT_STATUS_NEW_STREAMS) != 0U ||
            produced_sample == nullptr) {
            set_error(context, "Software video encoder changed streams or returned an empty output sample.");
            return mf_encoder_drain_status::failed;
        }
        if (output.size() >= maximum_samples) {
            set_error(context, "OutputValidation: software video encoder emitted more frames than the Native visible timeline.");
            return mf_encoder_drain_status::failed;
        }

        mf_retained_video_sample retained{};
        if (!snapshot_mf_video_sample(produced_sample, retained)) {
            set_error(context, "OutputValidation: software video encoder emitted a sample without valid timing or payload.");
            return mf_encoder_drain_status::failed;
        }
        if (produced_sample == caller_sample.get()) {
            produced_sample->AddRef();
            retained.sample.reset(produced_sample);
        } else {
            retained.sample = std::move(produced_owner);
        }
        try {
            output.push_back(std::move(retained));
        } catch (...) {
            set_error(context, "Unable to retain software video encoder output samples.");
            return mf_encoder_drain_status::failed;
        }
        made_progress = true;
    }
    set_error(context, "Software video encoder output drain exceeded its bounded iteration limit.");
    return mf_encoder_drain_status::failed;
}

bool validate_software_video_mft_timing(
    lpb_context* context,
    const isobmff_video_presentation_timeline& source,
    const std::vector<mf_retained_video_sample>& encoded) noexcept
{
    if (encoded.size() != source.visible_sample_count ||
        encoded.size() > static_cast<size_t>((std::numeric_limits<uint32_t>::max)())) {
        set_error(context, "OutputValidation: software video encoder output count differs from Native visible-frame count.");
        return false;
    }
    struct timing_fact {
        int64_t time_100ns{};
        int64_t duration_100ns{};
    };
    try {
        std::vector<timing_fact> sorted;
        sorted.reserve(encoded.size());
        for (const auto& sample : encoded) {
            sorted.push_back(timing_fact{sample.time_100ns, sample.duration_100ns});
        }
        std::sort(sorted.begin(), sorted.end(), [](const auto& left, const auto& right) {
            return left.time_100ns < right.time_100ns;
        });
        isobmff_video_presentation_timeline output{};
        output.movie_timescale = 10000000U;
        output.media_timescale = 10000000U;
        output.sample_count = static_cast<uint32_t>(sorted.size());
        output.visible_sample_count = output.sample_count;
        output.presentation_order.reserve(sorted.size());
        for (size_t index = 0U; index < sorted.size(); ++index) {
            const auto& sample = sorted[index];
            if (sample.time_100ns < 0 || sample.duration_100ns <= 0 ||
                (index != 0U && sorted[index - 1U].time_100ns >= sample.time_100ns)) {
                set_error(context, "OutputValidation: software video encoder emitted invalid or duplicate presentation timestamps.");
                return false;
            }
            output.presentation_order.push_back(isobmff_video_presentation_sample{
                static_cast<uint32_t>(index), sample.time_100ns,
                static_cast<uint64_t>(sample.duration_100ns), true,
                sample.time_100ns, sample.duration_100ns});
        }
        uint32_t failing_frame = 0U;
        if (!presentation_timing_within_source_frame_intervals(source, output, failing_frame)) {
            const auto visible_at = [](const isobmff_video_presentation_timeline& timeline, uint32_t frame) noexcept {
                uint32_t visible = 0U;
                for (const auto& entry : timeline.presentation_order) {
                    if (entry.visible && visible++ == frame) return entry.normalized_time_100ns;
                }
                return int64_t{-1};
            };
            char timing_message[512]{};
            static_cast<void>(_snprintf_s(timing_message, sizeof(timing_message), _TRUNCATE,
                "OutputValidation: software video encoder timing failed the Native source-frame interval rule (frame=%u, sourceCount=%u, outputCount=%u, sourceTime=%lld, outputTime=%lld, outputFirst=%lld/%lld/%lld, outputLast=%lld).",
                failing_frame, source.visible_sample_count, output.visible_sample_count,
                static_cast<long long>(visible_at(source, failing_frame)),
                static_cast<long long>(visible_at(output, failing_frame)),
                static_cast<long long>(visible_at(output, 0U)),
                static_cast<long long>(visible_at(output, 1U)),
                static_cast<long long>(visible_at(output, 2U)),
                static_cast<long long>(visible_at(output, output.visible_sample_count - 1U))));
            set_error(context, timing_message);
            return false;
        }
        return true;
    } catch (...) {
        set_error(context, "Unable to validate software video encoder presentation timing.");
        return false;
    }
}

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
    mf_owned_ptr<IMFMediaType>& final_video_type)
{
    if (reader == nullptr || reader_video_type == nullptr ||
        source_timeline.sample_count == 0U || source_timeline.visible_sample_count == 0U ||
        source_timeline.presentation_order.size() != source_timeline.sample_count) {
        set_error(context, "Video conversion failed closed: software encoder prerequisites are incomplete.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    GUID target_subtype = target_codec == LPB_VIDEO_CODEC_HEVC ? MFVideoFormat_HEVC : MFVideoFormat_H264;
    MFT_REGISTER_TYPE_INFO input_filter{MFMediaType_Video, MFVideoFormat_NV12};
    MFT_REGISTER_TYPE_INFO output_filter{MFMediaType_Video, target_subtype};
    mf_activation_list activations{};
    HRESULT hr = MFTEnumEx(MFT_CATEGORY_VIDEO_ENCODER, MFT_ENUM_FLAG_SYNCMFT,
        &input_filter, &output_filter, &activations.values, &activations.count);
    if (FAILED(hr) || activations.values == nullptr || activations.count == 0U) {
        set_error(context, "BackendUnavailable: no synchronous software Media Foundation encoder was enumerated for the requested NV12/output codec; no fallback.");
        return LPB_RESULT_INTERNAL_ERROR;
    }

    mf_owned_ptr<IMFTransform> encoder;
    DWORD input_stream = 0U;
    DWORD output_stream = 0U;
    bool input_uses_source_rate = false;
    bool output_uses_source_rate = false;
    MFT_OUTPUT_STREAM_INFO output_info{};
    bool synchronous_encoder_activated = false;
    for (UINT32 index = 0U; index < activations.count && !encoder; ++index) {
        mf_owned_ptr<IMFTransform> candidate;
        hr = activations.values[index]->ActivateObject(IID_PPV_ARGS(candidate.put()));
        if (FAILED(hr) || !candidate) continue;
        mf_owned_ptr<IMFAttributes> attributes;
        hr = candidate->GetAttributes(attributes.put());
        if (FAILED(hr) || !attributes) continue;
        UINT32 asynchronous = FALSE;
        const HRESULT async_hr = attributes->GetUINT32(MF_TRANSFORM_ASYNC, &asynchronous);
        if ((SUCCEEDED(async_hr) && asynchronous != FALSE) ||
            (FAILED(async_hr) && async_hr != MF_E_ATTRIBUTENOTFOUND)) continue;

        synchronous_encoder_activated = true;

        DWORD candidate_input_stream = 0U;
        DWORD candidate_output_stream = 0U;
        bool candidate_input_rate = false;
        bool candidate_output_rate = false;
        MFT_OUTPUT_STREAM_INFO candidate_output_info{};
        if (!configure_software_video_mft(candidate.get(), reader_video_type, target_codec,
                width, height, bitrate, primaries, transfer, matrix, nominal_range,
                source_rate_valid, fps_num, fps_den,
                candidate_input_stream, candidate_output_stream,
                candidate_input_rate, candidate_output_rate, candidate_output_info)) continue;
        encoder = std::move(candidate);
        input_stream = candidate_input_stream;
        output_stream = candidate_output_stream;
        input_uses_source_rate = candidate_input_rate;
        output_uses_source_rate = candidate_output_rate;
        output_info = candidate_output_info;
    }
    if (!encoder) {
        set_error(context, synchronous_encoder_activated
            ? "Unsupported: no enumerated synchronous software encoder accepted the negotiated NV12 and requested codec types; no fallback."
            : "BackendUnavailable: no enumerated synchronous software encoder could be activated; no fallback.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
    static_cast<void>(input_uses_source_rate);
    static_cast<void>(output_uses_source_rate);

    try {
        encoded.reserve(source_timeline.visible_sample_count);
    } catch (...) {
        set_error(context, "Unable to reserve retained software video encoder samples.");
        return LPB_RESULT_INTERNAL_ERROR;
    }

    hr = encoder->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0U);
    if (SUCCEEDED(hr)) hr = encoder->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, input_stream);
    if (FAILED(hr)) {
        set_error(context, "Software video encoder failed to begin streaming.");
        return LPB_RESULT_INTERNAL_ERROR;
    }

    size_t timeline_index = 0U;
    uint32_t decoded_samples = 0U;
    uint32_t visible_inputs = 0U;
    bool initial_type_change_seen = false;
    bool reached_end = false;
    while (!reached_end) {
        if (lpb_context_check_cancelled(context) == LPB_RESULT_CANCELLED) {
            set_error(context, "Video conversion was cancelled while reading software-decoded video.");
            return LPB_RESULT_CANCELLED;
        }
        DWORD stream_index = 0U;
        DWORD flags = 0U;
        LONGLONG reader_time = 0;
        mf_owned_ptr<IMFSample> sample;
        hr = reader->ReadSample(static_cast<DWORD>(MF_SOURCE_READER_FIRST_VIDEO_STREAM), 0U,
            &stream_index, &flags, &reader_time, sample.put());
        if (FAILED(hr) || (flags & MF_SOURCE_READERF_ERROR) != 0U) {
            set_error(context, "Media Foundation software video SourceReader failed.");
            return LPB_RESULT_INTERNAL_ERROR;
        }
        if ((flags & MF_SOURCE_READERF_CURRENTMEDIATYPECHANGED) != 0U) {
            if (decoded_samples != 0U || initial_type_change_seen) {
                set_error(context, "Video SourceReader changed its negotiated NV12 type after decoding began.");
                return LPB_RESULT_INTERNAL_ERROR;
            }
            initial_type_change_seen = true;
            mf_owned_ptr<IMFMediaType> changed_type;
            hr = reader->GetCurrentMediaType(
                static_cast<DWORD>(MF_SOURCE_READER_FIRST_VIDEO_STREAM), changed_type.put());
            GUID major = GUID_NULL;
            GUID subtype = GUID_NULL;
            UINT32 changed_width = 0U;
            UINT32 changed_height = 0U;
            const HRESULT major_hr = changed_type
                ? changed_type->GetGUID(MF_MT_MAJOR_TYPE, &major) : E_POINTER;
            const HRESULT subtype_hr = changed_type
                ? changed_type->GetGUID(MF_MT_SUBTYPE, &subtype) : E_POINTER;
            const HRESULT size_hr = changed_type
                ? MFGetAttributeSize(changed_type.get(), MF_MT_FRAME_SIZE, &changed_width, &changed_height)
                : E_POINTER;
            if (FAILED(hr) || !changed_type ||
                FAILED(major_hr) || FAILED(subtype_hr) || FAILED(size_hr) ||
                major != MFMediaType_Video || subtype != MFVideoFormat_NV12 ||
                changed_width != width || changed_height != height) {
                char diagnostic[256]{};
                std::snprintf(diagnostic, sizeof(diagnostic),
                    "Video SourceReader changed to an unexpected format instead of negotiated NV12 "
                    "(type=0x%08X/0x%08X, size=%u x %u; expected %u x %u; hr=0x%08X/0x%08X/0x%08X/0x%08X).",
                    static_cast<unsigned int>(major.Data1), static_cast<unsigned int>(subtype.Data1),
                    changed_width, changed_height, width, height,
                    static_cast<unsigned int>(hr), static_cast<unsigned int>(major_hr),
                    static_cast<unsigned int>(subtype_hr), static_cast<unsigned int>(size_hr));
                set_error(context, diagnostic);
                return LPB_RESULT_INTERNAL_ERROR;
            }
        }
        if (sample) {
            if (timeline_index >= source_timeline.presentation_order.size() ||
                decoded_samples == (std::numeric_limits<uint32_t>::max)()) {
                set_error(context, "OutputValidation: Media Foundation decoded more video samples than the Native timeline.");
                return LPB_RESULT_INTERNAL_ERROR;
            }
            const auto& timeline_entry = source_timeline.presentation_order[timeline_index++];
            ++decoded_samples;
            if (timeline_entry.visible) {
                if (lpb_context_check_cancelled(context) == LPB_RESULT_CANCELLED) {
                    set_error(context, "Video conversion was cancelled while feeding the software encoder.");
                    return LPB_RESULT_CANCELLED;
                }
                hr = sample->SetSampleTime(timeline_entry.normalized_time_100ns);
                if (SUCCEEDED(hr)) hr = sample->SetSampleDuration(timeline_entry.duration_100ns);
                if (FAILED(hr)) {
                    set_error(context, "Media Foundation could not apply Native-validated visible video timing.");
                    return LPB_RESULT_INTERNAL_ERROR;
                }
                bool accepted = false;
                for (size_t attempt = 0U; attempt < 4U; ++attempt) {
                    if (lpb_context_check_cancelled(context) == LPB_RESULT_CANCELLED) {
                        set_error(context, "Video conversion was cancelled while feeding the software encoder.");
                        return LPB_RESULT_CANCELLED;
                    }
                    hr = encoder->ProcessInput(input_stream, sample.get(), 0U);
                    if (hr == MF_E_NOTACCEPTING) {
                        bool made_progress = false;
                        const auto drain = drain_software_video_mft(context, encoder.get(), output_stream,
                            output_info, source_timeline.visible_sample_count, encoded, made_progress);
                        if (drain == mf_encoder_drain_status::cancelled) return LPB_RESULT_CANCELLED;
                        if (drain == mf_encoder_drain_status::failed || !made_progress) {
                            if (drain != mf_encoder_drain_status::failed) {
                                set_error(context, "Software video encoder refused input without producing drain progress.");
                            }
                            return LPB_RESULT_INTERNAL_ERROR;
                        }
                        continue;
                    }
                    if (FAILED(hr)) {
                        set_error(context, "Software video encoder rejected a Native-timed NV12 input sample.");
                        return LPB_RESULT_INTERNAL_ERROR;
                    }
                    accepted = true;
                    ++visible_inputs;
                    break;
                }
                if (!accepted) {
                    set_error(context, "Software video encoder exceeded its bounded MF_E_NOTACCEPTING retry limit.");
                    return LPB_RESULT_INTERNAL_ERROR;
                }
                bool made_progress = false;
                const auto drain = drain_software_video_mft(context, encoder.get(), output_stream,
                    output_info, source_timeline.visible_sample_count, encoded, made_progress);
                if (drain == mf_encoder_drain_status::cancelled) return LPB_RESULT_CANCELLED;
                if (drain == mf_encoder_drain_status::failed) return LPB_RESULT_INTERNAL_ERROR;
            }
        } else if ((flags & MF_SOURCE_READERF_ENDOFSTREAM) == 0U) {
            set_error(context, "Video SourceReader returned no decoded sample before end-of-stream.");
            return LPB_RESULT_INTERNAL_ERROR;
        } else if ((flags & MF_SOURCE_READERF_STREAMTICK) != 0U) {
            set_error(context, "Video SourceReader reported a stream tick without a decoded sample.");
            return LPB_RESULT_INTERNAL_ERROR;
        }
        if ((flags & MF_SOURCE_READERF_ENDOFSTREAM) != 0U) reached_end = true;
    }

    if (decoded_samples != source_timeline.sample_count ||
        timeline_index != source_timeline.presentation_order.size() ||
        visible_inputs != source_timeline.visible_sample_count) {
        set_error(context, "OutputValidation: decoded video sample count differs from the Native timeline.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
    hr = encoder->ProcessMessage(MFT_MESSAGE_NOTIFY_END_OF_STREAM, input_stream);
    if (SUCCEEDED(hr)) hr = encoder->ProcessMessage(MFT_MESSAGE_COMMAND_DRAIN, 0U);
    if (FAILED(hr)) {
        set_error(context, "Software video encoder failed its end-of-stream drain command.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
    while (true) {
        bool made_progress = false;
        const auto drain = drain_software_video_mft(context, encoder.get(), output_stream,
            output_info, source_timeline.visible_sample_count, encoded, made_progress);
        if (drain == mf_encoder_drain_status::cancelled) return LPB_RESULT_CANCELLED;
        if (drain == mf_encoder_drain_status::failed) return LPB_RESULT_INTERNAL_ERROR;
        if (drain == mf_encoder_drain_status::need_input) break;
    }
    hr = encoder->ProcessMessage(MFT_MESSAGE_NOTIFY_END_STREAMING, 0U);
    if (FAILED(hr)) {
        set_error(context, "Software video encoder failed to end streaming.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
    hr = encoder->GetOutputCurrentType(output_stream, final_video_type.put());
    if (FAILED(hr) || !final_video_type) {
        set_error(context, "Software video encoder did not expose its negotiated compressed output media type.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
    GUID final_major = GUID_NULL;
    GUID final_subtype = GUID_NULL;
    UINT32 final_width = 0U;
    UINT32 final_height = 0U;
    const GUID expected_subtype =
        target_codec == LPB_VIDEO_CODEC_HEVC ? MFVideoFormat_HEVC : MFVideoFormat_H264;
    if (FAILED(final_video_type->GetGUID(MF_MT_MAJOR_TYPE, &final_major)) ||
        FAILED(final_video_type->GetGUID(MF_MT_SUBTYPE, &final_subtype)) ||
        FAILED(MFGetAttributeSize(final_video_type.get(), MF_MT_FRAME_SIZE, &final_width, &final_height)) ||
        final_major != MFMediaType_Video || final_subtype != expected_subtype ||
        final_width != width || final_height != height) {
        set_error(context, "Software video encoder negotiated an unexpected compressed codec or dimensions.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
    if (!set_mf_video_color_attributes(final_video_type.get(), primaries, transfer, matrix, nominal_range)) {
        set_error(context, "Software video encoder output type could not retain the source SDR color attributes.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
    if (target_codec == LPB_VIDEO_CODEC_H264 && !normalize_baseline_end_timestamps(
            context, final_video_type.get(), source_timeline, encoded)) return LPB_RESULT_INTERNAL_ERROR;
    return validate_software_video_mft_timing(context, source_timeline, encoded)
        ? LPB_RESULT_OK : LPB_RESULT_INTERNAL_ERROR;
}
} // namespace video_detail

} // namespace lpb::media
