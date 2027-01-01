#include "livephotobox_native.h"
#include "containers/inline_transform_metadata.h"
#include "containers/isobmff.h"
#include "containers/isobmff_mebx_transplant.h"
#include "binary/portable_io.h"
#include <algorithm>
#include <array>
#include <cstdint>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <iostream>
#include <stdexcept>
#include <string>
#include <string_view>
#include <vector>

void require_impl(bool cond, int line, const char* expr) {
    if (!cond) throw std::runtime_error(std::string("FAIL line ") + std::to_string(line) + ": " + expr);
}
#define REQUIRE(cond) require_impl(static_cast<bool>(cond), __LINE__, #cond)

namespace {
using bytes = std::vector<uint8_t>;

void put32(uint8_t* p, uint32_t value) noexcept {
    p[0] = static_cast<uint8_t>((value >> 24U) & 0xFFU);
    p[1] = static_cast<uint8_t>((value >> 16U) & 0xFFU);
    p[2] = static_cast<uint8_t>((value >> 8U) & 0xFFU);
    p[3] = static_cast<uint8_t>(value & 0xFFU);
}

uint32_t get32(const bytes& b, size_t offset) noexcept {
    return (static_cast<uint32_t>(b[offset]) << 24U) |
        (static_cast<uint32_t>(b[offset + 1U]) << 16U) |
        (static_cast<uint32_t>(b[offset + 2U]) << 8U) |
        static_cast<uint32_t>(b[offset + 3U]);
}

uint64_t get64(const bytes& b, size_t offset) noexcept {
    return (static_cast<uint64_t>(get32(b, offset)) << 32U) | get32(b, offset + 4U);
}

void push32(bytes& b, uint32_t v) {
    b.push_back(static_cast<uint8_t>((v >> 24U) & 0xFFU));
    b.push_back(static_cast<uint8_t>((v >> 16U) & 0xFFU));
    b.push_back(static_cast<uint8_t>((v >> 8U) & 0xFFU));
    b.push_back(static_cast<uint8_t>(v & 0xFFU));
}

void push64(bytes& b, uint64_t v) {
    push32(b, static_cast<uint32_t>(v >> 32U));
    push32(b, static_cast<uint32_t>(v & 0xFFFFFFFFU));
}

void append(bytes& dst, const bytes& src) {
    dst.insert(dst.end(), src.begin(), src.end());
}

bytes words(std::initializer_list<uint32_t> values) {
    bytes out;
    out.reserve(values.size() * 4U);
    for (const uint32_t v : values) push32(out, v);
    return out;
}

bytes make_box(const char type[4], const bytes& body) {
    bytes out;
    out.reserve(8U + body.size());
    push32(out, static_cast<uint32_t>(8U + body.size()));
    out.insert(out.end(), type, type + 4);
    append(out, body);
    return out;
}

bytes join(std::initializer_list<bytes> parts) {
    bytes out;
    for (const auto& p : parts) append(out, p);
    return out;
}

bool contains_ascii(const bytes& haystack, std::string_view needle) noexcept {
    if (needle.empty() || haystack.size() < needle.size()) return false;
    const auto it = std::search(haystack.begin(), haystack.end(),
        reinterpret_cast<const uint8_t*>(needle.data()),
        reinterpret_cast<const uint8_t*>(needle.data()) + needle.size());
    return it != haystack.end();
}

size_t find_child_box_offset(const bytes& b, size_t start, size_t end, const char type[4], bool required = true) {
    for (size_t p = start; p < end;) {
        isobmff_box_header h{};
        REQUIRE(try_read_box_header(b.data(), p, end, h));
        if (std::memcmp(b.data() + p + 4U, type, 4U) == 0) return p;
        p += h.size;
    }
    if (required) throw std::runtime_error(std::string("Missing child box: ") + std::string(type, 4));
    return b.size();
}

std::vector<std::string> collect_track_handlers(const bytes& file_bytes) {
    std::vector<std::string> handlers;
    const size_t moov = find_child_box_offset(file_bytes, 0U, file_bytes.size(), "moov");
    const size_t moov_end = moov + get32(file_bytes, moov);
    for (size_t p = moov + 8U; p < moov_end;) {
        isobmff_box_header h{};
        REQUIRE(try_read_box_header(file_bytes.data(), p, moov_end, h));
        if (std::memcmp(file_bytes.data() + p + 4U, "trak", 4U) == 0) {
            const size_t mdia = find_child_box_offset(file_bytes, p + h.header_size, p + h.size, "mdia");
            const size_t hdlr = find_child_box_offset(file_bytes, mdia + 8U, mdia + get32(file_bytes, mdia), "hdlr");
            handlers.emplace_back(reinterpret_cast<const char*>(file_bytes.data() + hdlr + 16U), 4U);
        }
        p += h.size;
    }
    return handlers;
}

std::vector<uint32_t> collect_track_hdlr_predefined(const bytes& file_bytes) {
    std::vector<uint32_t> predefined;
    const size_t moov = find_child_box_offset(file_bytes, 0U, file_bytes.size(), "moov");
    const size_t moov_end = moov + get32(file_bytes, moov);
    for (size_t p = moov + 8U; p < moov_end;) {
        isobmff_box_header h{};
        REQUIRE(try_read_box_header(file_bytes.data(), p, moov_end, h));
        if (std::memcmp(file_bytes.data() + p + 4U, "trak", 4U) == 0) {
            const size_t mdia = find_child_box_offset(file_bytes, p + h.header_size, p + h.size, "mdia");
            const size_t hdlr = find_child_box_offset(file_bytes, mdia + 8U, mdia + get32(file_bytes, mdia), "hdlr");
            predefined.push_back(get32(file_bytes, hdlr + 12U));
        }
        p += h.size;
    }
    return predefined;
}

bool any_track_has_box(const bytes& file_bytes, const char type[4]) {
    const size_t moov = find_child_box_offset(file_bytes, 0U, file_bytes.size(), "moov");
    const size_t moov_end = moov + get32(file_bytes, moov);
    for (size_t p = moov + 8U; p < moov_end;) {
        isobmff_box_header h{};
        REQUIRE(try_read_box_header(file_bytes.data(), p, moov_end, h));
        if (std::memcmp(file_bytes.data() + p + 4U, "trak", 4U) == 0) {
            if (find_child_box_offset(file_bytes, p + h.header_size, p + h.size, type, false) < file_bytes.size()) {
                return true;
            }
        }
        p += h.size;
    }
    return false;
}

bool any_minf_has_hdlr(const bytes& file_bytes) {
    const size_t moov = find_child_box_offset(file_bytes, 0U, file_bytes.size(), "moov");
    const size_t moov_end = moov + get32(file_bytes, moov);
    for (size_t p = moov + 8U; p < moov_end;) {
        isobmff_box_header h{};
        REQUIRE(try_read_box_header(file_bytes.data(), p, moov_end, h));
        if (std::memcmp(file_bytes.data() + p + 4U, "trak", 4U) == 0) {
            const size_t mdia = find_child_box_offset(file_bytes, p + h.header_size, p + h.size, "mdia");
            const size_t minf = find_child_box_offset(file_bytes, mdia + 8U, mdia + get32(file_bytes, mdia), "minf");
            if (find_child_box_offset(file_bytes, minf + 8U, minf + get32(file_bytes, minf), "hdlr", false) < file_bytes.size()) {
                return true;
            }
        }
        p += h.size;
    }
    return false;
}

// ============================================================================
// Task 1: OPPO Reno17 7-key moov/lpex v1 validation
// ============================================================================
void test_oppo_reno17_lpex_v1() {
    using lpb::media::copy_inline_transform_metadata;

    // Exact real OPPO Reno17 7-key v1 lpex payload.
    constexpr std::string_view reno17_7key =
        "LivePhotoExtension{\"coverFramePts\":333850,\"desc\":\"OppoMotionVideoExt\","
        "\"matrixCount\":0,\"photoCropFactor\":0.0,\"subVideoScaleFactor\":1.0,"
        "\"version\":1,\"videoOrientation\":0}";
    REQUIRE(copy_inline_transform_metadata(reno17_7key));

    // Full 11-key v1 payload (with optional EIS/rect/size keys).
    constexpr std::string_view full_11key =
        "LivePhotoExtension{\"coverFramePts\":333850,\"desc\":\"OppoMotionVideoExt\","
        "\"matrixCount\":0,\"photoCropFactor\":0.0,\"photoCropRect\":[0,0,1080,1920],"
        "\"photoEisCropFactor\":[1.0,1.0],\"photoEisMatrix\":[1,0,0,0,1,0,0,0,1],"
        "\"subVideoScaleFactor\":1.0,\"version\":1,\"videoOrientation\":90,\"videoSize\":[1080,1920]}";
    REQUIRE(copy_inline_transform_metadata(full_11key));

    // Partial optional subset (7 core keys + valid videoSize).
    constexpr std::string_view partial_8key =
        "LivePhotoExtension{\"coverFramePts\":1000,\"desc\":\"OppoMotionVideoExt\","
        "\"matrixCount\":0,\"photoCropFactor\":0.0,\"subVideoScaleFactor\":1.0,"
        "\"version\":1,\"videoOrientation\":270,\"videoSize\":[1440,1920]}";
    REQUIRE(copy_inline_transform_metadata(partial_8key));

    // Missing core required keys must be rejected.
    REQUIRE(!copy_inline_transform_metadata(
        "LivePhotoExtension{\"desc\":\"OppoMotionVideoExt\",\"matrixCount\":0,"
        "\"photoCropFactor\":0.0,\"subVideoScaleFactor\":1.0,\"version\":1,\"videoOrientation\":0}"));
    REQUIRE(!copy_inline_transform_metadata(
        "LivePhotoExtension{\"coverFramePts\":333850,\"desc\":\"OppoMotionVideoExt\","
        "\"matrixCount\":0,\"photoCropFactor\":0.0,\"subVideoScaleFactor\":1.0,\"videoOrientation\":0}"));
    REQUIRE(!copy_inline_transform_metadata(
        "LivePhotoExtension{\"coverFramePts\":333850,\"desc\":\"OppoMotionVideoExt\","
        "\"matrixCount\":0,\"photoCropFactor\":0.0,\"version\":1,\"videoOrientation\":0}"));

    // Unknown key, duplicate key, and trailing bytes must be rejected.
    REQUIRE(!copy_inline_transform_metadata(
        "LivePhotoExtension{\"coverFramePts\":333850,\"desc\":\"OppoMotionVideoExt\","
        "\"matrixCount\":0,\"photoCropFactor\":0.0,\"subVideoScaleFactor\":1.0,"
        "\"version\":1,\"videoOrientation\":0,\"unknownKey\":1}"));
    REQUIRE(!copy_inline_transform_metadata(
        "LivePhotoExtension{\"coverFramePts\":333850,\"desc\":\"OppoMotionVideoExt\","
        "\"matrixCount\":0,\"photoCropFactor\":0.0,\"subVideoScaleFactor\":1.0,"
        "\"version\":1,\"version\":1,\"videoOrientation\":0}"));
    REQUIRE(!copy_inline_transform_metadata(
        "LivePhotoExtension{\"coverFramePts\":333850,\"desc\":\"OppoMotionVideoExt\","
        "\"matrixCount\":0,\"photoCropFactor\":0.0,\"subVideoScaleFactor\":1.0,"
        "\"version\":1,\"videoOrientation\":0}X"));

    // Malformed optional keys when present must still be rejected.
    REQUIRE(!copy_inline_transform_metadata(
        "LivePhotoExtension{\"coverFramePts\":333850,\"desc\":\"OppoMotionVideoExt\","
        "\"matrixCount\":0,\"photoCropFactor\":0.0,\"photoEisMatrix\":[0,0,0,0,0,0,0,0,0],"
        "\"subVideoScaleFactor\":1.0,\"version\":1,\"videoOrientation\":0}"));
    REQUIRE(!copy_inline_transform_metadata(
        "LivePhotoExtension{\"coverFramePts\":333850,\"desc\":\"OppoMotionVideoExt\","
        "\"matrixCount\":0,\"photoCropFactor\":0.0,\"photoCropRect\":[-1,0,1080,1920],"
        "\"subVideoScaleFactor\":1.0,\"version\":1,\"videoOrientation\":0}"));
    REQUIRE(!copy_inline_transform_metadata(
        "LivePhotoExtension{\"coverFramePts\":333850,\"desc\":\"OppoMotionVideoExt\","
        "\"matrixCount\":0,\"photoCropFactor\":0.0,\"videoSize\":[0,1080],"
        "\"subVideoScaleFactor\":1.0,\"version\":1,\"videoOrientation\":0}"));
    REQUIRE(!copy_inline_transform_metadata(
        "LivePhotoExtension{\"coverFramePts\":333850,\"desc\":\"OppoMotionVideoExt\","
        "\"matrixCount\":1,\"photoCropFactor\":0.0,\"subVideoScaleFactor\":1.0,"
        "\"version\":1,\"videoOrientation\":0}"));
    REQUIRE(!copy_inline_transform_metadata(
        "LivePhotoExtension{\"coverFramePts\":333850,\"desc\":\"OppoMotionVideoExt\","
        "\"matrixCount\":0,\"photoCropFactor\":0.0,\"subVideoScaleFactor\":1.0,"
        "\"version\":1,\"videoOrientation\":45}"));
}

// ============================================================================
// Task 2: MP4 strips auxv + QuickTime scaffolding; MOV preserves auxv + tapt
// ============================================================================
bytes make_mdta_meta(std::initializer_list<std::pair<std::string_view, std::string_view>> kv, bool full_box) {
    bytes hdlr_body(24U, 0U);
    std::memcpy(hdlr_body.data() + 8U, "mdta", 4U);
    bytes keys_body(8U, 0U);
    put32(keys_body.data() + 4U, static_cast<uint32_t>(kv.size()));
    bytes ilst_body;
    uint32_t idx = 1U;
    for (const auto& [k, v] : kv) {
        append(keys_body, make_box("mdta", bytes(k.begin(), k.end())));
        bytes data_body(8U, 0U);
        put32(data_body.data(), 1U); // UTF-8 string
        data_body.insert(data_body.end(), v.begin(), v.end());
        bytes data_box = make_box("data", data_body);
        bytes item;
        push32(item, static_cast<uint32_t>(8U + data_box.size()));
        push32(item, idx++);
        append(item, data_box);
        append(ilst_body, item);
    }
    bytes meta_body(full_box ? 4U : 0U, 0U);
    append(meta_body, make_box("hdlr", hdlr_body));
    append(meta_body, make_box("keys", keys_body));
    append(meta_body, make_box("ilst", ilst_body));
    return make_box("meta", meta_body);
}

bytes make_tapt_box() {
    bytes entry(12U, 0U);
    put32(entry.data() + 4U, 1920U << 16U);
    put32(entry.data() + 8U, 1080U << 16U);
    return make_box("tapt", join({make_box("clef", entry), make_box("prof", entry), make_box("enof", entry)}));
}

bytes make_track_box(
    uint32_t track_id,
    const char handler[4],
    const char codec[4],
    uint32_t movie_scale,
    uint32_t media_scale,
    const std::vector<uint32_t>& sample_deltas,
    bool quicktime_style,
    bool add_tapt,
    bool add_qt_minf_hdlr,
    uint32_t vmap_ref_track_id,
    uint32_t mdat_offset_placeholder)
{
    uint64_t total_media_dur = 0U;
    for (const uint32_t d : sample_deltas) total_media_dur += d;
    const uint32_t track_movie_dur = static_cast<uint32_t>((total_media_dur * movie_scale + media_scale - 1U) / media_scale);

    bytes tkhd(84U, 0U);
    put32(tkhd.data(), 3U);
    put32(tkhd.data() + 12U, track_id);
    put32(tkhd.data() + 20U, track_movie_dur);
    put32(tkhd.data() + 40U, 0x00010000U);
    put32(tkhd.data() + 56U, 0x00010000U);
    put32(tkhd.data() + 72U, 0x40000000U);
    put32(tkhd.data() + 76U, 16U << 16U);
    put32(tkhd.data() + 80U, 16U << 16U);

    bytes mdhd(24U, 0U);
    put32(mdhd.data() + 12U, media_scale);
    put32(mdhd.data() + 16U, static_cast<uint32_t>(total_media_dur));

    bytes hdlr(24U, 0U);
    if (quicktime_style) std::memcpy(hdlr.data() + 4U, "mhlr", 4U);
    std::memcpy(hdlr.data() + 8U, handler, 4U);
    if (quicktime_style) {
        hdlr.insert(hdlr.end(), {5U, 'V', 'i', 'd', 'e', 'o'});
    } else {
        hdlr.insert(hdlr.end(), {'V', 'i', 'd', 'e', 'o', 0U});
    }

    bytes stts = words({0U, static_cast<uint32_t>(sample_deltas.size())});
    for (const uint32_t d : sample_deltas) {
        push32(stts, 1U);
        push32(stts, d);
    }
    bytes stsd_entry_body(78U, 0U);
    stsd_entry_body[7] = 1U;
    stsd_entry_body[25] = 16U;
    stsd_entry_body[27] = 16U;
    stsd_entry_body[29] = 72U;
    stsd_entry_body[33] = 72U;
    stsd_entry_body[41] = 1U;
    stsd_entry_body[75] = 24U;
    stsd_entry_body[76] = 0xFFU;
    stsd_entry_body[77] = 0xFFU;
    bytes stsd = make_box("stsd", join({words({0U, 1U}), make_box(codec, stsd_entry_body)}));
    bytes stbl = make_box("stbl", join({
        stsd,
        make_box("stts", stts),
        make_box("stsc", words({0U, 1U, 1U, static_cast<uint32_t>(sample_deltas.size()), 1U})),
        make_box("stsz", words({0U, 4U, static_cast<uint32_t>(sample_deltas.size())})),
        make_box("stco", words({0U, 1U, mdat_offset_placeholder}))
    }));

    bytes vmhd(12U, 0U);
    vmhd[3] = 1U;
    bytes url_body(4U, 0U);
    url_body[3] = 1U;
    bytes dref_body = join({words({0U, 1U}), make_box("url ", url_body)});
    bytes dinf = make_box("dinf", make_box("dref", dref_body));

    bytes minf_body = join({make_box("vmhd", vmhd), dinf});
    if (add_qt_minf_hdlr) {
        bytes dh(24U, 0U);
        std::memcpy(dh.data() + 4U, "dhlr", 4U);
        std::memcpy(dh.data() + 8U, "alis", 4U);
        dh.insert(dh.end(), {4U, 'D', 'a', 't', 'a'});
        append(minf_body, make_box("hdlr", dh));
    }
    append(minf_body, stbl);

    bytes mdia = make_box("mdia", join({make_box("mdhd", mdhd), make_box("hdlr", hdlr), make_box("minf", minf_body)}));

    bytes trak_body = make_box("tkhd", tkhd);
    if (add_tapt) append(trak_body, make_tapt_box());
    if (vmap_ref_track_id != 0U) {
        append(trak_body, make_box("tref", make_box("vmap", words({vmap_ref_track_id}))));
    }
    append(trak_body, mdia);
    return make_box("trak", trak_body);
}

bytes build_synthetic_container(
    bool quicktime_ftyp,
    uint32_t movie_scale,
    uint32_t media_scale,
    const std::vector<uint32_t>& video_deltas,
    bool include_auxv,
    bool include_tapt,
    bool include_qt_minf_hdlr,
    bool include_apple_meta,
    const char codec[4] = "hvc1")
{
    uint64_t total_media_dur = 0U;
    for (const uint32_t d : video_deltas) total_media_dur += d;
    const uint32_t movie_dur = static_cast<uint32_t>((total_media_dur * movie_scale + media_scale - 1U) / media_scale);

    bytes ftyp = make_box("ftyp", quicktime_ftyp
        ? words({0x71742020U, 0U, 0x71742020U})
        : words({0x69736F6DU, 0x200U, 0x69736F6DU, 0x6D703431U}));

    bytes mvhd(100U, 0U);
    put32(mvhd.data() + 12U, movie_scale);
    put32(mvhd.data() + 16U, movie_dur);
    put32(mvhd.data() + 20U, 0x00010000U);
    mvhd[24] = 1U;
    put32(mvhd.data() + 36U, 0x00010000U);
    put32(mvhd.data() + 52U, 0x00010000U);
    put32(mvhd.data() + 68U, 0x40000000U);
    put32(mvhd.data() + 96U, include_auxv ? 3U : 2U);

    bytes moov_body = make_box("mvhd", mvhd);
    append(moov_body, make_track_box(1U, "vide", codec, movie_scale, media_scale, video_deltas,
        quicktime_ftyp, include_tapt, include_qt_minf_hdlr, 0U, 0U));
    const std::vector<uint32_t> aux_deltas = {media_scale / 15U};
    if (include_auxv) {
        append(moov_body, make_track_box(2U, "auxv", codec, movie_scale, media_scale, aux_deltas,
            quicktime_ftyp, false, include_qt_minf_hdlr, 1U, 0U));
    }
    if (include_apple_meta) {
        append(moov_body, make_mdta_meta({
            {"com.apple.quicktime.make", "Apple"},
            {"com.apple.quicktime.content.identifier", "CID-APPLE-TEST"},
            {"com.apple.quicktime.live-photo.auto", "1"},
            {"com.apple.quicktime.still-image-time", "0"}
        }, !quicktime_ftyp));
    }
    bytes moov = make_box("moov", moov_body);

    const size_t video_payload_bytes = video_deltas.size() * 4U;
    const size_t aux_payload_bytes = include_auxv ? aux_deltas.size() * 4U : 0U;
    bytes mdat_payload(video_payload_bytes + aux_payload_bytes, 0x5AU);
    for (size_t i = 0U; i < mdat_payload.size(); ++i) mdat_payload[i] = static_cast<uint8_t>((i * 37U + 11U) & 0xFFU);

    const uint32_t mdat_data_start = static_cast<uint32_t>(ftyp.size() + moov.size() + 8U);

    // Patch stco offsets for track 1 and optional track 2.
    size_t p = 8U;
    uint32_t track_idx = 0U;
    while (p < moov.size()) {
        isobmff_box_header h{};
        REQUIRE(try_read_box_header(moov.data(), p, moov.size(), h));
        if (std::memcmp(moov.data() + p + 4U, "trak", 4U) == 0) {
            const size_t mdia = find_child_box_offset(moov, p + 8U, p + h.size, "mdia");
            const size_t minf = find_child_box_offset(moov, mdia + 8U, mdia + get32(moov, mdia), "minf");
            const size_t stbl = find_child_box_offset(moov, minf + 8U, minf + get32(moov, minf), "stbl");
            const size_t stco = find_child_box_offset(moov, stbl + 8U, stbl + get32(moov, stbl), "stco");
            const uint32_t offset = (track_idx == 0U)
                ? mdat_data_start
                : static_cast<uint32_t>(mdat_data_start + video_payload_bytes);
            put32(moov.data() + stco + 16U, offset);
            ++track_idx;
        }
        p += h.size;
    }

    return join({ftyp, moov, make_box("mdat", mdat_payload)});
}

void test_mp4_vs_mov_auxv_and_qt_hygiene() {
    const std::vector<uint32_t> deltas = {20U, 24U, 20U};
    const bytes qt_source = build_synthetic_container(true, 600U, 600U, deltas, true, true, true, true);
    const bytes mp4_stage = build_synthetic_container(false, 1000U, 19200U, {640U, 768U, 640U}, false, false, false, false);
    const bytes mov_stage = build_synthetic_container(true, 600U, 600U, deltas, false, false, false, false);

    // 1. MP4 target: strips auxv, strips tapt, strips minf/hdlr='alis', zeros hdlr.pre_defined ('mhlr'->0),
    //    strips Apple live keys, preserves make.
    bytes mp4_out;
    REQUIRE(lpb::media::preserve_isobmff_additional_tracks(qt_source, mp4_stage, mp4_out, 0U));
    const auto mp4_handlers = collect_track_handlers(mp4_out);
    REQUIRE(mp4_handlers.size() == 1U && mp4_handlers[0] == "vide");
    const auto mp4_predef = collect_track_hdlr_predefined(mp4_out);
    REQUIRE(mp4_predef.size() == 1U && mp4_predef[0] == 0U);
    REQUIRE(!any_track_has_box(mp4_out, "tapt"));
    REQUIRE(!any_minf_has_hdlr(mp4_out));
    REQUIRE(contains_ascii(mp4_out, "com.apple.quicktime.make"));
    REQUIRE(!contains_ascii(mp4_out, "com.apple.quicktime.content.identifier"));
    REQUIRE(!contains_ascii(mp4_out, "com.apple.quicktime.live-photo.auto"));
    REQUIRE(!contains_ascii(mp4_out, "com.apple.quicktime.still-image-time"));

    // 2. MOV target: preserves auxv, tapt, and QuickTime hdlr component_type ('mhlr').
    bytes mov_out;
    REQUIRE(lpb::media::preserve_isobmff_additional_tracks(qt_source, mov_stage, mov_out, 0U));
    const auto mov_handlers = collect_track_handlers(mov_out);
    REQUIRE(mov_handlers.size() == 2U);
    REQUIRE(mov_handlers[0] == "vide" && mov_handlers[1] == "auxv");
    const auto mov_predef = collect_track_hdlr_predefined(mov_out);
    REQUIRE(mov_predef.size() == 2U && mov_predef[0] == 0x6D686C72U && mov_predef[1] == 0x6D686C72U);
    REQUIRE(any_track_has_box(mov_out, "tapt"));
    REQUIRE(contains_ascii(mov_out, "com.apple.quicktime.make"));

    // 3. strip_isobmff_mp4_quicktime_scaffolding also zeros 'mhlr' on MP4 tracks.
    bytes mp4_with_mhlr = build_synthetic_container(false, 1000U, 90000U, {3000U, 3000U, 3000U}, false, false, false, false);
    {
        const size_t moov = find_child_box_offset(mp4_with_mhlr, 0U, mp4_with_mhlr.size(), "moov");
        const size_t trak = find_child_box_offset(mp4_with_mhlr, moov + 8U, moov + get32(mp4_with_mhlr, moov), "trak");
        const size_t mdia = find_child_box_offset(mp4_with_mhlr, trak + 8U, trak + get32(mp4_with_mhlr, trak), "mdia");
        const size_t hdlr = find_child_box_offset(mp4_with_mhlr, mdia + 8U, mdia + get32(mp4_with_mhlr, mdia), "hdlr");
        std::memcpy(mp4_with_mhlr.data() + hdlr + 12U, "mhlr", 4U);
    }
    REQUIRE(collect_track_hdlr_predefined(mp4_with_mhlr)[0] == 0x6D686C72U);
    bytes mp4_mhlr_cleaned;
    bool mhlr_changed = false;
    REQUIRE(lpb::media::strip_isobmff_mp4_quicktime_scaffolding(mp4_with_mhlr, mp4_mhlr_cleaned, mhlr_changed));
    REQUIRE(mhlr_changed);
    REQUIRE(collect_track_hdlr_predefined(mp4_mhlr_cleaned)[0] == 0U);
}

// ============================================================================
// Task 2b (P1-2): Empty 12-byte ISO FullBox meta, mixed-namespace keys ('mdta' + 'itun'),
//                 and sibling ctry/lang preservation in preserve_isobmff_additional_tracks
//                 and strip_isobmff_mp4_quicktime_scaffolding
// ============================================================================
bytes make_mixed_mdta_meta_with_siblings(bool full_box, bool keep_ordinary_mdta, bool include_itun) {
    bytes hdlr_body(24U, 0U);
    std::memcpy(hdlr_body.data() + 8U, "mdta", 4U);

    struct entry_spec {
        const char ns[4];
        std::string_view key;
        std::string_view val;
    };
    std::vector<entry_spec> specs;
    specs.push_back({{'m', 'd', 't', 'a'}, "com.apple.quicktime.content.identifier", "CID-DROP"});
    if (keep_ordinary_mdta) {
        specs.push_back({{'m', 'd', 't', 'a'}, "com.apple.quicktime.make", "Apple"});
    }
    if (include_itun) {
        specs.push_back({{'i', 't', 'u', 'n'}, "com.apple.quicktime.content.identifier", "ITUN-KEEP-CID"});
        specs.push_back({{'i', 't', 'u', 'n'}, "com.example.custom", "ITUN-KEEP-CUSTOM"});
    }
    specs.push_back({{'m', 'd', 't', 'a'}, "com.apple.quicktime.live-photo.auto", "1"});

    bytes keys_body(8U, 0U);
    put32(keys_body.data() + 4U, static_cast<uint32_t>(specs.size()));
    bytes ilst_body;
    uint32_t idx = 1U;
    for (const auto& s : specs) {
        append(keys_body, make_box(s.ns, bytes(s.key.begin(), s.key.end())));
        bytes data_body(8U, 0U);
        put32(data_body.data(), 1U);
        data_body.insert(data_body.end(), s.val.begin(), s.val.end());
        bytes data_box = make_box("data", data_body);
        bytes item;
        push32(item, static_cast<uint32_t>(8U + data_box.size()));
        push32(item, idx++);
        append(item, data_box);
        append(ilst_body, item);
    }

    bytes ctry = make_box("ctry", {0U, 0U, 0U, 0U, 0U, 0U, 0U, 1U, 0U, 2U, 'U', 'S'});
    bytes lang = make_box("lang", {0U, 0U, 0U, 0U, 0U, 0U, 0U, 1U, 0U, 1U, 0x15U, 0xC7U});

    bytes meta_body(full_box ? 4U : 0U, 0U);
    append(meta_body, make_box("hdlr", hdlr_body));
    append(meta_body, ctry);
    append(meta_body, make_box("keys", keys_body));
    append(meta_body, make_box("ilst", ilst_body));
    append(meta_body, lang);
    return make_box("meta", meta_body);
}

bytes make_audio_track_box(
    uint32_t track_id,
    uint32_t movie_scale,
    uint32_t media_scale,
    const std::vector<uint32_t>& sample_deltas,
    bool quicktime_style,
    const bytes& extra_trak_child)
{
    uint64_t total_media_dur = 0U;
    for (const uint32_t d : sample_deltas) total_media_dur += d;
    const uint32_t track_movie_dur = static_cast<uint32_t>((total_media_dur * movie_scale + media_scale - 1U) / media_scale);

    bytes tkhd(84U, 0U);
    put32(tkhd.data(), 3U);
    put32(tkhd.data() + 12U, track_id);
    put32(tkhd.data() + 20U, track_movie_dur);
    tkhd[36] = 1U; // volume 1.0
    put32(tkhd.data() + 40U, 0x00010000U);
    put32(tkhd.data() + 56U, 0x00010000U);
    put32(tkhd.data() + 72U, 0x40000000U);

    bytes mdhd(24U, 0U);
    put32(mdhd.data() + 12U, media_scale);
    put32(mdhd.data() + 16U, static_cast<uint32_t>(total_media_dur));

    bytes hdlr(24U, 0U);
    if (quicktime_style) std::memcpy(hdlr.data() + 4U, "mhlr", 4U);
    std::memcpy(hdlr.data() + 8U, "soun", 4U);
    if (quicktime_style) {
        hdlr.insert(hdlr.end(), {5U, 'S', 'o', 'u', 'n', 'd'});
    } else {
        hdlr.insert(hdlr.end(), {'S', 'o', 'u', 'n', 'd', 0U});
    }

    bytes stts = words({0U, static_cast<uint32_t>(sample_deltas.size())});
    for (const uint32_t d : sample_deltas) {
        push32(stts, 1U);
        push32(stts, d);
    }
    bytes mp4a_body(28U, 0U);
    mp4a_body[7] = 1U;
    mp4a_body[17] = 2U;
    mp4a_body[19] = 16U;
    put32(mp4a_body.data() + 24U, media_scale << 16U);
    bytes stsd = make_box("stsd", join({words({0U, 1U}), make_box("mp4a", mp4a_body)}));
    bytes stbl = make_box("stbl", join({
        stsd,
        make_box("stts", stts),
        make_box("stsc", words({0U, 1U, 1U, static_cast<uint32_t>(sample_deltas.size()), 1U})),
        make_box("stsz", words({0U, 4U, static_cast<uint32_t>(sample_deltas.size())})),
        make_box("stco", words({0U, 1U, 0U}))
    }));

    bytes url_body(4U, 0U);
    url_body[3] = 1U;
    bytes dinf = make_box("dinf", make_box("dref", join({words({0U, 1U}), make_box("url ", url_body)})));
    bytes minf = make_box("minf", join({make_box("smhd", bytes(8U, 0U)), dinf, stbl}));
    bytes mdia = make_box("mdia", join({make_box("mdhd", mdhd), make_box("hdlr", hdlr), minf}));

    bytes trak_body = make_box("tkhd", tkhd);
    append(trak_body, mdia);
    if (!extra_trak_child.empty()) append(trak_body, extra_trak_child);
    return make_box("trak", trak_body);
}

bytes build_container_with_tracks_and_moov_extra(
    bool quicktime_ftyp,
    uint32_t movie_scale,
    uint32_t media_scale,
    const std::vector<uint32_t>& video_deltas,
    const std::vector<bytes>& extra_audio_traks,
    const bytes& moov_extra)
{
    uint64_t total_media_dur = 0U;
    for (const uint32_t d : video_deltas) total_media_dur += d;
    const uint32_t movie_dur = static_cast<uint32_t>((total_media_dur * movie_scale + media_scale - 1U) / media_scale);

    bytes ftyp = make_box("ftyp", quicktime_ftyp
        ? words({0x71742020U, 0U, 0x71742020U})
        : words({0x69736F6DU, 0x200U, 0x69736F6DU, 0x6D703431U}));

    bytes mvhd(100U, 0U);
    put32(mvhd.data() + 12U, movie_scale);
    put32(mvhd.data() + 16U, movie_dur);
    put32(mvhd.data() + 20U, 0x00010000U);
    mvhd[24] = 1U;
    put32(mvhd.data() + 36U, 0x00010000U);
    put32(mvhd.data() + 52U, 0x00010000U);
    put32(mvhd.data() + 68U, 0x40000000U);
    put32(mvhd.data() + 96U, static_cast<uint32_t>(2U + extra_audio_traks.size()));

    bytes moov_body = make_box("mvhd", mvhd);
    append(moov_body, make_track_box(1U, "vide", "hvc1", movie_scale, media_scale, video_deltas,
        quicktime_ftyp, false, false, 0U, 0U));
    for (const auto& t : extra_audio_traks) append(moov_body, t);
    if (!moov_extra.empty()) append(moov_body, moov_extra);
    bytes moov = make_box("moov", moov_body);

    std::vector<size_t> track_byte_sizes;
    track_byte_sizes.push_back(video_deltas.size() * 4U);
    size_t total_payload = track_byte_sizes.back();
    for (size_t i = 0U; i < extra_audio_traks.size(); ++i) {
        const size_t mdia = find_child_box_offset(extra_audio_traks[i], 8U, extra_audio_traks[i].size(), "mdia");
        const size_t minf = find_child_box_offset(extra_audio_traks[i], mdia + 8U, mdia + get32(extra_audio_traks[i], mdia), "minf");
        const size_t stbl = find_child_box_offset(extra_audio_traks[i], minf + 8U, minf + get32(extra_audio_traks[i], minf), "stbl");
        const size_t stsz = find_child_box_offset(extra_audio_traks[i], stbl + 8U, stbl + get32(extra_audio_traks[i], stbl), "stsz");
        const uint32_t sc = get32(extra_audio_traks[i], stsz + 16U);
        track_byte_sizes.push_back(static_cast<size_t>(sc) * 4U);
        total_payload += track_byte_sizes.back();
    }

    bytes mdat_payload(total_payload, 0U);
    for (size_t i = 0U; i < mdat_payload.size(); ++i) mdat_payload[i] = static_cast<uint8_t>((i * 29U + 7U) & 0xFFU);
    const uint32_t mdat_data_start = static_cast<uint32_t>(ftyp.size() + moov.size() + 8U);

    size_t p = 8U;
    size_t track_idx = 0U;
    uint32_t cursor = mdat_data_start;
    while (p < moov.size()) {
        isobmff_box_header h{};
        REQUIRE(try_read_box_header(moov.data(), p, moov.size(), h));
        if (std::memcmp(moov.data() + p + 4U, "trak", 4U) == 0) {
            const size_t mdia = find_child_box_offset(moov, p + 8U, p + h.size, "mdia");
            const size_t minf = find_child_box_offset(moov, mdia + 8U, mdia + get32(moov, mdia), "minf");
            const size_t stbl = find_child_box_offset(moov, minf + 8U, minf + get32(moov, minf), "stbl");
            const size_t stco = find_child_box_offset(moov, stbl + 8U, stbl + get32(moov, stbl), "stco");
            put32(moov.data() + stco + 16U, cursor);
            cursor += static_cast<uint32_t>(track_byte_sizes[track_idx++]);
        }
        p += h.size;
    }
    return join({ftyp, moov, make_box("mdat", mdat_payload)});
}

void verify_rebuilt_mixed_meta(const bytes& container, size_t meta_off, bool expect_full_box) {
    const size_t meta_end = meta_off + get32(container, meta_off);
    size_t pos = meta_off + 8U;
    if (expect_full_box) {
        REQUIRE(get32(container, pos) == 0U);
        pos += 4U;
    }
    std::vector<std::string> child_types;
    size_t keys_off = 0U, ilst_off = 0U;
    while (pos < meta_end) {
        isobmff_box_header ch{};
        REQUIRE(try_read_box_header(container.data(), pos, meta_end, ch));
        const std::string t(reinterpret_cast<const char*>(container.data() + pos + 4U), 4U);
        child_types.push_back(t);
        if (t == "keys") keys_off = pos;
        if (t == "ilst") ilst_off = pos;
        pos += ch.size;
    }
    // Exact original sibling order preserved: hdlr, ctry, keys, ilst, lang.
    REQUIRE(child_types.size() == 5U);
    REQUIRE(child_types[0] == "hdlr");
    REQUIRE(child_types[1] == "ctry");
    REQUIRE(child_types[2] == "keys");
    REQUIRE(child_types[3] == "ilst");
    REQUIRE(child_types[4] == "lang");

    // Verify kept keys preserve their exact 4-byte namespaces ('mdta' and 'itun').
    REQUIRE(keys_off != 0U && ilst_off != 0U);
    const size_t keys_end = keys_off + get32(container, keys_off);
    REQUIRE(get32(container, keys_off + 12U) == 3U);
    size_t kp = keys_off + 16U;
    std::vector<std::pair<std::string, std::string>> parsed_keys;
    while (kp < keys_end) {
        const uint32_t klen = get32(container, kp);
        REQUIRE(klen >= 9U && kp + klen <= keys_end);
        parsed_keys.emplace_back(
            std::string(reinterpret_cast<const char*>(container.data() + kp + 4U), 4U),
            std::string(reinterpret_cast<const char*>(container.data() + kp + 8U), klen - 8U));
        kp += klen;
    }
    REQUIRE(parsed_keys.size() == 3U);
    REQUIRE(parsed_keys[0].first == "mdta" && parsed_keys[0].second == "com.apple.quicktime.make");
    REQUIRE(parsed_keys[1].first == "itun" && parsed_keys[1].second == "com.apple.quicktime.content.identifier");
    REQUIRE(parsed_keys[2].first == "itun" && parsed_keys[2].second == "com.example.custom");

    // Verify ilst items are remapped sequentially to 1, 2, 3.
    const size_t ilst_end = ilst_off + get32(container, ilst_off);
    size_t ip = ilst_off + 8U;
    std::vector<uint32_t> item_ids;
    while (ip < ilst_end) {
        const uint32_t ilen = get32(container, ip);
        REQUIRE(ilen >= 8U && ip + ilen <= ilst_end);
        item_ids.push_back(get32(container, ip + 4U));
        ip += ilen;
    }
    REQUIRE(item_ids.size() == 3U && item_ids[0] == 1U && item_ids[1] == 2U && item_ids[2] == 3U);
    REQUIRE(contains_ascii(container, "ITUN-KEEP-CID"));
    REQUIRE(contains_ascii(container, "ITUN-KEEP-CUSTOM"));
    REQUIRE(!contains_ascii(container, "CID-DROP"));
    REQUIRE(!contains_ascii(container, "com.apple.quicktime.live-photo.auto"));
}

void test_meta_filter_resilience_and_siblings() {
    const std::vector<uint32_t> v_deltas = {20U, 20U, 20U};
    const std::vector<uint32_t> a_deltas = {1024U, 1024U};
    const bytes empty_fullbox_meta = make_box("meta", {0U, 0U, 0U, 0U}); // 12-byte ISO FullBox meta
    const bytes empty_qt_meta = make_box("meta", {});                     // 8-byte QuickTime meta
    const bytes mixed_fullbox_meta = make_mixed_mdta_meta_with_siblings(true, true, true);
    const bytes live_only_with_siblings = make_mixed_mdta_meta_with_siblings(true, false, false);

    // 1. preserve_isobmff_additional_tracks: kept additional soun tracks carrying
    //    (a) 12-byte empty ISO FullBox meta and (b) mixed 'mdta'+'itun' keys with ctry/lang siblings.
    {
        const bytes primary_soun_qt = make_audio_track_box(2U, 600U, 48000U, a_deltas, true, {});
        const bytes empty_meta_soun = make_audio_track_box(3U, 600U, 48000U, a_deltas, true, empty_fullbox_meta);
        const bytes mixed_meta_soun = make_audio_track_box(4U, 600U, 48000U, a_deltas, true, mixed_fullbox_meta);
        const bytes src = build_container_with_tracks_and_moov_extra(
            true, 600U, 600U, v_deltas, {primary_soun_qt, empty_meta_soun, mixed_meta_soun}, {});

        const bytes primary_soun_mp4 = make_audio_track_box(2U, 1000U, 48000U, a_deltas, false, {});
        const bytes mp4_stage = build_container_with_tracks_and_moov_extra(
            false, 1000U, 90000U, {3000U, 3000U, 3000U}, {primary_soun_mp4}, {});

        bytes out;
        REQUIRE(lpb::media::preserve_isobmff_additional_tracks(src, mp4_stage, out, 0U));
        const auto handlers = collect_track_handlers(out);
        REQUIRE(handlers.size() == 4U);
        // All 4 kept MP4 tracks must have hdlr.pre_defined == 0 ('mhlr' zeroed on main + additional tracks).
        const auto predefs = collect_track_hdlr_predefined(out);
        REQUIRE(predefs.size() == 4U);
        for (const uint32_t pd : predefs) REQUIRE(pd == 0U);

        // Locate track 3 (empty 12-byte FullBox meta) and track 4 (filtered mixed meta + ctry/lang).
        const size_t moov = find_child_box_offset(out, 0U, out.size(), "moov");
        const size_t moov_end = moov + get32(out, moov);
        size_t seen_empty = 0U, seen_mixed = 0U;
        for (size_t p = moov + 8U; p < moov_end;) {
            isobmff_box_header h{};
            REQUIRE(try_read_box_header(out.data(), p, moov_end, h));
            if (std::memcmp(out.data() + p + 4U, "trak", 4U) == 0) {
                const size_t tkhd = find_child_box_offset(out, p + 8U, p + h.size, "tkhd");
                const uint32_t tid = get32(out, tkhd + 20U);
                if (tid == 3U) {
                    const size_t meta = find_child_box_offset(out, p + 8U, p + h.size, "meta");
                    REQUIRE(get32(out, meta) == 12U && get32(out, meta + 8U) == 0U);
                    ++seen_empty;
                } else if (tid == 4U) {
                    const size_t meta = find_child_box_offset(out, p + 8U, p + h.size, "meta");
                    verify_rebuilt_mixed_meta(out, meta, true);
                    ++seen_mixed;
                }
            }
            p += h.size;
        }
        REQUIRE(seen_empty == 1U && seen_mixed == 1U);
    }

    // 2. strip_isobmff_mp4_quicktime_scaffolding on moov/meta:
    //    (a) 12-byte ISO FullBox empty meta & 8-byte QT empty meta succeed as no-op (changed == false).
    for (const bytes& empty_meta : {empty_fullbox_meta, empty_qt_meta}) {
        const bytes mp4 = build_container_with_tracks_and_moov_extra(
            false, 1000U, 90000U, {3000U, 3000U}, {}, empty_meta);
        bytes out;
        bool changed = true;
        REQUIRE(lpb::media::strip_isobmff_mp4_quicktime_scaffolding(mp4, out, changed));
        REQUIRE(!changed && out == mp4);
    }

    //    (b) Mixed 'mdta'+'itun' keys + ctry/lang siblings in moov/meta.
    {
        const bytes mp4 = build_container_with_tracks_and_moov_extra(
            false, 1000U, 90000U, {3000U, 3000U}, {}, mixed_fullbox_meta);
        bytes out;
        bool changed = false;
        REQUIRE(lpb::media::strip_isobmff_mp4_quicktime_scaffolding(mp4, out, changed));
        REQUIRE(changed);
        const size_t moov = find_child_box_offset(out, 0U, out.size(), "moov");
        const size_t meta = find_child_box_offset(out, moov + 8U, moov + get32(out, moov), "meta");
        verify_rebuilt_mixed_meta(out, meta, true);
    }

    //    (c) All keys are Apple live keys, but ctry/lang siblings exist -> preserve ctry/lang with empty keys/ilst.
    {
        const bytes mp4 = build_container_with_tracks_and_moov_extra(
            false, 1000U, 90000U, {3000U, 3000U}, {}, live_only_with_siblings);
        bytes out;
        bool changed = false;
        REQUIRE(lpb::media::strip_isobmff_mp4_quicktime_scaffolding(mp4, out, changed));
        REQUIRE(changed);
        const size_t moov = find_child_box_offset(out, 0U, out.size(), "moov");
        const size_t meta = find_child_box_offset(out, moov + 8U, moov + get32(out, moov), "meta");
        const size_t meta_end = meta + get32(out, meta);
        REQUIRE(find_child_box_offset(out, meta + 12U, meta_end, "ctry") < out.size());
        REQUIRE(find_child_box_offset(out, meta + 12U, meta_end, "lang") < out.size());
        const size_t keys = find_child_box_offset(out, meta + 12U, meta_end, "keys");
        REQUIRE(get32(out, keys + 12U) == 0U);
        REQUIRE(!contains_ascii(out, "CID-DROP"));
    }
}

// ============================================================================
// Task 3: Nominal FPS calculation & MP4 mdhd.timescale = 90000 normalization
// ============================================================================
void test_nominal_fps_and_timescale_normalization() {
    // 1. Real iPhone VFR cadence: 61 frames @ 600 Hz (deltas 20/24/36, total 1240 ticks = 2.06667s => 29.52 fps).
    // VFR GCD gives bogus 150/1; nominal calculation must reject 150/1 and snap to 30/1.
    isobmff_video_presentation_timeline iphone_vfr{};
    iphone_vfr.movie_timescale = 600U;
    iphone_vfr.media_timescale = 600U;
    iphone_vfr.sample_count = 61U;
    iphone_vfr.visible_sample_count = 61U;
    int64_t pts_ticks = 0;
    for (uint32_t i = 0U; i < 61U; ++i) {
        const uint32_t delta = (i == 60U) ? 20U : ((i % 6U == 0U) ? 24U : 20U);
        const int64_t pts_100ns = (pts_ticks * 10000000LL) / 600LL;
        const int64_t dur_100ns = (static_cast<int64_t>(delta) * 10000000LL) / 600LL;
        iphone_vfr.presentation_order.push_back(isobmff_video_presentation_sample{
            i, pts_ticks, delta, true, pts_100ns, dur_100ns});
        pts_ticks += delta;
    }
    const auto rate_from_gcd = lpb::media::compute_nominal_video_frame_rate(iphone_vfr, 150U, 1U);
    REQUIRE(rate_from_gcd.num == 30U && rate_from_gcd.den == 1U);

    // Extreme 90000/1 candidate is also rejected in favor of 30/1.
    const auto rate_from_90k = lpb::media::compute_nominal_video_frame_rate(iphone_vfr, 90000U, 1U);
    REQUIRE(rate_from_90k.num == 30U && rate_from_90k.den == 1U);

    // Accurate candidate (24/1 on 24fps clip, 30000/1001 on 29.97fps clip) is preserved.
    isobmff_video_presentation_timeline cfr24{};
    cfr24.sample_count = 24U;
    cfr24.visible_sample_count = 24U;
    for (uint32_t i = 0U; i < 24U; ++i) {
        cfr24.presentation_order.push_back(isobmff_video_presentation_sample{
            i, static_cast<int64_t>(i) * 3750LL, 3750U, true,
            (static_cast<int64_t>(i) * 10000000LL) / 24LL, 10000000LL / 24LL});
    }
    const auto rate_24 = lpb::media::compute_nominal_video_frame_rate(cfr24, 24U, 1U);
    REQUIRE(rate_24.num == 24U && rate_24.den == 1U);

    // 2. MP4 video timescale normalization: 19200 Hz (640/768/1152 ticks) -> 90000 Hz (3000/3600/5400 ticks).
    std::vector<uint32_t> deltas_19200;
    deltas_19200.reserve(61U);
    for (uint32_t i = 0U; i < 61U; ++i) {
        if (i == 10U) deltas_19200.push_back(1152U);
        else if (i % 6U == 0U) deltas_19200.push_back(768U);
        else deltas_19200.push_back(640U);
    }
    const bytes mp4_19200 = build_synthetic_container(false, 1000U, 19200U, deltas_19200, false, false, false, false);
    isobmff_video_presentation_timeline before_tl{}, after_tl{};
    REQUIRE(inspect_isobmff_video_presentation_timeline(mp4_19200, before_tl));
    REQUIRE(before_tl.media_timescale == 19200U);
    REQUIRE(before_tl.visible_sample_count == 61U);

    bytes mp4_90000;
    bool changed = false;
    REQUIRE(lpb::media::normalize_isobmff_mp4_video_timescale(mp4_19200, mp4_90000, changed, 90000U));
    REQUIRE(changed);
    REQUIRE(inspect_isobmff_video_presentation_timeline(mp4_90000, after_tl));
    REQUIRE(after_tl.media_timescale == 90000U);
    REQUIRE(after_tl.visible_sample_count == 61U);
    REQUIRE(after_tl.presentation_order.size() == before_tl.presentation_order.size());
    for (size_t i = 0U; i < before_tl.presentation_order.size(); ++i) {
        REQUIRE(before_tl.presentation_order[i].normalized_time_100ns == after_tl.presentation_order[i].normalized_time_100ns);
        REQUIRE(before_tl.presentation_order[i].duration_100ns == after_tl.presentation_order[i].duration_100ns);
    }

    // Idempotent when already 90000 Hz.
    bytes mp4_again;
    bool changed_again = true;
    REQUIRE(lpb::media::normalize_isobmff_mp4_video_timescale(mp4_90000, mp4_again, changed_again, 90000U));
    REQUIRE(!changed_again);
    REQUIRE(mp4_again == mp4_90000);

    // 3. P1-1: Unrotated ctts + cslg (v0) rescaled 600 -> 90000 (150x exact),
    //    plus v0 -> v1 promotion on int32_t overflow!
    auto inject_stbl_boxes = [](bytes mp4, const bytes& extra_stbl_boxes) {
        const size_t moov = find_child_box_offset(mp4, 0U, mp4.size(), "moov");
        const size_t trak = find_child_box_offset(mp4, moov + 8U, moov + get32(mp4, moov), "trak");
        const size_t mdia = find_child_box_offset(mp4, trak + 8U, trak + get32(mp4, trak), "mdia");
        const size_t minf = find_child_box_offset(mp4, mdia + 8U, mdia + get32(mp4, mdia), "minf");
        const size_t stbl = find_child_box_offset(mp4, minf + 8U, minf + get32(mp4, minf), "stbl");
        const size_t stbl_end = stbl + get32(mp4, stbl);
        const size_t stco = find_child_box_offset(mp4, stbl + 8U, stbl_end, "stco");
        const uint32_t grow = static_cast<uint32_t>(extra_stbl_boxes.size());
        put32(mp4.data() + stco + 16U, get32(mp4, stco + 16U) + grow);
        mp4.insert(mp4.begin() + static_cast<ptrdiff_t>(stbl_end), extra_stbl_boxes.begin(), extra_stbl_boxes.end());
        for (const size_t owner : {moov, trak, mdia, minf, stbl}) {
            put32(mp4.data() + owner, get32(mp4, owner) + grow);
        }
        return mp4;
    };

    const std::vector<uint32_t> deltas_600 = {20U, 20U, 20U, 20U};
    // ctts v1 (signed): {+20, -20, +40, 0} -> PTS = {20, 0, 80, 60} (reordered B-frames).
    bytes ctts_v1_body;
    push32(ctts_v1_body, 0x01000000U); // version 1, flags 0
    push32(ctts_v1_body, 4U);
    push32(ctts_v1_body, 1U); push32(ctts_v1_body, static_cast<uint32_t>(static_cast<int32_t>(20)));
    push32(ctts_v1_body, 1U); push32(ctts_v1_body, static_cast<uint32_t>(static_cast<int32_t>(-20)));
    push32(ctts_v1_body, 1U); push32(ctts_v1_body, static_cast<uint32_t>(static_cast<int32_t>(40)));
    push32(ctts_v1_body, 1U); push32(ctts_v1_body, 0U);
    const bytes ctts_box = make_box("ctts", ctts_v1_body);

    auto make_cslg_v0 = [](std::array<int32_t, 5> vals) {
        bytes body;
        push32(body, 0U); // version 0, flags 0
        for (const int32_t v : vals) push32(body, static_cast<uint32_t>(v));
        return make_box("cslg", body);
    };

    // 3a. Normal v0 cslg rescaled 150x stays v0 with exact signed fields.
    {
        const bytes base = build_synthetic_container(false, 600U, 600U, deltas_600, false, false, false, false);
        const bytes cslg = make_cslg_v0({20, -20, 40, 0, 80});
        const bytes src = inject_stbl_boxes(base, join({ctts_box, cslg}));
        bytes out;
        bool cslg_changed = false;
        REQUIRE(lpb::media::normalize_isobmff_mp4_video_timescale(src, out, cslg_changed, 90000U));
        REQUIRE(cslg_changed);
        const size_t moov = find_child_box_offset(out, 0U, out.size(), "moov");
        const size_t trak = find_child_box_offset(out, moov + 8U, moov + get32(out, moov), "trak");
        const size_t mdia = find_child_box_offset(out, trak + 8U, trak + get32(out, trak), "mdia");
        const size_t minf = find_child_box_offset(out, mdia + 8U, mdia + get32(out, mdia), "minf");
        const size_t stbl = find_child_box_offset(out, minf + 8U, minf + get32(out, minf), "stbl");
        const size_t out_cslg = find_child_box_offset(out, stbl + 8U, stbl + get32(out, stbl), "cslg");
        REQUIRE(get32(out, out_cslg) == 32U); // 8B header + 4B ver/flags + 20B (5 x int32)
        REQUIRE(get32(out, out_cslg + 8U) == 0U); // version 0 preserved
        REQUIRE(static_cast<int32_t>(get32(out, out_cslg + 12U)) == 3000);
        REQUIRE(static_cast<int32_t>(get32(out, out_cslg + 16U)) == -3000);
        REQUIRE(static_cast<int32_t>(get32(out, out_cslg + 20U)) == 6000);
        REQUIRE(static_cast<int32_t>(get32(out, out_cslg + 24U)) == 0);
        REQUIRE(static_cast<int32_t>(get32(out, out_cslg + 28U)) == 12000);
    }

    // 3b. v0 cslg whose 150x rescaled values overflow int32_t promotes cleanly to v1 (5 x int64).
    {
        const bytes base = build_synthetic_container(false, 600U, 600U, deltas_600, false, false, false, false);
        const bytes cslg = make_cslg_v0({20000000, -20000000, 15000000, -1000000, 20000000});
        const bytes src = inject_stbl_boxes(base, join({ctts_box, cslg}));
        bytes out;
        bool cslg_changed = false;
        REQUIRE(lpb::media::normalize_isobmff_mp4_video_timescale(src, out, cslg_changed, 90000U));
        REQUIRE(cslg_changed);
        const size_t moov = find_child_box_offset(out, 0U, out.size(), "moov");
        const size_t trak = find_child_box_offset(out, moov + 8U, moov + get32(out, moov), "trak");
        const size_t mdia = find_child_box_offset(out, trak + 8U, trak + get32(out, trak), "mdia");
        const size_t minf = find_child_box_offset(out, mdia + 8U, mdia + get32(out, mdia), "minf");
        const size_t stbl = find_child_box_offset(out, minf + 8U, minf + get32(out, minf), "stbl");
        const size_t out_cslg = find_child_box_offset(out, stbl + 8U, stbl + get32(out, stbl), "cslg");
        REQUIRE(get32(out, out_cslg) == 52U); // 8B header + 4B ver/flags + 40B (5 x int64)
        REQUIRE(get32(out, out_cslg + 8U) == 0x01000000U); // promoted to version 1
        REQUIRE(static_cast<int64_t>(get64(out, out_cslg + 12U)) == 3000000000LL);
        REQUIRE(static_cast<int64_t>(get64(out, out_cslg + 20U)) == -3000000000LL);
        REQUIRE(static_cast<int64_t>(get64(out, out_cslg + 28U)) == 2250000000LL);
        REQUIRE(static_cast<int64_t>(get64(out, out_cslg + 36U)) == -150000000LL);
        REQUIRE(static_cast<int64_t>(get64(out, out_cslg + 44U)) == 3000000000LL);
    }
}

// ============================================================================
// Task 4: neutral_timing 12.4 us forward-snap boundary jitter test
// ============================================================================
bytes make_minimal_jpeg_with_xmp(const std::string& xmp_xml) {
    bytes b{0xFFU, 0xD8U};
    if (!xmp_xml.empty()) {
        constexpr char hdr[] = "http://ns.adobe.com/xap/1.0/";
        bytes p(hdr, hdr + sizeof(hdr));
        p.insert(p.end(), xmp_xml.begin(), xmp_xml.end());
        const size_t n = p.size() + 2U;
        b.insert(b.end(), {0xFFU, 0xE1U, static_cast<uint8_t>(n >> 8U), static_cast<uint8_t>(n & 0xFFU)});
        append(b, p);
    }
    auto seg = [&](uint8_t m, const bytes& p) {
        const size_t n = p.size() + 2U;
        b.insert(b.end(), {0xFFU, m, static_cast<uint8_t>(n >> 8U), static_cast<uint8_t>(n & 0xFFU)});
        append(b, p);
    };
    bytes q(65U, 1U);
    q[0] = 0U;
    seg(0xDBU, q);
    bytes h(18U, 0U);
    h[1] = 1U;
    seg(0xC4U, h);
    h[0] = 0x10U;
    seg(0xC4U, h);
    seg(0xC0U, {8U, 0U, 1U, 0U, 1U, 1U, 1U, 0x11U, 0U});
    seg(0xDAU, {1U, 1U, 0U, 0U, 63U, 0U});
    b.insert(b.end(), {0x11U, 0xFFU, 0xD9U});
    return b;
}

bytes make_google_v2_jpeg(const bytes& mp4, int64_t cover_timestamp_us) {
    const std::string xml =
        "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\">"
        "<rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">"
        "<rdf:Description rdf:about=\"\" "
        "xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" "
        "xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" "
        "xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" "
        "GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\" "
        "GCamera:MotionPhotoPresentationTimestampUs=\"" + std::to_string(cover_timestamp_us) + "\">"
        "<Container:Directory><rdf:Seq>"
        "<rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Semantic=\"Primary\" Item:Mime=\"image/jpeg\"/></rdf:li>"
        "<rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Semantic=\"MotionPhoto\" Item:Mime=\"video/mp4\" Item:Length=\""
        + std::to_string(mp4.size()) + "\" Item:Padding=\"0\"/></rdf:li>"
        "</rdf:Seq></Container:Directory>"
        "</rdf:Description></rdf:RDF></x:xmpmeta>";
    bytes out = make_minimal_jpeg_with_xmp(xml);
    append(out, mp4);
    return out;
}

void test_neutral_timing_boundary_snap() {
    // Construct a 45-frame 90kHz MP4 where:
    //   pts[39] = 116922 / 90000 s = 1,299,133.3 us
    //   pts[40] = 119920 / 90000 s = 1,332,444.4 us (exact oppo.jpg frame 40 timestamp!)
    std::vector<uint32_t> deltas;
    deltas.reserve(45U);
    for (uint32_t i = 0U; i < 40U; ++i) deltas.push_back(2998U); // 40 * 2998 = 119920 ticks
    for (uint32_t i = 40U; i < 45U; ++i) deltas.push_back(3000U);
    const bytes mp4 = build_synthetic_container(false, 90000U, 90000U, deltas, false, false, false, false, "avc1");

    isobmff_video_presentation_timeline tl{};
    REQUIRE(inspect_isobmff_video_presentation_timeline(mp4, tl));
    REQUIRE(tl.visible_sample_count == 45U);
    REQUIRE(tl.presentation_order[40].normalized_time_100ns == 13324444LL);

    const auto temp_dir = std::filesystem::temp_directory_path() / "lpb_w3_video_hygiene_tests";
    std::filesystem::create_directories(temp_dir);
    struct cleanup_guard {
        std::filesystem::path dir;
        ~cleanup_guard() noexcept {
            std::error_code ec;
            std::filesystem::remove_all(dir, ec);
        }
    } guard{temp_dir};

    auto write_file = [&](const std::string& name, const bytes& data) {
        const auto p = temp_dir / name;
        std::ofstream f(p, std::ios::binary | std::ios::trunc);
        f.write(reinterpret_cast<const char*>(data.data()), static_cast<std::streamsize>(data.size()));
        REQUIRE(static_cast<bool>(f));
        return p;
    };

    const auto mp4_path = write_file("video.mp4", mp4);

    lpb_context* ctx = nullptr;
    REQUIRE(lpb_create_context(nullptr, &ctx) == LPB_RESULT_OK && ctx != nullptr);
    struct ctx_guard {
        lpb_context* c;
        ~ctx_guard() noexcept { if (c) lpb_destroy_context(c); }
    } cg{ctx};

    auto observe = [&](const std::string& name, int64_t ts_us) {
        const auto jpg_path = write_file(name, make_google_v2_jpeg(mp4, ts_us));
        lpb_neutral_timing_observation_v1 obs{};
        obs.struct_size = sizeof(obs);
        REQUIRE(lpb_observe_neutral_timing_v1(ctx, jpg_path.string().c_str(), nullptr,
            mp4_path.string().c_str(), &obs) == LPB_RESULT_OK);
        REQUIRE((obs.presence_flags & LPB_NEUTRAL_TIMING_COVER_FRAME_PRESENT) != 0U);
        return obs;
    };

    // 1. Real oppo.jpg case: 1332432 us is 12.4 us before pts[40] (1332444.4 us) -> snaps to frame 40.
    {
        const auto obs = observe("oppo_jitter.jpg", 1332432LL);
        REQUIRE(obs.cover_frame_index == 40);
        REQUIRE(obs.cover_timestamp_us == 1332432LL);
    }

    // 2. 2000 us gap (1330444 us vs 1332444.4 us) -> NO false snap; remains frame 39.
    {
        const auto obs = observe("no_false_snap.jpg", 1330444LL);
        REQUIRE(obs.cover_frame_index == 39);
    }

    // 3. Zero timestamp stays at frame 0.
    {
        const auto obs = observe("zero.jpg", 0LL);
        REQUIRE(obs.cover_frame_index == 0);
    }

    // 4. Exact AV_ROUND_UP timestamp of frame 40 stays at frame 40 (does not jump to 41).
    {
        const auto obs = observe("exact_40.jpg", 1332445LL);
        REQUIRE(obs.cover_frame_index == 40);
    }

    // 5. Strict 500 us boundary: 499.4 us shortfall snaps to 40; 500.4 us shortfall stays 39.
    {
        const auto inside = observe("boundary_inside.jpg", 1331945LL);
        REQUIRE(inside.cover_frame_index == 40);
        const auto outside = observe("boundary_outside.jpg", 1331944LL);
        REQUIRE(outside.cover_frame_index == 39);
    }
}
} // namespace

int main() {
    try {
        test_oppo_reno17_lpex_v1();
        test_mp4_vs_mov_auxv_and_qt_hygiene();
        test_meta_filter_resilience_and_siblings();
        test_nominal_fps_and_timescale_normalization();
        test_neutral_timing_boundary_snap();
        std::cout << "w3_video_hygiene_tests: ALL PASS\n";
        return 0;
    } catch (const std::exception& ex) {
        std::cerr << "w3_video_hygiene_tests FAILED: " << ex.what() << "\n";
        return 1;
    }
}
