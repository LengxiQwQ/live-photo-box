
#include "video_sidecar_abi.h"
#include "media/video_sei_preservation.h"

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
#include <thread>
#include <string>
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
#include <libavutil/pixdesc.h>
#include <libavutil/mastering_display_metadata.h>
#include <libswscale/swscale.h>
#include <x265.h>
}

namespace {

constexpr int kIoBufferSize = 64 * 1024;
constexpr uint32_t kMebxCodecTag = static_cast<uint32_t>('m') |
    (static_cast<uint32_t>('e') << 8U) |
    (static_cast<uint32_t>('b') << 16U) |
    (static_cast<uint32_t>('x') << 24U);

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

template <typename T>
void rotate_plane_cw(const T* src, int src_stride, int src_w, int src_h,
                     T* dst, int dst_stride, int rot_cw, uint32_t reflection)
{
    const int dst_w = (rot_cw == 90 || rot_cw == 270) ? src_h : src_w;
    const int dst_h = (rot_cw == 90 || rot_cw == 270) ? src_w : src_h;
    for (int y = 0; y < src_h; ++y) {
        const T* row = src + static_cast<ptrdiff_t>(y) * src_stride;
        for (int x = 0; x < src_w; ++x) {
            int dx = x, dy = y;
            if (rot_cw == 90) { dx = src_h - 1 - y; dy = x; }
            else if (rot_cw == 180) { dx = src_w - 1 - x; dy = src_h - 1 - y; }
            else if (rot_cw == 270) { dx = y; dy = src_w - 1 - x; }
            if (reflection == 1) dx = dst_w - 1 - dx;
            if (reflection == 2) dy = dst_h - 1 - dy;
            dst[static_cast<ptrdiff_t>(dy) * dst_stride + dx] = row[x];
        }
    }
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
    bool hlg_to_sdr = false) noexcept {
    if ((frame->flags & AV_FRAME_FLAG_INTERLACED) != 0 || frame->repeat_pict != 0) return false;
    for (int i = 0; i < frame->nb_side_data; ++i) {
        const auto* side = frame->side_data[i];
        if (side->type == AV_FRAME_DATA_DOVI_METADATA || side->type == AV_FRAME_DATA_DOVI_RPU_BUFFER) return false;
        if (side->type == AV_FRAME_DATA_DYNAMIC_HDR_PLUS || side->type == AV_FRAME_DATA_DYNAMIC_HDR_VIVID) {
            if (hlg_to_sdr) continue;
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
        if (hlg_to_sdr) continue;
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

bool apply_sws_colorspace(SwsContext* ctx, int colorspace, int color_range) noexcept
{
    int coefficient_space = SWS_CS_ITU601;
    if (colorspace == AVCOL_SPC_BT709) coefficient_space = SWS_CS_ITU709;
    else if (colorspace == AVCOL_SPC_BT2020_NCL || colorspace == AVCOL_SPC_BT2020_CL) coefficient_space = SWS_CS_BT2020;
    else if (colorspace == AVCOL_SPC_SMPTE240M) coefficient_space = SWS_CS_SMPTE240M;
    else if (colorspace == AVCOL_SPC_FCC) coefficient_space = SWS_CS_FCC;
    const int* coefficients = sws_getCoefficients(coefficient_space);
    const int full_range = color_range == AVCOL_RANGE_JPEG ? 1 : 0;
    return sws_setColorspaceDetails(ctx, coefficients, full_range,
        coefficients, full_range, 0, 1 << 16, 1 << 16) >= 0;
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
    for (int i = 0; i < input_video->codecpar->nb_coded_side_data; ++i) {
        const auto type = input_video->codecpar->coded_side_data[i].type;
        switch (type) {
        case AV_PKT_DATA_DISPLAYMATRIX: case AV_PKT_DATA_FRAME_CROPPING:
        case AV_PKT_DATA_MASTERING_DISPLAY_METADATA: case AV_PKT_DATA_CONTENT_LIGHT_LEVEL:
        case AV_PKT_DATA_ICC_PROFILE: case AV_PKT_DATA_STEREO3D: case AV_PKT_DATA_SPHERICAL:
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
        if (request->source_pixel_depth != source_depth ||
            (request->source_color_range != AVCOL_RANGE_MPEG && request->source_color_range != AVCOL_RANGE_JPEG) ||
            (input_video->codecpar->color_range != AVCOL_RANGE_UNSPECIFIED &&
                input_video->codecpar->color_range != request->source_color_range) ||
            !compatible_color(input_video->codecpar->color_primaries, request->source_color_primaries) ||
            !compatible_color(input_video->codecpar->color_trc, request->source_color_transfer) ||
            !compatible_color(input_video->codecpar->color_space, request->source_color_matrix))
            return LPB_VIDEO_SIDECAR_UNSUPPORTED;
    }
    else if (request->source_color_range != 0 || request->source_color_primaries != 0 ||
        request->source_color_transfer != 0 || request->source_color_matrix != 0 || request->source_pixel_depth != 0U)
        return LPB_VIDEO_SIDECAR_INVALID_ARGUMENT;
    // H.264 High 10 is not a compatible delivery format on Windows. Use the
    // packaged swscale color-managed API for standard HLG, never just truncate
    // HDR samples or relabel their transfer function. Dynamic HDR stays gated.
    const bool hlg_to_sdr = compatible_profile && !is_stream_copy &&
        request->target_codec == LPB_VIDEO_SIDECAR_CODEC_H264 && native_profile &&
        source_depth == 10U && request->source_color_primaries == AVCOL_PRI_BT2020 &&
        request->source_color_transfer == AVCOL_TRC_ARIB_STD_B67 &&
        request->source_color_matrix == AVCOL_SPC_BT2020_NCL;
    const bool prefer_hardware = (request->flags & LPB_VIDEO_SIDECAR_REQUEST_PREFER_HARDWARE) != 0U;
    const bool all_intra = (request->flags & LPB_VIDEO_SIDECAR_REQUEST_ALL_INTRA) != 0U;
    AVPixelFormat working_format = hlg_to_sdr
        ? AV_PIX_FMT_YUV420P
        : (source_depth == 10U ? AV_PIX_FMT_YUV420P10LE : AV_PIX_FMT_YUV420P);
    if (!hlg_to_sdr && source_format != working_format)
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
    if (hlg_to_sdr) {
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
        if (working_depth < source_depth && !hlg_to_sdr)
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
            if (m[0] == 0 && m[4] == 0 && m[1] == 65536 && m[3] == 65536) rot_cw = 90;
            else if (m[0] == 0 && m[4] == 0 && m[1] == -65536 && m[3] == -65536) rot_cw = 270;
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
    const int visible_w=input_video->codecpar->width-int(crop[2]+crop[3]);
    const int visible_h=input_video->codecpar->height-int(crop[0]+crop[1]);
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
            view.width=visible_w;view.height=visible_h;
        }
        return rotate_frame(&view,destination,rot_cw,depth,reflection);
    };
    if (is_stream_copy && transform_pixels)
    {
        return LPB_VIDEO_SIDECAR_UNSUPPORTED;
    }
    CodecContext encoder_context(nullptr, free_codec);
    EncoderBackendKind selected_backend_kind = EncoderBackendKind::Software;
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
        output_video->codecpar->codec_tag = 0;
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
        const AVRational target_fps = av_guess_frame_rate(input.get(), input_video, nullptr);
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
        if (hlg_to_sdr)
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
                    candidates.push_back({"h264_nvenc", EncoderBackendKind::Nvenc, AV_PIX_FMT_YUV420P});
                    if (!all_intra && compatible_profile)
                    {
                        candidates.push_back({"h264_mf", EncoderBackendKind::MediaFoundationHw, AV_PIX_FMT_NV12});
                    }
                }
            }
        }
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
                (void)av_dict_set_int(&encoder_options_raw, "cq", request->crf, 0);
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
                if (side == nullptr || hlg_to_sdr) continue;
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

            operation_result = avcodec_open2(candidate_ctx.get(), candidate_codec, &encoder_options_raw);
            av_dict_free(&encoder_options_raw);
            if (operation_result < 0)
            {
                last_open_error = operation_result;
                if (candidate.kind != EncoderBackendKind::Software)
                {
                    continue;
                }
                result_info->library_error = operation_result;
                return map_error(operation_result, result_info);
            }
            if (pixel_depth(candidate_ctx->pix_fmt) < source_depth && !hlg_to_sdr)
            {
                if (candidate.kind != EncoderBackendKind::Software)
                {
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
        operation_result = avcodec_parameters_from_context(output_video->codecpar, encoder_context.get());
        if (operation_result < 0)
        {
            result_info->library_error = operation_result;
            return LPB_VIDEO_SIDECAR_MUX_FAILURE;
        }
        output_video->time_base = encoder_context->time_base;
        output_video->avg_frame_rate = input_video->avg_frame_rate;
        output_video->sample_aspect_ratio = input_video->sample_aspect_ratio;
        if ((rot_cw == 90 || rot_cw == 270) && output_video->sample_aspect_ratio.num > 0 && output_video->sample_aspect_ratio.den > 0)
            output_video->sample_aspect_ratio = av_inv_q(output_video->sample_aspect_ratio);
        output_video->codecpar->codec_tag = 0;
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
            if (hlg_to_sdr && (side->type == AV_PKT_DATA_MASTERING_DISPLAY_METADATA ||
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

    if (!is_stream_copy && request->target_container == LPB_VIDEO_SIDECAR_CONTAINER_MOV &&
        request->target_codec == LPB_VIDEO_SIDECAR_CODEC_HEVC)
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
        (transform_pixels || hlg_to_sdr);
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

        const AVPixelFormat scaler_dst_fmt = (transform_pixels || hlg_to_sdr)
            ? working_format
            : encoder_context->pix_fmt;
        if (hlg_to_sdr)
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
            if (native_profile && !apply_sws_colorspace(scaler.get(), encoder_context->colorspace, encoder_context->color_range))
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
        result_info->time_base_numerator = encoder_context->time_base.num;
        result_info->time_base_denominator = encoder_context->time_base.den;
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
    if (hlg_to_sdr) {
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
        if (!hlg_to_sdr)
            return sws_scale(scaler.get(), decoded->data, decoded->linesize, 0,
                decoder_context->height, destination->data, destination->linesize) == decoder_context->height;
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
        if (header_sei.empty() && !hlg_to_sdr) return true;
        if (pts == AV_NOPTS_VALUE) return header_sei.empty() && !hlg_to_sdr;
        auto& destination = pending_sei[pts];
        destination.insert(destination.begin(), std::make_move_iterator(header_sei.begin()), std::make_move_iterator(header_sei.end()));
        header_sei.clear();
        if (hlg_to_sdr) {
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
                request->target_codec == LPB_VIDEO_SIDECAR_CODEC_HEVC, seen_sei, frame_metadata, hlg_to_sdr))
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
            if (!lpb::media::collect_packet_sei(
                    {input_packet->data, static_cast<size_t>(input_packet->size)}, length_bytes, source_hevc, metadata, false, verified_transfer))
                return LPB_VIDEO_SIDECAR_UNSUPPORTED;
            if (hlg_to_sdr) {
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
    result_info->reserved[3] = is_stream_copy ? 1U : 0U;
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

void extract_stream_orientation(const AVStream* stream, int& rot_cw, uint32_t& reflection) noexcept
{
    rot_cw = 0;
    reflection = 0U;
    if (stream == nullptr) return;
    if (const AVDictionaryEntry* rot_entry = av_dict_get(stream->metadata, "rotate", nullptr, 0))
    {
        rot_cw = (std::atoi(rot_entry->value) % 360 + 360) % 360;
        if (rot_cw != 0 && rot_cw != 90 && rot_cw != 180 && rot_cw != 270) rot_cw = 0;
    }
    if (stream->codecpar == nullptr) return;
    for (int i = 0; i < stream->codecpar->nb_coded_side_data; ++i)
    {
        const auto& side = stream->codecpar->coded_side_data[i];
        if (side.type != AV_PKT_DATA_DISPLAYMATRIX || side.size < sizeof(int32_t) * 9) continue;
        const auto* m = reinterpret_cast<const int32_t*>(side.data);
        const int64_t det = static_cast<int64_t>(m[0]) * m[4] - static_cast<int64_t>(m[1]) * m[3];
        if (det < 0)
        {
            if (m[0] == 0 && m[4] == 0 && m[1] == 65536 && m[3] == 65536) { rot_cw = 90; reflection = 1U; }
            else if (m[0] == 0 && m[4] == 0 && m[1] == -65536 && m[3] == -65536) { rot_cw = 270; reflection = 1U; }
            else if (m[0] < 0 && m[4] > 0) { rot_cw = 0; reflection = 1U; }
            else if (m[0] > 0 && m[4] < 0) { rot_cw = 0; reflection = 2U; }
            else { rot_cw = 0; reflection = 1U; }
        }
        else
        {
            const double angle = av_display_rotation_get(m);
            if (!std::isnan(angle))
            {
                const int ccw = static_cast<int>(std::round(angle));
                rot_cw = ((-ccw) % 360 + 360) % 360;
                if (rot_cw != 0 && rot_cw != 90 && rot_cw != 180 && rot_cw != 270) rot_cw = 0;
                reflection = 0U;
            }
        }
    }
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

    Frame sdr_yuv(nullptr, free_frame);
    const AVFrame* rgb_input = upright;
    const bool is_hdr = upright->color_trc == AVCOL_TRC_ARIB_STD_B67 ||
        upright->color_trc == AVCOL_TRC_SMPTE2084 ||
        upright->color_primaries == AVCOL_PRI_BT2020 ||
        pixel_depth(static_cast<AVPixelFormat>(upright->format)) > 8U;

    if (is_hdr)
    {
        Frame hdr_src(av_frame_clone(upright), free_frame);
        sdr_yuv.reset(av_frame_alloc());
        if (!hdr_src || !sdr_yuv) return LPB_VIDEO_SIDECAR_INTERNAL_ERROR;
        if (hdr_src->color_primaries == AVCOL_PRI_UNSPECIFIED && upright->color_trc == AVCOL_TRC_ARIB_STD_B67)
            hdr_src->color_primaries = AVCOL_PRI_BT2020;
        if (hdr_src->colorspace == AVCOL_SPC_UNSPECIFIED && hdr_src->color_primaries == AVCOL_PRI_BT2020)
            hdr_src->colorspace = AVCOL_SPC_BT2020_NCL;
        if (hdr_src->color_range == AVCOL_RANGE_UNSPECIFIED)
            hdr_src->color_range = AVCOL_RANGE_MPEG;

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
        if (dynamic_scaler)
        {
            dynamic_scaler->intent = SWS_INTENT_PERCEPTUAL;
            dynamic_scaler->threads = 4;
            if (sws_scale_frame(dynamic_scaler.get(), sdr_yuv.get(), hdr_src.get()) >= 0)
            {
                rgb_input = sdr_yuv.get();
            }
            else
            {
                sdr_yuv.reset();
            }
        }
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

    int cs = SWS_CS_ITU709;
    if (rgb_input->colorspace == AVCOL_SPC_BT470BG || rgb_input->colorspace == AVCOL_SPC_SMPTE170M)
        cs = SWS_CS_ITU601;
    else if (rgb_input->colorspace == AVCOL_SPC_BT2020_NCL || rgb_input->colorspace == AVCOL_SPC_BT2020_CL)
        cs = SWS_CS_BT2020;
    else if (rgb_input->colorspace == AVCOL_SPC_UNSPECIFIED && std::max(rgb_input->width, rgb_input->height) < 720)
        cs = SWS_CS_ITU601;
    const int src_range = rgb_input->color_range == AVCOL_RANGE_JPEG ? 1 : 0;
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
            pts_us = std::max<int64_t>(0, av_rescale_q(raw_pts - base_pts, input_video->time_base, us_tb));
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
                decoded.get(), rot_cw, reflection, request->max_dimension,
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
            best_frame.get(), rot_cw, reflection, request->max_dimension,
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
