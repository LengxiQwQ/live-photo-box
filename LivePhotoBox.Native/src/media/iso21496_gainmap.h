#pragma once

#include "media/gainmap_math.h"
#include "media/jpeg_marker.h"

#include <algorithm>
#include <array>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <limits>
#include <span>
#include <string_view>
#include <vector>

namespace lpb::media {

inline constexpr std::string_view kIso21496App2Signature("urn:iso:std:iso:ts:21496:-1\0", 28);
inline constexpr uint8_t kIso21496FlagMultichannel = 0x80u;
inline constexpr uint8_t kIso21496FlagUseBaseColourSpace = 0x40u;
inline constexpr uint8_t kIso21496FlagBackwardDirection = 0x04u;
inline constexpr uint32_t kIso21496CanonicalDenominator = 1000000u;

namespace iso21496_detail {

inline uint16_t read_be16(const uint8_t* p) noexcept {
    return static_cast<uint16_t>((static_cast<uint16_t>(p[0]) << 8) | p[1]);
}

inline uint32_t read_be32(const uint8_t* p) noexcept {
    return (static_cast<uint32_t>(p[0]) << 24) |
           (static_cast<uint32_t>(p[1]) << 16) |
           (static_cast<uint32_t>(p[2]) << 8) |
           static_cast<uint32_t>(p[3]);
}

inline int32_t read_be_i32(const uint8_t* p) noexcept {
    const uint32_t bits = read_be32(p);
    int32_t value = 0;
    std::memcpy(&value, &bits, sizeof(value));
    return value;
}

inline void append_be16(std::vector<uint8_t>& out, uint16_t v) {
    out.push_back(static_cast<uint8_t>(v >> 8));
    out.push_back(static_cast<uint8_t>(v));
}

inline void append_be32(std::vector<uint8_t>& out, uint32_t v) {
    out.push_back(static_cast<uint8_t>(v >> 24));
    out.push_back(static_cast<uint8_t>(v >> 16));
    out.push_back(static_cast<uint8_t>(v >> 8));
    out.push_back(static_cast<uint8_t>(v));
}

inline void append_be_i32(std::vector<uint8_t>& out, int32_t v) {
    uint32_t bits = 0;
    std::memcpy(&bits, &v, sizeof(bits));
    append_be32(out, bits);
}

inline bool encode_signed_rational(double value, int32_t& out_num, uint32_t& out_den) noexcept {
    if (!std::isfinite(value)) return false;
    uint32_t den = kIso21496CanonicalDenominator;
    while (den > 1u && std::fabs(value) * static_cast<double>(den) > 2147483000.0) {
        den /= 10u;
    }
    const double scaled = std::round(value * static_cast<double>(den));
    if (!std::isfinite(scaled) ||
        scaled < static_cast<double>(std::numeric_limits<int32_t>::min()) ||
        scaled > static_cast<double>(std::numeric_limits<int32_t>::max())) {
        return false;
    }
    out_num = static_cast<int32_t>(scaled);
    out_den = den;
    return true;
}

inline bool encode_unsigned_rational(double value, uint32_t& out_num, uint32_t& out_den) noexcept {
    if (!std::isfinite(value) || value < 0.0) return false;
    uint32_t den = kIso21496CanonicalDenominator;
    while (den > 1u && value * static_cast<double>(den) > 4294967000.0) {
        den /= 10u;
    }
    const double scaled = std::round(value * static_cast<double>(den));
    if (!std::isfinite(scaled) || scaled < 0.0 ||
        scaled > static_cast<double>(std::numeric_limits<uint32_t>::max())) {
        return false;
    }
    out_num = static_cast<uint32_t>(scaled);
    out_den = den;
    return true;
}

} // namespace iso21496_detail

// Parses ISO/IEC 21496-1 GainMapMetadata binary payload.
// When has_tmap_version_byte is true (HEIF 'tmap' derived item), byte 0 must be 0x00.
// When has_tmap_version_byte is false (JPEG APP2 after "urn:iso:std:iso:ts:21496:-1\0"),
// bytes begin directly at minimum_version (u16).
inline bool parse_iso21496_payload(
    std::span<const uint8_t> bytes,
    bool has_tmap_version_byte,
    iso_gainmap_metadata& out) noexcept
{
    out = {};
    size_t pos = 0;
    if (has_tmap_version_byte) {
        if (bytes.empty() || bytes[0] != 0x00u) return false;
        pos = 1;
    }
    if (bytes.size() - pos < 5u) return false;
    const uint16_t minimum_version = iso21496_detail::read_be16(bytes.data() + pos);
    const uint16_t writer_version = iso21496_detail::read_be16(bytes.data() + pos + 2);
    const uint8_t flags = bytes[pos + 4];
    pos += 5;

    if (minimum_version != 0u) return false;
    constexpr uint8_t kKnownFlags = kIso21496FlagMultichannel |
        kIso21496FlagUseBaseColourSpace | kIso21496FlagBackwardDirection;
    if ((flags & static_cast<uint8_t>(~kKnownFlags)) != 0u) return false;

    const bool is_multichannel = (flags & kIso21496FlagMultichannel) != 0u;
    const size_t channels = is_multichannel ? 3u : 1u;
    const size_t required_remaining = 16u + channels * 40u;
    if (bytes.size() - pos < required_remaining) return false;
    if (writer_version == 0u && bytes.size() - pos != required_remaining) return false;

    const uint32_t base_hdr_n = iso21496_detail::read_be32(bytes.data() + pos);
    const uint32_t base_hdr_d = iso21496_detail::read_be32(bytes.data() + pos + 4);
    const uint32_t alt_hdr_n = iso21496_detail::read_be32(bytes.data() + pos + 8);
    const uint32_t alt_hdr_d = iso21496_detail::read_be32(bytes.data() + pos + 12);
    pos += 16;

    if (base_hdr_d == 0u || alt_hdr_d == 0u) return false;
    const double base_headroom = static_cast<double>(base_hdr_n) / static_cast<double>(base_hdr_d);
    const double alt_headroom = static_cast<double>(alt_hdr_n) / static_cast<double>(alt_hdr_d);
    if (!std::isfinite(base_headroom) || !std::isfinite(alt_headroom) ||
        base_headroom < 0.0 || alt_headroom < 0.0) return false;

    const bool backward = (flags & kIso21496FlagBackwardDirection) != 0u;
    const bool base_is_hdr = backward || (base_headroom > alt_headroom);
    if (base_is_hdr) {
        if (base_headroom <= alt_headroom) return false;
        out.base_rendition_is_hdr = true;
        out.hdr_capacity_min = alt_headroom;
        out.hdr_capacity_max = base_headroom;
    } else {
        if (alt_headroom <= base_headroom) return false;
        out.base_rendition_is_hdr = false;
        out.hdr_capacity_min = base_headroom;
        out.hdr_capacity_max = alt_headroom;
    }

    for (size_t c = 0; c < channels; ++c) {
        const int32_t min_n = iso21496_detail::read_be_i32(bytes.data() + pos);
        const uint32_t min_d = iso21496_detail::read_be32(bytes.data() + pos + 4);
        const int32_t max_n = iso21496_detail::read_be_i32(bytes.data() + pos + 8);
        const uint32_t max_d = iso21496_detail::read_be32(bytes.data() + pos + 12);
        const uint32_t gamma_n = iso21496_detail::read_be32(bytes.data() + pos + 16);
        const uint32_t gamma_d = iso21496_detail::read_be32(bytes.data() + pos + 20);
        const int32_t base_off_n = iso21496_detail::read_be_i32(bytes.data() + pos + 24);
        const uint32_t base_off_d = iso21496_detail::read_be32(bytes.data() + pos + 28);
        const int32_t alt_off_n = iso21496_detail::read_be_i32(bytes.data() + pos + 32);
        const uint32_t alt_off_d = iso21496_detail::read_be32(bytes.data() + pos + 36);
        pos += 40;

        if (min_d == 0u || max_d == 0u || gamma_n == 0u || gamma_d == 0u ||
            base_off_d == 0u || alt_off_d == 0u) {
            out = {};
            return false;
        }
        const double gm_min = static_cast<double>(min_n) / static_cast<double>(min_d);
        const double gm_max = static_cast<double>(max_n) / static_cast<double>(max_d);
        const double gm_gamma = static_cast<double>(gamma_n) / static_cast<double>(gamma_d);
        const double base_off = static_cast<double>(base_off_n) / static_cast<double>(base_off_d);
        const double alt_off = static_cast<double>(alt_off_n) / static_cast<double>(alt_off_d);
        if (!std::isfinite(gm_min) || !std::isfinite(gm_max) || !std::isfinite(gm_gamma) ||
            !std::isfinite(base_off) || !std::isfinite(alt_off) ||
            gm_min > gm_max || gm_gamma <= 0.0 || base_off < 0.0 || alt_off < 0.0) {
            out = {};
            return false;
        }
        out.gain_map_min[c] = gm_min;
        out.gain_map_max[c] = gm_max;
        out.gamma[c] = gm_gamma;
        out.offset_sdr[c] = base_is_hdr ? alt_off : base_off;
        out.offset_hdr[c] = base_is_hdr ? base_off : alt_off;
    }

    if (!is_multichannel) {
        for (size_t c = 1; c < 3; ++c) {
            out.gain_map_min[c] = out.gain_map_min[0];
            out.gain_map_max[c] = out.gain_map_max[0];
            out.gamma[c] = out.gamma[0];
            out.offset_sdr[c] = out.offset_sdr[0];
            out.offset_hdr[c] = out.offset_hdr[0];
        }
    }
    return true;
}

// Serializes ISO/IEC 21496-1 GainMapMetadata binary payload (61B/141B for APP2, 62B/142B for HEIF tmap).
inline bool serialize_iso21496_payload(
    const iso_gainmap_metadata& meta,
    bool include_tmap_version_byte,
    std::vector<uint8_t>& out,
    bool use_base_colour_space = true) noexcept
{
    out.clear();
    if (!std::isfinite(meta.hdr_capacity_min) || !std::isfinite(meta.hdr_capacity_max) ||
        meta.hdr_capacity_min < 0.0 || meta.hdr_capacity_max <= meta.hdr_capacity_min) {
        return false;
    }
    const bool is_multichannel =
        meta.gain_map_min[1] != meta.gain_map_min[0] || meta.gain_map_min[2] != meta.gain_map_min[0] ||
        meta.gain_map_max[1] != meta.gain_map_max[0] || meta.gain_map_max[2] != meta.gain_map_max[0] ||
        meta.gamma[1] != meta.gamma[0] || meta.gamma[2] != meta.gamma[0] ||
        meta.offset_sdr[1] != meta.offset_sdr[0] || meta.offset_sdr[2] != meta.offset_sdr[0] ||
        meta.offset_hdr[1] != meta.offset_hdr[0] || meta.offset_hdr[2] != meta.offset_hdr[0];
    const size_t channels = is_multichannel ? 3u : 1u;

    const double base_headroom = meta.base_rendition_is_hdr ? meta.hdr_capacity_max : meta.hdr_capacity_min;
    const double alt_headroom = meta.base_rendition_is_hdr ? meta.hdr_capacity_min : meta.hdr_capacity_max;
    uint32_t base_hdr_n = 0, base_hdr_d = 0, alt_hdr_n = 0, alt_hdr_d = 0;
    if (!iso21496_detail::encode_unsigned_rational(base_headroom, base_hdr_n, base_hdr_d) ||
        !iso21496_detail::encode_unsigned_rational(alt_headroom, alt_hdr_n, alt_hdr_d)) {
        return false;
    }

    try {
        out.reserve((include_tmap_version_byte ? 1u : 0u) + 5u + 16u + channels * 40u);
        if (include_tmap_version_byte) out.push_back(0x00u);
        iso21496_detail::append_be16(out, 0u); // minimum_version
        iso21496_detail::append_be16(out, 0u); // writer_version
        uint8_t flags = 0u;
        if (is_multichannel) flags |= kIso21496FlagMultichannel;
        if (use_base_colour_space) flags |= kIso21496FlagUseBaseColourSpace;
        if (meta.base_rendition_is_hdr) flags |= kIso21496FlagBackwardDirection;
        out.push_back(flags);

        iso21496_detail::append_be32(out, base_hdr_n);
        iso21496_detail::append_be32(out, base_hdr_d);
        iso21496_detail::append_be32(out, alt_hdr_n);
        iso21496_detail::append_be32(out, alt_hdr_d);

        for (size_t c = 0; c < channels; ++c) {
            if (!std::isfinite(meta.gain_map_min[c]) || !std::isfinite(meta.gain_map_max[c]) ||
                !std::isfinite(meta.gamma[c]) || !std::isfinite(meta.offset_sdr[c]) ||
                !std::isfinite(meta.offset_hdr[c]) ||
                meta.gain_map_min[c] > meta.gain_map_max[c] || meta.gamma[c] <= 0.0 ||
                meta.offset_sdr[c] < 0.0 || meta.offset_hdr[c] < 0.0) {
                out.clear();
                return false;
            }
            int32_t min_n = 0, max_n = 0, base_off_n = 0, alt_off_n = 0;
            uint32_t min_d = 0, max_d = 0, gamma_n = 0, gamma_d = 0, base_off_d = 0, alt_off_d = 0;
            const double base_off = meta.base_rendition_is_hdr ? meta.offset_hdr[c] : meta.offset_sdr[c];
            const double alt_off = meta.base_rendition_is_hdr ? meta.offset_sdr[c] : meta.offset_hdr[c];
            if (!iso21496_detail::encode_signed_rational(meta.gain_map_min[c], min_n, min_d) ||
                !iso21496_detail::encode_signed_rational(meta.gain_map_max[c], max_n, max_d) ||
                !iso21496_detail::encode_unsigned_rational(meta.gamma[c], gamma_n, gamma_d) ||
                gamma_n == 0u ||
                !iso21496_detail::encode_signed_rational(base_off, base_off_n, base_off_d) ||
                !iso21496_detail::encode_signed_rational(alt_off, alt_off_n, alt_off_d)) {
                out.clear();
                return false;
            }
            iso21496_detail::append_be_i32(out, min_n);
            iso21496_detail::append_be32(out, min_d);
            iso21496_detail::append_be_i32(out, max_n);
            iso21496_detail::append_be32(out, max_d);
            iso21496_detail::append_be32(out, gamma_n);
            iso21496_detail::append_be32(out, gamma_d);
            iso21496_detail::append_be_i32(out, base_off_n);
            iso21496_detail::append_be32(out, base_off_d);
            iso21496_detail::append_be_i32(out, alt_off_n);
            iso21496_detail::append_be32(out, alt_off_d);
        }
        return true;
    } catch (...) {
        out.clear();
        return false;
    }
}

enum class jpeg_iso21496_extract_result : uint8_t {
    absent = 0,
    version_marker_only = 1,
    payload_present = 2,
    malformed = 3
};

// Walks pre-SOS APP2 markers of a single JPEG image and extracts its ISO/IEC 21496-1 payload.
// Distinguishes a 4-byte primary version-only marker (00 00 00 00) from a full GainMap payload.
inline jpeg_iso21496_extract_result extract_jpeg_iso21496_payload(
    std::span<const uint8_t> jpeg,
    std::vector<uint8_t>& out_payload) noexcept
{
    out_payload.clear();
    if (jpeg.size() < 4 || jpeg[0] != 0xFFu || jpeg[1] != 0xD8u) {
        return jpeg_iso21496_extract_result::malformed;
    }
    try {
        lpb::memory_random_access reader{jpeg};
        uint64_t eoi_end = 0;
        bool saw_segment = false;
        bool version_only = false;
        bool malformed = false;
        const bool walked = walk_jpeg_markers(reader.view(), eoi_end, [&](const jpeg_marker_range& marker) {
            if (marker.after_scan) return true;
            if (marker.marker != 0xE2u || marker.length < kIso21496App2Signature.size()) return true;
            if (marker.payload > jpeg.size() || marker.length > jpeg.size() - marker.payload) {
                malformed = true;
                return false;
            }
            const auto seg = jpeg.subspan(static_cast<size_t>(marker.payload), static_cast<size_t>(marker.length));
            if (std::memcmp(seg.data(), kIso21496App2Signature.data(), kIso21496App2Signature.size()) != 0) {
                return true;
            }
            if (saw_segment) {
                malformed = true;
                return false;
            }
            saw_segment = true;
            const auto payload = seg.subspan(kIso21496App2Signature.size());
            if (payload.size() == 4u && payload[0] == 0u && payload[1] == 0u) {
                version_only = true;
                out_payload.assign(payload.begin(), payload.end());
                return true;
            }
            if (payload.size() < 5u) {
                malformed = true;
                return false;
            }
            out_payload.assign(payload.begin(), payload.end());
            return true;
        });
        if (!walked || malformed) {
            out_payload.clear();
            return jpeg_iso21496_extract_result::malformed;
        }
        if (!saw_segment) return jpeg_iso21496_extract_result::absent;
        return version_only
            ? jpeg_iso21496_extract_result::version_marker_only
            : jpeg_iso21496_extract_result::payload_present;
    } catch (...) {
        out_payload.clear();
        return jpeg_iso21496_extract_result::malformed;
    }
}

inline bool has_valid_jpeg_iso21496_gainmap(
    std::span<const uint8_t> jpeg,
    iso_gainmap_metadata* out_meta = nullptr) noexcept
{
    std::vector<uint8_t> payload;
    if (extract_jpeg_iso21496_payload(jpeg, payload) != jpeg_iso21496_extract_result::payload_present) {
        return false;
    }
    iso_gainmap_metadata parsed{};
    if (!parse_iso21496_payload(payload, false, parsed)) return false;
    if (out_meta) *out_meta = parsed;
    return true;
}

inline bool insert_jpeg_iso21496_app2(
    std::span<const uint8_t> jpeg,
    std::span<const uint8_t> payload,
    std::vector<uint8_t>& output) noexcept
{
    output.clear();
    if (jpeg.size() < 4 || jpeg[0] != 0xFFu || jpeg[1] != 0xD8u || payload.empty()) return false;
    {
        lpb::memory_random_access check_in{jpeg};
        uint64_t eoi = 0;
        if (!walk_jpeg_markers(check_in.view(), eoi, [](const jpeg_marker_range&) { return true; }) ||
            eoi != jpeg.size()) return false;
    }
    const size_t body_size = kIso21496App2Signature.size() + payload.size();
    if (body_size > 65533u) return false;
    try {
        output.reserve(jpeg.size() + body_size + 4u);
        output.insert(output.end(), jpeg.begin(), jpeg.begin() + 2);
        output.push_back(0xFFu);
        output.push_back(0xE2u);
        const uint16_t seg_len = static_cast<uint16_t>(body_size + 2u);
        output.push_back(static_cast<uint8_t>(seg_len >> 8));
        output.push_back(static_cast<uint8_t>(seg_len));
        output.insert(output.end(), kIso21496App2Signature.begin(), kIso21496App2Signature.end());
        output.insert(output.end(), payload.begin(), payload.end());
        output.insert(output.end(), jpeg.begin() + 2, jpeg.end());
        lpb::memory_random_access check_out{output};
        uint64_t eoi = 0;
        if (!walk_jpeg_markers(check_out.view(), eoi, [](const jpeg_marker_range&) { return true; }) ||
            eoi != output.size()) {
            output.clear();
            return false;
        }
        return true;
    } catch (...) {
        output.clear();
        return false;
    }
}

} // namespace lpb::media
