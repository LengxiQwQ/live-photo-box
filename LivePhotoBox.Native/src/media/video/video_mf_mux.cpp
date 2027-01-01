#include "media/video/video_internal.h"

namespace lpb::media {
using namespace video_detail;

namespace video_detail {
bool mf_pcm_type_matches(
    IMFMediaType* type,
    UINT32 sample_rate,
    UINT32 channels) noexcept
{
    if (type == nullptr || sample_rate == 0U || channels == 0U) return false;
    GUID major = GUID_NULL;
    GUID subtype = GUID_NULL;
    UINT32 bits = 0U;
    UINT32 actual_rate = 0U;
    UINT32 actual_channels = 0U;
    UINT32 block_alignment = 0U;
    UINT32 average_bytes = 0U;
    const UINT32 expected_alignment = channels * 2U;
    return SUCCEEDED(type->GetGUID(MF_MT_MAJOR_TYPE, &major)) &&
        SUCCEEDED(type->GetGUID(MF_MT_SUBTYPE, &subtype)) &&
        SUCCEEDED(type->GetUINT32(MF_MT_AUDIO_BITS_PER_SAMPLE, &bits)) &&
        SUCCEEDED(type->GetUINT32(MF_MT_AUDIO_SAMPLES_PER_SECOND, &actual_rate)) &&
        SUCCEEDED(type->GetUINT32(MF_MT_AUDIO_NUM_CHANNELS, &actual_channels)) &&
        SUCCEEDED(type->GetUINT32(MF_MT_AUDIO_BLOCK_ALIGNMENT, &block_alignment)) &&
        SUCCEEDED(type->GetUINT32(MF_MT_AUDIO_AVG_BYTES_PER_SECOND, &average_bytes)) &&
        major == MFMediaType_Audio && subtype == MFAudioFormat_PCM &&
        bits == 16U && actual_rate == sample_rate && actual_channels == channels &&
        block_alignment == expected_alignment &&
        average_bytes == sample_rate * expected_alignment;
}

lpb_result read_software_pcm_audio(
    lpb_context* context,
    const fs::path& input_path,
    UINT32& output_rate,
    UINT32& output_channels,
    mf_owned_ptr<IMFMediaType>& verified_pcm_type,
    std::vector<mf_retained_audio_sample>& samples)
{
    mf_owned_ptr<IMFAttributes> reader_attributes;
    HRESULT hr = MFCreateAttributes(reader_attributes.put(), 1U);
    if (SUCCEEDED(hr)) {
        hr = reader_attributes->SetUINT32(MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS, FALSE);
    }
    if (FAILED(hr)) {
        set_error(context, "Failed to configure a software-only audio SourceReader.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
    mf_owned_ptr<IMFSourceReader> reader;
    hr = MFCreateSourceReaderFromURL(input_path.c_str(), reader_attributes.get(), reader.put());
    if (FAILED(hr) || !reader) {
        set_error(context, "Failed to create a separate software-only audio SourceReader.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
    hr = reader->SetStreamSelection(static_cast<DWORD>(MF_SOURCE_READER_ALL_STREAMS), FALSE);
    if (SUCCEEDED(hr)) {
        hr = reader->SetStreamSelection(static_cast<DWORD>(MF_SOURCE_READER_FIRST_AUDIO_STREAM), TRUE);
    }
    if (FAILED(hr)) {
        set_error(context, "Failed to select only the first audio stream.");
        return LPB_RESULT_INTERNAL_ERROR;
    }

    mf_owned_ptr<IMFMediaType> native_audio_type;
    hr = reader->GetNativeMediaType(
        static_cast<DWORD>(MF_SOURCE_READER_FIRST_AUDIO_STREAM), 0U, native_audio_type.put());
    if (FAILED(hr) || !native_audio_type) {
        set_error(context, "Source declares audio, but Media Foundation cannot read its native audio type.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
    // Compressed AAC facts may describe the mono core of a parametric-stereo
    // stream. Let the software decoder choose its natural PCM layout before
    // applying the existing rate normalization; never downmix from core facts.
    mf_owned_ptr<IMFMediaType> natural_pcm_request;
    hr = MFCreateMediaType(natural_pcm_request.put());
    if (SUCCEEDED(hr)) hr = natural_pcm_request->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Audio);
    if (SUCCEEDED(hr)) hr = natural_pcm_request->SetGUID(MF_MT_SUBTYPE, MFAudioFormat_PCM);
    if (SUCCEEDED(hr)) hr = natural_pcm_request->SetUINT32(MF_MT_AUDIO_BITS_PER_SAMPLE, 16U);
    if (SUCCEEDED(hr)) hr = reader->SetCurrentMediaType(
        static_cast<DWORD>(MF_SOURCE_READER_FIRST_AUDIO_STREAM), nullptr, natural_pcm_request.get());
    mf_owned_ptr<IMFMediaType> natural_pcm_type;
    if (SUCCEEDED(hr)) hr = reader->GetCurrentMediaType(
        static_cast<DWORD>(MF_SOURCE_READER_FIRST_AUDIO_STREAM), natural_pcm_type.put());
    UINT32 raw_sample_rate = 0U;
    UINT32 raw_channels = 0U;
    if (FAILED(hr) || !natural_pcm_type ||
        FAILED(natural_pcm_type->GetUINT32(MF_MT_AUDIO_SAMPLES_PER_SECOND, &raw_sample_rate)) ||
        FAILED(natural_pcm_type->GetUINT32(MF_MT_AUDIO_NUM_CHANNELS, &raw_channels)) ||
        raw_sample_rate == 0U || raw_channels == 0U || raw_channels > 2U) {
        set_error(context, "Unsupported: software audio decoder cannot establish a supported natural mono/stereo PCM layout.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    // Mono/stereo is determined by decoded PCM; only 44.1 kHz stays 44.1 kHz.
    output_channels = raw_channels == 1U ? 1U : 2U;
    output_rate = raw_sample_rate == 44100U ? 44100U : 48000U;
    const UINT32 block_alignment = output_channels * 2U;
    mf_owned_ptr<IMFMediaType> requested_pcm_type;
    hr = MFCreateMediaType(requested_pcm_type.put());
    if (SUCCEEDED(hr)) hr = requested_pcm_type->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Audio);
    if (SUCCEEDED(hr)) hr = requested_pcm_type->SetGUID(MF_MT_SUBTYPE, MFAudioFormat_PCM);
    if (SUCCEEDED(hr)) hr = requested_pcm_type->SetUINT32(MF_MT_AUDIO_BITS_PER_SAMPLE, 16U);
    if (SUCCEEDED(hr)) hr = requested_pcm_type->SetUINT32(MF_MT_AUDIO_SAMPLES_PER_SECOND, output_rate);
    if (SUCCEEDED(hr)) hr = requested_pcm_type->SetUINT32(MF_MT_AUDIO_NUM_CHANNELS, output_channels);
    if (SUCCEEDED(hr)) hr = requested_pcm_type->SetUINT32(MF_MT_AUDIO_BLOCK_ALIGNMENT, block_alignment);
    if (SUCCEEDED(hr)) hr = requested_pcm_type->SetUINT32(
        MF_MT_AUDIO_AVG_BYTES_PER_SECOND, output_rate * block_alignment);
    if (SUCCEEDED(hr)) {
        hr = reader->SetCurrentMediaType(
            static_cast<DWORD>(MF_SOURCE_READER_FIRST_AUDIO_STREAM), nullptr, requested_pcm_type.get());
    }
    if (FAILED(hr)) {
        set_error(context, "Media Foundation could not negotiate the selected PCM16 audio normalization.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
    hr = reader->GetCurrentMediaType(
        static_cast<DWORD>(MF_SOURCE_READER_FIRST_AUDIO_STREAM), verified_pcm_type.put());
    if (FAILED(hr) || !mf_pcm_type_matches(verified_pcm_type.get(), output_rate, output_channels)) {
        set_error(context, "Media Foundation negotiated an audio type that failed strict PCM16 validation.");
        return LPB_RESULT_INTERNAL_ERROR;
    }

    LONGLONG previous_time = 0;
    bool has_previous_time = false;
    bool reached_end = false;
    while (!reached_end) {
        if (lpb_context_check_cancelled(context) == LPB_RESULT_CANCELLED) {
            set_error(context, "Video conversion was cancelled while reading source PCM audio.");
            return LPB_RESULT_CANCELLED;
        }
        DWORD stream_index = 0U;
        DWORD flags = 0U;
        LONGLONG reader_time = 0;
        mf_owned_ptr<IMFSample> sample;
        hr = reader->ReadSample(static_cast<DWORD>(MF_SOURCE_READER_FIRST_AUDIO_STREAM), 0U,
            &stream_index, &flags, &reader_time, sample.put());
        if (FAILED(hr) || (flags & MF_SOURCE_READERF_ERROR) != 0U ||
            (flags & MF_SOURCE_READERF_CURRENTMEDIATYPECHANGED) != 0U) {
            set_error(context, "Media Foundation audio SourceReader failed or changed its negotiated PCM type.");
            return LPB_RESULT_INTERNAL_ERROR;
        }
        if (sample) {
            mf_retained_audio_sample retained{};
            if (!snapshot_mf_audio_sample(sample.get(), block_alignment, retained) ||
                (has_previous_time && retained.time_100ns < previous_time)) {
                set_error(context, "OutputValidation: decoded PCM sample has empty payload, invalid timing, or decreasing source timestamp.");
                return LPB_RESULT_INTERNAL_ERROR;
            }
            previous_time = retained.time_100ns;
            has_previous_time = true;
            retained.sample = std::move(sample);
            try {
                samples.push_back(std::move(retained));
            } catch (...) {
                set_error(context, "Unable to retain decoded PCM audio samples.");
                return LPB_RESULT_INTERNAL_ERROR;
            }
        } else if ((flags & MF_SOURCE_READERF_STREAMTICK) != 0U) {
            if ((flags & MF_SOURCE_READERF_ENDOFSTREAM) != 0U) reached_end = true;
            continue;
        } else if ((flags & MF_SOURCE_READERF_ENDOFSTREAM) == 0U) {
            set_error(context, "Audio SourceReader returned no PCM sample before end-of-stream.");
            return LPB_RESULT_INTERNAL_ERROR;
        }
        if ((flags & MF_SOURCE_READERF_ENDOFSTREAM) != 0U) reached_end = true;
    }
    if (samples.empty()) {
        set_error(context, "Source declares audio, but the separate PCM SourceReader produced no samples.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
    return LPB_RESULT_OK;
}

bool prove_sink_writer_has_no_video_transform(
    lpb_context* context,
    IMFSinkWriterEx* writer,
    DWORD stream_index) noexcept
{
    GUID category = GUID_NULL;
    mf_owned_ptr<IMFTransform> transform;
    const HRESULT hr = writer->GetTransformForStream(stream_index, 0U, &category, transform.put());
    if (hr == MF_E_INVALIDINDEX && !transform) return true;
    set_error(context, "OutputValidation: SinkWriter inserted or could not disprove a video transform.");
    return false;
}

bool prove_sink_writer_has_audio_transform(
    lpb_context* context,
    IMFSinkWriterEx* writer,
    DWORD stream_index) noexcept
{
    size_t transform_count = 0U;
    for (DWORD index = 0U;; ++index) {
        GUID category = GUID_NULL;
        mf_owned_ptr<IMFTransform> transform;
        const HRESULT hr = writer->GetTransformForStream(stream_index, index, &category, transform.put());
        if (hr == MF_E_INVALIDINDEX && !transform) break;
        if (FAILED(hr) || !transform) {
            set_error(context, "OutputValidation: SinkWriter audio transform chain could not be enumerated.");
            return false;
        }
        ++transform_count;
        if (index == (std::numeric_limits<DWORD>::max)()) {
            set_error(context, "OutputValidation: SinkWriter audio transform enumeration did not terminate.");
            return false;
        }
    }
    if (transform_count == 0U) {
        set_error(context, "OutputValidation: SinkWriter did not select an AAC audio transform.");
        return false;
    }
    return true;
}


lpb_result mux_retained_software_samples(
    lpb_context* context,
    const fs::path& output_path,
    IMFMediaType* video_type,
    bool has_audio,
    IMFMediaType* pcm_type,
    UINT32 audio_rate,
    UINT32 audio_channels,
    const std::vector<mf_retained_video_sample>& video_samples,
    const std::vector<mf_retained_audio_sample>& audio_samples)
{
    const bool has_video = video_type != nullptr;
    if ((has_video != !video_samples.empty()) || (!has_video && !has_audio) ||
        (has_audio && (pcm_type == nullptr || audio_samples.empty()))) {
        set_error(context, "OutputValidation: retained software video/audio mux inputs are incomplete.");
        return LPB_RESULT_INTERNAL_ERROR;
    }

    IMFByteStream* raw_stream = nullptr;
    HRESULT hr = MFCreateFile(MF_ACCESSMODE_WRITE, MF_OPENMODE_FAIL_IF_NOT_EXIST,
        MF_FILEFLAGS_ALLOW_WRITE_SHARING, output_path.c_str(), &raw_stream);
    std::unique_ptr<IMFByteStream, mf_byte_stream_closer> owned_stream(raw_stream);
    if (FAILED(hr) || !owned_stream) {
        set_error(context, "Failed to open the owned MP4 staging stream for compressed sample muxing.");
        return LPB_RESULT_INTERNAL_ERROR;
    }

    mf_owned_ptr<IMFAttributes> writer_attributes;
    hr = MFCreateAttributes(writer_attributes.put(), 2U);
    if (SUCCEEDED(hr)) hr = writer_attributes->SetUINT32(MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS, FALSE);
    if (SUCCEEDED(hr)) hr = writer_attributes->SetUINT32(MF_SINK_WRITER_DISABLE_THROTTLING, TRUE);
    if (FAILED(hr)) {
        set_error(context, "Failed to configure a software-only Media Foundation SinkWriter.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
    // Finalize writes the MP4 indexes; Shutdown breaks the media sink's
    // circular references/event queue. Keep this owner alive past all writer
    // interfaces, and retire it on every early-return path as well.
    mf_media_sink_owner sink;
    mf_owned_ptr<IMFSinkWriter> writer;
    hr = MFCreateSinkWriterFromURL(output_path.c_str(), owned_stream.get(),
        writer_attributes.get(), writer.put());
    if (FAILED(hr) || !writer) {
        set_error(context, "Failed to create a Media Foundation SinkWriter for owned MP4 staging.");
        return LPB_RESULT_INTERNAL_ERROR;
    }

    DWORD video_stream = 0U;
    if(has_video) {
        hr = writer->AddStream(video_type, &video_stream);
        if (SUCCEEDED(hr)) hr = writer->SetInputMediaType(video_stream, video_type, nullptr);
    }
    DWORD audio_stream = 0U;
    mf_owned_ptr<IMFMediaType> aac_type;
    if (SUCCEEDED(hr) && has_audio) {
        hr = MFCreateMediaType(aac_type.put());
        if (SUCCEEDED(hr)) hr = aac_type->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Audio);
        if (SUCCEEDED(hr)) hr = aac_type->SetGUID(MF_MT_SUBTYPE, MFAudioFormat_AAC);
        if (SUCCEEDED(hr)) hr = aac_type->SetUINT32(MF_MT_AUDIO_BITS_PER_SAMPLE, 16U);
        if (SUCCEEDED(hr)) hr = aac_type->SetUINT32(MF_MT_AUDIO_SAMPLES_PER_SECOND, audio_rate);
        if (SUCCEEDED(hr)) hr = aac_type->SetUINT32(MF_MT_AUDIO_NUM_CHANNELS, audio_channels);
        if (SUCCEEDED(hr)) hr = aac_type->SetUINT32(
            MF_MT_AUDIO_AVG_BYTES_PER_SECOND, audio_channels == 1U ? 12000U : 16000U);
        if (SUCCEEDED(hr)) hr = writer->AddStream(aac_type.get(), &audio_stream);
        if (SUCCEEDED(hr)) hr = writer->SetInputMediaType(audio_stream, pcm_type, nullptr);
    }
    if (FAILED(hr)) {
        set_error(context, "Media Foundation SinkWriter rejected a compressed video or validated PCM/AAC stream type.");
        return LPB_RESULT_INTERNAL_ERROR;
    }

    hr = writer->BeginWriting();
    if (FAILED(hr)) {
        set_error(context, "Media Foundation SinkWriter could not begin compressed sample muxing.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
    hr = writer->GetServiceForStream(static_cast<DWORD>(MF_SINK_WRITER_MEDIASINK), GUID_NULL,
        IID_PPV_ARGS(&sink.value));
    if (FAILED(hr) || sink.value == nullptr) {
        const std::string reason = "Media Foundation MP4 media sink lifetime ownership could not be queried after BeginWriting; HRESULT=" +
            std::to_string(static_cast<uint32_t>(hr)) + ".";
        set_error(context, reason.c_str());
        return LPB_RESULT_INTERNAL_ERROR;
    }
    mf_owned_ptr<IMFSinkWriterEx> writer_ex;
    hr = writer->QueryInterface(IID_PPV_ARGS(writer_ex.put()));
    if (FAILED(hr) || !writer_ex) {
        set_error(context, "Media Foundation SinkWriter transform ownership could not be queried.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
    if ((has_video && !prove_sink_writer_has_no_video_transform(context, writer_ex.get(), video_stream)) ||
        (has_audio && !prove_sink_writer_has_audio_transform(context, writer_ex.get(), audio_stream))) {
        return LPB_RESULT_INTERNAL_ERROR;
    }

    for (size_t index = 0U; index < video_samples.size(); ++index) {
        if (lpb_context_check_cancelled(context) == LPB_RESULT_CANCELLED) {
            set_error(context, "Video conversion was cancelled while muxing retained compressed video samples.");
            return LPB_RESULT_CANCELLED;
        }
        const auto& retained = video_samples[index];
        mf_retained_video_sample current{};
        if (!retained.sample || !snapshot_mf_video_sample(retained.sample.get(), current) ||
            !same_mf_video_sample_facts(retained, current)) {
            set_error(context, "OutputValidation: retained MFT video sample changed before muxing.");
            return LPB_RESULT_INTERNAL_ERROR;
        }
        hr = writer->WriteSample(video_stream, retained.sample.get());
        if (FAILED(hr)) {
            set_error(context, "Media Foundation SinkWriter rejected a retained compressed video sample.");
            return LPB_RESULT_INTERNAL_ERROR;
        }
    }

    if (has_audio) {
        const UINT32 block_alignment = audio_channels * 2U;
        LONGLONG previous_audio_time = 0;
        bool has_previous_audio_time = false;
        for (size_t index = 0U; index < audio_samples.size(); ++index) {
            if (lpb_context_check_cancelled(context) == LPB_RESULT_CANCELLED) {
                set_error(context, "Video conversion was cancelled while muxing retained PCM audio samples.");
                return LPB_RESULT_CANCELLED;
            }
            const auto& retained = audio_samples[index];
            mf_retained_audio_sample current{};
            if (!retained.sample ||
                !snapshot_mf_audio_sample(retained.sample.get(), block_alignment, current) ||
                !same_mf_audio_sample_facts(retained, current) ||
                (has_previous_audio_time && current.time_100ns < previous_audio_time)) {
                set_error(context, "OutputValidation: retained PCM sample changed or left source-reader order before muxing.");
                return LPB_RESULT_INTERNAL_ERROR;
            }
            previous_audio_time = current.time_100ns;
            has_previous_audio_time = true;
            hr = writer->WriteSample(audio_stream, retained.sample.get());
            if (FAILED(hr)) {
                set_error(context, "Media Foundation SinkWriter rejected a retained PCM audio sample.");
                return LPB_RESULT_INTERNAL_ERROR;
            }
        }
    }

    if (lpb_context_check_cancelled(context) == LPB_RESULT_CANCELLED) {
        set_error(context, "Video conversion was cancelled before SinkWriter finalization.");
        return LPB_RESULT_CANCELLED;
    }
    hr = writer->Finalize();
    if (FAILED(hr)) {
        set_error(context, "Media Foundation SinkWriter failed to finalize the completed compressed-sample mux.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
    writer_ex.reset();
    writer.reset();
    hr = sink.close();
    if (FAILED(hr) && hr != MF_E_SHUTDOWN) {
        set_error(context, "Media Foundation MP4 media sink shutdown failed after finalization.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
    return LPB_RESULT_OK;
}

bool disable_source_reader_video_frame_rate_conversion(
    lpb_context* context,
    IMFSourceReader* reader) noexcept
{
    if (reader == nullptr) return false;
    mf_owned_ptr<IMFSourceReaderEx> reader_ex;
    HRESULT hr = reader->QueryInterface(IID_PPV_ARGS(reader_ex.put()));
    if (FAILED(hr) || !reader_ex) {
        set_error(context, "Media Foundation SourceReader cannot expose its software video-processing chain.");
        return false;
    }

    for (DWORD index = 0U; index < 32U; ++index) {
        GUID category = GUID_NULL;
        mf_owned_ptr<IMFTransform> transform;
        hr = reader_ex->GetTransformForStream(
            static_cast<DWORD>(MF_SOURCE_READER_FIRST_VIDEO_STREAM), index,
            &category, transform.put());
        if (hr == MF_E_INVALIDINDEX && !transform) return true;
        if (FAILED(hr) || !transform) {
            set_error(context, "Media Foundation SourceReader video-processing chain could not be enumerated.");
            return false;
        }
        if (category == MFT_CATEGORY_VIDEO_PROCESSOR) {
            mf_owned_ptr<IMFAttributes> attributes;
            hr = transform->GetAttributes(attributes.put());
            if (FAILED(hr) || !attributes ||
                FAILED(attributes->SetUINT32(MF_XVP_DISABLE_FRC, TRUE))) {
                set_error(context, "Media Foundation video processor could not disable frame-rate conversion.");
                return false;
            }
        }
    }
    set_error(context, "Media Foundation SourceReader video-processing chain exceeded its bounded transform count.");
    return false;
}

lpb_result transcode_sdr_video_to_owned_staging(
    lpb_context* context,
    const fs::path& input_path,
    const fs::path& output_path,
    const lpb_video_item_facts& source_facts,
    const isobmff_video_profile& source_profile,
    lpb_video_codec target_codec,
    int32_t crf,
    const isobmff_video_presentation_timeline& source_timeline)
{
    mf_runtime_guard runtime;
    if (!runtime.start(context)) return LPB_RESULT_INTERNAL_ERROR;

    UINT32 primaries = 0U;
    UINT32 transfer = 0U;
    UINT32 matrix = 0U;
    UINT32 nominal_range = 0U;
    if (!map_profile_color_to_media_foundation(
            source_profile, primaries, transfer, matrix, nominal_range)) {
        set_error(context, "Unsupported: Media Foundation cannot represent the source SDR CICP profile; no fallback.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    mf_owned_ptr<IMFAttributes> video_reader_attributes;
    HRESULT hr = MFCreateAttributes(video_reader_attributes.put(), 3U);
    if (SUCCEEDED(hr)) hr = video_reader_attributes->SetUINT32(
        MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS, FALSE);
    if (SUCCEEDED(hr)) hr = video_reader_attributes->SetUINT32(
        MF_SOURCE_READER_ENABLE_ADVANCED_VIDEO_PROCESSING, TRUE);
    if (SUCCEEDED(hr)) hr = video_reader_attributes->SetUINT32(
        MF_READWRITE_DISABLE_CONVERTERS, FALSE);
    if (FAILED(hr)) {
        set_error(context, "Failed to configure a software-only video SourceReader.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
    mf_owned_ptr<IMFSourceReader> video_reader;
    hr = MFCreateSourceReaderFromURL(input_path.c_str(), video_reader_attributes.get(), video_reader.put());
    if (FAILED(hr) || !video_reader) {
        set_error(context, "Failed to open source video with a software-only Media Foundation reader.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
    hr = video_reader->SetStreamSelection(static_cast<DWORD>(MF_SOURCE_READER_ALL_STREAMS), FALSE);
    if (SUCCEEDED(hr)) {
        hr = video_reader->SetStreamSelection(static_cast<DWORD>(MF_SOURCE_READER_FIRST_VIDEO_STREAM), TRUE);
    }
    if (FAILED(hr)) {
        set_error(context, "Failed to select only the first video stream.");
        return LPB_RESULT_INTERNAL_ERROR;
    }

    mf_owned_ptr<IMFMediaType> native_video_type;
    hr = video_reader->GetNativeMediaType(
        static_cast<DWORD>(MF_SOURCE_READER_FIRST_VIDEO_STREAM), 0U, native_video_type.put());
    if (FAILED(hr) || !native_video_type) {
        set_error(context, "Failed to query native video stream media type.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
    UINT32 width = source_facts.width > 0U ? source_facts.width : 1920U;
    UINT32 height = source_facts.height > 0U ? source_facts.height : 1080U;
    UINT32 raw_fps_num = 0U;
    UINT32 raw_fps_den = 0U;
    const bool raw_rate_valid =
        SUCCEEDED(MFGetAttributeRatio(native_video_type.get(), MF_MT_FRAME_RATE, &raw_fps_num, &raw_fps_den)) &&
        raw_fps_num != 0U && raw_fps_den != 0U;
    const isobmff_nominal_frame_rate nominal_rate = compute_nominal_video_frame_rate(
        source_timeline, raw_rate_valid ? raw_fps_num : 0U, raw_rate_valid ? raw_fps_den : 0U);
    const UINT32 fps_num = nominal_rate.num;
    const UINT32 fps_den = nominal_rate.den;
    const bool source_rate_valid = (fps_num != 0U && fps_den != 0U);
    UINT32 native_width = 0U;
    UINT32 native_height = 0U;
    if (SUCCEEDED(MFGetAttributeSize(native_video_type.get(), MF_MT_FRAME_SIZE, &native_width, &native_height)) &&
        native_width != 0U && native_height != 0U) {
        width = native_width;
        height = native_height;
    }

    double bitrate_fps = source_rate_valid
        ? static_cast<double>(fps_num) / fps_den : 30.0;
    if (bitrate_fps <= 0.0 || bitrate_fps > 240.0) bitrate_fps = 30.0;
    const double bits_per_pixel = target_codec == LPB_VIDEO_CODEC_HEVC ? 0.08 : 0.12;
    uint32_t average_bitrate = static_cast<uint32_t>(width * height * bitrate_fps * bits_per_pixel);
    if (crf > 0 && crf <= 51) {
        const double crf_factor = std::pow(2.0, (23.0 - static_cast<double>(crf)) / 6.0);
        average_bitrate = static_cast<uint32_t>(average_bitrate * crf_factor);
    }
    if (average_bitrate < 500000U) average_bitrate = 500000U;
    if (average_bitrate > 50000000U) average_bitrate = 50000000U;

    mf_owned_ptr<IMFMediaType> reader_request_type;
    hr = MFCreateMediaType(reader_request_type.put());
    if (SUCCEEDED(hr)) hr = reader_request_type->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
    if (SUCCEEDED(hr)) hr = reader_request_type->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_NV12);
    if (SUCCEEDED(hr)) hr = MFSetAttributeSize(reader_request_type.get(), MF_MT_FRAME_SIZE, width, height);
    if (SUCCEEDED(hr)) hr = MFSetAttributeRatio(reader_request_type.get(), MF_MT_PIXEL_ASPECT_RATIO, 1U, 1U);
    if (SUCCEEDED(hr)) hr = reader_request_type->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
    if (SUCCEEDED(hr) && !set_mf_video_color_attributes(
            reader_request_type.get(), primaries, transfer, matrix, nominal_range)) hr = E_INVALIDARG;
    if (SUCCEEDED(hr)) {
        hr = video_reader->SetCurrentMediaType(
            static_cast<DWORD>(MF_SOURCE_READER_FIRST_VIDEO_STREAM), nullptr, reader_request_type.get());
    }
    if (SUCCEEDED(hr) && !disable_source_reader_video_frame_rate_conversion(context, video_reader.get())) {
        return LPB_RESULT_INTERNAL_ERROR;
    }
    if (FAILED(hr)) {
        set_error(context, "Media Foundation could not negotiate software-decoded NV12 at the source dimensions and CICP.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
    mf_owned_ptr<IMFMediaType> reader_video_type;
    hr = video_reader->GetCurrentMediaType(
        static_cast<DWORD>(MF_SOURCE_READER_FIRST_VIDEO_STREAM), reader_video_type.put());
    GUID reader_major = GUID_NULL;
    GUID reader_subtype = GUID_NULL;
    UINT32 reader_width = 0U;
    UINT32 reader_height = 0U;
    if (FAILED(hr) || !reader_video_type ||
        FAILED(reader_video_type->GetGUID(MF_MT_MAJOR_TYPE, &reader_major)) ||
        FAILED(reader_video_type->GetGUID(MF_MT_SUBTYPE, &reader_subtype)) ||
        FAILED(MFGetAttributeSize(reader_video_type.get(), MF_MT_FRAME_SIZE, &reader_width, &reader_height)) ||
        reader_major != MFMediaType_Video || reader_subtype != MFVideoFormat_NV12 ||
        reader_width != width || reader_height != height) {
        set_error(context, "Media Foundation negotiated an unexpected video SourceReader type instead of NV12.");
        return LPB_RESULT_INTERNAL_ERROR;
    }

    std::vector<mf_retained_video_sample> encoded_video;
    mf_owned_ptr<IMFMediaType> final_video_type;
    lpb_result result = run_software_video_mft(context, video_reader.get(), reader_video_type.get(),
        width, height, average_bitrate, primaries, transfer, matrix, nominal_range,
        source_rate_valid, fps_num, fps_den, target_codec, source_timeline,
        encoded_video, final_video_type);
    if (result != LPB_RESULT_OK) return result;
    video_reader.reset();

    const bool has_audio = source_facts.has_audio != 0U;
    UINT32 audio_rate = 0U;
    UINT32 audio_channels = 0U;
    mf_owned_ptr<IMFMediaType> verified_pcm_type;
    std::vector<mf_retained_audio_sample> decoded_audio;
    if (has_audio) {
        result = read_software_pcm_audio(
            context, input_path, audio_rate, audio_channels, verified_pcm_type, decoded_audio);
        if (result != LPB_RESULT_OK) return result;
    }
    return mux_retained_software_samples(context, output_path, final_video_type.get(),
        has_audio, verified_pcm_type.get(), audio_rate, audio_channels, encoded_video, decoded_audio);
}
} // namespace video_detail

} // namespace lpb::media
