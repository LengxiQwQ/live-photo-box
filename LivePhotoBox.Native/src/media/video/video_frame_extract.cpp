#include "media/video/video_internal.h"

#include "containers/heif_internal.h"
#include "containers/isobmff_mebx_transplant.h"
#include "containers/isobmff_video_profile.h"
#include "media/heic_backend.h"
#include "media/jpeg_backend.h"
#include "media/jpeg_gainmap_mpf.h"
#include "media/jpeg_observation.h"
#include "metadata/exif.h"
#include "metadata/edit_photo_tags.h"

#include <cmath>
#include <cstdio>
#include <system_error>

#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>
#include <wincodec.h>
#pragma comment(lib, "windowscodecs.lib")
#pragma comment(lib, "ole32.lib")

namespace lpb::media {
namespace {

constexpr uint64_t kMaxVideoReadBytes = 512ULL * 1024ULL * 1024ULL;
constexpr uint64_t kMaxImageReadBytes = 128ULL * 1024ULL * 1024ULL;

bool extract_jpeg_exif_payload(std::span<const uint8_t> bytes, std::vector<uint8_t>& out_exif) noexcept
{
    out_exif.clear();
    if (bytes.size() < 4U || bytes[0] != 0xFFU || bytes[1] != 0xD8U)
        return false;

    size_t pos = 2U;
    while (pos + 2U <= bytes.size())
    {
        if (bytes[pos] != 0xFFU)
            return false;
        while (pos < bytes.size() && bytes[pos] == 0xFFU)
            ++pos;
        if (pos >= bytes.size())
            return false;
        const uint8_t marker = bytes[pos++];
        if (marker == 0xDAU || marker == 0xD9U) // SOS or EOI
            break;
        if (marker == 0x00U || (marker >= 0xD0U && marker <= 0xD7U))
            continue;
        if (pos + 2U > bytes.size())
            return false;
        const uint16_t segment_len = static_cast<uint16_t>((static_cast<uint16_t>(bytes[pos]) << 8U) | bytes[pos + 1U]);
        if (segment_len < 2U || pos + segment_len > bytes.size())
            return false;
        if (marker == 0xE1U && segment_len >= 8U)
        {
            const std::span<const uint8_t> payload = bytes.subspan(pos + 2U, segment_len - 2U);
            static constexpr uint8_t kExifHeader[6]{'E', 'x', 'i', 'f', 0x00U, 0x00U};
            if (payload.size() >= sizeof(kExifHeader) &&
                std::memcmp(payload.data(), kExifHeader, sizeof(kExifHeader)) == 0)
            {
                out_exif.assign(payload.begin(), payload.end());
                return true;
            }
        }
        pos += segment_len;
    }
    return false;
}

bool extract_heic_exif_payload(std::span<const uint8_t> bytes, std::vector<uint8_t>& out_exif) noexcept
{
    out_exif.clear();
    if (bytes.size() < 12U)
        return false;
    // Slice bounded top-level HEIC boxes (ftyp/meta/mdat/free/...) stopping before any appended MP4.
    size_t pos = 0U;
    bool saw_ftyp = false;
    while (pos + 8U <= bytes.size())
    {
        const uint32_t size32 = (static_cast<uint32_t>(bytes[pos]) << 24U) |
            (static_cast<uint32_t>(bytes[pos + 1U]) << 16U) |
            (static_cast<uint32_t>(bytes[pos + 2U]) << 8U) |
            static_cast<uint32_t>(bytes[pos + 3U]);
        if (size32 != 1U && size32 < 8U)
            break;
        uint64_t box_size = size32;
        if (size32 == 1U)
        {
            if (pos + 16U > bytes.size())
                break;
            box_size = 0U;
            for (size_t i = 0U; i < 8U; ++i)
                box_size = (box_size << 8U) | bytes[pos + 8U + i];
            if (box_size < 16U)
                break;
        }
        if (box_size > bytes.size() - pos)
            break;
        const uint8_t* type = bytes.data() + pos + 4U;
        const bool is_ftyp = std::memcmp(type, "ftyp", 4U) == 0;
        if (is_ftyp)
        {
            if (saw_ftyp) // Embedded MP4 starts here.
                break;
            saw_ftyp = true;
        }
        else if (!saw_ftyp)
        {
            break;
        }
        else if (std::memcmp(type, "mpvd", 4U) == 0 ||
                 std::memcmp(type, "sefd", 4U) == 0 ||
                 std::memcmp(type, "moov", 4U) == 0 ||
                 std::memcmp(type, "moof", 4U) == 0)
        {
            // Stop before Google Motion Photo V2 / Samsung HEIC appended motion-video or trailer boxes.
            break;
        }
        pos += static_cast<size_t>(box_size);
    }
    if (!saw_ftyp || pos < 12U)
        return false;

    lpb::containers::heif_primary_properties props{};
    std::string error;
    if (!lpb::containers::observe_primary_item_properties(bytes.first(pos), props, error) ||
        props.exif_payload.empty())
    {
        return false;
    }
    out_exif = std::move(props.exif_payload);
    return true;
}

bool normalize_cover_exif_payload(
    std::vector<uint8_t>& exif_payload,
    uint32_t frame_width,
    uint32_t frame_height) noexcept
{
    if (exif_payload.size() <= 14U)
        return false;
    uint32_t orientation = 1U;
    exif_observation obs{};
    jpeg_observation_failure failure{};
    if (!observe_exif(exif_payload, orientation, obs, failure, true, true))
        return false;

    auto tiff = std::span<uint8_t>(exif_payload).subspan(6U);
    const bool be = obs.big_endian;
    const auto read_val = [&](size_t at, size_t size) noexcept -> uint32_t {
        uint32_t v = 0U;
        for (size_t i = 0U; i < size; ++i)
            v |= static_cast<uint32_t>(tiff[at + i]) << ((be ? size - i - 1U : i) * 8U);
        return v;
    };
    const auto store_val = [&](size_t at, size_t size, uint32_t v) noexcept {
        for (size_t i = 0U; i < size; ++i)
            tiff[at + i] = static_cast<uint8_t>(v >> ((be ? size - i - 1U : i) * 8U));
    };

    const auto patch_ifd = [&](uint32_t offset, bool root) noexcept {
        if (offset == 0U || offset > tiff.size() || tiff.size() - offset < 6U)
            return false;
        const uint32_t count = read_val(offset, 2U);
        if (count > (tiff.size() - offset - 6U) / 12U)
            return false;
        for (uint32_t i = 0U; i < count; ++i)
        {
            const size_t at = static_cast<size_t>(offset) + 2U + static_cast<size_t>(i) * 12U;
            const uint32_t tag = read_val(at, 2U);
            const uint32_t type = read_val(at + 2U, 2U);
            const uint32_t elements = read_val(at + 4U, 4U);
            if (elements != 1U || (type != 3U && type != 4U))
                continue;
            const size_t sz = (type == 3U) ? 2U : 4U;
            if (root && tag == 0x0112U)
                store_val(at + 8U, sz, 1U);
            else if ((root && tag == 0x0100U) || (!root && tag == 0xA002U))
                store_val(at + 8U, sz, frame_width);
            else if ((root && tag == 0x0101U) || (!root && tag == 0xA003U))
                store_val(at + 8U, sz, frame_height);
        }
        if (root)
        {
            // Detach IFD1 thumbnail so viewers never display the previous cover's stale thumbnail.
            store_val(static_cast<size_t>(offset) + 2U + static_cast<size_t>(count) * 12U, 4U, 0U);
        }
        return true;
    };

    if (!patch_ifd(obs.ifd0_offset, true))
        return false;
    if (obs.exif_ifd_offset != 0U)
        static_cast<void>(patch_ifd(obs.exif_ifd_offset, false));

    uint32_t verify_orientation = 0U;
    exif_observation verify_obs{};
    jpeg_observation_failure verify_fail{};
    return observe_exif(exif_payload, verify_orientation, verify_obs, verify_fail, true) &&
        verify_orientation == 1U;
}

bool try_prepare_normalized_exif(
    const char* metadata_source_image_path,
    uint32_t frame_width,
    uint32_t frame_height,
    std::vector<uint8_t>& out_exif) noexcept
{
    out_exif.clear();
    if (metadata_source_image_path == nullptr || metadata_source_image_path[0] == '\0')
        return false;

    windows_readonly_source reader;
    if (!reader.open(utf8_to_path(metadata_source_image_path)))
        return false;
    std::vector<uint8_t> image_bytes;
    if (!reader.read_all_bounded(12U, kMaxImageReadBytes, image_bytes))
        return false;

    bool extracted = false;
    if (image_bytes.size() >= 4U && image_bytes[0] == 0xFFU && image_bytes[1] == 0xD8U)
        extracted = extract_jpeg_exif_payload(image_bytes, out_exif);
    else
        extracted = extract_heic_exif_payload(image_bytes, out_exif);

    if (!extracted || !normalize_cover_exif_payload(out_exif, frame_width, frame_height))
    {
        out_exif.clear();
        return false;
    }
    return true;
}

void copy_tight_rgb24(
    const uint8_t* pixels,
    uint32_t width,
    uint32_t height,
    uint32_t stride_bytes,
    std::vector<uint8_t>& out_rgb)
{
    const size_t row_bytes = static_cast<size_t>(width) * 3U;
    out_rgb.resize(row_bytes * static_cast<size_t>(height));
    if (stride_bytes == row_bytes)
    {
        std::memcpy(out_rgb.data(), pixels, out_rgb.size());
    }
    else
    {
        for (uint32_t y = 0U; y < height; ++y)
        {
            std::memcpy(
                out_rgb.data() + static_cast<size_t>(y) * row_bytes,
                pixels + static_cast<size_t>(y) * stride_bytes,
                row_bytes);
        }
    }
}

bool write_heic_cover_file(
    lpb_context* context,
    const char* output_path,
    uint32_t width,
    uint32_t height,
    std::vector<uint8_t> rgb,
    int32_t quality,
    std::span<const uint8_t> exif_payload) noexcept
{
    pixel_surface surface{};
    surface.width = width;
    surface.height = height;
    surface.channels = 3U;
    surface.signal_bit_depth = 8U;
    surface.storage_bit_depth = 8U;
    surface.stride = static_cast<uint64_t>(width) * 3U;
    surface.pixels = std::move(rgb);

    const std::span<const uint8_t> tiff = exif_payload.size() > 6U
        ? exif_payload.subspan(6U)
        : std::span<const uint8_t>{};

    std::vector<uint8_t> encoded;
    if (encode_heic_primary_metadata_bytes(context, surface, quality, tiff, {}, encoded) != LPB_RESULT_OK)
        return false;

    const fs::path dest = utf8_to_path(output_path);
    windows_owned_output output;
    if (!output.create(dest, L"lpb-heic-cover") ||
        !output.write_all(encoded) ||
        !output.flush() ||
        !output.ready_to_consume() ||
        !output.publish_registered_no_replace(context, LPB_ARTIFACT_PRIMARY_IMAGE, dest))
    {
        static_cast<void>(abort_owned_output_and_report(
            context, output, "Failed to write HEIC cover image atomically."));
        return false;
    }
    return true;
}

struct single_frame_capture
{
    bool captured{};
    uint32_t width{};
    uint32_t height{};
    std::vector<uint8_t> rgb;
};

int32_t LPB_VIDEO_SIDECAR_CALL capture_single_frame_cb(
    void* ctx,
    uint32_t /*frame_index*/,
    int64_t /*pts_us*/,
    uint32_t width,
    uint32_t height,
    const uint8_t* rgb24_pixels,
    uint32_t stride_bytes) noexcept
{
    auto* cap = static_cast<single_frame_capture*>(ctx);
    if (cap == nullptr || rgb24_pixels == nullptr || width == 0U || height == 0U ||
        stride_bytes < width * 3U)
    {
        return LPB_VIDEO_SIDECAR_IO_ERROR;
    }
    try
    {
        copy_tight_rgb24(rgb24_pixels, width, height, stride_bytes, cap->rgb);
        cap->width = width;
        cap->height = height;
        cap->captured = true;
        return LPB_VIDEO_SIDECAR_IO_OK;
    }
    catch (...)
    {
        return LPB_VIDEO_SIDECAR_IO_ERROR;
    }
}

struct timeline_capture
{
    lpb_context* context{};
    fs::path output_dir;
    int32_t quality{85};
    lpb_timeline_frame_entry_v1* entries{};
    uint32_t entries_capacity{};
    uint32_t count{};
    bool write_failed{};
};

int32_t LPB_VIDEO_SIDECAR_CALL capture_timeline_frame_cb(
    void* ctx,
    uint32_t frame_index,
    int64_t pts_us,
    uint32_t width,
    uint32_t height,
    const uint8_t* rgb24_pixels,
    uint32_t stride_bytes) noexcept
{
    auto* cap = static_cast<timeline_capture*>(ctx);
    if (cap == nullptr || cap->context == nullptr || rgb24_pixels == nullptr ||
        width == 0U || height == 0U || stride_bytes < width * 3U)
    {
        return LPB_VIDEO_SIDECAR_IO_ERROR;
    }
    if (lpb_context_check_cancelled(cap->context) == LPB_RESULT_CANCELLED)
        return LPB_VIDEO_SIDECAR_IO_CANCELLED;

    try
    {
        wchar_t name_buf[32]{};
        std::swprintf(name_buf, std::size(name_buf), L"frame_%06u.jpg", static_cast<unsigned>(cap->count + 1U));
        const fs::path file_path = cap->output_dir / name_buf;
        const auto utf8_u8 = file_path.u8string();
        const std::string utf8_path(reinterpret_cast<const char*>(utf8_u8.data()), utf8_u8.size());

        std::vector<uint8_t> tight_rgb;
        copy_tight_rgb24(rgb24_pixels, width, height, stride_bytes, tight_rgb);
        if (encode_rgb_jpeg_file(cap->context, utf8_path.c_str(), width, height, tight_rgb, cap->quality) != LPB_RESULT_OK)
        {
            cap->write_failed = true;
            return LPB_VIDEO_SIDECAR_IO_ERROR;
        }
        if (cap->entries != nullptr && cap->count < cap->entries_capacity)
        {
            cap->entries[cap->count] = { frame_index, 0U, pts_us };
        }
        cap->count++;
        return LPB_VIDEO_SIDECAR_IO_OK;
    }
    catch (...)
    {
        cap->write_failed = true;
        return LPB_VIDEO_SIDECAR_IO_ERROR;
    }
}

} // namespace

lpb_result extract_video_frame(
    lpb_context* context,
    const char* input_video_path,
    const char* output_image_path,
    const char* metadata_source_image_path,
    const lpb_extract_video_frame_request_v1* request,
    lpb_extracted_frame_info_v1* out_info) noexcept
{
    if (!context || !input_video_path || !output_image_path || !request || !out_info ||
        request->struct_size < sizeof(lpb_extract_video_frame_request_v1) ||
        request->api_version != 1U ||
        request->reserved != 0U || request->reserved2 != 0U ||
        out_info->struct_size < sizeof(lpb_extracted_frame_info_v1))
    {
        if (context) set_error(context, "Invalid arguments for video frame extraction.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    if (request->target_container != LPB_IMAGE_CONTAINER_JPEG &&
        request->target_container != LPB_IMAGE_CONTAINER_HEIC)
    {
        set_error(context, "Unsupported cover frame target image container.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    const uint32_t declared_size = out_info->struct_size;
    *out_info = {};
    out_info->struct_size = declared_size;
    out_info->api_version = 1U;

    const lpb_result cancel = lpb_context_check_cancelled(context);
    if (cancel != LPB_RESULT_OK) return cancel;

    windows_readonly_source reader;
    if (!reader.open(utf8_to_path(input_video_path)) || reader.size() == 0U || reader.size() > kMaxVideoReadBytes)
    {
        set_error(context, "Cannot open source video for frame extraction.");
        return LPB_RESULT_INTERNAL_ERROR;
    }

    lpb_video_sidecar_extract_frames_request_v1 sidecar_req{};
    sidecar_req.struct_size = sizeof(sidecar_req);
    sidecar_req.mode = 0U;
    sidecar_req.target_pts_us = request->target_pts_us;
    sidecar_req.target_frame_index = request->target_frame_index;
    sidecar_req.max_dimension = request->max_dimension;
    sidecar_req.max_frames = 0U;

    single_frame_capture capture{};
    const auto bridge = run_video_sidecar_extract_frames(
        context, reader.reader(), sidecar_req, capture_single_frame_cb, &capture);
    if (bridge.native_result != LPB_RESULT_OK)
    {
        set_error(context, bridge.reason.data());
        return bridge.native_result;
    }
    if (!capture.captured || capture.width == 0U || capture.height == 0U || capture.rgb.empty())
    {
        set_error(context, "Video decoder did not emit the requested frame.");
        return LPB_RESULT_INTERNAL_ERROR;
    }

    std::vector<uint8_t> normalized_exif;
    const bool has_exif = try_prepare_normalized_exif(
        metadata_source_image_path, capture.width, capture.height, normalized_exif);

    const int32_t quality = (request->quality >= 1 && request->quality <= 100) ? request->quality : 95;
    if (request->target_container == LPB_IMAGE_CONTAINER_JPEG)
    {
        const lpb_result enc = encode_rgb_jpeg_file(
            context, output_image_path, capture.width, capture.height, capture.rgb, quality, {}, normalized_exif);
        if (enc != LPB_RESULT_OK) return enc;
    }
    else
    {
        if (!write_heic_cover_file(
                context, output_image_path, capture.width, capture.height, std::move(capture.rgb), quality, normalized_exif))
        {
            return LPB_RESULT_INTERNAL_ERROR;
        }
    }

    out_info->width = capture.width;
    out_info->height = capture.height;
    out_info->selected_pts_us = bridge.sidecar_result.selected_pts_us;
    out_info->selected_frame_index = static_cast<int32_t>(bridge.sidecar_result.selected_frame_index);
    out_info->total_frames = bridge.sidecar_result.total_frames;
    out_info->duration_us = bridge.sidecar_result.duration_us;
    out_info->metadata_copied = has_exif ? 1U : 0U;
    return LPB_RESULT_OK;
}

lpb_result extract_video_timeline_frames(
    lpb_context* context,
    const char* input_video_path,
    const char* output_directory_utf8,
    uint32_t max_dimension,
    uint32_t max_frames,
    int32_t quality,
    lpb_timeline_frame_entry_v1* out_entries,
    uint32_t entries_capacity,
    uint32_t* out_count) noexcept
{
    if (out_count != nullptr) *out_count = 0U;
    if (!context || !input_video_path || !output_directory_utf8 || !out_count ||
        (entries_capacity > 0U && out_entries == nullptr))
    {
        if (context) set_error(context, "Invalid arguments for video timeline frame extraction.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    const lpb_result cancel = lpb_context_check_cancelled(context);
    if (cancel != LPB_RESULT_OK) return cancel;

    const fs::path out_dir = utf8_to_path(output_directory_utf8);
    std::error_code ec;
    fs::create_directories(out_dir, ec);
    if (ec)
    {
        set_error(context, "Cannot create output directory for timeline frames.");
        return LPB_RESULT_INTERNAL_ERROR;
    }

    windows_readonly_source reader;
    if (!reader.open(utf8_to_path(input_video_path)) || reader.size() == 0U || reader.size() > kMaxVideoReadBytes)
    {
        set_error(context, "Cannot open source video for timeline extraction.");
        return LPB_RESULT_INTERNAL_ERROR;
    }

    lpb_video_sidecar_extract_frames_request_v1 sidecar_req{};
    sidecar_req.struct_size = sizeof(sidecar_req);
    sidecar_req.mode = 1U;
    sidecar_req.target_pts_us = 0;
    sidecar_req.target_frame_index = -1;
    sidecar_req.max_dimension = max_dimension;
    sidecar_req.max_frames = max_frames == 0U ? 300U : max_frames;

    timeline_capture capture{};
    capture.context = context;
    capture.output_dir = out_dir;
    capture.quality = (quality >= 1 && quality <= 100) ? quality : 85;
    capture.entries = out_entries;
    capture.entries_capacity = entries_capacity;

    const auto bridge = run_video_sidecar_extract_frames(
        context, reader.reader(), sidecar_req, capture_timeline_frame_cb, &capture);
    *out_count = capture.count;
    if (bridge.native_result != LPB_RESULT_OK)
    {
        if (!capture.write_failed)
            set_error(context, bridge.reason.data());
        return bridge.native_result;
    }
    return LPB_RESULT_OK;
}

lpb_result extract_audio_waveform(
    lpb_context* context,
    const char* input_video_path,
    uint32_t bucket_count,
    float* out_peaks,
    uint32_t peaks_capacity,
    uint32_t* out_count) noexcept
{
    if (out_count != nullptr) *out_count = 0U;
    if (!context || !input_video_path || !out_count ||
        bucket_count == 0U || bucket_count > 512U ||
        out_peaks == nullptr || peaks_capacity < bucket_count)
    {
        if (context) set_error(context, "Invalid arguments for audio waveform extraction.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    const lpb_result cancel = lpb_context_check_cancelled(context);
    if (cancel != LPB_RESULT_OK) return cancel;

    try
    {
        video_detail::mf_runtime_guard mf;
        if (!mf.start(context))
        {
            return LPB_RESULT_OK;
        }

        const fs::path input_path = utf8_to_path(input_video_path);
        video_detail::mf_owned_ptr<IMFSourceReader> reader;
        HRESULT hr = MFCreateSourceReaderFromURL(input_path.c_str(), nullptr, reader.put());
        if (FAILED(hr) || !reader)
        {
            set_error(context, "Cannot open input video for audio waveform extraction.");
            return LPB_RESULT_INTERNAL_ERROR;
        }

        hr = reader->SetStreamSelection(static_cast<DWORD>(MF_SOURCE_READER_ALL_STREAMS), FALSE);
        if (SUCCEEDED(hr))
        {
            hr = reader->SetStreamSelection(static_cast<DWORD>(MF_SOURCE_READER_FIRST_AUDIO_STREAM), TRUE);
        }
        if (FAILED(hr))
        {
            // No audio stream present in the clip; return 0 buckets cleanly.
            return LPB_RESULT_OK;
        }

        video_detail::mf_owned_ptr<IMFMediaType> float_type;
        hr = MFCreateMediaType(float_type.put());
        if (SUCCEEDED(hr)) hr = float_type->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Audio);
        if (SUCCEEDED(hr)) hr = float_type->SetGUID(MF_MT_SUBTYPE, MFAudioFormat_Float);
        if (SUCCEEDED(hr))
        {
            hr = reader->SetCurrentMediaType(
                static_cast<DWORD>(MF_SOURCE_READER_FIRST_AUDIO_STREAM),
                nullptr,
                float_type.get());
        }
        if (FAILED(hr))
        {
            return LPB_RESULT_OK;
        }

        std::vector<float> block_peaks;
        block_peaks.reserve(512U);
        float global_max = 0.0f;
        float current_block_max = 0.0f;
        size_t current_block_samples = 0U;
        constexpr size_t kSamplesPerBlock = 256U;
        constexpr size_t kMaxAudioReadSamples = 20000U;

        for (size_t iteration = 0U; iteration < kMaxAudioReadSamples; ++iteration)
        {
            if (lpb_context_check_cancelled(context) != LPB_RESULT_OK)
                return LPB_RESULT_CANCELLED;

            DWORD stream_index = 0U;
            DWORD flags = 0U;
            LONGLONG timestamp = 0;
            video_detail::mf_owned_ptr<IMFSample> sample;
            hr = reader->ReadSample(
                static_cast<DWORD>(MF_SOURCE_READER_FIRST_AUDIO_STREAM),
                0U,
                &stream_index,
                &flags,
                &timestamp,
                sample.put());
            if (FAILED(hr))
                break;

            if ((flags & MF_SOURCE_READERF_ENDOFSTREAM) != 0U)
                break;

            if (!sample)
                continue;

            video_detail::mf_owned_ptr<IMFMediaBuffer> buffer;
            hr = sample->ConvertToContiguousBuffer(buffer.put());
            if (FAILED(hr) || !buffer)
                continue;

            BYTE* raw_ptr = nullptr;
            DWORD current_len = 0U;
            hr = buffer->Lock(&raw_ptr, nullptr, &current_len);
            if (FAILED(hr) || raw_ptr == nullptr)
                continue;

            const size_t float_count = static_cast<size_t>(current_len) / sizeof(float);
            const auto* samples = reinterpret_cast<const float*>(raw_ptr);
            for (size_t i = 0U; i < float_count; ++i)
            {
                const float sample_val = samples[i];
                const float abs_val = std::isfinite(sample_val) ? std::fabs(sample_val) : 0.0f;
                if (abs_val > current_block_max)
                    current_block_max = abs_val;
                if (abs_val > global_max)
                    global_max = abs_val;

                if (++current_block_samples >= kSamplesPerBlock)
                {
                    block_peaks.push_back(current_block_max);
                    current_block_max = 0.0f;
                    current_block_samples = 0U;
                }
            }
            static_cast<void>(buffer->Unlock());
        }

        if (current_block_samples > 0U)
        {
            block_peaks.push_back(current_block_max);
        }

        if (block_peaks.empty())
        {
            return LPB_RESULT_OK;
        }

        const size_t block_count = block_peaks.size();
        for (uint32_t bucket = 0U; bucket < bucket_count; ++bucket)
        {
            float peak = 0.0f;
            if (block_count < static_cast<size_t>(bucket_count))
            {
                const size_t src_idx = std::min(
                    block_count - 1U,
                    (static_cast<size_t>(bucket) * block_count) / static_cast<size_t>(bucket_count));
                peak = block_peaks[src_idx];
            }
            else
            {
                const size_t start_idx = (static_cast<size_t>(bucket) * block_count) / static_cast<size_t>(bucket_count);
                const size_t end_idx = std::max(
                    start_idx + 1U,
                    std::min(block_count, ((static_cast<size_t>(bucket) + 1U) * block_count) / static_cast<size_t>(bucket_count)));
                for (size_t j = start_idx; j < end_idx; ++j)
                {
                    if (block_peaks[j] > peak)
                        peak = block_peaks[j];
                }
            }

            if (global_max > 1e-6f)
            {
                const float normalized = std::clamp(peak / global_max, 0.0f, 1.0f);
                out_peaks[bucket] = normalized > 0.0f ? std::pow(normalized, 0.75f) : 0.0f;
            }
            else
            {
                out_peaks[bucket] = 0.0f;
            }
        }

        *out_count = bucket_count;
        return LPB_RESULT_OK;
    }
    catch (const std::exception& ex)
    {
        if (out_count != nullptr) *out_count = 0U;
        char msg[256]{};
        std::snprintf(msg, sizeof(msg),
            "Audio waveform extraction caught exception and returned empty waveform: %s", ex.what());
        log_message(context, LPB_LOG_WARNING, msg);
        return LPB_RESULT_OK;
    }
    catch (...)
    {
        if (out_count != nullptr) *out_count = 0U;
        log_message(context, LPB_LOG_WARNING,
            "Audio waveform extraction caught an unknown exception and returned empty waveform.");
        return LPB_RESULT_OK;
    }
}

namespace {

struct img_mat2x2
{
    int xx;
    int xy;
    int yx;
    int yy;
};

img_mat2x2 mul_img_mat(const img_mat2x2& a, const img_mat2x2& b) noexcept
{
    return {
        a.xx * b.xx + a.xy * b.yx,
        a.xx * b.xy + a.xy * b.yy,
        a.yx * b.xx + a.yy * b.yx,
        a.yx * b.xy + a.yy * b.yy
    };
}

img_mat2x2 rot_cw_mat(int rot_cw) noexcept
{
    switch (((rot_cw % 360) + 360) % 360)
    {
    case 90: return {0, -1, 1, 0};
    case 180: return {-1, 0, 0, -1};
    case 270: return {0, 1, -1, 0};
    default: return {1, 0, 0, 1};
    }
}

void decompose_exif_orientation(uint32_t orientation, int& rot_cw, bool& flip_h) noexcept
{
    switch (orientation)
    {
    case 2: rot_cw = 0; flip_h = true; break;
    case 3: rot_cw = 180; flip_h = false; break;
    case 4: rot_cw = 180; flip_h = true; break;
    case 5: rot_cw = 90; flip_h = true; break;
    case 6: rot_cw = 90; flip_h = false; break;
    case 7: rot_cw = 270; flip_h = true; break;
    case 8: rot_cw = 270; flip_h = false; break;
    default: rot_cw = 0; flip_h = false; break;
    }
}

void compose_d4_transform(
    int first_rot_cw,
    bool first_flip_h,
    int second_rot_cw,
    bool second_flip_h,
    int& out_rot_cw,
    bool& out_flip_h) noexcept
{
    img_mat2x2 m1 = rot_cw_mat(first_rot_cw);
    if (first_flip_h) m1 = mul_img_mat({-1, 0, 0, 1}, m1);

    img_mat2x2 m2 = rot_cw_mat(second_rot_cw);
    if (second_flip_h) m2 = mul_img_mat({-1, 0, 0, 1}, m2);

    const img_mat2x2 total = mul_img_mat(m2, m1);
    constexpr int rots[4] = {0, 90, 180, 270};
    for (int r : rots)
    {
        const img_mat2x2 rm = rot_cw_mat(r);
        if (rm.xx == total.xx && rm.xy == total.xy && rm.yx == total.yx && rm.yy == total.yy)
        {
            out_rot_cw = r;
            out_flip_h = false;
            return;
        }
        const img_mat2x2 fm = mul_img_mat({-1, 0, 0, 1}, rm);
        if (fm.xx == total.xx && fm.xy == total.xy && fm.yx == total.yx && fm.yy == total.yy)
        {
            out_rot_cw = r;
            out_flip_h = true;
            return;
        }
    }
    out_rot_cw = 0;
    out_flip_h = false;
}

int32_t d4_to_lpb_jpeg_transform(int rot_cw, bool flip_h) noexcept
{
    if (!flip_h)
    {
        switch (rot_cw)
        {
        case 90: return LPB_JPEG_TRANSFORM_ROTATE_90;
        case 180: return LPB_JPEG_TRANSFORM_ROTATE_180;
        case 270: return LPB_JPEG_TRANSFORM_ROTATE_270;
        default: return -1;
        }
    }
    // FlipH o RotCW(rot_cw):
    // rot_cw=0 -> HFLIP; 180 -> VFLIP; 90 -> TRANSPOSE; 270 -> TRANSVERSE
    switch (rot_cw)
    {
    case 0: return LPB_JPEG_TRANSFORM_FLIP_HORIZONTAL;
    case 90: return LPB_JPEG_TRANSFORM_TRANSPOSE;
    case 180: return LPB_JPEG_TRANSFORM_FLIP_VERTICAL;
    case 270: return LPB_JPEG_TRANSFORM_TRANSVERSE;
    default: return -1;
    }
}

bool transform_interleaved_pixels(
    std::span<const uint8_t> src,
    uint32_t src_w,
    uint32_t src_h,
    uint64_t src_stride,
    uint32_t pixel_bytes,
    int rot_cw,
    bool flip_h,
    std::vector<uint8_t>& dst,
    uint32_t& dst_w,
    uint32_t& dst_h)
{
    if (src_w == 0U || src_h == 0U || pixel_bytes == 0U ||
        src_stride < static_cast<uint64_t>(src_w) * pixel_bytes)
    {
        return false;
    }
    const bool swap = (rot_cw == 90 || rot_cw == 270);
    dst_w = swap ? src_h : src_w;
    dst_h = swap ? src_w : src_h;
    const size_t row_bytes = static_cast<size_t>(dst_w) * pixel_bytes;
    dst.resize(row_bytes * static_cast<size_t>(dst_h));

    for (uint32_t y = 0U; y < src_h; ++y)
    {
        const uint8_t* src_row = src.data() + static_cast<size_t>(y) * static_cast<size_t>(src_stride);
        for (uint32_t x = 0U; x < src_w; ++x)
        {
            uint32_t dx = x;
            uint32_t dy = y;
            if (rot_cw == 90) { dx = src_h - 1U - y; dy = x; }
            else if (rot_cw == 180) { dx = src_w - 1U - x; dy = src_h - 1U - y; }
            else if (rot_cw == 270) { dx = y; dy = src_w - 1U - x; }
            if (flip_h) dx = dst_w - 1U - dx;

            std::memcpy(
                dst.data() + static_cast<size_t>(dy) * row_bytes + static_cast<size_t>(dx) * pixel_bytes,
                src_row + static_cast<size_t>(x) * pixel_bytes,
                pixel_bytes);
        }
    }
    return true;
}

uint16_t read_u16_end(std::span<const uint8_t> s, size_t at, bool be) noexcept
{
    return be
        ? static_cast<uint16_t>((static_cast<uint16_t>(s[at]) << 8U) | s[at + 1U])
        : static_cast<uint16_t>(s[at] | (static_cast<uint16_t>(s[at + 1U]) << 8U));
}

uint32_t read_u32_end(std::span<const uint8_t> s, size_t at, bool be) noexcept
{
    return be
        ? ((static_cast<uint32_t>(s[at]) << 24U) | (static_cast<uint32_t>(s[at + 1U]) << 16U) |
           (static_cast<uint32_t>(s[at + 2U]) << 8U) | static_cast<uint32_t>(s[at + 3U]))
        : (static_cast<uint32_t>(s[at]) | (static_cast<uint32_t>(s[at + 1U]) << 8U) |
           (static_cast<uint32_t>(s[at + 2U]) << 16U) | (static_cast<uint32_t>(s[at + 3U]) << 24U));
}

void write_u16_end(std::span<uint8_t> s, size_t at, bool be, uint16_t v) noexcept
{
    if (be)
    {
        s[at] = static_cast<uint8_t>(v >> 8U);
        s[at + 1U] = static_cast<uint8_t>(v & 0xFFU);
    }
    else
    {
        s[at] = static_cast<uint8_t>(v & 0xFFU);
        s[at + 1U] = static_cast<uint8_t>(v >> 8U);
    }
}

void write_u32_end(std::span<uint8_t> s, size_t at, bool be, uint32_t v) noexcept
{
    if (be)
    {
        s[at] = static_cast<uint8_t>((v >> 24U) & 0xFFU);
        s[at + 1U] = static_cast<uint8_t>((v >> 16U) & 0xFFU);
        s[at + 2U] = static_cast<uint8_t>((v >> 8U) & 0xFFU);
        s[at + 3U] = static_cast<uint8_t>(v & 0xFFU);
    }
    else
    {
        s[at] = static_cast<uint8_t>(v & 0xFFU);
        s[at + 1U] = static_cast<uint8_t>((v >> 8U) & 0xFFU);
        s[at + 2U] = static_cast<uint8_t>((v >> 16U) & 0xFFU);
        s[at + 3U] = static_cast<uint8_t>((v >> 24U) & 0xFFU);
    }
}

size_t tiff_type_unit_bytes(uint16_t type) noexcept
{
    switch (type)
    {
    case 1: case 2: case 6: case 7: return 1U;
    case 3: case 8: return 2U;
    case 4: case 9: case 11: return 4U;
    case 5: case 10: case 12: return 8U;
    default: return 0U;
    }
}

void zero_tiff_external_value(std::span<uint8_t> tiff, uint16_t type, uint32_t count, uint32_t val_offset) noexcept
{
    const size_t unit = tiff_type_unit_bytes(type);
    if (unit == 0U || count == 0U) return;
    if (count > tiff.size() / unit) return;
    const size_t total = static_cast<size_t>(count) * unit;
    if (total <= 4U) return;
    if (val_offset < 8U || val_offset > tiff.size() || total > tiff.size() - val_offset) return;
    std::fill_n(tiff.data() + val_offset, total, uint8_t{0});
}

void erase_gps_ifd(std::span<uint8_t> tiff, uint32_t gps_offset, bool be) noexcept
{
    if (gps_offset < 8U || gps_offset + 6U > tiff.size()) return;
    const uint16_t count = read_u16_end(tiff, gps_offset, be);
    const size_t table_bytes = 2U + static_cast<size_t>(count) * 12U + 4U;
    if (gps_offset + table_bytes > tiff.size()) return;

    for (uint16_t i = 0U; i < count; ++i)
    {
        const size_t at = gps_offset + 2U + static_cast<size_t>(i) * 12U;
        const uint16_t type = read_u16_end(tiff, at + 2U, be);
        const uint32_t elems = read_u32_end(tiff, at + 4U, be);
        const uint32_t val_off = read_u32_end(tiff, at + 8U, be);
        zero_tiff_external_value(tiff, type, elems, val_off);
    }
    std::fill_n(tiff.data() + gps_offset, table_bytes, uint8_t{0});
}

void remove_ifd_tags_in_place(
    std::span<uint8_t> tiff,
    uint32_t ifd_offset,
    bool be,
    const uint16_t* tags_to_remove,
    size_t remove_count,
    bool strip_gps_pointer) noexcept
{
    if (ifd_offset < 8U || ifd_offset + 6U > tiff.size()) return;
    const uint16_t count = read_u16_end(tiff, ifd_offset, be);
    const size_t entries_start = static_cast<size_t>(ifd_offset) + 2U;
    const size_t next_ifd_pos = entries_start + static_cast<size_t>(count) * 12U;
    if (next_ifd_pos + 4U > tiff.size()) return;

    const uint32_t next_ifd_val = read_u32_end(tiff, next_ifd_pos, be);
    std::vector<std::array<uint8_t, 12>> kept;
    kept.reserve(count);

    for (uint16_t i = 0U; i < count; ++i)
    {
        const size_t at = entries_start + static_cast<size_t>(i) * 12U;
        const uint16_t tag = read_u16_end(tiff, at, be);
        const uint16_t type = read_u16_end(tiff, at + 2U, be);
        const uint32_t elems = read_u32_end(tiff, at + 4U, be);
        const uint32_t val_off = read_u32_end(tiff, at + 8U, be);

        if (strip_gps_pointer && tag == 0x8825U)
        {
            if (elems == 1U)
                erase_gps_ifd(tiff, val_off, be);
            continue;
        }

        bool match = false;
        for (size_t k = 0U; k < remove_count; ++k)
        {
            if (tags_to_remove[k] == tag)
            {
                match = true;
                break;
            }
        }
        if (match)
        {
            zero_tiff_external_value(tiff, type, elems, val_off);
            continue;
        }

        std::array<uint8_t, 12> raw{};
        std::memcpy(raw.data(), tiff.data() + at, 12U);
        kept.push_back(raw);
    }

    if (kept.size() == count) return;

    const uint16_t new_count = static_cast<uint16_t>(kept.size());
    write_u16_end(tiff, ifd_offset, be, new_count);
    for (size_t i = 0U; i < kept.size(); ++i)
    {
        std::memcpy(tiff.data() + entries_start + i * 12U, kept[i].data(), 12U);
    }
    const size_t new_next_pos = entries_start + kept.size() * 12U;
    write_u32_end(tiff, new_next_pos, be, next_ifd_val);
    const size_t cleared_start = new_next_pos + 4U;
    const size_t cleared_end = next_ifd_pos + 4U;
    if (cleared_end > cleared_start)
    {
        std::fill(tiff.begin() + static_cast<ptrdiff_t>(cleared_start),
            tiff.begin() + static_cast<ptrdiff_t>(cleared_end), uint8_t{0});
    }
}

bool patch_existing_ascii_datetime_tag(
    std::span<uint8_t> tiff,
    uint32_t ifd_offset,
    bool be,
    uint16_t target_tag,
    std::string_view dt_str) noexcept
{
    if (dt_str.size() != 19U || ifd_offset < 8U || ifd_offset + 6U > tiff.size()) return false;
    const uint16_t count = read_u16_end(tiff, ifd_offset, be);
    const size_t entries_start = static_cast<size_t>(ifd_offset) + 2U;
    if (entries_start + static_cast<size_t>(count) * 12U + 4U > tiff.size()) return false;

    for (uint16_t i = 0U; i < count; ++i)
    {
        const size_t at = entries_start + static_cast<size_t>(i) * 12U;
        const uint16_t tag = read_u16_end(tiff, at, be);
        if (tag != target_tag) continue;
        const uint16_t type = read_u16_end(tiff, at + 2U, be);
        const uint32_t elems = read_u32_end(tiff, at + 4U, be);
        const uint32_t val_off = read_u32_end(tiff, at + 8U, be);
        if (type != 2U || elems < 20U || val_off < 8U || val_off > tiff.size() || elems > tiff.size() - val_off)
            continue;
        std::memcpy(tiff.data() + val_off, dt_str.data(), 19U);
        std::fill(tiff.begin() + static_cast<ptrdiff_t>(val_off + 19U),
            tiff.begin() + static_cast<ptrdiff_t>(val_off + elems), uint8_t{0});
        return true;
    }
    return false;
}

bool append_datetime_tag_to_ifd_out_of_place(
    std::vector<uint8_t>& tiff,
    uint32_t& ifd_offset,
    bool be,
    uint16_t tag,
    std::string_view dt_str,
    uint32_t& out_new_ifd_offset)
{
    if (dt_str.size() != 19U || ifd_offset < 8U || ifd_offset + 6U > tiff.size()) return false;
    const std::span<const uint8_t> cur(tiff.data(), tiff.size());
    const uint16_t count = read_u16_end(cur, ifd_offset, be);
    const size_t entries_start = static_cast<size_t>(ifd_offset) + 2U;
    if (entries_start + static_cast<size_t>(count) * 12U + 4U > tiff.size()) return false;

    const uint32_t next_ifd = read_u32_end(cur, entries_start + static_cast<size_t>(count) * 12U, be);

    const uint32_t str_offset = static_cast<uint32_t>(tiff.size());
    tiff.insert(tiff.end(), dt_str.begin(), dt_str.end());
    tiff.push_back(0U);

    struct raw_entry { uint16_t tag; std::array<uint8_t, 12> bytes; };
    std::vector<raw_entry> entries;
    entries.reserve(static_cast<size_t>(count) + 1U);
    for (uint16_t i = 0U; i < count; ++i)
    {
        raw_entry e{};
        e.tag = read_u16_end(std::span<const uint8_t>(tiff.data(), tiff.size()), entries_start + static_cast<size_t>(i) * 12U, be);
        std::memcpy(e.bytes.data(), tiff.data() + entries_start + static_cast<size_t>(i) * 12U, 12U);
        entries.push_back(e);
    }

    raw_entry dt_entry{};
    dt_entry.tag = tag;
    std::span<uint8_t> dt_span(dt_entry.bytes.data(), dt_entry.bytes.size());
    write_u16_end(dt_span, 0U, be, tag);
    write_u16_end(dt_span, 2U, be, 2U); // ASCII
    write_u32_end(dt_span, 4U, be, 20U);
    write_u32_end(dt_span, 8U, be, str_offset);
    entries.push_back(dt_entry);
    std::sort(entries.begin(), entries.end(), [](const raw_entry& a, const raw_entry& b) { return a.tag < b.tag; });

    out_new_ifd_offset = static_cast<uint32_t>(tiff.size());
    const uint16_t new_count = static_cast<uint16_t>(entries.size());
    tiff.resize(tiff.size() + 2U + static_cast<size_t>(new_count) * 12U + 4U);
    std::span<uint8_t> dst_span(tiff.data(), tiff.size());
    write_u16_end(dst_span, out_new_ifd_offset, be, new_count);
    for (size_t i = 0U; i < entries.size(); ++i)
    {
        std::memcpy(tiff.data() + out_new_ifd_offset + 2U + i * 12U, entries[i].bytes.data(), 12U);
    }
    write_u32_end(dst_span, out_new_ifd_offset + 2U + static_cast<size_t>(new_count) * 12U, be, next_ifd);
    ifd_offset = out_new_ifd_offset;
    return true;
}

std::vector<uint8_t> build_minimal_exif_payload_with_datetime(std::string_view dt_str)
{
    // Build Little-Endian Exif\0\0 + TIFF with IFD0 (DateTime + ExifIFDPointer) + ExifIFD (DateTimeOriginal + DateTimeDigitized)
    std::vector<uint8_t> out(6U + 8U, 0U);
    std::memcpy(out.data(), "Exif\0\0", 6U);
    // TIFF header at offset 6:
    out[6] = 'I'; out[7] = 'I'; out[8] = 42; out[9] = 0;
    const uint32_t ifd0_off = 8U;
    out[10] = static_cast<uint8_t>(ifd0_off);

    // IFD0: 2 entries (0x0132, 0x8769) => 2 + 24 + 4 = 30 bytes at tiff[8..38)
    // ExifIFD: 2 entries (0x9003, 0x9004) => 2 + 24 + 4 = 30 bytes at tiff[38..68)
    // DateTime ASCII (20 bytes) at tiff[68..88)
    constexpr uint32_t exif_ifd_off = 38U;
    constexpr uint32_t dt_off = 68U;
    std::vector<uint8_t> tiff(88U, 0U);
    std::memcpy(tiff.data(), out.data() + 6U, 8U);
    std::span<uint8_t> ts(tiff.data(), tiff.size());

    write_u16_end(ts, ifd0_off, false, 2U);
    write_u16_end(ts, ifd0_off + 2U, false, 0x0132U);
    write_u16_end(ts, ifd0_off + 4U, false, 2U);
    write_u32_end(ts, ifd0_off + 6U, false, 20U);
    write_u32_end(ts, ifd0_off + 10U, false, dt_off);

    write_u16_end(ts, ifd0_off + 14U, false, 0x8769U);
    write_u16_end(ts, ifd0_off + 16U, false, 4U);
    write_u32_end(ts, ifd0_off + 18U, false, 1U);
    write_u32_end(ts, ifd0_off + 22U, false, exif_ifd_off);

    write_u16_end(ts, exif_ifd_off, false, 2U);
    write_u16_end(ts, exif_ifd_off + 2U, false, 0x9003U);
    write_u16_end(ts, exif_ifd_off + 4U, false, 2U);
    write_u32_end(ts, exif_ifd_off + 6U, false, 20U);
    write_u32_end(ts, exif_ifd_off + 10U, false, dt_off);

    write_u16_end(ts, exif_ifd_off + 14U, false, 0x9004U);
    write_u16_end(ts, exif_ifd_off + 16U, false, 2U);
    write_u32_end(ts, exif_ifd_off + 18U, false, 20U);
    write_u32_end(ts, exif_ifd_off + 22U, false, dt_off);

    std::memcpy(tiff.data() + dt_off, dt_str.data(), std::min<size_t>(19U, dt_str.size()));

    out.resize(6U + tiff.size());
    std::memcpy(out.data() + 6U, tiff.data(), tiff.size());
    return out;
}

bool apply_exif_edits_to_payload(
    std::vector<uint8_t>& exif_payload,
    bool has_exif_prefix,
    bool strip_gps,
    bool strip_camera_model,
    std::string_view dt_str,
    bool& out_length_changed)
{
    out_length_changed = false;
    const bool has_dt = dt_str.size() == 19U;
    if (!strip_gps && !strip_camera_model && !has_dt)
        return true;

    const size_t prefix_len = has_exif_prefix ? 6U : 0U;
    if (exif_payload.size() <= prefix_len + 8U)
    {
        if (!has_dt) return true;
        exif_payload = build_minimal_exif_payload_with_datetime(dt_str);
        if (!has_exif_prefix && exif_payload.size() > 6U)
            exif_payload.erase(exif_payload.begin(), exif_payload.begin() + 6);
        out_length_changed = true;
        return true;
    }

    std::vector<uint8_t> tiff(
        exif_payload.begin() + static_cast<ptrdiff_t>(prefix_len),
        exif_payload.end());
    if (tiff.size() < 8U) return false;

    bool be = false;
    if (tiff[0] == 'I' && tiff[1] == 'I' && tiff[2] == 42 && tiff[3] == 0) be = false;
    else if (tiff[0] == 'M' && tiff[1] == 'M' && tiff[2] == 0 && tiff[3] == 42) be = true;
    else return false;

    uint32_t ifd0_off = read_u32_end(tiff, 4U, be);
    if (ifd0_off < 8U || ifd0_off + 6U > tiff.size()) return false;

    // Locate ExifIFD pointer (0x8769)
    uint32_t exif_ifd_off = 0U;
    size_t exif_ptr_entry_at = 0U;
    const auto refresh_exif_ptr = [&]() noexcept {
        exif_ifd_off = 0U;
        exif_ptr_entry_at = 0U;
        if (ifd0_off < 8U || ifd0_off + 6U > tiff.size()) return;
        const uint16_t count = read_u16_end(tiff, ifd0_off, be);
        const size_t entries_start = static_cast<size_t>(ifd0_off) + 2U;
        if (entries_start + static_cast<size_t>(count) * 12U + 4U <= tiff.size())
        {
            for (uint16_t i = 0U; i < count; ++i)
            {
                const size_t at = entries_start + static_cast<size_t>(i) * 12U;
                const uint16_t tag = read_u16_end(tiff, at, be);
                if (tag == 0x8769U && read_u32_end(tiff, at + 4U, be) == 1U)
                {
                    exif_ifd_off = read_u32_end(tiff, at + 8U, be);
                    exif_ptr_entry_at = at;
                    break;
                }
            }
        }
    };
    refresh_exif_ptr();

    if (strip_gps || strip_camera_model)
    {
        constexpr uint16_t kIfd0CameraTags[] = {0x010FU, 0x0110U, 0x0131U, 0x013CU};
        remove_ifd_tags_in_place(
            std::span<uint8_t>(tiff.data(), tiff.size()),
            ifd0_off,
            be,
            strip_camera_model ? kIfd0CameraTags : nullptr,
            strip_camera_model ? std::size(kIfd0CameraTags) : 0U,
            strip_gps);
        // Removing tags earlier than 0x8769 shifts IFD0 entries in-place; refresh before writing ExifIFD pointer.
        refresh_exif_ptr();

        if (strip_camera_model && exif_ifd_off >= 8U && exif_ifd_off + 6U <= tiff.size())
        {
            constexpr uint16_t kExifCameraTags[] = {0xA433U, 0xA434U};
            remove_ifd_tags_in_place(
                std::span<uint8_t>(tiff.data(), tiff.size()),
                exif_ifd_off,
                be,
                kExifCameraTags,
                std::size(kExifCameraTags),
                false);
        }
    }

    const size_t orig_tiff_size = tiff.size();
    if (has_dt)
    {
        bool patched_dt = patch_existing_ascii_datetime_tag(
            std::span<uint8_t>(tiff.data(), tiff.size()), ifd0_off, be, 0x0132U, dt_str);
        bool patched_orig = false;
        bool patched_dig = false;
        if (exif_ifd_off >= 8U && exif_ifd_off + 6U <= tiff.size())
        {
            patched_orig = patch_existing_ascii_datetime_tag(
                std::span<uint8_t>(tiff.data(), tiff.size()), exif_ifd_off, be, 0x9003U, dt_str);
            patched_dig = patch_existing_ascii_datetime_tag(
                std::span<uint8_t>(tiff.data(), tiff.size()), exif_ifd_off, be, 0x9004U, dt_str);
        }

        if (!patched_dt)
        {
            uint32_t new_ifd0 = 0U;
            if (append_datetime_tag_to_ifd_out_of_place(tiff, ifd0_off, be, 0x0132U, dt_str, new_ifd0))
            {
                write_u32_end(std::span<uint8_t>(tiff.data(), tiff.size()), 4U, be, new_ifd0);
                refresh_exif_ptr();
            }
        }
        if (exif_ifd_off >= 8U && exif_ifd_off + 6U <= tiff.size() && (!patched_orig || !patched_dig))
        {
            if (!patched_orig)
            {
                uint32_t new_exif = 0U;
                if (append_datetime_tag_to_ifd_out_of_place(tiff, exif_ifd_off, be, 0x9003U, dt_str, new_exif) &&
                    exif_ptr_entry_at > 0U && exif_ptr_entry_at + 12U <= tiff.size())
                {
                    write_u32_end(std::span<uint8_t>(tiff.data(), tiff.size()), exif_ptr_entry_at + 8U, be, new_exif);
                }
            }
            if (!patched_dig)
            {
                uint32_t new_exif = 0U;
                if (append_datetime_tag_to_ifd_out_of_place(tiff, exif_ifd_off, be, 0x9004U, dt_str, new_exif) &&
                    exif_ptr_entry_at > 0U && exif_ptr_entry_at + 12U <= tiff.size())
                {
                    write_u32_end(std::span<uint8_t>(tiff.data(), tiff.size()), exif_ptr_entry_at + 8U, be, new_exif);
                }
            }
        }
    }

    out_length_changed = (tiff.size() != orig_tiff_size);
    exif_payload.resize(prefix_len + tiff.size());
    std::memcpy(exif_payload.data() + prefix_len, tiff.data(), tiff.size());
    return true;
}

bool replace_or_insert_jpeg_exif(
    std::vector<uint8_t>& jpeg_bytes,
    std::span<const uint8_t> new_exif_payload)
{
    if (jpeg_bytes.size() < 4U || jpeg_bytes[0] != 0xFFU || jpeg_bytes[1] != 0xD8U ||
        new_exif_payload.size() > 65533U)
    {
        return false;
    }

    size_t pos = 2U;
    while (pos + 2U <= jpeg_bytes.size())
    {
        if (jpeg_bytes[pos] != 0xFFU) break;
        while (pos < jpeg_bytes.size() && jpeg_bytes[pos] == 0xFFU) ++pos;
        if (pos >= jpeg_bytes.size()) break;
        const uint8_t marker = jpeg_bytes[pos++];
        if (marker == 0xDAU || marker == 0xD9U) break;
        if (marker == 0x00U || (marker >= 0xD0U && marker <= 0xD7U)) continue;
        if (pos + 2U > jpeg_bytes.size()) break;

        const uint16_t seg_len = static_cast<uint16_t>((static_cast<uint16_t>(jpeg_bytes[pos]) << 8U) | jpeg_bytes[pos + 1U]);
        if (seg_len < 2U || pos + seg_len > jpeg_bytes.size()) break;

        if (marker == 0xE1U && seg_len >= 8U &&
            std::memcmp(jpeg_bytes.data() + pos + 2U, "Exif\0\0", 6U) == 0)
        {
            const size_t old_payload_len = seg_len - 2U;
            if (old_payload_len == new_exif_payload.size())
            {
                std::memcpy(jpeg_bytes.data() + pos + 2U, new_exif_payload.data(), new_exif_payload.size());
                return true;
            }
            const uint16_t new_seg_len = static_cast<uint16_t>(new_exif_payload.size() + 2U);
            jpeg_bytes[pos] = static_cast<uint8_t>(new_seg_len >> 8U);
            jpeg_bytes[pos + 1U] = static_cast<uint8_t>(new_seg_len & 0xFFU);
            const size_t payload_start = pos + 2U;
            jpeg_bytes.erase(
                jpeg_bytes.begin() + static_cast<ptrdiff_t>(payload_start),
                jpeg_bytes.begin() + static_cast<ptrdiff_t>(payload_start + old_payload_len));
            jpeg_bytes.insert(
                jpeg_bytes.begin() + static_cast<ptrdiff_t>(payload_start),
                new_exif_payload.begin(),
                new_exif_payload.end());
            return true;
        }
        pos += seg_len;
    }

    // No APP1 Exif segment found -> insert right after SOI (offset 2).
    const uint16_t seg_len = static_cast<uint16_t>(new_exif_payload.size() + 2U);
    std::vector<uint8_t> segment;
    segment.reserve(2U + 2U + new_exif_payload.size());
    segment.push_back(0xFFU);
    segment.push_back(0xE1U);
    segment.push_back(static_cast<uint8_t>(seg_len >> 8U));
    segment.push_back(static_cast<uint8_t>(seg_len & 0xFFU));
    segment.insert(segment.end(), new_exif_payload.begin(), new_exif_payload.end());
    jpeg_bytes.insert(jpeg_bytes.begin() + 2, segment.begin(), segment.end());
    return true;
}

bool replace_jpeg_exif_and_update_mpf(
    std::vector<uint8_t>& jpeg_bytes,
    std::span<const uint8_t> new_exif_payload,
    const char*& out_error)
{
    out_error = nullptr;
    jpeg_gainmap_mpf::jpeg_info before{};
    if (!jpeg_gainmap_mpf::parse_jpeg(jpeg_bytes, before) || before.mpf_status == jpeg_gainmap_mpf::status::malformed)
    {
        out_error = "Edited JPEG has an invalid primary image or MPF index.";
        return false;
    }
    const size_t source_size = jpeg_bytes.size();
    if (!replace_or_insert_jpeg_exif(jpeg_bytes, new_exif_payload))
    {
        out_error = "Edited EXIF exceeds the JPEG metadata capacity.";
        return false;
    }
    if (before.mpf_status == jpeg_gainmap_mpf::status::present)
    {
        jpeg_gainmap_mpf::jpeg_info after{};
        if (!jpeg_gainmap_mpf::parse_jpeg(jpeg_bytes, after) ||
            after.mpf.image_count != before.mpf.image_count ||
            after.eoi_end > UINT32_MAX)
        {
            out_error = "Failed to recalculate JPEG MPF offsets after EXIF update.";
            return false;
        }
        jpeg_gainmap_mpf::write_u32(jpeg_bytes, after.mpf.entries[0].size_field_offset,
            static_cast<uint32_t>(after.eoi_end), after.mpf.little_endian);
        for (size_t i = 1; i < before.mpf.image_count; ++i)
        {
            const auto& old = before.mpf.entries[i];
            if (old.absolute_offset < before.eoi_end || old.absolute_offset > source_size ||
                old.size > source_size - old.absolute_offset)
            {
                out_error = "JPEG MPF secondary image offset is out of bounds.";
                return false;
            }
            const uint64_t offset = after.eoi_end + (old.absolute_offset - before.eoi_end);
            if (offset < after.mpf.tiff_header_offset || offset - after.mpf.tiff_header_offset > UINT32_MAX ||
                offset > jpeg_bytes.size() || old.size > jpeg_bytes.size() - offset)
            {
                out_error = "Recalculated JPEG MPF secondary image offset is out of bounds.";
                return false;
            }
            jpeg_gainmap_mpf::write_u32(jpeg_bytes, after.mpf.entries[i].offset_field_offset,
                static_cast<uint32_t>(offset - after.mpf.tiff_header_offset), after.mpf.little_endian);
        }
    }
    return true;
}

bool decode_image_to_upright_rgb24(
    lpb_context* context,
    const char* image_path_utf8,
    std::vector<uint8_t>& out_rgb,
    uint32_t& out_w,
    uint32_t& out_h) noexcept
{
    out_rgb.clear();
    out_w = 0U;
    out_h = 0U;
    if (!image_path_utf8 || image_path_utf8[0] == '\0')
        return false;

    try
    {
        windows_readonly_source reader;
        const fs::path src_path = utf8_to_path(image_path_utf8);
        if (!reader.open(src_path) || reader.size() < 4U)
            return false;

        std::vector<uint8_t> bytes;
        if (!reader.read_all_bounded(4U, kMaxImageReadBytes, bytes))
            return false;

        // 1. JPEG via libjpeg-turbo + EXIF D4 orientation normalization
        if (bytes.size() >= 4U && bytes[0] == 0xFFU && bytes[1] == 0xD8U)
        {
            jpeg_rgb_image decoded{};
            if (decode_jpeg_rgb_bytes(context, bytes, decoded) != LPB_RESULT_OK ||
                decoded.width == 0U || decoded.height == 0U)
            {
                return false;
            }
            uint32_t src_ori = 1U;
            std::vector<uint8_t> src_exif;
            if (extract_jpeg_exif_payload(bytes, src_exif))
            {
                exif_observation obs{};
                jpeg_observation_failure fail{};
                if (!observe_exif(src_exif, src_ori, obs, fail, true, true))
                    src_ori = 1U;
            }
            int rot = 0;
            bool flip = false;
            decompose_exif_orientation(src_ori, rot, flip);
            if (rot != 0 || flip)
            {
                return transform_interleaved_pixels(
                    decoded.pixels, decoded.width, decoded.height,
                    static_cast<uint64_t>(decoded.width) * 3U, 3U,
                    rot, flip, out_rgb, out_w, out_h);
            }
            out_w = decoded.width;
            out_h = decoded.height;
            out_rgb = std::move(decoded.pixels);
            return true;
        }

        // 2. HEIC via libheif
        if (bytes.size() >= 12U && bytes[4] == 'f' && bytes[5] == 't' && bytes[6] == 'y' && bytes[7] == 'p')
        {
            pixel_surface surface{};
            if (decode_heic_primary_file(context, image_path_utf8, surface, nullptr, false) == LPB_RESULT_OK &&
                surface.width > 0U && surface.height > 0U &&
                (surface.channels == 3U || surface.channels == 4U))
            {
                const uint32_t ch = surface.channels;
                const bool is_16bit_storage = surface.storage_bit_depth > 8U;
                const uint32_t max_val = (1U << std::clamp(surface.signal_bit_depth, 8U, 16U)) - 1U;
                out_w = surface.width;
                out_h = surface.height;
                out_rgb.resize(static_cast<size_t>(out_w) * static_cast<size_t>(out_h) * 3U);

                for (uint32_t y = 0U; y < out_h; ++y)
                {
                    const uint8_t* row = surface.pixels.data() + static_cast<size_t>(y) * static_cast<size_t>(surface.stride);
                    uint8_t* dst = out_rgb.data() + static_cast<size_t>(y) * static_cast<size_t>(out_w) * 3U;
                    for (uint32_t x = 0U; x < out_w; ++x)
                    {
                        for (uint32_t c = 0U; c < 3U; ++c)
                        {
                            if (is_16bit_storage)
                            {
                                uint16_t raw = 0U;
                                std::memcpy(&raw, row + (static_cast<size_t>(x) * ch + c) * 2U, 2U);
                                dst[x * 3U + c] = static_cast<uint8_t>(std::min<uint32_t>(255U, (static_cast<uint32_t>(raw) * 255U) / std::max(1U, max_val)));
                            }
                            else
                            {
                                dst[x * 3U + c] = row[static_cast<size_t>(x) * ch + c];
                            }
                        }
                    }
                }
                return true;
            }
        }

        // 3. PNG / BMP / WebP / TIFF fallback via Windows WIC
        const HRESULT co_hr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
        const bool need_uninit = (co_hr == S_OK || co_hr == S_FALSE);
        if (FAILED(co_hr) && co_hr != RPC_E_CHANGED_MODE)
            return false;

        bool ok = false;
        {
            IWICImagingFactory* factory = nullptr;
            IWICBitmapDecoder* decoder = nullptr;
            IWICBitmapFrameDecode* frame = nullptr;
            IWICFormatConverter* converter = nullptr;
            if (SUCCEEDED(CoCreateInstance(CLSID_WICImagingFactory, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&factory))) &&
                SUCCEEDED(factory->CreateDecoderFromFilename(src_path.c_str(), nullptr, GENERIC_READ, WICDecodeMetadataCacheOnLoad, &decoder)) &&
                SUCCEEDED(decoder->GetFrame(0, &frame)) &&
                SUCCEEDED(factory->CreateFormatConverter(&converter)) &&
                SUCCEEDED(converter->Initialize(frame, GUID_WICPixelFormat24bppRGB, WICBitmapDitherTypeNone, nullptr, 0.0, WICBitmapPaletteTypeCustom)))
            {
                UINT w = 0, h = 0;
                if (SUCCEEDED(converter->GetSize(&w, &h)) && w > 0U && h > 0U)
                {
                    constexpr uint64_t kMaxWicPixels = 100ULL * 1000ULL * 1000ULL;
                    const uint64_t pixel_count = static_cast<uint64_t>(w) * static_cast<uint64_t>(h);
                    const uint64_t stride64 = static_cast<uint64_t>(w) * 3ULL;
                    if (pixel_count <= kMaxWicPixels &&
                        stride64 <= static_cast<uint64_t>((std::numeric_limits<UINT>::max)()))
                    {
                        const uint64_t total_bytes = stride64 * static_cast<uint64_t>(h);
                        if (total_bytes <= static_cast<uint64_t>((std::numeric_limits<UINT>::max)()) &&
                            total_bytes <= static_cast<uint64_t>((std::numeric_limits<size_t>::max)()))
                        {
                            out_w = static_cast<uint32_t>(w);
                            out_h = static_cast<uint32_t>(h);
                            const UINT stride = static_cast<UINT>(stride64);
                            out_rgb.resize(static_cast<size_t>(total_bytes));
                            if (SUCCEEDED(converter->CopyPixels(nullptr, stride, static_cast<UINT>(total_bytes), out_rgb.data())))
                                ok = true;
                        }
                    }
                }
            }
            if (converter) converter->Release();
            if (frame) frame->Release();
            if (decoder) decoder->Release();
            if (factory) factory->Release();
        }

        if (need_uninit)
            CoUninitialize();
        return ok;
    }
    catch (...)
    {
        return false;
    }
}

lpb_result edit_video_common(
    lpb_context* context,
    const char* input_video_path,
    const char* output_video_path,
    const lpb_edit_video_request_v1* request,
    const lpb_edit_video_frame_op_v1* ops,
    uint32_t op_count,
    lpb_edit_video_result_v1* out_result) noexcept
{
    if (!context || !input_video_path || !output_video_path || !request ||
        request->struct_size < sizeof(lpb_edit_video_request_v1) ||
        request->api_version != 1U ||
        paths_alias(input_video_path, output_video_path) ||
        (op_count > 0U && ops == nullptr))
    {
        if (context) set_error(context, "Invalid arguments for video edit.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    uint32_t fit_mode = 0U;
    if (request->struct_size >= sizeof(lpb_edit_video_request_v2))
    {
        const auto* req_v2 = reinterpret_cast<const lpb_edit_video_request_v2*>(request);
        if (req_v2->fit_mode > 1U || req_v2->reserved != 0U)
        {
            set_error(context, "Invalid fit_mode or reserved field in lpb_edit_video_request_v2.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        fit_mode = req_v2->fit_mode;
    }

    const lpb_result cancel = lpb_context_check_cancelled(context);
    if (cancel != LPB_RESULT_OK) return cancel;

    std::vector<std::vector<uint8_t>> owned_rgb_buffers;
    std::vector<lpb_video_sidecar_frame_op_v1> sidecar_ops;
    if (op_count > 0U)
    {
        sidecar_ops.reserve(op_count);
        for (uint32_t i = 0U; i < op_count; ++i)
        {
            const auto& op = ops[i];
            if (op.struct_size < sizeof(lpb_edit_video_frame_op_v1))
            {
                set_error(context, "Invalid frame op struct size.");
                return LPB_RESULT_INVALID_ARGUMENT;
            }
            lpb_video_sidecar_frame_op_v1 sop{};
            sop.struct_size = sizeof(sop);
            sop.kind = op.kind;
            sop.frame_index = op.frame_index;
            sop.duration_us = op.duration_us;
            if (op.kind == LPB_VIDEO_FRAME_OP_MUTE_AUDIO_RANGE ||
                op.kind == LPB_VIDEO_FRAME_OP_TIMELINE_VIDEO_SEGMENT ||
                op.kind == LPB_VIDEO_FRAME_OP_TIMELINE_EXTERNAL_VIDEO_CLIP)
            {
                sop.rgb_width = op.reserved;
            }
            else if (op.kind == LPB_VIDEO_FRAME_OP_TIMELINE_AUDIO_SEGMENT)
            {
                sop.rgb_width = op.reserved & 0xFFFFU;
                sop.rgb_height = (op.reserved >> 16U) & 0xFFU;
                sop.rgb_stride = (op.reserved >> 24U) & 0xFFU;
                if (op.image_path_utf8 != nullptr && op.image_path_utf8[0] != '\0')
                {
                    windows_readonly_source ext_src;
                    if (!ext_src.open(utf8_to_path(op.image_path_utf8)) ||
                        ext_src.size() == 0U || ext_src.size() > kMaxVideoReadBytes)
                    {
                        set_error(context, "Cannot open external audio media for timeline splicing.");
                        return LPB_RESULT_INVALID_ARGUMENT;
                    }
                    const uint64_t ext_size = static_cast<uint64_t>(ext_src.size());
                    std::vector<uint8_t> bytes(sizeof(uint64_t) + static_cast<size_t>(ext_size));
                    std::memcpy(bytes.data(), &ext_size, sizeof(uint64_t));
                    if (!ext_src.reader().read_exact(0U, std::span<uint8_t>(bytes.data() + sizeof(uint64_t), static_cast<size_t>(ext_size))))
                    {
                        set_error(context, "Failed to read external audio media bytes.");
                        return LPB_RESULT_INTERNAL_ERROR;
                    }
                    owned_rgb_buffers.push_back(std::move(bytes));
                    sop.rgb24_pixels = owned_rgb_buffers.back().data();
                }
            }

            if (op.kind == LPB_VIDEO_FRAME_OP_REPLACE_RGB ||
                op.kind == LPB_VIDEO_FRAME_OP_INSERT_RGB ||
                op.kind == LPB_VIDEO_FRAME_OP_TIMELINE_IMAGE_CLIP)
            {
                std::vector<uint8_t> rgb;
                uint32_t w = 0U, h = 0U;
                if (!decode_image_to_upright_rgb24(context, op.image_path_utf8, rgb, w, h))
                {
                    set_error(context, "Failed to decode frame-edit image into upright RGB24.");
                    return LPB_RESULT_INVALID_ARGUMENT;
                }
                owned_rgb_buffers.push_back(std::move(rgb));
                sop.rgb_width = w;
                sop.rgb_height = h;
                sop.rgb_stride = w * 3U;
                sop.rgb24_pixels = owned_rgb_buffers.back().data();
            }
            else if (op.kind == LPB_VIDEO_FRAME_OP_TIMELINE_EXTERNAL_VIDEO_CLIP)
            {
                windows_readonly_source ext_src;
                if (!op.image_path_utf8 || !ext_src.open(utf8_to_path(op.image_path_utf8)) ||
                    ext_src.size() == 0U || ext_src.size() > kMaxVideoReadBytes)
                {
                    set_error(context, "Cannot open external video clip for timeline splicing.");
                    return LPB_RESULT_INVALID_ARGUMENT;
                }
                std::vector<uint8_t> bytes(static_cast<size_t>(ext_src.size()));
                if (!ext_src.reader().read_exact(0U, std::span<uint8_t>(bytes.data(), bytes.size())))
                {
                    set_error(context, "Failed to read external video clip bytes.");
                    return LPB_RESULT_INTERNAL_ERROR;
                }
                owned_rgb_buffers.push_back(std::move(bytes));
                sop.rgb_stride = static_cast<uint32_t>(owned_rgb_buffers.back().size());
                sop.rgb24_pixels = owned_rgb_buffers.back().data();
            }
            sidecar_ops.push_back(sop);
        }
    }

    windows_readonly_source reader;
    if (!reader.open(utf8_to_path(input_video_path)) || reader.size() == 0U || reader.size() > kMaxVideoReadBytes)
    {
        set_error(context, "Cannot open input video for edit.");
        return LPB_RESULT_INTERNAL_ERROR;
    }

    const fs::path dest = utf8_to_path(output_video_path);
    windows_owned_output output;

    lpb_video_sidecar_edit_request_v1 sidecar_req{};
    sidecar_req.struct_size = sizeof(sidecar_req);
    sidecar_req.target_container = request->target_container == LPB_VIDEO_CONTAINER_MOV
        ? LPB_VIDEO_SIDECAR_CONTAINER_MOV
        : LPB_VIDEO_SIDECAR_CONTAINER_MP4;
    sidecar_req.target_codec = request->target_codec == LPB_VIDEO_CODEC_HEVC
        ? LPB_VIDEO_SIDECAR_CODEC_HEVC
        : (request->target_codec == LPB_VIDEO_CODEC_H264 ? LPB_VIDEO_SIDECAR_CODEC_H264 : LPB_VIDEO_SIDECAR_CODEC_COPY);
    sidecar_req.crf = request->crf;
    sidecar_req.rotation_degrees = request->rotation_degrees;
    sidecar_req.flip_horizontal = request->flip_horizontal;
    sidecar_req.remove_audio = request->remove_audio;
    sidecar_req.volume_percent = request->volume_percent;
    if (fit_mode == 1U)
        sidecar_req.reserved |= LPB_VIDEO_SIDECAR_EDIT_FLAG_FIT_COVER_CROP;
    sidecar_req.trim_start_us = request->trim_start_us;
    sidecar_req.trim_end_us = request->trim_end_us;

    const video_encoder_attempts attempts(context, request->prefer_hardware != 0U);
    std::array<char, 256> hardware_failure{};
    if (attempts.uses_adapter_policy() && attempts.count() == 1U)
        strncpy_s(hardware_failure.data(), hardware_failure.size(), "Preferred GPU unavailable.", _TRUNCATE);

    video_sidecar_edit_bridge_result bridge{};
    for (size_t attempt = 0; attempt < attempts.count(); ++attempt) {
        const bool hardware = attempts.is_hardware(attempt);
        const auto* adapter = attempts.adapter(attempt);
        if (!hardware && hardware_failure[0] != '\0')
            log_encoder_adapter(context, nullptr, nullptr, hardware_failure.data());

        if (!output.create(dest, L"lpb-edit-video")) {
            set_error(context, "Cannot create output staging file for video edit.");
            return LPB_RESULT_INTERNAL_ERROR;
        }

        sidecar_req.prefer_hardware = hardware ? 1U : 0U;
        bridge = sidecar_ops.empty()
            ? run_video_sidecar_edit(context, reader.reader(), output, sidecar_req, adapter)
            : run_video_sidecar_edit_frames(
                context, reader.reader(), output, sidecar_req,
                sidecar_ops.data(), static_cast<uint32_t>(sidecar_ops.size()), adapter);
        if (bridge.native_result == LPB_RESULT_OK || bridge.native_result == LPB_RESULT_CANCELLED ||
            !hardware || std::strncmp(bridge.reason.data(), "BackendUnavailable:", 19) == 0)
        {
            if (bridge.native_result == LPB_RESULT_OK && bridge.sidecar_result.used_hardware != 0U && adapter != nullptr)
                log_encoder_adapter(context, adapter, bridge.sidecar_result.encoder_name, nullptr);
            break;
        }
        if (!output.abort_and_confirm()) {
            set_error(context, "Cannot safely retire the failed hardware edit staging file.");
            return LPB_RESULT_INTERNAL_ERROR;
        }
        hardware_failure = bridge.reason;
        log_encoder_adapter(context, adapter, nullptr, hardware_failure.data());
    }

    if (bridge.native_result != LPB_RESULT_OK)
    {
        static_cast<void>(abort_owned_output_and_report(context, output, bridge.reason.data()));
        return bridge.native_result;
    }

    if (!output.flush() || !output.ready_to_consume() ||
        !output.publish_registered_no_replace(context, LPB_ARTIFACT_MOTION_VIDEO, dest))
    {
        static_cast<void>(abort_owned_output_and_report(
            context, output, "Failed to publish edited video output atomically."));
        return LPB_RESULT_INTERNAL_ERROR;
    }

    if (out_result != nullptr && out_result->struct_size >= sizeof(lpb_edit_video_result_v1))
    {
        const uint32_t declared = out_result->struct_size;
        *out_result = {};
        out_result->struct_size = declared;
        out_result->api_version = 1U;
        out_result->width = bridge.sidecar_result.output_width;
        out_result->height = bridge.sidecar_result.output_height;
        out_result->has_audio = bridge.sidecar_result.has_audio;
        out_result->used_hardware = bridge.sidecar_result.used_hardware;
        out_result->video_frames = bridge.sidecar_result.video_frames;
        out_result->duration_us = bridge.sidecar_result.duration_us;
        std::memcpy(out_result->encoder_name, bridge.sidecar_result.encoder_name, sizeof(out_result->encoder_name) - 1U);
        out_result->encoder_name[sizeof(out_result->encoder_name) - 1U] = '\0';
    }
    return LPB_RESULT_OK;
}

} // namespace

lpb_result edit_video(
    lpb_context* context,
    const char* input_video_path,
    const char* output_video_path,
    const lpb_edit_video_request_v1* request,
    lpb_edit_video_result_v1* out_result) noexcept
{
    return edit_video_common(context, input_video_path, output_video_path, request, nullptr, 0U, out_result);
}

lpb_result edit_video_frames(
    lpb_context* context,
    const char* input_video_path,
    const char* output_video_path,
    const lpb_edit_video_request_v1* request,
    const lpb_edit_video_frame_op_v1* ops,
    uint32_t op_count,
    lpb_edit_video_result_v1* out_result) noexcept
{
    return edit_video_common(context, input_video_path, output_video_path, request, ops, op_count, out_result);
}

lpb_result edit_image(
    lpb_context* context,
    const char* input_image_path,
    const char* output_image_path,
    const lpb_edit_image_request_v1* request) noexcept
{
    if (!context || !input_image_path || !output_image_path || !request ||
        request->struct_size < sizeof(lpb_edit_image_request_v1) ||
        request->api_version != 1U ||
        paths_alias(input_image_path, output_image_path))
    {
        if (context) set_error(context, "Invalid arguments for image edit.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    const int user_rot_cw = ((request->rotation_degrees % 360) + 360) % 360;
    if (user_rot_cw != 0 && user_rot_cw != 90 && user_rot_cw != 180 && user_rot_cw != 270)
    {
        set_error(context, "Rotation degrees must be a multiple of 90.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    const lpb_result cancel = lpb_context_check_cancelled(context);
    if (cancel != LPB_RESULT_OK) return cancel;

    try
    {
        windows_readonly_source reader;
        if (!reader.open(utf8_to_path(input_image_path)) || reader.size() < 4U)
        {
            set_error(context, "Cannot open input image for edit.");
            return LPB_RESULT_INTERNAL_ERROR;
        }
        std::vector<uint8_t> image_bytes;
        if (!reader.read_all_bounded(4U, kMaxImageReadBytes, image_bytes))
        {
            set_error(context, "Input image exceeds readable bounds.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }

        const bool user_flip_h = request->flip_horizontal != 0U;
        const bool need_pixel_transform = (user_rot_cw != 0 || user_flip_h);
        const bool strip_gps = request->strip_gps != 0U;
        const bool strip_camera = request->strip_camera_model != 0U;
        size_t dt_len = 0U;
        while (dt_len < sizeof(request->capture_datetime_exif) && request->capture_datetime_exif[dt_len] != '\0')
            ++dt_len;
        const std::string_view dt_str(request->capture_datetime_exif, dt_len);
        const bool need_exif_edit = strip_gps || strip_camera || dt_len == 19U;
        const int32_t quality = (request->quality >= 1 && request->quality <= 100) ? request->quality : 95;
        const fs::path dest = utf8_to_path(output_image_path);

        const bool is_jpeg = image_bytes.size() >= 4U && image_bytes[0] == 0xFFU && image_bytes[1] == 0xD8U;
        if (is_jpeg)
        {
            std::vector<uint8_t> working_jpeg = std::move(image_bytes);
            if (need_pixel_transform)
            {
                std::vector<uint8_t> src_exif;
                uint32_t src_ori = 1U;
                if (extract_jpeg_exif_payload(working_jpeg, src_exif))
                {
                    exif_observation obs{};
                    jpeg_observation_failure fail{};
                    if (!observe_exif(src_exif, src_ori, obs, fail, true, true))
                        src_ori = 1U;
                }
                int src_rot = 0;
                bool src_flip = false;
                decompose_exif_orientation(src_ori, src_rot, src_flip);

                int eff_rot = 0;
                bool eff_flip = false;
                compose_d4_transform(src_rot, src_flip, user_rot_cw, user_flip_h, eff_rot, eff_flip);

                bool did_lossless = false;
                if (src_ori <= 1U)
                {
                    const int32_t tj_op = d4_to_lpb_jpeg_transform(eff_rot, eff_flip);
                    if (tj_op >= 0)
                    {
                        const fs::path temp_xform = dest.parent_path() / (L".lpb_tmp_xform_" + dest.filename().wstring());
                        const auto tmp_u8 = temp_xform.u8string();
                        const std::string tmp_utf8(reinterpret_cast<const char*>(tmp_u8.data()), tmp_u8.size());
                        if (transform_jpeg_losslessly(context, input_image_path, tmp_utf8.c_str(), tj_op) == LPB_RESULT_OK)
                        {
                            windows_readonly_source tmp_reader;
                            std::vector<uint8_t> xformed;
                            if (tmp_reader.open(temp_xform) && tmp_reader.read_all_bounded(4U, kMaxImageReadBytes, xformed))
                            {
                                working_jpeg = std::move(xformed);
                                did_lossless = true;
                            }
                        }
                        std::error_code del_ec;
                        fs::remove(temp_xform, del_ec);
                    }
                }

                if (!did_lossless)
                {
                    log_message(context, LPB_LOG_WARNING,
                        src_ori > 1U
                            ? "JPEG edit fell back to lossy pixel re-encode because source EXIF orientation required normalization."
                            : "JPEG lossless transform failed; falling back to lossy pixel re-encode.");
                    jpeg_rgb_image decoded{};
                    const lpb_result dec_res = decode_jpeg_rgb_bytes(context, working_jpeg, decoded);
                    if (dec_res != LPB_RESULT_OK) return dec_res;

                    std::vector<uint8_t> out_rgb;
                    uint32_t out_w = decoded.width;
                    uint32_t out_h = decoded.height;
                    if (eff_rot != 0 || eff_flip)
                    {
                        if (!transform_interleaved_pixels(
                                decoded.pixels, decoded.width, decoded.height,
                                static_cast<uint64_t>(decoded.width) * 3U, 3U,
                                eff_rot, eff_flip, out_rgb, out_w, out_h))
                        {
                            set_error(context, "JPEG pixel transform failed.");
                            return LPB_RESULT_INTERNAL_ERROR;
                        }
                    }
                    else
                    {
                        out_rgb = std::move(decoded.pixels);
                    }

                    if (!src_exif.empty() && !normalize_cover_exif_payload(src_exif, out_w, out_h))
                        src_exif.clear();
                    if (need_exif_edit)
                    {
                        bool len_changed = false;
                        static_cast<void>(apply_exif_edits_to_payload(src_exif, true, strip_gps, strip_camera, dt_str, len_changed));
                    }

                    return encode_rgb_jpeg_file(
                        context, output_image_path, out_w, out_h, out_rgb, quality, decoded.icc_profile, src_exif);
                }
            }

            if (need_exif_edit)
            {
                std::vector<uint8_t> exif_payload;
                const bool had_exif = extract_jpeg_exif_payload(working_jpeg, exif_payload);
                bool len_changed = false;
                if (!apply_exif_edits_to_payload(exif_payload, true, strip_gps, strip_camera, dt_str, len_changed))
                {
                    set_error(context, "Failed to update JPEG EXIF metadata.");
                    return LPB_RESULT_INVALID_ARGUMENT;
                }
                if (had_exif || !exif_payload.empty())
                {
                    const char* mpf_error = nullptr;
                    if (!replace_jpeg_exif_and_update_mpf(working_jpeg, exif_payload, mpf_error))
                    {
                        set_error(context, mpf_error ? mpf_error : "Failed to write JPEG APP1 EXIF segment.");
                        return LPB_RESULT_INTERNAL_ERROR;
                    }
                }
            }

            windows_owned_output output;
            if (!output.create(dest, L"lpb-edit-jpeg") ||
                !output.write_all(working_jpeg) ||
                !output.flush() ||
                !output.ready_to_consume() ||
                !output.publish_registered_no_replace(context, LPB_ARTIFACT_PRIMARY_IMAGE, dest))
            {
                static_cast<void>(abort_owned_output_and_report(
                    context, output, "Failed to publish edited JPEG output."));
                return LPB_RESULT_INTERNAL_ERROR;
            }
            return LPB_RESULT_OK;
        }

        const bool is_heic = image_bytes.size() >= 12U &&
            image_bytes[4] == 'f' && image_bytes[5] == 't' &&
            image_bytes[6] == 'y' && image_bytes[7] == 'p';
        if (!is_heic)
        {
            // Non-JPEG, non-HEIC images (PNG, WebP, BMP, TIFF) via WIC decode -> optional D4 transform -> JPEG/HEIC encode
            std::vector<uint8_t> rgb;
            uint32_t dec_w = 0U, dec_h = 0U;
            if (!decode_image_file_to_upright_rgb24(context, input_image_path, rgb, dec_w, dec_h))
                return LPB_RESULT_INVALID_ARGUMENT;

            std::vector<uint8_t> out_rgb;
            uint32_t out_w = dec_w, out_h = dec_h;
            if (need_pixel_transform)
            {
                if (!transform_interleaved_pixels(
                        rgb, dec_w, dec_h, static_cast<uint64_t>(dec_w) * 3U, 3U,
                        user_rot_cw, user_flip_h, out_rgb, out_w, out_h))
                {
                    set_error(context, "Image pixel transform failed.");
                    return LPB_RESULT_INTERNAL_ERROR;
                }
            }
            else
            {
                out_rgb = std::move(rgb);
            }

            std::vector<uint8_t> exif_payload;
            if (dt_len == 19U)
                exif_payload = build_minimal_exif_payload_with_datetime(dt_str);

            std::wstring ext_lower = dest.extension().wstring();
            for (wchar_t& ch : ext_lower)
            {
                if (ch >= L'A' && ch <= L'Z')
                    ch = static_cast<wchar_t>(ch - L'A' + L'a');
            }
            if (ext_lower == L".heic" || ext_lower == L".heif")
            {
                pixel_surface surface{};
                surface.width = out_w;
                surface.height = out_h;
                surface.channels = 3U;
                surface.signal_bit_depth = 8U;
                surface.storage_bit_depth = 8U;
                surface.stride = static_cast<uint64_t>(out_w) * 3U;
                surface.pixels = std::move(out_rgb);
                const std::span<const uint8_t> tiff = exif_payload.size() > 6U
                    ? std::span<const uint8_t>(exif_payload).subspan(6U)
                    : std::span<const uint8_t>{};
                std::vector<uint8_t> encoded_heic;
                const lpb_result enc_res = encode_heic_primary_metadata_bytes(
                    context, surface, quality, tiff, {}, encoded_heic);
                if (enc_res != LPB_RESULT_OK) return enc_res;
                windows_owned_output output;
                if (!output.create(dest, L"lpb-edit-heic") ||
                    !output.write_all(encoded_heic) ||
                    !output.flush() ||
                    !output.ready_to_consume() ||
                    !output.publish_registered_no_replace(context, LPB_ARTIFACT_PRIMARY_IMAGE, dest))
                {
                    static_cast<void>(abort_owned_output_and_report(
                        context, output, "Failed to publish edited HEIC output."));
                    return LPB_RESULT_INTERNAL_ERROR;
                }
                return LPB_RESULT_OK;
            }

            return encode_rgb_jpeg_file(
                context, output_image_path, out_w, out_h, out_rgb, quality, {}, exif_payload);
        }

        // HEIC path
        std::vector<uint8_t> working_heic = std::move(image_bytes);
        if (need_pixel_transform)
        {
            pixel_surface surface{};
            heic_image_facts facts{};
            const lpb_result dec_res = decode_heic_primary_file(context, input_image_path, surface, &facts, false);
            if (dec_res != LPB_RESULT_OK) return dec_res;

            pixel_surface transformed_surface = surface;
            const uint32_t px_bytes = std::max(1U, surface.channels) * (surface.storage_bit_depth > 8U ? 2U : 1U);
            if (!transform_interleaved_pixels(
                    surface.pixels, surface.width, surface.height, surface.stride, px_bytes,
                    user_rot_cw, user_flip_h,
                    transformed_surface.pixels, transformed_surface.width, transformed_surface.height))
            {
                set_error(context, "HEIC pixel transform failed.");
                return LPB_RESULT_INTERNAL_ERROR;
            }
            transformed_surface.stride = static_cast<uint64_t>(transformed_surface.width) * px_bytes;

            std::vector<uint8_t> exif_payload;
            if (extract_heic_exif_payload(working_heic, exif_payload))
            {
                if (!normalize_cover_exif_payload(exif_payload, transformed_surface.width, transformed_surface.height))
                    exif_payload.clear();
            }
            if (need_exif_edit)
            {
                bool len_changed = false;
                static_cast<void>(apply_exif_edits_to_payload(exif_payload, true, strip_gps, strip_camera, dt_str, len_changed));
            }
            const std::span<const uint8_t> tiff = exif_payload.size() > 6U
                ? std::span<const uint8_t>(exif_payload).subspan(6U)
                : std::span<const uint8_t>{};

            std::vector<uint8_t> encoded_heic;
            const lpb_result enc_res = encode_heic_primary_metadata_bytes(
                context, transformed_surface, quality, tiff, {}, encoded_heic);
            if (enc_res != LPB_RESULT_OK) return enc_res;
            // A separately exported rotation stays usable without incompatible
            // auxiliary images. The source and metadata-only path retain them.
            if (!facts.auxiliaries.empty())
                log_message(context, LPB_LOG_INFO, "HEIC rotation export retains the primary image; untransformed auxiliary images stay in the source.");
            working_heic = std::move(encoded_heic);
        }
        else if (need_exif_edit)
        {
            lpb::containers::heif_primary_properties props{};
            std::string error;
            if (!lpb::containers::observe_primary_item_properties(working_heic, props, error))
            {
                set_error(context, error.empty() ? "Cannot observe HEIC primary properties." : error.c_str());
                return LPB_RESULT_INVALID_ARGUMENT;
            }

            if (!props.exif_payload.empty() || dt_len == 19U)
            {
                bool length_changed = false;
                if (props.exif_payload.empty())
                    props.exif_payload = build_minimal_exif_payload_with_datetime(dt_str);
                else if (!apply_exif_edits_to_payload(props.exif_payload, true, strip_gps, strip_camera, dt_str, length_changed))
                {
                    set_error(context, "Could not apply the requested HEIC metadata edits.");
                    return LPB_RESULT_INVALID_ARGUMENT;
                }
                if (!lpb::containers::replace_primary_exif_payload(working_heic, props.exif_payload, error))
                {
                    // Rewrite the Exif item, not the image: auxiliary items and their links stay intact.
                    if (props.exif_payload.size() <= 6U) return LPB_RESULT_INVALID_ARGUMENT;
                    std::vector<uint8_t> item(4, 0), rewritten;
                    item.insert(item.end(), props.exif_payload.begin() + 6, props.exif_payload.end());
                    if (!lpb::containers::rewrite_primary_exif(working_heic, item, rewritten, error))
                    {
                        set_error(context, error.empty() ? "Cannot update HEIC metadata without losing other image items." : error.c_str());
                        return LPB_RESULT_UNSUPPORTED;
                    }
                    working_heic = std::move(rewritten);
                }
            }
        }

        windows_owned_output output;
        if (!output.create(dest, L"lpb-edit-heic") ||
            !output.write_all(working_heic) ||
            !output.flush() ||
            !output.ready_to_consume() ||
            !output.publish_registered_no_replace(context, LPB_ARTIFACT_PRIMARY_IMAGE, dest))
        {
            static_cast<void>(abort_owned_output_and_report(
                context, output, "Failed to publish edited HEIC output."));
            return LPB_RESULT_INTERNAL_ERROR;
        }
        return LPB_RESULT_OK;
    }
    catch (...)
    {
        set_error(context, "Image edit failed unexpectedly.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
}

static lpb_result read_photo_tags(lpb_context* context, std::span<const uint8_t> bytes,
    uint8_t* data, uint32_t capacity, uint32_t* written)
{
    std::vector<uint8_t> exif, wire;
    *written = 0;
    if (!extract_jpeg_exif_payload(bytes, exif) && !extract_heic_exif_payload(bytes, exif))
        return LPB_RESULT_OK;
    if (exif.size() < 6 || !photo_tags::snapshot(std::span(exif).subspan(6), wire)) {
        set_error(context, "Photo EXIF directories could not be read.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    *written = static_cast<uint32_t>(wire.size());
    if (wire.empty()) return LPB_RESULT_OK;
    if (!data || capacity < wire.size()) return LPB_RESULT_BUFFER_TOO_SMALL;
    std::memcpy(data, wire.data(), wire.size());
    return LPB_RESULT_OK;
}

extern "C" LPB_API lpb_result LPB_CALL lpb_read_photo_tags_v1(
    lpb_context* context, const char* path, uint8_t* data, uint32_t capacity, uint32_t* written)
try {
    if (!context || !path || !written) return LPB_RESULT_INVALID_ARGUMENT;
    const auto cancelled = lpb_context_check_cancelled(context);
    if (cancelled != LPB_RESULT_OK) return cancelled;
    windows_readonly_source source;
    std::vector<uint8_t> bytes;
    if (!source.open(utf8_to_path(path)) || !source.read_all_bounded(4, kMaxImageReadBytes, bytes))
        return LPB_RESULT_INVALID_ARGUMENT;
    return read_photo_tags(context, bytes, data, capacity, written);
} catch (...) {
    set_error(context, "Reading photo metadata failed.");
    return LPB_RESULT_INTERNAL_ERROR;
}

extern "C" LPB_API lpb_result LPB_CALL lpb_read_photo_tags_bytes_v1(
    lpb_context* context, const uint8_t* image, uint32_t length, uint8_t* data, uint32_t capacity, uint32_t* written)
try {
    if (!context || !image || length < 4 || length > kMaxImageReadBytes || !written)
        return LPB_RESULT_INVALID_ARGUMENT;
    const auto cancelled = lpb_context_check_cancelled(context);
    if (cancelled != LPB_RESULT_OK) return cancelled;
    return read_photo_tags(context, {image, length}, data, capacity, written);
} catch (...) {
    set_error(context, "Reading photo metadata failed.");
    return LPB_RESULT_INTERNAL_ERROR;
}

extern "C" LPB_API lpb_result LPB_CALL lpb_write_photo_tags_v1(
    lpb_context* context, const char* source_path, const char* output_path,
    const uint8_t* patch_data, uint32_t patch_size)
try {
    if (!context || !source_path || !output_path || !patch_data || paths_alias(source_path, output_path))
        return LPB_RESULT_INVALID_ARGUMENT;
    const auto cancelled = lpb_context_check_cancelled(context);
    if (cancelled != LPB_RESULT_OK) return cancelled;
    std::vector<photo_tags::tag_value> patch;
    if (!photo_tags::read_patch({patch_data, patch_size}, patch)) return LPB_RESULT_INVALID_ARGUMENT;
    windows_readonly_source source;
    std::vector<uint8_t> bytes, exif, tiff;
    if (!source.open(utf8_to_path(source_path)) || !source.read_all_bounded(4, kMaxImageReadBytes, bytes))
        return LPB_RESULT_INVALID_ARGUMENT;
    const bool jpeg = bytes[0] == 0xff && bytes[1] == 0xd8;
    if (jpeg) extract_jpeg_exif_payload(bytes, exif);
    else extract_heic_exif_payload(bytes, exif);
    if (exif.size() >= 6) tiff.assign(exif.begin() + 6, exif.end());
    if (!photo_tags::rewrite(tiff, patch)) {
        set_error(context, "Could not rewrite the photo EXIF directories.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    if (jpeg) {
        exif = {'E','x','i','f',0,0};
        exif.insert(exif.end(), tiff.begin(), tiff.end());
        const char* mpf_error = nullptr;
        if (!replace_jpeg_exif_and_update_mpf(bytes, exif, mpf_error)) {
            set_error(context, mpf_error ? mpf_error : "Failed to write JPEG EXIF or update MPF.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }
    } else {
        std::vector<uint8_t> item(4, 0), rewritten;
        item.insert(item.end(), tiff.begin(), tiff.end());
        std::string error;
        if (!lpb::containers::rewrite_primary_exif(bytes, item, rewritten, error)) {
            set_error(context, error.c_str());
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        bytes = std::move(rewritten);
    }
    if (lpb_context_check_cancelled(context) != LPB_RESULT_OK) return LPB_RESULT_CANCELLED;
    windows_owned_output output;
    const auto dest = utf8_to_path(output_path);
    if (!output.create(dest, L"lpb-edit-photo-tags") || !output.write_all(bytes) || !output.flush() ||
        !output.ready_to_consume() ||
        !output.publish_registered_no_replace(context, LPB_ARTIFACT_PRIMARY_IMAGE, dest)) {
        static_cast<void>(abort_owned_output_and_report(context, output, "Failed to publish edited photo metadata."));
        return LPB_RESULT_INTERNAL_ERROR;
    }
    return LPB_RESULT_OK;
} catch (...) {
    set_error(context, "Writing photo metadata failed.");
    return LPB_RESULT_INTERNAL_ERROR;
}

static lpb_result read_editor_movie(
    lpb_context* context, const char* path, uint64_t offset, uint64_t length,
    char* data, uint32_t capacity, bool include_audio_tracks)
try {
    if (!context || !path || !data || capacity == 0) return LPB_RESULT_INVALID_ARGUMENT;
    auto cancelled = lpb_context_check_cancelled(context);
    if (cancelled != LPB_RESULT_OK) return cancelled;
    windows_readonly_source source;
    if (!source.open(utf8_to_path(path)) || offset > source.size()) return LPB_RESULT_INVALID_ARGUMENT;
    if (length == 0) length = source.size() - offset;
    if (length < 8 || length > kMaxVideoReadBytes || length > source.size() - offset)
        return LPB_RESULT_INVALID_ARGUMENT;
    std::vector<uint8_t> video(static_cast<size_t>(length));
    if (!source.read_at(offset, video)) return LPB_RESULT_INVALID_ARGUMENT;
    editor_video_metadata metadata{};
    read_editor_video_metadata(video, metadata);
    auto invalid_text = [](const std::string& value) {
        return std::any_of(value.begin(), value.end(), [](uint8_t ch) { return ch < 32 || ch > 126; });
    };
    if (invalid_text(metadata.capture_time)) metadata.capture_time.clear();
    if (invalid_text(metadata.location)) metadata.location.clear();
    memory_random_access reader{video};
    isobmff_video_profile profile{};
    video_profile_failure failure{};
    const bool color = inspect_isobmff_video_profile(reader.view(), profile, failure);
    int written = std::snprintf(data, capacity, "%s\n%s\n%llu\n%u\n%u\n%u",
        metadata.capture_time.c_str(), metadata.location.c_str(), static_cast<unsigned long long>(metadata.movie_creation),
        color ? profile.color_primaries : 0, color ? profile.transfer_characteristics : 0,
        color ? profile.bit_depth_luma : 0);
    if (include_audio_tracks && written >= 0 && static_cast<uint32_t>(written) < capacity) {
        const int added = std::snprintf(data + written, capacity - written, "\n%lld\n%s",
            metadata.audio_tracks_known ? static_cast<long long>(metadata.audio_track_count) : -1LL,
            metadata.audio_tracks_known ? metadata.audio_formats.c_str() : "");
        if (added < 0) return LPB_RESULT_INTERNAL_ERROR;
        if (static_cast<uint32_t>(added) >= capacity - written) return LPB_RESULT_BUFFER_TOO_SMALL;
        written += added;
    }
    return written >= 0 && static_cast<uint32_t>(written) < capacity ? LPB_RESULT_OK : LPB_RESULT_BUFFER_TOO_SMALL;
} catch (...) {
    set_error(context, "Reading video metadata failed.");
    return LPB_RESULT_INTERNAL_ERROR;
}

extern "C" LPB_API lpb_result LPB_CALL lpb_read_editor_movie_v1(
    lpb_context* context, const char* path, uint64_t offset, uint64_t length, char* data, uint32_t capacity)
{
    return read_editor_movie(context, path, offset, length, data, capacity, false);
}

extern "C" LPB_API lpb_result LPB_CALL lpb_read_editor_movie_v2(
    lpb_context* context, const char* path, uint64_t offset, uint64_t length, char* data, uint32_t capacity)
{
    return read_editor_movie(context, path, offset, length, data, capacity, true);
}

extern "C" LPB_API lpb_result LPB_CALL lpb_read_editor_movie_tags_v1(
    lpb_context* context, const uint8_t* video, uint32_t length, char* output, uint32_t capacity)
try {
    if (!context || !video || !output || length < 8 || length > kMaxVideoReadBytes || !capacity)
        return LPB_RESULT_INVALID_ARGUMENT;
    const auto cancelled = lpb_context_check_cancelled(context);
    if (cancelled != LPB_RESULT_OK) return cancelled;
    editor_video_metadata metadata{};
    if (!read_editor_video_metadata({video, length}, metadata))
        return LPB_RESULT_INVALID_ARGUMENT;
    const int written = std::snprintf(output, capacity, "%s\n%s", metadata.capture_time.c_str(), metadata.location.c_str());
    return written >= 0 && static_cast<uint32_t>(written) < capacity ? LPB_RESULT_OK : LPB_RESULT_BUFFER_TOO_SMALL;
} catch (...) { return LPB_RESULT_INTERNAL_ERROR; }

extern "C" LPB_API lpb_result LPB_CALL lpb_write_editor_movie_v1(
    lpb_context* context, const char* source_path, const char* output_path,
    const char* time, const char* location)
try {
    if (!context || !source_path || !output_path || (!time && !location) ||
        (time && std::strlen(time) > 64) || (location && std::strlen(location) > 128) ||
        paths_alias(source_path, output_path)) return LPB_RESULT_INVALID_ARGUMENT;
    auto cancelled = lpb_context_check_cancelled(context);
    if (cancelled != LPB_RESULT_OK) return cancelled;
    windows_readonly_source source;
    std::vector<uint8_t> video, edited;
    if (!source.open(utf8_to_path(source_path)) || !source.read_all_bounded(8, kMaxVideoReadBytes, video) ||
        !write_editor_video_metadata(video, time, location, edited)) {
        set_error(context, "The motion video metadata cannot be rewritten with its sample layout intact.");
        return LPB_RESULT_UNSUPPORTED;
    }
    cancelled = lpb_context_check_cancelled(context);
    if (cancelled != LPB_RESULT_OK) return cancelled;
    windows_owned_output output;
    const auto dest = utf8_to_path(output_path);
    if (!output.create(dest, L"lpb-edit-movie-tags") || !output.write_all(edited) || !output.flush() ||
        !output.ready_to_consume() ||
        !output.publish_registered_no_replace(context, LPB_ARTIFACT_MOTION_VIDEO, dest)) {
        static_cast<void>(abort_owned_output_and_report(context, output, "Failed to publish edited video metadata."));
        return LPB_RESULT_INTERNAL_ERROR;
    }
    return LPB_RESULT_OK;
} catch (...) {
    set_error(context, "Writing video metadata failed.");
    return LPB_RESULT_INTERNAL_ERROR;
}

extern "C" LPB_API lpb_result LPB_CALL lpb_write_editor_movie_v2(
    lpb_context* context, const char* source_path, const char* output_path,
    const char* time, const char* location, uint32_t strip_camera_model)
try {
    if (!context || !source_path || !output_path ||
        strip_camera_model > 1U ||
        (!time && !location && strip_camera_model == 0U) ||
        (time && std::strlen(time) > 64) || (location && std::strlen(location) > 128) ||
        paths_alias(source_path, output_path)) return LPB_RESULT_INVALID_ARGUMENT;
    auto cancelled = lpb_context_check_cancelled(context);
    if (cancelled != LPB_RESULT_OK) return cancelled;
    windows_readonly_source source;
    std::vector<uint8_t> video, edited;
    if (!source.open(utf8_to_path(source_path)) || !source.read_all_bounded(8, kMaxVideoReadBytes, video) ||
        !write_editor_video_metadata_v2(video, time, location, strip_camera_model != 0U, edited)) {
        set_error(context, "The motion video metadata cannot be rewritten with its sample layout intact.");
        return LPB_RESULT_UNSUPPORTED;
    }
    cancelled = lpb_context_check_cancelled(context);
    if (cancelled != LPB_RESULT_OK) return cancelled;
    windows_owned_output output;
    const auto dest = utf8_to_path(output_path);
    if (!output.create(dest, L"lpb-edit-movie-tags-v2") || !output.write_all(edited) || !output.flush() ||
        !output.ready_to_consume() ||
        !output.publish_registered_no_replace(context, LPB_ARTIFACT_MOTION_VIDEO, dest)) {
        static_cast<void>(abort_owned_output_and_report(context, output, "Failed to publish edited video metadata."));
        return LPB_RESULT_INTERNAL_ERROR;
    }
    return LPB_RESULT_OK;
} catch (...) {
    set_error(context, "Writing video metadata failed.");
    return LPB_RESULT_INTERNAL_ERROR;
}

bool decode_image_file_to_upright_rgb24(
    lpb_context* context,
    const char* image_path_utf8,
    std::vector<uint8_t>& out_rgb,
    uint32_t& out_w,
    uint32_t& out_h) noexcept
{
    return decode_image_to_upright_rgb24(context, image_path_utf8, out_rgb, out_w, out_h);
}

void compose_rgb24_to_canvas(
    const uint8_t* src_rgb,
    uint32_t src_w,
    uint32_t src_h,
    uint32_t dst_w,
    uint32_t dst_h,
    uint32_t fit_mode,
    std::vector<uint8_t>& out_rgb)
{
    out_rgb.assign(static_cast<size_t>(dst_w) * static_cast<size_t>(dst_h) * 3U, 0U);
    if (!src_rgb || src_w == 0U || src_h == 0U || dst_w == 0U || dst_h == 0U)
        return;

    if (src_w == dst_w && src_h == dst_h)
    {
        std::memcpy(out_rgb.data(), src_rgb, out_rgb.size());
        return;
    }

    const double scale_x = static_cast<double>(dst_w) / static_cast<double>(src_w);
    const double scale_y = static_cast<double>(dst_h) / static_cast<double>(src_h);
    const bool cover = (fit_mode == 1U);
    const double scale = cover ? std::max(scale_x, scale_y) : std::min(scale_x, scale_y);

    const double scaled_w = static_cast<double>(src_w) * scale;
    const double scaled_h = static_cast<double>(src_h) * scale;
    const double offset_x = (static_cast<double>(dst_w) - scaled_w) * 0.5;
    const double offset_y = (static_cast<double>(dst_h) - scaled_h) * 0.5;

    const uint32_t x_begin = cover ? 0U : static_cast<uint32_t>(std::max(0.0, std::floor(offset_x)));
    const uint32_t x_end = cover ? dst_w : static_cast<uint32_t>(std::min<double>(dst_w, std::ceil(offset_x + scaled_w)));
    const uint32_t y_begin = cover ? 0U : static_cast<uint32_t>(std::max(0.0, std::floor(offset_y)));
    const uint32_t y_end = cover ? dst_h : static_cast<uint32_t>(std::min<double>(dst_h, std::ceil(offset_y + scaled_h)));

    for (uint32_t dy = y_begin; dy < y_end; ++dy)
    {
        const double sy = ((static_cast<double>(dy) + 0.5 - offset_y) / scale) - 0.5;
        const double clamped_sy = std::clamp(sy, 0.0, static_cast<double>(src_h - 1U));
        const uint32_t y0 = static_cast<uint32_t>(std::floor(clamped_sy));
        const uint32_t y1 = std::min(y0 + 1U, src_h - 1U);
        const double wy = clamped_sy - static_cast<double>(y0);
        const double wy0 = 1.0 - wy;

        const uint8_t* row0 = src_rgb + static_cast<size_t>(y0) * static_cast<size_t>(src_w) * 3U;
        const uint8_t* row1 = src_rgb + static_cast<size_t>(y1) * static_cast<size_t>(src_w) * 3U;
        uint8_t* dst_row = out_rgb.data() + static_cast<size_t>(dy) * static_cast<size_t>(dst_w) * 3U;

        for (uint32_t dx = x_begin; dx < x_end; ++dx)
        {
            const double sx = ((static_cast<double>(dx) + 0.5 - offset_x) / scale) - 0.5;
            const double clamped_sx = std::clamp(sx, 0.0, static_cast<double>(src_w - 1U));
            const uint32_t x0 = static_cast<uint32_t>(std::floor(clamped_sx));
            const uint32_t x1 = std::min(x0 + 1U, src_w - 1U);
            const double wx = clamped_sx - static_cast<double>(x0);
            const double wx0 = 1.0 - wx;

            const size_t i0 = static_cast<size_t>(x0) * 3U;
            const size_t i1 = static_cast<size_t>(x1) * 3U;
            const size_t di = static_cast<size_t>(dx) * 3U;

            for (size_t c = 0U; c < 3U; ++c)
            {
                const double top = row0[i0 + c] * wx0 + row0[i1 + c] * wx;
                const double bot = row1[i0 + c] * wx0 + row1[i1 + c] * wx;
                const double val = top * wy0 + bot * wy;
                dst_row[di + c] = static_cast<uint8_t>(std::clamp(static_cast<int>(std::lround(val)), 0, 255));
            }
        }
    }
}

lpb_result encode_image_sequence(
    lpb_context* context,
    const char* output_video_path,
    const lpb_encode_image_sequence_request_v1* request,
    const lpb_image_sequence_item_v1* items,
    uint32_t item_count,
    lpb_edit_video_result_v1* out_result) noexcept
{
    if (!context || !output_video_path || !request || !items || item_count == 0U ||
        request->struct_size < sizeof(lpb_encode_image_sequence_request_v1) ||
        request->api_version != 1U)
    {
        if (context) set_error(context, "Invalid arguments for image sequence encode.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    const int user_rot_cw = ((request->rotation_degrees % 360) + 360) % 360;
    if (user_rot_cw != 0 && user_rot_cw != 90 && user_rot_cw != 180 && user_rot_cw != 270)
    {
        set_error(context, "Rotation degrees must be a multiple of 90.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    const lpb_result cancel = lpb_context_check_cancelled(context);
    if (cancel != LPB_RESULT_OK) return cancel;

    try
    {
        constexpr uint32_t kMaxEdge = 2160U;
        uint32_t base_w = request->output_width;
        uint32_t base_h = request->output_height;

        std::vector<std::vector<uint8_t>> composed_buffers;
        composed_buffers.reserve(item_count);
        std::vector<lpb_video_sidecar_frame_op_v1> sidecar_frames;
        sidecar_frames.reserve(item_count);

        uint32_t final_w = 0U;
        uint32_t final_h = 0U;

        for (uint32_t i = 0U; i < item_count; ++i)
        {
            const lpb_result c = lpb_context_check_cancelled(context);
            if (c != LPB_RESULT_OK) return c;

            const auto& item = items[i];
            if (item.struct_size < sizeof(lpb_image_sequence_item_v1) ||
                !item.image_path_utf8 || item.image_path_utf8[0] == '\0' ||
                item.duration_us <= 0 ||
                paths_alias(item.image_path_utf8, output_video_path))
            {
                set_error(context, "Invalid image sequence item or output aliases input.");
                return LPB_RESULT_INVALID_ARGUMENT;
            }

            std::vector<uint8_t> raw_rgb;
            uint32_t raw_w = 0U, raw_h = 0U;
            if (!decode_image_to_upright_rgb24(context, item.image_path_utf8, raw_rgb, raw_w, raw_h) ||
                raw_w == 0U || raw_h == 0U)
            {
                set_error(context, "Failed to decode sequence image into upright RGB24.");
                return LPB_RESULT_INVALID_ARGUMENT;
            }

            if (base_w == 0U || base_h == 0U)
            {
                base_w = raw_w;
                base_h = raw_h;
                if (base_w > kMaxEdge || base_h > kMaxEdge)
                {
                    const double ratio = static_cast<double>(kMaxEdge) / static_cast<double>(std::max(base_w, base_h));
                    base_w = std::max(16U, static_cast<uint32_t>(std::lround(base_w * ratio)));
                    base_h = std::max(16U, static_cast<uint32_t>(std::lround(base_h * ratio)));
                }
                base_w = std::max(16U, base_w & ~1U);
                base_h = std::max(16U, base_h & ~1U);
            }
            else if (i == 0U)
            {
                base_w = std::clamp(base_w, 16U, 4096U) & ~1U;
                base_h = std::clamp(base_h, 16U, 4096U) & ~1U;
            }

            std::vector<uint8_t> canvas_rgb;
            compose_rgb24_to_canvas(raw_rgb.data(), raw_w, raw_h, base_w, base_h, request->fit_mode, canvas_rgb);

            uint32_t frame_w = base_w;
            uint32_t frame_h = base_h;
            if (user_rot_cw != 0 || request->flip_horizontal != 0U)
            {
                std::vector<uint8_t> xformed;
                uint32_t xw = 0U, xh = 0U;
                if (!transform_interleaved_pixels(
                        canvas_rgb, base_w, base_h, static_cast<uint64_t>(base_w) * 3U, 3U,
                        user_rot_cw, request->flip_horizontal != 0U, xformed, xw, xh))
                {
                    set_error(context, "Failed to apply rotation/flip to sequence frame.");
                    return LPB_RESULT_INTERNAL_ERROR;
                }
                canvas_rgb = std::move(xformed);
                frame_w = xw;
                frame_h = xh;
            }

            if (i == 0U)
            {
                final_w = frame_w;
                final_h = frame_h;
            }

            composed_buffers.push_back(std::move(canvas_rgb));
            lpb_video_sidecar_frame_op_v1 sf{};
            sf.struct_size = sizeof(sf);
            sf.kind = LPB_VIDEO_FRAME_OP_TIMELINE_IMAGE_CLIP;
            sf.frame_index = static_cast<int32_t>(i);
            sf.rgb_width = final_w;
            sf.rgb_height = final_h;
            sf.rgb_stride = final_w * 3U;
            sf.duration_us = item.duration_us;
            sf.rgb24_pixels = composed_buffers.back().data();
            sidecar_frames.push_back(sf);
        }

        const fs::path dest = utf8_to_path(output_video_path);
        windows_owned_output output;

        lpb_video_sidecar_edit_request_v1 sidecar_req{};
        sidecar_req.struct_size = sizeof(sidecar_req);
        sidecar_req.target_container = request->target_container == LPB_VIDEO_CONTAINER_MOV
            ? LPB_VIDEO_SIDECAR_CONTAINER_MOV
            : LPB_VIDEO_SIDECAR_CONTAINER_MP4;
        sidecar_req.target_codec = request->target_codec == LPB_VIDEO_CODEC_HEVC
            ? LPB_VIDEO_SIDECAR_CODEC_HEVC
            : LPB_VIDEO_SIDECAR_CODEC_H264;
        sidecar_req.crf = request->crf;
        sidecar_req.remove_audio = 1U;
        sidecar_req.volume_percent = 100U;

        const video_encoder_attempts attempts(context, request->prefer_hardware != 0U);
        std::array<char, 256> hardware_failure{};
        if (attempts.uses_adapter_policy() && attempts.count() == 1U)
            strncpy_s(hardware_failure.data(), hardware_failure.size(), "Preferred GPU unavailable.", _TRUNCATE);

        video_sidecar_edit_bridge_result bridge{};
        for (size_t attempt = 0; attempt < attempts.count(); ++attempt)
        {
            const bool hardware = attempts.is_hardware(attempt);
            const auto* adapter = attempts.adapter(attempt);
            if (!hardware && hardware_failure[0] != '\0')
                log_encoder_adapter(context, nullptr, nullptr, hardware_failure.data());

            if (!output.create(dest, L"lpb-encode-seq"))
            {
                set_error(context, "Cannot create output staging file for image sequence encode.");
                return LPB_RESULT_INTERNAL_ERROR;
            }

            sidecar_req.prefer_hardware = hardware ? 1U : 0U;
            bridge = run_video_sidecar_encode_images(
                context, output, sidecar_req,
                sidecar_frames.data(), static_cast<uint32_t>(sidecar_frames.size()), adapter);
            if (bridge.native_result == LPB_RESULT_OK || bridge.native_result == LPB_RESULT_CANCELLED ||
                !hardware || std::strncmp(bridge.reason.data(), "BackendUnavailable:", 19) == 0)
            {
                if (bridge.native_result == LPB_RESULT_OK && bridge.sidecar_result.used_hardware != 0U && adapter != nullptr)
                    log_encoder_adapter(context, adapter, bridge.sidecar_result.encoder_name, nullptr);
                break;
            }
            if (!output.abort_and_confirm())
            {
                set_error(context, "Cannot safely retire failed hardware sequence staging file.");
                return LPB_RESULT_INTERNAL_ERROR;
            }
            hardware_failure = bridge.reason;
            log_encoder_adapter(context, adapter, nullptr, hardware_failure.data());
        }

        if (bridge.native_result != LPB_RESULT_OK)
        {
            static_cast<void>(abort_owned_output_and_report(context, output, bridge.reason.data()));
            return bridge.native_result;
        }

        if (!output.flush() || !output.ready_to_consume() ||
            !output.publish_registered_no_replace(context, LPB_ARTIFACT_MOTION_VIDEO, dest))
        {
            static_cast<void>(abort_owned_output_and_report(
                context, output, "Failed to publish encoded image sequence video atomically."));
            return LPB_RESULT_INTERNAL_ERROR;
        }

        if (out_result != nullptr && out_result->struct_size >= sizeof(lpb_edit_video_result_v1))
        {
            const uint32_t declared = out_result->struct_size;
            *out_result = {};
            out_result->struct_size = declared;
            out_result->api_version = 1U;
            out_result->width = bridge.sidecar_result.output_width;
            out_result->height = bridge.sidecar_result.output_height;
            out_result->has_audio = 0U;
            out_result->used_hardware = bridge.sidecar_result.used_hardware;
            out_result->video_frames = bridge.sidecar_result.video_frames;
            out_result->duration_us = bridge.sidecar_result.duration_us;
            std::memcpy(out_result->encoder_name, bridge.sidecar_result.encoder_name, sizeof(out_result->encoder_name) - 1U);
            out_result->encoder_name[sizeof(out_result->encoder_name) - 1U] = '\0';
        }
        return LPB_RESULT_OK;
    }
    catch (...)
    {
        set_error(context, "Encoding image sequence failed with an unexpected error.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
}

} // namespace lpb::media
