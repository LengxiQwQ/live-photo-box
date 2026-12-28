#pragma once
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstdlib>
extern "C" {
#include <libavformat/avformat.h>
#include <libavutil/display.h>
}

namespace lpb::video {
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

inline void extract_stream_orientation(const AVStream* stream, int& rot_cw, uint32_t& reflection) noexcept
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

} // namespace lpb::video
