#include "media/video/video_internal.h"

#include "containers/heif_internal.h"
#include "media/heic_backend.h"
#include "media/jpeg_backend.h"
#include "media/jpeg_observation.h"

#include <cstdio>
#include <system_error>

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
        if (size32 < 8U)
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
        !output.publish_no_replace(dest))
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

} // namespace lpb::media
