#include "media/gif_encoder.h"

#include "media/video/video_internal.h"

#include <algorithm>
#include <array>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <limits>
#include <vector>

namespace lpb::media {
namespace {

constexpr uint32_t kDefaultMaxGifDimension = 1920U;
constexpr uint32_t kMaxGifDimensionHardCap = 2160U;
constexpr uint32_t kGifPaletteSize = 256U;
constexpr uint32_t kHistogramSize = 32768U; // 5-5-5 RGB buckets

inline uint16_t rgb_to_bucket(uint8_t r, uint8_t g, uint8_t b) noexcept
{
    return static_cast<uint16_t>(((static_cast<uint32_t>(r) >> 3U) << 10U) |
                                 ((static_cast<uint32_t>(g) >> 3U) << 5U) |
                                 (static_cast<uint32_t>(b) >> 3U));
}

inline uint8_t clamp_u8(int32_t v) noexcept
{
    return static_cast<uint8_t>(std::clamp(v, 0, 255));
}

void transform_rgb24(
    const std::vector<uint8_t>& src,
    uint32_t src_w,
    uint32_t src_h,
    int rotation_cw,
    bool flip_h,
    std::vector<uint8_t>& dst,
    uint32_t& dst_w,
    uint32_t& dst_h)
{
    const bool swap_wh = (rotation_cw == 90 || rotation_cw == 270);
    dst_w = swap_wh ? src_h : src_w;
    dst_h = swap_wh ? src_w : src_h;
    dst.resize(static_cast<size_t>(dst_w) * static_cast<size_t>(dst_h) * 3U);

    for (uint32_t sy = 0U; sy < src_h; ++sy)
    {
        for (uint32_t sx = 0U; sx < src_w; ++sx)
        {
            uint32_t dx = sx;
            uint32_t dy = sy;
            switch (rotation_cw)
            {
            case 90:
                dx = src_h - 1U - sy;
                dy = sx;
                break;
            case 180:
                dx = src_w - 1U - sx;
                dy = src_h - 1U - sy;
                break;
            case 270:
                dx = sy;
                dy = src_w - 1U - sx;
                break;
            default:
                break;
            }
            if (flip_h)
                dx = dst_w - 1U - dx;

            const size_t s_off = (static_cast<size_t>(sy) * src_w + sx) * 3U;
            const size_t d_off = (static_cast<size_t>(dy) * dst_w + dx) * 3U;
            dst[d_off + 0U] = src[s_off + 0U];
            dst[d_off + 1U] = src[s_off + 1U];
            dst[d_off + 2U] = src[s_off + 2U];
        }
    }
}

struct hist_entry {
    uint8_t r5;
    uint8_t g5;
    uint8_t b5;
    uint32_t count;
    uint64_t sum_r;
    uint64_t sum_g;
    uint64_t sum_b;
};

struct color_box {
    size_t begin;
    size_t end;
    uint8_t r_min, r_max;
    uint8_t g_min, g_max;
    uint8_t b_min, b_max;
    uint64_t total_pixels;
    uint32_t longest_axis; // 0=R, 1=G, 2=B
    uint32_t longest_range;
};

void update_box_bounds(color_box& box, const std::vector<hist_entry>& entries) noexcept
{
    uint8_t r_min = 31U, r_max = 0U;
    uint8_t g_min = 31U, g_max = 0U;
    uint8_t b_min = 31U, b_max = 0U;
    uint64_t pixels = 0U;
    for (size_t i = box.begin; i < box.end; ++i)
    {
        const auto& e = entries[i];
        r_min = std::min(r_min, e.r5);
        r_max = std::max(r_max, e.r5);
        g_min = std::min(g_min, e.g5);
        g_max = std::max(g_max, e.g5);
        b_min = std::min(b_min, e.b5);
        b_max = std::max(b_max, e.b5);
        pixels += e.count;
    }
    box.r_min = r_min; box.r_max = r_max;
    box.g_min = g_min; box.g_max = g_max;
    box.b_min = b_min; box.b_max = b_max;
    box.total_pixels = pixels;

    // Perceptual luminance weighting for split axis selection (G > R > B)
    const uint32_t dr = static_cast<uint32_t>(r_max - r_min) * 3U;
    const uint32_t dg = static_cast<uint32_t>(g_max - g_min) * 4U;
    const uint32_t db = static_cast<uint32_t>(b_max - b_min) * 2U;
    if (dg >= dr && dg >= db)
    {
        box.longest_axis = 1U;
        box.longest_range = static_cast<uint32_t>(g_max - g_min);
    }
    else if (dr >= db)
    {
        box.longest_axis = 0U;
        box.longest_range = static_cast<uint32_t>(r_max - r_min);
    }
    else
    {
        box.longest_axis = 2U;
        box.longest_range = static_cast<uint32_t>(b_max - b_min);
    }
}

void build_median_cut_palette(
    const uint8_t* rgb,
    uint32_t width,
    uint32_t height,
    uint32_t max_colors,
    std::array<uint8_t, kGifPaletteSize * 3U>& out_palette,
    uint32_t& out_used_colors)
{
    std::vector<uint32_t> counts(kHistogramSize, 0U);
    std::vector<uint64_t> sum_r(kHistogramSize, 0U);
    std::vector<uint64_t> sum_g(kHistogramSize, 0U);
    std::vector<uint64_t> sum_b(kHistogramSize, 0U);

    const size_t pixel_count = static_cast<size_t>(width) * static_cast<size_t>(height);
    for (size_t i = 0U; i < pixel_count; ++i)
    {
        const uint8_t r = rgb[i * 3U + 0U];
        const uint8_t g = rgb[i * 3U + 1U];
        const uint8_t b = rgb[i * 3U + 2U];
        const uint16_t idx = rgb_to_bucket(r, g, b);
        ++counts[idx];
        sum_r[idx] += r;
        sum_g[idx] += g;
        sum_b[idx] += b;
    }

    std::vector<hist_entry> entries;
    entries.reserve(2048U);
    for (uint32_t idx = 0U; idx < kHistogramSize; ++idx)
    {
        if (counts[idx] == 0U) continue;
        hist_entry e{};
        e.r5 = static_cast<uint8_t>((idx >> 10U) & 31U);
        e.g5 = static_cast<uint8_t>((idx >> 5U) & 31U);
        e.b5 = static_cast<uint8_t>(idx & 31U);
        e.count = counts[idx];
        e.sum_r = sum_r[idx];
        e.sum_g = sum_g[idx];
        e.sum_b = sum_b[idx];
        entries.push_back(e);
    }

    out_palette.fill(0U);
    if (entries.empty())
    {
        out_used_colors = 1U;
        return;
    }

    const uint32_t target_colors = std::clamp(max_colors, 16U, kGifPaletteSize);
    std::vector<color_box> boxes;
    boxes.reserve(target_colors);
    color_box root{};
    root.begin = 0U;
    root.end = entries.size();
    update_box_bounds(root, entries);
    boxes.push_back(root);

    while (boxes.size() < target_colors)
    {
        size_t best_idx = boxes.size();
        uint64_t best_score = 0U;
        for (size_t bi = 0U; bi < boxes.size(); ++bi)
        {
            const auto& bx = boxes[bi];
            if (bx.end - bx.begin < 2U || bx.longest_range == 0U)
                continue;
            const uint64_t score = bx.total_pixels * static_cast<uint64_t>(bx.longest_range);
            if (score > best_score)
            {
                best_score = score;
                best_idx = bi;
            }
        }
        if (best_idx >= boxes.size())
            break;

        color_box& bx = boxes[best_idx];
        const uint32_t axis = bx.longest_axis;
        std::sort(entries.begin() + static_cast<ptrdiff_t>(bx.begin),
                  entries.begin() + static_cast<ptrdiff_t>(bx.end),
                  [axis](const hist_entry& a, const hist_entry& b) noexcept {
                      if (axis == 0U) return a.r5 < b.r5;
                      if (axis == 1U) return a.g5 < b.g5;
                      return a.b5 < b.b5;
                  });

        const uint64_t half = bx.total_pixels / 2U;
        uint64_t acc = 0U;
        size_t split = bx.begin + 1U;
        for (size_t i = bx.begin; i + 1U < bx.end; ++i)
        {
            acc += entries[i].count;
            if (acc >= half)
            {
                split = i + 1U;
                break;
            }
        }
        if (split <= bx.begin) split = bx.begin + 1U;
        if (split >= bx.end) split = bx.end - 1U;

        color_box right{};
        right.begin = split;
        right.end = bx.end;
        bx.end = split;

        update_box_bounds(bx, entries);
        update_box_bounds(right, entries);
        boxes.push_back(right);
    }

    out_used_colors = static_cast<uint32_t>(std::min<size_t>(boxes.size(), kGifPaletteSize));
    for (uint32_t c = 0U; c < out_used_colors; ++c)
    {
        uint64_t sr = 0U, sg = 0U, sb = 0U, total = 0U;
        for (size_t i = boxes[c].begin; i < boxes[c].end; ++i)
        {
            sr += entries[i].sum_r;
            sg += entries[i].sum_g;
            sb += entries[i].sum_b;
            total += entries[i].count;
        }
        if (total > 0U)
        {
            out_palette[c * 3U + 0U] = static_cast<uint8_t>((sr + total / 2U) / total);
            out_palette[c * 3U + 1U] = static_cast<uint8_t>((sg + total / 2U) / total);
            out_palette[c * 3U + 2U] = static_cast<uint8_t>((sb + total / 2U) / total);
        }
    }
}

inline uint8_t find_nearest_palette_color(
    int32_t r,
    int32_t g,
    int32_t b,
    const std::array<uint8_t, kGifPaletteSize * 3U>& palette,
    uint32_t used_colors) noexcept
{
    uint8_t best = 0U;
    int32_t best_dist = std::numeric_limits<int32_t>::max();
    for (uint32_t i = 0U; i < used_colors; ++i)
    {
        const int32_t dr = r - static_cast<int32_t>(palette[i * 3U + 0U]);
        const int32_t dg = g - static_cast<int32_t>(palette[i * 3U + 1U]);
        const int32_t db = b - static_cast<int32_t>(palette[i * 3U + 2U]);
        // Weighted perceptual RGB squared distance
        const int32_t dist = dr * dr * 3 + dg * dg * 4 + db * db * 2;
        if (dist < best_dist)
        {
            best_dist = dist;
            best = static_cast<uint8_t>(i);
            if (dist == 0)
                break;
        }
    }
    return best;
}

void map_rgb24_to_indexed(
    const uint8_t* rgb,
    uint32_t width,
    uint32_t height,
    const std::array<uint8_t, kGifPaletteSize * 3U>& palette,
    uint32_t used_colors,
    bool dither,
    std::vector<uint8_t>& out_indices)
{
    const size_t pixel_count = static_cast<size_t>(width) * static_cast<size_t>(height);
    out_indices.resize(pixel_count);

    // Lazy 5-5-5 cache (0xFFFF = uncomputed) for O(1) repeated color lookups
    std::vector<uint16_t> lut(kHistogramSize, 0xFFFFU);
    auto lookup = [&](uint8_t r, uint8_t g, uint8_t b) noexcept -> uint8_t {
        const uint16_t key = rgb_to_bucket(r, g, b);
        uint16_t cached = lut[key];
        if (cached != 0xFFFFU)
            return static_cast<uint8_t>(cached);
        const uint8_t best = find_nearest_palette_color(r, g, b, palette, used_colors);
        lut[key] = best;
        return best;
    };

    if (!dither)
    {
        for (size_t i = 0U; i < pixel_count; ++i)
        {
            out_indices[i] = lookup(rgb[i * 3U + 0U], rgb[i * 3U + 1U], rgb[i * 3U + 2U]);
        }
        return;
    }

    // Floyd-Steinberg error-diffusion dithering (two-row rolling int32 error buffer)
    const size_t row_floats = (static_cast<size_t>(width) + 2U) * 3U;
    std::vector<int32_t> err_curr(row_floats, 0);
    std::vector<int32_t> err_next(row_floats, 0);

    for (uint32_t y = 0U; y < height; ++y)
    {
        std::fill(err_next.begin(), err_next.end(), 0);
        const bool serpentine = (y & 1U) != 0U;
        for (uint32_t step = 0U; step < width; ++step)
        {
            const uint32_t x = serpentine ? (width - 1U - step) : step;
            const size_t p_idx = static_cast<size_t>(y) * width + x;
            const size_t e_idx = (static_cast<size_t>(x) + 1U) * 3U;

            const int32_t r = std::clamp(static_cast<int32_t>(rgb[p_idx * 3U + 0U]) + (err_curr[e_idx + 0U] / 16), 0, 255);
            const int32_t g = std::clamp(static_cast<int32_t>(rgb[p_idx * 3U + 1U]) + (err_curr[e_idx + 1U] / 16), 0, 255);
            const int32_t b = std::clamp(static_cast<int32_t>(rgb[p_idx * 3U + 2U]) + (err_curr[e_idx + 2U] / 16), 0, 255);

            const uint8_t pal_idx = lookup(static_cast<uint8_t>(r), static_cast<uint8_t>(g), static_cast<uint8_t>(b));
            out_indices[p_idx] = pal_idx;

            const int32_t er = std::clamp(r - static_cast<int32_t>(palette[pal_idx * 3U + 0U]), -64, 64);
            const int32_t eg = std::clamp(g - static_cast<int32_t>(palette[pal_idx * 3U + 1U]), -64, 64);
            const int32_t eb = std::clamp(b - static_cast<int32_t>(palette[pal_idx * 3U + 2U]), -64, 64);

            const int32_t dir = serpentine ? -1 : 1;
            const size_t idx_fwd = static_cast<size_t>(static_cast<int64_t>(x) + 1 + dir) * 3U;
            const size_t idx_bl  = static_cast<size_t>(static_cast<int64_t>(x) + 1 - dir) * 3U;
            const size_t idx_bm  = e_idx;
            const size_t idx_br  = idx_fwd;

            err_curr[idx_fwd + 0U] += er * 7; err_curr[idx_fwd + 1U] += eg * 7; err_curr[idx_fwd + 2U] += eb * 7;
            err_next[idx_bl  + 0U] += er * 3; err_next[idx_bl  + 1U] += eg * 3; err_next[idx_bl  + 2U] += eb * 3;
            err_next[idx_bm  + 0U] += er * 5; err_next[idx_bm  + 1U] += eg * 5; err_next[idx_bm  + 2U] += eb * 5;
            err_next[idx_br  + 0U] += er * 1; err_next[idx_br  + 1U] += eg * 1; err_next[idx_br  + 2U] += eb * 1;
        }
        err_curr.swap(err_next);
    }
}

class gif_bit_writer {
public:
    explicit gif_bit_writer(std::vector<uint8_t>& out) : out_(out) {}

    void write_code(uint32_t code, uint32_t bit_width)
    {
        bit_buf_ |= (code << bit_count_);
        bit_count_ += bit_width;
        while (bit_count_ >= 8U)
        {
            sub_block_[sub_len_++] = static_cast<uint8_t>(bit_buf_ & 0xFFU);
            bit_buf_ >>= 8U;
            bit_count_ -= 8U;
            if (sub_len_ == 255U)
                flush_sub_block();
        }
    }

    void finish()
    {
        if (bit_count_ > 0U)
        {
            sub_block_[sub_len_++] = static_cast<uint8_t>(bit_buf_ & 0xFFU);
            bit_buf_ = 0U;
            bit_count_ = 0U;
        }
        if (sub_len_ > 0U)
            flush_sub_block();
        out_.push_back(0x00U); // Block terminator
    }

private:
    void flush_sub_block()
    {
        out_.push_back(static_cast<uint8_t>(sub_len_));
        out_.insert(out_.end(), sub_block_.begin(), sub_block_.begin() + static_cast<ptrdiff_t>(sub_len_));
        sub_len_ = 0U;
    }

    std::vector<uint8_t>& out_;
    std::array<uint8_t, 255U> sub_block_{};
    uint32_t sub_len_ = 0U;
    uint32_t bit_buf_ = 0U;
    uint32_t bit_count_ = 0U;
};

void write_lzw_image_data(const std::vector<uint8_t>& indices, uint32_t min_code_size, std::vector<uint8_t>& out)
{
    const uint32_t safe_min_code_size = std::clamp(min_code_size, 2U, 8U);
    const uint32_t clear_code = 1U << safe_min_code_size;
    const uint32_t eoi_code = clear_code + 1U;
    constexpr uint32_t kMaxDictSize = 4096U;
    constexpr uint32_t kHashSize = 8192U; // Power of 2 > 4096 * 2 for fast open addressing

    out.push_back(static_cast<uint8_t>(safe_min_code_size));
    gif_bit_writer writer(out);

    std::array<uint32_t, kHashSize> hash_key{};
    std::array<uint16_t, kHashSize> hash_val{};
    hash_key.fill(0xFFFFFFFFU);

    uint32_t next_code = eoi_code + 1U;
    uint32_t code_size = safe_min_code_size + 1U;
    uint32_t max_code_for_width = (1U << code_size);

    writer.write_code(clear_code, code_size);
    if (indices.empty())
    {
        writer.write_code(eoi_code, code_size);
        writer.finish();
        return;
    }

    uint32_t prefix = indices[0];
    for (size_t i = 1U; i < indices.size(); ++i)
    {
        const uint32_t k = indices[i];
        const uint32_t key = (prefix << 8U) | k;
        uint32_t slot = ((key * 2654435761U) >> 19U) & (kHashSize - 1U);

        bool found = false;
        while (hash_key[slot] != 0xFFFFFFFFU)
        {
            if (hash_key[slot] == key)
            {
                prefix = hash_val[slot];
                found = true;
                break;
            }
            slot = (slot + 1U) & (kHashSize - 1U);
        }

        if (found)
            continue;

        writer.write_code(prefix, code_size);

        if (next_code < kMaxDictSize)
        {
            hash_key[slot] = key;
            hash_val[slot] = static_cast<uint16_t>(next_code);
            if (next_code == max_code_for_width && code_size < 12U)
            {
                ++code_size;
                max_code_for_width = (1U << code_size);
            }
            ++next_code;
        }
        else
        {
            writer.write_code(clear_code, code_size);
            hash_key.fill(0xFFFFFFFFU);
            next_code = eoi_code + 1U;
            code_size = safe_min_code_size + 1U;
            max_code_for_width = (1U << code_size);
        }

        prefix = k;
    }

    writer.write_code(prefix, code_size);
    writer.write_code(eoi_code, code_size);
    writer.finish();
}

inline void append_u16_le(std::vector<uint8_t>& buf, uint16_t v)
{
    buf.push_back(static_cast<uint8_t>(v & 0xFFU));
    buf.push_back(static_cast<uint8_t>((v >> 8U) & 0xFFU));
}

} // namespace

lpb_result encode_gif(
    lpb_context* context,
    const char* output_gif_path,
    const lpb_encode_gif_request_v1* request,
    const lpb_gif_frame_v1* frames,
    uint32_t frame_count) noexcept
{
    if (!context || !output_gif_path || output_gif_path[0] == '\0' ||
        !request || !frames || frame_count == 0U ||
        request->struct_size < sizeof(lpb_encode_gif_request_v1) ||
        request->api_version != 1U)
    {
        if (context) set_error(context, "Invalid arguments for GIF encode.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    const int user_rot_cw = ((request->rotation_degrees % 360) + 360) % 360;
    if (user_rot_cw != 0 && user_rot_cw != 90 && user_rot_cw != 180 && user_rot_cw != 270)
    {
        set_error(context, "GIF rotation degrees must be a multiple of 90.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    const lpb_result cancel0 = lpb_context_check_cancelled(context);
    if (cancel0 != LPB_RESULT_OK)
        return cancel0;

    try
    {
        const uint32_t max_edge = request->max_dimension > 0U
            ? std::clamp(request->max_dimension, 32U, kMaxGifDimensionHardCap)
            : kDefaultMaxGifDimension;
        const uint32_t max_colors = request->max_colors > 0U
            ? std::clamp(request->max_colors, 16U, kGifPaletteSize)
            : kGifPaletteSize;
        const bool dither = request->dither != 0U;
        const bool flip_h = request->flip_horizontal != 0U;

        uint32_t base_w = request->output_width;
        uint32_t base_h = request->output_height;
        uint32_t final_w = 0U;
        uint32_t final_h = 0U;

        std::vector<uint8_t> gif_bytes;
        gif_bytes.reserve(static_cast<size_t>(frame_count) * 64U * 1024U);

        std::array<uint8_t, kGifPaletteSize * 3U> palette{};
        std::vector<uint8_t> indexed;

        for (uint32_t i = 0U; i < frame_count; ++i)
        {
            const lpb_result cancel = lpb_context_check_cancelled(context);
            if (cancel != LPB_RESULT_OK)
                return cancel;

            const auto& frame = frames[i];
            if (frame.struct_size < sizeof(lpb_gif_frame_v1))
            {
                set_error(context, "Invalid GIF frame descriptor.");
                return LPB_RESULT_INVALID_ARGUMENT;
            }

            std::vector<uint8_t> raw_rgb;
            uint32_t raw_w = 0U;
            uint32_t raw_h = 0U;

            if (frame.rgb24_pixels != nullptr)
            {
                if (frame.width < 2U || frame.height < 2U ||
                    frame.stride < frame.width * 3U)
                {
                    set_error(context, "Invalid raw RGB24 GIF frame geometry.");
                    return LPB_RESULT_INVALID_ARGUMENT;
                }
                raw_w = frame.width;
                raw_h = frame.height;
                raw_rgb.resize(static_cast<size_t>(raw_w) * static_cast<size_t>(raw_h) * 3U);
                for (uint32_t y = 0U; y < raw_h; ++y)
                {
                    std::memcpy(
                        raw_rgb.data() + static_cast<size_t>(y) * raw_w * 3U,
                        frame.rgb24_pixels + static_cast<size_t>(y) * frame.stride,
                        static_cast<size_t>(raw_w) * 3U);
                }
            }
            else if (frame.image_path_utf8 != nullptr && frame.image_path_utf8[0] != '\0')
            {
                if (paths_alias(frame.image_path_utf8, output_gif_path))
                {
                    set_error(context, "GIF output path aliases an input image.");
                    return LPB_RESULT_INVALID_ARGUMENT;
                }
                if (!decode_image_file_to_upright_rgb24(context, frame.image_path_utf8, raw_rgb, raw_w, raw_h) ||
                    raw_w < 2U || raw_h < 2U)
                {
                    set_error(context, "Failed to decode input frame image for GIF encoding.");
                    return LPB_RESULT_INVALID_ARGUMENT;
                }
            }
            else
            {
                set_error(context, "GIF frame requires either image_path_utf8 or rgb24_pixels.");
                return LPB_RESULT_INVALID_ARGUMENT;
            }

            if (i == 0U)
            {
                const auto compute_even_dim = [](double v) noexcept -> uint32_t {
                    const uint32_t rounded = static_cast<uint32_t>(std::max<long>(1L, std::lround(v)));
                    return rounded >= 2U ? (rounded & ~1U) : 1U;
                };
                if (base_w == 0U && base_h == 0U)
                {
                    base_w = raw_w;
                    base_h = raw_h;
                }
                else if (base_w > 0U && base_h == 0U)
                {
                    const double ratio = static_cast<double>(base_w) / static_cast<double>(raw_w);
                    base_h = compute_even_dim(static_cast<double>(raw_h) * ratio);
                }
                else if (base_h > 0U && base_w == 0U)
                {
                    const double ratio = static_cast<double>(base_h) / static_cast<double>(raw_h);
                    base_w = compute_even_dim(static_cast<double>(raw_w) * ratio);
                }
                if (base_w > max_edge || base_h > max_edge)
                {
                    const double ratio = static_cast<double>(max_edge) / static_cast<double>(std::max(base_w, base_h));
                    base_w = std::max(1U, static_cast<uint32_t>(std::lround(base_w * ratio)));
                    base_h = std::max(1U, static_cast<uint32_t>(std::lround(base_h * ratio)));
                }
                base_w = std::clamp(base_w, 1U, kMaxGifDimensionHardCap);
                base_h = std::clamp(base_h, 1U, kMaxGifDimensionHardCap);
            }

            std::vector<uint8_t> canvas_rgb;
            compose_rgb24_to_canvas(raw_rgb.data(), raw_w, raw_h, base_w, base_h, request->fit_mode, canvas_rgb);

            uint32_t frame_w = base_w;
            uint32_t frame_h = base_h;
            if (user_rot_cw != 0 || flip_h)
            {
                std::vector<uint8_t> xformed;
                transform_rgb24(canvas_rgb, base_w, base_h, user_rot_cw, flip_h, xformed, frame_w, frame_h);
                canvas_rgb = std::move(xformed);
            }

            if (i == 0U)
            {
                final_w = frame_w;
                final_h = frame_h;
                if (final_w > 65535U || final_h > 65535U)
                {
                    set_error(context, "GIF canvas dimensions exceed 16-bit GIF89a limit.");
                    return LPB_RESULT_INVALID_ARGUMENT;
                }

                // GIF89a Header
                static constexpr char kHeader[6] = {'G', 'I', 'F', '8', '9', 'a'};
                gif_bytes.insert(gif_bytes.end(), kHeader, kHeader + 6);

                // Logical Screen Descriptor (no Global Color Table; each frame carries its own optimal 256-color LCT)
                append_u16_le(gif_bytes, static_cast<uint16_t>(final_w));
                append_u16_le(gif_bytes, static_cast<uint16_t>(final_h));
                gif_bytes.push_back(0x70U); // Color resolution = 8 bits/channel, GCT flag = 0
                gif_bytes.push_back(0x00U); // Background color index
                gif_bytes.push_back(0x00U); // Pixel aspect ratio

                // NETSCAPE2.0 Application Extension (omit when loop_count == 1 for single play)
                if (request->loop_count != 1U)
                {
                    const uint16_t netscape_repeats = request->loop_count == 0U
                        ? 0U
                        : static_cast<uint16_t>(std::min<uint32_t>(request->loop_count - 1U, 65535U));
                    static constexpr uint8_t kNetscapePrefix[16] = {
                        0x21U, 0xFFU, 0x0BU,
                        'N', 'E', 'T', 'S', 'C', 'A', 'P', 'E', '2', '.', '0',
                        0x03U, 0x01U
                    };
                    gif_bytes.insert(gif_bytes.end(), kNetscapePrefix, kNetscapePrefix + 16);
                    append_u16_le(gif_bytes, netscape_repeats);
                    gif_bytes.push_back(0x00U);
                }
            }

            // Median-Cut 256-color quantization + pixel indexing
            uint32_t used_colors = 0U;
            build_median_cut_palette(canvas_rgb.data(), final_w, final_h, max_colors, palette, used_colors);
            map_rgb24_to_indexed(canvas_rgb.data(), final_w, final_h, palette, used_colors, dither, indexed);

            // Graphic Control Extension (8 bytes)
            const int64_t safe_dur_us = std::max<int64_t>(20000LL, frame.duration_us);
            const uint16_t delay_cs = static_cast<uint16_t>(
                std::clamp<int64_t>((safe_dur_us + 5000LL) / 10000LL, 2LL, 65535LL));
            gif_bytes.push_back(0x21U);
            gif_bytes.push_back(0xF9U);
            gif_bytes.push_back(0x04U);
            gif_bytes.push_back(0x04U); // Disposal method = 1 (leave in place), no transparent color
            append_u16_le(gif_bytes, delay_cs);
            gif_bytes.push_back(0x00U); // Transparent color index (unused)
            gif_bytes.push_back(0x00U); // Block terminator

            // Image Descriptor (10 bytes) with trimmed power-of-2 Local Color Table matching max_colors
            uint32_t lct_bits = 0U;
            while ((1U << (lct_bits + 1U)) < max_colors && lct_bits < 7U)
                ++lct_bits;
            const uint32_t lct_entries = 1U << (lct_bits + 1U);

            gif_bytes.push_back(0x2CU);
            append_u16_le(gif_bytes, 0U); // Left
            append_u16_le(gif_bytes, 0U); // Top
            append_u16_le(gif_bytes, static_cast<uint16_t>(final_w));
            append_u16_le(gif_bytes, static_cast<uint16_t>(final_h));
            gif_bytes.push_back(static_cast<uint8_t>(0x80U | lct_bits)); // LCT flag = 1, Interlace = 0, Sort = 0

            // Local Color Table (lct_entries * 3 bytes)
            gif_bytes.insert(
                gif_bytes.end(),
                palette.begin(),
                palette.begin() + static_cast<ptrdiff_t>(lct_entries * 3U));

            // LZW Compressed Image Data with matching minimum code size
            write_lzw_image_data(indexed, std::max<uint32_t>(2U, lct_bits + 1U), gif_bytes);
        }

        // GIF89a Trailer
        gif_bytes.push_back(0x3BU);

        const fs::path dest = utf8_to_path(output_gif_path);
        windows_owned_output output;
        if (!output.create(dest, L"lpb-gif") ||
            !output.write_all(gif_bytes) ||
            !output.flush() ||
            !output.ready_to_consume() ||
            !output.publish_registered_no_replace(context, LPB_ARTIFACT_PRIMARY_IMAGE, dest))
        {
            static_cast<void>(abort_owned_output_and_report(
                context, output, "Failed to publish encoded GIF output atomically."));
            return LPB_RESULT_INTERNAL_ERROR;
        }

        return LPB_RESULT_OK;
    }
    catch (...)
    {
        set_error(context, "GIF encoding failed with an unexpected error.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
}

} // namespace lpb::media
