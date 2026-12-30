#include "media/video/video_internal.h"
#include "media/target_video_observation.h"

namespace lpb::media {
using namespace video_detail;

lpb_result probe_video_reader(
    lpb_context* context,
    const lpb::random_access_reader& source,
    lpb_video_item_facts* out_video_facts, uint32_t* reflection) noexcept
{
    if (reflection) *reflection = 0;
    std::memset(out_video_facts, 0, sizeof(lpb_video_item_facts));
    out_video_facts->struct_size = sizeof(lpb_video_item_facts);
    out_video_facts->is_present = 1;
    out_video_facts->file_range.offset = 0;
    out_video_facts->file_range.length = source.length;

    auto boxes = ::scan_top_level_boxes(source);
    if (boxes.empty() || boxes.back().size != source.length - boxes.back().offset) {
        set_error(context, "Video file does not contain a complete ISO-BMFF box layout.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    
    // Check ftyp for container
    bool found_ftyp = false;
    for (const auto& b : boxes) {
        if (std::memcmp(b.type, "ftyp", 4) == 0 && b.size >= 12) {
            found_ftyp = true;
            uint8_t brand[4]{};
            if (!source.read_exact(b.offset + 8, brand)) {
                set_error(context, "Cannot read ISO-BMFF ftyp brand.");
                return LPB_RESULT_INVALID_ARGUMENT;
            }
            if (std::memcmp(brand, "qt  ", 4) == 0) {
                out_video_facts->container = LPB_VIDEO_CONTAINER_MOV;
            } else {
                out_video_facts->container = LPB_VIDEO_CONTAINER_MP4;
            }
            break;
        }
    }
    if (!found_ftyp) {
        // QuickTime files sometimes omit ftyp and start with moov or mdat
        out_video_facts->container = LPB_VIDEO_CONTAINER_MOV;
    }

    // Locate and read moov box (and detect fragmented moof layout)
    const top_level_box* moov_box = nullptr;
    bool has_mdat = false;
    bool has_moof = false;
    for (const auto& b : boxes) {
        if (std::memcmp(b.type, "moov", 4) == 0) {
            moov_box = &b;
        }
        if (std::memcmp(b.type, "mdat", 4) == 0) has_mdat = true;
        if (std::memcmp(b.type, "moof", 4) == 0) has_moof = true;
    }
    if (has_moof) {
        set_error(context, "Unsupported: fragmented ISO-BMFF (moof) video streams are not supported.");
        return LPB_RESULT_UNSUPPORTED;
    }

    bool saw_video_track = false;
    char unsupported_codec_fourcc[5]{};
    if (moov_box && moov_box->size > 8 && moov_box->size <= 64 * 1024 * 1024) {
        std::vector<uint8_t> moov_data(static_cast<size_t>(moov_box->size));
        if (!source.read_exact(moov_box->offset, moov_data)) {
            set_error(context, "Cannot read the complete ISO-BMFF moov box.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }

        size_t moov_end = moov_data.size();
        if (find_child_box(moov_data, 8, moov_end, "mvex") != SIZE_MAX) {
            set_error(context, "Unsupported: fragmented ISO-BMFF (mvex) video streams are not supported.");
            return LPB_RESULT_UNSUPPORTED;
        }

        // Parse mvhd for overall duration
        size_t mvhd_pos = find_child_box(moov_data, 8, moov_end, "mvhd");
        if (mvhd_pos != SIZE_MAX && mvhd_pos + 32 <= moov_end) {
            uint8_t version = moov_data[mvhd_pos + 8];
            uint32_t timescale = 0;
            uint64_t duration = 0;

            if (version == 0) {
                timescale = (static_cast<uint32_t>(moov_data[mvhd_pos + 20]) << 24) |
                            (static_cast<uint32_t>(moov_data[mvhd_pos + 21]) << 16) |
                            (static_cast<uint32_t>(moov_data[mvhd_pos + 22]) << 8)  |
                            (static_cast<uint32_t>(moov_data[mvhd_pos + 23]));
                duration = (static_cast<uint32_t>(moov_data[mvhd_pos + 24]) << 24) |
                           (static_cast<uint32_t>(moov_data[mvhd_pos + 25]) << 16) |
                           (static_cast<uint32_t>(moov_data[mvhd_pos + 26]) << 8)  |
                           (static_cast<uint32_t>(moov_data[mvhd_pos + 27]));
            } else if (version == 1 && mvhd_pos + 40 <= moov_end) {
                timescale = (static_cast<uint32_t>(moov_data[mvhd_pos + 28]) << 24) |
                            (static_cast<uint32_t>(moov_data[mvhd_pos + 29]) << 16) |
                            (static_cast<uint32_t>(moov_data[mvhd_pos + 30]) << 8)  |
                            (static_cast<uint32_t>(moov_data[mvhd_pos + 31]));
                duration = (static_cast<uint64_t>(moov_data[mvhd_pos + 32]) << 56) |
                           (static_cast<uint64_t>(moov_data[mvhd_pos + 33]) << 48) |
                           (static_cast<uint64_t>(moov_data[mvhd_pos + 34]) << 40) |
                           (static_cast<uint64_t>(moov_data[mvhd_pos + 35]) << 32) |
                           (static_cast<uint64_t>(moov_data[mvhd_pos + 36]) << 24) |
                           (static_cast<uint64_t>(moov_data[mvhd_pos + 37]) << 16) |
                           (static_cast<uint64_t>(moov_data[mvhd_pos + 38]) << 8)  |
                           (static_cast<uint64_t>(moov_data[mvhd_pos + 39]));
            }

            if (timescale > 0) {
                out_video_facts->duration_seconds = static_cast<double>(duration) / timescale;
            }
        }

        // Loop over tracks (trak)
        size_t pos = 8;
        while (pos < moov_end) {
            size_t trak_pos = find_child_box(moov_data, pos, moov_end, "trak");
            if (trak_pos == SIZE_MAX || trak_pos + 8 > moov_end) break;

            uint32_t trak_size = (static_cast<uint32_t>(moov_data[trak_pos]) << 24) |
                                 (static_cast<uint32_t>(moov_data[trak_pos + 1]) << 16) |
                                 (static_cast<uint32_t>(moov_data[trak_pos + 2]) << 8)  |
                                 (static_cast<uint32_t>(moov_data[trak_pos + 3]));

            if (trak_size < 8) break;
            size_t trak_end = std::min(trak_pos + trak_size, moov_end);

            size_t mdia_pos = find_child_box(moov_data, trak_pos + 8, trak_end, "mdia");
            if (mdia_pos != SIZE_MAX && mdia_pos + 8 <= trak_end) {
                uint32_t mdia_size = (static_cast<uint32_t>(moov_data[mdia_pos]) << 24) |
                                     (static_cast<uint32_t>(moov_data[mdia_pos + 1]) << 16) |
                                     (static_cast<uint32_t>(moov_data[mdia_pos + 2]) << 8)  |
                                     (static_cast<uint32_t>(moov_data[mdia_pos + 3]));
                size_t mdia_end = std::min(mdia_pos + mdia_size, trak_end);

                // Structure-based hdlr handler detection
                size_t hdlr_pos = find_child_box(moov_data, mdia_pos + 8, mdia_end, "hdlr");
                if (hdlr_pos != SIZE_MAX && hdlr_pos + 20 <= mdia_end) {
                    const char* handler_type = reinterpret_cast<const char*>(moov_data.data() + hdlr_pos + 16);

                    if (std::memcmp(handler_type, "soun", 4) == 0) {
                        size_t minf_pos = find_child_box(moov_data, mdia_pos + 8, mdia_end, "minf");
                        if (minf_pos != SIZE_MAX) {
                            size_t minf_size = (static_cast<uint32_t>(moov_data[minf_pos]) << 24) |
                                               (static_cast<uint32_t>(moov_data[minf_pos + 1]) << 16) |
                                               (static_cast<uint32_t>(moov_data[minf_pos + 2]) << 8) |
                                               (static_cast<uint32_t>(moov_data[minf_pos + 3]));
                            size_t minf_end = std::min(minf_pos + minf_size, mdia_end);
                            size_t stbl_pos = find_child_box(moov_data, minf_pos + 8, minf_end, "stbl");
                            if (stbl_pos != SIZE_MAX) {
                                size_t stsd_pos = find_child_box(moov_data, stbl_pos + 8, minf_end, "stsd");
                                if (stsd_pos != SIZE_MAX) {
                                    // Verify the audio track actually contains >= 1 sample (empty 0-sample
                                    // silent audio placeholder shells on vivo/Android must not claim has_audio = 1).
                                    bool has_samples = true;
                                    size_t stsz_pos = find_child_box(moov_data, stbl_pos + 8, minf_end, "stsz");
                                    if (stsz_pos != SIZE_MAX && stsz_pos + 20 <= minf_end) {
                                        uint32_t sample_count =
                                            (static_cast<uint32_t>(moov_data[stsz_pos + 16]) << 24) |
                                            (static_cast<uint32_t>(moov_data[stsz_pos + 17]) << 16) |
                                            (static_cast<uint32_t>(moov_data[stsz_pos + 18]) << 8)  |
                                            (static_cast<uint32_t>(moov_data[stsz_pos + 19]));
                                        has_samples = sample_count > 0U;
                                    }
                                    if (has_samples) {
                                        out_video_facts->has_audio = 1;
                                    }
                                }
                            }
                        }
                    } else if (std::memcmp(handler_type, "vide", 4) == 0) {
                        if (saw_video_track) {
                            set_error(context, "Unsupported: video file contains multiple video tracks.");
                            return LPB_RESULT_UNSUPPORTED;
                        }
                        saw_video_track = true;
                        // tkhd describes track/display geometry, not coded pixel
                        // dimensions (e.g. non-square pasp scales its width).
                        const size_t tkhd_pos = find_child_box(moov_data, trak_pos + 8, trak_end, "tkhd");
                        isobmff_box_header tkhd{};
                        if (tkhd_pos == SIZE_MAX || !try_read_box_header(moov_data.data(), tkhd_pos, trak_end, tkhd) ||
                            tkhd.size < tkhd.header_size + 4U) {
                            set_error(context, "Malformed video track header."); return LPB_RESULT_INVALID_ARGUMENT;
                        }
                        const size_t tkhd_body = tkhd.start + tkhd.header_size;
                        const uint8_t tkhd_version = moov_data[tkhd_body];
                        const size_t matrix_body = tkhd_version == 0U ? 40U : tkhd_version == 1U ? 52U : 0U;
                        if (matrix_body == 0U || tkhd.size != tkhd.header_size + matrix_body + 44U) {
                            set_error(context, "Unsupported: video track header version or matrix layout."); return LPB_RESULT_UNSUPPORTED;
                        }
                        const size_t matrix = tkhd_body + matrix_body;
                        const auto matrix_value = [&](size_t index) noexcept {
                            const uint8_t* bytes = moov_data.data() + matrix + index * 4U;
                            return (static_cast<uint32_t>(bytes[0]) << 24U) | (static_cast<uint32_t>(bytes[1]) << 16U) |
                                (static_cast<uint32_t>(bytes[2]) << 8U) | static_cast<uint32_t>(bytes[3]);
                        };
                        const uint32_t matrix_a = matrix_value(0U), matrix_b = matrix_value(1U), matrix_c = matrix_value(3U), matrix_d = matrix_value(4U);
                        const auto x = matrix_value(6U), y = matrix_value(7U);
                        const uint64_t width = matrix_value(9U), height = matrix_value(10U);
                        const uint64_t normal_x = (matrix_a == 0xffff0000U ? width : 0) +
                            (matrix_c == 0xffff0000U ? height : 0);
                        const uint64_t normal_y = (matrix_b == 0xffff0000U ? width : 0) +
                            (matrix_d == 0xffff0000U ? height : 0);
                        const bool translation = (x == 0U && y == 0U) ||
                            (x == normal_x && y == normal_y);
                        const bool non_perspective = matrix_value(2U) == 0U && matrix_value(5U) == 0U &&
                            matrix_value(8U) == 0x40000000U;
                        const bool affine = non_perspective && translation;
                        // Allow orthogonal unit matrices (strict fast path) and axis-aligned
                        // scaled/translated affine matrices (common in anamorphic/editor MP4s),
                        // requiring non-degenerate scale (>= 1/256 in 16.16 fixed-point).
                        const int32_t sa = static_cast<int32_t>(matrix_a);
                        const int32_t sb = static_cast<int32_t>(matrix_b);
                        const int32_t sc = static_cast<int32_t>(matrix_c);
                        const int32_t sd = static_cast<int32_t>(matrix_d);
                        constexpr int32_t kMinScale = 0x00000100;
                        const auto pos_scale = [](int32_t v) noexcept { return v >= kMinScale; };
                        const auto neg_scale = [](int32_t v) noexcept {
                            return v <= -kMinScale && v != (std::numeric_limits<int32_t>::min)();
                        };
                        if (affine && matrix_a == 0x00010000U && matrix_b == 0U && matrix_c == 0U && matrix_d == 0x00010000U) out_video_facts->rotation_degrees = 0;
                        else if (affine && matrix_a == 0U && matrix_b == 0x00010000U && matrix_c == 0xFFFF0000U && matrix_d == 0U) out_video_facts->rotation_degrees = 90;
                        else if (affine && matrix_a == 0xFFFF0000U && matrix_b == 0U && matrix_c == 0U && matrix_d == 0xFFFF0000U) out_video_facts->rotation_degrees = 180;
                        else if (affine && matrix_a == 0U && matrix_b == 0xFFFF0000U && matrix_c == 0x00010000U && matrix_d == 0U) out_video_facts->rotation_degrees = 270;
                        else if (reflection && affine && matrix_b == 0U && matrix_c == 0U &&
                            matrix_a == 0xFFFF0000U && matrix_d == 0x00010000U) *reflection = 1;
                        else if (reflection && affine && matrix_b == 0U && matrix_c == 0U &&
                            matrix_a == 0x00010000U && matrix_d == 0xFFFF0000U) *reflection = 2;
                        else if (reflection && affine && matrix_a == 0U && matrix_d == 0U &&
                            matrix_b == 0x00010000U && matrix_c == 0x00010000U) {
                            out_video_facts->rotation_degrees = 90; *reflection = 1;
                        }
                        else if (reflection && affine && matrix_a == 0U && matrix_d == 0U &&
                            matrix_b == 0xFFFF0000U && matrix_c == 0xFFFF0000U) {
                            out_video_facts->rotation_degrees = 270; *reflection = 1;
                        }
                        else if (non_perspective && pos_scale(sa) && sb == 0 && sc == 0 && pos_scale(sd)) out_video_facts->rotation_degrees = 0;
                        else if (non_perspective && sa == 0 && pos_scale(sb) && neg_scale(sc) && sd == 0) out_video_facts->rotation_degrees = 90;
                        else if (non_perspective && neg_scale(sa) && sb == 0 && sc == 0 && neg_scale(sd)) out_video_facts->rotation_degrees = 180;
                        else if (non_perspective && sa == 0 && neg_scale(sb) && pos_scale(sc) && sd == 0) out_video_facts->rotation_degrees = 270;
                        else if (reflection && non_perspective && neg_scale(sa) && sb == 0 && sc == 0 && pos_scale(sd)) {
                            out_video_facts->rotation_degrees = 0; *reflection = 1;
                        }
                        else if (reflection && non_perspective && pos_scale(sa) && sb == 0 && sc == 0 && neg_scale(sd)) {
                            out_video_facts->rotation_degrees = 0; *reflection = 2;
                        }
                        else if (reflection && non_perspective && sa == 0 && pos_scale(sb) && pos_scale(sc) && sd == 0) {
                            out_video_facts->rotation_degrees = 90; *reflection = 1;
                        }
                        else if (reflection && non_perspective && sa == 0 && neg_scale(sb) && neg_scale(sc) && sd == 0) {
                            out_video_facts->rotation_degrees = 270; *reflection = 1;
                        }
                        else {
                            set_error(context, "Unsupported: video track matrix is not a supported rotation or reflection."); return LPB_RESULT_UNSUPPORTED;
                        }

                        // Parse mdhd for timescale and fallback track duration
                        size_t mdhd_pos = find_child_box(moov_data, mdia_pos + 8, mdia_end, "mdhd");
                        uint32_t track_timescale = 0;
                        uint64_t track_duration = 0;
                        if (mdhd_pos != SIZE_MAX && mdhd_pos + 28 <= mdia_end) {
                            uint8_t mdhd_ver = moov_data[mdhd_pos + 8];
                            if (mdhd_ver == 0 && mdhd_pos + 28 <= mdia_end) {
                                track_timescale = (static_cast<uint32_t>(moov_data[mdhd_pos + 20]) << 24) |
                                                  (static_cast<uint32_t>(moov_data[mdhd_pos + 21]) << 16) |
                                                  (static_cast<uint32_t>(moov_data[mdhd_pos + 22]) << 8)  |
                                                  (static_cast<uint32_t>(moov_data[mdhd_pos + 23]));
                                track_duration = (static_cast<uint32_t>(moov_data[mdhd_pos + 24]) << 24) |
                                                 (static_cast<uint32_t>(moov_data[mdhd_pos + 25]) << 16) |
                                                 (static_cast<uint32_t>(moov_data[mdhd_pos + 26]) << 8)  |
                                                 (static_cast<uint32_t>(moov_data[mdhd_pos + 27]));
                            } else if (mdhd_ver == 1 && mdhd_pos + 40 <= mdia_end) {
                                track_timescale = (static_cast<uint32_t>(moov_data[mdhd_pos + 28]) << 24) |
                                                  (static_cast<uint32_t>(moov_data[mdhd_pos + 29]) << 16) |
                                                  (static_cast<uint32_t>(moov_data[mdhd_pos + 30]) << 8)  |
                                                  (static_cast<uint32_t>(moov_data[mdhd_pos + 31]));
                                track_duration = (static_cast<uint64_t>(moov_data[mdhd_pos + 32]) << 56) |
                                                 (static_cast<uint64_t>(moov_data[mdhd_pos + 33]) << 48) |
                                                 (static_cast<uint64_t>(moov_data[mdhd_pos + 34]) << 40) |
                                                 (static_cast<uint64_t>(moov_data[mdhd_pos + 35]) << 32) |
                                                 (static_cast<uint64_t>(moov_data[mdhd_pos + 36]) << 24) |
                                                 (static_cast<uint64_t>(moov_data[mdhd_pos + 37]) << 16) |
                                                 (static_cast<uint64_t>(moov_data[mdhd_pos + 38]) << 8)  |
                                                 (static_cast<uint64_t>(moov_data[mdhd_pos + 39]));
                            }
                            if (out_video_facts->duration_seconds <= 0.0 && track_timescale > 0 && track_duration > 0) {
                                out_video_facts->duration_seconds = static_cast<double>(track_duration) / track_timescale;
                            }
                        }

                        // Parse minf -> stbl -> stsd (codec) & stts (fps)
                        size_t minf_pos = find_child_box(moov_data, mdia_pos + 8, mdia_end, "minf");
                        if (minf_pos != SIZE_MAX && minf_pos + 8 <= mdia_end) {
                            uint32_t minf_size = (static_cast<uint32_t>(moov_data[minf_pos]) << 24) |
                                                 (static_cast<uint32_t>(moov_data[minf_pos + 1]) << 16) |
                                                 (static_cast<uint32_t>(moov_data[minf_pos + 2]) << 8)  |
                                                 (static_cast<uint32_t>(moov_data[minf_pos + 3]));
                            size_t minf_end = std::min(minf_pos + minf_size, mdia_end);

                            size_t stbl_pos = find_child_box(moov_data, minf_pos + 8, minf_end, "stbl");
                            if (stbl_pos != SIZE_MAX && stbl_pos + 8 <= minf_end) {
                                uint32_t stbl_size = (static_cast<uint32_t>(moov_data[stbl_pos]) << 24) |
                                                     (static_cast<uint32_t>(moov_data[stbl_pos + 1]) << 16) |
                                                     (static_cast<uint32_t>(moov_data[stbl_pos + 2]) << 8)  |
                                                     (static_cast<uint32_t>(moov_data[stbl_pos + 3]));
                                size_t stbl_end = std::min(stbl_pos + stbl_size, minf_end);

                                // Read coded dimensions from the unique visual
                                // sample entry, independently of tkhd display size.
                                const size_t stsd_pos = find_child_box(moov_data, stbl_pos + 8, stbl_end, "stsd");
                                isobmff_box_header stsd{}, entry{};
                                if (stsd_pos == SIZE_MAX || !try_read_box_header(moov_data.data(), stsd_pos, stbl_end, stsd) ||
                                    stsd.size < stsd.header_size + 8U) {
                                    set_error(context, "Malformed video sample description."); return LPB_RESULT_INVALID_ARGUMENT;
                                }
                                const size_t stsd_body = stsd.start + stsd.header_size;
                                const uint8_t* description_count_bytes = moov_data.data() + stsd_body + 4U;
                                const uint32_t description_count = (static_cast<uint32_t>(description_count_bytes[0]) << 24U) |
                                    (static_cast<uint32_t>(description_count_bytes[1]) << 16U) | (static_cast<uint32_t>(description_count_bytes[2]) << 8U) | description_count_bytes[3];
                                if (description_count > 1U) {
                                    size_t walk = stsd_body + 8U;
                                    const size_t stsd_end = stsd.start + stsd.size;
                                    uint32_t valid_entries = 0U;
                                    while (walk < stsd_end && valid_entries < description_count) {
                                        isobmff_box_header sub{};
                                        if (!try_read_box_header(moov_data.data(), walk, stsd_end, sub) ||
                                            sub.size < sub.header_size + 78U) break;
                                        walk += sub.size;
                                        ++valid_entries;
                                    }
                                    if (valid_entries == description_count && walk == stsd_end) {
                                        set_error(context, "Unsupported: video track declares multiple sample descriptions (stsd entries); only single-description tracks are supported.");
                                        return LPB_RESULT_UNSUPPORTED;
                                    }
                                    set_error(context, "Malformed video sample description table.");
                                    return LPB_RESULT_INVALID_ARGUMENT;
                                }
                                if (description_count != 1U || !try_read_box_header(moov_data.data(), stsd_body + 8U, stsd.start + stsd.size, entry) ||
                                    entry.start + entry.size != stsd.start + stsd.size || entry.size < entry.header_size + 78U) {
                                    set_error(context, "Malformed video sample description."); return LPB_RESULT_INVALID_ARGUMENT;
                                }
                                const char* format = reinterpret_cast<const char*>(moov_data.data() + entry.start + 4U);
                                if (std::memcmp(format, "avc1", 4U) == 0 || std::memcmp(format, "avc3", 4U) == 0)
                                    out_video_facts->codec = LPB_VIDEO_CODEC_H264;
                                else if (std::memcmp(format, "hvc1", 4U) == 0 || std::memcmp(format, "hev1", 4U) == 0)
                                    out_video_facts->codec = LPB_VIDEO_CODEC_HEVC;
                                else {
                                    for (size_t fi = 0U; fi < 4U; ++fi) {
                                        const unsigned char ch = static_cast<unsigned char>(format[fi]);
                                        unsupported_codec_fourcc[fi] = (ch >= 0x20U && ch <= 0x7eU) ? static_cast<char>(ch) : '?';
                                    }
                                    unsupported_codec_fourcc[4] = '\0';
                                }
                                const size_t dimensions = entry.start + entry.header_size + 24U;
                                out_video_facts->width = (static_cast<uint32_t>(moov_data[dimensions]) << 8U) | moov_data[dimensions + 1U];
                                out_video_facts->height = (static_cast<uint32_t>(moov_data[dimensions + 2U]) << 8U) | moov_data[dimensions + 3U];
                                if (out_video_facts->width == 0U || out_video_facts->height == 0U) {
                                    set_error(context, "Malformed coded video dimensions."); return LPB_RESULT_INVALID_ARGUMENT;
                                }

                                // stts fps inspection
                                size_t stts_pos = find_child_box(moov_data, stbl_pos + 8, stbl_end, "stts");
                                if (stts_pos != SIZE_MAX && stts_pos + 16 <= stbl_end && track_timescale > 0) {
                                    uint32_t entry_count = (static_cast<uint32_t>(moov_data[stts_pos + 12]) << 24) |
                                                           (static_cast<uint32_t>(moov_data[stts_pos + 13]) << 16) |
                                                           (static_cast<uint32_t>(moov_data[stts_pos + 14]) << 8)  |
                                                           (static_cast<uint32_t>(moov_data[stts_pos + 15]));
                                    if (entry_count == 1 && stts_pos + 24 <= stbl_end) {
                                        uint32_t s_count = (static_cast<uint32_t>(moov_data[stts_pos + 16]) << 24) |
                                                           (static_cast<uint32_t>(moov_data[stts_pos + 17]) << 16) |
                                                           (static_cast<uint32_t>(moov_data[stts_pos + 18]) << 8)  |
                                                           (static_cast<uint32_t>(moov_data[stts_pos + 19]));
                                        uint32_t sample_delta = (static_cast<uint32_t>(moov_data[stts_pos + 20]) << 24) |
                                                                (static_cast<uint32_t>(moov_data[stts_pos + 21]) << 16) |
                                                                (static_cast<uint32_t>(moov_data[stts_pos + 22]) << 8)  |
                                                                (static_cast<uint32_t>(moov_data[stts_pos + 23]));
                                        if (sample_delta > 0) {
                                            out_video_facts->fps = static_cast<double>(track_timescale) / sample_delta;
                                            if (out_video_facts->duration_seconds <= 0.0 && s_count > 0) {
                                                out_video_facts->duration_seconds = (static_cast<double>(s_count) * sample_delta) / track_timescale;
                                            }
                                        }
                                    } else if (entry_count > 1) {
                                        uint64_t total_samples = 0;
                                        uint64_t total_duration = 0;
                                        for (uint32_t i = 0; i < entry_count; ++i) {
                                            size_t entry_offset = stts_pos + 16 + static_cast<size_t>(i) * 8;
                                            if (entry_offset + 8 > stbl_end) break;
                                            uint32_t s_count = (static_cast<uint32_t>(moov_data[entry_offset]) << 24) |
                                                               (static_cast<uint32_t>(moov_data[entry_offset + 1]) << 16) |
                                                               (static_cast<uint32_t>(moov_data[entry_offset + 2]) << 8)  |
                                                               (static_cast<uint32_t>(moov_data[entry_offset + 3]));
                                            uint32_t s_delta = (static_cast<uint32_t>(moov_data[entry_offset + 4]) << 24) |
                                                               (static_cast<uint32_t>(moov_data[entry_offset + 5]) << 16) |
                                                               (static_cast<uint32_t>(moov_data[entry_offset + 6]) << 8)  |
                                                               (static_cast<uint32_t>(moov_data[entry_offset + 7]));
                                            total_samples += s_count;
                                            total_duration += static_cast<uint64_t>(s_count) * s_delta;
                                        }
                                        if (total_duration > 0) {
                                            out_video_facts->fps = static_cast<double>(total_samples * track_timescale) / total_duration;
                                            if (out_video_facts->duration_seconds <= 0.0) {
                                                out_video_facts->duration_seconds = static_cast<double>(total_duration) / track_timescale;
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }

            pos = trak_end;
        }
    }

    if (moov_box != nullptr && has_mdat && saw_video_track &&
        out_video_facts->codec == LPB_VIDEO_CODEC_UNKNOWN &&
        unsupported_codec_fourcc[0] != '\0' &&
        out_video_facts->width > 0 && out_video_facts->height > 0 &&
        out_video_facts->duration_seconds > 0 && out_video_facts->fps > 0) {
        const char* codec_label = nullptr;
        if (std::strcmp(unsupported_codec_fourcc, "av01") == 0) codec_label = "AV1";
        else if (std::strcmp(unsupported_codec_fourcc, "vp09") == 0) codec_label = "VP9";
        else if (std::strcmp(unsupported_codec_fourcc, "vp08") == 0) codec_label = "VP8";
        else if (std::strcmp(unsupported_codec_fourcc, "mp4v") == 0) codec_label = "MPEG-4 Part 2";
        else if (std::strcmp(unsupported_codec_fourcc, "dvh1") == 0 || std::strcmp(unsupported_codec_fourcc, "dvhe") == 0) codec_label = "Dolby Vision";
        char message[256]{};
        if (codec_label != nullptr) {
            std::snprintf(message, sizeof(message),
                "Unsupported: video codec '%s' (%s) is not supported; only H.264 and HEVC video streams are supported.",
                unsupported_codec_fourcc, codec_label);
        } else {
            std::snprintf(message, sizeof(message),
                "Unsupported: video codec '%s' is not supported; only H.264 and HEVC video streams are supported.",
                unsupported_codec_fourcc);
        }
        set_error(context, message);
        return LPB_RESULT_UNSUPPORTED;
    }

    const bool has_video_track = out_video_facts->codec != LPB_VIDEO_CODEC_UNKNOWN &&
        out_video_facts->width > 0 && out_video_facts->height > 0;
    if (moov_box == nullptr || !has_mdat || !has_video_track ||
        out_video_facts->duration_seconds <= 0 || out_video_facts->fps <= 0) {
        set_error(context, "Video probe could not establish a complete video stream (moov/mdat, codec, dimensions, duration, or frame rate missing).");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    return LPB_RESULT_OK;
}


lpb_result probe_video_display_geometry(lpb_context* context, const char* path, uint32_t* edges) noexcept
{
    if(!context || !path || !edges) return LPB_RESULT_INVALID_ARGUMENT;
    std::fill(edges,edges+5,0u);
    windows_readonly_source file;
    std::vector<uint8_t> metadata;
    std::vector<isobmff_media_data_range> ranges;
    video_display_geometry geometry;
    if(!file.open(utf8_to_path(path)) ||
        (!read_metadata_bytes(file.reader(),metadata,ranges) && !read_moov_display_metadata_bytes(file.reader(),metadata)) ||
        !inspect_video_display_geometry(metadata,geometry)) {
        set_error(context,"DisplayGeometry: the declared video aperture cannot be interpreted safely.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    edges[0]=geometry.has_aperture?1u:0u;edges[1]=geometry.top;edges[2]=geometry.bottom;
    edges[3]=geometry.left;edges[4]=geometry.right;
    return LPB_RESULT_OK;
}

lpb_result probe_video_target_normalization(lpb_context* context, const char* path,
    int32_t require_mp4_ftyp, int32_t* out_needs_normalization) noexcept
{
    if (!context || !path || !out_needs_normalization) return LPB_RESULT_INVALID_ARGUMENT;
    *out_needs_normalization = 0;
    windows_readonly_source file;
    if (!file.open(utf8_to_path(path))) {
        set_error(context, "Cannot open video file for target container compatibility check.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
    target_video_observation obs{};
    target_video_diagnostic diag{};
    const bool ok = observe_target_video(file.reader(), require_mp4_ftyp != 0, obs, diag);
    if (!ok && diag.failure == target_video_failure::io) {
        set_error(context, diag.reason.empty() ? "Video target compatibility check failed to read file." : diag.reason.c_str());
        return LPB_RESULT_INTERNAL_ERROR;
    }
    *out_needs_normalization = (!ok && diag.failure != target_video_failure::source_binding) ? 1 : 0;
    return LPB_RESULT_OK;
}

lpb_result probe_video_file(
    lpb_context* context,
    const char* video_path,
    lpb_video_item_facts* out_video_facts, uint32_t* reflection) noexcept
{
    if (!video_path || !out_video_facts) {
        set_error(context, "Invalid arguments for video probe.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    if (out_video_facts->struct_size < sizeof(lpb_video_item_facts)) {
        set_error(context, "out_video_facts struct_size is invalid.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    auto p_vid = utf8_to_path(video_path);
    windows_readonly_source file;
    if (!file.open(p_vid)) {
        set_error(context, "Cannot open video file for probing.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    if (file.size() < 16) {
        set_error(context, "Video file too small.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    return probe_video_reader(context, file.reader(), out_video_facts, reflection);
}

} // namespace lpb::media
