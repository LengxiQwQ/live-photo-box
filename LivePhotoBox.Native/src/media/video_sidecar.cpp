
#include "video_sidecar_abi.h"
#include "video_stream_orientation.h"
#include "media/video_sei_preservation.h"

#ifndef NOMINMAX
#define NOMINMAX
#endif
#define WIN32_LEAN_AND_MEAN
#include <windows.h>

#ifndef LPB_VIDEO_SIDECAR_BUILD_VERSION
#error LPB_VIDEO_SIDECAR_BUILD_VERSION must come from the pinned build profile.
#endif

#include <algorithm>
#include <array>
#include <cstdint>
#include <climits>
#include <cstring>
#include <limits>
#include <iterator>
#include <memory>
#include <map>
#include <mutex>
#include <set>
#include <thread>
#include <string>
#include <unordered_map>
#include <utility>
#include <vector>
#include <cmath>


extern "C" {
#include <libavcodec/avcodec.h>
#include <libavformat/avformat.h>
#include <libavutil/display.h>
#include <libavutil/audio_fifo.h>
#include <libavutil/samplefmt.h>
#include <libavutil/error.h>
#include <libavutil/opt.h>
#include <libavutil/pixdesc.h>
#include <libavutil/mastering_display_metadata.h>
#include <libswscale/swscale.h>
#include <x265.h>
}

namespace {
using lpb::video::rotate_plane_cw;
using lpb::video::extract_stream_orientation;

constexpr int kIoBufferSize = 64 * 1024;
constexpr uint32_t kMebxCodecTag = static_cast<uint32_t>('m') |
    (static_cast<uint32_t>('e') << 8U) |
    (static_cast<uint32_t>('b') << 16U) |
    (static_cast<uint32_t>('x') << 24U);

AVRational compute_nominal_sidecar_frame_rate(AVFormatContext* input, AVStream* stream) noexcept
{
    const auto reduce_rate = [](int64_t num, int64_t den) noexcept -> AVRational {
        if (num <= 0 || den <= 0) return AVRational{30, 1};
        AVRational out{30, 1};
        static_cast<void>(av_reduce(&out.num, &out.den, num, den, INT_MAX));
        return (out.num > 0 && out.den > 0) ? out : AVRational{30, 1};
    };

    const AVRational guessed = (input != nullptr && stream != nullptr)
        ? av_guess_frame_rate(input, stream, nullptr)
        : AVRational{0, 1};
    const bool has_candidate = guessed.num > 0 && guessed.den > 0;
    const double candidate_fps = has_candidate ? av_q2d(guessed) : 0.0;
    const bool candidate_plausible = has_candidate && std::isfinite(candidate_fps) &&
        candidate_fps >= 1.0 && candidate_fps <= 240.0;

    double avg_fps = 0.0;
    if (stream != nullptr)
    {
        if (stream->avg_frame_rate.num > 0 && stream->avg_frame_rate.den > 0)
        {
            avg_fps = av_q2d(stream->avg_frame_rate);
        }
        else if (stream->nb_frames > 0 && stream->duration > 0 &&
                 stream->time_base.num > 0 && stream->time_base.den > 0)
        {
            const double dur_sec = static_cast<double>(stream->duration) * av_q2d(stream->time_base);
            if (std::isfinite(dur_sec) && dur_sec > 0.0)
                avg_fps = static_cast<double>(stream->nb_frames) / dur_sec;
        }
        else if (stream->nb_frames > 0 && input != nullptr && input->duration > 0)
        {
            const double dur_sec = static_cast<double>(input->duration) / static_cast<double>(AV_TIME_BASE);
            if (std::isfinite(dur_sec) && dur_sec > 0.0)
                avg_fps = static_cast<double>(stream->nb_frames) / dur_sec;
        }
    }

    if (!std::isfinite(avg_fps) || avg_fps <= 0.0)
    {
        return candidate_plausible ? reduce_rate(guessed.num, guessed.den) : AVRational{30, 1};
    }

    if (candidate_plausible)
    {
        const double tolerance = std::max(1.5, avg_fps * 0.10);
        if (std::fabs(candidate_fps - avg_fps) <= tolerance)
        {
            return reduce_rate(guessed.num, guessed.den);
        }
    }

    const double clamped = std::clamp(avg_fps, 1.0, 240.0);
    constexpr std::array<int, 8> standard_rates = {15, 24, 25, 30, 48, 50, 60, 120};
    int best_rate = 0;
    double best_rel_err = 0.05;
    for (const int rate : standard_rates)
    {
        const double rel_err = std::fabs(clamped - static_cast<double>(rate)) / static_cast<double>(rate);
        if (rel_err <= best_rel_err)
        {
            best_rel_err = rel_err;
            best_rate = rate;
        }
    }
    if (best_rate != 0)
        return AVRational{best_rate, 1};

    const double rounded_int = std::round(clamped);
    if (rounded_int >= 1.0 && rounded_int <= 240.0 && std::fabs(clamped - rounded_int) <= 0.02)
    {
        return AVRational{static_cast<int>(rounded_int), 1};
    }
    const long long scaled_ll = std::llround(clamped * 1000.0);
    const int64_t scaled = (scaled_ll > 0 && scaled_ll <= static_cast<long long>(INT_MAX))
        ? static_cast<int64_t>(scaled_ll)
        : 30000;
    return reduce_rate(scaled, 1000);
}

bool same_mastering(const AVMasteringDisplayMetadata& a, const AVMasteringDisplayMetadata& b) noexcept {
    if (a.has_primaries != b.has_primaries || a.has_luminance != b.has_luminance) return false;
    if (a.has_primaries) {
        for (size_t i = 0U; i < 3U; ++i) for (size_t j = 0U; j < 2U; ++j)
            if (av_cmp_q(a.display_primaries[i][j], b.display_primaries[i][j]) != 0) return false;
        for (size_t i = 0U; i < 2U; ++i) if (av_cmp_q(a.white_point[i], b.white_point[i]) != 0) return false;
    }
    return !a.has_luminance || (av_cmp_q(a.min_luminance, b.min_luminance) == 0 &&
        av_cmp_q(a.max_luminance, b.max_luminance) == 0);
}


bool rotate_frame(const AVFrame* src, AVFrame* dst, int rot_cw, unsigned int depth, uint32_t reflection)
{
    const auto* descriptor = av_pix_fmt_desc_get(static_cast<AVPixelFormat>(src->format));
    if (!descriptor || !(descriptor->flags & AV_PIX_FMT_FLAG_PLANAR) ||
        (descriptor->flags & (AV_PIX_FMT_FLAG_RGB | AV_PIX_FMT_FLAG_PAL | AV_PIX_FMT_FLAG_HWACCEL)) ||
        descriptor->nb_components != 3 || src->format != dst->format ||
        (rot_cw != 0 && rot_cw != 90 && rot_cw != 180 && rot_cw != 270)) return false;
    for (int p = 0; p < 3; ++p) {
        if (descriptor->comp[p].plane != p || !src->data[p] || !dst->data[p]) return false;
        const int w = p == 0 ? src->width : AV_CEIL_RSHIFT(src->width, descriptor->log2_chroma_w);
        const int h = p == 0 ? src->height : AV_CEIL_RSHIFT(src->height, descriptor->log2_chroma_h);
        const int dw = p == 0 ? dst->width : AV_CEIL_RSHIFT(dst->width, descriptor->log2_chroma_w);
        const int dh = p == 0 ? dst->height : AV_CEIL_RSHIFT(dst->height, descriptor->log2_chroma_h);
        const bool swap = rot_cw == 90 || rot_cw == 270;
        if (dw != (swap ? h : w) || dh != (swap ? w : h)) return false;
        const int unit = depth > 8U ? 2 : 1;
        if (descriptor->comp[p].step != unit || src->linesize[p] % unit || dst->linesize[p] % unit ||
            std::abs(int64_t(src->linesize[p])) < int64_t(w)*unit ||
            std::abs(int64_t(dst->linesize[p])) < int64_t(dw)*unit) return false;
        if (unit == 2) rotate_plane_cw(reinterpret_cast<const uint16_t*>(src->data[p]),src->linesize[p]/2,w,h,
            reinterpret_cast<uint16_t*>(dst->data[p]),dst->linesize[p]/2,rot_cw,reflection);
        else rotate_plane_cw(src->data[p],src->linesize[p],w,h,dst->data[p],dst->linesize[p],rot_cw,reflection);
    }
    return true;
}

bool frame_hdr_matches_container(const AVFrame* frame, const AVCodecParameters* source,
    bool hevc_target, const std::array<bool, 145>& seen_sei,
    std::span<const lpb::media::preserved_sei_message> current_metadata,
    bool hdr_to_sdr = false, bool allow_dovi_base_layer = false) noexcept {
    if ((frame->flags & AV_FRAME_FLAG_INTERLACED) != 0 || frame->repeat_pict != 0) return false;
    for (int i = 0; i < frame->nb_side_data; ++i) {
        const auto* side = frame->side_data[i];
        if (side->type == AV_FRAME_DATA_DOVI_METADATA || side->type == AV_FRAME_DATA_DOVI_RPU_BUFFER) {
            if (!allow_dovi_base_layer) return false;
            continue;
        }
        if (side->type == AV_FRAME_DATA_DYNAMIC_HDR_PLUS || side->type == AV_FRAME_DATA_DYNAMIC_HDR_VIVID) {
            if (hdr_to_sdr) continue;
            // Retain exact registered T.35 payload on its original picture.
            // H.264 is not an accepted dynamic-HDR delivery route here.
            if (!hevc_target || !std::any_of(current_metadata.begin(), current_metadata.end(), [&](const auto& item) {
                if (item.type != 4U || item.payload.empty()) return false;
                return side->type == AV_FRAME_DATA_DYNAMIC_HDR_VIVID ? item.payload[0] == 0x26U :
                    item.payload.size() >= 3U && item.payload[0] == 0xB5U && item.payload[1] == 0U && item.payload[2] == 0x3CU;
            })) return false;
            continue;
        }
        AVPacketSideDataType packet_type{};
        if (side->type == AV_FRAME_DATA_MASTERING_DISPLAY_METADATA) packet_type = AV_PKT_DATA_MASTERING_DISPLAY_METADATA;
        else if (side->type == AV_FRAME_DATA_CONTENT_LIGHT_LEVEL) packet_type = AV_PKT_DATA_CONTENT_LIGHT_LEVEL;
        else continue;
        if (hdr_to_sdr) continue;
        const auto* declared = av_packet_side_data_get(source->coded_side_data, source->nb_coded_side_data, packet_type);
        if (declared == nullptr) {
            if (!seen_sei[packet_type == AV_PKT_DATA_MASTERING_DISPLAY_METADATA ? 137U : 144U]) return false;
            continue;
        }
        if (packet_type == AV_PKT_DATA_MASTERING_DISPLAY_METADATA) {
            if (side->size < sizeof(AVMasteringDisplayMetadata) || declared->size < sizeof(AVMasteringDisplayMetadata) ||
                !same_mastering(*reinterpret_cast<const AVMasteringDisplayMetadata*>(side->data),
                    *reinterpret_cast<const AVMasteringDisplayMetadata*>(declared->data))) return false;
        } else {
            if (side->size < sizeof(AVContentLightMetadata) || declared->size < sizeof(AVContentLightMetadata)) return false;
            const auto& a = *reinterpret_cast<const AVContentLightMetadata*>(side->data);
            const auto& b = *reinterpret_cast<const AVContentLightMetadata*>(declared->data);
            if (a.MaxCLL != b.MaxCLL || a.MaxFALL != b.MaxFALL) return false;
        }
    }
    return true;
}

template<size_t Capacity>
void copy_fixed_string(char (&destination)[Capacity], const char* source) noexcept
{
    if (source == nullptr)
    {
        destination[0] = '\0';
        return;
    }

    const size_t copy_size = std::min(std::strlen(source), Capacity - 1U);
    std::memcpy(destination, source, copy_size);
    destination[copy_size] = '\0';
}

struct IoState
{
    const lpb_video_sidecar_io_v1* callbacks{};
};

using AvioContext = std::unique_ptr<AVIOContext, void(*)(AVIOContext*)>;
using InputFormat = std::unique_ptr<AVFormatContext, void(*)(AVFormatContext*)>;
using OutputFormat = std::unique_ptr<AVFormatContext, void(*)(AVFormatContext*)>;
using CodecContext = std::unique_ptr<AVCodecContext, void(*)(AVCodecContext*)>;
using Frame = std::unique_ptr<AVFrame, void(*)(AVFrame*)>;
using Packet = std::unique_ptr<AVPacket, void(*)(AVPacket*)>;
using ScaleContext = std::unique_ptr<SwsContext, void(*)(SwsContext*)>;

void free_avio(AVIOContext* value) noexcept
{
    if (value != nullptr)
    {
        // avio_alloc_context takes a caller-owned buffer; libavformat may
        // replace it, so free the current buffer, not the original pointer.
        av_freep(&value->buffer);
        avio_context_free(&value);
    }
}

void close_input(AVFormatContext* value) noexcept
{
    if (value != nullptr)
    {
        avformat_close_input(&value);
    }
}

void free_output(AVFormatContext* value) noexcept
{
    if (value != nullptr)
    {
        avformat_free_context(value);
    }
}

void free_codec(AVCodecContext* value) noexcept
{
    if (value != nullptr)
    {
        avcodec_free_context(&value);
    }
}

void free_frame(AVFrame* value) noexcept
{
    if (value != nullptr)
    {
        av_frame_free(&value);
    }
}

void free_packet(AVPacket* value) noexcept
{
    if (value != nullptr)
    {
        av_packet_free(&value);
    }
}

void free_scale(SwsContext* value) noexcept
{
    if (value != nullptr)
    {
        sws_freeContext(value);
    }
}

bool query_cancelled(const lpb_video_sidecar_io_v1* io, bool& cancelled) noexcept
{
    cancelled = false;
    if (io == nullptr || io->is_cancelled == nullptr)
    {
        return false;
    }

    uint32_t value = 0;
    try
    {
        if (io->is_cancelled(io->cancellation_context, &value) != LPB_VIDEO_SIDECAR_IO_OK)
        {
            return false;
        }
    }
    catch (...)
    {
        return false;
    }
    cancelled = value != 0;
    return true;
}

int read_input(void* opaque, uint8_t* destination, int capacity) noexcept
{
    auto* state = static_cast<IoState*>(opaque);
    if (state == nullptr || state->callbacks == nullptr || destination == nullptr || capacity <= 0)
    {
        return AVERROR(EINVAL);
    }

    bool cancelled = false;
    if (!query_cancelled(state->callbacks, cancelled))
    {
        return AVERROR(EIO);
    }
    if (cancelled)
    {
        return AVERROR_EXIT;
    }

    uint32_t bytes_read = 0;
    int32_t callback_status = LPB_VIDEO_SIDECAR_IO_ERROR;
    try
    {
        callback_status = state->callbacks->input_read(
            state->callbacks->input_context,
            destination,
            static_cast<uint32_t>(capacity),
            &bytes_read);
    }
    catch (...)
    {
        return AVERROR(EIO);
    }

    if (callback_status == LPB_VIDEO_SIDECAR_IO_EOF)
    {
        return AVERROR_EOF;
    }
    if (callback_status == LPB_VIDEO_SIDECAR_IO_CANCELLED)
    {
        return AVERROR_EXIT;
    }
    if (callback_status != LPB_VIDEO_SIDECAR_IO_OK || bytes_read > static_cast<uint32_t>(capacity))
    {
        return AVERROR(EIO);
    }
    return bytes_read == 0 ? AVERROR_EOF : static_cast<int>(bytes_read);
}

int64_t seek_input(void* opaque, int64_t offset, int whence) noexcept
{
    auto* state = static_cast<IoState*>(opaque);
    if (state == nullptr || state->callbacks == nullptr)
    {
        return AVERROR(EINVAL);
    }

    bool cancelled = false;
    if (!query_cancelled(state->callbacks, cancelled))
    {
        return AVERROR(EIO);
    }
    if (cancelled)
    {
        return AVERROR_EXIT;
    }

    if ((whence & AVSEEK_SIZE) != 0)
    {
        uint64_t size = 0;
        try
        {
            if (state->callbacks->input_size(state->callbacks->input_context, &size) != LPB_VIDEO_SIDECAR_IO_OK ||
                size > static_cast<uint64_t>((std::numeric_limits<int64_t>::max)()))
            {
                return AVERROR(EIO);
            }
        }
        catch (...)
        {
            return AVERROR(EIO);
        }
        return static_cast<int64_t>(size);
    }

    int64_t position = -1;
    int32_t callback_status = LPB_VIDEO_SIDECAR_IO_ERROR;
    try
    {
        callback_status = state->callbacks->input_seek(
            state->callbacks->input_context,
            offset,
            whence & ~AVSEEK_FORCE,
            &position);
    }
    catch (...)
    {
        return AVERROR(EIO);
    }
    return callback_status == LPB_VIDEO_SIDECAR_IO_OK && position >= 0
        ? position
        : AVERROR(EIO);
}

int write_output(void* opaque, const uint8_t* source, int size) noexcept
{
    auto* state = static_cast<IoState*>(opaque);
    if (state == nullptr || state->callbacks == nullptr || source == nullptr || size < 0)
    {
        return AVERROR(EINVAL);
    }

    bool cancelled = false;
    if (!query_cancelled(state->callbacks, cancelled))
    {
        return AVERROR(EIO);
    }
    if (cancelled)
    {
        return AVERROR_EXIT;
    }

    uint32_t bytes_written = 0;
    int32_t callback_status = LPB_VIDEO_SIDECAR_IO_ERROR;
    try
    {
        callback_status = state->callbacks->output_write(
            state->callbacks->output_context,
            source,
            static_cast<uint32_t>(size),
            &bytes_written);
    }
    catch (...)
    {
        return AVERROR(EIO);
    }
    return callback_status == LPB_VIDEO_SIDECAR_IO_OK && bytes_written == static_cast<uint32_t>(size)
        ? size
        : AVERROR(EIO);
}

int64_t seek_output(void* opaque, int64_t offset, int whence) noexcept
{
    auto* state = static_cast<IoState*>(opaque);
    if (state == nullptr || state->callbacks == nullptr)
    {
        return AVERROR(EINVAL);
    }

    bool cancelled = false;
    if (!query_cancelled(state->callbacks, cancelled))
    {
        return AVERROR(EIO);
    }
    if (cancelled)
    {
        return AVERROR_EXIT;
    }

    if ((whence & AVSEEK_SIZE) != 0)
    {
        uint64_t size = 0;
        try
        {
            if (state->callbacks->output_size(state->callbacks->output_context, &size) != LPB_VIDEO_SIDECAR_IO_OK ||
                size > static_cast<uint64_t>((std::numeric_limits<int64_t>::max)()))
            {
                return AVERROR(EIO);
            }
        }
        catch (...)
        {
            return AVERROR(EIO);
        }
        return static_cast<int64_t>(size);
    }

    int64_t position = -1;
    int32_t callback_status = LPB_VIDEO_SIDECAR_IO_ERROR;
    try
    {
        callback_status = state->callbacks->output_seek(
            state->callbacks->output_context,
            offset,
            whence & ~AVSEEK_FORCE,
            &position);
    }
    catch (...)
    {
        return AVERROR(EIO);
    }
    return callback_status == LPB_VIDEO_SIDECAR_IO_OK && position >= 0
        ? position
        : AVERROR(EIO);
}

AvioContext create_input_io(IoState* state)
{
    auto* buffer = static_cast<unsigned char*>(av_malloc(kIoBufferSize));
    if (buffer == nullptr)
    {
        return AvioContext(nullptr, free_avio);
    }
    AVIOContext* context = avio_alloc_context(buffer, kIoBufferSize, 0, state, read_input, nullptr, seek_input);
    if (context == nullptr)
    {
        av_free(buffer);
    }
    return AvioContext(context, free_avio);
}

AvioContext create_output_io(IoState* state)
{
    auto* buffer = static_cast<unsigned char*>(av_malloc(kIoBufferSize));
    if (buffer == nullptr)
    {
        return AvioContext(nullptr, free_avio);
    }
    AVIOContext* context = avio_alloc_context(buffer, kIoBufferSize, 1, state, nullptr, write_output, seek_output);
    if (context == nullptr)
    {
        av_free(buffer);
        return AvioContext(nullptr, free_avio);
    }
    context->seekable = AVIO_SEEKABLE_NORMAL;
    return AvioContext(context, free_avio);
}

bool encoder_supports_pixel_format(const AVCodec* encoder, AVPixelFormat format) noexcept
{
    const void* configurations = nullptr;
    int count = 0;
    if (encoder == nullptr || avcodec_get_supported_config(
        nullptr, encoder, AV_CODEC_CONFIG_PIX_FORMAT, 0, &configurations, &count) < 0 || configurations == nullptr)
    {
        return false;
    }

    const auto* formats = static_cast<const AVPixelFormat*>(configurations);
    for (int index = 0; index < count; ++index)
    {
        if (formats[index] == format)
        {
            return true;
        }
    }
    return false;
}

unsigned int pixel_depth(AVPixelFormat format) noexcept
{
    const AVPixFmtDescriptor* descriptor = av_pix_fmt_desc_get(format);
    return descriptor != nullptr ? static_cast<unsigned int>(descriptor->comp[0].depth) : 0U;
}

const char* encoder_name_for(uint32_t target_codec) noexcept
{
    switch (target_codec)
    {
    case LPB_VIDEO_SIDECAR_CODEC_COPY:
        return "copy";
    case LPB_VIDEO_SIDECAR_CODEC_H264:
        return "libx264";
    case LPB_VIDEO_SIDECAR_CODEC_HEVC:
        return "libx265";
    default:
        return nullptr;
    }
}

enum class EncoderBackendKind
{
    Software,
    Nvenc,
    MediaFoundationHw
};

struct EncoderCandidate
{
    const char* name;
    EncoderBackendKind kind;
    AVPixelFormat pix_fmt;
};

template <typename Extended, typename Base>
const lpb_video_sidecar_adapter_v1* get_encoder_adapter(const Base* request) noexcept
{
    return request != nullptr && request->struct_size >= sizeof(Extended)
        ? &reinterpret_cast<const Extended*>(request)->adapter : nullptr;
}

int find_cuda_device(uint64_t luid) noexcept
{
    HMODULE cuda = LoadLibraryExW(L"nvcuda.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
    if (cuda == nullptr)
        return -1;

    using Init = int (WINAPI*)(unsigned);
    using DeviceCount = int (WINAPI*)(int*);
    using DeviceAt = int (WINAPI*)(int*, int);
    using DeviceLuid = int (WINAPI*)(char*, unsigned*, int);
    auto init = reinterpret_cast<Init>(GetProcAddress(cuda, "cuInit"));
    auto count_devices = reinterpret_cast<DeviceCount>(GetProcAddress(cuda, "cuDeviceGetCount"));
    auto get_device = reinterpret_cast<DeviceAt>(GetProcAddress(cuda, "cuDeviceGet"));
    auto get_luid = reinterpret_cast<DeviceLuid>(GetProcAddress(cuda, "cuDeviceGetLuid"));

    int match = -1;
    int count = 0;
    if (init && count_devices && get_device && get_luid && !init(0U) && !count_devices(&count)) {
        for (int i = 0; i < count; ++i) {
            int device = 0;
            unsigned node_mask = 0U;
            uint64_t actual = 0U;
            if (!get_device(&device, i) && !get_luid(reinterpret_cast<char*>(&actual), &node_mask, device) &&
                actual == luid) {
                match = i;
                break;
            }
        }
    }
    FreeLibrary(cuda);
    return match;
}

int bind_encoder_device(AVCodecContext* codec, EncoderBackendKind kind,
    const lpb_video_sidecar_adapter_v1* adapter, AVDictionary** options) noexcept
{
    if (adapter == nullptr)
        return 0;
    if (adapter->luid == 0U || adapter->reserved != 0U)
        return AVERROR(EINVAL);

    if (kind == EncoderBackendKind::MediaFoundationHw) {
        if (av_opt_find(codec->priv_data, "adapter_luid", nullptr, 0, 0) == nullptr)
            return AVERROR(ENOSYS);
        int64_t luid{};
        std::memcpy(&luid, &adapter->luid, sizeof(luid));
        return av_dict_set_int(options, "adapter_luid", luid, 0);
    }
    if (kind != EncoderBackendKind::Nvenc)
        return AVERROR(EINVAL);

    // NVENC receives CPU-backed frames. Bind its CUDA session to the matching
    // adapter instead of using a Direct3D session for those frames.
    const int index = find_cuda_device(adapter->luid);
    return index < 0 ? AVERROR(ENODEV) : av_dict_set_int(options, "gpu", index, 0);
}

struct HardwareProbeCache
{
    std::mutex mutex;
    bool probed{false};
    uint32_t compiled_flags{0U};
    uint32_t available_flags{0U};
};

HardwareProbeCache& hardware_probe_cache() noexcept
{
    static HardwareProbeCache cache;
    return cache;
}

bool probe_single_hardware_encoder(const char* name, EncoderBackendKind kind) noexcept
{
    const AVCodec* codec = avcodec_find_encoder_by_name(name);
    if (codec == nullptr)
    {
        return false;
    }
    CodecContext ctx(avcodec_alloc_context3(codec), free_codec);
    if (!ctx)
    {
        return false;
    }
    ctx->codec_type = AVMEDIA_TYPE_VIDEO;
    ctx->codec_id = codec->id;
    ctx->width = 256;
    ctx->height = 256;
    ctx->time_base = AVRational{1, 30};
    ctx->framerate = AVRational{30, 1};
    ctx->gop_size = 30;
    ctx->max_b_frames = 0;
    ctx->bit_rate = 0;
    ctx->pix_fmt = kind == EncoderBackendKind::Nvenc ? AV_PIX_FMT_YUV420P : AV_PIX_FMT_NV12;
    AVDictionary* opts = nullptr;
    if (kind == EncoderBackendKind::Nvenc)
    {
        (void)av_dict_set(&opts, "preset", "p4", 0);
        (void)av_dict_set(&opts, "rc", "vbr", 0);
        (void)av_dict_set_int(&opts, "cq", 23, 0);
    }
    else
    {
        (void)av_dict_set(&opts, "hw_encoding", "1", 0);
        (void)av_dict_set(&opts, "rate_control", "quality", 0);
        (void)av_dict_set_int(&opts, "quality", 75, 0);
    }
    const int open_res = avcodec_open2(ctx.get(), codec, &opts);
    av_dict_free(&opts);
    return open_res >= 0;
}

void probe_hardware_encoders_cached(uint32_t& compiled_flags, uint32_t& available_flags) noexcept
{
    auto& cache = hardware_probe_cache();
    std::scoped_lock lock(cache.mutex);
    if (!cache.probed)
    {
        uint32_t compiled = 0U;
        uint32_t available = 0U;
        struct ProbeSpec
        {
            const char* name;
            EncoderBackendKind kind;
            uint32_t flag;
        };
        constexpr ProbeSpec specs[] = {
            {"h264_nvenc", EncoderBackendKind::Nvenc, LPB_VIDEO_SIDECAR_HW_H264_NVENC},
            {"hevc_nvenc", EncoderBackendKind::Nvenc, LPB_VIDEO_SIDECAR_HW_HEVC_NVENC},
            {"h264_mf", EncoderBackendKind::MediaFoundationHw, LPB_VIDEO_SIDECAR_HW_H264_MF},
            {"hevc_mf", EncoderBackendKind::MediaFoundationHw, LPB_VIDEO_SIDECAR_HW_HEVC_MF},
        };
        for (const auto& spec : specs)
        {
            if (avcodec_find_encoder_by_name(spec.name) != nullptr)
            {
                compiled |= spec.flag;
                if (probe_single_hardware_encoder(spec.name, spec.kind))
                {
                    available |= spec.flag;
                }
            }
        }
        cache.compiled_flags = compiled;
        cache.available_flags = available;
        cache.probed = true;
    }
    compiled_flags = cache.compiled_flags;
    available_flags = cache.available_flags;
}

int sws_cs_from_av(int colorspace) noexcept
{
    if (colorspace == AVCOL_SPC_BT709) return SWS_CS_ITU709;
    if (colorspace == AVCOL_SPC_BT2020_NCL || colorspace == AVCOL_SPC_BT2020_CL) return SWS_CS_BT2020;
    if (colorspace == AVCOL_SPC_SMPTE240M) return SWS_CS_SMPTE240M;
    if (colorspace == AVCOL_SPC_FCC) return SWS_CS_FCC;
    return SWS_CS_ITU601;
}

bool apply_sws_colorspace_src_dst(
    SwsContext* ctx,
    int src_colorspace,
    int src_color_range,
    int dst_colorspace,
    int dst_color_range) noexcept
{
    const int* src_coeff = sws_getCoefficients(sws_cs_from_av(src_colorspace));
    const int* dst_coeff = sws_getCoefficients(sws_cs_from_av(dst_colorspace));
    const int src_full = src_color_range == AVCOL_RANGE_JPEG ? 1 : 0;
    const int dst_full = dst_color_range == AVCOL_RANGE_JPEG ? 1 : 0;
    return sws_setColorspaceDetails(ctx, src_coeff, src_full,
        dst_coeff, dst_full, 0, 1 << 16, 1 << 16) >= 0;
}

bool apply_sws_colorspace(SwsContext* ctx, int colorspace, int color_range) noexcept
{
    return apply_sws_colorspace_src_dst(ctx, colorspace, color_range, colorspace, color_range);
}

bool is_usable_audio_stream(const AVStream* st) noexcept
{
    if (!st || !st->codecpar || st->codecpar->codec_type != AVMEDIA_TYPE_AUDIO)
        return false;
    if (st->codecpar->codec_id == AV_CODEC_ID_NONE)
        return false;
    if (st->time_base.num <= 0 || st->time_base.den <= 0)
        return false;
    if (st->codecpar->sample_rate <= 0 || st->codecpar->ch_layout.nb_channels <= 0)
        return false;
    return avcodec_find_decoder(st->codecpar->codec_id) != nullptr;
}

int32_t map_error(int error, lpb_video_sidecar_result_v1* result) noexcept
{
    if (result != nullptr)
    {
        result->library_error = error;
    }
    if (error == AVERROR_EXIT)
    {
        return LPB_VIDEO_SIDECAR_CANCELLED;
    }
    if (error == AVERROR_DECODER_NOT_FOUND || error == AVERROR_ENCODER_NOT_FOUND || error == AVERROR(EINVAL))
    {
        return LPB_VIDEO_SIDECAR_UNSUPPORTED;
    }
    return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
}

bool check_cancelled(const lpb_video_sidecar_io_v1* io, lpb_video_sidecar_result_v1* result) noexcept
{
    bool cancelled = false;
    if (!query_cancelled(io, cancelled))
    {
        if (result != nullptr)
        {
            result->library_error = AVERROR(EIO);
            result->status = LPB_VIDEO_SIDECAR_IO_FAILURE;
        }
        return true;
    }
    if (cancelled && result != nullptr)
    {
        result->library_error = AVERROR_EXIT;
        result->status = LPB_VIDEO_SIDECAR_CANCELLED;
    }
    return cancelled;
}

using PendingSei = std::map<int64_t, std::vector<lpb::media::preserved_sei_message>>;

// Strip encoder-generated progressive pic_timing SEI (payloadType=1, emitted by h264_nvenc/hevc_nvenc)
// from newly encoded Annex-B access units so subsequent Native preservation validation & re-editing
// never reject our own hardware-encoded outputs.
void strip_encoder_pic_timing_sei_annexb(AVPacket* packet, bool is_hevc) noexcept
{
    if (!packet || !packet->data || packet->size < 6)
        return;

    const uint8_t* data = packet->data;
    const size_t size = static_cast<size_t>(packet->size);

    auto find_start_code = [&](size_t from, size_t& sc_len) noexcept -> size_t {
        for (size_t i = from; i + 3U <= size; ++i)
        {
            if (data[i] == 0U && data[i + 1U] == 0U)
            {
                if (data[i + 2U] == 1U)
                {
                    sc_len = 3U;
                    return i;
                }
                if (i + 4U <= size && data[i + 2U] == 0U && data[i + 3U] == 1U)
                {
                    sc_len = 4U;
                    return i;
                }
            }
        }
        sc_len = 0U;
        return size;
    };

    size_t sc_len = 0U;
    size_t pos = find_start_code(0U, sc_len);
    if (pos != 0U || sc_len == 0U)
        return;

    std::vector<uint8_t> rebuilt;
    bool stripped_any = false;
    const size_t nal_hdr_len = is_hevc ? 2U : 1U;

    while (pos < size)
    {
        const size_t nal_data_start = pos + sc_len;
        size_t next_sc_len = 0U;
        const size_t next_pos = find_start_code(nal_data_start, next_sc_len);
        const size_t nal_len = next_pos - nal_data_start;

        bool handled_sei = false;
        if (nal_len > nal_hdr_len)
        {
            const uint8_t b0 = data[nal_data_start];
            const unsigned nal_type = is_hevc ? ((b0 >> 1U) & 0x3FU) : (b0 & 0x1FU);
            const bool is_sei = is_hevc ? (nal_type == 39U) : (nal_type == 6U);
            if (is_sei)
            {
                // Unescape RBSP (remove 00 00 03 emulation prevention bytes)
                std::vector<uint8_t> rbsp;
                rbsp.reserve(nal_len - nal_hdr_len);
                unsigned zeros = 0U;
                bool valid_rbsp = true;
                for (size_t i = nal_data_start + nal_hdr_len; i < next_pos; ++i)
                {
                    const uint8_t byte = data[i];
                    if (zeros >= 2U && byte == 3U)
                    {
                        zeros = 0U;
                        continue;
                    }
                    rbsp.push_back(byte);
                    zeros = (byte == 0U) ? (zeros + 1U) : 0U;
                }

                // Parse SEI payload list
                struct SeiMsg { uint32_t type; size_t offset; size_t len; };
                std::vector<SeiMsg> kept;
                bool has_pic_timing = false;
                size_t p = 0U;
                while (p < rbsp.size())
                {
                    if (rbsp.size() - p == 1U && rbsp[p] == 0x80U)
                    {
                        ++p;
                        break;
                    }
                    uint32_t ptype = 0U, psize = 0U;
                    for (uint32_t* val : {&ptype, &psize})
                    {
                        uint8_t b = 0U;
                        do
                        {
                            if (p >= rbsp.size() || *val > UINT32_MAX - 255U) { valid_rbsp = false; break; }
                            b = rbsp[p++];
                            *val += b;
                        } while (b == 255U);
                        if (!valid_rbsp) break;
                    }
                    if (!valid_rbsp || psize >= rbsp.size() - p)
                    {
                        valid_rbsp = false;
                        break;
                    }
                    if (ptype == 1U)
                    {
                        has_pic_timing = true;
                    }
                    else
                    {
                        kept.push_back({ptype, p, psize});
                    }
                    p += psize;
                }

                if (valid_rbsp && has_pic_timing)
                {
                    if (!stripped_any)
                    {
                        rebuilt.reserve(size);
                        rebuilt.insert(rebuilt.end(), data, data + pos);
                        stripped_any = true;
                    }
                    handled_sei = true;
                    if (!kept.empty())
                    {
                        std::vector<uint8_t> new_rbsp;
                        auto write_255 = [&](uint32_t v) {
                            while (v >= 255U) { new_rbsp.push_back(255U); v -= 255U; }
                            new_rbsp.push_back(static_cast<uint8_t>(v));
                        };
                        for (const auto& m : kept)
                        {
                            write_255(m.type);
                            write_255(static_cast<uint32_t>(m.len));
                            new_rbsp.insert(new_rbsp.end(), rbsp.begin() + m.offset, rbsp.begin() + m.offset + m.len);
                        }
                        new_rbsp.push_back(0x80U);
                        rebuilt.insert(rebuilt.end(), data + pos, data + nal_data_start + nal_hdr_len);
                        unsigned out_z = 0U;
                        for (uint8_t b : new_rbsp)
                        {
                            if (out_z >= 2U && b <= 3U) { rebuilt.push_back(3U); out_z = 0U; }
                            rebuilt.push_back(b);
                            out_z = (b == 0U) ? (out_z + 1U) : 0U;
                        }
                    }
                }
            }
        }

        if (!handled_sei && stripped_any)
        {
            rebuilt.insert(rebuilt.end(), data + pos, data + next_pos);
        }

        pos = next_pos;
        sc_len = next_sc_len;
    }

    if (stripped_any && !rebuilt.empty() && rebuilt.size() <= size && av_packet_make_writable(packet) == 0)
    {
        std::memcpy(packet->data, rebuilt.data(), rebuilt.size());
        av_shrink_packet(packet, static_cast<int>(rebuilt.size()));
    }
}

int write_encoded_packets(AVCodecContext* encoder, AVFormatContext* output, AVStream* output_stream,
    uint64_t& packet_count, PendingSei& metadata)
{
    Packet packet(av_packet_alloc(), free_packet);
    if (!packet)
    {
        return AVERROR(ENOMEM);
    }

    int result = 0;
    while ((result = avcodec_receive_packet(encoder, packet.get())) >= 0)
    {
        strip_encoder_pic_timing_sei_annexb(packet.get(), encoder->codec_id == AV_CODEC_ID_HEVC);
        const auto found = metadata.find(packet->pts);
        if (found != metadata.end()) {
            std::vector<uint8_t> nal;
            if (!lpb::media::make_preserved_sei_nal(found->second, encoder->codec_id == AV_CODEC_ID_HEVC, nal) ||
                packet->size < 4 || packet->data[0] != 0U || packet->data[1] != 0U ||
                !((packet->data[2] == 1U) || (packet->data[2] == 0U && packet->data[3] == 1U)) ||
                packet->size > INT_MAX - 4 || nal.size() > static_cast<size_t>(INT_MAX - packet->size - 4)) return AVERROR_INVALIDDATA;
            const int prefix_size = static_cast<int>(nal.size() + 4U);
            const int old_size = packet->size;
            const int grow = av_grow_packet(packet.get(), prefix_size);
            if (grow < 0) return grow;
            std::memmove(packet->data + prefix_size, packet->data, static_cast<size_t>(old_size));
            packet->data[0] = 0U;packet->data[1] = 0U;packet->data[2] = 0U;packet->data[3] = 1U;
            std::memcpy(packet->data + 4U, nal.data(), nal.size());
            metadata.erase(found);
        }
        av_packet_rescale_ts(packet.get(), encoder->time_base, output_stream->time_base);
        packet->stream_index = output_stream->index;
        const int write_result = av_interleaved_write_frame(output, packet.get());
        av_packet_unref(packet.get());
        if (write_result < 0)
        {
            return write_result;
        }
        ++packet_count;
    }
    return result == AVERROR(EAGAIN) || result == AVERROR_EOF ? 0 : result;
}

int encode_frame(AVCodecContext* encoder, AVFormatContext* output, AVStream* output_stream,
    AVFrame* frame, uint64_t& packet_count, PendingSei& metadata)
{
    int result = avcodec_send_frame(encoder, frame);
    if (result == AVERROR(EAGAIN))
    {
        result = write_encoded_packets(encoder, output, output_stream, packet_count, metadata);
        if (result < 0)
        {
            return result;
        }
        result = avcodec_send_frame(encoder, frame);
    }
    if (result < 0)
    {
        return result;
    }
    return write_encoded_packets(encoder, output, output_stream, packet_count, metadata);
}

// PCM16/24 to the built-in AAC encoder. No resampling or channel remix is
// performed: sample rate, channel layout and the source timeline stay bound.
struct PcmAacPipeline {
    CodecContext decoder{nullptr,free_codec}, encoder{nullptr,free_codec};
    Frame decoded{nullptr,free_frame};
    std::unique_ptr<AVAudioFifo,void(*)(AVAudioFifo*)> fifo{nullptr,av_audio_fifo_free};
    AVStream* source{}; AVStream* destination{}; AVFormatContext* output{};
    uint64_t* packet_count{};int64_t next_input{AV_NOPTS_VALUE},next_output{AV_NOPTS_VALUE};

    int open(AVStream* in,AVStream* out,AVFormatContext* mux,uint64_t& packets) {
        source=in;destination=out;output=mux;packet_count=&packets;
        if(!in || !in->codecpar || in->time_base.num<=0 || in->time_base.den<=0 ||
           (in->codecpar->codec_id!=AV_CODEC_ID_PCM_S16LE && in->codecpar->codec_id!=AV_CODEC_ID_PCM_S24LE) ||
           in->codecpar->sample_rate<=0 || !av_channel_layout_check(&in->codecpar->ch_layout) ||
           in->codecpar->ch_layout.nb_channels<1 || in->codecpar->ch_layout.nb_channels>8) return AVERROR(ENOSYS);
        const AVCodec* dec=avcodec_find_decoder(in->codecpar->codec_id);
        const AVCodec* enc=avcodec_find_encoder_by_name("aac");
        if(!dec||!enc)return AVERROR(ENOSYS);
        decoder.reset(avcodec_alloc_context3(dec));encoder.reset(avcodec_alloc_context3(enc));decoded.reset(av_frame_alloc());
        if(!decoder||!encoder||!decoded)return AVERROR(ENOMEM);
        int r=avcodec_parameters_to_context(decoder.get(),in->codecpar);if(r<0)return r;
        // PCM files commonly specify only mono/stereo channel count. AAC
        // requires the corresponding named layout; no channel reorder/remix.
        if(decoder->ch_layout.order==AV_CHANNEL_ORDER_UNSPEC) {
            const int count=decoder->ch_layout.nb_channels;if(count>2)return AVERROR(ENOSYS);
            av_channel_layout_uninit(&decoder->ch_layout);av_channel_layout_default(&decoder->ch_layout,count);
        }
        decoder->pkt_timebase=in->time_base;
        if((r=avcodec_open2(decoder.get(),dec,nullptr))<0)return r;
        encoder->sample_rate=in->codecpar->sample_rate;encoder->sample_fmt=AV_SAMPLE_FMT_FLTP;
        encoder->time_base={1,encoder->sample_rate};encoder->bit_rate=static_cast<int64_t>(128000)*in->codecpar->ch_layout.nb_channels;
        if((r=av_channel_layout_copy(&encoder->ch_layout,&decoder->ch_layout))<0)return r;
        if((mux->oformat->flags&AVFMT_GLOBALHEADER)!=0)encoder->flags|=AV_CODEC_FLAG_GLOBAL_HEADER;
        if((r=avcodec_open2(encoder.get(),enc,nullptr))<0)return r;
        if(encoder->sample_rate!=in->codecpar->sample_rate || encoder->sample_fmt!=AV_SAMPLE_FMT_FLTP ||
           av_channel_layout_compare(&encoder->ch_layout,&decoder->ch_layout)!=0 || encoder->frame_size<=0 ||
           (enc->capabilities&AV_CODEC_CAP_SMALL_LAST_FRAME)==0)return AVERROR(ENOSYS);
        if((r=avcodec_parameters_from_context(out->codecpar,encoder.get()))<0)return r;
        out->codecpar->codec_tag=0;out->time_base=encoder->time_base;
        fifo.reset(av_audio_fifo_alloc(AV_SAMPLE_FMT_FLTP,encoder->ch_layout.nb_channels,1));
        return fifo?0:AVERROR(ENOMEM);
    }
    int packets() {
        Packet pkt(av_packet_alloc(),free_packet);if(!pkt)return AVERROR(ENOMEM);
        int r=0;
        while((r=avcodec_receive_packet(encoder.get(),pkt.get()))>=0) {
            av_packet_rescale_ts(pkt.get(),encoder->time_base,destination->time_base);
            pkt->stream_index=destination->index;pkt->pos=-1;
            const int written=av_interleaved_write_frame(output,pkt.get());av_packet_unref(pkt.get());
            if(written<0)return written;++*packet_count;
        }
        return r==AVERROR(EAGAIN)||r==AVERROR_EOF?0:r;
    }
    int send(AVFrame* frame) {
        int r=avcodec_send_frame(encoder.get(),frame);
        if(r==AVERROR(EAGAIN)){if((r=packets())<0)return r;r=avcodec_send_frame(encoder.get(),frame);}
        if(r<0&&r!=AVERROR_EOF)return r;return packets();
    }
    int emit(bool final) {
        const int frame_size=encoder->frame_size;
        while(av_audio_fifo_size(fifo.get())>=frame_size || (final&&av_audio_fifo_size(fifo.get())>0)) {
            const int n=std::min(frame_size,av_audio_fifo_size(fifo.get()));
            Frame frame(av_frame_alloc(),free_frame);if(!frame)return AVERROR(ENOMEM);
            frame->format=encoder->sample_fmt;frame->sample_rate=encoder->sample_rate;frame->nb_samples=n;
            int r=av_channel_layout_copy(&frame->ch_layout,&encoder->ch_layout);if(r<0)return r;
            if((r=av_frame_get_buffer(frame.get(),0))<0)return r;
            if(av_audio_fifo_read(fifo.get(),reinterpret_cast<void**>(frame->extended_data),n)!=n)return AVERROR_INVALIDDATA;
            if(next_output==AV_NOPTS_VALUE||next_output>INT64_MAX-n)return AVERROR_INVALIDDATA;
            frame->pts=next_output;frame->duration=n;next_output+=n;
            if((r=send(frame.get()))<0)return r;
        }
        return 0;
    }
    int add_frame(const AVFrame* frame) {
        if(!frame || frame->nb_samples<=0 || frame->sample_rate!=encoder->sample_rate ||
           av_channel_layout_compare(&frame->ch_layout,&encoder->ch_layout)!=0)return AVERROR_INVALIDDATA;
        const AVSampleFormat fmt=static_cast<AVSampleFormat>(frame->format);
        const AVSampleFormat packed=av_get_packed_sample_fmt(fmt);
        if((packed!=AV_SAMPLE_FMT_S16 && packed!=AV_SAMPLE_FMT_S32) || !frame->extended_data)return AVERROR(ENOSYS);
        const int64_t pts=frame->pts!=AV_NOPTS_VALUE?frame->pts:frame->best_effort_timestamp;
        if(pts==AV_NOPTS_VALUE)return AVERROR_INVALIDDATA;
        const int64_t time=av_rescale_q(pts,source->time_base,encoder->time_base);
        if(next_input==AV_NOPTS_VALUE){next_input=time;next_output=time;}
        if(time<next_input-1 || time>next_input+1 || next_input>INT64_MAX-frame->nb_samples)return AVERROR_INVALIDDATA;
        next_input+=frame->nb_samples;
        Frame planar(av_frame_alloc(),free_frame);if(!planar)return AVERROR(ENOMEM);
        planar->format=AV_SAMPLE_FMT_FLTP;planar->sample_rate=encoder->sample_rate;planar->nb_samples=frame->nb_samples;
        int r=av_channel_layout_copy(&planar->ch_layout,&encoder->ch_layout);if(r<0)return r;
        if((r=av_frame_get_buffer(planar.get(),0))<0)return r;
        const int channels=encoder->ch_layout.nb_channels;const bool split=av_sample_fmt_is_planar(fmt)!=0;
        for(int ch=0;ch<channels;++ch) {
            const uint8_t* in=frame->extended_data[split?ch:0];if(!in)return AVERROR_INVALIDDATA;
            float* dest=reinterpret_cast<float*>(planar->extended_data[ch]);
            for(int i=0;i<frame->nb_samples;++i) {
                const size_t index=split?static_cast<size_t>(i):static_cast<size_t>(i)*channels+ch;
                if(packed==AV_SAMPLE_FMT_S16){int16_t sample;std::memcpy(&sample,in+index*sizeof(sample),sizeof(sample));dest[i]=static_cast<float>(sample)/32768.0f;}
                else {int32_t sample;std::memcpy(&sample,in+index*sizeof(sample),sizeof(sample));dest[i]=static_cast<float>(static_cast<double>(sample)/2147483648.0);}
            }
        }
        if(frame->nb_samples>INT_MAX-av_audio_fifo_size(fifo.get()) ||
           (r=av_audio_fifo_realloc(fifo.get(),av_audio_fifo_size(fifo.get())+frame->nb_samples))<0)return r<0?r:AVERROR(ENOMEM);
        if(av_audio_fifo_write(fifo.get(),reinterpret_cast<void**>(planar->extended_data),frame->nb_samples)!=frame->nb_samples)return AVERROR(ENOMEM);
        return emit(false);
    }
    int receive() {
        int r=0;while((r=avcodec_receive_frame(decoder.get(),decoded.get()))>=0){
            const int status=add_frame(decoded.get());av_frame_unref(decoded.get());if(status<0)return status;
        }
        return r==AVERROR(EAGAIN)||r==AVERROR_EOF?0:r;
    }
    int push(const AVPacket* packet) {
        int r=avcodec_send_packet(decoder.get(),packet);
        if(r==AVERROR(EAGAIN)){if((r=receive())<0)return r;r=avcodec_send_packet(decoder.get(),packet);}
        if(r<0)return r;return receive();
    }
    int finish() {
        int r=avcodec_send_packet(decoder.get(),nullptr);
        if(r==AVERROR(EAGAIN)){if((r=receive())<0)return r;r=avcodec_send_packet(decoder.get(),nullptr);}
        if(r<0&&r!=AVERROR_EOF)return r;
        if((r=receive())<0)return r;
        if(next_input==AV_NOPTS_VALUE)return AVERROR_INVALIDDATA;
        if((r=emit(true))<0)return r;
        return send(nullptr);
    }
};

int transcode_impl(
    const lpb_video_sidecar_request_v1* request,
    const lpb_video_sidecar_io_v1* callbacks,
    lpb_video_sidecar_result_v1* result_info)
{
    const auto* adapter = get_encoder_adapter<lpb_video_sidecar_request_v2>(request);
    const char* selected_encoder_name = encoder_name_for(request->target_codec);
    if (selected_encoder_name == nullptr ||
        (request->target_container != LPB_VIDEO_SIDECAR_CONTAINER_MOV &&
            request->target_container != LPB_VIDEO_SIDECAR_CONTAINER_MP4) ||
        request->crf < 0 || request->crf > 51 ||
        (request->flags & ~(LPB_VIDEO_SIDECAR_REQUEST_NATIVE_TRANSPLANTS_MEBX |
            LPB_VIDEO_SIDECAR_REQUEST_NATIVE_SOURCE_PROFILE |
            LPB_VIDEO_SIDECAR_REQUEST_COMPATIBLE_PROFILE | LPB_VIDEO_SIDECAR_REQUEST_ALL_INTRA | LPB_VIDEO_SIDECAR_REQUEST_AAC_AUDIO |
            LPB_VIDEO_SIDECAR_REQUEST_FLIP_HORIZONTAL | LPB_VIDEO_SIDECAR_REQUEST_FLIP_VERTICAL |
            LPB_VIDEO_SIDECAR_REQUEST_DISPLAY_AREA | LPB_VIDEO_SIDECAR_REQUEST_KEEP_EDGES |
            LPB_VIDEO_SIDECAR_REQUEST_PREFER_HARDWARE)) != 0U ||
        request->reserved[0] != 0U || request->reserved[1] != 0U || request->reserved[2] != 0U)
    {
        return LPB_VIDEO_SIDECAR_INVALID_ARGUMENT;
    }
    if (callbacks->struct_size < sizeof(lpb_video_sidecar_io_v1) || callbacks->reserved != 0U ||
        callbacks->input_read == nullptr || callbacks->input_seek == nullptr || callbacks->input_size == nullptr ||
        callbacks->output_write == nullptr || callbacks->output_seek == nullptr || callbacks->output_size == nullptr ||
        callbacks->is_cancelled == nullptr)
    {
        return LPB_VIDEO_SIDECAR_INVALID_ARGUMENT;
    }
    if (check_cancelled(callbacks, result_info))
    {
        return result_info->status == LPB_VIDEO_SIDECAR_CANCELLED
            ? LPB_VIDEO_SIDECAR_CANCELLED
            : LPB_VIDEO_SIDECAR_IO_FAILURE;
    }

    const bool compatible_profile = (request->flags & LPB_VIDEO_SIDECAR_REQUEST_COMPATIBLE_PROFILE) != 0U;
    const bool is_stream_copy = (request->target_codec == LPB_VIDEO_SIDECAR_CODEC_COPY);
    IoState input_io_state{callbacks};
    IoState output_io_state{callbacks};
    AvioContext input_io = create_input_io(&input_io_state);
    AvioContext output_io = create_output_io(&output_io_state);
    if (!input_io || !output_io)
    {
        return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
    }

    InputFormat input(nullptr, close_input);
    AVFormatContext* input_raw = avformat_alloc_context();
    if (input_raw == nullptr)
    {
        return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
    }
    input_raw->pb = input_io.get();
    input_raw->flags |= AVFMT_FLAG_CUSTOM_IO;
    int operation_result = avformat_open_input(&input_raw, nullptr, nullptr, nullptr);
    if (operation_result < 0 || input_raw == nullptr)
    {
        return LPB_VIDEO_SIDECAR_DECODE_FAILURE;
    }
    input.reset(input_raw);
    operation_result = avformat_find_stream_info(input.get(), nullptr);
    if (operation_result < 0)
    {
        result_info->library_error = operation_result;
        return map_error(operation_result, result_info);
    }

    const int video_index = av_find_best_stream(input.get(), AVMEDIA_TYPE_VIDEO, -1, -1, nullptr, 0);
    if (video_index < 0)
    {
        result_info->library_error = video_index;
        return LPB_VIDEO_SIDECAR_UNSUPPORTED;
    }
    AVStream* input_video = input->streams[video_index];
    if (input_video == nullptr || input_video->codecpar == nullptr || input_video->time_base.num <= 0 ||
        input_video->time_base.den <= 0 || input_video->codecpar->width <= 0 || input_video->codecpar->height <= 0)
    {
        return LPB_VIDEO_SIDECAR_UNSUPPORTED;
    }
    bool source_has_dovi_conf = false;
    for (int i = 0; i < input_video->codecpar->nb_coded_side_data; ++i) {
        const auto type = input_video->codecpar->coded_side_data[i].type;
        switch (type) {
        case AV_PKT_DATA_DISPLAYMATRIX: case AV_PKT_DATA_FRAME_CROPPING:
        case AV_PKT_DATA_MASTERING_DISPLAY_METADATA: case AV_PKT_DATA_CONTENT_LIGHT_LEVEL:
        case AV_PKT_DATA_ICC_PROFILE: case AV_PKT_DATA_STEREO3D: case AV_PKT_DATA_SPHERICAL:
            break;
        case AV_PKT_DATA_DOVI_CONF:
            if (!compatible_profile || is_stream_copy) return LPB_VIDEO_SIDECAR_UNSUPPORTED;
            source_has_dovi_conf = true;
            break;
        default: return LPB_VIDEO_SIDECAR_UNSUPPORTED;
        }
        for (int j = 0; j < i; ++j)
            if (input_video->codecpar->coded_side_data[j].type == type) return LPB_VIDEO_SIDECAR_UNSUPPORTED;
    }

    const AVCodec* decoder = is_stream_copy ? nullptr : avcodec_find_decoder(input_video->codecpar->codec_id);
    if (!is_stream_copy && decoder == nullptr)
    {
        return LPB_VIDEO_SIDECAR_UNSUPPORTED;
    }
    CodecContext decoder_context(decoder != nullptr ? avcodec_alloc_context3(decoder) : nullptr, free_codec);
    if (!is_stream_copy)
    {
        if (!decoder_context)
        {
            return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
        }
        operation_result = avcodec_parameters_to_context(decoder_context.get(), input_video->codecpar);
        if (operation_result < 0)
        {
            result_info->library_error = operation_result;
            return map_error(operation_result, result_info);
        }
        operation_result = avcodec_open2(decoder_context.get(), decoder, nullptr);
        if (operation_result < 0)
        {
            result_info->library_error = operation_result;
            return LPB_VIDEO_SIDECAR_DECODE_FAILURE;
        }
    }

    const AVPixelFormat source_format = static_cast<AVPixelFormat>(input_video->codecpar->format);
    const unsigned int source_depth = pixel_depth(source_format);
    if (source_format == AV_PIX_FMT_NONE || source_depth == 0U)
    {
        return LPB_VIDEO_SIDECAR_UNSUPPORTED;
    }
    const bool native_profile = (request->flags & LPB_VIDEO_SIDECAR_REQUEST_NATIVE_SOURCE_PROFILE) != 0U;
    if (native_profile)
    {
        const auto compatible_color = [](int actual, int expected) noexcept {
            return expected > 0 && expected < 256 && expected != 2 && (actual == 2 || actual == expected);
        };
        const auto is_sdr_compatible_primaries = [](int v) noexcept {
            return v == 0 || v == 2 || v == 1 || v == 4 || v == 5 || v == 6 ||
                v == 7 || v == 11 || v == 12 || v == 22;
        };
        const auto is_sdr_compatible_transfer = [](int v) noexcept {
            return v == 0 || v == 2 || v == 1 || v == 4 || v == 5 || v == 6 ||
                v == 7 || v == 8 || v == 9 || v == 10 || v == 11 || v == 12 || v == 13;
        };
        const auto is_sdr_compatible_matrix = [](int v) noexcept {
            return v == 0 || v == 2 || v == 1 || v == 4 || v == 5 || v == 6 || v == 7;
        };
        const bool benign_8bit_sdr_compatible = compatible_profile && !is_stream_copy &&
            source_depth == 8U && request->source_pixel_depth == 8U &&
            is_sdr_compatible_primaries(request->source_color_primaries) &&
            is_sdr_compatible_primaries(input_video->codecpar->color_primaries) &&
            is_sdr_compatible_transfer(request->source_color_transfer) &&
            is_sdr_compatible_transfer(input_video->codecpar->color_trc) &&
            is_sdr_compatible_matrix(request->source_color_matrix) &&
            is_sdr_compatible_matrix(input_video->codecpar->color_space);
        if (request->source_pixel_depth != source_depth ||
            (request->source_color_range != AVCOL_RANGE_MPEG && request->source_color_range != AVCOL_RANGE_JPEG) ||
            (!benign_8bit_sdr_compatible &&
                ((input_video->codecpar->color_range != AVCOL_RANGE_UNSPECIFIED &&
                    input_video->codecpar->color_range != request->source_color_range) ||
                 !compatible_color(input_video->codecpar->color_primaries, request->source_color_primaries) ||
                 !compatible_color(input_video->codecpar->color_trc, request->source_color_transfer) ||
                 !compatible_color(input_video->codecpar->color_space, request->source_color_matrix))))
            return LPB_VIDEO_SIDECAR_UNSUPPORTED;
    }
    else if (request->source_color_range != 0 || request->source_color_primaries != 0 ||
        request->source_color_transfer != 0 || request->source_color_matrix != 0 || request->source_pixel_depth != 0U)
        return LPB_VIDEO_SIDECAR_INVALID_ARGUMENT;
    // H.264 High 10 is not a compatible delivery format on Windows. Use the
    // packaged swscale color-managed API for standard HLG and HDR10 PQ, never
    // just truncate HDR samples or relabel their transfer function.
    const bool hdr_to_sdr = compatible_profile && !is_stream_copy &&
        request->target_codec == LPB_VIDEO_SIDECAR_CODEC_H264 && native_profile &&
        source_depth == 10U && request->source_color_primaries == AVCOL_PRI_BT2020 &&
        (request->source_color_transfer == AVCOL_TRC_ARIB_STD_B67 ||
         request->source_color_transfer == AVCOL_TRC_SMPTE2084) &&
        request->source_color_matrix == AVCOL_SPC_BT2020_NCL;
    const bool prefer_hardware = (request->flags & LPB_VIDEO_SIDECAR_REQUEST_PREFER_HARDWARE) != 0U;
    const bool all_intra = (request->flags & LPB_VIDEO_SIDECAR_REQUEST_ALL_INTRA) != 0U;
    AVPixelFormat working_format = hdr_to_sdr
        ? AV_PIX_FMT_YUV420P
        : (source_depth == 10U ? AV_PIX_FMT_YUV420P10LE : AV_PIX_FMT_YUV420P);
    if (!hdr_to_sdr && source_format != working_format)
    {
        const AVPixFmtDescriptor* source_descriptor = av_pix_fmt_desc_get(source_format);
        if (source_depth > 8U || source_descriptor == nullptr || source_descriptor->nb_components != 3 ||
            (source_descriptor->flags & AV_PIX_FMT_FLAG_RGB) != 0 ||
            source_descriptor->log2_chroma_w != 1 || source_descriptor->log2_chroma_h != 1)
        {
            if (source_format != AV_PIX_FMT_YUV420P10LE)
            {
                return LPB_VIDEO_SIDECAR_UNSUPPORTED;
            }
        }
    }
    const unsigned int working_depth = pixel_depth(working_format);
    if (hdr_to_sdr) {
        const auto* crop = av_packet_side_data_get(input_video->codecpar->coded_side_data,
            input_video->codecpar->nb_coded_side_data, AV_PKT_DATA_FRAME_CROPPING);
        if (crop != nullptr) {
            if (crop->size != 4U * sizeof(uint32_t)) return LPB_VIDEO_SIDECAR_UNSUPPORTED;
            std::array<uint32_t, 4> edges{};
            std::memcpy(edges.data(), crop->data, crop->size);
            if (std::any_of(edges.begin(), edges.end(), [](uint32_t edge) { return edge != 0U; }))
                return LPB_VIDEO_SIDECAR_UNSUPPORTED;
        }
    }
    if (!is_stream_copy)
    {
        if (request->target_codec == LPB_VIDEO_SIDECAR_CODEC_HEVC &&
            source_depth != 8U && source_depth != 10U)
        {
            return LPB_VIDEO_SIDECAR_UNSUPPORTED;
        }
        if (working_depth < source_depth && !hdr_to_sdr)
        {
            return LPB_VIDEO_SIDECAR_UNSUPPORTED;
        }
    }

    const char* format_name = request->target_container == LPB_VIDEO_SIDECAR_CONTAINER_MOV
        ? "mov"
        : "mp4";
    AVFormatContext* output_raw = nullptr;
    operation_result = avformat_alloc_output_context2(&output_raw, nullptr, format_name, nullptr);
    if (operation_result < 0 || output_raw == nullptr)
    {
        result_info->library_error = operation_result;
        return LPB_VIDEO_SIDECAR_MUX_FAILURE;
    }
    OutputFormat output(output_raw, free_output);
    output->pb = output_io.get();
    output->flags |= AVFMT_FLAG_CUSTOM_IO;
    output->avoid_negative_ts = AVFMT_AVOID_NEG_TS_DISABLED;
    if (!compatible_profile)
    {
        operation_result = av_dict_copy(&output->metadata, input->metadata, 0);
        if (operation_result < 0)
        {
            result_info->library_error = operation_result;
            return LPB_VIDEO_SIDECAR_MUX_FAILURE;
        }
    }

    AVStream* output_video = avformat_new_stream(output.get(), nullptr);
    if (output_video == nullptr)
    {
        return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
    }
    int rot_cw = 0;
    if (const AVDictionaryEntry* rot_entry = av_dict_get(input_video->metadata, "rotate", nullptr, 0)) {
        rot_cw = (std::atoi(rot_entry->value) % 360 + 360) % 360;
    }
    for (int i = 0; i < input_video->codecpar->nb_coded_side_data; ++i) {
        if (input_video->codecpar->coded_side_data[i].type == AV_PKT_DATA_DISPLAYMATRIX &&
            input_video->codecpar->coded_side_data[i].size >= static_cast<int>(sizeof(int32_t) * 9)) {
            double angle = av_display_rotation_get(reinterpret_cast<const int32_t*>(input_video->codecpar->coded_side_data[i].data));
            if (!std::isnan(angle)) {
                int ccw = static_cast<int>(std::round(angle));
                rot_cw = ((-ccw) % 360 + 360) % 360;
            }
        }
    }
    const bool flip_horizontal = (request->flags & LPB_VIDEO_SIDECAR_REQUEST_FLIP_HORIZONTAL) != 0;
    const bool flip_vertical = (request->flags & LPB_VIDEO_SIDECAR_REQUEST_FLIP_VERTICAL) != 0;
    if (flip_horizontal && flip_vertical) return LPB_VIDEO_SIDECAR_UNSUPPORTED;
    const uint32_t reflection = flip_horizontal ? 1u : flip_vertical ? 2u : 0u;
    if (reflection) {
        // Native already classified the orthogonal transform. Reflections make
        // av_display_rotation_get ambiguous: recover the canonical rotation
        // from the matrix instead of discarding a diagonal reflection.
        rot_cw = 0;
        for (int i = 0; i < input_video->codecpar->nb_coded_side_data; ++i) {
            const auto& side = input_video->codecpar->coded_side_data[i];
            if (side.type != AV_PKT_DATA_DISPLAYMATRIX || side.size < sizeof(int32_t) * 9) continue;
            const auto* m = reinterpret_cast<const int32_t*>(side.data);
            if (m[0] == 0 && m[4] == 0 && m[1] > 0 && m[3] > 0) rot_cw = 90;
            else if (m[0] == 0 && m[4] == 0 && m[1] < 0 && m[3] < 0) rot_cw = 270;
        }
    }
    const bool display_area_policy = (request->flags & LPB_VIDEO_SIDECAR_REQUEST_DISPLAY_AREA) != 0;
    const bool keep_edges = (request->flags & LPB_VIDEO_SIDECAR_REQUEST_KEEP_EDGES) != 0;
    std::array<uint32_t,4> crop{}; // top,bottom,left,right in source pixels
    if(display_area_policy && !keep_edges) {
        const auto* side=av_packet_side_data_get(input_video->codecpar->coded_side_data,
            input_video->codecpar->nb_coded_side_data,AV_PKT_DATA_FRAME_CROPPING);
        if(side) {
            if(side->size!=16) return LPB_VIDEO_SIDECAR_UNSUPPORTED;
            for(size_t i=0;i<4;++i) for(size_t j=0;j<4;++j) crop[i]|=uint32_t(side->data[i*4+j])<<(j*8);
            if(uint64_t(crop[0])+crop[1]>=uint64_t(input_video->codecpar->height)||
                uint64_t(crop[2])+crop[3]>=uint64_t(input_video->codecpar->width)) return LPB_VIDEO_SIDECAR_UNSUPPORTED;
        }
    }
    const bool crop_pixels=std::any_of(crop.begin(),crop.end(),[](uint32_t v){return v!=0;});
    int visible_w=input_video->codecpar->width-int(crop[2]+crop[3]);
    int visible_h=input_video->codecpar->height-int(crop[0]+crop[1]);
    if (!is_stream_copy && compatible_profile)
    {
        if (visible_w < 2 || visible_h < 2) return LPB_VIDEO_SIDECAR_UNSUPPORTED;
        visible_w &= ~1;
        visible_h &= ~1;
    }
    const bool transform_pixels = rot_cw != 0 || reflection != 0 || crop_pixels;
    const auto transform_frame = [&](const AVFrame* source, AVFrame* destination, unsigned depth) {
        AVFrame view=*source;
        if(crop_pixels) {
            const auto* desc=av_pix_fmt_desc_get(static_cast<AVPixelFormat>(source->format));
            if(!desc || !(desc->flags&AV_PIX_FMT_FLAG_PLANAR) || desc->nb_components!=3) return false;
            // No fractional chroma origin is silently rounded.
            for(unsigned i=0;i<3;++i) {
                const unsigned sx=i?desc->log2_chroma_w:0,sy=i?desc->log2_chroma_h:0;
                if((crop[2]% (1u<<sx)) || (crop[0]% (1u<<sy))) return false;
                view.data[i]+=ptrdiff_t(crop[0]>>sy)*view.linesize[i]+ptrdiff_t(crop[2]>>sx)*desc->comp[i].step;
            }
        }
        if (visible_w != source->width || visible_h != source->height)
        {
            if (visible_w <= 0 || visible_h <= 0 || visible_w > source->width || visible_h > source->height) return false;
            view.width = visible_w;
            view.height = visible_h;
        }
        return rotate_frame(&view,destination,rot_cw,depth,reflection);
    };
    if (is_stream_copy && transform_pixels)
    {
        return LPB_VIDEO_SIDECAR_UNSUPPORTED;
    }
    CodecContext encoder_context(nullptr, free_codec);
    EncoderBackendKind selected_backend_kind = EncoderBackendKind::Software;
    bool hw_fallback = false;
    int hw_fallback_error = 0;
    if (is_stream_copy)
    {
        operation_result = avcodec_parameters_copy(output_video->codecpar, input_video->codecpar);
        if (operation_result < 0)
        {
            result_info->library_error = operation_result;
            return LPB_VIDEO_SIDECAR_MUX_FAILURE;
        }
        output_video->time_base = input_video->time_base;
        output_video->avg_frame_rate = input_video->avg_frame_rate;
        output_video->sample_aspect_ratio = input_video->codecpar->sample_aspect_ratio;
        output_video->codecpar->codec_tag =
            (output_video->codecpar->codec_id == AV_CODEC_ID_HEVC) ? MKTAG('h', 'v', 'c', '1') : 0;
        if (native_profile)
        {
            if (output_video->codecpar->color_range == AVCOL_RANGE_UNSPECIFIED && request->source_color_range != 0)
                output_video->codecpar->color_range = static_cast<AVColorRange>(request->source_color_range);
            if (output_video->codecpar->color_primaries == AVCOL_PRI_UNSPECIFIED && request->source_color_primaries != 0)
                output_video->codecpar->color_primaries = static_cast<AVColorPrimaries>(request->source_color_primaries);
            if (output_video->codecpar->color_trc == AVCOL_TRC_UNSPECIFIED && request->source_color_transfer != 0)
                output_video->codecpar->color_trc = static_cast<AVColorTransferCharacteristic>(request->source_color_transfer);
            if (output_video->codecpar->color_space == AVCOL_SPC_UNSPECIFIED && request->source_color_matrix != 0)
                output_video->codecpar->color_space = static_cast<AVColorSpace>(request->source_color_matrix);
        }
    }
    else
    {
        const AVChromaLocation chroma_location = input_video->codecpar->chroma_location;
        if (chroma_location < AVCHROMA_LOC_UNSPECIFIED || chroma_location >= AVCHROMA_LOC_NB)
        {
            return LPB_VIDEO_SIDECAR_UNSUPPORTED;
        }
        const int target_width = (rot_cw == 90 || rot_cw == 270) ? visible_h : visible_w;
        const int target_height = (rot_cw == 90 || rot_cw == 270) ? visible_w : visible_h;
        AVRational target_sar = input_video->codecpar->sample_aspect_ratio;
        if ((rot_cw == 90 || rot_cw == 270) && target_sar.num > 0 && target_sar.den > 0)
            target_sar = av_inv_q(target_sar);
        const AVRational target_fps = compute_nominal_sidecar_frame_rate(input.get(), input_video);
        AVColorRange target_color_range = input_video->codecpar->color_range;
        AVColorPrimaries target_color_primaries = input_video->codecpar->color_primaries;
        AVColorTransferCharacteristic target_color_trc = input_video->codecpar->color_trc;
        AVColorSpace target_colorspace = input_video->codecpar->color_space;
        if (native_profile)
        {
            target_color_range = static_cast<AVColorRange>(request->source_color_range);
            target_color_primaries = static_cast<AVColorPrimaries>(request->source_color_primaries);
            target_color_trc = static_cast<AVColorTransferCharacteristic>(request->source_color_transfer);
            target_colorspace = static_cast<AVColorSpace>(request->source_color_matrix);
        }
        if (hdr_to_sdr)
        {
            target_color_range = AVCOL_RANGE_MPEG;
            target_color_primaries = AVCOL_PRI_BT709;
            target_color_trc = AVCOL_TRC_BT709;
            target_colorspace = AVCOL_SPC_BT709;
        }

        std::vector<EncoderCandidate> candidates;
        if (prefer_hardware)
        {
            if (request->target_codec == LPB_VIDEO_SIDECAR_CODEC_HEVC)
            {
                if (adapter == nullptr || adapter->vendor_id == 0x10deU)
                    candidates.push_back({"hevc_nvenc", EncoderBackendKind::Nvenc,
                        working_depth == 10U ? AV_PIX_FMT_P010LE : AV_PIX_FMT_YUV420P});
                if (working_depth == 8U && !all_intra && compatible_profile)
                {
                    candidates.push_back({"hevc_mf", EncoderBackendKind::MediaFoundationHw, AV_PIX_FMT_NV12});
                }
            }
            else if (request->target_codec == LPB_VIDEO_SIDECAR_CODEC_H264)
            {
                if (working_depth == 8U)
                {
                    if (adapter == nullptr || adapter->vendor_id == 0x10deU)
                        candidates.push_back({"h264_nvenc", EncoderBackendKind::Nvenc, AV_PIX_FMT_YUV420P});
                    if (!all_intra && compatible_profile)
                    {
                        candidates.push_back({"h264_mf", EncoderBackendKind::MediaFoundationHw, AV_PIX_FMT_NV12});
                    }
                }
            }
        }
        if (adapter == nullptr)
            candidates.push_back({selected_encoder_name, EncoderBackendKind::Software, working_format});

        const auto encoder_workers = std::clamp(std::thread::hardware_concurrency(), 1U, 4U);
        const bool hevc_reencode = input_video->codecpar->codec_id == AV_CODEC_ID_HEVC ||
            request->target_codec == LPB_VIDEO_SIDECAR_CODEC_HEVC;
        int last_open_error = AVERROR_ENCODER_NOT_FOUND;
        bool opened_encoder = false;

        for (const auto& candidate : candidates)
        {
            const AVCodec* candidate_codec = avcodec_find_encoder_by_name(candidate.name);
            if (candidate_codec == nullptr)
            {
                if (candidate.kind != EncoderBackendKind::Software && hw_fallback_error == 0)
                {
                    hw_fallback_error = AVERROR_ENCODER_NOT_FOUND;
                }
                continue;
            }
            if (candidate.kind == EncoderBackendKind::Software &&
                request->target_codec == LPB_VIDEO_SIDECAR_CODEC_HEVC)
            {
                const x265_api* api = x265_api_get(static_cast<int>(working_depth));
                if (api == nullptr || api->bit_depth != static_cast<int>(working_depth))
                {
                    return LPB_VIDEO_SIDECAR_UNSUPPORTED;
                }
            }
            if (!encoder_supports_pixel_format(candidate_codec, candidate.pix_fmt))
            {
                if (candidate.kind != EncoderBackendKind::Software)
                {
                    hw_fallback_error = AVERROR(EINVAL);
                    continue;
                }
                return LPB_VIDEO_SIDECAR_UNSUPPORTED;
            }

            CodecContext candidate_ctx(avcodec_alloc_context3(candidate_codec), free_codec);
            if (!candidate_ctx)
            {
                return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
            }
            candidate_ctx->codec_type = AVMEDIA_TYPE_VIDEO;
            candidate_ctx->codec_id = request->target_codec == LPB_VIDEO_SIDECAR_CODEC_H264
                ? AV_CODEC_ID_H264
                : AV_CODEC_ID_HEVC;
            candidate_ctx->width = target_width;
            candidate_ctx->height = target_height;
            candidate_ctx->pix_fmt = candidate.pix_fmt;
            candidate_ctx->time_base = input_video->time_base;
            candidate_ctx->framerate = target_fps;
            candidate_ctx->sample_aspect_ratio = target_sar;
            candidate_ctx->gop_size = all_intra
                ? (candidate.kind == EncoderBackendKind::Nvenc ? 0 : 1)
                : 60;
            candidate_ctx->max_b_frames = 0;
            // libavcodec clears per-frame durations unless this flag is set.
            // Keep the actual source interval, especially a short final VFR frame,
            // rather than letting the encoder substitute the guessed average FPS.
            candidate_ctx->flags |= AV_CODEC_FLAG_FRAME_DURATION;
            candidate_ctx->color_range = target_color_range;
            candidate_ctx->color_primaries = target_color_primaries;
            candidate_ctx->color_trc = target_color_trc;
            candidate_ctx->colorspace = target_colorspace;
            candidate_ctx->chroma_sample_location = chroma_location;
            if ((output->oformat->flags & AVFMT_GLOBALHEADER) != 0)
            {
                candidate_ctx->flags |= AV_CODEC_FLAG_GLOBAL_HEADER;
            }

            AVDictionary* encoder_options_raw = nullptr;
            if (candidate.kind == EncoderBackendKind::Nvenc)
            {
                candidate_ctx->bit_rate = 0;
                (void)av_dict_set(&encoder_options_raw, "preset", "p4", 0);
                (void)av_dict_set(&encoder_options_raw, "tune", "hq", 0);
                (void)av_dict_set(&encoder_options_raw, "rc", "vbr", 0);
                // On NVENC, cq=0 means auto (~2 Mbps default VBR), NOT highest quality; clamp >= 1.
                (void)av_dict_set_int(&encoder_options_raw, "cq", std::max(1, request->crf), 0);
                (void)av_dict_set(&encoder_options_raw, "spatial-aq", "1", 0);
                (void)av_dict_set(&encoder_options_raw, "aq-strength", "8", 0);
                (void)av_dict_set(&encoder_options_raw, "b_adapt", "0", 0);
                (void)av_dict_set(&encoder_options_raw, "aud", "0", 0);
                if (request->target_codec == LPB_VIDEO_SIDECAR_CODEC_HEVC)
                {
                    (void)av_dict_set(&encoder_options_raw, "profile", working_depth == 10U ? "main10" : "main", 0);
                    (void)av_dict_set(&encoder_options_raw, "tier", "main", 0);
                }
                else
                {
                    (void)av_dict_set(&encoder_options_raw, "profile", "high", 0);
                }
                if (all_intra)
                {
                    (void)av_dict_set(&encoder_options_raw, "forced-idr", "1", 0);
                    (void)av_dict_set(&encoder_options_raw, "no-scenecut", "1", 0);
                    (void)av_dict_set(&encoder_options_raw, "strict_gop", "1", 0);
                }
            }
            else if (candidate.kind == EncoderBackendKind::MediaFoundationHw)
            {
                candidate_ctx->bit_rate = 0;
                const int mf_quality = std::clamp(105 - request->crf, 30, 95);
                (void)av_dict_set(&encoder_options_raw, "hw_encoding", "1", 0);
                (void)av_dict_set(&encoder_options_raw, "rate_control", "quality", 0);
                (void)av_dict_set_int(&encoder_options_raw, "quality", mf_quality, 0);
            }
            else
            {
                if (hevc_reencode) candidate_ctx->thread_count = static_cast<int>(encoder_workers);
                std::string codec_parameters = request->target_codec == LPB_VIDEO_SIDECAR_CODEC_HEVC
                    ? "annexb=1:aud=0:pools=" + std::to_string(encoder_workers) +
                        ":frame-threads=1"
                    : "annexb=1:aud=0";
                if (all_intra) codec_parameters += ":keyint=1:min-keyint=1:scenecut=0";
                (void)av_dict_set(&encoder_options_raw, "preset", "medium", 0);
                (void)av_dict_set_int(&encoder_options_raw, "crf", request->crf, 0);
                (void)av_dict_set(&encoder_options_raw,
                    request->target_codec == LPB_VIDEO_SIDECAR_CODEC_HEVC ? "x265-params" : "x264-params",
                    codec_parameters.c_str(), 0);
            }

            for (const auto types : {std::pair{AV_PKT_DATA_MASTERING_DISPLAY_METADATA, AV_FRAME_DATA_MASTERING_DISPLAY_METADATA},
                                    std::pair{AV_PKT_DATA_CONTENT_LIGHT_LEVEL, AV_FRAME_DATA_CONTENT_LIGHT_LEVEL}}) {
                const auto* side = av_packet_side_data_get(input_video->codecpar->coded_side_data,
                    input_video->codecpar->nb_coded_side_data, types.first);
                if (side == nullptr || hdr_to_sdr) continue;
                const size_t minimum = types.first == AV_PKT_DATA_MASTERING_DISPLAY_METADATA
                    ? sizeof(AVMasteringDisplayMetadata) : sizeof(AVContentLightMetadata);
                if (side->size < minimum)
                {
                    av_dict_free(&encoder_options_raw);
                    return LPB_VIDEO_SIDECAR_UNSUPPORTED;
                }
                auto* copy = av_frame_side_data_new(&candidate_ctx->decoded_side_data,
                    &candidate_ctx->nb_decoded_side_data, types.second, side->size, 0U);
                if (copy == nullptr)
                {
                    av_dict_free(&encoder_options_raw);
                    return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
                }
                std::memcpy(copy->data, side->data, side->size);
            }

            operation_result = bind_encoder_device(candidate_ctx.get(), candidate.kind, adapter, &encoder_options_raw);
            if (operation_result >= 0)
                operation_result = avcodec_open2(candidate_ctx.get(), candidate_codec, &encoder_options_raw);
            av_dict_free(&encoder_options_raw);
            if (operation_result < 0)
            {
                last_open_error = operation_result;
                if (candidate.kind != EncoderBackendKind::Software)
                {
                    hw_fallback_error = operation_result;
                    continue;
                }
                result_info->library_error = operation_result;
                return map_error(operation_result, result_info);
            }
            if (pixel_depth(candidate_ctx->pix_fmt) < source_depth && !hdr_to_sdr)
            {
                if (candidate.kind != EncoderBackendKind::Software)
                {
                    hw_fallback_error = AVERROR(EINVAL);
                    continue;
                }
                return LPB_VIDEO_SIDECAR_UNSUPPORTED;
            }

            encoder_context = std::move(candidate_ctx);
            selected_encoder_name = candidate.name;
            selected_backend_kind = candidate.kind;
            opened_encoder = true;
            break;
        }
        if (!opened_encoder || !encoder_context)
        {
            result_info->library_error = last_open_error;
            return map_error(last_open_error, result_info);
        }
        if (prefer_hardware && selected_backend_kind == EncoderBackendKind::Software)
        {
            hw_fallback = true;
            if (hw_fallback_error == 0)
            {
                hw_fallback_error = last_open_error;
            }
        }
        operation_result = avcodec_parameters_from_context(output_video->codecpar, encoder_context.get());
        if (operation_result < 0)
        {
            result_info->library_error = operation_result;
            return LPB_VIDEO_SIDECAR_MUX_FAILURE;
        }
        output_video->time_base = (request->target_container == LPB_VIDEO_SIDECAR_CONTAINER_MP4)
            ? AVRational{1, 90000}
            : encoder_context->time_base;
        output_video->avg_frame_rate = input_video->avg_frame_rate;
        output_video->sample_aspect_ratio = input_video->sample_aspect_ratio;
        if ((rot_cw == 90 || rot_cw == 270) && output_video->sample_aspect_ratio.num > 0 && output_video->sample_aspect_ratio.den > 0)
            output_video->sample_aspect_ratio = av_inv_q(output_video->sample_aspect_ratio);
        output_video->codecpar->codec_tag =
            (request->target_codec == LPB_VIDEO_SIDECAR_CODEC_HEVC) ? MKTAG('h', 'v', 'c', '1') : 0;
    }
    if (!compatible_profile)
    {
        operation_result = av_dict_copy(&output_video->metadata, input_video->metadata, 0);
    }
    if (operation_result >= 0) operation_result = av_dict_set(&output_video->metadata, "encoder", selected_encoder_name, 0);
    if (transform_pixels) {
        (void)av_dict_set(&output_video->metadata, "rotate", nullptr, 0);
        (void)av_dict_set(&output->metadata, "rotate", nullptr, 0);
    }
    if (operation_result < 0) {
        result_info->library_error = operation_result;
        return LPB_VIDEO_SIDECAR_MUX_FAILURE;
    }

    if (!is_stream_copy) {
        for (int index = 0; index < input_video->codecpar->nb_coded_side_data; ++index) {
            const auto* side = &input_video->codecpar->coded_side_data[index];
            if (display_area_policy && side->type == AV_PKT_DATA_FRAME_CROPPING) continue;
            if (transform_pixels && side->type == AV_PKT_DATA_DISPLAYMATRIX) continue;
            if (side->type == AV_PKT_DATA_DOVI_CONF) continue;
            if (hdr_to_sdr && (side->type == AV_PKT_DATA_MASTERING_DISPLAY_METADATA ||
                side->type == AV_PKT_DATA_CONTENT_LIGHT_LEVEL || side->type == AV_PKT_DATA_ICC_PROFILE)) continue;
            AVPacketSideData* target_side = av_packet_side_data_new(
                &output_video->codecpar->coded_side_data,
                &output_video->codecpar->nb_coded_side_data,
                side->type,
                side->size,
                0);
            if (target_side == nullptr)
            {
                return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
            }
            std::memcpy(target_side->data, side->data, side->size);
            if (transform_pixels && side->type == AV_PKT_DATA_FRAME_CROPPING) {
                if (side->size != 16) return LPB_VIDEO_SIDECAR_UNSUPPORTED;
                const auto read_le = [](const uint8_t* data) {
                    return uint32_t(data[0]) | (uint32_t(data[1]) << 8) |
                        (uint32_t(data[2]) << 16) | (uint32_t(data[3]) << 24);
                };
                std::array<uint32_t, 4> copied_crop{};
                for (size_t i = 0; i < copied_crop.size(); ++i) copied_crop[i] = read_le(side->data + i * 4);
                if (uint64_t(copied_crop[0]) + copied_crop[1] >= uint64_t(input_video->codecpar->height) ||
                    uint64_t(copied_crop[2]) + copied_crop[3] >= uint64_t(input_video->codecpar->width))
                    return LPB_VIDEO_SIDECAR_UNSUPPORTED;
                if (rot_cw == 90) copied_crop = {copied_crop[2], copied_crop[3], copied_crop[1], copied_crop[0]};
                else if (rot_cw == 180) copied_crop = {copied_crop[1], copied_crop[0], copied_crop[3], copied_crop[2]};
                else if (rot_cw == 270) copied_crop = {copied_crop[3], copied_crop[2], copied_crop[0], copied_crop[1]};
                if (reflection == 1) std::swap(copied_crop[2], copied_crop[3]);
                else if (reflection == 2) std::swap(copied_crop[0], copied_crop[1]);
                for (size_t i = 0; i < copied_crop.size(); ++i)
                    for (size_t j = 0; j < 4; ++j)
                        target_side->data[i * 4 + j] = static_cast<uint8_t>(copied_crop[i] >> (j * 8));
            }
        }
    }

    if (output_video->codecpar->codec_id == AV_CODEC_ID_HEVC)
        output_video->codecpar->codec_tag = MKTAG('h', 'v', 'c', '1');

    std::vector<int> stream_map(input->nb_streams, -1);
    PcmAacPipeline audio_pipeline;
    bool audio_transcode=false;
    const bool require_aac=(request->flags & LPB_VIDEO_SIDECAR_REQUEST_AAC_AUDIO)!=0U ||
        (compatible_profile && request->target_container==LPB_VIDEO_SIDECAR_CONTAINER_MP4);
    uint32_t mebx_stream_count = 0U;
    bool mapped_audio = false;
    uint32_t dropped_aux_video = 0U;
    uint32_t dropped_mebx = 0U;
    uint32_t dropped_other = 0U;
    int primary_audio_index = -1;
    for(unsigned int i=0;i<input->nb_streams;++i) {
        const auto* stream=input->streams[i];
        if(stream && stream->codecpar && stream->codecpar->codec_type==AVMEDIA_TYPE_AUDIO &&
            stream->codecpar->ch_layout.nb_channels>0 && stream->codecpar->codec_id!=AV_CODEC_ID_NONE) {
            primary_audio_index=static_cast<int>(i);break;
        }
    }
    for (unsigned int index = 0; index < input->nb_streams; ++index)
    {
        if (static_cast<int>(index) == video_index)
        {
            stream_map[index] = output_video->index;
            continue;
        }
        AVStream* input_stream = input->streams[index];
        if (input_stream == nullptr || input_stream->codecpar == nullptr)
        {
            return LPB_VIDEO_SIDECAR_UNSUPPORTED;
        }
        const bool mebx_stream = input_stream->codecpar->codec_type == AVMEDIA_TYPE_DATA &&
            input_stream->codecpar->codec_tag == kMebxCodecTag;
        if (compatible_profile)
        {
            if (mebx_stream)
            {
                ++dropped_mebx;
                stream_map[index] = -2;
                continue;
            }
            if (input_stream->codecpar->codec_type == AVMEDIA_TYPE_VIDEO)
            {
                ++dropped_aux_video;
                stream_map[index] = -2;
                continue;
            }
            if (input_stream->codecpar->codec_type != AVMEDIA_TYPE_AUDIO)
            {
                ++dropped_other;
                stream_map[index] = -2;
                continue;
            }
            if (static_cast<int>(index) != primary_audio_index)
            {
                ++dropped_other;
                stream_map[index] = -2;
                continue;
            }
            if (mapped_audio)
            {
                ++dropped_other;
                stream_map[index] = -2;
                continue;
            }
        }
        else
        {
            if (mebx_stream)
            {
                ++mebx_stream_count;
                stream_map[index] = -2;
                continue;
            }
            if (input_stream->codecpar->codec_type != AVMEDIA_TYPE_AUDIO)
            {
                return LPB_VIDEO_SIDECAR_UNSUPPORTED;
            }
            if (static_cast<int>(index) != primary_audio_index)
            {
                return LPB_VIDEO_SIDECAR_UNSUPPORTED;
            }
        }
        AVStream* output_stream = avformat_new_stream(output.get(), nullptr);
        if (output_stream == nullptr)
        {
            return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
        }
        const bool convert_audio=require_aac && input_stream->codecpar->codec_id!=AV_CODEC_ID_AAC;
        if(convert_audio) {
            operation_result=audio_pipeline.open(input_stream,output_stream,output.get(),result_info->audio_packets);
            if(operation_result<0) {
                result_info->library_error=operation_result;
                return operation_result==AVERROR(ENOMEM)?LPB_VIDEO_SIDECAR_INTERNAL_ERROR:LPB_VIDEO_SIDECAR_UNSUPPORTED;
            }
            audio_transcode=true;
        } else {
            operation_result = avcodec_parameters_copy(output_stream->codecpar, input_stream->codecpar);
            if (operation_result < 0) {
                result_info->library_error = operation_result;return LPB_VIDEO_SIDECAR_MUX_FAILURE;
            }
            output_stream->codecpar->codec_tag = 0;
            output_stream->time_base = input_stream->time_base;
        }
        output_stream->disposition = input_stream->disposition;
        {
            operation_result = av_dict_copy(&output_stream->metadata, input_stream->metadata, 0);
            if (operation_result < 0)
            {
                result_info->library_error = operation_result;
                return LPB_VIDEO_SIDECAR_MUX_FAILURE;
            }
        }
        stream_map[index] = output_stream->index;
        mapped_audio = true;
    }
    if (!compatible_profile &&
        ((request->flags & LPB_VIDEO_SIDECAR_REQUEST_NATIVE_TRANSPLANTS_MEBX) != 0U &&
            mebx_stream_count == 0U))
    {
        return LPB_VIDEO_SIDECAR_UNSUPPORTED;
    }

    AVPacket* input_packet_raw = av_packet_alloc();
    if (input_packet_raw == nullptr)
    {
        return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
    }
    Packet input_packet(input_packet_raw, free_packet);
    Frame decoded(nullptr, free_frame);
    Frame pre_rotated(nullptr, free_frame);
    Frame planar_transformed(nullptr, free_frame);
    Frame converted(nullptr, free_frame);
    ScaleContext scaler(nullptr, free_scale);
    ScaleContext pack_scaler(nullptr, free_scale);
    const bool needs_pack_scale = !is_stream_copy &&
        (encoder_context->pix_fmt != working_format) &&
        (transform_pixels || hdr_to_sdr);
    if (!is_stream_copy)
    {
        AVFrame* decoded_raw = av_frame_alloc();
        AVFrame* pre_rotated_raw = transform_pixels ? av_frame_alloc() : nullptr;
        AVFrame* planar_transformed_raw = needs_pack_scale ? av_frame_alloc() : nullptr;
        AVFrame* converted_raw = av_frame_alloc();
        if (decoded_raw == nullptr || converted_raw == nullptr ||
            (transform_pixels && pre_rotated_raw == nullptr) ||
            (needs_pack_scale && planar_transformed_raw == nullptr))
        {
            if (decoded_raw != nullptr) av_frame_free(&decoded_raw);
            if (pre_rotated_raw != nullptr) av_frame_free(&pre_rotated_raw);
            if (planar_transformed_raw != nullptr) av_frame_free(&planar_transformed_raw);
            if (converted_raw != nullptr) av_frame_free(&converted_raw);
            return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
        }
        decoded.reset(decoded_raw);
        pre_rotated.reset(pre_rotated_raw);
        planar_transformed.reset(planar_transformed_raw);
        converted.reset(converted_raw);
        if (transform_pixels)
        {
            pre_rotated->format = working_format;
            pre_rotated->width = decoder_context->width;
            pre_rotated->height = decoder_context->height;
            operation_result = av_frame_get_buffer(pre_rotated.get(), 32);
            if (operation_result < 0)
            {
                result_info->library_error = operation_result;
                return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
            }
        }
        if (needs_pack_scale)
        {
            planar_transformed->format = working_format;
            planar_transformed->width = encoder_context->width;
            planar_transformed->height = encoder_context->height;
            operation_result = av_frame_get_buffer(planar_transformed.get(), 32);
            if (operation_result < 0)
            {
                result_info->library_error = operation_result;
                return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
            }
        }
        converted->format = encoder_context->pix_fmt;
        converted->width = encoder_context->width;
        converted->height = encoder_context->height;
        converted->sample_aspect_ratio = encoder_context->sample_aspect_ratio;
        converted->color_range = encoder_context->color_range;
        converted->color_primaries = encoder_context->color_primaries;
        converted->color_trc = encoder_context->color_trc;
        converted->colorspace = encoder_context->colorspace;
        converted->chroma_location = encoder_context->chroma_sample_location;
        operation_result = av_frame_get_buffer(converted.get(), 32);
        if (operation_result < 0)
        {
            result_info->library_error = operation_result;
            return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
        }

        const AVPixelFormat scaler_dst_fmt = (transform_pixels || hdr_to_sdr)
            ? working_format
            : encoder_context->pix_fmt;
        if (hdr_to_sdr)
        {
            // An uninitialized context enables dynamic color management.
            scaler.reset(sws_alloc_context());
            if (!scaler) return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
            scaler->intent = SWS_INTENT_PERCEPTUAL;
            scaler->threads = 4;
        }
        else
        {
            scaler.reset(sws_getContext(
                decoder_context->width,
                decoder_context->height,
                decoder_context->pix_fmt,
                transform_pixels ? decoder_context->width : encoder_context->width,
                transform_pixels ? decoder_context->height : encoder_context->height,
                scaler_dst_fmt,
                SWS_BICUBIC,
                nullptr,
                nullptr,
                nullptr));
            if (!scaler)
            {
                return LPB_VIDEO_SIDECAR_UNSUPPORTED;
            }
            const int src_cs = input_video->codecpar->color_space != AVCOL_SPC_UNSPECIFIED
                ? input_video->codecpar->color_space : encoder_context->colorspace;
            const int src_rng = input_video->codecpar->color_range != AVCOL_RANGE_UNSPECIFIED
                ? input_video->codecpar->color_range : encoder_context->color_range;
            if (native_profile && !apply_sws_colorspace_src_dst(scaler.get(), src_cs, src_rng,
                    encoder_context->colorspace, encoder_context->color_range))
            {
                return LPB_VIDEO_SIDECAR_UNSUPPORTED;
            }
        }
        if (needs_pack_scale)
        {
            pack_scaler.reset(sws_getContext(
                encoder_context->width,
                encoder_context->height,
                working_format,
                encoder_context->width,
                encoder_context->height,
                encoder_context->pix_fmt,
                SWS_POINT,
                nullptr,
                nullptr,
                nullptr));
            if (!pack_scaler)
            {
                return LPB_VIDEO_SIDECAR_UNSUPPORTED;
            }
            if (native_profile && !apply_sws_colorspace(pack_scaler.get(), encoder_context->colorspace, encoder_context->color_range))
            {
                return LPB_VIDEO_SIDECAR_UNSUPPORTED;
            }
        }
    }

    if (is_stream_copy)
    {
        result_info->selected_capability = 0U;
        result_info->target_codec = request->target_codec;
        result_info->output_width = static_cast<uint32_t>(input_video->codecpar->width);
        result_info->output_height = static_cast<uint32_t>(input_video->codecpar->height);
        result_info->output_pixel_depth = source_depth;
        result_info->color_range = output_video->codecpar->color_range;
        result_info->color_primaries = output_video->codecpar->color_primaries;
        result_info->color_transfer = output_video->codecpar->color_trc;
        result_info->color_matrix = output_video->codecpar->color_space;
        result_info->time_base_numerator = input_video->time_base.num;
        result_info->time_base_denominator = input_video->time_base.den;
    }
    else
    {
        result_info->selected_capability = request->target_codec == LPB_VIDEO_SIDECAR_CODEC_HEVC
            ? LPB_VIDEO_SIDECAR_CAP_HEVC
            : LPB_VIDEO_SIDECAR_CAP_H264;
        if (pixel_depth(encoder_context->pix_fmt) > 8U)
        {
            result_info->selected_capability |= request->target_codec == LPB_VIDEO_SIDECAR_CODEC_HEVC
                ? LPB_VIDEO_SIDECAR_CAP_HEVC_10BIT
                : LPB_VIDEO_SIDECAR_CAP_H264_10BIT;
        }
        result_info->target_codec = request->target_codec;
        result_info->output_width = static_cast<uint32_t>(encoder_context->width);
        result_info->output_height = static_cast<uint32_t>(encoder_context->height);
        result_info->output_pixel_depth = pixel_depth(encoder_context->pix_fmt);
        result_info->color_range = encoder_context->color_range;
        result_info->color_primaries = encoder_context->color_primaries;
        result_info->color_transfer = encoder_context->color_trc;
        result_info->color_matrix = encoder_context->colorspace;
        result_info->time_base_numerator = output_video->time_base.num;
        result_info->time_base_denominator = output_video->time_base.den;
    }
    copy_fixed_string(result_info->encoder_name, selected_encoder_name);
    copy_fixed_string(result_info->library_version, LPB_VIDEO_SIDECAR_BUILD_VERSION);

    AVDictionary* muxer_opts = nullptr;
    (void)av_dict_set(&muxer_opts, "movflags", "write_colr", 0);
    (void)av_dict_set(&muxer_opts, "avoid_negative_ts", "disabled", 0);
    operation_result = avformat_write_header(output.get(), &muxer_opts);
    av_dict_free(&muxer_opts);
    if (operation_result < 0)
    {
        result_info->library_error = operation_result;
        return LPB_VIDEO_SIDECAR_MUX_FAILURE;
    }

    uint64_t encoded_packet_count = 0;
    PendingSei pending_sei;
    std::array<bool, 145> seen_sei{};
    const bool source_hevc = input_video->codecpar->codec_id == AV_CODEC_ID_HEVC;
    const unsigned length_offset = source_hevc ? 21U : 4U;
    if ((input_video->codecpar->codec_id != AV_CODEC_ID_H264 && !source_hevc) ||
        input_video->codecpar->extradata_size <= static_cast<int>(length_offset) ||
        input_video->codecpar->extradata[0] != 1U) return LPB_VIDEO_SIDECAR_UNSUPPORTED;
    const unsigned length_bytes = (input_video->codecpar->extradata[length_offset] & 3U) + 1U;
    std::vector<lpb::media::preserved_sei_message> header_sei;
    const uint32_t verified_transfer = input_video->codecpar->color_trc != AVCOL_TRC_UNSPECIFIED
        ? static_cast<uint32_t>(input_video->codecpar->color_trc)
        : (native_profile ? request->source_color_transfer : UINT32_MAX);
    if (source_hevc && !lpb::media::collect_hevc_configuration_sei(
            {input_video->codecpar->extradata, static_cast<size_t>(input_video->codecpar->extradata_size)}, header_sei, verified_transfer))
        return LPB_VIDEO_SIDECAR_UNSUPPORTED;
    for (const auto& item : header_sei) seen_sei[item.type] = true;
    const auto strip_hdr_sei = [](std::vector<lpb::media::preserved_sei_message>& list) {
        std::erase_if(list, [](const auto& item) {
            if (item.type == 137U || item.type == 144U) return true;
            if (item.type == 4U) {
                const auto& p = item.payload;
                const bool is_a53 = p.size() >= 8U && p[0] == 0xB5U && p[1] == 0U && p[2] == 0x31U &&
                                    p[3] == 'G' && p[4] == 'A' && p[5] == '9' && p[6] == '4' && p[7] == 3U;
                return !is_a53;
            }
            return false;
        });
    };
    if (hdr_to_sdr) {
        strip_hdr_sei(header_sei);
    }
    std::array<std::vector<uint8_t>, 145> static_sei;
    const auto validate_static_sei = [&](std::span<const lpb::media::preserved_sei_message> entries) {
        for (const auto& item : entries) {
            if (item.type != 137U && item.type != 144U) continue;
            auto& prior = static_sei[item.type];
            if (!prior.empty() && prior != item.payload) return false;
            prior = item.payload;
        }
        return true;
    };
    if (!validate_static_sei(header_sei) || !lpb::media::sei_metadata_supports_target(header_sei,
            request->target_codec == LPB_VIDEO_SIDECAR_CODEC_HEVC)) return LPB_VIDEO_SIDECAR_UNSUPPORTED;
    const auto pending_bytes_fit = [&](std::span<const lpb::media::preserved_sei_message> extra) {
        size_t bytes = 0U, messages = 0U;
        const auto add = [&](std::span<const lpb::media::preserved_sei_message> entries) {
            for (const auto& item : entries) {
                if (++messages > lpb::media::sei_pending_message_budget) return false;
                if (item.payload.size() > lpb::media::sei_pending_byte_budget - bytes) return false;
                bytes += item.payload.size();
            }
            return true;
        };
        if (!add(extra) || !add(header_sei)) return false;
        for (const auto& entry : pending_sei) if (!add(entry.second)) return false;
        return true;
    };
    const auto scale_frame = [&](AVFrame* destination) {
        if (!hdr_to_sdr)
            return sws_scale(scaler.get(), decoded->data, decoded->linesize, 0,
                decoder_context->height, destination->data, destination->linesize) == destination->height;
        const auto agrees = [](int actual, int expected) { return actual == 2 || actual == expected; };
        if (!agrees(decoded->color_primaries, request->source_color_primaries) ||
            !agrees(decoded->color_trc, request->source_color_transfer) ||
            !agrees(decoded->colorspace, request->source_color_matrix) ||
            (decoded->color_range != AVCOL_RANGE_UNSPECIFIED && decoded->color_range != request->source_color_range)) return false;
        decoded->color_range = static_cast<AVColorRange>(request->source_color_range);
        decoded->color_primaries = static_cast<AVColorPrimaries>(request->source_color_primaries);
        decoded->color_trc = static_cast<AVColorTransferCharacteristic>(request->source_color_transfer);
        decoded->colorspace = static_cast<AVColorSpace>(request->source_color_matrix);
        destination->color_range = encoder_context->color_range;
        destination->color_primaries = encoder_context->color_primaries;
        destination->color_trc = encoder_context->color_trc;
        destination->colorspace = encoder_context->colorspace;
        destination->chroma_location = encoder_context->chroma_sample_location;
        return sws_scale_frame(scaler.get(), destination, decoded.get()) >= 0;
    };
    const auto attach_header_sei = [&](int64_t pts) {
        if (header_sei.empty() && !hdr_to_sdr) return true;
        if (pts == AV_NOPTS_VALUE) return header_sei.empty() && !hdr_to_sdr;
        auto& destination = pending_sei[pts];
        destination.insert(destination.begin(), std::make_move_iterator(header_sei.begin()), std::make_move_iterator(header_sei.end()));
        header_sei.clear();
        if (hdr_to_sdr) {
            strip_hdr_sei(destination);
            if (destination.empty()) pending_sei.erase(pts);
        }
        return true;
    };
    const auto prepare_and_encode_decoded = [&]() -> int32_t {
        const auto current = pending_sei.find(decoded->pts);
        const std::span<const lpb::media::preserved_sei_message> frame_metadata = current == pending_sei.end()
            ? std::span<const lpb::media::preserved_sei_message>{} : current->second;
        if (decoded->format != source_format ||
            (decoded->chroma_location != AVCHROMA_LOC_UNSPECIFIED &&
             decoded->chroma_location != encoder_context->chroma_sample_location) ||
            !frame_hdr_matches_container(decoded.get(), input_video->codecpar,
                request->target_codec == LPB_VIDEO_SIDECAR_CODEC_HEVC, seen_sei, frame_metadata,
                hdr_to_sdr, source_has_dovi_conf && compatible_profile))
        {
            return LPB_VIDEO_SIDECAR_UNSUPPORTED;
        }
        operation_result = av_frame_make_writable(converted.get());
        if (operation_result < 0)
        {
            result_info->library_error = operation_result;
            return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
        }
        AVFrame* planar_target = needs_pack_scale ? planar_transformed.get() : converted.get();
        if (needs_pack_scale)
        {
            operation_result = av_frame_make_writable(planar_transformed.get());
            if (operation_result < 0)
            {
                result_info->library_error = operation_result;
                return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
            }
        }
        AVFrame* scale_dst = transform_pixels ? pre_rotated.get() : planar_target;
        if (transform_pixels)
        {
            operation_result = av_frame_make_writable(pre_rotated.get());
            if (operation_result < 0)
            {
                result_info->library_error = operation_result;
                return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
            }
        }
        if (!scale_frame(scale_dst))
        {
            return LPB_VIDEO_SIDECAR_ENCODE_FAILURE;
        }
        if (transform_pixels)
        {
            if (!transform_frame(pre_rotated.get(), planar_target, working_depth))
            {
                return LPB_VIDEO_SIDECAR_UNSUPPORTED;
            }
        }
        if (needs_pack_scale)
        {
            if (sws_scale(pack_scaler.get(), planar_transformed->data, planar_transformed->linesize,
                    0, encoder_context->height, converted->data, converted->linesize) != encoder_context->height)
            {
                return LPB_VIDEO_SIDECAR_ENCODE_FAILURE;
            }
        }
        const int64_t frame_timestamp = decoded->pts != AV_NOPTS_VALUE ? decoded->pts : decoded->best_effort_timestamp;
        converted->pts = frame_timestamp == AV_NOPTS_VALUE
            ? AV_NOPTS_VALUE
            : av_rescale_q(frame_timestamp, input_video->time_base, encoder_context->time_base);
        if (decoded->duration <= 0) return LPB_VIDEO_SIDECAR_UNSUPPORTED;
        converted->duration = av_rescale_q(decoded->duration, input_video->time_base, encoder_context->time_base);
        if (converted->duration <= 0) return LPB_VIDEO_SIDECAR_UNSUPPORTED;
        if (all_intra && selected_backend_kind != EncoderBackendKind::Software)
        {
            converted->pict_type = AV_PICTURE_TYPE_I;
            converted->flags |= AV_FRAME_FLAG_KEY;
        }
        else
        {
            converted->pict_type = AV_PICTURE_TYPE_NONE;
            converted->flags &= ~AV_FRAME_FLAG_KEY;
        }
        if (!attach_header_sei(converted->pts)) return LPB_VIDEO_SIDECAR_UNSUPPORTED;
        operation_result = encode_frame(
            encoder_context.get(), output.get(), output_video, converted.get(), encoded_packet_count, pending_sei);
        av_frame_unref(decoded.get());
        if (operation_result < 0)
        {
            result_info->library_error = operation_result;
            return LPB_VIDEO_SIDECAR_ENCODE_FAILURE;
        }
        ++result_info->video_frames;
        return LPB_VIDEO_SIDECAR_OK;
    };
    while ((operation_result = av_read_frame(input.get(), input_packet.get())) >= 0)
    {
        if (check_cancelled(callbacks, result_info))
        {
            av_packet_unref(input_packet.get());
            return result_info->status == LPB_VIDEO_SIDECAR_IO_FAILURE
                ? LPB_VIDEO_SIDECAR_IO_FAILURE
                : LPB_VIDEO_SIDECAR_CANCELLED;
        }
        const int stream_index = input_packet->stream_index;
        if (stream_index < 0 || static_cast<size_t>(stream_index) >= stream_map.size())
        {
            av_packet_unref(input_packet.get());
            return LPB_VIDEO_SIDECAR_DECODE_FAILURE;
        }
        if (stream_index == video_index)
        {
            if (is_stream_copy)
            {
                input_packet->stream_index = output_video->index;
                av_packet_rescale_ts(input_packet.get(), input_video->time_base, output_video->time_base);
                operation_result = av_interleaved_write_frame(output.get(), input_packet.get());
                av_packet_unref(input_packet.get());
                if (operation_result < 0)
                {
                    result_info->library_error = operation_result;
                    return LPB_VIDEO_SIDECAR_MUX_FAILURE;
                }
                ++result_info->video_frames;
                continue;
            }
            std::vector<lpb::media::preserved_sei_message> metadata;
            std::span<const uint8_t> sei_packet(input_packet->data, static_cast<size_t>(input_packet->size));
            std::vector<uint8_t> filtered_dovi_packet;
            if (source_has_dovi_conf && compatible_profile && source_hevc) {
                size_t nal_pos = 0U;
                bool packet_ok = true;
                while (nal_pos < sei_packet.size()) {
                    if (sei_packet.size() - nal_pos < length_bytes) { packet_ok = false; break; }
                    uint32_t nal_len = 0U;
                    for (unsigned b = 0U; b < length_bytes; ++b) nal_len = (nal_len << 8U) | sei_packet[nal_pos + b];
                    if (nal_len < 2U || nal_len > sei_packet.size() - nal_pos - length_bytes) { packet_ok = false; break; }
                    const uint8_t nal_type = static_cast<uint8_t>((sei_packet[nal_pos + length_bytes] >> 1U) & 0x3fU);
                    if (nal_type != 62U) {
                        filtered_dovi_packet.insert(filtered_dovi_packet.end(),
                            sei_packet.begin() + static_cast<std::ptrdiff_t>(nal_pos),
                            sei_packet.begin() + static_cast<std::ptrdiff_t>(nal_pos + length_bytes + nal_len));
                    }
                    nal_pos += length_bytes + nal_len;
                }
                if (!packet_ok) return LPB_VIDEO_SIDECAR_UNSUPPORTED;
                sei_packet = filtered_dovi_packet;
            }
            if (!lpb::media::collect_packet_sei(
                    sei_packet, length_bytes, source_hevc, metadata, false, verified_transfer))
                return LPB_VIDEO_SIDECAR_UNSUPPORTED;
            if (hdr_to_sdr) {
                strip_hdr_sei(metadata);
            }
            if (!lpb::media::sei_metadata_supports_target(metadata,
                    request->target_codec == LPB_VIDEO_SIDECAR_CODEC_HEVC)) return LPB_VIDEO_SIDECAR_UNSUPPORTED;
            if (!metadata.empty()) {
                if (!pending_bytes_fit(metadata) || !validate_static_sei(metadata)) return LPB_VIDEO_SIDECAR_UNSUPPORTED;
                for (const auto& item : metadata) seen_sei[item.type] = true;
                if ((input_packet->flags & AV_PKT_FLAG_DISCARD) != 0) {
                    // ISO edit-list preroll is decoded for references, not an
                    // output picture. Keep persistent static HDR for the first
                    // visible frame; picture-local metadata has no output owner.
                    for (auto& item : metadata) {
                        if ((item.type == 137U || item.type == 144U) &&
                            std::none_of(header_sei.begin(), header_sei.end(), [&](const auto& prior) { return prior.type == item.type; }))
                            header_sei.push_back(std::move(item));
                    }
                } else {
                    if (input_packet->pts == AV_NOPTS_VALUE || pending_sei.size() >= 1024U ||
                        !pending_sei.emplace(input_packet->pts, std::move(metadata)).second) return LPB_VIDEO_SIDECAR_UNSUPPORTED;
                }
            }
            operation_result = avcodec_send_packet(decoder_context.get(), input_packet.get());
            av_packet_unref(input_packet.get());
            if (operation_result < 0)
            {
                result_info->library_error = operation_result;
                return LPB_VIDEO_SIDECAR_DECODE_FAILURE;
            }
            while ((operation_result = avcodec_receive_frame(decoder_context.get(), decoded.get())) >= 0)
            {
                const int32_t frame_status = prepare_and_encode_decoded();
                if (frame_status != LPB_VIDEO_SIDECAR_OK)
                {
                    return frame_status;
                }
            }
            if (operation_result != AVERROR(EAGAIN) && operation_result != AVERROR_EOF)
            {
                result_info->library_error = operation_result;
                return LPB_VIDEO_SIDECAR_DECODE_FAILURE;
            }
            operation_result = 0;
            continue;
        }

        if(audio_transcode && stream_index==primary_audio_index) {
            operation_result=audio_pipeline.push(input_packet.get());
            av_packet_unref(input_packet.get());
            if(operation_result<0) {
                result_info->library_error=operation_result;
                return operation_result==AVERROR(ENOSYS)?LPB_VIDEO_SIDECAR_UNSUPPORTED:LPB_VIDEO_SIDECAR_ENCODE_FAILURE;
            }
            continue;
        }
        const int mapped_stream = stream_map[static_cast<size_t>(stream_index)];
        if (mapped_stream == -2)
        {
            av_packet_unref(input_packet.get());
            continue;
        }
        if (mapped_stream < 0)
        {
            av_packet_unref(input_packet.get());
            return LPB_VIDEO_SIDECAR_UNSUPPORTED;
        }
        AVStream* input_stream = input->streams[static_cast<size_t>(stream_index)];
        AVStream* output_stream = output->streams[static_cast<size_t>(mapped_stream)];
        av_packet_rescale_ts(input_packet.get(), input_stream->time_base, output_stream->time_base);
        input_packet->stream_index = mapped_stream;
        input_packet->pos = -1;
        operation_result = av_interleaved_write_frame(output.get(), input_packet.get());
        av_packet_unref(input_packet.get());
        if (operation_result < 0)
        {
            result_info->library_error = operation_result;
            return LPB_VIDEO_SIDECAR_MUX_FAILURE;
        }
        if (input_stream->codecpar->codec_type == AVMEDIA_TYPE_AUDIO)
        {
            ++result_info->audio_packets;
        }
        else
        {
            ++result_info->other_packets;
        }
    }
    if (operation_result != AVERROR_EOF)
    {
        result_info->library_error = operation_result;
        return map_error(operation_result, result_info);
    }

    if (!is_stream_copy)
    {
        operation_result = avcodec_send_packet(decoder_context.get(), nullptr);
        if (operation_result < 0 && operation_result != AVERROR_EOF)
        {
            result_info->library_error = operation_result;
            return LPB_VIDEO_SIDECAR_DECODE_FAILURE;
        }
        while ((operation_result = avcodec_receive_frame(decoder_context.get(), decoded.get())) >= 0)
        {
            const int32_t frame_status = prepare_and_encode_decoded();
            if (frame_status != LPB_VIDEO_SIDECAR_OK)
            {
                return frame_status;
            }
        }
        if (operation_result != AVERROR(EAGAIN) && operation_result != AVERROR_EOF)
        {
            result_info->library_error = operation_result;
            return LPB_VIDEO_SIDECAR_DECODE_FAILURE;
        }

        operation_result = avcodec_send_frame(encoder_context.get(), nullptr);
        if (operation_result < 0 && operation_result != AVERROR_EOF)
        {
            result_info->library_error = operation_result;
            return LPB_VIDEO_SIDECAR_ENCODE_FAILURE;
        }
        operation_result = write_encoded_packets(
            encoder_context.get(), output.get(), output_video, encoded_packet_count, pending_sei);
        if (operation_result < 0)
        {
            result_info->library_error = operation_result;
            return LPB_VIDEO_SIDECAR_ENCODE_FAILURE;
        }

        if (!pending_sei.empty() || !header_sei.empty() || result_info->video_frames == 0U) return LPB_VIDEO_SIDECAR_UNSUPPORTED;
    }
    else
    {
        if (result_info->video_frames == 0U) return LPB_VIDEO_SIDECAR_UNSUPPORTED;
    }

    if(audio_transcode) {
        operation_result=audio_pipeline.finish();
        if(operation_result<0) {
            result_info->library_error=operation_result;
            return operation_result==AVERROR(ENOSYS)?LPB_VIDEO_SIDECAR_UNSUPPORTED:LPB_VIDEO_SIDECAR_ENCODE_FAILURE;
        }
    }
    if (check_cancelled(callbacks, result_info))
    {
        return result_info->status == LPB_VIDEO_SIDECAR_IO_FAILURE
            ? LPB_VIDEO_SIDECAR_IO_FAILURE
            : LPB_VIDEO_SIDECAR_CANCELLED;
    }
    operation_result = av_write_trailer(output.get());
    if (operation_result < 0)
    {
        result_info->library_error = operation_result;
        return LPB_VIDEO_SIDECAR_MUX_FAILURE;
    }
    avio_flush(output_io.get());
    if (output_io->error < 0)
    {
        result_info->library_error = output_io->error;
        return LPB_VIDEO_SIDECAR_IO_FAILURE;
    }

    uint64_t output_bytes = 0;
    try
    {
        operation_result = callbacks->output_size(callbacks->output_context, &output_bytes);
    }
    catch (...)
    {
        operation_result = LPB_VIDEO_SIDECAR_IO_ERROR;
    }
    if (operation_result != LPB_VIDEO_SIDECAR_IO_OK || output_bytes == 0U)
    {
        return LPB_VIDEO_SIDECAR_IO_FAILURE;
    }

    result_info->output_bytes = output_bytes;
    result_info->reserved[0] = dropped_aux_video;
    result_info->reserved[1] = dropped_mebx;
    result_info->reserved[2] = dropped_other;
    result_info->reserved[3] =
        (is_stream_copy ? static_cast<uint32_t>(LPB_VIDEO_SIDECAR_RESULT_FLAG_STREAM_COPIED) : 0U) |
        (hw_fallback ? static_cast<uint32_t>(LPB_VIDEO_SIDECAR_RESULT_FLAG_HW_FALLBACK) : 0U);
    if (hw_fallback)
    {
        result_info->library_error = hw_fallback_error;
    }
    result_info->status = LPB_VIDEO_SIDECAR_OK;
    (void)encoded_packet_count;
    return LPB_VIDEO_SIDECAR_OK;
}

uint32_t supported_capabilities() noexcept
{
    uint32_t flags = LPB_VIDEO_SIDECAR_CAP_TRANSCODE;
    const AVCodec* h264 = avcodec_find_encoder_by_name("libx264");
    const AVCodec* hevc = avcodec_find_encoder_by_name("libx265");
    if (h264 != nullptr)
    {
        flags |= LPB_VIDEO_SIDECAR_CAP_H264;
        if (encoder_supports_pixel_format(h264, AV_PIX_FMT_YUV420P10LE))
        {
            flags |= LPB_VIDEO_SIDECAR_CAP_H264_10BIT;
        }
    }
    if (hevc != nullptr)
    {
        flags |= LPB_VIDEO_SIDECAR_CAP_HEVC;
        if (encoder_supports_pixel_format(hevc, AV_PIX_FMT_YUV420P10LE))
        {
            flags |= LPB_VIDEO_SIDECAR_CAP_HEVC_10BIT;
        }
    }
    if (avcodec_find_encoder_by_name("h264_nvenc") != nullptr) flags |= LPB_VIDEO_SIDECAR_CAP_HW_H264_NVENC;
    if (avcodec_find_encoder_by_name("hevc_nvenc") != nullptr) flags |= LPB_VIDEO_SIDECAR_CAP_HW_HEVC_NVENC;
    if (avcodec_find_encoder_by_name("h264_mf") != nullptr) flags |= LPB_VIDEO_SIDECAR_CAP_HW_H264_MF;
    if (avcodec_find_encoder_by_name("hevc_mf") != nullptr) flags |= LPB_VIDEO_SIDECAR_CAP_HW_HEVC_MF;
    return flags;
}


void compute_target_dimensions(int src_w, int src_h, uint32_t max_dimension, int& out_w, int& out_h) noexcept
{
    if (max_dimension == 0U || src_w <= 0 || src_h <= 0 ||
        static_cast<uint32_t>(std::max(src_w, src_h)) <= max_dimension)
    {
        out_w = src_w;
        out_h = src_h;
        return;
    }
    if (src_w >= src_h)
    {
        out_w = static_cast<int>(max_dimension);
        out_h = static_cast<int>(std::llround(static_cast<double>(src_h) * max_dimension / src_w));
    }
    else
    {
        out_h = static_cast<int>(max_dimension);
        out_w = static_cast<int>(std::llround(static_cast<double>(src_w) * max_dimension / src_h));
    }
    out_w = std::max(2, out_w & ~1);
    out_h = std::max(2, out_h & ~1);
}

int32_t emit_rgb24_frame(
    const AVFrame* src,
    const AVCodecParameters* stream_codecpar,
    int rot_cw,
    uint32_t reflection,
    uint32_t max_dimension,
    uint32_t emit_index,
    int64_t pts_us,
    lpb_video_sidecar_frame_callback_v1 frame_callback,
    void* frame_callback_context,
    uint32_t& out_w_u,
    uint32_t& out_h_u,
    int32_t& library_error) noexcept
{
    if (src == nullptr || src->width <= 0 || src->height <= 0 || frame_callback == nullptr)
        return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;

    const AVPixelFormat src_fmt = static_cast<AVPixelFormat>(src->format);
    const unsigned int src_depth = pixel_depth(src_fmt);
    if (src_depth == 0U) return LPB_VIDEO_SIDECAR_UNSUPPORTED;

    Frame planar_src(nullptr, free_frame);
    Frame rotated(nullptr, free_frame);
    const AVFrame* upright = src;

    if (rot_cw != 0 || reflection != 0U)
    {
        const AVPixFmtDescriptor* desc = av_pix_fmt_desc_get(src_fmt);
        const bool is_3plane_yuv = desc != nullptr &&
            (desc->flags & AV_PIX_FMT_FLAG_PLANAR) != 0U &&
            (desc->flags & (AV_PIX_FMT_FLAG_RGB | AV_PIX_FMT_FLAG_PAL | AV_PIX_FMT_FLAG_HWACCEL)) == 0U &&
            desc->nb_components == 3 &&
            desc->comp[0].plane == 0 && desc->comp[1].plane == 1 && desc->comp[2].plane == 2 &&
            (src_depth == 8U || src_depth == 10U || src_depth == 12U || src_depth == 16U);

        const AVFrame* rotate_input = src;
        unsigned int rotate_depth = src_depth;
        if (!is_3plane_yuv)
        {
            const AVPixelFormat target_planar = src_depth > 8U ? AV_PIX_FMT_YUV420P10LE : AV_PIX_FMT_YUV420P;
            rotate_depth = src_depth > 8U ? 10U : 8U;
            planar_src.reset(av_frame_alloc());
            if (!planar_src) return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
            planar_src->format = target_planar;
            planar_src->width = src->width;
            planar_src->height = src->height;
            planar_src->color_range = src->color_range;
            planar_src->color_primaries = src->color_primaries;
            planar_src->color_trc = src->color_trc;
            planar_src->colorspace = src->colorspace;
            const int alloc_res = av_frame_get_buffer(planar_src.get(), 32);
            if (alloc_res < 0) { library_error = alloc_res; return LPB_VIDEO_SIDECAR_INTERNAL_ERROR; }
            ScaleContext prep(sws_getContext(
                src->width, src->height, src_fmt,
                src->width, src->height, target_planar,
                SWS_BICUBIC, nullptr, nullptr, nullptr), free_scale);
            if (!prep) return LPB_VIDEO_SIDECAR_UNSUPPORTED;
            sws_scale(prep.get(), src->data, src->linesize, 0, src->height, planar_src->data, planar_src->linesize);
            rotate_input = planar_src.get();
        }

        const bool swap = (rot_cw == 90 || rot_cw == 270);
        rotated.reset(av_frame_alloc());
        if (!rotated) return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
        rotated->format = rotate_input->format;
        rotated->width = swap ? rotate_input->height : rotate_input->width;
        rotated->height = swap ? rotate_input->width : rotate_input->height;
        rotated->color_range = rotate_input->color_range;
        rotated->color_primaries = rotate_input->color_primaries;
        rotated->color_trc = rotate_input->color_trc;
        rotated->colorspace = rotate_input->colorspace;
        rotated->chroma_location = rotate_input->chroma_location;
        const int alloc_res = av_frame_get_buffer(rotated.get(), 32);
        if (alloc_res < 0) { library_error = alloc_res; return LPB_VIDEO_SIDECAR_INTERNAL_ERROR; }
        if (!rotate_frame(rotate_input, rotated.get(), rot_cw, rotate_depth, reflection))
            return LPB_VIDEO_SIDECAR_UNSUPPORTED;
        upright = rotated.get();
    }

    int out_w = 0;
    int out_h = 0;
    compute_target_dimensions(upright->width, upright->height, max_dimension, out_w, out_h);

    const AVColorTransferCharacteristic eff_trc =
        (upright->color_trc != AVCOL_TRC_UNSPECIFIED)
            ? upright->color_trc
            : (stream_codecpar != nullptr ? stream_codecpar->color_trc : AVCOL_TRC_UNSPECIFIED);
    AVColorPrimaries eff_pri =
        (upright->color_primaries != AVCOL_PRI_UNSPECIFIED)
            ? upright->color_primaries
            : (stream_codecpar != nullptr ? stream_codecpar->color_primaries : AVCOL_PRI_UNSPECIFIED);
    if (eff_pri == AVCOL_PRI_UNSPECIFIED &&
        (eff_trc == AVCOL_TRC_ARIB_STD_B67 || eff_trc == AVCOL_TRC_SMPTE2084))
    {
        eff_pri = AVCOL_PRI_BT2020;
    }
    AVColorSpace eff_spc =
        (upright->colorspace != AVCOL_SPC_UNSPECIFIED)
            ? upright->colorspace
            : (stream_codecpar != nullptr ? stream_codecpar->color_space : AVCOL_SPC_UNSPECIFIED);
    if (eff_spc == AVCOL_SPC_UNSPECIFIED && eff_pri == AVCOL_PRI_BT2020)
        eff_spc = AVCOL_SPC_BT2020_NCL;
    const AVColorRange eff_range =
        (upright->color_range != AVCOL_RANGE_UNSPECIFIED)
            ? upright->color_range
            : (stream_codecpar != nullptr && stream_codecpar->color_range != AVCOL_RANGE_UNSPECIFIED
                ? stream_codecpar->color_range
                : AVCOL_RANGE_MPEG);

    Frame sdr_yuv(nullptr, free_frame);
    const AVFrame* rgb_input = upright;
    const bool is_hdr = eff_trc == AVCOL_TRC_ARIB_STD_B67 ||
        eff_trc == AVCOL_TRC_SMPTE2084 ||
        eff_pri == AVCOL_PRI_BT2020 ||
        pixel_depth(static_cast<AVPixelFormat>(upright->format)) > 8U;

    if (is_hdr)
    {
        Frame hdr_src(av_frame_clone(upright), free_frame);
        sdr_yuv.reset(av_frame_alloc());
        if (!hdr_src || !sdr_yuv) return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
        hdr_src->color_trc = eff_trc;
        hdr_src->color_primaries = eff_pri;
        hdr_src->colorspace = eff_spc;
        hdr_src->color_range = eff_range;

        sdr_yuv->format = AV_PIX_FMT_YUV420P;
        sdr_yuv->width = out_w;
        sdr_yuv->height = out_h;
        sdr_yuv->color_range = AVCOL_RANGE_MPEG;
        sdr_yuv->color_primaries = AVCOL_PRI_BT709;
        sdr_yuv->color_trc = AVCOL_TRC_BT709;
        sdr_yuv->colorspace = AVCOL_SPC_BT709;
        const int alloc_res = av_frame_get_buffer(sdr_yuv.get(), 32);
        if (alloc_res < 0) { library_error = alloc_res; return LPB_VIDEO_SIDECAR_INTERNAL_ERROR; }

        ScaleContext dynamic_scaler(sws_alloc_context(), free_scale);
        if (!dynamic_scaler)
        {
            return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
        }
        dynamic_scaler->intent = SWS_INTENT_PERCEPTUAL;
        dynamic_scaler->threads = 4;
        const int scale_res = sws_scale_frame(dynamic_scaler.get(), sdr_yuv.get(), hdr_src.get());
        if (scale_res < 0)
        {
            library_error = scale_res;
            return LPB_VIDEO_SIDECAR_DECODE_FAILURE;
        }
        rgb_input = sdr_yuv.get();
    }

    Frame rgb(av_frame_alloc(), free_frame);
    if (!rgb) return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
    rgb->format = AV_PIX_FMT_RGB24;
    rgb->width = out_w;
    rgb->height = out_h;
    const int rgb_alloc = av_frame_get_buffer(rgb.get(), 32);
    if (rgb_alloc < 0) { library_error = rgb_alloc; return LPB_VIDEO_SIDECAR_INTERNAL_ERROR; }

    ScaleContext to_rgb(sws_getContext(
        rgb_input->width, rgb_input->height, static_cast<AVPixelFormat>(rgb_input->format),
        out_w, out_h, AV_PIX_FMT_RGB24,
        SWS_BICUBIC, nullptr, nullptr, nullptr), free_scale);
    if (!to_rgb) return LPB_VIDEO_SIDECAR_UNSUPPORTED;

    const AVColorSpace rgb_in_spc = is_hdr ? rgb_input->colorspace : eff_spc;
    const AVColorRange rgb_in_range = is_hdr ? rgb_input->color_range : eff_range;
    int cs = SWS_CS_ITU709;
    if (rgb_in_spc == AVCOL_SPC_BT470BG || rgb_in_spc == AVCOL_SPC_SMPTE170M)
        cs = SWS_CS_ITU601;
    else if (rgb_in_spc == AVCOL_SPC_BT2020_NCL || rgb_in_spc == AVCOL_SPC_BT2020_CL)
        cs = SWS_CS_BT2020;
    else if (rgb_in_spc == AVCOL_SPC_UNSPECIFIED && std::max(rgb_input->width, rgb_input->height) < 720)
        cs = SWS_CS_ITU601;
    const int src_range = rgb_in_range == AVCOL_RANGE_JPEG ? 1 : 0;
    sws_setColorspaceDetails(to_rgb.get(),
        sws_getCoefficients(cs), src_range,
        sws_getCoefficients(SWS_CS_DEFAULT), 1,
        0, 1 << 16, 1 << 16);

    const int scaled_h = sws_scale(to_rgb.get(), rgb_input->data, rgb_input->linesize, 0,
        rgb_input->height, rgb->data, rgb->linesize);
    if (scaled_h != out_h) return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;

    out_w_u = static_cast<uint32_t>(out_w);
    out_h_u = static_cast<uint32_t>(out_h);
    int32_t cb_status = LPB_VIDEO_SIDECAR_IO_ERROR;
    try
    {
        cb_status = frame_callback(
            frame_callback_context,
            emit_index,
            pts_us,
            out_w_u,
            out_h_u,
            rgb->data[0],
            static_cast<uint32_t>(rgb->linesize[0]));
    }
    catch (...)
    {
        return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
    }
    if (cb_status == LPB_VIDEO_SIDECAR_IO_CANCELLED) return LPB_VIDEO_SIDECAR_CANCELLED;
    if (cb_status != LPB_VIDEO_SIDECAR_IO_OK) return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
    return LPB_VIDEO_SIDECAR_OK;
}

int32_t extract_frames_impl(
    const lpb_video_sidecar_extract_frames_request_v1* request,
    const lpb_video_sidecar_io_v1* io,
    lpb_video_sidecar_frame_callback_v1 frame_callback,
    void* frame_callback_context,
    lpb_video_sidecar_extract_frames_result_v1* result_info)
{
    if (request == nullptr || request->struct_size < sizeof(lpb_video_sidecar_extract_frames_request_v1) ||
        io == nullptr || io->struct_size < sizeof(lpb_video_sidecar_io_v1) ||
        io->input_read == nullptr || io->input_seek == nullptr || io->input_size == nullptr ||
        io->is_cancelled == nullptr || frame_callback == nullptr ||
        (request->mode != 0U && request->mode != 1U))
    {
        return LPB_VIDEO_SIDECAR_INVALID_ARGUMENT;
    }
    for (uint32_t v : request->reserved)
        if (v != 0U) return LPB_VIDEO_SIDECAR_INVALID_ARGUMENT;

    IoState input_io_state{io};
    AvioContext input_io = create_input_io(&input_io_state);
    if (!input_io) return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;

    InputFormat input(nullptr, close_input);
    AVFormatContext* input_raw = avformat_alloc_context();
    if (input_raw == nullptr) return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
    input_raw->pb = input_io.get();
    input_raw->flags |= AVFMT_FLAG_CUSTOM_IO;
    int op = avformat_open_input(&input_raw, nullptr, nullptr, nullptr);
    if (op < 0 || input_raw == nullptr)
    {
        result_info->library_error = op;
        return LPB_VIDEO_SIDECAR_DECODE_FAILURE;
    }
    input.reset(input_raw);
    op = avformat_find_stream_info(input.get(), nullptr);
    if (op < 0)
    {
        result_info->library_error = op;
        return op == AVERROR_EXIT ? LPB_VIDEO_SIDECAR_CANCELLED : LPB_VIDEO_SIDECAR_DECODE_FAILURE;
    }

    const int video_index = av_find_best_stream(input.get(), AVMEDIA_TYPE_VIDEO, -1, -1, nullptr, 0);
    if (video_index < 0)
    {
        result_info->library_error = video_index;
        return LPB_VIDEO_SIDECAR_UNSUPPORTED;
    }
    AVStream* input_video = input->streams[video_index];
    if (input_video == nullptr || input_video->codecpar == nullptr ||
        input_video->time_base.num <= 0 || input_video->time_base.den <= 0 ||
        input_video->codecpar->width <= 0 || input_video->codecpar->height <= 0)
    {
        return LPB_VIDEO_SIDECAR_UNSUPPORTED;
    }

    const AVCodec* decoder = avcodec_find_decoder(input_video->codecpar->codec_id);
    if (decoder == nullptr) return LPB_VIDEO_SIDECAR_UNSUPPORTED;
    CodecContext decoder_context(avcodec_alloc_context3(decoder), free_codec);
    if (!decoder_context) return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
    if ((op = avcodec_parameters_to_context(decoder_context.get(), input_video->codecpar)) < 0 ||
        (op = avcodec_open2(decoder_context.get(), decoder, nullptr)) < 0)
    {
        result_info->library_error = op;
        return LPB_VIDEO_SIDECAR_DECODE_FAILURE;
    }

    int rot_cw = 0;
    uint32_t reflection = 0U;
    extract_stream_orientation(input_video, rot_cw, reflection);

    Frame decoded(av_frame_alloc(), free_frame);
    Packet pkt(av_packet_alloc(), free_packet);
    if (!decoded || !pkt) return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;

    bool has_base_pts = false;
    int64_t base_pts = 0;
    int64_t last_pts_us = 0;
    uint32_t frame_index = 0U;
    const uint32_t effective_max_frames = request->max_frames == 0U ? 300U : request->max_frames;

    Frame best_frame(nullptr, free_frame);
    int64_t best_pts_us = 0;
    uint32_t best_frame_index = 0U;
    int64_t best_diff = (std::numeric_limits<int64_t>::max)();

    const AVRational us_tb{1, 1000000};
    int64_t fallback_step_us = 33333;
    if (input_video->avg_frame_rate.num > 0 && input_video->avg_frame_rate.den > 0)
    {
        fallback_step_us = std::max<int64_t>(1,
            av_rescale_q(1, AVRational{input_video->avg_frame_rate.den, input_video->avg_frame_rate.num}, us_tb));
    }

    const auto check_cancel_extract = [&]() noexcept -> bool {
        bool cancelled = false;
        if (!query_cancelled(io, cancelled))
        {
            result_info->library_error = AVERROR(EIO);
            return true;
        }
        if (cancelled)
        {
            result_info->library_error = AVERROR_EXIT;
            return true;
        }
        return false;
    };

    const auto process_decoded_frame = [&]() -> int32_t {
        const int64_t raw_pts = decoded->best_effort_timestamp != AV_NOPTS_VALUE
            ? decoded->best_effort_timestamp
            : decoded->pts;
        int64_t pts_us = 0;
        if (raw_pts != AV_NOPTS_VALUE)
        {
            if (!has_base_pts) { has_base_pts = true; base_pts = raw_pts; }
            // Round up to microsecond precision so SelectedPtsUs never lands
            // sub-microsecond before the frame's ISOBMFF presentation interval
            // (matching neutral_timing.cpp's ceiling_microseconds).
            pts_us = raw_pts > base_pts
                ? av_rescale_q_rnd(raw_pts - base_pts, input_video->time_base, us_tb, AV_ROUND_UP)
                : 0;
        }
        else
        {
            pts_us = static_cast<int64_t>(frame_index) * fallback_step_us;
        }
        const int64_t frame_dur_us = decoded->duration > 0
            ? av_rescale_q(decoded->duration, input_video->time_base, us_tb)
            : fallback_step_us;
        last_pts_us = std::max(last_pts_us, pts_us + std::max<int64_t>(0, frame_dur_us));

        if (request->mode == 0U)
        {
            if (request->target_frame_index >= 0)
            {
                if (frame_index == static_cast<uint32_t>(request->target_frame_index))
                {
                    best_frame.reset(av_frame_clone(decoded.get()));
                    if (!best_frame) return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
                    best_pts_us = pts_us;
                    best_frame_index = frame_index;
                }
            }
            else
            {
                const int64_t target = std::max<int64_t>(0, request->target_pts_us);
                const int64_t diff = pts_us >= target ? (pts_us - target) : (target - pts_us);
                if (!best_frame || diff < best_diff)
                {
                    best_frame.reset(av_frame_clone(decoded.get()));
                    if (!best_frame) return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
                    best_diff = diff;
                    best_pts_us = pts_us;
                    best_frame_index = frame_index;
                }
            }
        }
        else if (result_info->emitted_frames < effective_max_frames)
        {
            int32_t err = 0;
            uint32_t out_w = 0U, out_h = 0U;
            const int32_t emit_res = emit_rgb24_frame(
                decoded.get(), input_video->codecpar, rot_cw, reflection, request->max_dimension,
                frame_index, pts_us, frame_callback, frame_callback_context,
                out_w, out_h, err);
            if (emit_res != LPB_VIDEO_SIDECAR_OK)
            {
                result_info->library_error = err;
                return emit_res;
            }
            result_info->output_width = out_w;
            result_info->output_height = out_h;
            result_info->emitted_frames++;
        }

        ++frame_index;
        return LPB_VIDEO_SIDECAR_OK;
    };

    const auto receive_loop = [&]() -> int32_t {
        for (;;)
        {
            const int recv = avcodec_receive_frame(decoder_context.get(), decoded.get());
            if (recv == AVERROR(EAGAIN) || recv == AVERROR_EOF) return LPB_VIDEO_SIDECAR_OK;
            if (recv < 0) { result_info->library_error = recv; return LPB_VIDEO_SIDECAR_DECODE_FAILURE; }
            const int32_t st = process_decoded_frame();
            av_frame_unref(decoded.get());
            if (st != LPB_VIDEO_SIDECAR_OK) return st;
        }
    };

    for (;;)
    {
        if (check_cancel_extract())
            return result_info->library_error == AVERROR_EXIT ? LPB_VIDEO_SIDECAR_CANCELLED : LPB_VIDEO_SIDECAR_IO_FAILURE;
        const int read_res = av_read_frame(input.get(), pkt.get());
        if (read_res == AVERROR_EOF) break;
        if (read_res < 0)
        {
            result_info->library_error = read_res;
            return read_res == AVERROR_EXIT ? LPB_VIDEO_SIDECAR_CANCELLED : LPB_VIDEO_SIDECAR_DECODE_FAILURE;
        }
        if (pkt->stream_index != video_index)
        {
            av_packet_unref(pkt.get());
            continue;
        }
        const int send_res = avcodec_send_packet(decoder_context.get(), pkt.get());
        av_packet_unref(pkt.get());
        if (send_res < 0)
        {
            result_info->library_error = send_res;
            return LPB_VIDEO_SIDECAR_DECODE_FAILURE;
        }
        const int32_t st = receive_loop();
        if (st != LPB_VIDEO_SIDECAR_OK) return st;
    }

    const int flush_res = avcodec_send_packet(decoder_context.get(), nullptr);
    if (flush_res < 0 && flush_res != AVERROR_EOF)
    {
        result_info->library_error = flush_res;
        return LPB_VIDEO_SIDECAR_DECODE_FAILURE;
    }
    const int32_t flush_st = receive_loop();
    if (flush_st != LPB_VIDEO_SIDECAR_OK) return flush_st;

    if (frame_index == 0U) return LPB_VIDEO_SIDECAR_DECODE_FAILURE;
    result_info->total_frames = frame_index;
    result_info->duration_us = static_cast<uint64_t>(std::max<int64_t>(0, last_pts_us));

    if (request->mode == 0U)
    {
        if (!best_frame)
            return LPB_VIDEO_SIDECAR_INVALID_ARGUMENT;
        int32_t err = 0;
        uint32_t out_w = 0U, out_h = 0U;
        const int32_t emit_res = emit_rgb24_frame(
            best_frame.get(), input_video->codecpar, rot_cw, reflection, request->max_dimension,
            best_frame_index, best_pts_us, frame_callback, frame_callback_context,
            out_w, out_h, err);
        if (emit_res != LPB_VIDEO_SIDECAR_OK)
        {
            result_info->library_error = err;
            return emit_res;
        }
        result_info->output_width = out_w;
        result_info->output_height = out_h;
        result_info->selected_frame_index = best_frame_index;
        result_info->selected_pts_us = best_pts_us;
        result_info->emitted_frames = 1U;
    }

    return LPB_VIDEO_SIDECAR_OK;
}

struct OriMat2x2
{
    int xx;
    int xy;
    int yx;
    int yy;
};

OriMat2x2 mat_mul_2x2(const OriMat2x2& a, const OriMat2x2& b) noexcept
{
    return {
        a.xx * b.xx + a.xy * b.yx,
        a.xx * b.xy + a.xy * b.yy,
        a.yx * b.xx + a.yy * b.yx,
        a.yx * b.xy + a.yy * b.yy
    };
}

OriMat2x2 mat_rot_cw(int rot_cw) noexcept
{
    switch (((rot_cw % 360) + 360) % 360)
    {
    case 90: return {0, -1, 1, 0};
    case 180: return {-1, 0, 0, -1};
    case 270: return {0, 1, -1, 0};
    default: return {1, 0, 0, 1};
    }
}

void compose_video_transform(
    int src_rot_cw,
    uint32_t src_reflection,
    int user_rot_cw,
    bool user_flip_h,
    int& out_rot_cw,
    uint32_t& out_reflection) noexcept
{
    OriMat2x2 src_m = mat_rot_cw(src_rot_cw);
    if (src_reflection == 1U)
        src_m = mat_mul_2x2({-1, 0, 0, 1}, src_m);
    else if (src_reflection == 2U)
        src_m = mat_mul_2x2({1, 0, 0, -1}, src_m);

    OriMat2x2 usr_m = mat_rot_cw(user_rot_cw);
    if (user_flip_h)
        usr_m = mat_mul_2x2({-1, 0, 0, 1}, usr_m);

    const OriMat2x2 total = mat_mul_2x2(usr_m, src_m);
    constexpr int rots[4] = {0, 90, 180, 270};
    for (int r : rots)
    {
        const OriMat2x2 rm = mat_rot_cw(r);
        if (rm.xx == total.xx && rm.xy == total.xy && rm.yx == total.yx && rm.yy == total.yy)
        {
            out_rot_cw = r;
            out_reflection = 0U;
            return;
        }
        const OriMat2x2 fm = mat_mul_2x2({-1, 0, 0, 1}, rm);
        if (fm.xx == total.xx && fm.xy == total.xy && fm.yx == total.yx && fm.yy == total.yy)
        {
            out_rot_cw = r;
            out_reflection = 1U;
            return;
        }
    }
    out_rot_cw = 0;
    out_reflection = 0U;
}

struct AudioEditPipeline
{
    CodecContext decoder{nullptr, free_codec};
    CodecContext encoder{nullptr, free_codec};
    Frame decoded{nullptr, free_frame};
    std::unique_ptr<AVAudioFifo, void(*)(AVAudioFifo*)> fifo{nullptr, av_audio_fifo_free};
    AVStream* source{};
    AVStream* destination{};
    AVFormatContext* output{};
    int64_t next_output{0};
    int64_t origin_us{0};
    int64_t trim_start_us{0};
    int64_t trim_end_us{0};
    int64_t fallback_sample_cursor{0};
    float gain{1.0f};
    bool has_trim{false};

    int open(AVStream* in, AVStream* out, AVFormatContext* mux, int64_t start_us, int64_t end_us, uint32_t volume_percent, int64_t stream_origin_us = 0)
    {
        source = in;
        destination = out;
        output = mux;
        origin_us = std::max<int64_t>(0, stream_origin_us);
        trim_start_us = std::max<int64_t>(0, start_us);
        trim_end_us = end_us;
        has_trim = trim_start_us > 0 || trim_end_us > 0;
        gain = std::clamp(static_cast<float>(volume_percent) / 100.0f, 0.0f, 2.0f);

        if (!in || !in->codecpar || in->time_base.num <= 0 || in->time_base.den <= 0)
            return AVERROR(ENOSYS);

        const AVCodec* dec = avcodec_find_decoder(in->codecpar->codec_id);
        const AVCodec* enc = avcodec_find_encoder_by_name("aac");
        if (!dec || !enc)
            return AVERROR(ENOSYS);

        decoder.reset(avcodec_alloc_context3(dec));
        encoder.reset(avcodec_alloc_context3(enc));
        decoded.reset(av_frame_alloc());
        if (!decoder || !encoder || !decoded)
            return AVERROR(ENOMEM);

        int r = avcodec_parameters_to_context(decoder.get(), in->codecpar);
        if (r < 0) return r;
        if (decoder->ch_layout.order == AV_CHANNEL_ORDER_UNSPEC)
        {
            const int cnt = std::clamp(decoder->ch_layout.nb_channels, 1, 2);
            av_channel_layout_uninit(&decoder->ch_layout);
            av_channel_layout_default(&decoder->ch_layout, cnt);
        }
        decoder->pkt_timebase = in->time_base;
        if ((r = avcodec_open2(decoder.get(), dec, nullptr)) < 0)
            return r;

        encoder->sample_rate = decoder->sample_rate > 0 ? decoder->sample_rate : 48000;
        encoder->sample_fmt = AV_SAMPLE_FMT_FLTP;
        encoder->time_base = AVRational{1, encoder->sample_rate};
        encoder->bit_rate = static_cast<int64_t>(128000) * std::max(1, decoder->ch_layout.nb_channels);
        if ((r = av_channel_layout_copy(&encoder->ch_layout, &decoder->ch_layout)) < 0)
            return r;
        if ((mux->oformat->flags & AVFMT_GLOBALHEADER) != 0)
            encoder->flags |= AV_CODEC_FLAG_GLOBAL_HEADER;
        if ((r = avcodec_open2(encoder.get(), enc, nullptr)) < 0)
            return r;

        if ((r = avcodec_parameters_from_context(out->codecpar, encoder.get())) < 0)
            return r;
        out->codecpar->codec_tag = 0;
        out->time_base = encoder->time_base;

        fifo.reset(av_audio_fifo_alloc(AV_SAMPLE_FMT_FLTP, encoder->ch_layout.nb_channels, 1));
        return fifo ? 0 : AVERROR(ENOMEM);
    }

    int flush_packets()
    {
        Packet pkt(av_packet_alloc(), free_packet);
        if (!pkt) return AVERROR(ENOMEM);
        int r = 0;
        while ((r = avcodec_receive_packet(encoder.get(), pkt.get())) >= 0)
        {
            av_packet_rescale_ts(pkt.get(), encoder->time_base, destination->time_base);
            pkt->stream_index = destination->index;
            pkt->pos = -1;
            const int written = av_interleaved_write_frame(output, pkt.get());
            av_packet_unref(pkt.get());
            if (written < 0) return written;
        }
        return (r == AVERROR(EAGAIN) || r == AVERROR_EOF) ? 0 : r;
    }

    int send_frame(AVFrame* frame)
    {
        int r = avcodec_send_frame(encoder.get(), frame);
        if (r == AVERROR(EAGAIN))
        {
            if ((r = flush_packets()) < 0) return r;
            r = avcodec_send_frame(encoder.get(), frame);
        }
        if (r < 0 && r != AVERROR_EOF) return r;
        return flush_packets();
    }

    int emit(bool final)
    {
        const int frame_size = encoder->frame_size > 0 ? encoder->frame_size : 1024;
        while (av_audio_fifo_size(fifo.get()) >= frame_size ||
               (final && av_audio_fifo_size(fifo.get()) > 0))
        {
            const int n = std::min(frame_size, av_audio_fifo_size(fifo.get()));
            Frame frame(av_frame_alloc(), free_frame);
            if (!frame) return AVERROR(ENOMEM);
            frame->format = encoder->sample_fmt;
            frame->sample_rate = encoder->sample_rate;
            frame->nb_samples = n;
            int r = av_channel_layout_copy(&frame->ch_layout, &encoder->ch_layout);
            if (r < 0) return r;
            if ((r = av_frame_get_buffer(frame.get(), 0)) < 0) return r;
            if (av_audio_fifo_read(fifo.get(), reinterpret_cast<void**>(frame->extended_data), n) != n)
                return AVERROR_INVALIDDATA;
            frame->pts = next_output;
            frame->duration = n;
            next_output += n;
            if ((r = send_frame(frame.get())) < 0) return r;
        }
        return 0;
    }

    int process_decoded_frame(const AVFrame* frame)
    {
        if (!frame || frame->nb_samples <= 0 || frame->sample_rate <= 0 || !frame->extended_data)
            return 0;

        const AVSampleFormat fmt = static_cast<AVSampleFormat>(frame->format);
        const AVSampleFormat packed = av_get_packed_sample_fmt(fmt);
        const bool is_planar = av_sample_fmt_is_planar(fmt) != 0;
        if (packed != AV_SAMPLE_FMT_FLT && packed != AV_SAMPLE_FMT_S16 && packed != AV_SAMPLE_FMT_S32)
            return AVERROR(ENOSYS);

        int64_t frame_start_us = 0;
        const int64_t pts = frame->pts != AV_NOPTS_VALUE ? frame->pts : frame->best_effort_timestamp;
        if (pts != AV_NOPTS_VALUE)
        {
            frame_start_us = av_rescale_q(pts, source->time_base, AVRational{1, 1000000}) - origin_us;
        }
        else
        {
            frame_start_us = (fallback_sample_cursor * 1000000LL) / encoder->sample_rate;
        }
        fallback_sample_cursor += frame->nb_samples;

        const int channels = std::min(encoder->ch_layout.nb_channels, frame->ch_layout.nb_channels);
        if (channels <= 0) return 0;

        std::vector<int> kept_indices;
        kept_indices.reserve(static_cast<size_t>(frame->nb_samples));
        for (int i = 0; i < frame->nb_samples; ++i)
        {
            const int64_t sample_us = frame_start_us + (static_cast<int64_t>(i) * 1000000LL) / frame->sample_rate;
            if (sample_us < trim_start_us) continue;
            if (trim_end_us > 0 && sample_us > trim_end_us) continue;
            kept_indices.push_back(i);
        }
        if (kept_indices.empty()) return 0;

        Frame planar(av_frame_alloc(), free_frame);
        if (!planar) return AVERROR(ENOMEM);
        planar->format = AV_SAMPLE_FMT_FLTP;
        planar->sample_rate = encoder->sample_rate;
        planar->nb_samples = static_cast<int>(kept_indices.size());
        int r = av_channel_layout_copy(&planar->ch_layout, &encoder->ch_layout);
        if (r < 0) return r;
        if ((r = av_frame_get_buffer(planar.get(), 0)) < 0) return r;

        const int src_ch_count = std::max(1, frame->ch_layout.nb_channels);
        const int dst_ch_count = std::max(1, encoder->ch_layout.nb_channels);
        const int check_planes = is_planar ? (src_ch_count > dst_ch_count ? src_ch_count : std::min(dst_ch_count, src_ch_count)) : 1;
        for (int p = 0; p < check_planes; ++p)
            if (!frame->extended_data[p]) return AVERROR_INVALIDDATA;

        auto read_audio_sample = [&](int sc, int i) noexcept -> float {
            const uint8_t* src_ptr = frame->extended_data[is_planar ? sc : 0];
            const size_t idx = is_planar
                ? static_cast<size_t>(i)
                : static_cast<size_t>(i) * static_cast<size_t>(src_ch_count) + static_cast<size_t>(sc);
            if (packed == AV_SAMPLE_FMT_FLT)
            {
                float v = 0.0f;
                std::memcpy(&v, src_ptr + idx * sizeof(float), sizeof(float));
                return v;
            }
            if (packed == AV_SAMPLE_FMT_S16)
            {
                int16_t raw = 0;
                std::memcpy(&raw, src_ptr + idx * sizeof(int16_t), sizeof(int16_t));
                return static_cast<float>(raw) / 32768.0f;
            }
            int32_t raw = 0;
            std::memcpy(&raw, src_ptr + idx * sizeof(int32_t), sizeof(int32_t));
            return static_cast<float>(static_cast<double>(raw) / 2147483648.0);
        };

        constexpr int64_t kFadeUs = 5000LL;
        for (int ch = 0; ch < dst_ch_count; ++ch)
        {
            float* dst = reinterpret_cast<float*>(planar->extended_data[ch]);
            for (size_t k = 0; k < kept_indices.size(); ++k)
            {
                const int i = kept_indices[k];
                float s = 0.0f;
                if (src_ch_count > dst_ch_count)
                {
                    int mix_count = 0;
                    for (int sc = ch; sc < src_ch_count; sc += dst_ch_count)
                    {
                        s += read_audio_sample(sc, i);
                        ++mix_count;
                    }
                    if (mix_count > 0) s /= static_cast<float>(mix_count);
                }
                else
                {
                    s = read_audio_sample(std::min(ch, src_ch_count - 1), i);
                }

                float scale = gain;
                if (has_trim)
                {
                    const int64_t sample_us = frame_start_us + (static_cast<int64_t>(i) * 1000000LL) / frame->sample_rate;
                    const int64_t from_start = sample_us - trim_start_us;
                    if (from_start >= 0 && from_start < kFadeUs)
                        scale *= static_cast<float>(from_start) / static_cast<float>(kFadeUs);
                    if (trim_end_us > 0)
                    {
                        const int64_t to_end = trim_end_us - sample_us;
                        if (to_end >= 0 && to_end < kFadeUs)
                            scale *= static_cast<float>(to_end) / static_cast<float>(kFadeUs);
                    }
                }
                dst[k] = std::clamp(s * scale, -1.0f, 1.0f);
            }
        }

        if ((r = av_audio_fifo_realloc(fifo.get(), av_audio_fifo_size(fifo.get()) + planar->nb_samples)) < 0)
            return r;
        if (av_audio_fifo_write(fifo.get(), reinterpret_cast<void**>(planar->extended_data), planar->nb_samples) != planar->nb_samples)
            return AVERROR(ENOMEM);
        return emit(false);
    }

    int receive()
    {
        int r = 0;
        while ((r = avcodec_receive_frame(decoder.get(), decoded.get())) >= 0)
        {
            const int st = process_decoded_frame(decoded.get());
            av_frame_unref(decoded.get());
            if (st < 0) return st;
        }
        return (r == AVERROR(EAGAIN) || r == AVERROR_EOF) ? 0 : r;
    }

    int push(const AVPacket* packet)
    {
        int r = avcodec_send_packet(decoder.get(), packet);
        if (r == AVERROR(EAGAIN))
        {
            if ((r = receive()) < 0) return r;
            r = avcodec_send_packet(decoder.get(), packet);
        }
        if (r < 0) return r;
        return receive();
    }

    int finish()
    {
        int r = avcodec_send_packet(decoder.get(), nullptr);
        if (r == AVERROR(EAGAIN))
        {
            if ((r = receive()) < 0) return r;
            r = avcodec_send_packet(decoder.get(), nullptr);
        }
        if (r < 0 && r != AVERROR_EOF) return r;
        if ((r = receive()) < 0) return r;
        if ((r = emit(true)) < 0) return r;
        if ((r = send_frame(nullptr)) < 0) return r;
        return flush_packets();
    }
};

struct AudioTimelineSpan
{
    bool is_silence{false};
    int64_t src_start_us{0};
    int64_t src_end_us{0};
    int64_t duration_us{0};
    float gain_multiplier{1.0f};
    const uint8_t* ext_media_data{nullptr};
    size_t ext_media_size{0U};
};

struct AudioSpanAssembler
{
    CodecContext decoder{nullptr, free_codec};
    CodecContext encoder{nullptr, free_codec};
    Frame decoded{nullptr, free_frame};
    std::unique_ptr<AVAudioFifo, void(*)(AVAudioFifo*)> fifo{nullptr, av_audio_fifo_free};
    AVStream* source{};
    AVStream* destination{};
    AVFormatContext* output{};
    int sample_rate{48000};
    int channels{2};
    int64_t next_output{0};
    int64_t fallback_sample_cursor{0};
    int64_t origin_us{0};
    bool has_first_audio_pts{false};
    int64_t first_audio_pts_us{0};
    std::vector<std::vector<float>> pcm;
    static constexpr size_t kMaxBufferedSamples = 48000ULL * 90ULL;

    int open(AVStream* in, AVStream* out, AVFormatContext* mux, int64_t video_origin_us = 0)
    {
        source = in;
        destination = out;
        output = mux;
        origin_us = std::max<int64_t>(0, video_origin_us);
        has_first_audio_pts = false;
        first_audio_pts_us = 0;

        if (!in || !in->codecpar || in->time_base.num <= 0 || in->time_base.den <= 0)
            return AVERROR(ENOSYS);

        const AVCodec* dec = avcodec_find_decoder(in->codecpar->codec_id);
        const AVCodec* enc = avcodec_find_encoder_by_name("aac");
        if (!dec || !enc)
            return AVERROR(ENOSYS);

        decoder.reset(avcodec_alloc_context3(dec));
        encoder.reset(avcodec_alloc_context3(enc));
        decoded.reset(av_frame_alloc());
        if (!decoder || !encoder || !decoded)
            return AVERROR(ENOMEM);

        int r = avcodec_parameters_to_context(decoder.get(), in->codecpar);
        if (r < 0) return r;
        if (decoder->ch_layout.order == AV_CHANNEL_ORDER_UNSPEC)
        {
            const int cnt = std::clamp(decoder->ch_layout.nb_channels, 1, 2);
            av_channel_layout_uninit(&decoder->ch_layout);
            av_channel_layout_default(&decoder->ch_layout, cnt);
        }
        decoder->pkt_timebase = in->time_base;
        if ((r = avcodec_open2(decoder.get(), dec, nullptr)) < 0)
            return r;

        sample_rate = decoder->sample_rate > 0 ? decoder->sample_rate : 48000;
        channels = std::max(1, decoder->ch_layout.nb_channels);
        pcm.assign(static_cast<size_t>(channels), {});

        encoder->sample_rate = sample_rate;
        encoder->sample_fmt = AV_SAMPLE_FMT_FLTP;
        encoder->time_base = AVRational{1, sample_rate};
        encoder->bit_rate = static_cast<int64_t>(128000) * channels;
        if ((r = av_channel_layout_copy(&encoder->ch_layout, &decoder->ch_layout)) < 0)
            return r;
        if ((mux->oformat->flags & AVFMT_GLOBALHEADER) != 0)
            encoder->flags |= AV_CODEC_FLAG_GLOBAL_HEADER;
        if ((r = avcodec_open2(encoder.get(), enc, nullptr)) < 0)
            return r;

        if ((r = avcodec_parameters_from_context(out->codecpar, encoder.get())) < 0)
            return r;
        out->codecpar->codec_tag = 0;
        out->time_base = encoder->time_base;

        fifo.reset(av_audio_fifo_alloc(AV_SAMPLE_FMT_FLTP, channels, 1));
        return fifo ? 0 : AVERROR(ENOMEM);
    }

    int open_encoder_only(AVStream* out, AVFormatContext* mux, int target_sr = 48000, int target_ch = 2)
    {
        source = nullptr;
        destination = out;
        output = mux;

        const AVCodec* enc = avcodec_find_encoder_by_name("aac");
        if (!enc) return AVERROR(ENOSYS);

        encoder.reset(avcodec_alloc_context3(enc));
        if (!encoder) return AVERROR(ENOMEM);

        sample_rate = target_sr > 0 ? target_sr : 48000;
        channels = std::clamp(target_ch, 1, 2);
        pcm.assign(static_cast<size_t>(channels), {});

        encoder->sample_rate = sample_rate;
        encoder->sample_fmt = AV_SAMPLE_FMT_FLTP;
        encoder->time_base = AVRational{1, sample_rate};
        encoder->bit_rate = static_cast<int64_t>(128000) * channels;
        av_channel_layout_default(&encoder->ch_layout, channels);
        if ((mux->oformat->flags & AVFMT_GLOBALHEADER) != 0)
            encoder->flags |= AV_CODEC_FLAG_GLOBAL_HEADER;
        int r = avcodec_open2(encoder.get(), enc, nullptr);
        if (r < 0) return r;

        if ((r = avcodec_parameters_from_context(out->codecpar, encoder.get())) < 0)
            return r;
        out->codecpar->codec_tag = 0;
        out->time_base = encoder->time_base;

        fifo.reset(av_audio_fifo_alloc(AV_SAMPLE_FMT_FLTP, channels, 1));
        return fifo ? 0 : AVERROR(ENOMEM);
    }

    static bool append_external_audio(
        const uint8_t* data,
        size_t size,
        int target_sr,
        int target_ch,
        int64_t start_us,
        int64_t count,
        std::vector<std::vector<float>>& output_pcm)
    {
        if (!data || size == 0U || target_sr <= 0 || target_ch <= 0 || count <= 0 ||
            output_pcm.size() < static_cast<size_t>(target_ch))
            return false;

        struct MemBuf
        {
            const uint8_t* ptr;
            size_t len;
            size_t pos;
        };
        auto mread = [](void* opaque, uint8_t* buf, int buf_size) -> int {
            auto* st = static_cast<MemBuf*>(opaque);
            if (!st || st->pos >= st->len) return AVERROR_EOF;
            const size_t n = std::min<size_t>(st->len - st->pos, static_cast<size_t>(std::max(0, buf_size)));
            if (n == 0U) return AVERROR_EOF;
            std::memcpy(buf, st->ptr + st->pos, n);
            st->pos += n;
            return static_cast<int>(n);
        };
        auto mseek = [](void* opaque, int64_t offset, int whence) -> int64_t {
            auto* st = static_cast<MemBuf*>(opaque);
            if (!st) return AVERROR(EINVAL);
            if ((whence & AVSEEK_SIZE) != 0) return static_cast<int64_t>(st->len);
            int64_t next = 0;
            const int origin = whence & ~AVSEEK_FORCE;
            if (origin == SEEK_SET) next = offset;
            else if (origin == SEEK_CUR) next = static_cast<int64_t>(st->pos) + offset;
            else if (origin == SEEK_END) next = static_cast<int64_t>(st->len) + offset;
            else return AVERROR(EINVAL);
            if (next < 0 || static_cast<size_t>(next) > st->len) return AVERROR(EINVAL);
            st->pos = static_cast<size_t>(next);
            return next;
        };

        MemBuf mb{data, size, 0U};
        uint8_t* io_buf = static_cast<uint8_t*>(av_malloc(65536));
        if (!io_buf) return false;
        AVIOContext* avio = avio_alloc_context(io_buf, 65536, 0, &mb, mread, nullptr, mseek);
        if (!avio) { av_free(io_buf); return false; }

        AVFormatContext* fmt = avformat_alloc_context();
        if (!fmt) { av_freep(&avio->buffer); avio_context_free(&avio); return false; }
        fmt->pb = avio;
        fmt->flags |= AVFMT_FLAG_CUSTOM_IO;

        auto cleanup = [&]() {
            if (fmt) avformat_close_input(&fmt);
            if (avio) { av_freep(&avio->buffer); avio_context_free(&avio); }
        };

        if (avformat_open_input(&fmt, nullptr, nullptr, nullptr) < 0 ||
            avformat_find_stream_info(fmt, nullptr) < 0)
        {
            cleanup();
            return false;
        }

        int a_idx = av_find_best_stream(fmt, AVMEDIA_TYPE_AUDIO, -1, -1, nullptr, 0);
        if (a_idx < 0 || static_cast<unsigned>(a_idx) >= fmt->nb_streams || !is_usable_audio_stream(fmt->streams[a_idx]))
        {
            a_idx = -1;
            for (unsigned si = 0U; si < fmt->nb_streams; ++si)
            {
                if (is_usable_audio_stream(fmt->streams[si]))
                {
                    a_idx = static_cast<int>(si);
                    break;
                }
            }
        }
        if (a_idx < 0) { cleanup(); return false; }
        AVStream* a_st = fmt->streams[a_idx];
        const AVCodec* a_dec_codec = avcodec_find_decoder(a_st->codecpar->codec_id);
        if (!a_dec_codec) { cleanup(); return false; }
        CodecContext a_dec(avcodec_alloc_context3(a_dec_codec), free_codec);
        if (!a_dec || avcodec_parameters_to_context(a_dec.get(), a_st->codecpar) < 0 ||
            avcodec_open2(a_dec.get(), a_dec_codec, nullptr) < 0)
        {
            cleanup();
            return false;
        }

        const int src_sr = a_dec->sample_rate > 0 ? a_dec->sample_rate : target_sr;
        const double ratio = static_cast<double>(src_sr) / target_sr;
        const size_t output_begin = output_pcm.front().size();
        Frame af(av_frame_alloc(), free_frame);
        Packet ap(av_packet_alloc(), free_packet);
        if (!af || !ap) { cleanup(); return false; }

        // Only the selected audio enters the output buffer. One sample per channel
        // spans decoder frame boundaries for the existing linear resampling.
        std::vector<float> previous(static_cast<size_t>(target_ch));
        int64_t first_sample = -1, cursor = 0, produced = 0;
        auto ingest = [&]() -> bool {
            if (af->nb_samples <= 0 || !af->extended_data) return false;
            if (first_sample < 0) {
                const int64_t pts = af->pts != AV_NOPTS_VALUE ? af->pts : af->best_effort_timestamp;
                const int64_t base_us = pts == AV_NOPTS_VALUE ? 0 : std::max<int64_t>(0,
                    av_rescale_q(pts, a_st->time_base, AVRational{1, 1000000}));
                first_sample = av_rescale_q(std::max<int64_t>(0, start_us - base_us),
                    AVRational{1, 1000000}, AVRational{1, target_sr});
            }
            const auto fmt = static_cast<AVSampleFormat>(af->format);
            const auto packed = av_get_packed_sample_fmt(fmt);
            if (packed != AV_SAMPLE_FMT_FLT && packed != AV_SAMPLE_FMT_S16 && packed != AV_SAMPLE_FMT_S32) return false;
            const bool planar = av_sample_fmt_is_planar(fmt) != 0;
            const int src_ch = std::max(1, af->ch_layout.nb_channels);
            const int check_planes = planar ? (src_ch > target_ch ? src_ch : std::min(target_ch, src_ch)) : 1;
            for (int p = 0; p < check_planes; ++p)
                if (!af->extended_data[p]) return false;
            const int64_t end = cursor + af->nb_samples;
            if (static_cast<double>(first_sample + produced) * ratio >= static_cast<double>(end)) {
                cursor = end;
                return true;
            }
            auto read_raw_ch = [&](int sc, size_t i) noexcept -> float {
                const auto* data_ptr = af->extended_data[planar ? sc : 0];
                const auto index = planar ? i : i * static_cast<size_t>(src_ch) + static_cast<size_t>(sc);
                if (packed == AV_SAMPLE_FMT_FLT) { float s; std::memcpy(&s, data_ptr + index * sizeof(s), sizeof(s)); return s; }
                if (packed == AV_SAMPLE_FMT_S16) { int16_t s; std::memcpy(&s, data_ptr + index * sizeof(s), sizeof(s)); return s / 32768.0f; }
                int32_t s; std::memcpy(&s, data_ptr + index * sizeof(s), sizeof(s));
                return static_cast<float>(static_cast<double>(s) / 2147483648.0);
            };
            auto sample = [&](int ch, int64_t pos) noexcept -> float {
                if (pos < cursor) return previous[static_cast<size_t>(ch)];
                const auto i = static_cast<size_t>(pos - cursor);
                if (src_ch > target_ch) {
                    float sum = 0.0f;
                    int mix_count = 0;
                    for (int sc = ch; sc < src_ch; sc += target_ch) {
                        sum += read_raw_ch(sc, i);
                        ++mix_count;
                    }
                    return mix_count > 0 ? sum / static_cast<float>(mix_count) : 0.0f;
                }
                return read_raw_ch(std::min(ch, src_ch - 1), i);
            };
            while (produced < count) {
                const double pos = static_cast<double>(first_sample + produced) * ratio;
                const auto left = static_cast<int64_t>(pos);
                const float frac = static_cast<float>(pos - static_cast<double>(left));
                if (left >= end || (frac > 0 && left + 1 >= end)) break;
                for (int ch = 0; ch < target_ch; ++ch) {
                    const float x = sample(ch, left);
                    output_pcm[static_cast<size_t>(ch)].push_back(frac == 0 ? x : x + (sample(ch, left + 1) - x) * frac);
                }
                ++produced;
            }
            for (int ch = 0; ch < target_ch; ++ch) previous[static_cast<size_t>(ch)] = sample(ch, end - 1);
            cursor = end;
            return true;
        };
        auto receive = [&]() {
            while (produced < count) {
                const int rc = avcodec_receive_frame(a_dec.get(), af.get());
                if (rc == AVERROR(EAGAIN) || rc == AVERROR_EOF) break;
                if (rc < 0 || !ingest()) return false;
                av_frame_unref(af.get());
            }
            return true;
        };
        bool ok = true;
        while (ok && produced < count) {
            const int rc = av_read_frame(fmt, ap.get());
            if (rc < 0) {
                ok = rc == AVERROR_EOF && avcodec_send_packet(a_dec.get(), nullptr) >= 0 && receive();
                break;
            }
            if (ap->stream_index == a_idx)
                ok = avcodec_send_packet(a_dec.get(), ap.get()) >= 0 && receive();
            av_packet_unref(ap.get());
        }
        cleanup();
        // Fail closed on open/decode errors (!ok) or an audio stream that yielded
        // zero decoded samples (cursor == 0). On a clean EOF after valid audio
        // (ok && cursor > 0), produced == 0 is legitimate when the requested span
        // begins in the final fractional sample interval or past a shorter audio
        // track's EOF: hold the final sample if still < cursor, then pad silence.
        if (!ok || cursor == 0) return false;
        for (int ch = 0; ch < target_ch; ++ch) {
            auto& dst = output_pcm[static_cast<size_t>(ch)];
            // Match the previous end-of-stream behavior: hold the last real
            // sample for the last fractional interval, then pad a genuine EOF.
            for (int64_t i = produced; i < count && static_cast<double>(first_sample + i) * ratio < static_cast<double>(cursor); ++i)
                dst.push_back(previous[static_cast<size_t>(ch)]);
            dst.resize(output_begin + static_cast<size_t>(count), 0.0f);
        }
        return true;
    }

    int capture_decoded_frame(const AVFrame* frame)
    {
        if (!frame || frame->nb_samples <= 0 || frame->sample_rate <= 0 || !frame->extended_data)
            return 0;

        const AVSampleFormat fmt = static_cast<AVSampleFormat>(frame->format);
        const AVSampleFormat packed = av_get_packed_sample_fmt(fmt);
        const bool is_planar = av_sample_fmt_is_planar(fmt) != 0;
        if (packed != AV_SAMPLE_FMT_FLT && packed != AV_SAMPLE_FMT_S16 && packed != AV_SAMPLE_FMT_S32)
            return AVERROR(ENOSYS);

        const int64_t pts = frame->pts != AV_NOPTS_VALUE ? frame->pts : frame->best_effort_timestamp;
        int64_t frame_pts_us = fallback_sample_cursor * 1000000LL / sample_rate;
        if (pts != AV_NOPTS_VALUE)
            frame_pts_us = av_rescale_q(pts, source->time_base, AVRational{1, 1000000});
        if (!has_first_audio_pts)
        {
            has_first_audio_pts = true;
            first_audio_pts_us = frame_pts_us;
        }
        fallback_sample_cursor += frame->nb_samples;

        const size_t current_len = pcm[0].size();
        if (current_len >= kMaxBufferedSamples)
            return 0;
        const size_t take = std::min<size_t>(
            static_cast<size_t>(frame->nb_samples),
            kMaxBufferedSamples - current_len);
        const int src_ch_count = std::max(1, frame->ch_layout.nb_channels);
        const int check_planes = is_planar ? (src_ch_count > channels ? src_ch_count : std::min(channels, src_ch_count)) : 1;
        for (int p = 0; p < check_planes; ++p)
            if (!frame->extended_data[p]) return AVERROR_INVALIDDATA;

        auto read_raw_ch = [&](int sc, size_t i) noexcept -> float {
            const uint8_t* src_ptr = frame->extended_data[is_planar ? sc : 0];
            const size_t idx = is_planar ? i : i * static_cast<size_t>(src_ch_count) + static_cast<size_t>(sc);
            if (packed == AV_SAMPLE_FMT_FLT)
            {
                float s = 0.0f;
                std::memcpy(&s, src_ptr + idx * sizeof(float), sizeof(float));
                return s;
            }
            if (packed == AV_SAMPLE_FMT_S16)
            {
                int16_t raw = 0;
                std::memcpy(&raw, src_ptr + idx * sizeof(int16_t), sizeof(int16_t));
                return static_cast<float>(raw) / 32768.0f;
            }
            int32_t raw = 0;
            std::memcpy(&raw, src_ptr + idx * sizeof(int32_t), sizeof(int32_t));
            return static_cast<float>(static_cast<double>(raw) / 2147483648.0);
        };

        for (int ch = 0; ch < channels; ++ch)
        {
            auto& dst = pcm[static_cast<size_t>(ch)];
            dst.reserve(dst.size() + take);
            if (src_ch_count > channels)
            {
                for (size_t i = 0; i < take; ++i)
                {
                    float sum = 0.0f;
                    int mix_count = 0;
                    for (int sc = ch; sc < src_ch_count; sc += channels)
                    {
                        sum += read_raw_ch(sc, i);
                        ++mix_count;
                    }
                    dst.push_back(mix_count > 0 ? sum / static_cast<float>(mix_count) : 0.0f);
                }
            }
            else
            {
                const int src_ch = std::min(ch, src_ch_count - 1);
                for (size_t i = 0; i < take; ++i)
                    dst.push_back(read_raw_ch(src_ch, i));
            }
        }
        return 0;
    }

    int receive_decode()
    {
        int r = 0;
        while ((r = avcodec_receive_frame(decoder.get(), decoded.get())) >= 0)
        {
            const int st = capture_decoded_frame(decoded.get());
            av_frame_unref(decoded.get());
            if (st < 0) return st;
        }
        return (r == AVERROR(EAGAIN) || r == AVERROR_EOF) ? 0 : r;
    }

    int push_packet(const AVPacket* pkt)
    {
        int r = avcodec_send_packet(decoder.get(), pkt);
        if (r == AVERROR(EAGAIN))
        {
            if ((r = receive_decode()) < 0) return r;
            r = avcodec_send_packet(decoder.get(), pkt);
        }
        if (r < 0) return r;
        return receive_decode();
    }

    int flush_packets()
    {
        Packet pkt(av_packet_alloc(), free_packet);
        if (!pkt) return AVERROR(ENOMEM);
        int r = 0;
        while ((r = avcodec_receive_packet(encoder.get(), pkt.get())) >= 0)
        {
            av_packet_rescale_ts(pkt.get(), encoder->time_base, destination->time_base);
            pkt->stream_index = destination->index;
            pkt->pos = -1;
            const int written = av_interleaved_write_frame(output, pkt.get());
            av_packet_unref(pkt.get());
            if (written < 0) return written;
        }
        return (r == AVERROR(EAGAIN) || r == AVERROR_EOF) ? 0 : r;
    }

    int send_frame(AVFrame* frame)
    {
        int r = avcodec_send_frame(encoder.get(), frame);
        if (r == AVERROR(EAGAIN))
        {
            if ((r = flush_packets()) < 0) return r;
            r = avcodec_send_frame(encoder.get(), frame);
        }
        if (r < 0 && r != AVERROR_EOF) return r;
        return flush_packets();
    }

    int emit_fifo(bool final)
    {
        const int frame_size = encoder->frame_size > 0 ? encoder->frame_size : 1024;
        while (av_audio_fifo_size(fifo.get()) >= frame_size ||
               (final && av_audio_fifo_size(fifo.get()) > 0))
        {
            const int n = std::min(frame_size, av_audio_fifo_size(fifo.get()));
            Frame frame(av_frame_alloc(), free_frame);
            if (!frame) return AVERROR(ENOMEM);
            frame->format = encoder->sample_fmt;
            frame->sample_rate = sample_rate;
            frame->nb_samples = n;
            int r = av_channel_layout_copy(&frame->ch_layout, &encoder->ch_layout);
            if (r < 0) return r;
            if ((r = av_frame_get_buffer(frame.get(), 0)) < 0) return r;
            if (av_audio_fifo_read(fifo.get(), reinterpret_cast<void**>(frame->extended_data), n) != n)
                return AVERROR_INVALIDDATA;
            frame->pts = next_output;
            frame->duration = n;
            next_output += n;
            if ((r = send_frame(frame.get())) < 0) return r;
        }
        return 0;
    }

    int finish_spans(const std::vector<AudioTimelineSpan>& spans, uint32_t volume_percent, int32_t& failure_status)
    {
        int r = 0;
        if (decoder)
        {
            r = avcodec_send_packet(decoder.get(), nullptr);
            if (r == AVERROR(EAGAIN))
            {
                if ((r = receive_decode()) < 0) return r;
                r = avcodec_send_packet(decoder.get(), nullptr);
            }
            if (r < 0 && r != AVERROR_EOF) return r;
            if ((r = receive_decode()) < 0) return r;
        }

        const float gain = std::clamp(static_cast<float>(volume_percent) / 100.0f, 0.0f, 2.0f);
        const size_t total_pcm = pcm.empty() ? 0U : pcm[0].size();
        const int64_t fade_samples = std::max<int64_t>(1, sample_rate / 100); // 10ms micro fade

        std::vector<std::vector<float>> out_buf(static_cast<size_t>(channels));
        int64_t accum_us = 0;
        int64_t emitted_samples = 0;

        for (size_t si = 0; si < spans.size(); ++si)
        {
            const auto& span = spans[si];
            if (span.duration_us <= 0) continue;

            accum_us += span.duration_us;
            const int64_t target_total_samples = av_rescale_q(accum_us, AVRational{1, 1000000}, AVRational{1, sample_rate});
            const int64_t span_samples = std::max<int64_t>(0, target_total_samples - emitted_samples);
            if (span_samples == 0) continue;

            const size_t begin = out_buf[0].size();
            if (!span.is_silence && span.ext_media_data) {
                if (!append_external_audio(span.ext_media_data, span.ext_media_size, sample_rate,
                    channels, span.src_start_us, span_samples, out_buf)) {
                    failure_status = LPB_VIDEO_SIDECAR_DECODE_FAILURE;
                    return AVERROR_INVALIDDATA;
                }
            } else {
                const int64_t audio_base_us = has_first_audio_pts ? first_audio_pts_us : 0;
                const int64_t offset_us = (origin_us + span.src_start_us) - audio_base_us;
                const int64_t offset_samples = av_rescale_q(offset_us, AVRational{1, 1000000}, AVRational{1, sample_rate});
                const size_t lead_silence = offset_samples < 0
                    ? static_cast<size_t>(std::min<int64_t>(span_samples, -offset_samples))
                    : 0U;
                const size_t start = offset_samples > 0 ? static_cast<size_t>(offset_samples) : 0U;
                const size_t copy_max = static_cast<size_t>(span_samples) - lead_silence;
                for (int ch = 0; ch < channels; ++ch) {
                    auto& dst = out_buf[static_cast<size_t>(ch)];
                    dst.resize(begin + static_cast<size_t>(span_samples), 0.0f);
                    if (!span.is_silence && copy_max > 0U && start < total_pcm)
                        std::copy_n(pcm[static_cast<size_t>(ch)].data() + start,
                            std::min(copy_max, total_pcm - start), dst.data() + begin + lead_silence);
                }
            }

            const bool fade_in = (si > 0) || (span.src_start_us > 10000);
            const bool fade_out = true; // Gentle 10ms fade-out on every non-silent span including the final span eliminates end-of-clip pops.
            const int64_t eff_fade_in = std::min<int64_t>(fade_samples, span_samples);
            const int64_t eff_fade_out = std::min<int64_t>(fade_samples, span_samples);
            if (!span.is_silence) {
                for (auto& dst : out_buf) {
                    for (int64_t i = 0; i < span_samples; ++i) {
                        float scale = gain * span.gain_multiplier;
                        if (fade_in && eff_fade_in > 0 && i < eff_fade_in)
                            scale *= static_cast<float>(i) / static_cast<float>(eff_fade_in);
                        if (fade_out && eff_fade_out > 0 && (span_samples - 1 - i) < eff_fade_out)
                            scale *= static_cast<float>(span_samples - 1 - i) / static_cast<float>(eff_fade_out);
                        auto& sample = dst[begin + static_cast<size_t>(i)];
                        sample = std::clamp(sample * scale, -1.0f, 1.0f);
                    }
                }
            }
            emitted_samples += span_samples;
        }

        const size_t total_out_samples = out_buf.empty() ? 0U : out_buf[0].size();
        if (total_out_samples > 0U)
        {
            if ((r = av_audio_fifo_realloc(fifo.get(), static_cast<int>(total_out_samples))) < 0)
                return r;
            std::vector<void*> ptrs(static_cast<size_t>(channels));
            for (int ch = 0; ch < channels; ++ch)
                ptrs[static_cast<size_t>(ch)] = out_buf[static_cast<size_t>(ch)].data();
            if (av_audio_fifo_write(fifo.get(), ptrs.data(), static_cast<int>(total_out_samples)) != static_cast<int>(total_out_samples))
                return AVERROR(ENOMEM);
            if ((r = emit_fifo(false)) < 0) return r;
        }

        if ((r = emit_fifo(true)) < 0) return r;
        if ((r = send_frame(nullptr)) < 0) return r;
        return flush_packets();
    }
};

void clear_planar_yuv_black(AVFrame* f, AVPixelFormat fmt, AVColorRange range) noexcept
{
    if (!f || f->width <= 0 || f->height <= 0) return;
    const bool is_10bit = fmt == AV_PIX_FMT_YUV420P10LE;
    const int cw = f->width / 2;
    const int ch = f->height / 2;

    if (!is_10bit)
    {
        const uint8_t y_val = (range == AVCOL_RANGE_JPEG) ? 0U : 16U;
        for (int row = 0; row < f->height; ++row)
            std::memset(f->data[0] + static_cast<size_t>(row) * static_cast<size_t>(f->linesize[0]), y_val, static_cast<size_t>(f->width));
        for (int row = 0; row < ch; ++row)
        {
            std::memset(f->data[1] + static_cast<size_t>(row) * static_cast<size_t>(f->linesize[1]), 128U, static_cast<size_t>(cw));
            std::memset(f->data[2] + static_cast<size_t>(row) * static_cast<size_t>(f->linesize[2]), 128U, static_cast<size_t>(cw));
        }
    }
    else
    {
        const uint16_t y_val = (range == AVCOL_RANGE_JPEG) ? 0U : 64U;
        const uint16_t uv_val = 512U;
        for (int row = 0; row < f->height; ++row)
        {
            auto* py = reinterpret_cast<uint16_t*>(f->data[0] + static_cast<size_t>(row) * static_cast<size_t>(f->linesize[0]));
            std::fill_n(py, static_cast<size_t>(f->width), y_val);
        }
        for (int row = 0; row < ch; ++row)
        {
            auto* pu = reinterpret_cast<uint16_t*>(f->data[1] + static_cast<size_t>(row) * static_cast<size_t>(f->linesize[1]));
            auto* pv = reinterpret_cast<uint16_t*>(f->data[2] + static_cast<size_t>(row) * static_cast<size_t>(f->linesize[2]));
            std::fill_n(pu, static_cast<size_t>(cw), uv_val);
            std::fill_n(pv, static_cast<size_t>(cw), uv_val);
        }
    }
}

struct SdrToHdr10Luts
{
    std::array<float, 256> srgb_to_linear{};
    static constexpr size_t kOetfLutSize = 4096U;
    std::array<float, kOetfLutSize + 1U> pq_sdr_oetf{}; // indexed by u = sqrt(linear_c), c in [0, 1] -> L = c * (203/10000)
    std::array<float, kOetfLutSize + 1U> hlg_oetf{};    // indexed by u = sqrt(scene_e), e in [0, 1]

    SdrToHdr10Luts() noexcept
    {
        for (size_t i = 0U; i < 256U; ++i)
        {
            const float v = static_cast<float>(i) / 255.0f;
            srgb_to_linear[i] = (v <= 0.04045f)
                ? (v / 12.92f)
                : std::pow((v + 0.055f) / 1.055f, 2.4f);
        }

        constexpr float m1 = 2610.0f / 16384.0f;
        constexpr float m2 = (2523.0f / 4096.0f) * 128.0f;
        constexpr float c1 = 3424.0f / 4096.0f;
        constexpr float c2 = (2413.0f / 4096.0f) * 32.0f;
        constexpr float c3 = (2392.0f / 4096.0f) * 32.0f;
        constexpr float kPqWhiteScale = 203.0f / 10000.0f; // ITU-R BT.2408 SDR diffuse white = 203 nits

        constexpr float kHlgA = 0.17883277f;
        constexpr float kHlgB = 0.28466892f;
        constexpr float kHlgC = 0.55991073f;

        for (size_t i = 0U; i <= kOetfLutSize; ++i)
        {
            const float u = static_cast<float>(i) / static_cast<float>(kOetfLutSize);
            const float lin = u * u;

            const float l_pq = lin * kPqWhiteScale;
            const float lm1 = std::pow(l_pq, m1);
            pq_sdr_oetf[i] = std::clamp(std::pow((c1 + c2 * lm1) / (1.0f + c3 * lm1), m2), 0.0f, 1.0f);

            hlg_oetf[i] = (lin <= (1.0f / 12.0f))
                ? std::clamp(std::sqrt(3.0f * lin), 0.0f, 1.0f)
                : std::clamp(kHlgA * std::log(12.0f * lin - kHlgB) + kHlgC, 0.0f, 1.0f);
        }
    }

    static float sample_sqrt_lut(const std::array<float, kOetfLutSize + 1U>& lut, float x) noexcept
    {
        if (x <= 0.0f) return 0.0f;
        if (x >= 1.0f) return lut[kOetfLutSize];
        const float pos = std::sqrt(x) * static_cast<float>(kOetfLutSize);
        const size_t idx = static_cast<size_t>(pos);
        if (idx >= kOetfLutSize) return lut[kOetfLutSize];
        const float frac = pos - static_cast<float>(idx);
        return lut[idx] + (lut[idx + 1U] - lut[idx]) * frac;
    }
};

const SdrToHdr10Luts& sdr_to_hdr10_luts() noexcept
{
    static const SdrToHdr10Luts kLuts{};
    return kLuts;
}

bool convert_sdr_rgb24_to_hdr10_yuv420p10(
    const uint8_t* rgb24,
    int width,
    int height,
    int rgb_stride,
    AVFrame* dst,
    int dst_ox,
    int dst_oy,
    AVColorPrimaries dst_pri,
    AVColorTransferCharacteristic dst_trc,
    AVColorSpace dst_cs,
    AVColorRange dst_cr) noexcept
{
    if (!rgb24 || !dst || width < 2 || height < 2 || (width & 1) != 0 || (height & 1) != 0 ||
        dst_ox < 0 || dst_oy < 0 || dst_ox + width > dst->width || dst_oy + height > dst->height)
    {
        return false;
    }

    const auto& luts = sdr_to_hdr10_luts();
    const bool to_bt2020 = (dst_pri == AVCOL_PRI_BT2020 || dst_pri == AVCOL_PRI_UNSPECIFIED);
    const bool is_pq = (dst_trc == AVCOL_TRC_SMPTE2084);
    const bool full_range = (dst_cr == AVCOL_RANGE_JPEG);

    // YCbCr luma coefficients matching destination matrix (BT.2020 NCL default for HDR10)
    const bool use_bt709_matrix = (dst_cs == AVCOL_SPC_BT709);
    const float kr = use_bt709_matrix ? 0.2126f : 0.2627f;
    const float kb = use_bt709_matrix ? 0.0722f : 0.0593f;
    const float kg = 1.0f - kr - kb;
    const float inv_2_1_kb = 1.0f / (2.0f * (1.0f - kb));
    const float inv_2_1_kr = 1.0f / (2.0f * (1.0f - kr));

    const float y_bias = full_range ? 0.0f : 64.0f;
    const float y_scale = full_range ? 1023.0f : 876.0f;
    const int y_min = full_range ? 0 : 64;
    const int y_max = full_range ? 1023 : 940;
    const float uv_scale = full_range ? 1023.0f : 896.0f;
    const int uv_min = full_range ? 0 : 64;
    const int uv_max = full_range ? 1023 : 960;

    // ITU-R BT.2408 HLG SDR reference diffuse white = 203 nits on 1000-nit reference display (HLG 0.75 level)
    constexpr float kHlgWhiteScale = 0.203f;
    constexpr float kHlgInvOotfExp = (1.0f / 1.2f) - 1.0f;

    auto map_pixel_to_yuv = [&](uint8_t r8, uint8_t g8, uint8_t b8, float& out_y, float& out_cb, float& out_cr) noexcept {
        const float r709 = luts.srgb_to_linear[r8];
        const float g709 = luts.srgb_to_linear[g8];
        const float b709 = luts.srgb_to_linear[b8];

        float rl = r709;
        float gl = g709;
        float bl = b709;
        if (to_bt2020)
        {
            // Exact ITU-R BT.2087 BT.709 -> BT.2020 linear gamut matrix
            rl = std::clamp(0.6274039f * r709 + 0.3292830f * g709 + 0.0433131f * b709, 0.0f, 1.0f);
            gl = std::clamp(0.0690973f * r709 + 0.9195404f * g709 + 0.0113623f * b709, 0.0f, 1.0f);
            bl = std::clamp(0.0163914f * r709 + 0.0880133f * g709 + 0.8955953f * b709, 0.0f, 1.0f);
        }

        float rp = 0.0f, gp = 0.0f, bp = 0.0f;
        if (is_pq)
        {
            rp = SdrToHdr10Luts::sample_sqrt_lut(luts.pq_sdr_oetf, rl);
            gp = SdrToHdr10Luts::sample_sqrt_lut(luts.pq_sdr_oetf, gl);
            bp = SdrToHdr10Luts::sample_sqrt_lut(luts.pq_sdr_oetf, bl);
        }
        else
        {
            const float rd = rl * kHlgWhiteScale;
            const float gd = gl * kHlgWhiteScale;
            const float bd = bl * kHlgWhiteScale;
            const float yd = 0.2627f * rd + 0.6780f * gd + 0.0593f * bd;
            if (yd > 1e-7f)
            {
                const float ootf_scale = std::pow(yd, kHlgInvOotfExp);
                rp = SdrToHdr10Luts::sample_sqrt_lut(luts.hlg_oetf, std::min(1.0f, rd * ootf_scale));
                gp = SdrToHdr10Luts::sample_sqrt_lut(luts.hlg_oetf, std::min(1.0f, gd * ootf_scale));
                bp = SdrToHdr10Luts::sample_sqrt_lut(luts.hlg_oetf, std::min(1.0f, bd * ootf_scale));
            }
        }

        out_y = kr * rp + kg * gp + kb * bp;
        out_cb = (bp - out_y) * inv_2_1_kb;
        out_cr = (rp - out_y) * inv_2_1_kr;
    };

    for (int y = 0; y < height; y += 2)
    {
        const uint8_t* src_row0 = rgb24 + static_cast<size_t>(y) * static_cast<size_t>(rgb_stride);
        const uint8_t* src_row1 = rgb24 + static_cast<size_t>(y + 1) * static_cast<size_t>(rgb_stride);
        auto* dst_y0 = reinterpret_cast<uint16_t*>(
            dst->data[0] + static_cast<size_t>(dst_oy + y) * static_cast<size_t>(dst->linesize[0])) + dst_ox;
        auto* dst_y1 = reinterpret_cast<uint16_t*>(
            dst->data[0] + static_cast<size_t>(dst_oy + y + 1) * static_cast<size_t>(dst->linesize[0])) + dst_ox;
        auto* dst_u = reinterpret_cast<uint16_t*>(
            dst->data[1] + static_cast<size_t>((dst_oy + y) / 2) * static_cast<size_t>(dst->linesize[1])) + (dst_ox / 2);
        auto* dst_v = reinterpret_cast<uint16_t*>(
            dst->data[2] + static_cast<size_t>((dst_oy + y) / 2) * static_cast<size_t>(dst->linesize[2])) + (dst_ox / 2);

        for (int x = 0; x < width; x += 2)
        {
            const size_t x0 = static_cast<size_t>(x) * 3U;
            const size_t x1 = static_cast<size_t>(x + 1) * 3U;
            float y00, u00, v00, y01, u01, v01, y10, u10, v10, y11, u11, v11;
            map_pixel_to_yuv(src_row0[x0], src_row0[x0 + 1U], src_row0[x0 + 2U], y00, u00, v00);
            map_pixel_to_yuv(src_row0[x1], src_row0[x1 + 1U], src_row0[x1 + 2U], y01, u01, v01);
            map_pixel_to_yuv(src_row1[x0], src_row1[x0 + 1U], src_row1[x0 + 2U], y10, u10, v10);
            map_pixel_to_yuv(src_row1[x1], src_row1[x1 + 1U], src_row1[x1 + 2U], y11, u11, v11);

            dst_y0[x]     = static_cast<uint16_t>(std::clamp(static_cast<int>(std::lround(y_bias + y00 * y_scale)), y_min, y_max));
            dst_y0[x + 1] = static_cast<uint16_t>(std::clamp(static_cast<int>(std::lround(y_bias + y01 * y_scale)), y_min, y_max));
            dst_y1[x]     = static_cast<uint16_t>(std::clamp(static_cast<int>(std::lround(y_bias + y10 * y_scale)), y_min, y_max));
            dst_y1[x + 1] = static_cast<uint16_t>(std::clamp(static_cast<int>(std::lround(y_bias + y11 * y_scale)), y_min, y_max));

            const float cb_avg = (u00 + u01 + u10 + u11) * 0.25f;
            const float cr_avg = (v00 + v01 + v10 + v11) * 0.25f;
            dst_u[x / 2] = static_cast<uint16_t>(std::clamp(static_cast<int>(std::lround(512.0f + cb_avg * uv_scale)), uv_min, uv_max));
            dst_v[x / 2] = static_cast<uint16_t>(std::clamp(static_cast<int>(std::lround(512.0f + cr_avg * uv_scale)), uv_min, uv_max));
        }
    }
    return true;
}

bool fill_planar_yuv_from_rgb24_fit(
    const uint8_t* rgb24,
    uint32_t rgb_w,
    uint32_t rgb_h,
    uint32_t rgb_stride,
    AVFrame* dst,
    AVPixelFormat dst_fmt,
    AVColorPrimaries dst_pri,
    AVColorTransferCharacteristic dst_trc,
    AVColorSpace cs,
    AVColorRange cr,
    uint32_t fit_mode) noexcept
{
    if (!rgb24 || rgb_w == 0U || rgb_h == 0U || !dst || dst->width < 2 || dst->height < 2)
        return false;

    const int dst_w = dst->width;
    const int dst_h = dst->height;
    if (av_frame_make_writable(dst) < 0)
        return false;

    const int src_stride = static_cast<int>(rgb_stride > 0U ? rgb_stride : rgb_w * 3U);
    const bool is_cover = (fit_mode == 1U);
    const bool is_hdr10_target = (dst_fmt == AV_PIX_FMT_YUV420P10LE) &&
        (dst_trc == AVCOL_TRC_ARIB_STD_B67 || dst_trc == AVCOL_TRC_SMPTE2084);

    int src_crop_x = 0;
    int src_crop_y = 0;
    int src_crop_w = static_cast<int>(rgb_w);
    int src_crop_h = static_cast<int>(rgb_h);
    int fit_w = dst_w & ~1;
    int fit_h = dst_h & ~1;
    int ox = 0;
    int oy = 0;

    if (is_cover)
    {
        const double scale = std::max(
            static_cast<double>(dst_w) / static_cast<double>(rgb_w),
            static_cast<double>(dst_h) / static_cast<double>(rgb_h));
        src_crop_w = std::clamp<int>(
            static_cast<int>(std::lround(static_cast<double>(dst_w) / scale)),
            std::min<int>(2, static_cast<int>(rgb_w)),
            static_cast<int>(rgb_w));
        src_crop_h = std::clamp<int>(
            static_cast<int>(std::lround(static_cast<double>(dst_h) / scale)),
            std::min<int>(2, static_cast<int>(rgb_h)),
            static_cast<int>(rgb_h));
        src_crop_x = (static_cast<int>(rgb_w) - src_crop_w) / 2;
        src_crop_y = (static_cast<int>(rgb_h) - src_crop_h) / 2;
        fit_w = dst_w & ~1;
        fit_h = dst_h & ~1;
        ox = 0;
        oy = 0;
    }
    else
    {
        clear_planar_yuv_black(dst, dst_fmt, cr);
        const double scale = std::min(
            static_cast<double>(dst_w) / static_cast<double>(rgb_w),
            static_cast<double>(dst_h) / static_cast<double>(rgb_h));
        fit_w = static_cast<int>(std::lround(static_cast<double>(rgb_w) * scale)) & ~1;
        fit_h = static_cast<int>(std::lround(static_cast<double>(rgb_h) * scale)) & ~1;
        fit_w = std::clamp(fit_w, 2, dst_w & ~1);
        fit_h = std::clamp(fit_h, 2, dst_h & ~1);
        ox = ((dst_w - fit_w) / 2) & ~1;
        oy = ((dst_h - fit_h) / 2) & ~1;
    }

    const uint8_t* cropped_src = rgb24 +
        static_cast<size_t>(src_crop_y) * static_cast<size_t>(src_stride) +
        static_cast<size_t>(src_crop_x) * 3U;
    const uint8_t* src_planes[4] = {cropped_src, nullptr, nullptr, nullptr};
    const int src_strides[4] = {src_stride, 0, 0, 0};

    if (is_hdr10_target)
    {
        // Scale SDR RGB24 to exact fit_w x fit_h first, then convert sRGB/BT.709 -> BT.2020 HLG/PQ 10-bit YUV.
        const uint8_t* ready_rgb = cropped_src;
        int ready_stride = src_stride;
        Frame scaled_rgb(nullptr, free_frame);
        if (src_crop_w != fit_w || src_crop_h != fit_h)
        {
            scaled_rgb.reset(av_frame_alloc());
            if (!scaled_rgb) return false;
            scaled_rgb->format = AV_PIX_FMT_RGB24;
            scaled_rgb->width = fit_w;
            scaled_rgb->height = fit_h;
            if (av_frame_get_buffer(scaled_rgb.get(), 32) < 0)
                return false;
            ScaleContext rgb_sws(sws_getContext(
                src_crop_w, src_crop_h, AV_PIX_FMT_RGB24,
                fit_w, fit_h, AV_PIX_FMT_RGB24,
                SWS_BICUBIC, nullptr, nullptr, nullptr), free_scale);
            if (!rgb_sws) return false;
            if (sws_scale(rgb_sws.get(), src_planes, src_strides, 0, src_crop_h,
                    scaled_rgb->data, scaled_rgb->linesize) != fit_h)
                return false;
            ready_rgb = scaled_rgb->data[0];
            ready_stride = scaled_rgb->linesize[0];
        }
        return convert_sdr_rgb24_to_hdr10_yuv420p10(
            ready_rgb, fit_w, fit_h, ready_stride,
            dst, ox, oy, dst_pri, dst_trc, cs, cr);
    }

    Frame scaled(av_frame_alloc(), free_frame);
    if (!scaled) return false;
    scaled->format = dst_fmt;
    scaled->width = fit_w;
    scaled->height = fit_h;
    if (av_frame_get_buffer(scaled.get(), 32) < 0)
        return false;

    ScaleContext sws(sws_getContext(
        src_crop_w, src_crop_h, AV_PIX_FMT_RGB24,
        fit_w, fit_h, dst_fmt,
        SWS_BICUBIC, nullptr, nullptr, nullptr), free_scale);
    if (!sws) return false;
    apply_sws_colorspace_src_dst(sws.get(), AVCOL_SPC_BT709, AVCOL_RANGE_JPEG, cs, cr);

    if (sws_scale(sws.get(), src_planes, src_strides, 0, src_crop_h, scaled->data, scaled->linesize) != fit_h)
        return false;

    const size_t px_bytes = (dst_fmt == AV_PIX_FMT_YUV420P10LE) ? 2U : 1U;
    for (int row = 0; row < fit_h; ++row)
    {
        std::memcpy(
            dst->data[0] + static_cast<size_t>(oy + row) * static_cast<size_t>(dst->linesize[0]) + static_cast<size_t>(ox) * px_bytes,
            scaled->data[0] + static_cast<size_t>(row) * static_cast<size_t>(scaled->linesize[0]),
            static_cast<size_t>(fit_w) * px_bytes);
    }
    const int c_fit_h = fit_h / 2;
    const int c_fit_w = fit_w / 2;
    const int c_ox = ox / 2;
    const int c_oy = oy / 2;
    for (int p = 1; p <= 2; ++p)
    {
        for (int row = 0; row < c_fit_h; ++row)
        {
            std::memcpy(
                dst->data[p] + static_cast<size_t>(c_oy + row) * static_cast<size_t>(dst->linesize[p]) + static_cast<size_t>(c_ox) * px_bytes,
                scaled->data[p] + static_cast<size_t>(row) * static_cast<size_t>(scaled->linesize[p]),
                static_cast<size_t>(c_fit_w) * px_bytes);
        }
    }
    return true;
}

int32_t edit_video_common_impl(
    const lpb_video_sidecar_edit_request_v1* request,
    const lpb_video_sidecar_frame_op_v1* ops,
    uint32_t op_count,
    const lpb_video_sidecar_io_v1* io,
    lpb_video_sidecar_edit_result_v1* result_info)
{
    const auto* adapter = get_encoder_adapter<lpb_video_sidecar_edit_request_v2>(request);
    if (request == nullptr || request->struct_size < sizeof(lpb_video_sidecar_edit_request_v1) ||
        io == nullptr || io->struct_size < sizeof(lpb_video_sidecar_io_v1) ||
        io->input_read == nullptr || io->input_seek == nullptr || io->input_size == nullptr ||
        io->output_write == nullptr || io->output_seek == nullptr || io->output_size == nullptr ||
        io->is_cancelled == nullptr)
    {
        return LPB_VIDEO_SIDECAR_INVALID_ARGUMENT;
    }
    if ((request->target_container != LPB_VIDEO_SIDECAR_CONTAINER_MOV &&
         request->target_container != LPB_VIDEO_SIDECAR_CONTAINER_MP4) ||
        request->target_codec > LPB_VIDEO_SIDECAR_CODEC_HEVC ||
        (request->reserved & ~static_cast<uint32_t>(LPB_VIDEO_SIDECAR_EDIT_FLAG_FIT_COVER_CROP)) != 0U ||
        request->trim_start_us < 0 ||
        (request->trim_end_us > 0 && request->trim_end_us <= request->trim_start_us))
    {
        return LPB_VIDEO_SIDECAR_INVALID_ARGUMENT;
    }
    const uint32_t fit_mode = (request->reserved & static_cast<uint32_t>(LPB_VIDEO_SIDECAR_EDIT_FLAG_FIT_COVER_CROP)) != 0U ? 1U : 0U;
    const int user_rot_cw = ((request->rotation_degrees % 360) + 360) % 360;
    if (user_rot_cw != 0 && user_rot_cw != 90 && user_rot_cw != 180 && user_rot_cw != 270)
        return LPB_VIDEO_SIDECAR_INVALID_ARGUMENT;

    const auto check_cancel_edit = [&]() noexcept -> bool {
        bool cancelled = false;
        if (!query_cancelled(io, cancelled))
        {
            result_info->library_error = AVERROR(EIO);
            return true;
        }
        if (cancelled)
        {
            result_info->library_error = AVERROR_EXIT;
            return true;
        }
        return false;
    };

    IoState input_state{io};
    AvioContext input_io = create_input_io(&input_state);
    IoState output_state{io};
    AvioContext output_io = create_output_io(&output_state);
    if (!input_io || !output_io)
        return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;

    InputFormat input(nullptr, close_input);
    AVFormatContext* input_raw = avformat_alloc_context();
    if (!input_raw) return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
    input_raw->pb = input_io.get();
    input_raw->flags |= AVFMT_FLAG_CUSTOM_IO;
    int op = avformat_open_input(&input_raw, nullptr, nullptr, nullptr);
    if (op < 0 || !input_raw)
    {
        if (op == AVERROR_EXIT)
        {
            result_info->library_error = op;
            return map_error(op, nullptr);
        }
        if (check_cancel_edit())
        {
            return result_info->library_error == AVERROR(EIO)
                ? LPB_VIDEO_SIDECAR_IO_FAILURE
                : map_error(AVERROR_EXIT, nullptr);
        }
        result_info->library_error = op;
        return LPB_VIDEO_SIDECAR_DECODE_FAILURE;
    }
    input.reset(input_raw);
    op = avformat_find_stream_info(input.get(), nullptr);
    if (op < 0)
    {
        if (op == AVERROR_EXIT)
        {
            result_info->library_error = op;
            return map_error(op, nullptr);
        }
        if (check_cancel_edit())
        {
            return result_info->library_error == AVERROR(EIO)
                ? LPB_VIDEO_SIDECAR_IO_FAILURE
                : map_error(AVERROR_EXIT, nullptr);
        }
        result_info->library_error = op;
        return LPB_VIDEO_SIDECAR_DECODE_FAILURE;
    }

    const int video_index = av_find_best_stream(input.get(), AVMEDIA_TYPE_VIDEO, -1, -1, nullptr, 0);
    if (video_index < 0 || static_cast<unsigned>(video_index) >= input->nb_streams)
        return LPB_VIDEO_SIDECAR_UNSUPPORTED;

    AVStream* input_video = input->streams[video_index];
    if (!input_video || !input_video->codecpar ||
        input_video->time_base.num <= 0 || input_video->time_base.den <= 0 ||
        input_video->codecpar->width <= 0 || input_video->codecpar->height <= 0)
    {
        return LPB_VIDEO_SIDECAR_UNSUPPORTED;
    }

    int primary_audio_index = -1;
    if (request->remove_audio == 0U)
    {
        const int best_audio = av_find_best_stream(input.get(), AVMEDIA_TYPE_AUDIO, -1, video_index, nullptr, 0);
        if (best_audio >= 0 && static_cast<unsigned>(best_audio) < input->nb_streams &&
            is_usable_audio_stream(input->streams[best_audio]))
        {
            primary_audio_index = best_audio;
        }
        else
        {
            for (unsigned si = 0U; si < input->nb_streams; ++si)
            {
                if (is_usable_audio_stream(input->streams[si]))
                {
                    primary_audio_index = static_cast<int>(si);
                    break;
                }
            }
        }
    }

    const AVCodec* decoder = avcodec_find_decoder(input_video->codecpar->codec_id);
    if (!decoder) return LPB_VIDEO_SIDECAR_UNSUPPORTED;
    CodecContext decoder_context(avcodec_alloc_context3(decoder), free_codec);
    if (!decoder_context) return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
    if ((op = avcodec_parameters_to_context(decoder_context.get(), input_video->codecpar)) < 0 ||
        (op = avcodec_open2(decoder_context.get(), decoder, nullptr)) < 0)
    {
        result_info->library_error = op;
        return LPB_VIDEO_SIDECAR_DECODE_FAILURE;
    }

    int src_rot_cw = 0;
    uint32_t src_reflection = 0U;
    extract_stream_orientation(input_video, src_rot_cw, src_reflection);

    int eff_rot_cw = 0;
    uint32_t eff_reflection = 0U;
    compose_video_transform(
        src_rot_cw, src_reflection,
        user_rot_cw, request->flip_horizontal != 0U,
        eff_rot_cw, eff_reflection);

    const bool swap_wh = (eff_rot_cw == 90 || eff_rot_cw == 270);
    int out_w = swap_wh ? input_video->codecpar->height : input_video->codecpar->width;
    int out_h = swap_wh ? input_video->codecpar->width : input_video->codecpar->height;
    if ((out_w & 1) != 0) out_w = std::max(2, out_w & ~1);
    if ((out_h & 1) != 0) out_h = std::max(2, out_h & ~1);

    uint32_t target_codec = request->target_codec;
    if (target_codec == LPB_VIDEO_SIDECAR_CODEC_COPY)
    {
        target_codec = input_video->codecpar->codec_id == AV_CODEC_ID_HEVC
            ? LPB_VIDEO_SIDECAR_CODEC_HEVC
            : LPB_VIDEO_SIDECAR_CODEC_H264;
    }
    const AVPixelFormat src_fmt = static_cast<AVPixelFormat>(input_video->codecpar->format);
    const unsigned int src_depth = pixel_depth(src_fmt);
    const unsigned int working_depth = (target_codec == LPB_VIDEO_SIDECAR_CODEC_HEVC && src_depth == 10U) ? 10U : 8U;
    const AVPixelFormat working_fmt = working_depth == 10U ? AV_PIX_FMT_YUV420P10LE : AV_PIX_FMT_YUV420P;

    const char* fmt_name = request->target_container == LPB_VIDEO_SIDECAR_CONTAINER_MOV ? "mov" : "mp4";
    AVFormatContext* output_raw = nullptr;
    if ((op = avformat_alloc_output_context2(&output_raw, nullptr, fmt_name, nullptr)) < 0 || !output_raw)
    {
        result_info->library_error = op;
        return LPB_VIDEO_SIDECAR_MUX_FAILURE;
    }
    OutputFormat output(output_raw, free_output);
    output->pb = output_io.get();
    output->flags |= AVFMT_FLAG_CUSTOM_IO;
    output->avoid_negative_ts = AVFMT_AVOID_NEG_TS_DISABLED;

    AVStream* output_video = avformat_new_stream(output.get(), nullptr);
    if (!output_video) return LPB_VIDEO_SIDECAR_MUX_FAILURE;

    std::vector<EncoderCandidate> candidates;
    if (request->prefer_hardware != 0U)
    {
        if (target_codec == LPB_VIDEO_SIDECAR_CODEC_HEVC)
        {
            if (adapter == nullptr || adapter->vendor_id == 0x10deU)
                candidates.push_back({"hevc_nvenc", EncoderBackendKind::Nvenc,
                    working_depth == 10U ? AV_PIX_FMT_P010LE : AV_PIX_FMT_YUV420P});
            if (working_depth == 8U)
                candidates.push_back({"hevc_mf", EncoderBackendKind::MediaFoundationHw, AV_PIX_FMT_NV12});
        }
        else
        {
            if (adapter == nullptr || adapter->vendor_id == 0x10deU)
                candidates.push_back({"h264_nvenc", EncoderBackendKind::Nvenc, AV_PIX_FMT_YUV420P});
            candidates.push_back({"h264_mf", EncoderBackendKind::MediaFoundationHw, AV_PIX_FMT_NV12});
        }
    }
    if (adapter == nullptr)
        candidates.push_back({target_codec == LPB_VIDEO_SIDECAR_CODEC_HEVC ? "libx265" : "libx264",
            EncoderBackendKind::Software, working_fmt});

    const int crf = (request->crf >= 1 && request->crf <= 51) ? request->crf : 20;
    const auto workers = std::clamp(std::thread::hardware_concurrency(), 1U, 4U);
    const AVRational target_fps = compute_nominal_sidecar_frame_rate(input.get(), input_video);

    CodecContext encoder_context(nullptr, free_codec);
    const char* selected_encoder_name = nullptr;
    EncoderBackendKind selected_kind = EncoderBackendKind::Software;
    int last_open_err = AVERROR_ENCODER_NOT_FOUND;
    int hw_fallback_err = 0;

    for (const auto& candidate : candidates)
    {
        const AVCodec* enc = avcodec_find_encoder_by_name(candidate.name);
        if (!enc || !encoder_supports_pixel_format(enc, candidate.pix_fmt))
        {
            if (candidate.kind != EncoderBackendKind::Software)
            {
                hw_fallback_err = enc ? AVERROR(EINVAL) : (hw_fallback_err != 0 ? hw_fallback_err : AVERROR_ENCODER_NOT_FOUND);
            }
            continue;
        }

        CodecContext ctx(avcodec_alloc_context3(enc), free_codec);
        if (!ctx) return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
        ctx->codec_type = AVMEDIA_TYPE_VIDEO;
        ctx->codec_id = target_codec == LPB_VIDEO_SIDECAR_CODEC_HEVC ? AV_CODEC_ID_HEVC : AV_CODEC_ID_H264;
        ctx->width = out_w;
        ctx->height = out_h;
        ctx->pix_fmt = candidate.pix_fmt;
        ctx->time_base = input_video->time_base;
        ctx->framerate = target_fps;
        AVRational edit_sar = input_video->codecpar->sample_aspect_ratio;
        if (swap_wh && edit_sar.num > 0 && edit_sar.den > 0)
            edit_sar = av_inv_q(edit_sar);
        ctx->sample_aspect_ratio = edit_sar;
        ctx->gop_size = 15;
        ctx->max_b_frames = 0;
        ctx->flags |= AV_CODEC_FLAG_FRAME_DURATION;
        const bool is_editor_hdr_to_sdr = working_depth == 8U &&
            (src_depth > 8U ||
             input_video->codecpar->color_trc == AVCOL_TRC_ARIB_STD_B67 ||
             input_video->codecpar->color_trc == AVCOL_TRC_SMPTE2084 ||
             input_video->codecpar->color_primaries == AVCOL_PRI_BT2020);
        ctx->color_range = is_editor_hdr_to_sdr
            ? AVCOL_RANGE_MPEG
            : (input_video->codecpar->color_range != AVCOL_RANGE_UNSPECIFIED
                ? input_video->codecpar->color_range
                : AVCOL_RANGE_MPEG);
        ctx->color_primaries = is_editor_hdr_to_sdr
            ? AVCOL_PRI_BT709
            : input_video->codecpar->color_primaries;
        ctx->color_trc = is_editor_hdr_to_sdr
            ? AVCOL_TRC_BT709
            : input_video->codecpar->color_trc;
        ctx->colorspace = is_editor_hdr_to_sdr
            ? AVCOL_SPC_BT709
            : input_video->codecpar->color_space;
        if (input_video->codecpar->chroma_location >= AVCHROMA_LOC_UNSPECIFIED &&
            input_video->codecpar->chroma_location < AVCHROMA_LOC_NB)
        {
            ctx->chroma_sample_location = input_video->codecpar->chroma_location;
        }
        if ((output->oformat->flags & AVFMT_GLOBALHEADER) != 0)
            ctx->flags |= AV_CODEC_FLAG_GLOBAL_HEADER;

        AVDictionary* opts = nullptr;
        if (candidate.kind == EncoderBackendKind::Nvenc)
        {
            ctx->bit_rate = 0;
            (void)av_dict_set(&opts, "preset", "p4", 0);
            (void)av_dict_set(&opts, "tune", "hq", 0);
            (void)av_dict_set(&opts, "rc", "vbr", 0);
            (void)av_dict_set_int(&opts, "cq", std::max(1, crf), 0);
            (void)av_dict_set(&opts, "b_adapt", "0", 0);
            (void)av_dict_set(&opts, "aud", "0", 0);
            if (target_codec == LPB_VIDEO_SIDECAR_CODEC_HEVC)
            {
                (void)av_dict_set(&opts, "profile", working_depth == 10U ? "main10" : "main", 0);
                (void)av_dict_set(&opts, "tier", "main", 0);
            }
            else
            {
                (void)av_dict_set(&opts, "profile", "high", 0);
            }
        }
        else if (candidate.kind == EncoderBackendKind::MediaFoundationHw)
        {
            ctx->bit_rate = 0;
            (void)av_dict_set(&opts, "hw_encoding", "1", 0);
            (void)av_dict_set(&opts, "rate_control", "quality", 0);
            (void)av_dict_set_int(&opts, "quality", std::clamp(105 - crf, 30, 95), 0);
        }
        else
        {
            if (target_codec == LPB_VIDEO_SIDECAR_CODEC_HEVC)
                ctx->thread_count = static_cast<int>(workers);
            std::string params = target_codec == LPB_VIDEO_SIDECAR_CODEC_HEVC
                ? "annexb=1:aud=0:pools=" + std::to_string(workers) + ":frame-threads=1"
                : "annexb=1:aud=0:chromaloc=0";
            (void)av_dict_set(&opts, "preset", "medium", 0);
            (void)av_dict_set_int(&opts, "crf", crf, 0);
            (void)av_dict_set(&opts,
                target_codec == LPB_VIDEO_SIDECAR_CODEC_HEVC ? "x265-params" : "x264-params",
                params.c_str(), 0);
        }

        op = bind_encoder_device(ctx.get(), candidate.kind, adapter, &opts);
        if (op >= 0)
            op = avcodec_open2(ctx.get(), enc, &opts);
        av_dict_free(&opts);
        if (op < 0)
        {
            last_open_err = op;
            if (candidate.kind != EncoderBackendKind::Software)
            {
                hw_fallback_err = op;
                continue;
            }
            result_info->library_error = op;
            return map_error(op, nullptr);
        }

        encoder_context = std::move(ctx);
        selected_encoder_name = candidate.name;
        selected_kind = candidate.kind;
        break;
    }

    if (!encoder_context || selected_encoder_name == nullptr)
    {
        result_info->library_error = last_open_err;
        return LPB_VIDEO_SIDECAR_ENCODE_FAILURE;
    }

    if ((op = avcodec_parameters_from_context(output_video->codecpar, encoder_context.get())) < 0)
    {
        result_info->library_error = op;
        return LPB_VIDEO_SIDECAR_MUX_FAILURE;
    }
    output_video->time_base = (request->target_container == LPB_VIDEO_SIDECAR_CONTAINER_MP4)
        ? AVRational{1, 90000}
        : encoder_context->time_base;
    output_video->avg_frame_rate = input_video->avg_frame_rate;
    output_video->sample_aspect_ratio = encoder_context->sample_aspect_ratio;
    output_video->codecpar->codec_tag =
        (target_codec == LPB_VIDEO_SIDECAR_CODEC_HEVC)
            ? MKTAG('h', 'v', 'c', '1')
            : 0;

    const bool has_frame_edits = (op_count > 0U && ops != nullptr);
    struct MutedAudioInterval
    {
        int64_t start_us;
        int64_t end_us;
    };
    struct EdlVideoItem
    {
        uint32_t kind{0U};
        int64_t start_us{0};
        int64_t duration_us{0};
        int32_t frame_index{-1};
        const lpb_video_sidecar_frame_op_v1* raw_op{nullptr};
    };
    std::vector<EdlVideoItem> edl_video_items;
    std::vector<AudioTimelineSpan> edl_audio_spans;
    bool has_explicit_edl_audio = false;

    std::set<int32_t> deleted_frames;
    std::unordered_map<int32_t, const lpb_video_sidecar_frame_op_v1*> replace_map;
    std::unordered_map<int32_t, std::vector<const lpb_video_sidecar_frame_op_v1*>> insert_after_map;
    std::unordered_map<int32_t, int64_t> freeze_after_map;
    std::vector<MutedAudioInterval> muted_audio_intervals;
    if (has_frame_edits)
    {
        for (uint32_t i = 0U; i < op_count; ++i)
        {
            const auto& op_item = ops[i];
            if (op_item.struct_size < sizeof(lpb_video_sidecar_frame_op_v1))
                return LPB_VIDEO_SIDECAR_INVALID_ARGUMENT;
            if (op_item.kind == LPB_VIDEO_FRAME_OP_DELETE)
            {
                if (op_item.frame_index < 0) return LPB_VIDEO_SIDECAR_INVALID_ARGUMENT;
                deleted_frames.insert(op_item.frame_index);
            }
            else if (op_item.kind == LPB_VIDEO_FRAME_OP_REPLACE_RGB)
            {
                if (op_item.frame_index < 0 || !op_item.rgb24_pixels ||
                    op_item.rgb_width == 0U || op_item.rgb_height == 0U)
                    return LPB_VIDEO_SIDECAR_INVALID_ARGUMENT;
                replace_map[op_item.frame_index] = &op_item;
            }
            else if (op_item.kind == LPB_VIDEO_FRAME_OP_INSERT_RGB)
            {
                if (op_item.frame_index < -1 || !op_item.rgb24_pixels ||
                    op_item.rgb_width == 0U || op_item.rgb_height == 0U || op_item.duration_us <= 0)
                    return LPB_VIDEO_SIDECAR_INVALID_ARGUMENT;
                insert_after_map[op_item.frame_index].push_back(&op_item);
            }
            else if (op_item.kind == LPB_VIDEO_FRAME_OP_FREEZE_COPY)
            {
                if (op_item.frame_index < 0 || op_item.duration_us <= 0)
                    return LPB_VIDEO_SIDECAR_INVALID_ARGUMENT;
                freeze_after_map[op_item.frame_index] += op_item.duration_us;
            }
            else if (op_item.kind == LPB_VIDEO_FRAME_OP_MUTE_AUDIO_RANGE)
            {
                const uint64_t packed_start = (static_cast<uint64_t>(op_item.rgb_width) << 32U) |
                                              static_cast<uint32_t>(op_item.frame_index);
                const int64_t mute_start_us = static_cast<int64_t>(packed_start);
                if (mute_start_us < 0 || op_item.duration_us <= 0 ||
                    mute_start_us > (std::numeric_limits<int64_t>::max)() - op_item.duration_us)
                {
                    return LPB_VIDEO_SIDECAR_INVALID_ARGUMENT;
                }
                muted_audio_intervals.push_back({mute_start_us, mute_start_us + op_item.duration_us});
            }
            else if (op_item.kind == LPB_VIDEO_FRAME_OP_TIMELINE_VIDEO_SEGMENT)
            {
                const uint64_t packed_start = (static_cast<uint64_t>(op_item.rgb_width) << 32U) |
                                              static_cast<uint32_t>(op_item.frame_index);
                const int64_t seg_start_us = static_cast<int64_t>(packed_start);
                if (seg_start_us < 0 || op_item.duration_us <= 0)
                    return LPB_VIDEO_SIDECAR_INVALID_ARGUMENT;
                edl_video_items.push_back({op_item.kind, seg_start_us, op_item.duration_us, -1, &op_item});
            }
            else if (op_item.kind == LPB_VIDEO_FRAME_OP_TIMELINE_FREEZE_CLIP)
            {
                if (op_item.frame_index < 0 || op_item.duration_us <= 0)
                    return LPB_VIDEO_SIDECAR_INVALID_ARGUMENT;
                edl_video_items.push_back({op_item.kind, 0, op_item.duration_us, op_item.frame_index, &op_item});
            }
            else if (op_item.kind == LPB_VIDEO_FRAME_OP_TIMELINE_IMAGE_CLIP)
            {
                if (!op_item.rgb24_pixels || op_item.rgb_width == 0U || op_item.rgb_height == 0U || op_item.duration_us <= 0)
                    return LPB_VIDEO_SIDECAR_INVALID_ARGUMENT;
                edl_video_items.push_back({op_item.kind, 0, op_item.duration_us, -1, &op_item});
            }
            else if (op_item.kind == LPB_VIDEO_FRAME_OP_TIMELINE_EXTERNAL_VIDEO_CLIP)
            {
                const uint64_t packed_start = (static_cast<uint64_t>(op_item.rgb_width) << 32U) |
                                              static_cast<uint32_t>(op_item.frame_index);
                const int64_t seg_start_us = static_cast<int64_t>(packed_start);
                if (!op_item.rgb24_pixels || op_item.rgb_stride == 0U || seg_start_us < 0 || op_item.duration_us <= 0)
                    return LPB_VIDEO_SIDECAR_INVALID_ARGUMENT;
                edl_video_items.push_back({op_item.kind, seg_start_us, op_item.duration_us, -1, &op_item});
            }
            else if (op_item.kind == LPB_VIDEO_FRAME_OP_TIMELINE_AUDIO_SEGMENT)
            {
                const uint64_t packed_start = (static_cast<uint64_t>(op_item.rgb_width & 0xFFFFU) << 32U) |
                                              static_cast<uint32_t>(op_item.frame_index);
                const int64_t a_start_us = static_cast<int64_t>(packed_start);
                if (a_start_us < 0 || op_item.duration_us <= 0)
                    return LPB_VIDEO_SIDECAR_INVALID_ARGUMENT;
                const bool is_silent = (op_item.rgb_stride & 1U) != 0U;
                const uint32_t clip_vol_pct = op_item.rgb_height <= 200U ? op_item.rgb_height : 100U;
                AudioTimelineSpan sp{};
                sp.is_silence = is_silent;
                sp.src_start_us = a_start_us;
                sp.src_end_us = a_start_us + op_item.duration_us;
                sp.duration_us = op_item.duration_us;
                sp.gain_multiplier = is_silent ? 0.0f : (static_cast<float>(clip_vol_pct) / 100.0f);
                if (!is_silent && op_item.rgb24_pixels != nullptr)
                {
                    uint64_t ext_sz = 0U;
                    std::memcpy(&ext_sz, op_item.rgb24_pixels, sizeof(uint64_t));
                    if (ext_sz > 0U)
                    {
                        sp.ext_media_data = op_item.rgb24_pixels + sizeof(uint64_t);
                        sp.ext_media_size = static_cast<size_t>(ext_sz);
                    }
                }
                edl_audio_spans.push_back(sp);
                has_explicit_edl_audio = true;
            }
            else
            {
                return LPB_VIDEO_SIDECAR_INVALID_ARGUMENT;
            }
        }

        if (muted_audio_intervals.size() > 1U)
        {
            std::sort(muted_audio_intervals.begin(), muted_audio_intervals.end(),
                [](const MutedAudioInterval& a, const MutedAudioInterval& b) noexcept {
                    return a.start_us < b.start_us || (a.start_us == b.start_us && a.end_us < b.end_us);
                });
            std::vector<MutedAudioInterval> merged_mutes;
            merged_mutes.reserve(muted_audio_intervals.size());
            for (const auto& iv : muted_audio_intervals)
            {
                if (!merged_mutes.empty() && iv.start_us <= merged_mutes.back().end_us)
                    merged_mutes.back().end_us = std::max(merged_mutes.back().end_us, iv.end_us);
                else
                    merged_mutes.push_back(iv);
            }
            muted_audio_intervals = std::move(merged_mutes);
        }
    }
    const bool has_edl_timeline = !edl_video_items.empty();
    const bool has_video_timeline_rewrites =
        has_edl_timeline || !deleted_frames.empty() || !replace_map.empty() || !insert_after_map.empty() || !freeze_after_map.empty();

    AVStream* output_audio = nullptr;
    bool audio_stream_copy = false;
    bool audio_edit_transcode = false;
    bool audio_span_transcode = false;
    AudioEditPipeline audio_pipeline;
    AudioSpanAssembler audio_assembler;
    std::vector<AudioTimelineSpan> audio_spans;
    if (primary_audio_index >= 0)
    {
        AVStream* input_audio = input->streams[primary_audio_index];
        output_audio = avformat_new_stream(output.get(), nullptr);
        if (!output_audio) return LPB_VIDEO_SIDECAR_MUX_FAILURE;

        const bool has_trim = request->trim_start_us > 0 || request->trim_end_us > 0;
        const bool volume_unchanged = request->volume_percent == 100U;
        if (!has_frame_edits && !has_trim && volume_unchanged && input_audio->codecpar->codec_id == AV_CODEC_ID_AAC)
        {
            audio_stream_copy = true;
            if ((op = avcodec_parameters_copy(output_audio->codecpar, input_audio->codecpar)) < 0)
            {
                result_info->library_error = op;
                return LPB_VIDEO_SIDECAR_MUX_FAILURE;
            }
            output_audio->time_base = input_audio->time_base;
            output_audio->codecpar->codec_tag = 0;
        }
        else if (has_frame_edits)
        {
            const int64_t audio_origin_us = (input_video->start_time != AV_NOPTS_VALUE && input_video->start_time > 0)
                ? av_rescale_q(input_video->start_time, input_video->time_base, AVRational{1, 1000000})
                : 0;
            op = audio_assembler.open(input_audio, output_audio, output.get(), audio_origin_us);
            if (op < 0)
            {
                result_info->library_error = op;
                return LPB_VIDEO_SIDECAR_ENCODE_FAILURE;
            }
            audio_span_transcode = true;
        }
        else
        {
            const int64_t audio_origin_us = (input_video->start_time != AV_NOPTS_VALUE && input_video->start_time > 0)
                ? av_rescale_q(input_video->start_time, input_video->time_base, AVRational{1, 1000000})
                : 0;
            op = audio_pipeline.open(
                input_audio, output_audio, output.get(),
                request->trim_start_us, request->trim_end_us, request->volume_percent, audio_origin_us);
            if (op < 0)
            {
                result_info->library_error = op;
                return LPB_VIDEO_SIDECAR_ENCODE_FAILURE;
            }
            audio_edit_transcode = true;
        }
    }
    else if (request->remove_audio == 0U && has_explicit_edl_audio)
    {
        const bool has_ext_audio = std::any_of(edl_audio_spans.begin(), edl_audio_spans.end(),
            [](const AudioTimelineSpan& s) noexcept {
                return !s.is_silence && s.ext_media_data != nullptr && s.ext_media_size > 0U;
            });
        if (has_ext_audio)
        {
            output_audio = avformat_new_stream(output.get(), nullptr);
            if (!output_audio) return LPB_VIDEO_SIDECAR_MUX_FAILURE;
            op = audio_assembler.open_encoder_only(output_audio, output.get(), 48000, 2);
            if (op < 0)
            {
                result_info->library_error = op;
                return LPB_VIDEO_SIDECAR_ENCODE_FAILURE;
            }
            audio_span_transcode = true;
        }
    }

    AVDictionary* mux_opts = nullptr;
    (void)av_dict_set(&mux_opts, "movflags", "write_colr", 0);
    (void)av_dict_set(&mux_opts, "avoid_negative_ts", "disabled", 0);
    op = avformat_write_header(output.get(), &mux_opts);
    av_dict_free(&mux_opts);
    if (op < 0)
    {
        result_info->library_error = op;
        return LPB_VIDEO_SIDECAR_MUX_FAILURE;
    }

    const int unrot_w = swap_wh ? out_h : out_w;
    const int unrot_h = swap_wh ? out_w : out_h;
    const bool need_transform = (eff_rot_cw != 0 || eff_reflection != 0U);
    const bool need_pack = encoder_context->pix_fmt != working_fmt;

    Frame decoded(av_frame_alloc(), free_frame);
    Frame planar_work(av_frame_alloc(), free_frame);
    Frame transformed(av_frame_alloc(), free_frame);
    Frame enc_frame(av_frame_alloc(), free_frame);
    Packet pkt(av_packet_alloc(), free_packet);
    if (!decoded || !planar_work || !transformed || !enc_frame || !pkt)
        return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;

    planar_work->format = working_fmt;
    planar_work->width = unrot_w;
    planar_work->height = unrot_h;
    if ((op = av_frame_get_buffer(planar_work.get(), 32)) < 0)
        return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;

    transformed->format = working_fmt;
    transformed->width = out_w;
    transformed->height = out_h;
    if ((op = av_frame_get_buffer(transformed.get(), 32)) < 0)
        return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;

    enc_frame->format = encoder_context->pix_fmt;
    enc_frame->width = out_w;
    enc_frame->height = out_h;
    enc_frame->color_range = encoder_context->color_range;
    enc_frame->color_primaries = encoder_context->color_primaries;
    enc_frame->color_trc = encoder_context->color_trc;
    enc_frame->colorspace = encoder_context->colorspace;
    if ((op = av_frame_get_buffer(enc_frame.get(), 32)) < 0)
        return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;

    const bool use_perceptual_hdr_to_sdr = working_depth == 8U &&
        (src_depth > 8U ||
         input_video->codecpar->color_trc == AVCOL_TRC_ARIB_STD_B67 ||
         input_video->codecpar->color_trc == AVCOL_TRC_SMPTE2084 ||
         input_video->codecpar->color_primaries == AVCOL_PRI_BT2020);
    ScaleContext to_working(nullptr, free_scale);
    if (use_perceptual_hdr_to_sdr)
    {
        to_working.reset(sws_alloc_context());
        if (!to_working) return LPB_VIDEO_SIDECAR_UNSUPPORTED;
        (void)av_opt_set_int(to_working.get(), "intent", SWS_INTENT_PERCEPTUAL, 0);
    }
    else
    {
        to_working.reset(sws_getContext(
            decoder_context->width, decoder_context->height, src_fmt,
            unrot_w, unrot_h, working_fmt,
            SWS_BICUBIC, nullptr, nullptr, nullptr));
        if (!to_working) return LPB_VIDEO_SIDECAR_UNSUPPORTED;
        apply_sws_colorspace(to_working.get(), input_video->codecpar->color_space, input_video->codecpar->color_range);
    }

    ScaleContext to_encoder(nullptr, free_scale);
    if (need_pack)
    {
        to_encoder.reset(sws_getContext(
            out_w, out_h, working_fmt,
            out_w, out_h, encoder_context->pix_fmt,
            SWS_BICUBIC, nullptr, nullptr, nullptr));
        if (!to_encoder) return LPB_VIDEO_SIDECAR_UNSUPPORTED;
        apply_sws_colorspace(to_encoder.get(), encoder_context->colorspace, encoder_context->color_range);
    }

    const AVRational us_tb{1, 1000000};
    int64_t fallback_step_us = 33333;
    if (input_video->avg_frame_rate.num > 0 && input_video->avg_frame_rate.den > 0)
    {
        fallback_step_us = std::max<int64_t>(1,
            av_rescale_q(1, AVRational{input_video->avg_frame_rate.den, input_video->avg_frame_rate.num}, us_tb));
    }

    bool has_base_video_pts = false;
    int64_t base_video_pts = 0;
    uint32_t decoded_video_count = 0U;
    uint64_t encoded_video_packets = 0U;
    uint64_t emitted_video_frames = 0U;
    int64_t next_min_pts = 0;
    int64_t out_duration_us = 0;
    int64_t out_cursor_us = 0;
    bool stopped_video_at_end = false;
    bool emitted_head_inserts = false;
    PendingSei empty_sei;

    Frame fallback_frame(nullptr, free_frame);
    int64_t fallback_dur_us = fallback_step_us;

    const auto push_silence_audio_span = [&](int64_t dur_us) {
        if (!audio_span_transcode || dur_us <= 0) return;
        if (!audio_spans.empty() && audio_spans.back().is_silence)
            audio_spans.back().duration_us += dur_us;
        else
            audio_spans.push_back(AudioTimelineSpan{true, 0, 0, dur_us});
    };

    const auto append_raw_kept_audio_span = [&](int64_t src_start_us, int64_t dur_us) {
        if (!audio_span_transcode || dur_us <= 0) return;
        const int64_t src_end_us = src_start_us + dur_us;
        if (!audio_spans.empty() &&
            !audio_spans.back().is_silence &&
            std::llabs(audio_spans.back().src_end_us - src_start_us) <= 2500LL)
        {
            audio_spans.back().src_end_us = src_end_us;
            audio_spans.back().duration_us += dur_us;
        }
        else
        {
            audio_spans.push_back(AudioTimelineSpan{false, src_start_us, src_end_us, dur_us});
        }
    };

    const auto push_kept_audio_span = [&](int64_t src_start_us, int64_t dur_us) {
        if (!audio_span_transcode || dur_us <= 0) return;
        if (muted_audio_intervals.empty())
        {
            append_raw_kept_audio_span(src_start_us, dur_us);
            return;
        }

        int64_t cursor = src_start_us;
        const int64_t span_end = src_start_us + dur_us;
        for (const auto& iv : muted_audio_intervals)
        {
            if (iv.end_us <= cursor)
                continue;
            if (iv.start_us >= span_end)
                break;

            if (iv.start_us > cursor)
            {
                append_raw_kept_audio_span(cursor, iv.start_us - cursor);
                cursor = iv.start_us;
            }
            const int64_t mute_end = std::min(span_end, iv.end_us);
            if (mute_end > cursor)
            {
                push_silence_audio_span(mute_end - cursor);
                cursor = mute_end;
            }
        }
        if (cursor < span_end)
        {
            append_raw_kept_audio_span(cursor, span_end - cursor);
        }
    };

    const auto emit_packed_frame = [&](const AVFrame* pack_input, int64_t out_pts_us, int64_t frame_dur_us) -> int32_t {
        if (av_frame_make_writable(enc_frame.get()) < 0)
            return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;

        if (need_pack)
        {
            if (sws_scale(to_encoder.get(), pack_input->data, pack_input->linesize, 0,
                    out_h, enc_frame->data, enc_frame->linesize) != out_h)
            {
                return LPB_VIDEO_SIDECAR_ENCODE_FAILURE;
            }
        }
        else
        {
            if (av_frame_copy(enc_frame.get(), pack_input) < 0)
                return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
        }

        int64_t pts_tb = av_rescale_q(std::max<int64_t>(0, out_pts_us), us_tb, encoder_context->time_base);
        if (pts_tb < next_min_pts) pts_tb = next_min_pts;
        int64_t dur_tb = std::max<int64_t>(1, av_rescale_q(std::max<int64_t>(1, frame_dur_us), us_tb, encoder_context->time_base));
        next_min_pts = pts_tb + dur_tb;

        enc_frame->pts = pts_tb;
        enc_frame->duration = dur_tb;
        enc_frame->pict_type = AV_PICTURE_TYPE_NONE;
        enc_frame->flags &= ~AV_FRAME_FLAG_KEY;

        const int enc_res = encode_frame(
            encoder_context.get(), output.get(), output_video, enc_frame.get(), encoded_video_packets, empty_sei);
        if (enc_res < 0)
        {
            result_info->library_error = enc_res;
            return LPB_VIDEO_SIDECAR_ENCODE_FAILURE;
        }
        ++emitted_video_frames;
        out_duration_us = std::max(out_duration_us, out_pts_us + std::max<int64_t>(1, frame_dur_us));
        out_cursor_us = std::max(out_cursor_us, out_pts_us + std::max<int64_t>(1, frame_dur_us));
        return LPB_VIDEO_SIDECAR_OK;
    };

    const auto encode_single_avframe = [&](const AVFrame* src_av, int64_t out_pts_us, int64_t frame_dur_us,
                                           const AVFrame** out_pack_input = nullptr) -> int32_t {
        if (av_frame_make_writable(planar_work.get()) < 0 ||
            av_frame_make_writable(transformed.get()) < 0)
        {
            return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
        }
        if (use_perceptual_hdr_to_sdr)
        {
            Frame src_clone(av_frame_clone(src_av), free_frame);
            if (!src_clone) return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
            src_clone->flags &= ~AV_FRAME_FLAG_INTERLACED;
            if (src_clone->color_trc == AVCOL_TRC_UNSPECIFIED && input_video->codecpar->color_trc != AVCOL_TRC_UNSPECIFIED)
                src_clone->color_trc = input_video->codecpar->color_trc;
            if (src_clone->color_primaries == AVCOL_PRI_UNSPECIFIED)
            {
                if (input_video->codecpar->color_primaries != AVCOL_PRI_UNSPECIFIED)
                    src_clone->color_primaries = input_video->codecpar->color_primaries;
                else if (src_clone->color_trc == AVCOL_TRC_ARIB_STD_B67 || src_clone->color_trc == AVCOL_TRC_SMPTE2084)
                    src_clone->color_primaries = AVCOL_PRI_BT2020;
            }
            if (src_clone->colorspace == AVCOL_SPC_UNSPECIFIED)
            {
                if (input_video->codecpar->color_space != AVCOL_SPC_UNSPECIFIED)
                    src_clone->colorspace = input_video->codecpar->color_space;
                else if (src_clone->color_primaries == AVCOL_PRI_BT2020)
                    src_clone->colorspace = AVCOL_SPC_BT2020_NCL;
            }
            if (src_clone->color_range == AVCOL_RANGE_UNSPECIFIED)
            {
                src_clone->color_range = (input_video->codecpar->color_range != AVCOL_RANGE_UNSPECIFIED)
                    ? input_video->codecpar->color_range
                    : AVCOL_RANGE_MPEG;
            }
            planar_work->color_range = encoder_context->color_range;
            planar_work->color_primaries = encoder_context->color_primaries;
            planar_work->color_trc = encoder_context->color_trc;
            planar_work->colorspace = encoder_context->colorspace;
            if (sws_scale_frame(to_working.get(), planar_work.get(), src_clone.get()) < 0)
                return LPB_VIDEO_SIDECAR_ENCODE_FAILURE;
        }
        else
        {
            if (sws_scale(to_working.get(), src_av->data, src_av->linesize, 0,
                    decoder_context->height, planar_work->data, planar_work->linesize) != unrot_h)
            {
                return LPB_VIDEO_SIDECAR_ENCODE_FAILURE;
            }
        }

        const AVFrame* pack_input = planar_work.get();
        if (need_transform)
        {
            if (!rotate_frame(planar_work.get(), transformed.get(), eff_rot_cw, working_depth, eff_reflection))
                return LPB_VIDEO_SIDECAR_UNSUPPORTED;
            pack_input = transformed.get();
        }
        if (out_pack_input) *out_pack_input = pack_input;
        return emit_packed_frame(pack_input, out_pts_us, frame_dur_us);
    };

    const auto prepare_rgb_replaced = [&](const lpb_video_sidecar_frame_op_v1& rgb_op,
                                          const AVFrame*& out_pack_input) -> int32_t {
        const bool user_swap = (user_rot_cw == 90 || user_rot_cw == 270);
        const int u_w = user_swap ? out_h : out_w;
        const int u_h = user_swap ? out_w : out_h;
        const bool need_user_xform = (user_rot_cw != 0 || request->flip_horizontal != 0U);

        if (need_user_xform)
        {
            Frame user_work(av_frame_alloc(), free_frame);
            if (!user_work) return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
            user_work->format = working_fmt;
            user_work->width = u_w;
            user_work->height = u_h;
            if (av_frame_get_buffer(user_work.get(), 32) < 0)
                return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
            if (!fill_planar_yuv_from_rgb24_fit(
                    rgb_op.rgb24_pixels, rgb_op.rgb_width, rgb_op.rgb_height, rgb_op.rgb_stride,
                    user_work.get(), working_fmt,
                    encoder_context->color_primaries, encoder_context->color_trc,
                    encoder_context->colorspace, encoder_context->color_range, fit_mode))
            {
                return LPB_VIDEO_SIDECAR_ENCODE_FAILURE;
            }
            if (av_frame_make_writable(transformed.get()) < 0)
                return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
            const uint32_t u_refl = request->flip_horizontal != 0U ? 1U : 0U;
            if (!rotate_frame(user_work.get(), transformed.get(), user_rot_cw, working_depth, u_refl))
                return LPB_VIDEO_SIDECAR_UNSUPPORTED;
            out_pack_input = transformed.get();
        }
        else
        {
            if (av_frame_make_writable(transformed.get()) < 0)
                return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
            if (!fill_planar_yuv_from_rgb24_fit(
                    rgb_op.rgb24_pixels, rgb_op.rgb_width, rgb_op.rgb_height, rgb_op.rgb_stride,
                    transformed.get(), working_fmt,
                    encoder_context->color_primaries, encoder_context->color_trc,
                    encoder_context->colorspace, encoder_context->color_range, fit_mode))
            {
                return LPB_VIDEO_SIDECAR_ENCODE_FAILURE;
            }
            out_pack_input = transformed.get();
        }
        return LPB_VIDEO_SIDECAR_OK;
    };

    const auto emit_rgb_replaced = [&](const lpb_video_sidecar_frame_op_v1& rgb_op, int64_t out_pts_us, int64_t dur_us,
                                         const AVFrame** out_pack_input) -> int32_t {
        const AVFrame* pack_input = nullptr;
        const int32_t prep_st = prepare_rgb_replaced(rgb_op, pack_input);
        if (prep_st != LPB_VIDEO_SIDECAR_OK) return prep_st;
        if (out_pack_input) *out_pack_input = pack_input;
        return emit_packed_frame(pack_input, out_pts_us, dur_us);
    };

    const auto emit_inserts_for_index = [&](int32_t after_idx) -> int32_t {
        if (!has_frame_edits) return LPB_VIDEO_SIDECAR_OK;
        const auto found = insert_after_map.find(after_idx);
        if (found == insert_after_map.end()) return LPB_VIDEO_SIDECAR_OK;

        for (const auto* ins_op : found->second)
        {
            const AVFrame* prepared_ref = nullptr;
            const int32_t prep_st = prepare_rgb_replaced(*ins_op, prepared_ref);
            if (prep_st != LPB_VIDEO_SIDECAR_OK) return prep_st;

            const int64_t total_us = std::max<int64_t>(1, ins_op->duration_us);
            const int steps = static_cast<int>(std::clamp<int64_t>((total_us + 99999LL) / 100000LL, 1, 300));
            const int64_t base_slice = total_us / steps;
            int64_t rem = total_us % steps;
            for (int s = 0; s < steps; ++s)
            {
                const int64_t slice_us = base_slice + (rem > 0 ? 1 : 0);
                if (rem > 0) --rem;
                const int32_t st = emit_packed_frame(prepared_ref, out_cursor_us, slice_us);
                if (st != LPB_VIDEO_SIDECAR_OK) return st;
                push_silence_audio_span(slice_us);
            }
        }
        return LPB_VIDEO_SIDECAR_OK;
    };

    const auto handle_decoded_video = [&]() -> int32_t {
        if (stopped_video_at_end)
        {
            av_frame_unref(decoded.get());
            return LPB_VIDEO_SIDECAR_OK;
        }
        const int64_t raw_pts = decoded->best_effort_timestamp != AV_NOPTS_VALUE
            ? decoded->best_effort_timestamp
            : decoded->pts;
        int64_t pts_us = 0;
        if (raw_pts != AV_NOPTS_VALUE)
        {
            if (!has_base_video_pts) { has_base_video_pts = true; base_video_pts = raw_pts; }
            pts_us = std::max<int64_t>(0, av_rescale_q(raw_pts - base_video_pts, input_video->time_base, us_tb));
        }
        else
        {
            pts_us = static_cast<int64_t>(decoded_video_count) * fallback_step_us;
        }
        const int64_t dur_us = decoded->duration > 0
            ? av_rescale_q(decoded->duration, input_video->time_base, us_tb)
            : fallback_step_us;
        const int32_t frame_idx = static_cast<int32_t>(decoded_video_count);
        ++decoded_video_count;

        if (pts_us < request->trim_start_us)
        {
            fallback_frame.reset(av_frame_clone(decoded.get()));
            fallback_dur_us = dur_us;
            av_frame_unref(decoded.get());
            return LPB_VIDEO_SIDECAR_OK;
        }
        if (request->trim_end_us > 0 && pts_us > request->trim_end_us)
        {
            if (emitted_video_frames == 0U && !fallback_frame && !has_frame_edits)
            {
                const int32_t st = encode_single_avframe(decoded.get(), 0, dur_us);
                av_frame_unref(decoded.get());
                stopped_video_at_end = true;
                return st;
            }
            stopped_video_at_end = true;
            av_frame_unref(decoded.get());
            return LPB_VIDEO_SIDECAR_OK;
        }

        if (!emitted_head_inserts)
        {
            emitted_head_inserts = true;
            const int32_t head_st = emit_inserts_for_index(-1);
            if (head_st != LPB_VIDEO_SIDECAR_OK)
            {
                av_frame_unref(decoded.get());
                return head_st;
            }
        }

        const bool is_deleted = has_video_timeline_rewrites && deleted_frames.contains(frame_idx);
        if (!is_deleted)
        {
            const int64_t emit_pts_us = has_video_timeline_rewrites ? out_cursor_us : (pts_us - request->trim_start_us);
            const AVFrame* pack_used = nullptr;
            int32_t st = LPB_VIDEO_SIDECAR_OK;
            const auto rep_it = has_frame_edits ? replace_map.find(frame_idx) : replace_map.end();
            if (rep_it != replace_map.end())
                st = emit_rgb_replaced(*rep_it->second, emit_pts_us, dur_us, &pack_used);
            else
                st = encode_single_avframe(decoded.get(), emit_pts_us, dur_us, &pack_used);
            if (st != LPB_VIDEO_SIDECAR_OK)
            {
                av_frame_unref(decoded.get());
                return st;
            }
            push_kept_audio_span(pts_us, dur_us);

            const auto freeze_it = has_frame_edits ? freeze_after_map.find(frame_idx) : freeze_after_map.end();
            if (freeze_it != freeze_after_map.end() && freeze_it->second > 0 && pack_used != nullptr)
            {
                const int64_t freeze_total = freeze_it->second;
                const int steps = static_cast<int>(std::clamp<int64_t>((freeze_total + 99999LL) / 100000LL, 1, 300));
                const int64_t base_slice = freeze_total / steps;
                int64_t rem = freeze_total % steps;
                for (int s = 0; s < steps; ++s)
                {
                    const int64_t slice_us = base_slice + (rem > 0 ? 1 : 0);
                    if (rem > 0) --rem;
                    const int32_t fst = emit_packed_frame(pack_used, out_cursor_us, slice_us);
                    if (fst != LPB_VIDEO_SIDECAR_OK)
                    {
                        av_frame_unref(decoded.get());
                        return fst;
                    }
                    push_silence_audio_span(slice_us);
                }
            }
        }

        if (has_frame_edits)
        {
            const int32_t ins_st = emit_inserts_for_index(frame_idx);
            if (ins_st != LPB_VIDEO_SIDECAR_OK)
            {
                av_frame_unref(decoded.get());
                return ins_st;
            }
        }

        av_frame_unref(decoded.get());
        return LPB_VIDEO_SIDECAR_OK;
    };

    if (has_edl_timeline)
    {
        // Pass 1: 顺序扫描源容器，提取准确基准视频 PTS（与播放器 ComputeBasePtsInStreamTb 对齐）并收集源音频与源帧 PTS 表
        int64_t min_video_pts = (std::numeric_limits<int64_t>::max)();
        std::vector<int64_t> sorted_source_raw_pts;
        if (input_video->start_time != AV_NOPTS_VALUE)
        {
            const int64_t start_us = av_rescale_q(input_video->start_time, input_video->time_base, us_tb);
            if (start_us >= -86400000000LL && start_us <= 86400000000LL)
            {
                has_base_video_pts = true;
                base_video_pts = input_video->start_time;
            }
        }
        while ((op = av_read_frame(input.get(), pkt.get())) >= 0)
        {
            if (check_cancel_edit())
            {
                av_packet_unref(pkt.get());
                return LPB_VIDEO_SIDECAR_CANCELLED;
            }
            if (pkt->stream_index == video_index)
            {
                const int64_t raw_pts = pkt->pts != AV_NOPTS_VALUE ? pkt->pts : pkt->dts;
                if (raw_pts != AV_NOPTS_VALUE)
                {
                    if (!has_base_video_pts && raw_pts < min_video_pts)
                    {
                        min_video_pts = raw_pts;
                    }
                    if (!replace_map.empty())
                    {
                        sorted_source_raw_pts.push_back(raw_pts);
                    }
                }
            }
            if (primary_audio_index >= 0 && pkt->stream_index == primary_audio_index &&
                output_audio != nullptr && audio_span_transcode)
            {
                op = audio_assembler.push_packet(pkt.get());
                av_packet_unref(pkt.get());
                if (op < 0)
                {
                    result_info->library_error = op;
                    return LPB_VIDEO_SIDECAR_ENCODE_FAILURE;
                }
                continue;
            }
            av_packet_unref(pkt.get());
        }
        if (!has_base_video_pts && min_video_pts != (std::numeric_limits<int64_t>::max)())
        {
            has_base_video_pts = true;
            base_video_pts = min_video_pts;
            if (audio_span_transcode && audio_assembler.origin_us == 0 && base_video_pts > 0)
            {
                audio_assembler.origin_us = av_rescale_q(base_video_pts, input_video->time_base, us_tb);
            }
        }
        std::vector<int64_t> sorted_source_pts_us;
        if (!replace_map.empty() && !sorted_source_raw_pts.empty())
        {
            std::sort(sorted_source_raw_pts.begin(), sorted_source_raw_pts.end());
            sorted_source_pts_us.reserve(sorted_source_raw_pts.size());
            const int64_t base_pts = has_base_video_pts ? base_video_pts : sorted_source_raw_pts.front();
            for (const int64_t rp : sorted_source_raw_pts)
            {
                sorted_source_pts_us.push_back(
                    std::max<int64_t>(0, av_rescale_q(rp - base_pts, input_video->time_base, us_tb)));
            }
        }
        auto find_replace_op_for_pts_us = [&](int64_t target_pts_us) -> const lpb_video_sidecar_frame_op_v1* {
            if (replace_map.empty() || sorted_source_pts_us.empty())
                return nullptr;
            auto it = std::lower_bound(sorted_source_pts_us.begin(), sorted_source_pts_us.end(), target_pts_us);
            int32_t best_idx = -1;
            int64_t best_diff = 2500LL;
            if (it != sorted_source_pts_us.end())
            {
                const int64_t d = std::abs(*it - target_pts_us);
                if (d <= best_diff)
                {
                    best_diff = d;
                    best_idx = static_cast<int32_t>(it - sorted_source_pts_us.begin());
                }
            }
            if (it != sorted_source_pts_us.begin())
            {
                auto prev = std::prev(it);
                const int64_t d = std::abs(*prev - target_pts_us);
                if (d <= best_diff)
                {
                    best_diff = d;
                    best_idx = static_cast<int32_t>(prev - sorted_source_pts_us.begin());
                }
            }
            if (best_idx < 0)
                return nullptr;
            auto rep_it = replace_map.find(best_idx);
            return rep_it != replace_map.end() ? rep_it->second : nullptr;
        };

        // Pass 2: 按 EDL 片段顺序解码并拼接视频帧（支持分割、波纹删、拖边裁、换序、定格、外图）
        // Uniform retiming produces a run of holds in source order. Keep the
        // decoder cursor between them, including buffered frames after EOF.
        int64_t next_hold_index = -1;
        for (const auto& item : edl_video_items)
        {
            if (check_cancel_edit())
                return LPB_VIDEO_SIDECAR_CANCELLED;

            if (item.kind == LPB_VIDEO_FRAME_OP_TIMELINE_IMAGE_CLIP && item.raw_op != nullptr)
            {
                // Prepare planar YUV once per image clip outside the slice loop (eliminates up to 300x SwsContext/rotate churn).
                const AVFrame* prepared_img = nullptr;
                const int32_t prep_st = prepare_rgb_replaced(*item.raw_op, prepared_img);
                if (prep_st != LPB_VIDEO_SIDECAR_OK) return prep_st;

                const int steps = static_cast<int>(std::clamp<int64_t>((item.duration_us + 99999LL) / 100000LL, 1, 300));
                const int64_t base_slice = item.duration_us / steps;
                int64_t rem = item.duration_us % steps;
                for (int s = 0; s < steps; ++s)
                {
                    const int64_t slice_us = base_slice + (rem > 0 ? 1 : 0);
                    if (rem > 0) --rem;
                    const int32_t st = emit_packed_frame(prepared_img, out_cursor_us, slice_us);
                    if (st != LPB_VIDEO_SIDECAR_OK) return st;
                }
                if (!has_explicit_edl_audio)
                    push_silence_audio_span(item.duration_us);
                continue;
            }

            if (item.kind == LPB_VIDEO_FRAME_OP_TIMELINE_EXTERNAL_VIDEO_CLIP && item.raw_op != nullptr)
            {
                struct MemBufState
                {
                    const uint8_t* data;
                    size_t size;
                    size_t pos;
                };
                auto mem_read = [](void* opaque, uint8_t* buf, int buf_size) -> int {
                    auto* st = static_cast<MemBufState*>(opaque);
                    if (!st || st->pos >= st->size) return AVERROR_EOF;
                    const size_t avail = st->size - st->pos;
                    const size_t to_read = std::min<size_t>(avail, static_cast<size_t>(std::max(0, buf_size)));
                    if (to_read == 0U) return AVERROR_EOF;
                    std::memcpy(buf, st->data + st->pos, to_read);
                    st->pos += to_read;
                    return static_cast<int>(to_read);
                };
                auto mem_seek = [](void* opaque, int64_t offset, int whence) -> int64_t {
                    auto* st = static_cast<MemBufState*>(opaque);
                    if (!st) return AVERROR(EINVAL);
                    if ((whence & AVSEEK_SIZE) != 0) return static_cast<int64_t>(st->size);
                    int64_t next = 0;
                    const int origin = whence & ~AVSEEK_FORCE;
                    if (origin == SEEK_SET) next = offset;
                    else if (origin == SEEK_CUR) next = static_cast<int64_t>(st->pos) + offset;
                    else if (origin == SEEK_END) next = static_cast<int64_t>(st->size) + offset;
                    else return AVERROR(EINVAL);
                    if (next < 0 || static_cast<size_t>(next) > st->size) return AVERROR(EINVAL);
                    st->pos = static_cast<size_t>(next);
                    return next;
                };

                MemBufState mem_state{item.raw_op->rgb24_pixels, static_cast<size_t>(item.raw_op->rgb_stride), 0U};
                uint8_t* io_buf = static_cast<uint8_t*>(av_malloc(65536));
                if (!io_buf) return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
                AVIOContext* ext_avio = avio_alloc_context(io_buf, 65536, 0, &mem_state, mem_read, nullptr, mem_seek);
                if (!ext_avio) { av_free(io_buf); return LPB_VIDEO_SIDECAR_INTERNAL_ERROR; }

                AVFormatContext* ext_fmt_raw = avformat_alloc_context();
                if (!ext_fmt_raw)
                {
                    av_freep(&ext_avio->buffer);
                    avio_context_free(&ext_avio);
                    return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
                }
                ext_fmt_raw->pb = ext_avio;
                ext_fmt_raw->flags |= AVFMT_FLAG_CUSTOM_IO;

                auto close_ext = [&]() {
                    if (ext_fmt_raw) avformat_close_input(&ext_fmt_raw);
                    if (ext_avio)
                    {
                        av_freep(&ext_avio->buffer);
                        avio_context_free(&ext_avio);
                    }
                };

                if (avformat_open_input(&ext_fmt_raw, nullptr, nullptr, nullptr) < 0 ||
                    avformat_find_stream_info(ext_fmt_raw, nullptr) < 0)
                {
                    close_ext();
                    return LPB_VIDEO_SIDECAR_DECODE_FAILURE;
                }

                int ext_v_idx = av_find_best_stream(ext_fmt_raw, AVMEDIA_TYPE_VIDEO, -1, -1, nullptr, 0);
                if (ext_v_idx < 0)
                {
                    close_ext();
                    return LPB_VIDEO_SIDECAR_DECODE_FAILURE;
                }

                AVStream* ext_vs = ext_fmt_raw->streams[ext_v_idx];
                const AVCodec* ext_dec_codec = avcodec_find_decoder(ext_vs->codecpar->codec_id);
                if (!ext_dec_codec) { close_ext(); return LPB_VIDEO_SIDECAR_DECODE_FAILURE; }
                CodecContext ext_dec(avcodec_alloc_context3(ext_dec_codec), free_codec);
                if (!ext_dec || avcodec_parameters_to_context(ext_dec.get(), ext_vs->codecpar) < 0 ||
                    avcodec_open2(ext_dec.get(), ext_dec_codec, nullptr) < 0)
                {
                    close_ext();
                    return LPB_VIDEO_SIDECAR_DECODE_FAILURE;
                }

                const int64_t ext_seg_start_us = item.start_us;
                const int64_t ext_seg_end_us = item.start_us + item.duration_us;
                const int64_t ext_seg_out_start_us = out_cursor_us;
                int64_t ext_fallback_step_us = fallback_step_us;
                if (ext_vs->avg_frame_rate.num > 0 && ext_vs->avg_frame_rate.den > 0)
                {
                    ext_fallback_step_us = std::max<int64_t>(1,
                        av_rescale_q(1, AVRational{ext_vs->avg_frame_rate.den, ext_vs->avg_frame_rate.num}, us_tb));
                }

                // Anchor ext_base_pts BEFORE seeking (peeking initial packets if start_time == AV_NOPTS_VALUE).
                bool ext_has_base_pts = false;
                int64_t ext_base_pts = 0;
                if (ext_vs->start_time != AV_NOPTS_VALUE)
                {
                    const int64_t start_us = av_rescale_q(ext_vs->start_time, ext_vs->time_base, us_tb);
                    if (start_us >= -86400000000LL && start_us <= 86400000000LL)
                    {
                        ext_base_pts = ext_vs->start_time;
                        ext_has_base_pts = true;
                    }
                }
                if (!ext_has_base_pts)
                {
                    int64_t min_ext_pts = (std::numeric_limits<int64_t>::max)();
                    int seen_ext_pkts = 0;
                    Packet probe_pkt(av_packet_alloc(), free_packet);
                    if (probe_pkt)
                    {
                        while (seen_ext_pkts < 16 && av_read_frame(ext_fmt_raw, probe_pkt.get()) >= 0)
                        {
                            if (probe_pkt->stream_index == ext_v_idx)
                            {
                                const int64_t rp = probe_pkt->pts != AV_NOPTS_VALUE ? probe_pkt->pts : probe_pkt->dts;
                                if (rp != AV_NOPTS_VALUE && rp < min_ext_pts)
                                    min_ext_pts = rp;
                                ++seen_ext_pkts;
                            }
                            av_packet_unref(probe_pkt.get());
                        }
                    }
                    if (min_ext_pts != (std::numeric_limits<int64_t>::max)())
                    {
                        ext_base_pts = min_ext_pts;
                        ext_has_base_pts = true;
                    }
                    if (av_seek_frame(ext_fmt_raw, ext_v_idx, ext_has_base_pts ? ext_base_pts : 0, AVSEEK_FLAG_BACKWARD) < 0)
                        av_seek_frame(ext_fmt_raw, -1, 0, AVSEEK_FLAG_BACKWARD);
                    avcodec_flush_buffers(ext_dec.get());
                }
                if (ext_seg_start_us > 0)
                {
                    const int64_t seek_ts = (ext_has_base_pts ? ext_base_pts : 0) +
                                            av_rescale_q(ext_seg_start_us, us_tb, ext_vs->time_base);
                    if (av_seek_frame(ext_fmt_raw, ext_v_idx, seek_ts, AVSEEK_FLAG_BACKWARD) < 0)
                        av_seek_frame(ext_fmt_raw, -1, 0, AVSEEK_FLAG_BACKWARD);
                    avcodec_flush_buffers(ext_dec.get());
                }

                // 读取外部视频流旋转矩阵，并与用户全局旋转/镜像组合
                int ext_src_rot_cw = 0;
                uint32_t ext_src_refl = 0U;
                extract_stream_orientation(ext_vs, ext_src_rot_cw, ext_src_refl);
                int ext_eff_rot_cw = 0;
                uint32_t ext_eff_refl = 0U;
                compose_video_transform(
                    ext_src_rot_cw, ext_src_refl,
                    user_rot_cw, request->flip_horizontal != 0U,
                    ext_eff_rot_cw, ext_eff_refl);
                const bool ext_need_xform = (ext_eff_rot_cw != 0 || ext_eff_refl != 0U);
                const bool ext_swap_wh = (ext_eff_rot_cw == 90 || ext_eff_rot_cw == 270);

                SwsContext* ext_to_work_sws = nullptr;
                int ext_in_w = 0, ext_in_h = 0;
                AVPixelFormat ext_in_fmt = AV_PIX_FMT_NONE;
                SwsContext* ext_fit_sws = nullptr;
                int ext_fit_src_w = 0, ext_fit_src_h = 0, ext_fit_w = 0, ext_fit_h = 0;

                Frame ext_work(nullptr, free_frame);
                Frame ext_rgb_tmp(nullptr, free_frame);
                Frame ext_oriented(nullptr, free_frame);
                Frame ext_scaled(nullptr, free_frame);
                Frame ext_canvas(av_frame_alloc(), free_frame);
                if (!ext_canvas) { close_ext(); return LPB_VIDEO_SIDECAR_INTERNAL_ERROR; }
                ext_canvas->format = working_fmt;
                ext_canvas->width = out_w;
                ext_canvas->height = out_h;
                if (av_frame_get_buffer(ext_canvas.get(), 32) < 0)
                {
                    close_ext();
                    return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
                }

                Frame ext_frame(av_frame_alloc(), free_frame);
                Packet ext_pkt(av_packet_alloc(), free_packet);
                int64_t ext_decoded_cnt = 0;
                int64_t ext_emitted_dur_us = 0;
                bool ext_done = false;
                int32_t ext_err = LPB_VIDEO_SIDECAR_OK;
                const AVPixFmtDescriptor* ext_pix_desc = av_pix_fmt_desc_get(static_cast<AVPixelFormat>(ext_vs->codecpar->format));
                const bool ext_is_hdr =
                    ext_vs->codecpar->color_trc == AVCOL_TRC_ARIB_STD_B67 ||
                    ext_vs->codecpar->color_trc == AVCOL_TRC_SMPTE2084 ||
                    ext_vs->codecpar->color_primaries == AVCOL_PRI_BT2020 ||
                    (ext_pix_desc != nullptr && ext_pix_desc->comp[0].depth > 8);
                const bool ext_is_hdr_to_sdr = (working_depth == 8U) && ext_is_hdr;
                const bool ext_is_sdr_to_hdr10 = (working_depth == 10U) && !ext_is_hdr &&
                    (encoder_context->color_trc == AVCOL_TRC_ARIB_STD_B67 ||
                     encoder_context->color_trc == AVCOL_TRC_SMPTE2084);

                // 1-frame lookahead for accurate VFR & straddling-frame duration clipping (matches TIMELINE_VIDEO_SEGMENT)
                Frame pending_ext_frame(nullptr, free_frame);
                int64_t pending_ext_pts_us = 0;
                int64_t pending_ext_raw_dur_us = ext_fallback_step_us;

                auto render_and_emit_ext_frame = [&](const AVFrame* src_ext, int64_t out_pts_us, int64_t dur_out_us) -> int32_t {
                    const AVPixelFormat ext_src_fmt = static_cast<AVPixelFormat>(src_ext->format);
                    const int raw_w = std::max(2, src_ext->width & ~1);
                    const int raw_h = std::max(2, src_ext->height & ~1);
                    const int ext_src_cs = src_ext->colorspace != AVCOL_SPC_UNSPECIFIED
                        ? src_ext->colorspace : ext_vs->codecpar->color_space;
                    const int ext_src_cr = src_ext->color_range != AVCOL_RANGE_UNSPECIFIED
                        ? src_ext->color_range : ext_vs->codecpar->color_range;

                    if (!ext_to_work_sws || ext_in_w != src_ext->width || ext_in_h != src_ext->height || ext_in_fmt != ext_src_fmt)
                    {
                        if (ext_to_work_sws) sws_freeContext(ext_to_work_sws);
                        if (ext_is_hdr_to_sdr)
                        {
                            ext_to_work_sws = sws_alloc_context();
                            if (ext_to_work_sws)
                                (void)av_opt_set_int(ext_to_work_sws, "intent", SWS_INTENT_PERCEPTUAL, 0);
                        }
                        else if (ext_is_sdr_to_hdr10)
                        {
                            ext_to_work_sws = sws_getContext(
                                src_ext->width, src_ext->height, ext_src_fmt,
                                raw_w, raw_h, AV_PIX_FMT_RGB24,
                                SWS_BICUBIC, nullptr, nullptr, nullptr);
                            if (ext_to_work_sws)
                                apply_sws_colorspace_src_dst(ext_to_work_sws, ext_src_cs, ext_src_cr, AVCOL_SPC_BT709, AVCOL_RANGE_JPEG);
                            ext_rgb_tmp.reset(av_frame_alloc());
                            if (!ext_rgb_tmp) return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
                            ext_rgb_tmp->format = AV_PIX_FMT_RGB24;
                            ext_rgb_tmp->width = raw_w;
                            ext_rgb_tmp->height = raw_h;
                            if (av_frame_get_buffer(ext_rgb_tmp.get(), 32) < 0)
                                return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
                        }
                        else
                        {
                            ext_to_work_sws = sws_getContext(
                                src_ext->width, src_ext->height, ext_src_fmt,
                                raw_w, raw_h, working_fmt,
                                SWS_BILINEAR, nullptr, nullptr, nullptr);
                            if (ext_to_work_sws)
                            {
                                apply_sws_colorspace_src_dst(
                                    ext_to_work_sws,
                                    ext_src_cs, ext_src_cr,
                                    encoder_context->colorspace, encoder_context->color_range);
                            }
                        }
                        ext_in_w = src_ext->width;
                        ext_in_h = src_ext->height;
                        ext_in_fmt = ext_src_fmt;
                        ext_work.reset(av_frame_alloc());
                        if (!ext_work) return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
                        ext_work->format = working_fmt;
                        ext_work->width = raw_w;
                        ext_work->height = raw_h;
                        if (av_frame_get_buffer(ext_work.get(), 32) < 0)
                            return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
                    }
                    if (!ext_to_work_sws || av_frame_make_writable(ext_work.get()) < 0)
                        return LPB_VIDEO_SIDECAR_ENCODE_FAILURE;

                    bool ext_scaled_ok = false;
                    if (ext_is_hdr_to_sdr)
                    {
                        Frame ext_clone(av_frame_clone(src_ext), free_frame);
                        if (ext_clone)
                        {
                            ext_clone->flags &= ~AV_FRAME_FLAG_INTERLACED;
                            if (ext_clone->color_trc == AVCOL_TRC_UNSPECIFIED && ext_vs->codecpar->color_trc != AVCOL_TRC_UNSPECIFIED)
                                ext_clone->color_trc = ext_vs->codecpar->color_trc;
                            if (ext_clone->color_primaries == AVCOL_PRI_UNSPECIFIED)
                            {
                                if (ext_vs->codecpar->color_primaries != AVCOL_PRI_UNSPECIFIED)
                                    ext_clone->color_primaries = ext_vs->codecpar->color_primaries;
                                else if (ext_clone->color_trc == AVCOL_TRC_ARIB_STD_B67 || ext_clone->color_trc == AVCOL_TRC_SMPTE2084)
                                    ext_clone->color_primaries = AVCOL_PRI_BT2020;
                            }
                            if (ext_clone->colorspace == AVCOL_SPC_UNSPECIFIED)
                            {
                                if (ext_vs->codecpar->color_space != AVCOL_SPC_UNSPECIFIED)
                                    ext_clone->colorspace = ext_vs->codecpar->color_space;
                                else if (ext_clone->color_primaries == AVCOL_PRI_BT2020)
                                    ext_clone->colorspace = AVCOL_SPC_BT2020_NCL;
                            }
                            if (ext_clone->color_range == AVCOL_RANGE_UNSPECIFIED)
                            {
                                ext_clone->color_range = (ext_vs->codecpar->color_range != AVCOL_RANGE_UNSPECIFIED)
                                    ? ext_vs->codecpar->color_range
                                    : AVCOL_RANGE_MPEG;
                            }
                            ext_work->color_range = encoder_context->color_range;
                            ext_work->color_primaries = encoder_context->color_primaries;
                            ext_work->color_trc = encoder_context->color_trc;
                            ext_work->colorspace = encoder_context->colorspace;
                            ext_scaled_ok = sws_scale_frame(ext_to_work_sws, ext_work.get(), ext_clone.get()) >= 0;
                        }
                    }
                    else if (ext_is_sdr_to_hdr10)
                    {
                        if (ext_rgb_tmp && av_frame_make_writable(ext_rgb_tmp.get()) >= 0 &&
                            sws_scale(ext_to_work_sws, src_ext->data, src_ext->linesize, 0, src_ext->height,
                                ext_rgb_tmp->data, ext_rgb_tmp->linesize) == raw_h)
                        {
                            ext_scaled_ok = convert_sdr_rgb24_to_hdr10_yuv420p10(
                                ext_rgb_tmp->data[0], raw_w, raw_h, ext_rgb_tmp->linesize[0],
                                ext_work.get(), 0, 0,
                                encoder_context->color_primaries, encoder_context->color_trc,
                                encoder_context->colorspace, encoder_context->color_range);
                        }
                    }
                    else
                    {
                        ext_scaled_ok = sws_scale(ext_to_work_sws, src_ext->data, src_ext->linesize, 0, src_ext->height,
                            ext_work->data, ext_work->linesize) == raw_h;
                    }
                    if (!ext_scaled_ok)
                        return LPB_VIDEO_SIDECAR_ENCODE_FAILURE;

                    const AVFrame* oriented_ref = ext_work.get();
                    const int orient_w = ext_swap_wh ? raw_h : raw_w;
                    const int orient_h = ext_swap_wh ? raw_w : raw_h;
                    if (ext_need_xform)
                    {
                        if (!ext_oriented || ext_oriented->width != orient_w || ext_oriented->height != orient_h)
                        {
                            ext_oriented.reset(av_frame_alloc());
                            if (!ext_oriented) return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
                            ext_oriented->format = working_fmt;
                            ext_oriented->width = orient_w;
                            ext_oriented->height = orient_h;
                            if (av_frame_get_buffer(ext_oriented.get(), 32) < 0)
                                return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
                        }
                        if (av_frame_make_writable(ext_oriented.get()) < 0 ||
                            !rotate_frame(ext_work.get(), ext_oriented.get(), ext_eff_rot_cw, working_depth, ext_eff_refl))
                        {
                            return LPB_VIDEO_SIDECAR_ENCODE_FAILURE;
                        }
                        oriented_ref = ext_oriented.get();
                    }

                    if (av_frame_make_writable(ext_canvas.get()) < 0)
                        return LPB_VIDEO_SIDECAR_ENCODE_FAILURE;

                    const size_t px_bytes = (working_fmt == AV_PIX_FMT_YUV420P10LE) ? 2U : 1U;
                    if (fit_mode == 1U)
                    {
                        // CoverCrop: center-crop oriented_ref on even 4:2:0 boundaries and scale to fill out_w x out_h cleanly.
                        const double scale = std::max(
                            static_cast<double>(out_w) / static_cast<double>(orient_w),
                            static_cast<double>(out_h) / static_cast<double>(orient_h));
                        const int crop_w = std::clamp(
                            static_cast<int>(std::lround(static_cast<double>(out_w) / scale)) & ~1,
                            2, orient_w & ~1);
                        const int crop_h = std::clamp(
                            static_cast<int>(std::lround(static_cast<double>(out_h) / scale)) & ~1,
                            2, orient_h & ~1);
                        const int crop_x = ((orient_w - crop_w) / 2) & ~1;
                        const int crop_y = ((orient_h - crop_h) / 2) & ~1;

                        if (!ext_fit_sws || ext_fit_src_w != crop_w || ext_fit_src_h != crop_h ||
                            ext_fit_w != out_w || ext_fit_h != out_h)
                        {
                            if (ext_fit_sws) sws_freeContext(ext_fit_sws);
                            ext_fit_sws = sws_getContext(
                                crop_w, crop_h, working_fmt,
                                out_w, out_h, working_fmt,
                                SWS_BICUBIC, nullptr, nullptr, nullptr);
                            if (ext_fit_sws)
                                apply_sws_colorspace(ext_fit_sws, encoder_context->colorspace, encoder_context->color_range);
                            ext_fit_src_w = crop_w;
                            ext_fit_src_h = crop_h;
                            ext_fit_w = out_w;
                            ext_fit_h = out_h;
                        }
                        if (!ext_fit_sws) return LPB_VIDEO_SIDECAR_ENCODE_FAILURE;

                        const uint8_t* crop_data[4] = {
                            oriented_ref->data[0] + static_cast<size_t>(crop_y) * static_cast<size_t>(oriented_ref->linesize[0]) + static_cast<size_t>(crop_x) * px_bytes,
                            oriented_ref->data[1] + static_cast<size_t>(crop_y / 2) * static_cast<size_t>(oriented_ref->linesize[1]) + static_cast<size_t>(crop_x / 2) * px_bytes,
                            oriented_ref->data[2] + static_cast<size_t>(crop_y / 2) * static_cast<size_t>(oriented_ref->linesize[2]) + static_cast<size_t>(crop_x / 2) * px_bytes,
                            nullptr
                        };
                        if (sws_scale(ext_fit_sws, crop_data, oriented_ref->linesize, 0, crop_h,
                                ext_canvas->data, ext_canvas->linesize) != out_h)
                        {
                            return LPB_VIDEO_SIDECAR_ENCODE_FAILURE;
                        }
                    }
                    else
                    {
                        // ContainLetterbox: 计算在 out_w × out_h 内的等比居中偶数矩形 (fit_x, fit_y, fit_w, fit_h)
                        const double scale = std::min(
                            static_cast<double>(out_w) / static_cast<double>(orient_w),
                            static_cast<double>(out_h) / static_cast<double>(orient_h));
                        int fit_w = std::clamp(static_cast<int>(std::lround(static_cast<double>(orient_w) * scale)) & ~1, 2, out_w & ~1);
                        int fit_h = std::clamp(static_cast<int>(std::lround(static_cast<double>(orient_h) * scale)) & ~1, 2, out_h & ~1);
                        const int fit_x = ((out_w - fit_w) / 2) & ~1;
                        const int fit_y = ((out_h - fit_h) / 2) & ~1;

                        if (!ext_fit_sws || ext_fit_src_w != orient_w || ext_fit_src_h != orient_h ||
                            ext_fit_w != fit_w || ext_fit_h != fit_h)
                        {
                            if (ext_fit_sws) sws_freeContext(ext_fit_sws);
                            ext_fit_sws = sws_getContext(
                                orient_w, orient_h, working_fmt,
                                fit_w, fit_h, working_fmt,
                                SWS_BICUBIC, nullptr, nullptr, nullptr);
                            if (ext_fit_sws)
                                apply_sws_colorspace(ext_fit_sws, encoder_context->colorspace, encoder_context->color_range);
                            ext_fit_src_w = orient_w;
                            ext_fit_src_h = orient_h;
                            ext_fit_w = fit_w;
                            ext_fit_h = fit_h;
                            ext_scaled.reset(av_frame_alloc());
                            if (!ext_scaled) return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
                            ext_scaled->format = working_fmt;
                            ext_scaled->width = fit_w;
                            ext_scaled->height = fit_h;
                            if (av_frame_get_buffer(ext_scaled.get(), 32) < 0)
                                return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
                        }
                        if (!ext_fit_sws || av_frame_make_writable(ext_scaled.get()) < 0)
                            return LPB_VIDEO_SIDECAR_ENCODE_FAILURE;
                        if (sws_scale(ext_fit_sws, oriented_ref->data, oriented_ref->linesize, 0, orient_h,
                                ext_scaled->data, ext_scaled->linesize) != fit_h)
                        {
                            return LPB_VIDEO_SIDECAR_ENCODE_FAILURE;
                        }

                        clear_planar_yuv_black(ext_canvas.get(), working_fmt, encoder_context->color_range);
                        for (int row = 0; row < fit_h; ++row)
                        {
                            std::memcpy(
                                ext_canvas->data[0] + static_cast<size_t>(fit_y + row) * static_cast<size_t>(ext_canvas->linesize[0]) + static_cast<size_t>(fit_x) * px_bytes,
                                ext_scaled->data[0] + static_cast<size_t>(row) * static_cast<size_t>(ext_scaled->linesize[0]),
                                static_cast<size_t>(fit_w) * px_bytes);
                        }
                        const int c_fit_h = fit_h / 2;
                        const int c_fit_w = fit_w / 2;
                        const int c_ox = fit_x / 2;
                        const int c_oy = fit_y / 2;
                        for (int p = 1; p <= 2; ++p)
                        {
                            for (int row = 0; row < c_fit_h; ++row)
                            {
                                std::memcpy(
                                    ext_canvas->data[p] + static_cast<size_t>(c_oy + row) * static_cast<size_t>(ext_canvas->linesize[p]) + static_cast<size_t>(c_ox) * px_bytes,
                                    ext_scaled->data[p] + static_cast<size_t>(row) * static_cast<size_t>(ext_scaled->linesize[p]),
                                    static_cast<size_t>(c_fit_w) * px_bytes);
                            }
                        }
                    }

                    return emit_packed_frame(ext_canvas.get(), out_pts_us, dur_out_us);
                };

                auto flush_pending_ext_frame = [&](int64_t next_pts_us, bool is_seg_tail) -> int32_t {
                    if (!pending_ext_frame)
                        return LPB_VIDEO_SIDECAR_OK;

                    const int64_t clamped_in_pts = std::max<int64_t>(ext_seg_start_us, pending_ext_pts_us);
                    const int64_t frame_out_pts_us = ext_seg_out_start_us + (clamped_in_pts - ext_seg_start_us);

                    int64_t frame_end_us = pending_ext_pts_us + pending_ext_raw_dur_us;
                    if (!is_seg_tail && next_pts_us > pending_ext_pts_us)
                        frame_end_us = next_pts_us;
                    else if (is_seg_tail)
                        frame_end_us = ext_seg_end_us;

                    const int64_t clipped_end_us = std::min(frame_end_us, ext_seg_end_us);
                    const int64_t clipped_dur = std::max<int64_t>(1, clipped_end_us - clamped_in_pts);
                    const int32_t st = render_and_emit_ext_frame(pending_ext_frame.get(), frame_out_pts_us, clipped_dur);
                    pending_ext_frame.reset();
                    if (st != LPB_VIDEO_SIDECAR_OK) return st;
                    ext_emitted_dur_us = std::max(ext_emitted_dur_us, (clamped_in_pts - ext_seg_start_us) + clipped_dur);
                    return LPB_VIDEO_SIDECAR_OK;
                };

                auto emit_ext_frame = [&]() -> int32_t {
                    const int64_t raw_pts = ext_frame->best_effort_timestamp != AV_NOPTS_VALUE
                        ? ext_frame->best_effort_timestamp
                        : ext_frame->pts;
                    int64_t pts_us = 0;
                    if (raw_pts != AV_NOPTS_VALUE)
                    {
                        if (!ext_has_base_pts) { ext_has_base_pts = true; ext_base_pts = raw_pts; }
                        pts_us = std::max<int64_t>(0, av_rescale_q(raw_pts - ext_base_pts, ext_vs->time_base, us_tb));
                    }
                    else
                    {
                        pts_us = ext_decoded_cnt * ext_fallback_step_us;
                    }
                    const int64_t dur_us = ext_frame->duration > 0
                        ? av_rescale_q(ext_frame->duration, ext_vs->time_base, us_tb)
                        : ext_fallback_step_us;
                    ++ext_decoded_cnt;

                    if (pts_us >= ext_seg_end_us)
                    {
                        const int32_t st = flush_pending_ext_frame(ext_seg_end_us, true);
                        ext_done = true;
                        av_frame_unref(ext_frame.get());
                        return st;
                    }

                    if (!pending_ext_frame)
                    {
                        pending_ext_frame.reset(av_frame_clone(ext_frame.get()));
                        pending_ext_pts_us = pts_us;
                        pending_ext_raw_dur_us = dur_us;
                        av_frame_unref(ext_frame.get());
                        return pending_ext_frame ? LPB_VIDEO_SIDECAR_OK : LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
                    }

                    if (pending_ext_pts_us < ext_seg_start_us && pts_us <= ext_seg_start_us)
                    {
                        pending_ext_frame.reset(av_frame_clone(ext_frame.get()));
                        pending_ext_pts_us = pts_us;
                        pending_ext_raw_dur_us = dur_us;
                        av_frame_unref(ext_frame.get());
                        return pending_ext_frame ? LPB_VIDEO_SIDECAR_OK : LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
                    }

                    const int32_t st = flush_pending_ext_frame(pts_us, false);
                    if (st != LPB_VIDEO_SIDECAR_OK)
                    {
                        av_frame_unref(ext_frame.get());
                        return st;
                    }

                    pending_ext_frame.reset(av_frame_clone(ext_frame.get()));
                    pending_ext_pts_us = pts_us;
                    pending_ext_raw_dur_us = dur_us;
                    av_frame_unref(ext_frame.get());
                    return pending_ext_frame ? LPB_VIDEO_SIDECAR_OK : LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
                };

                while (!ext_done && ext_err == LPB_VIDEO_SIDECAR_OK && av_read_frame(ext_fmt_raw, ext_pkt.get()) >= 0)
                {
                    if (ext_pkt->stream_index == ext_v_idx)
                    {
                        if (avcodec_send_packet(ext_dec.get(), ext_pkt.get()) >= 0)
                        {
                            while (!ext_done && avcodec_receive_frame(ext_dec.get(), ext_frame.get()) >= 0)
                            {
                                ext_err = emit_ext_frame();
                                if (ext_err != LPB_VIDEO_SIDECAR_OK) break;
                            }
                        }
                    }
                    av_packet_unref(ext_pkt.get());
                }
                if (!ext_done && ext_err == LPB_VIDEO_SIDECAR_OK)
                {
                    avcodec_send_packet(ext_dec.get(), nullptr);
                    while (!ext_done && avcodec_receive_frame(ext_dec.get(), ext_frame.get()) >= 0)
                    {
                        ext_err = emit_ext_frame();
                        if (ext_err != LPB_VIDEO_SIDECAR_OK) break;
                    }
                }
                if (ext_err == LPB_VIDEO_SIDECAR_OK && pending_ext_frame)
                {
                    ext_err = flush_pending_ext_frame(ext_seg_end_us, true);
                }

                if (ext_to_work_sws) sws_freeContext(ext_to_work_sws);
                if (ext_fit_sws) sws_freeContext(ext_fit_sws);
                close_ext();
                if (ext_err != LPB_VIDEO_SIDECAR_OK) return ext_err;

                if (ext_emitted_dur_us > 0)
                {
                    out_cursor_us = std::max(out_cursor_us, ext_seg_out_start_us + item.duration_us);
                    out_duration_us = std::max(out_duration_us, out_cursor_us);
                }
                if (!has_explicit_edl_audio && item.duration_us > 0)
                    push_silence_audio_span(item.duration_us);
                continue;
            }

            if (item.kind == LPB_VIDEO_FRAME_OP_TIMELINE_FREEZE_CLIP)
            {
                auto rep_freeze_it = replace_map.find(item.frame_index);
                if (rep_freeze_it != replace_map.end() && rep_freeze_it->second != nullptr)
                {
                    const int steps = static_cast<int>(std::clamp<int64_t>((item.duration_us + 99999LL) / 100000LL, 1, 300));
                    const int64_t base_slice = item.duration_us / steps;
                    int64_t rem = item.duration_us % steps;
                    const AVFrame* packed_ref = nullptr;
                    for (int s = 0; s < steps; ++s)
                    {
                        const int64_t slice_us = base_slice + (rem > 0 ? 1 : 0);
                        if (rem > 0) --rem;
                        int32_t st = (s == 0 || packed_ref == nullptr)
                            ? emit_rgb_replaced(*rep_freeze_it->second, out_cursor_us, slice_us, &packed_ref)
                            : emit_packed_frame(packed_ref, out_cursor_us, slice_us);
                        if (st != LPB_VIDEO_SIDECAR_OK) return st;
                    }
                    if (!has_explicit_edl_audio)
                        push_silence_audio_span(item.duration_us);
                    continue;
                }

                if (next_hold_index < 0 || item.frame_index < next_hold_index)
                {
                    op = av_seek_frame(input.get(), video_index, has_base_video_pts ? base_video_pts : 0, AVSEEK_FLAG_BACKWARD);
                    if (op < 0) op = av_seek_frame(input.get(), -1, 0, AVSEEK_FLAG_BACKWARD);
                    if (op < 0)
                    {
                        result_info->library_error = op;
                        return LPB_VIDEO_SIDECAR_DECODE_FAILURE;
                    }
                    avcodec_flush_buffers(decoder_context.get());
                    next_hold_index = 0;
                }
                while (next_hold_index <= item.frame_index)
                {
                    if (check_cancel_edit()) return LPB_VIDEO_SIDECAR_CANCELLED;
                    op = avcodec_receive_frame(decoder_context.get(), decoded.get());
                    if (op >= 0)
                    {
                        if (next_hold_index++ == item.frame_index) break;
                        av_frame_unref(decoded.get());
                        continue;
                    }
                    if (op == AVERROR(EAGAIN))
                    {
                        op = av_read_frame(input.get(), pkt.get());
                        if (op >= 0)
                        {
                            if (pkt->stream_index == video_index)
                                op = avcodec_send_packet(decoder_context.get(), pkt.get());
                            av_packet_unref(pkt.get());
                        }
                        else if (op == AVERROR_EOF)
                            op = avcodec_send_packet(decoder_context.get(), nullptr);
                    }
                    if (op < 0)
                    {
                        result_info->library_error = op;
                        return LPB_VIDEO_SIDECAR_DECODE_FAILURE;
                    }
                }

                {
                    const int steps = static_cast<int>(std::clamp<int64_t>((item.duration_us + 99999LL) / 100000LL, 1, 300));
                    const int64_t base_slice = item.duration_us / steps;
                    int64_t rem = item.duration_us % steps;
                    const AVFrame* packed_ref = nullptr;
                    for (int s = 0; s < steps; ++s)
                    {
                        const int64_t slice_us = base_slice + (rem > 0 ? 1 : 0);
                        if (rem > 0) --rem;
                        int32_t st = (s == 0 || packed_ref == nullptr)
                            ? encode_single_avframe(decoded.get(), out_cursor_us, slice_us, &packed_ref)
                            : emit_packed_frame(packed_ref, out_cursor_us, slice_us);
                        if (st != LPB_VIDEO_SIDECAR_OK) return st;
                    }
                    av_frame_unref(decoded.get());
                    if (!has_explicit_edl_audio)
                        push_silence_audio_span(item.duration_us);
                }
                continue;
            }

            if (item.kind == LPB_VIDEO_FRAME_OP_TIMELINE_VIDEO_SEGMENT)
            {
                next_hold_index = -1;
                const int64_t seg_start_us = item.start_us;
                const int64_t seg_end_us = item.start_us + item.duration_us;
                const int64_t seg_out_start_us = out_cursor_us;
                if (!has_base_video_pts && seg_start_us > 0)
                {
                    base_video_pts = (input_video->start_time != AV_NOPTS_VALUE) ? input_video->start_time : 0;
                    has_base_video_pts = true;
                }
                const int64_t seek_ts = (has_base_video_pts ? base_video_pts : 0) +
                                        av_rescale_q(seg_start_us, us_tb, input_video->time_base);
                if (av_seek_frame(input.get(), video_index, seek_ts, AVSEEK_FLAG_BACKWARD) < 0)
                    av_seek_frame(input.get(), -1, 0, AVSEEK_FLAG_BACKWARD);
                avcodec_flush_buffers(decoder_context.get());

                bool seg_done = false;
                uint64_t seg_decoded_idx = 0U;
                int64_t seg_emitted_dur_us = 0;

                // 1 帧前瞻缓冲：用相邻两帧真实 PTS 差值保真还原手机实况的 VFR 帧跨度，避免代理/成品比时间轴短若干帧
                Frame pending_edl_frame(nullptr, free_frame);
                int64_t pending_pts_us = 0;
                int64_t pending_raw_dur_us = fallback_step_us;

                auto flush_pending_edl_frame = [&](int64_t next_pts_us, bool is_seg_tail) -> int32_t {
                    if (!pending_edl_frame)
                        return LPB_VIDEO_SIDECAR_OK;

                    const int64_t clamped_in_pts = std::max<int64_t>(seg_start_us, pending_pts_us);
                    const int64_t frame_out_pts_us = seg_out_start_us + (clamped_in_pts - seg_start_us);

                    int64_t true_dur_us = pending_raw_dur_us;
                    if (!is_seg_tail && next_pts_us > pending_pts_us)
                    {
                        true_dur_us = next_pts_us - pending_pts_us;
                    }
                    else if (is_seg_tail)
                    {
                        const int64_t rem_to_end = seg_end_us - clamped_in_pts;
                        if (rem_to_end > 0)
                            true_dur_us = rem_to_end;
                    }

                    const int64_t max_rem_us = std::max<int64_t>(1, seg_end_us - clamped_in_pts);
                    const int64_t clipped_dur = std::max<int64_t>(1, std::min(true_dur_us, max_rem_us));
                    const lpb_video_sidecar_frame_op_v1* rep_op = find_replace_op_for_pts_us(pending_pts_us);
                    const int32_t st = rep_op != nullptr
                        ? emit_rgb_replaced(*rep_op, frame_out_pts_us, clipped_dur, nullptr)
                        : encode_single_avframe(pending_edl_frame.get(), frame_out_pts_us, clipped_dur);
                    pending_edl_frame.reset();
                    if (st != LPB_VIDEO_SIDECAR_OK)
                        return st;
                    seg_emitted_dur_us = std::max(seg_emitted_dur_us, (clamped_in_pts - seg_start_us) + clipped_dur);
                    return LPB_VIDEO_SIDECAR_OK;
                };

                auto handle_edl_frame = [&]() -> int32_t {
                    const int64_t raw_pts = decoded->best_effort_timestamp != AV_NOPTS_VALUE
                        ? decoded->best_effort_timestamp
                        : decoded->pts;
                    int64_t pts_us = 0;
                    if (raw_pts != AV_NOPTS_VALUE)
                    {
                        if (!has_base_video_pts) { has_base_video_pts = true; base_video_pts = raw_pts; }
                        pts_us = std::max<int64_t>(0, av_rescale_q(raw_pts - base_video_pts, input_video->time_base, us_tb));
                    }
                    else
                    {
                        pts_us = static_cast<int64_t>(seg_decoded_idx) * fallback_step_us;
                    }
                    const int64_t dur_us = decoded->duration > 0
                        ? av_rescale_q(decoded->duration, input_video->time_base, us_tb)
                        : fallback_step_us;
                    ++seg_decoded_idx;

                    if (pts_us >= seg_end_us)
                    {
                        const int32_t st = flush_pending_edl_frame(seg_end_us, true);
                        seg_done = true;
                        av_frame_unref(decoded.get());
                        return st;
                    }

                    if (!pending_edl_frame)
                    {
                        if (pts_us + dur_us <= seg_start_us)
                        {
                            // 若此帧与下一帧之间存在大 VFR 跨度（覆盖 seg_start_us），保留作候选；否则在收到下一帧时被更靠近 seg_start_us 的帧自然替换
                            pending_edl_frame.reset(av_frame_clone(decoded.get()));
                            pending_pts_us = pts_us;
                            pending_raw_dur_us = dur_us;
                            av_frame_unref(decoded.get());
                            return pending_edl_frame ? LPB_VIDEO_SIDECAR_OK : LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
                        }
                        pending_edl_frame.reset(av_frame_clone(decoded.get()));
                        pending_pts_us = pts_us;
                        pending_raw_dur_us = dur_us;
                        av_frame_unref(decoded.get());
                        return pending_edl_frame ? LPB_VIDEO_SIDECAR_OK : LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
                    }

                    // 如果前一帧完全早于 seg_start_us 且新帧也 <= seg_start_us，直接丢弃旧候选（避免把片段前多余帧编码进去）
                    if (pending_pts_us < seg_start_us && pts_us <= seg_start_us)
                    {
                        pending_edl_frame.reset(av_frame_clone(decoded.get()));
                        pending_pts_us = pts_us;
                        pending_raw_dur_us = dur_us;
                        av_frame_unref(decoded.get());
                        return pending_edl_frame ? LPB_VIDEO_SIDECAR_OK : LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
                    }

                    // 前一帧落入或跨过 seg_start_us：此时新帧 pts_us 给出它的精确真实结束时刻
                    const int32_t st = flush_pending_edl_frame(pts_us, false);
                    if (st != LPB_VIDEO_SIDECAR_OK)
                    {
                        av_frame_unref(decoded.get());
                        return st;
                    }

                    pending_edl_frame.reset(av_frame_clone(decoded.get()));
                    pending_pts_us = pts_us;
                    pending_raw_dur_us = dur_us;
                    av_frame_unref(decoded.get());
                    return pending_edl_frame ? LPB_VIDEO_SIDECAR_OK : LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
                };

                while (!seg_done && av_read_frame(input.get(), pkt.get()) >= 0)
                {
                    if (check_cancel_edit())
                    {
                        av_packet_unref(pkt.get());
                        return LPB_VIDEO_SIDECAR_CANCELLED;
                    }
                    if (pkt->stream_index == video_index)
                    {
                        op = avcodec_send_packet(decoder_context.get(), pkt.get());
                        av_packet_unref(pkt.get());
                        if (op < 0) { result_info->library_error = op; return LPB_VIDEO_SIDECAR_DECODE_FAILURE; }
                        while (!seg_done && (op = avcodec_receive_frame(decoder_context.get(), decoded.get())) >= 0)
                        {
                            const int32_t st = handle_edl_frame();
                            if (st != LPB_VIDEO_SIDECAR_OK) return st;
                        }
                        if (op != AVERROR(EAGAIN) && op != AVERROR_EOF && op < 0)
                        {
                            result_info->library_error = op;
                            return LPB_VIDEO_SIDECAR_DECODE_FAILURE;
                        }
                    }
                    else
                    {
                        av_packet_unref(pkt.get());
                    }
                }
                if (!seg_done)
                {
                    avcodec_send_packet(decoder_context.get(), nullptr);
                    while (!seg_done && avcodec_receive_frame(decoder_context.get(), decoded.get()) >= 0)
                    {
                        const int32_t st = handle_edl_frame();
                        if (st != LPB_VIDEO_SIDECAR_OK) return st;
                    }
                }
                if (pending_edl_frame)
                {
                    const int32_t st = flush_pending_edl_frame(seg_end_us, true);
                    if (st != LPB_VIDEO_SIDECAR_OK) return st;
                }

                // 将段尾光标精准对齐到 seg_out_start_us + item.duration_us，保证代理总时长与时间轴有效时长微秒级一致
                if (seg_emitted_dur_us > 0)
                {
                    out_cursor_us = std::max(out_cursor_us, seg_out_start_us + item.duration_us);
                    out_duration_us = std::max(out_duration_us, out_cursor_us);
                }

                if (!has_explicit_edl_audio && item.duration_us > 0)
                {
                    push_kept_audio_span(seg_start_us, item.duration_us);
                }
            }
        }

        if (has_explicit_edl_audio)
        {
            audio_spans = std::move(edl_audio_spans);
        }
        stopped_video_at_end = true;
    }
    else
    {
    while ((op = av_read_frame(input.get(), pkt.get())) >= 0)
    {
        if (check_cancel_edit())
        {
            av_packet_unref(pkt.get());
            return LPB_VIDEO_SIDECAR_CANCELLED;
        }
        if (pkt->stream_index == video_index)
        {
            if (!stopped_video_at_end)
            {
                op = avcodec_send_packet(decoder_context.get(), pkt.get());
                av_packet_unref(pkt.get());
                if (op < 0)
                {
                    result_info->library_error = op;
                    return LPB_VIDEO_SIDECAR_DECODE_FAILURE;
                }
                while ((op = avcodec_receive_frame(decoder_context.get(), decoded.get())) >= 0)
                {
                    const int32_t st = handle_decoded_video();
                    if (st != LPB_VIDEO_SIDECAR_OK) return st;
                }
                if (op != AVERROR(EAGAIN) && op != AVERROR_EOF)
                {
                    result_info->library_error = op;
                    return LPB_VIDEO_SIDECAR_DECODE_FAILURE;
                }
            }
            else
            {
                av_packet_unref(pkt.get());
            }
            continue;
        }

        if (primary_audio_index >= 0 && pkt->stream_index == primary_audio_index && output_audio != nullptr)
        {
            if (audio_stream_copy)
            {
                AVStream* input_audio = input->streams[primary_audio_index];
                if (input_video->start_time != AV_NOPTS_VALUE && input_video->start_time > 0)
                {
                    const int64_t audio_origin = av_rescale_q(input_video->start_time, input_video->time_base, input_audio->time_base);
                    const int64_t pkt_ref_ts = pkt->pts != AV_NOPTS_VALUE ? pkt->pts : pkt->dts;
                    const int64_t pkt_end_ts = pkt_ref_ts != AV_NOPTS_VALUE ? pkt_ref_ts + std::max<int64_t>(0, pkt->duration) : AV_NOPTS_VALUE;
                    if (pkt_end_ts != AV_NOPTS_VALUE && pkt_end_ts <= audio_origin)
                    {
                        av_packet_unref(pkt.get());
                        continue;
                    }
                    if (pkt->pts != AV_NOPTS_VALUE) pkt->pts -= audio_origin;
                    if (pkt->dts != AV_NOPTS_VALUE) pkt->dts -= audio_origin;
                    if (pkt->pts != AV_NOPTS_VALUE && pkt->dts != AV_NOPTS_VALUE && pkt->dts > pkt->pts)
                        pkt->dts = pkt->pts;
                }
                av_packet_rescale_ts(pkt.get(), input_audio->time_base, output_audio->time_base);
                pkt->stream_index = output_audio->index;
                pkt->pos = -1;
                op = av_interleaved_write_frame(output.get(), pkt.get());
                av_packet_unref(pkt.get());
                if (op < 0)
                {
                    result_info->library_error = op;
                    return LPB_VIDEO_SIDECAR_MUX_FAILURE;
                }
            }
            else if (audio_span_transcode)
            {
                op = audio_assembler.push_packet(pkt.get());
                av_packet_unref(pkt.get());
                if (op < 0)
                {
                    result_info->library_error = op;
                    return LPB_VIDEO_SIDECAR_ENCODE_FAILURE;
                }
            }
            else if (audio_edit_transcode)
            {
                op = audio_pipeline.push(pkt.get());
                av_packet_unref(pkt.get());
                if (op < 0)
                {
                    result_info->library_error = op;
                    return LPB_VIDEO_SIDECAR_ENCODE_FAILURE;
                }
            }
            else
            {
                av_packet_unref(pkt.get());
            }
            continue;
        }

        av_packet_unref(pkt.get());
    }

    if (op != AVERROR_EOF)
    {
        result_info->library_error = op;
        return LPB_VIDEO_SIDECAR_DECODE_FAILURE;
    }
    } // end else (!has_edl_timeline)

    if (!stopped_video_at_end)
    {
        op = avcodec_send_packet(decoder_context.get(), nullptr);
        if (op >= 0 || op == AVERROR_EOF)
        {
            while ((op = avcodec_receive_frame(decoder_context.get(), decoded.get())) >= 0)
            {
                const int32_t st = handle_decoded_video();
                if (st != LPB_VIDEO_SIDECAR_OK) return st;
            }
        }
    }

    if (emitted_video_frames == 0U && !emitted_head_inserts && has_frame_edits)
    {
        emitted_head_inserts = true;
        const int32_t st = emit_inserts_for_index(-1);
        if (st != LPB_VIDEO_SIDECAR_OK) return st;
    }
    if (emitted_video_frames == 0U && fallback_frame)
    {
        const int32_t st = encode_single_avframe(fallback_frame.get(), out_cursor_us, fallback_dur_us);
        if (st != LPB_VIDEO_SIDECAR_OK) return st;
        push_silence_audio_span(fallback_dur_us);
    }
    if (emitted_video_frames == 0U)
        return LPB_VIDEO_SIDECAR_DECODE_FAILURE;

    op = avcodec_send_frame(encoder_context.get(), nullptr);
    if (op < 0 && op != AVERROR_EOF)
    {
        result_info->library_error = op;
        return LPB_VIDEO_SIDECAR_ENCODE_FAILURE;
    }
    op = write_encoded_packets(encoder_context.get(), output.get(), output_video, encoded_video_packets, empty_sei);
    if (op < 0)
    {
        result_info->library_error = op;
        return LPB_VIDEO_SIDECAR_ENCODE_FAILURE;
    }

    if (audio_span_transcode)
    {
        int32_t failure_status = LPB_VIDEO_SIDECAR_ENCODE_FAILURE;
        op = audio_assembler.finish_spans(audio_spans, request->volume_percent, failure_status);
        if (op < 0)
        {
            result_info->library_error = op;
            return failure_status;
        }
    }
    else if (audio_edit_transcode)
    {
        op = audio_pipeline.finish();
        if (op < 0)
        {
            result_info->library_error = op;
            return LPB_VIDEO_SIDECAR_ENCODE_FAILURE;
        }
    }

    if ((op = av_write_trailer(output.get())) < 0)
    {
        result_info->library_error = op;
        return LPB_VIDEO_SIDECAR_MUX_FAILURE;
    }
    avio_flush(output_io.get());
    if (output_io->error < 0)
    {
        result_info->library_error = output_io->error;
        return LPB_VIDEO_SIDECAR_IO_FAILURE;
    }

    const bool hw_fallback = (request->prefer_hardware != 0U) &&
        (selected_kind == EncoderBackendKind::Software);
    result_info->output_width = static_cast<uint32_t>(out_w);
    result_info->output_height = static_cast<uint32_t>(out_h);
    result_info->has_audio = (output_audio != nullptr) ? 1U : 0U;
    result_info->used_hardware = (selected_kind != EncoderBackendKind::Software) ? 1U : 0U;
    result_info->reserved = hw_fallback ? static_cast<uint32_t>(LPB_VIDEO_SIDECAR_RESULT_FLAG_HW_FALLBACK) : 0U;
    if (hw_fallback)
    {
        result_info->library_error = hw_fallback_err != 0 ? hw_fallback_err : last_open_err;
    }
    result_info->video_frames = emitted_video_frames;
    result_info->duration_us = static_cast<uint64_t>(std::max<int64_t>(0, out_duration_us));
    copy_fixed_string(result_info->encoder_name, selected_encoder_name);
    return LPB_VIDEO_SIDECAR_OK;
}

int32_t encode_images_impl(
    const lpb_video_sidecar_edit_request_v1* request,
    const lpb_video_sidecar_frame_op_v1* frames,
    uint32_t frame_count,
    const lpb_video_sidecar_io_v1* io,
    lpb_video_sidecar_edit_result_v1* result_info)
{
    const auto* adapter = get_encoder_adapter<lpb_video_sidecar_edit_request_v2>(request);
    if (request == nullptr || request->struct_size < sizeof(lpb_video_sidecar_edit_request_v1) ||
        io == nullptr || io->struct_size < sizeof(lpb_video_sidecar_io_v1) ||
        io->output_write == nullptr || io->output_seek == nullptr || io->output_size == nullptr ||
        io->is_cancelled == nullptr || frames == nullptr || frame_count == 0U)
    {
        return LPB_VIDEO_SIDECAR_INVALID_ARGUMENT;
    }
    if ((request->target_container != LPB_VIDEO_SIDECAR_CONTAINER_MOV &&
         request->target_container != LPB_VIDEO_SIDECAR_CONTAINER_MP4) ||
        request->target_codec > LPB_VIDEO_SIDECAR_CODEC_HEVC)
    {
        return LPB_VIDEO_SIDECAR_INVALID_ARGUMENT;
    }

    const int out_w = static_cast<int>(frames[0].rgb_width);
    const int out_h = static_cast<int>(frames[0].rgb_height);
    if (out_w < 16 || out_h < 16 || (out_w & 1) != 0 || (out_h & 1) != 0 || out_w > 4096 || out_h > 4096)
        return LPB_VIDEO_SIDECAR_INVALID_ARGUMENT;

    for (uint32_t i = 0U; i < frame_count; ++i)
    {
        const auto& f = frames[i];
        if (f.struct_size < sizeof(lpb_video_sidecar_frame_op_v1) ||
            f.rgb24_pixels == nullptr ||
            static_cast<int>(f.rgb_width) != out_w ||
            static_cast<int>(f.rgb_height) != out_h ||
            f.rgb_stride < static_cast<uint32_t>(out_w) * 3U ||
            f.duration_us <= 0)
        {
            return LPB_VIDEO_SIDECAR_INVALID_ARGUMENT;
        }
    }

    const auto check_cancel = [&]() noexcept -> bool {
        bool cancelled = false;
        if (!query_cancelled(io, cancelled))
        {
            result_info->library_error = AVERROR(EIO);
            return true;
        }
        if (cancelled)
        {
            result_info->library_error = AVERROR_EXIT;
            return true;
        }
        return false;
    };

    IoState output_state{io};
    AvioContext output_io = create_output_io(&output_state);
    if (!output_io)
        return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;

    const uint32_t target_codec = (request->target_codec == LPB_VIDEO_SIDECAR_CODEC_HEVC)
        ? LPB_VIDEO_SIDECAR_CODEC_HEVC
        : LPB_VIDEO_SIDECAR_CODEC_H264;
    const char* fmt_name = request->target_container == LPB_VIDEO_SIDECAR_CONTAINER_MOV ? "mov" : "mp4";

    AVFormatContext* output_raw = nullptr;
    int op = avformat_alloc_output_context2(&output_raw, nullptr, fmt_name, nullptr);
    if (op < 0 || !output_raw)
    {
        result_info->library_error = op;
        return LPB_VIDEO_SIDECAR_MUX_FAILURE;
    }
    OutputFormat output(output_raw, free_output);
    output->pb = output_io.get();
    output->flags |= AVFMT_FLAG_CUSTOM_IO;
    output->avoid_negative_ts = AVFMT_AVOID_NEG_TS_DISABLED;

    AVStream* output_video = avformat_new_stream(output.get(), nullptr);
    if (!output_video)
        return LPB_VIDEO_SIDECAR_MUX_FAILURE;

    std::vector<EncoderCandidate> candidates;
    if (request->prefer_hardware != 0U)
    {
        if (target_codec == LPB_VIDEO_SIDECAR_CODEC_HEVC)
        {
            if (adapter == nullptr || adapter->vendor_id == 0x10deU)
                candidates.push_back({"hevc_nvenc", EncoderBackendKind::Nvenc, AV_PIX_FMT_YUV420P});
            candidates.push_back({"hevc_mf", EncoderBackendKind::MediaFoundationHw, AV_PIX_FMT_NV12});
        }
        else
        {
            if (adapter == nullptr || adapter->vendor_id == 0x10deU)
                candidates.push_back({"h264_nvenc", EncoderBackendKind::Nvenc, AV_PIX_FMT_YUV420P});
            candidates.push_back({"h264_mf", EncoderBackendKind::MediaFoundationHw, AV_PIX_FMT_NV12});
        }
    }
    if (adapter == nullptr)
        candidates.push_back({target_codec == LPB_VIDEO_SIDECAR_CODEC_HEVC ? "libx265" : "libx264",
            EncoderBackendKind::Software, AV_PIX_FMT_YUV420P});

    const int crf = (request->crf >= 1 && request->crf <= 51) ? request->crf : 19;
    const auto workers = std::clamp(std::thread::hardware_concurrency(), 1U, 4U);
    constexpr AVRational kTimeBase{1, 90000};
    constexpr AVRational kFrameRate{30, 1};

    CodecContext encoder_context(nullptr, free_codec);
    const char* selected_encoder_name = nullptr;
    EncoderBackendKind selected_kind = EncoderBackendKind::Software;
    int last_open_err = AVERROR_ENCODER_NOT_FOUND;
    int hw_fallback_err = 0;

    for (const auto& candidate : candidates)
    {
        const AVCodec* enc = avcodec_find_encoder_by_name(candidate.name);
        if (!enc || !encoder_supports_pixel_format(enc, candidate.pix_fmt))
        {
            if (candidate.kind != EncoderBackendKind::Software)
                hw_fallback_err = enc ? AVERROR(EINVAL) : (hw_fallback_err != 0 ? hw_fallback_err : AVERROR_ENCODER_NOT_FOUND);
            continue;
        }

        CodecContext ctx(avcodec_alloc_context3(enc), free_codec);
        if (!ctx) return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
        ctx->codec_type = AVMEDIA_TYPE_VIDEO;
        ctx->codec_id = target_codec == LPB_VIDEO_SIDECAR_CODEC_HEVC ? AV_CODEC_ID_HEVC : AV_CODEC_ID_H264;
        ctx->width = out_w;
        ctx->height = out_h;
        ctx->pix_fmt = candidate.pix_fmt;
        ctx->time_base = kTimeBase;
        ctx->framerate = kFrameRate;
        ctx->gop_size = 15;
        ctx->max_b_frames = 0;
        ctx->flags |= AV_CODEC_FLAG_FRAME_DURATION;
        ctx->color_range = AVCOL_RANGE_MPEG;
        ctx->color_primaries = AVCOL_PRI_BT709;
        ctx->color_trc = AVCOL_TRC_BT709;
        ctx->colorspace = AVCOL_SPC_BT709;
        ctx->chroma_sample_location = AVCHROMA_LOC_LEFT;
        if ((output->oformat->flags & AVFMT_GLOBALHEADER) != 0)
            ctx->flags |= AV_CODEC_FLAG_GLOBAL_HEADER;

        AVDictionary* opts = nullptr;
        if (candidate.kind == EncoderBackendKind::Nvenc)
        {
            ctx->bit_rate = 0;
            (void)av_dict_set(&opts, "preset", "p4", 0);
            (void)av_dict_set(&opts, "tune", "hq", 0);
            (void)av_dict_set(&opts, "rc", "vbr", 0);
            (void)av_dict_set_int(&opts, "cq", std::max(1, crf), 0);
            (void)av_dict_set(&opts, "b_adapt", "0", 0);
            (void)av_dict_set(&opts, "aud", "0", 0);
            if (target_codec == LPB_VIDEO_SIDECAR_CODEC_HEVC)
            {
                (void)av_dict_set(&opts, "profile", "main", 0);
                (void)av_dict_set(&opts, "tier", "main", 0);
            }
            else
            {
                (void)av_dict_set(&opts, "profile", "high", 0);
            }
        }
        else if (candidate.kind == EncoderBackendKind::MediaFoundationHw)
        {
            ctx->bit_rate = 0;
            (void)av_dict_set(&opts, "hw_encoding", "1", 0);
            (void)av_dict_set(&opts, "rate_control", "quality", 0);
            (void)av_dict_set_int(&opts, "quality", std::clamp(105 - crf, 30, 95), 0);
        }
        else
        {
            if (target_codec == LPB_VIDEO_SIDECAR_CODEC_HEVC)
                ctx->thread_count = static_cast<int>(workers);
            std::string params = target_codec == LPB_VIDEO_SIDECAR_CODEC_HEVC
                ? "annexb=1:aud=0:pools=" + std::to_string(workers) + ":frame-threads=1:chromaloc=0"
                : "annexb=1:aud=0:chromaloc=0";
            (void)av_dict_set(&opts, "preset", "medium", 0);
            (void)av_dict_set_int(&opts, "crf", crf, 0);
            (void)av_dict_set(&opts,
                target_codec == LPB_VIDEO_SIDECAR_CODEC_HEVC ? "x265-params" : "x264-params",
                params.c_str(), 0);
        }

        op = bind_encoder_device(ctx.get(), candidate.kind, adapter, &opts);
        if (op >= 0)
            op = avcodec_open2(ctx.get(), enc, &opts);
        av_dict_free(&opts);
        if (op < 0)
        {
            last_open_err = op;
            if (candidate.kind != EncoderBackendKind::Software)
            {
                hw_fallback_err = op;
                continue;
            }
            result_info->library_error = op;
            return map_error(op, nullptr);
        }

        encoder_context = std::move(ctx);
        selected_encoder_name = candidate.name;
        selected_kind = candidate.kind;
        break;
    }

    if (!encoder_context || selected_encoder_name == nullptr)
    {
        result_info->library_error = last_open_err;
        return LPB_VIDEO_SIDECAR_ENCODE_FAILURE;
    }

    if ((op = avcodec_parameters_from_context(output_video->codecpar, encoder_context.get())) < 0)
    {
        result_info->library_error = op;
        return LPB_VIDEO_SIDECAR_MUX_FAILURE;
    }
    output_video->time_base = encoder_context->time_base;
    output_video->avg_frame_rate = kFrameRate;
    output_video->codecpar->codec_tag =
        (target_codec == LPB_VIDEO_SIDECAR_CODEC_HEVC)
            ? MKTAG('h', 'v', 'c', '1')
            : 0;

    AVDictionary* mux_opts = nullptr;
    (void)av_dict_set(&mux_opts, "movflags", "write_colr", 0);
    (void)av_dict_set(&mux_opts, "avoid_negative_ts", "disabled", 0);
    op = avformat_write_header(output.get(), &mux_opts);
    av_dict_free(&mux_opts);
    if (op < 0)
    {
        result_info->library_error = op;
        return LPB_VIDEO_SIDECAR_MUX_FAILURE;
    }

    ScaleContext rgb_scaler(sws_getContext(
        out_w, out_h, AV_PIX_FMT_RGB24,
        out_w, out_h, encoder_context->pix_fmt,
        SWS_BICUBIC, nullptr, nullptr, nullptr), free_scale);
    if (!rgb_scaler)
        return LPB_VIDEO_SIDECAR_UNSUPPORTED;
    (void)apply_sws_colorspace(rgb_scaler.get(), AVCOL_SPC_BT709, AVCOL_RANGE_MPEG);

    Frame prepared_frame(av_frame_alloc(), free_frame);
    Frame enc_frame(av_frame_alloc(), free_frame);
    Packet pkt(av_packet_alloc(), free_packet);
    if (!prepared_frame || !enc_frame || !pkt)
        return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;

    prepared_frame->format = encoder_context->pix_fmt;
    prepared_frame->width = out_w;
    prepared_frame->height = out_h;
    if ((op = av_frame_get_buffer(prepared_frame.get(), 32)) < 0)
    {
        result_info->library_error = op;
        return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
    }

    enc_frame->format = encoder_context->pix_fmt;
    enc_frame->width = out_w;
    enc_frame->height = out_h;
    enc_frame->color_range = AVCOL_RANGE_MPEG;
    enc_frame->color_primaries = AVCOL_PRI_BT709;
    enc_frame->color_trc = AVCOL_TRC_BT709;
    enc_frame->colorspace = AVCOL_SPC_BT709;
    enc_frame->chroma_location = AVCHROMA_LOC_LEFT;
    if ((op = av_frame_get_buffer(enc_frame.get(), 32)) < 0)
    {
        result_info->library_error = op;
        return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
    }

    std::vector<int64_t> sent_durations;
    size_t sent_duration_cursor = 0U;
    auto drain_packets = [&]() -> int32_t {
        while (true)
        {
            const int r = avcodec_receive_packet(encoder_context.get(), pkt.get());
            if (r == AVERROR(EAGAIN) || r == AVERROR_EOF)
                return LPB_VIDEO_SIDECAR_OK;
            if (r < 0)
            {
                result_info->library_error = r;
                return LPB_VIDEO_SIDECAR_ENCODE_FAILURE;
            }
            if (sent_duration_cursor < sent_durations.size())
            {
                if (pkt->duration <= 0)
                    pkt->duration = sent_durations[sent_duration_cursor];
                ++sent_duration_cursor;
            }
            pkt->stream_index = output_video->index;
            pkt->pos = -1;
            av_packet_rescale_ts(pkt.get(), encoder_context->time_base, output_video->time_base);
            const int w_res = av_interleaved_write_frame(output.get(), pkt.get());
            av_packet_unref(pkt.get());
            if (w_res < 0)
            {
                result_info->library_error = w_res;
                return LPB_VIDEO_SIDECAR_MUX_FAILURE;
            }
        }
    };

    int64_t cursor_us = 0;
    int64_t last_pts = -1;
    uint64_t emitted_frames = 0U;

    for (uint32_t i = 0U; i < frame_count; ++i)
    {
        if (check_cancel())
        {
            return result_info->library_error == AVERROR(EIO)
                ? LPB_VIDEO_SIDECAR_IO_FAILURE
                : LPB_VIDEO_SIDECAR_CANCELLED;
        }

        const auto& src = frames[i];
        const uint8_t* src_data[1] = {src.rgb24_pixels};
        const int src_linesize[1] = {static_cast<int>(src.rgb_stride)};

        if ((op = av_frame_make_writable(prepared_frame.get())) < 0)
        {
            result_info->library_error = op;
            return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
        }
        sws_scale(rgb_scaler.get(), src_data, src_linesize, 0, out_h, prepared_frame->data, prepared_frame->linesize);

        const int steps = static_cast<int>(std::clamp<int64_t>((src.duration_us + 99999LL) / 100000LL, 1, 300));
        const int64_t base_slice = src.duration_us / steps;
        int64_t rem = src.duration_us % steps;

        for (int s = 0; s < steps; ++s)
        {
            if (check_cancel())
            {
                return result_info->library_error == AVERROR(EIO)
                    ? LPB_VIDEO_SIDECAR_IO_FAILURE
                    : LPB_VIDEO_SIDECAR_CANCELLED;
            }

            if ((op = av_frame_make_writable(enc_frame.get())) < 0 ||
                (op = av_frame_copy(enc_frame.get(), prepared_frame.get())) < 0)
            {
                result_info->library_error = op;
                return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
            }

            const int64_t slice_us = base_slice + (rem > 0 ? 1 : 0);
            if (rem > 0) --rem;

            int64_t pts_ticks = av_rescale_q(cursor_us, AVRational{1, 1000000}, encoder_context->time_base);
            if (pts_ticks <= last_pts)
                pts_ticks = last_pts + 1;
            const int64_t next_pts_ticks = av_rescale_q(cursor_us + slice_us, AVRational{1, 1000000}, encoder_context->time_base);
            const int64_t dur_ticks = std::max<int64_t>(1, next_pts_ticks - pts_ticks);

            enc_frame->pts = pts_ticks;
            enc_frame->duration = dur_ticks;
            last_pts = pts_ticks;
            cursor_us += slice_us;

            sent_durations.push_back(dur_ticks);
            op = avcodec_send_frame(encoder_context.get(), enc_frame.get());
            if (op < 0)
            {
                result_info->library_error = op;
                return LPB_VIDEO_SIDECAR_ENCODE_FAILURE;
            }
            ++emitted_frames;

            const int32_t drain_res = drain_packets();
            if (drain_res != LPB_VIDEO_SIDECAR_OK)
                return drain_res;
        }
    }

    op = avcodec_send_frame(encoder_context.get(), nullptr);
    if (op < 0 && op != AVERROR_EOF)
    {
        result_info->library_error = op;
        return LPB_VIDEO_SIDECAR_ENCODE_FAILURE;
    }
    const int32_t final_drain = drain_packets();
    if (final_drain != LPB_VIDEO_SIDECAR_OK)
        return final_drain;

    if ((op = av_write_trailer(output.get())) < 0)
    {
        result_info->library_error = op;
        return LPB_VIDEO_SIDECAR_MUX_FAILURE;
    }
    if (output->pb)
        avio_flush(output->pb);

    const bool hw_fallback = (request->prefer_hardware != 0U) &&
        (selected_kind == EncoderBackendKind::Software);
    result_info->output_width = static_cast<uint32_t>(out_w);
    result_info->output_height = static_cast<uint32_t>(out_h);
    result_info->has_audio = 0U;
    result_info->used_hardware = (selected_kind != EncoderBackendKind::Software) ? 1U : 0U;
    result_info->reserved = hw_fallback ? static_cast<uint32_t>(LPB_VIDEO_SIDECAR_RESULT_FLAG_HW_FALLBACK) : 0U;
    if (hw_fallback)
        result_info->library_error = hw_fallback_err != 0 ? hw_fallback_err : last_open_err;
    result_info->video_frames = emitted_frames;
    result_info->duration_us = static_cast<uint64_t>(std::max<int64_t>(0, cursor_us));
    copy_fixed_string(result_info->encoder_name, selected_encoder_name);
    return LPB_VIDEO_SIDECAR_OK;
}

} // namespace

extern "C" __declspec(dllexport) int32_t LPB_VIDEO_SIDECAR_CALL lpb_video_sidecar_probe_hardware_v1(
    lpb_video_sidecar_hardware_info_v1* info) noexcept
{
    if (info == nullptr || info->struct_size < sizeof(lpb_video_sidecar_hardware_info_v1))
    {
        return LPB_VIDEO_SIDECAR_INVALID_ARGUMENT;
    }
    const uint32_t capacity = info->struct_size;
    *info = {};
    info->struct_size = capacity;
    probe_hardware_encoders_cached(info->compiled_hw_flags, info->available_hw_flags);
    return LPB_VIDEO_SIDECAR_OK;
}

extern "C" __declspec(dllexport) int32_t LPB_VIDEO_SIDECAR_CALL lpb_video_sidecar_query_abi_v1(
    lpb_video_sidecar_abi_info_v1* info) noexcept
{
    if (info == nullptr || info->struct_size < sizeof(lpb_video_sidecar_abi_info_v1))
    {
        return LPB_VIDEO_SIDECAR_INVALID_ARGUMENT;
    }
    *info = {};
    info->struct_size = sizeof(lpb_video_sidecar_abi_info_v1);
    info->abi_major = LPB_VIDEO_SIDECAR_ABI_MAJOR;
    info->abi_minor = LPB_VIDEO_SIDECAR_ABI_MINOR;
    info->capability_flags = supported_capabilities();
    info->avformat_version = avformat_version();
    info->avcodec_version = avcodec_version();
    info->avutil_version = avutil_version();
    info->swscale_version = swscale_version();
    info->maximum_pixel_depth = (info->capability_flags & LPB_VIDEO_SIDECAR_CAP_HEVC_10BIT) != 0U ? 10U : 8U;
    copy_fixed_string(info->library_version, LPB_VIDEO_SIDECAR_BUILD_VERSION);
    return LPB_VIDEO_SIDECAR_OK;
}

extern "C" __declspec(dllexport) int32_t LPB_VIDEO_SIDECAR_CALL lpb_video_sidecar_transcode_v1(
    const lpb_video_sidecar_request_v1* request,
    const lpb_video_sidecar_io_v1* io,
    lpb_video_sidecar_result_v1* result) noexcept
{
    if (result == nullptr || result->struct_size < sizeof(lpb_video_sidecar_result_v1))
    {
        return LPB_VIDEO_SIDECAR_INVALID_ARGUMENT;
    }
    const uint32_t output_capacity = result->struct_size;
    *result = {};
    result->struct_size = output_capacity;
    result->status = LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
    copy_fixed_string(result->library_version, LPB_VIDEO_SIDECAR_BUILD_VERSION);
    if (request == nullptr || request->struct_size < sizeof(lpb_video_sidecar_request_v1) || io == nullptr)
    {
        result->status = LPB_VIDEO_SIDECAR_INVALID_ARGUMENT;
        return result->status;
    }

    try
    {
        const int32_t status = transcode_impl(request, io, result);
        result->status = status;
        return status;
    }
    catch (...)
    {
        result->status = LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
        result->library_error = AVERROR(ENOMEM);
        return result->status;
    }
}

extern "C" __declspec(dllexport) int32_t LPB_VIDEO_SIDECAR_CALL lpb_video_sidecar_extract_frames_v1(
    const lpb_video_sidecar_extract_frames_request_v1* request,
    const lpb_video_sidecar_io_v1* io,
    lpb_video_sidecar_frame_callback_v1 frame_callback,
    void* frame_callback_context,
    lpb_video_sidecar_extract_frames_result_v1* result) noexcept
{
    if (result == nullptr || result->struct_size < sizeof(lpb_video_sidecar_extract_frames_result_v1))
    {
        return LPB_VIDEO_SIDECAR_INVALID_ARGUMENT;
    }
    const uint32_t capacity = result->struct_size;
    *result = {};
    result->struct_size = capacity;
    result->status = LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
    try
    {
        const int32_t status = extract_frames_impl(
            request, io, frame_callback, frame_callback_context, result);
        result->status = status;
        return status;
    }
    catch (...)
    {
        result->status = LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
        result->library_error = AVERROR(ENOMEM);
        return result->status;
    }
}

extern "C" __declspec(dllexport) int32_t LPB_VIDEO_SIDECAR_CALL lpb_video_sidecar_edit_v1(
    const lpb_video_sidecar_edit_request_v1* request,
    const lpb_video_sidecar_io_v1* io,
    lpb_video_sidecar_edit_result_v1* result) noexcept
{
    if (result == nullptr || result->struct_size < sizeof(lpb_video_sidecar_edit_result_v1))
    {
        return LPB_VIDEO_SIDECAR_INVALID_ARGUMENT;
    }
    const uint32_t capacity = result->struct_size;
    *result = {};
    result->struct_size = capacity;
    result->status = LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
    try
    {
        const int32_t status = edit_video_common_impl(request, nullptr, 0U, io, result);
        result->status = status;
        return status;
    }
    catch (...)
    {
        result->status = LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
        result->library_error = AVERROR(ENOMEM);
        return result->status;
    }
}

extern "C" __declspec(dllexport) int32_t LPB_VIDEO_SIDECAR_CALL lpb_video_sidecar_edit_frames_v1(
    const lpb_video_sidecar_edit_request_v1* request,
    const lpb_video_sidecar_frame_op_v1* ops,
    uint32_t op_count,
    const lpb_video_sidecar_io_v1* io,
    lpb_video_sidecar_edit_result_v1* result) noexcept
{
    if (result == nullptr || result->struct_size < sizeof(lpb_video_sidecar_edit_result_v1))
    {
        return LPB_VIDEO_SIDECAR_INVALID_ARGUMENT;
    }
    const uint32_t capacity = result->struct_size;
    *result = {};
    result->struct_size = capacity;
    result->status = LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
    try
    {
        const int32_t status = edit_video_common_impl(request, ops, op_count, io, result);
        result->status = status;
        return status;
    }
    catch (...)
    {
        result->status = LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
        result->library_error = AVERROR(ENOMEM);
        return result->status;
    }
}

extern "C" __declspec(dllexport) int32_t LPB_VIDEO_SIDECAR_CALL lpb_video_sidecar_encode_images_v1(
    const lpb_video_sidecar_edit_request_v1* request,
    const lpb_video_sidecar_frame_op_v1* frames,
    uint32_t frame_count,
    const lpb_video_sidecar_io_v1* io,
    lpb_video_sidecar_edit_result_v1* result) noexcept
{
    if (result == nullptr || result->struct_size < sizeof(lpb_video_sidecar_edit_result_v1))
    {
        return LPB_VIDEO_SIDECAR_INVALID_ARGUMENT;
    }
    const uint32_t capacity = result->struct_size;
    *result = {};
    result->struct_size = capacity;
    result->status = LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
    try
    {
        const int32_t status = encode_images_impl(request, frames, frame_count, io, result);
        result->status = status;
        return status;
    }
    catch (...)
    {
        result->status = LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
        result->library_error = AVERROR(ENOMEM);
        return result->status;
    }
}
