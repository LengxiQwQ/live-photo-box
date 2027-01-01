#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>

#include "livephotobox_native.h"
#include "foundation/sha256_core.h"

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

namespace fs = std::filesystem;

namespace {

using bytes = std::vector<uint8_t>;

std::string last_error_text(lpb_context* ctx) {
    if (!ctx) return {};
    std::array<char, 4096> buf{};
    size_t needed = 0;
    static_cast<void>(lpb_get_last_error(ctx, buf.data(), buf.size(), &needed));
    return std::string(buf.data());
}

#define REQUIRE(cond)                                                                              \
    do {                                                                                           \
        if (!(cond)) {                                                                             \
            throw std::runtime_error(                                                              \
                std::string("FAIL line ") + std::to_string(__LINE__) + ": " #cond);                \
        }                                                                                          \
    } while (false)

#define REQUIRE_OK(ctx, expr)                                                                      \
    do {                                                                                           \
        const lpb_result _rc = (expr);                                                             \
        if (_rc != LPB_RESULT_OK) {                                                                \
            throw std::runtime_error(                                                              \
                std::string("FAIL line ") + std::to_string(__LINE__) + ": " #expr                  \
                " returned " + std::to_string(static_cast<int>(_rc)) +                             \
                " (" + last_error_text(ctx) + ")");                                                \
        }                                                                                          \
    } while (false)

struct temp_dir_guard {
    fs::path dir;
    explicit temp_dir_guard(fs::path p) : dir(std::move(p)) {
        std::error_code ec;
        fs::remove_all(dir, ec);
        fs::create_directories(dir);
    }
    ~temp_dir_guard() {
        std::error_code ec;
        fs::remove_all(dir, ec);
    }
    temp_dir_guard(const temp_dir_guard&) = delete;
    temp_dir_guard& operator=(const temp_dir_guard&) = delete;
};

struct context_guard {
    lpb_context* ctx{};
    context_guard() {
        lpb_context_options opts{};
        opts.struct_size = sizeof(opts);
        opts.abi_version = LPB_NATIVE_ABI_VERSION;
        REQUIRE(lpb_create_context(&opts, &ctx) == LPB_RESULT_OK && ctx != nullptr);
    }
    ~context_guard() {
        if (ctx) lpb_destroy_context(ctx);
    }
    context_guard(const context_guard&) = delete;
    context_guard& operator=(const context_guard&) = delete;
};

void be16(bytes& b, uint16_t v) {
    b.push_back(static_cast<uint8_t>((v >> 8) & 0xFFu));
    b.push_back(static_cast<uint8_t>(v & 0xFFu));
}

void be32(bytes& b, uint32_t v) {
    b.push_back(static_cast<uint8_t>((v >> 24) & 0xFFu));
    b.push_back(static_cast<uint8_t>((v >> 16) & 0xFFu));
    b.push_back(static_cast<uint8_t>((v >> 8) & 0xFFu));
    b.push_back(static_cast<uint8_t>(v & 0xFFu));
}

void append(bytes& dst, const bytes& src) {
    dst.insert(dst.end(), src.begin(), src.end());
}

void append_str(bytes& dst, std::string_view s) {
    dst.insert(dst.end(), s.begin(), s.end());
}

bytes make_box(const char type[4], const bytes& payload) {
    bytes out;
    be32(out, static_cast<uint32_t>(payload.size() + 8));
    out.insert(out.end(), type, type + 4);
    append(out, payload);
    return out;
}

bytes make_fullbox(const char type[4], uint8_t ver, uint32_t flags, const bytes& payload) {
    bytes body;
    body.push_back(ver);
    body.push_back(static_cast<uint8_t>((flags >> 16) & 0xFFu));
    body.push_back(static_cast<uint8_t>((flags >> 8) & 0xFFu));
    body.push_back(static_cast<uint8_t>(flags & 0xFFu));
    append(body, payload);
    return make_box(type, body);
}

void append_jpeg_marker(bytes& b, uint8_t marker_code, const bytes& payload) {
    b.push_back(0xFFu);
    b.push_back(marker_code);
    be16(b, static_cast<uint16_t>(payload.size() + 2));
    append(b, payload);
}

// Valid 64x64 8-bit baseline grayscale JPEG decodable by libjpeg-turbo and encodable by libheif/x265 without clap padding.
bytes minimal_jpeg_16x16(const std::string& xmp = {}) {
    bytes b{0xFFu, 0xD8u};
    if (!xmp.empty()) {
        constexpr char hdr[] = "http://ns.adobe.com/xap/1.0/";
        bytes p(hdr, hdr + sizeof(hdr)); // includes trailing NUL
        p.insert(p.end(), xmp.begin(), xmp.end());
        append_jpeg_marker(b, 0xE1u, p);
    }
    bytes quant(65, 1);
    quant[0] = 0;
    append_jpeg_marker(b, 0xDBu, quant);
    append_jpeg_marker(b, 0xC0u, {8, 0, 64, 0, 64, 1, 1, 0x11, 0});
    bytes dht;
    for (uint8_t t : {uint8_t{0x00u}, uint8_t{0x10u}}) {
        dht.push_back(t);
        dht.push_back(1);
        dht.insert(dht.end(), 15, 0);
        dht.push_back(0);
    }
    append_jpeg_marker(b, 0xC4u, dht);
    append_jpeg_marker(b, 0xDAu, {1, 1, 0, 0, 63, 0});
    // 64x64 = 8x8 blocks of 8x8 -> 64 MCUs * (1-bit DC=0 + 1-bit AC=EOB) = 128 zero bits = 16 zero bytes.
    b.insert(b.end(), 16u, 0x00u);
    b.insert(b.end(), {0xFFu, 0xD9u});
    return b;
}

// Build a valid 75-frame 25fps CFR H.264 MP4 or QuickTime MOV (timescale 1000, delta 40ms):
// Frame #0 starts at 0 us; Frame #74 (last) starts at 2,960,000 us and ends at 3,000,000 us.
bytes build_cfr_h264_video(bool quicktime) {
    constexpr uint32_t kFrames = 75;
    constexpr uint32_t kDeltaMs = 40;
    constexpr uint32_t kTimescale = 1000;
    constexpr uint32_t kDuration = kFrames * kDeltaMs; // 3000 ms = 3,000,000 us
    constexpr uint32_t kWidth = 128;
    constexpr uint32_t kHeight = 96;
    const std::array<uint8_t, 6> sample_nal{0x00, 0x00, 0x00, 0x02, 0x65, 0x88};

    bytes ftyp_payload;
    if (quicktime) {
        ftyp_payload = {'q', 't', ' ', ' ', 0, 0, 0, 0, 'q', 't', ' ', ' '};
    } else {
        ftyp_payload = {'i', 's', 'o', 'm', 0, 0, 2, 0, 'i', 's', 'o', 'm', 'i', 's', 'o', '2', 'a', 'v', 'c', '1', 'm', 'p', '4', '1'};
    }
    const bytes ftyp = make_box("ftyp", ftyp_payload);

    bytes mdat_payload;
    mdat_payload.reserve(kFrames * sample_nal.size());
    for (uint32_t i = 0; i < kFrames; ++i) {
        mdat_payload.insert(mdat_payload.end(), sample_nal.begin(), sample_nal.end());
    }
    const bytes mdat = make_box("mdat", mdat_payload);
    const uint32_t mdat_body_offset = static_cast<uint32_t>(ftyp.size() + 8);

    bytes mvhd(96, 0);
    mvhd[8] = static_cast<uint8_t>((kTimescale >> 24) & 0xFFu);
    mvhd[9] = static_cast<uint8_t>((kTimescale >> 16) & 0xFFu);
    mvhd[10] = static_cast<uint8_t>((kTimescale >> 8) & 0xFFu);
    mvhd[11] = static_cast<uint8_t>(kTimescale & 0xFFu);
    mvhd[12] = static_cast<uint8_t>((kDuration >> 24) & 0xFFu);
    mvhd[13] = static_cast<uint8_t>((kDuration >> 16) & 0xFFu);
    mvhd[14] = static_cast<uint8_t>((kDuration >> 8) & 0xFFu);
    mvhd[15] = static_cast<uint8_t>(kDuration & 0xFFu);
    mvhd[17] = 1; // rate 1.0
    mvhd[20] = 1; // volume 1.0
    mvhd[33] = 1; mvhd[49] = 1; mvhd[64] = 0x40; // unity matrix
    mvhd[95] = 2; // next_track_id = 2

    bytes tkhd(80, 0);
    tkhd[11] = 1; // track_id = 1
    tkhd[16] = static_cast<uint8_t>((kDuration >> 24) & 0xFFu);
    tkhd[17] = static_cast<uint8_t>((kDuration >> 16) & 0xFFu);
    tkhd[18] = static_cast<uint8_t>((kDuration >> 8) & 0xFFu);
    tkhd[19] = static_cast<uint8_t>(kDuration & 0xFFu);
    tkhd[37] = 1; tkhd[53] = 1; tkhd[68] = 0x40; // unity matrix
    tkhd[72] = static_cast<uint8_t>((kWidth >> 8) & 0xFFu);
    tkhd[73] = static_cast<uint8_t>(kWidth & 0xFFu);
    tkhd[76] = static_cast<uint8_t>((kHeight >> 8) & 0xFFu);
    tkhd[77] = static_cast<uint8_t>(kHeight & 0xFFu);

    bytes mdhd(20, 0);
    mdhd[8] = static_cast<uint8_t>((kTimescale >> 24) & 0xFFu);
    mdhd[9] = static_cast<uint8_t>((kTimescale >> 16) & 0xFFu);
    mdhd[10] = static_cast<uint8_t>((kTimescale >> 8) & 0xFFu);
    mdhd[11] = static_cast<uint8_t>(kTimescale & 0xFFu);
    mdhd[12] = static_cast<uint8_t>((kDuration >> 24) & 0xFFu);
    mdhd[13] = static_cast<uint8_t>((kDuration >> 16) & 0xFFu);
    mdhd[14] = static_cast<uint8_t>((kDuration >> 8) & 0xFFu);
    mdhd[15] = static_cast<uint8_t>(kDuration & 0xFFu);

    bytes hdlr(21, 0);
    std::memcpy(hdlr.data() + 4, "vide", 4);

    bytes dref_body;
    be32(dref_body, 1);
    append(dref_body, make_fullbox("url ", 0, 1, {}));

    // Real 128x96 8-bit SDR H.264 avcC (High profile, valid SPS+PPS for video profile inspection).
    const bytes avcc{
        1, 100, 0, 10, 255, 225, 0, 28,
        103, 100, 0, 10, 172, 217, 66, 13, 176, 22, 160, 32, 32, 40,
        0, 0, 3, 0, 8, 0, 0, 3, 0, 160, 120, 145, 44, 176,
        1, 0, 6, 104, 235, 227, 203, 34, 192,
        253, 248, 248, 0
    };
    const bytes colr = quicktime
        ? bytes{'n', 'c', 'l', 'c', 0, 2, 0, 2, 0, 2}
        : bytes{'n', 'c', 'l', 'x', 0, 2, 0, 2, 0, 2, 0};

    bytes avc1(78, 0);
    avc1[7] = 1; // data_ref_index
    avc1[24] = static_cast<uint8_t>((kWidth >> 8) & 0xFFu);
    avc1[25] = static_cast<uint8_t>(kWidth & 0xFFu);
    avc1[26] = static_cast<uint8_t>((kHeight >> 8) & 0xFFu);
    avc1[27] = static_cast<uint8_t>(kHeight & 0xFFu);
    avc1[29] = 0x48; avc1[33] = 0x48; // 72 dpi
    avc1[41] = 1;
    avc1[75] = 24; avc1[76] = 0xFFu; avc1[77] = 0xFFu;
    append(avc1, make_box("avcC", avcc));
    append(avc1, make_box("colr", colr));

    bytes stsd_body;
    be32(stsd_body, 1);
    append(stsd_body, make_box("avc1", avc1));

    bytes stts_body;
    be32(stts_body, 1);
    be32(stts_body, kFrames);
    be32(stts_body, kDeltaMs);

    bytes stss_body;
    be32(stss_body, 1);
    be32(stss_body, 1);

    bytes stsc_body;
    be32(stsc_body, 1);
    be32(stsc_body, 1);
    be32(stsc_body, kFrames);
    be32(stsc_body, 1);

    bytes stsz_body;
    be32(stsz_body, static_cast<uint32_t>(sample_nal.size())); // uniform sample size
    be32(stsz_body, kFrames);

    bytes stco_body;
    be32(stco_body, 1);
    be32(stco_body, mdat_body_offset);

    bytes stbl;
    append(stbl, make_fullbox("stsd", 0, 0, stsd_body));
    append(stbl, make_fullbox("stts", 0, 0, stts_body));
    append(stbl, make_fullbox("stss", 0, 0, stss_body));
    append(stbl, make_fullbox("stsc", 0, 0, stsc_body));
    append(stbl, make_fullbox("stsz", 0, 0, stsz_body));
    append(stbl, make_fullbox("stco", 0, 0, stco_body));

    bytes minf;
    append(minf, make_fullbox("vmhd", 0, 1, bytes(8, 0)));
    append(minf, make_box("dinf", make_fullbox("dref", 0, 0, dref_body)));
    append(minf, make_box("stbl", stbl));

    bytes mdia;
    append(mdia, make_fullbox("mdhd", 0, 0, mdhd));
    append(mdia, make_fullbox("hdlr", 0, 0, hdlr));
    append(mdia, make_box("minf", minf));

    bytes trak;
    append(trak, make_fullbox("tkhd", 0, 3, tkhd));
    append(trak, make_box("mdia", mdia));

    bytes moov;
    append(moov, make_fullbox("mvhd", 0, 0, mvhd));
    append(moov, make_box("trak", trak));

    bytes out = ftyp;
    append(out, mdat);
    append(out, make_box("moov", moov));
    return out;
}

bytes make_vivo_estream_uuid() {
    bytes payload;
    append_str(payload, "vivoMediaEStream");
    payload.insert(payload.end(), 48, 0x5Au);
    return make_box("uuid", payload);
}

bytes make_ordinary_vivo_extinfo_uuid() {
    // Binding-free ordinary vivoMediaExtInfo matching real vivo X500/X300 structure.
    constexpr std::string_view json = R"({"takenmodel":"vivo X500"})";
    constexpr std::array<uint8_t, 15> tail{
        255, 255, 255, 255, 0x1b, 0x2a, 0x39, 0x48, 0x57, 0x66, 0x75, 0x84, 0x93, 0xa2, 0xb3
    };
    bytes payload;
    append_str(payload, "vivoMediaExtInfo");
    append_str(payload, "vivo");
    append_str(payload, json);
    be32(payload, static_cast<uint32_t>(json.size()));
    append_str(payload, "cameralbum!");
    be32(payload, 19u); // 4-byte record length + 0-byte id + 15-byte tail
    payload.insert(payload.end(), tail.begin(), tail.end());
    return make_box("uuid", payload);
}

bytes make_honor_extend_type_matrix_uuid() {
    // Exact 16-byte usertype "extend_type_matr" + payload prefix "ix[..." verified on real Honor files.
    bytes payload;
    append_str(payload, "extend_type_matr");
    append_str(payload, R"(ix[{"frameNum":1,"matrixInfo":"{}"}])");
    return make_box("uuid", payload);
}

std::string to_utf8(const fs::path& p) {
    const auto u8 = fs::absolute(p).u8string();
    return std::string(reinterpret_cast<const char*>(u8.data()), u8.size());
}

void copy_utf8_field(char* dst, size_t cap, std::string_view value) {
    REQUIRE(value.size() < cap);
    std::memset(dst, 0, cap);
    if (!value.empty()) std::memcpy(dst, value.data(), value.size());
}

fs::path write_file_bytes(const fs::path& p, const bytes& data) {
    std::ofstream f(p, std::ios::binary | std::ios::trunc);
    REQUIRE(bool(f));
    if (!data.empty()) {
        f.write(reinterpret_cast<const char*>(data.data()), static_cast<std::streamsize>(data.size()));
    }
    REQUIRE(bool(f));
    return p;
}

bytes read_file_bytes(const fs::path& p) {
    std::ifstream f(p, std::ios::binary);
    REQUIRE(bool(f));
    return bytes(std::istreambuf_iterator<char>(f), std::istreambuf_iterator<char>());
}

std::array<uint8_t, 32> sha256_of(const bytes& data) {
    std::array<uint8_t, 32> digest{};
    lpb::crypto::sha256_ctx ctx;
    if (!data.empty()) ctx.update(data.data(), data.size());
    ctx.finalize(digest.data());
    return digest;
}

lpb_file_identity file_identity_of(const fs::path& p) {
    HANDLE h = CreateFileW(
        p.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
        nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    REQUIRE(h != INVALID_HANDLE_VALUE);
    BY_HANDLE_FILE_INFORMATION info{};
    const BOOL ok = GetFileInformationByHandle(h, &info);
    CloseHandle(h);
    REQUIRE(ok != 0);
    lpb_file_identity id{};
    id.volume_serial = info.dwVolumeSerialNumber;
    id.file_index = (static_cast<uint64_t>(info.nFileIndexHigh) << 32) | info.nFileIndexLow;
    id.file_size = (static_cast<uint64_t>(info.nFileSizeHigh) << 32) | info.nFileSizeLow;
    id.link_count = info.nNumberOfLinks;
    return id;
}

lpb_target_writer_artifact_v1 make_writer_artifact(
    const fs::path& p, uint32_t role, uint32_t container, uint32_t video_codec) {
    const bytes raw = read_file_bytes(p);
    const auto hash = sha256_of(raw);
    lpb_target_writer_artifact_v1 art{};
    art.struct_size = sizeof(art);
    art.version = 1;
    art.role = role;
    art.container = container;
    art.video_codec = video_codec;
    art.expected_identity = file_identity_of(p);
    std::memcpy(art.sha256, hash.data(), 32);
    copy_utf8_field(art.path_utf8, sizeof(art.path_utf8), to_utf8(p));
    return art;
}

bool contains_bytes(const bytes& haystack, std::string_view needle) {
    if (needle.empty() || needle.size() > haystack.size()) return false;
    const auto it = std::search(
        haystack.begin(), haystack.end(),
        reinterpret_cast<const uint8_t*>(needle.data()),
        reinterpret_cast<const uint8_t*>(needle.data() + needle.size()));
    return it != haystack.end();
}

std::string extract_jpeg_xmp(const bytes& jpeg) {
    constexpr std::string_view sig("http://ns.adobe.com/xap/1.0/\0", 29);
    REQUIRE(jpeg.size() >= 4 && jpeg[0] == 0xFFu && jpeg[1] == 0xD8u);
    size_t p = 2;
    while (p + 4 <= jpeg.size()) {
        if (jpeg[p] != 0xFFu) break;
        const uint8_t code = jpeg[p + 1];
        if (code == 0xD9u || code == 0xDAu) break;
        const uint16_t seg_len = static_cast<uint16_t>((static_cast<uint16_t>(jpeg[p + 2]) << 8) | jpeg[p + 3]);
        REQUIRE(seg_len >= 2 && p + 2 + seg_len <= jpeg.size());
        if (code == 0xE1u && seg_len >= 2 + sig.size()) {
            const uint8_t* payload = jpeg.data() + p + 4;
            const size_t payload_len = static_cast<size_t>(seg_len - 2);
            if (std::memcmp(payload, sig.data(), sig.size()) == 0) {
                return std::string(
                    reinterpret_cast<const char*>(payload + sig.size()),
                    payload_len - sig.size());
            }
        }
        p += 2 + static_cast<size_t>(seg_len);
    }
    return {};
}

lpb_result LPB_CALL mem_target_read(void* user, uint64_t at, uint8_t* out, uint32_t count, uint32_t* got) {
    const auto& buf = *static_cast<const bytes*>(user);
    *got = 0;
    if (at > buf.size() || count > buf.size() - at) return LPB_RESULT_INVALID_ARGUMENT;
    if (count > 0) std::memcpy(out, buf.data() + static_cast<size_t>(at), count);
    *got = count;
    return LPB_RESULT_OK;
}

bytes stage_single_target(
    lpb_context* ctx,
    const fs::path& staging_dir,
    const fs::path& primary_path,
    uint32_t primary_container,
    const fs::path& video_path,
    uint32_t video_container,
    uint32_t target_profile,
    uint32_t target_version,
    uint32_t media_format,
    bool cover_present,
    int64_t cover_us,
    const lpb_target_auxiliary_v2* aux = nullptr,
    uint32_t aux_count = 0) {
    std::array<lpb_target_writer_artifact_v1, 2> artifacts{
        make_writer_artifact(primary_path, 0, primary_container, 0),
        make_writer_artifact(video_path, 1, video_container, LPB_VIDEO_CODEC_H264)
    };
    lpb_target_writer_request_v2 req{};
    req.struct_size = sizeof(req);
    req.version = 2;
    req.base.struct_size = sizeof(req.base);
    req.base.version = 1;
    req.base.target_profile = target_profile;
    req.base.target_version = target_version;
    req.base.media_format = media_format;
    req.base.artifact_count = 2;
    req.base.artifacts = artifacts.data();
    req.base.cover_timestamp_present = cover_present ? 1u : 0u;
    req.base.cover_timestamp_us = cover_present ? cover_us : 0;
    copy_utf8_field(req.base.staging_directory_utf8, sizeof(req.base.staging_directory_utf8), to_utf8(staging_dir));
    copy_utf8_field(req.primary_identity, sizeof(req.primary_identity),
        (aux_count > 0 && aux != nullptr && aux[0].owner_identity[0] != '\0')
            ? aux[0].owner_identity
            : "primary:0");
    req.auxiliary_count = aux_count;
    req.auxiliaries = aux;

    lpb_target_writer_plan* plan = nullptr;
    REQUIRE_OK(ctx, lpb_target_writer_prepare_v2(ctx, &req, &plan));
    REQUIRE(plan != nullptr);
    bytes output;
    try {
        REQUIRE_OK(ctx, lpb_target_writer_stage_v1(ctx, plan));
        lpb_target_writer_output_v1 out_info{};
        out_info.struct_size = sizeof(out_info);
        out_info.version = 1;
        uint32_t count = 0;
        lpb_target_writer_status_v1 status{};
        status.struct_size = sizeof(status);
        status.version = 1;
        REQUIRE_OK(ctx, lpb_target_writer_get_outputs_v1(ctx, plan, &out_info, 1, &count, &status));
        REQUIRE(count == 1 && status.state == 2 && out_info.byte_length > 0);
        output.resize(static_cast<size_t>(out_info.byte_length));
        uint64_t off = 0;
        while (off < out_info.byte_length) {
            const uint32_t chunk = static_cast<uint32_t>(
                std::min<uint64_t>(65536u, out_info.byte_length - off));
            uint32_t got = 0;
            REQUIRE_OK(ctx, lpb_target_writer_read_stage_v1(
                ctx, plan, out_info.stage_id, off, output.data() + static_cast<size_t>(off), chunk, &got));
            REQUIRE(got == chunk);
            off += got;
        }
    } catch (...) {
        static_cast<void>(lpb_target_writer_release_v1(ctx, plan));
        throw;
    }
    REQUIRE_OK(ctx, lpb_target_writer_release_v1(ctx, plan));
    return output;
}

lpb_target_validation_result_v2 validate_target_v2(
    lpb_context* ctx,
    const bytes& staged,
    uint32_t target_profile,
    uint32_t target_version,
    uint32_t media_format,
    bool cover_present,
    int64_t cover_us,
    const lpb_target_auxiliary_expectation_v2* aux = nullptr,
    uint32_t aux_count = 0) {
    lpb_target_validation_request_v2 req{};
    req.struct_size = sizeof(req);
    req.version = 2;
    req.base.struct_size = sizeof(req.base);
    req.base.version = 1;
    req.base.target_profile = target_profile;
    req.base.target_version = target_version;
    req.base.media_format = media_format;
    req.base.member_count = 1;
    req.base.member_index = 0;
    req.base.artifact_role = 0;
    req.base.cover_timestamp_present = cover_present ? 1u : 0u;
    req.base.cover_timestamp_us = cover_present ? cover_us : 0;
    req.base.expected_video_codec = LPB_VIDEO_CODEC_H264;
    req.base.expected_auxiliary_count = aux_count;
    req.auxiliary_count = aux_count;
    req.auxiliaries = aux;

    lpb_target_reader_v1 reader{};
    reader.struct_size = sizeof(reader);
    reader.version = 1;
    reader.byte_length = staged.size();
    reader.user = const_cast<bytes*>(&staged);
    reader.read_at = mem_target_read;

    lpb_target_validation_result_v2 res{};
    res.struct_size = sizeof(res);
    res.version = 2;
    REQUIRE_OK(ctx, lpb_target_validate_v2(ctx, &req, &reader, &res));
    if (res.base.structural_status != 1 || res.base.generic_media_status != 1) {
        throw std::runtime_error(
            "Target validation rejected: structural=" + std::to_string(res.base.structural_status) +
            " media=" + std::to_string(res.base.generic_media_status) +
            " cat=" + std::to_string(res.base.failure_category) +
            " stage=" + std::to_string(res.base.failure_stage) +
            " rule=" + std::to_string(res.base.rule_id) +
            " detail=" + last_error_text(ctx));
    }
    return res;
}

// =========================================================================
// Test 1: Xiaomi 18 Pro MiCamera:XMPMeta with leading <?xml ... ?>
// =========================================================================
void test_xiaomi18_micamera_xmpmeta(lpb_context* ctx, const fs::path& dir) {
    const bytes vid = build_cfr_h264_video(false);
    const auto make_v2_xiaomi_xmp = [&](const std::string& escaped_micamera) {
        return std::string(
            "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\">"
            "<rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">"
            "<rdf:Description rdf:about=\"\" "
            "xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" "
            "xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" "
            "xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" "
            "xmlns:MiCamera=\"http://ns.xiaomi.com/photos/1.0/camera/\" "
            "GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\" "
            "GCamera:MotionPhotoPresentationTimestampUs=\"1000000\" "
            "MiCamera:XMPMeta=\"") + escaped_micamera + "\">"
            "<Container:Directory><rdf:Seq>"
            "<rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Semantic=\"Primary\" Item:Mime=\"image/jpeg\" Item:Length=\"0\" Item:Padding=\"0\"/></rdf:li>"
            "<rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Semantic=\"MotionPhoto\" Item:Mime=\"video/mp4\" Item:Length=\"" +
            std::to_string(vid.size()) + "\" Item:Padding=\"0\"/></rdf:li>"
            "</rdf:Seq></Container:Directory>"
            "</rdf:Description></rdf:RDF></x:xmpmeta>";
    };

    // Exact MVIMG_20270101_162756.jpg Xiaomi 18 Pro zero-asset MiCamera:XMPMeta with <?xml ... ?> declaration.
    const std::string xiaomi18_meta =
        "&lt;?xml version=&apos;1.0&apos; encoding=&apos;UTF-8&apos; standalone=&apos;yes&apos; ?&gt;"
        "&lt;video_madrid_image type=&quot;701&quot; offset=&quot;0&quot; length=&quot;0&quot; "
        "width=&quot;3072&quot; height=&quot;4096&quot; paddingx=&quot;0&quot; paddingy=&quot;0&quot; "
        "location_enabled=&quot;0&quot; time_enabled=&quot;0&quot; dark=&quot;0&quot; /&gt;";

    // 1a. Inspection succeeds as Google Motion Photo V2 with 0 auxiliaries.
    {
        bytes file = minimal_jpeg_16x16(make_v2_xiaomi_xmp(xiaomi18_meta));
        append(file, vid);
        const fs::path p = write_file_bytes(dir / "xiaomi18_valid.jpg", file);
        lpb_source_media_facts facts{};
        facts.struct_size = sizeof(facts);
        REQUIRE_OK(ctx, lpb_inspect_media(ctx, to_utf8(p).c_str(), nullptr, &facts));
        REQUIRE(facts.protocol == LPB_SOURCE_PROTOCOL_GOOGLE_MOTION_PHOTO_V2);
        REQUIRE(facts.auxiliary_count == 0);
        REQUIRE(facts.motion_video.is_present == 1);
        REQUIRE(facts.motion_video.file_range.length == vid.size());
    }

    // 1b. Target writer rebasing preserves zero-asset <?xml ... ?><video_madrid_image .../> cleanly.
    {
        const std::string neutral_xmp =
            "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\">"
            "<rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">"
            "<rdf:Description rdf:about=\"\" "
            "xmlns:MiCamera=\"http://ns.xiaomi.com/photos/1.0/camera/\" "
            "MiCamera:XMPMeta=\"" + xiaomi18_meta + "\"/>"
            "</rdf:RDF></x:xmpmeta>";
        const fs::path img_p = write_file_bytes(dir / "xiaomi18_neutral.jpg", minimal_jpeg_16x16(neutral_xmp));
        const fs::path vid_p = write_file_bytes(dir / "xiaomi18_neutral.mp4", vid);
        const bytes staged = stage_single_target(
            ctx, dir, img_p, LPB_IMAGE_CONTAINER_JPEG, vid_p, LPB_VIDEO_CONTAINER_MP4,
            LPB_TARGET_GOOGLE_V2, 1, 0, true, 1000000);
        const auto vres = validate_target_v2(ctx, staged, LPB_TARGET_GOOGLE_V2, 1, 0, true, 1000000);
        REQUIRE(vres.base.observed_cover_timestamp_us == 1000000);
        const std::string out_xmp = extract_jpeg_xmp(staged);
        REQUIRE(out_xmp.find("video_madrid_image") != std::string::npos);
        REQUIRE(out_xmp.find("GCamera:MotionPhoto=\"1\"") != std::string::npos);
    }

    // 1c. Negatives must fail closed (unclosed <?xml, duplicate <?xml, missing ws after <?xml, non-zero offset/length).
    const std::array<std::string, 4> bad_metas{
        "&lt;?xml version=&apos;1.0&apos; encoding=&apos;UTF-8&apos; &lt;video_madrid_image type=&quot;701&quot; offset=&quot;0&quot; length=&quot;0&quot; /&gt;",
        "&lt;?xml version=&apos;1.0&apos; ?&gt;&lt;?xml version=&apos;1.0&apos; ?&gt;&lt;video_madrid_image type=&quot;701&quot; offset=&quot;0&quot; length=&quot;0&quot; /&gt;",
        "&lt;?xmlversion=&apos;1.0&apos;?&gt;&lt;video_madrid_image type=&quot;701&quot; offset=&quot;0&quot; length=&quot;0&quot; /&gt;",
        "&lt;?xml version=&apos;1.0&apos; encoding=&apos;UTF-8&apos; standalone=&apos;yes&apos; ?&gt;&lt;video_madrid_image type=&quot;701&quot; offset=&quot;100&quot; length=&quot;50&quot; /&gt;"
    };
    for (size_t i = 0; i < bad_metas.size(); ++i) {
        bytes file = minimal_jpeg_16x16(make_v2_xiaomi_xmp(bad_metas[i]));
        append(file, vid);
        const fs::path p = write_file_bytes(dir / ("xiaomi18_bad_" + std::to_string(i) + ".jpg"), file);
        lpb_source_media_facts facts{};
        facts.struct_size = sizeof(facts);
        REQUIRE(lpb_inspect_media(ctx, to_utf8(p).c_str(), nullptr, &facts) != LPB_RESULT_OK);
    }

    std::cout << "  [PASS] test_xiaomi18_micamera_xmpmeta\n";
}

// =========================================================================
// Test 2: target_xmp_rewrite emits rdf:about="" and Item:Padding="8"
//         with ZERO lpbSubject / lpbPrimaryPadding prefixes.
// =========================================================================
void test_xmp_rewrite_no_lpb_prefixes(lpb_context* ctx, const fs::path& dir) {
    // 2a. Build a 16x16 HDR JPEG whose <rdf:Description> omits rdf:about=""
    //     and whose Primary <Container:Item> omits Item:Padding (exact Honor/Huawei pattern).
    const std::string gm_xmp =
        "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\">"
        "<rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">"
        "<rdf:Description rdf:about=\"\" "
        "xmlns:hdrgm=\"http://ns.adobe.com/hdr-gain-map/1.0/\" "
        "hdrgm:Version=\"1.0\" hdrgm:GainMapMax=\"2.0\" hdrgm:HDRCapacityMax=\"2.0\"/>"
        "</rdf:RDF></x:xmpmeta>";
    const bytes gm_jpeg = minimal_jpeg_16x16(gm_xmp);

    const std::string primary_xmp =
        "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\">"
        "<rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">"
        "<rdf:Description "
        "xmlns:hdrgm=\"http://ns.adobe.com/hdr-gain-map/1.0/\" "
        "xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" "
        "xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" "
        "hdrgm:Version=\"1.0\">"
        "<Container:Directory><rdf:Seq>"
        "<rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Semantic=\"Primary\" Item:Mime=\"image/jpeg\"/></rdf:li>"
        "<rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Semantic=\"GainMap\" Item:Mime=\"image/jpeg\" Item:Length=\"" +
        std::to_string(gm_jpeg.size()) + "\"/></rdf:li>"
        "</rdf:Seq></Container:Directory>"
        "</rdf:Description></rdf:RDF></x:xmpmeta>";

    bytes hdr_jpeg = minimal_jpeg_16x16(primary_xmp);
    append(hdr_jpeg, gm_jpeg);
    const fs::path hdr_jpg_path = write_file_bytes(dir / "hdr_no_about_no_padding.jpg", hdr_jpeg);

    lpb_source_media_facts src_facts{};
    src_facts.struct_size = sizeof(src_facts);
    REQUIRE_OK(ctx, lpb_inspect_media(ctx, to_utf8(hdr_jpg_path).c_str(), nullptr, &src_facts));
    REQUIRE(src_facts.gain_map.is_present == 1 && src_facts.auxiliary_count == 1);

    const auto& src_aux = src_facts.auxiliary_items[src_facts.gain_map.auxiliary_index];
    const auto src_id = file_identity_of(hdr_jpg_path);
    const auto src_sha = sha256_of(hdr_jpeg);

    lpb_hdr_gainmap_conversion_request_v1 conv_req{};
    conv_req.struct_size = sizeof(conv_req);
    conv_req.api_version = 1;
    conv_req.source_container = LPB_IMAGE_CONTAINER_JPEG;
    conv_req.target_semantic = LPB_HDR_GAINMAP_TARGET_HEIC_GAINMAP_AUXILIARY;
    conv_req.quality = 90;
    conv_req.hdr_output_policy = 0;
    conv_req.item_id = src_facts.gain_map.item_id;
    conv_req.auxiliary_index = src_facts.gain_map.auxiliary_index;
    conv_req.representation = src_facts.gain_map.representation;
    conv_req.ownership = src_facts.gain_map.ownership;
    conv_req.owner_artifact_role = src_facts.gain_map.owner_artifact_role;
    conv_req.source_range = src_facts.gain_map.file_range;
    conv_req.expected_volume_serial = src_id.volume_serial;
    conv_req.expected_link_count = src_id.link_count;
    conv_req.expected_file_index = src_id.file_index;
    conv_req.expected_file_size = src_id.file_size;
    std::memcpy(conv_req.source_sha256, src_sha.data(), 32);
    std::memcpy(conv_req.primary_sha256, src_facts.primary_sha256, 32);
    std::memcpy(conv_req.gainmap_sha256, src_aux.sha256, 32);
    copy_utf8_field(conv_req.stable_identity, sizeof(conv_req.stable_identity), src_aux.stable_identity);
    copy_utf8_field(conv_req.inspected_stable_identity, sizeof(conv_req.inspected_stable_identity), src_aux.stable_identity);
    copy_utf8_field(conv_req.semantic, sizeof(conv_req.semantic), src_aux.semantic);
    copy_utf8_field(conv_req.owner_identity, sizeof(conv_req.owner_identity), src_aux.owner_identity);
    copy_utf8_field(conv_req.inspected_owner_identity, sizeof(conv_req.inspected_owner_identity), src_aux.owner_identity);
    copy_utf8_field(conv_req.relationship, sizeof(conv_req.relationship), src_aux.relationship);

    const fs::path hdr_heic_path = dir / "hdr_converted.heic";
    lpb_hdr_gainmap_conversion_result_v1 conv_res{};
    conv_res.struct_size = sizeof(conv_res);
    conv_res.api_version = 1;
    REQUIRE_OK(ctx, lpb_stage_hdr_gainmap_v1(
        ctx, to_utf8(hdr_jpg_path).c_str(), to_utf8(hdr_heic_path).c_str(), &conv_req, &conv_res));
    REQUIRE_OK(ctx, lpb_commit_hdr_gainmap_v1(ctx, conv_res.transaction_token));

    // Verify normalize_bound_primary_subject emitted rdf:about="" and zero lpbSubject/lpbPrimaryPadding.
    bytes heic_bytes = read_file_bytes(hdr_heic_path);
    uint64_t xmp_off = 0, xmp_len = 0;
    REQUIRE_OK(ctx, lpb_heif_locate_xmp_item(ctx, heic_bytes.data(), heic_bytes.size(), &xmp_off, &xmp_len));
    REQUIRE(xmp_len > 0 && xmp_off <= heic_bytes.size() && xmp_len <= heic_bytes.size() - xmp_off);
    const std::string heic_xmp(
        reinterpret_cast<const char*>(heic_bytes.data() + static_cast<size_t>(xmp_off)),
        static_cast<size_t>(xmp_len));
    REQUIRE(heic_xmp.find("rdf:about=\"\"") != std::string::npos);
    REQUIRE(heic_xmp.find("Item:Padding=\"0\"") != std::string::npos);
    REQUIRE(heic_xmp.find("lpbSubject") == std::string::npos);
    REQUIRE(heic_xmp.find("lpbPrimaryPadding") == std::string::npos);

    // 2b. Blank out Item:Padding="0" in place (preserving iloc size/offsets) so the HEIC Primary item
    //     has NO Item:Padding attribute, then stage Google V2 HEIC+MOV (primary_padding = 8).
    //     rewrite_target_primary_padding must insert Item:Padding="8" without lpbPrimaryPadding!
    constexpr std::string_view pad_attr = " Item:Padding=\"0\"";
    const size_t pad_pos = heic_xmp.find(pad_attr);
    REQUIRE(pad_pos != std::string::npos);
    std::fill_n(
        heic_bytes.begin() + static_cast<ptrdiff_t>(xmp_off + pad_pos),
        pad_attr.size(),
        static_cast<uint8_t>(' '));
    const fs::path heic_no_pad_path = write_file_bytes(dir / "hdr_heic_no_padding.heic", heic_bytes);

    lpb_source_media_facts heic_facts{};
    heic_facts.struct_size = sizeof(heic_facts);
    REQUIRE_OK(ctx, lpb_inspect_media(ctx, to_utf8(heic_no_pad_path).c_str(), nullptr, &heic_facts));
    REQUIRE(heic_facts.auxiliary_count == 1 && heic_facts.gain_map.is_present == 1);
    const auto& heic_aux = heic_facts.auxiliary_items[heic_facts.gain_map.auxiliary_index];

    lpb_target_auxiliary_v2 writer_aux{};
    writer_aux.struct_size = sizeof(writer_aux);
    writer_aux.version = 2;
    writer_aux.representation = 1; // Embedded
    writer_aux.selector_kind = 2;  // HEIF item ID
    writer_aux.selector_id = heic_aux.item_id;
    writer_aux.owner_index = 0;
    writer_aux.embedded_offset = heic_aux.file_range.offset;
    writer_aux.byte_length = heic_aux.file_range.length;
    std::memcpy(writer_aux.sha256, heic_aux.sha256, 32);
    copy_utf8_field(writer_aux.stable_identity, sizeof(writer_aux.stable_identity), heic_aux.stable_identity);
    copy_utf8_field(writer_aux.owner_identity, sizeof(writer_aux.owner_identity), heic_aux.owner_identity);
    copy_utf8_field(writer_aux.semantic, sizeof(writer_aux.semantic), heic_aux.semantic);
    copy_utf8_field(writer_aux.relationship, sizeof(writer_aux.relationship), heic_aux.relationship);

    const bytes mov = build_cfr_h264_video(true);
    const fs::path mov_path = write_file_bytes(dir / "hdr_motion.mov", mov);
    const bytes staged_heic = stage_single_target(
        ctx, dir, heic_no_pad_path, LPB_IMAGE_CONTAINER_HEIC, mov_path, LPB_VIDEO_CONTAINER_MOV,
        LPB_TARGET_GOOGLE_V2, 1, 3, true, 1000000, &writer_aux, 1);

    lpb_target_auxiliary_expectation_v2 val_aux{};
    val_aux.struct_size = sizeof(val_aux);
    val_aux.version = 2;
    val_aux.semantic = 1; // GainMap
    val_aux.container = LPB_IMAGE_CONTAINER_HEIC;
    val_aux.byte_length = heic_aux.file_range.length;
    std::memcpy(val_aux.sha256, heic_aux.sha256, 32);
    const auto vres = validate_target_v2(
        ctx, staged_heic, LPB_TARGET_GOOGLE_V2, 1, 3, true, 1000000, &val_aux, 1);
    REQUIRE(vres.base.observed_cover_timestamp_us == 1000000);
    REQUIRE(vres.base.primary_length > 0 && vres.base.primary_length <= staged_heic.size());

    uint64_t out_xmp_off = 0, out_xmp_len = 0;
    REQUIRE_OK(ctx, lpb_heif_locate_xmp_item(
        ctx, staged_heic.data(), static_cast<size_t>(vres.base.primary_length), &out_xmp_off, &out_xmp_len));
    const std::string out_xmp(
        reinterpret_cast<const char*>(staged_heic.data() + static_cast<size_t>(out_xmp_off)),
        static_cast<size_t>(out_xmp_len));
    REQUIRE(out_xmp.find("rdf:about=\"\"") != std::string::npos);
    REQUIRE(out_xmp.find("Item:Padding=\"8\"") != std::string::npos);
    REQUIRE(out_xmp.find("lpbSubject") == std::string::npos);
    REQUIRE(out_xmp.find("lpbPrimaryPadding") == std::string::npos);
    const size_t dir_pos = out_xmp.find("<Container:Directory");
    REQUIRE(dir_pos != std::string::npos);
    const std::string_view dir_xml = std::string_view(out_xmp).substr(dir_pos);
    REQUIRE(dir_xml.find("Item:Semantic=\"MotionPhoto\"") != std::string_view::npos);
    REQUIRE(dir_xml.find("Item:Padding=\"0\"") != std::string_view::npos);
    REQUIRE(dir_xml.find("xmlns:rdf=") == std::string_view::npos);
    REQUIRE(dir_xml.find("xmlns:Container=") == std::string_view::npos);
    REQUIRE(dir_xml.find("xmlns:Item=") == std::string_view::npos);

    std::cout << "  [PASS] test_xmp_rewrite_no_lpb_prefixes\n";
}

// =========================================================================
// Test 3: Google V2 XMP hygiene, dead xmlns:VCamera strip, foreign trailing
//         UUID stripping (vivo + Honor), matching-target preservation,
//         and EOF timestamp clamping (2,999,000 -> 2,960,000 us).
// =========================================================================
void test_google_v2_xmp_uuid_strip_and_eof_clamp(lpb_context* ctx, const fs::path& dir) {
    const bytes base_mp4 = build_cfr_h264_video(false);
    const bytes vivo_estream = make_vivo_estream_uuid();
    const bytes vivo_extinfo = make_ordinary_vivo_extinfo_uuid();
    const bytes honor_matrix = make_honor_extend_type_matrix_uuid();

    const std::string neutral_xmp =
        "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\">"
        "<rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">"
        "<rdf:Description rdf:about=\"\" "
        "xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" "
        "xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\">"
        "<Container:Directory><rdf:Seq>"
        "<rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Semantic=\"Primary\" Item:Mime=\"image/jpeg\" Item:Length=\"0\" Item:Padding=\"0\"/></rdf:li>"
        "</rdf:Seq></Container:Directory>"
        "</rdf:Description></rdf:RDF></x:xmpmeta>";
    const fs::path neutral_jpg_path = write_file_bytes(dir / "neutral_primary.jpg", minimal_jpeg_16x16(neutral_xmp));

    // 3a. Google V2 target with vivo + Honor trailing UUIDs AND EOF cover_us = 2,999,000 (> last_frame_pts_us 2,960,000).
    {
        bytes polluted_mp4 = base_mp4;
        append(polluted_mp4, vivo_estream);
        append(polluted_mp4, vivo_extinfo);
        append(polluted_mp4, honor_matrix);
        const fs::path polluted_mp4_path = write_file_bytes(dir / "polluted_all.mp4", polluted_mp4);

        const bytes staged = stage_single_target(
            ctx, dir, neutral_jpg_path, LPB_IMAGE_CONTAINER_JPEG, polluted_mp4_path, LPB_VIDEO_CONTAINER_MP4,
            LPB_TARGET_GOOGLE_V2, 1, 0, true, 2999000);

        // Validator accepts both original EOF request (2999000) and clamped last-frame PTS (2960000),
        // and truthfully reports observed_cover_timestamp_us == 2960000.
        const auto vres_eof = validate_target_v2(ctx, staged, LPB_TARGET_GOOGLE_V2, 1, 0, true, 2999000);
        REQUIRE(vres_eof.base.observed_cover_timestamp_us == 2960000);
        REQUIRE(vres_eof.base.video_length == base_mp4.size());

        const auto vres_clamped = validate_target_v2(ctx, staged, LPB_TARGET_GOOGLE_V2, 1, 0, true, 2960000);
        REQUIRE(vres_clamped.base.observed_cover_timestamp_us == 2960000);
        REQUIRE(vres_clamped.base.video_length == base_mp4.size());

        // Inspect XMP: Item:Padding="0" on MotionPhoto, clamped 2960000, zero redundant inline xmlns.
        const std::string out_xmp = extract_jpeg_xmp(staged);
        REQUIRE(out_xmp.find("GCamera:MotionPhotoPresentationTimestampUs=\"2960000\"") != std::string::npos);
        REQUIRE(out_xmp.find("2999000") == std::string::npos);
        const size_t motion_pos = out_xmp.find("Item:Semantic=\"MotionPhoto\"");
        REQUIRE(motion_pos != std::string::npos);
        const size_t motion_end = out_xmp.find("/>", motion_pos);
        REQUIRE(motion_end != std::string::npos);
        const std::string_view motion_tag = std::string_view(out_xmp).substr(motion_pos, motion_end - motion_pos);
        REQUIRE(motion_tag.find("Item:Padding=\"0\"") != std::string_view::npos);
        REQUIRE(motion_tag.find("Item:Length=\"" + std::to_string(base_mp4.size()) + "\"") != std::string_view::npos);
        const size_t dir_pos = out_xmp.find("<Container:Directory");
        REQUIRE(dir_pos != std::string::npos);
        const std::string_view dir_xml = std::string_view(out_xmp).substr(dir_pos);
        REQUIRE(dir_xml.find("xmlns:rdf=") == std::string_view::npos);
        REQUIRE(dir_xml.find("xmlns:Container=") == std::string_view::npos);
        REQUIRE(dir_xml.find("xmlns:Item=") == std::string_view::npos);

        // Verify trailing foreign vendor UUID boxes were completely stripped (exact match with base_mp4).
        REQUIRE(!contains_bytes(staged, "vivoMediaEStream"));
        REQUIRE(!contains_bytes(staged, "vivoMediaExtInfo"));
        REQUIRE(!contains_bytes(staged, "cameralbum!"));
        REQUIRE(!contains_bytes(staged, "extend_type_matr"));
        const bytes extracted_video(
            staged.begin() + static_cast<ptrdiff_t>(vres_clamped.base.video_offset),
            staged.begin() + static_cast<ptrdiff_t>(vres_clamped.base.video_offset + vres_clamped.base.video_length));
        REQUIRE(extracted_video == base_mp4);

        // Re-inspect staged Google V2 file via public Inspector.
        const fs::path staged_path = write_file_bytes(dir / "gv2_out.jpg", staged);
        lpb_source_media_facts re_facts{};
        re_facts.struct_size = sizeof(re_facts);
        REQUIRE_OK(ctx, lpb_inspect_media(ctx, to_utf8(staged_path).c_str(), nullptr, &re_facts));
        REQUIRE(re_facts.protocol == LPB_SOURCE_PROTOCOL_GOOGLE_MOTION_PHOTO_V2);
        REQUIRE(re_facts.timing.cover_timestamp_us == 2960000);
    }

    // 3b. vivo target preserves vivoMediaEStream + ordinary vivoMediaExtInfo while stripping Honor extend_type_matr,
    //     AND full P2->P3 cleanup of the resulting vivo X300 Live Photo strips dead xmlns:VCamera!
    {
        bytes vivo_plus_honor_mp4 = base_mp4;
        append(vivo_plus_honor_mp4, vivo_estream);
        append(vivo_plus_honor_mp4, vivo_extinfo);
        append(vivo_plus_honor_mp4, honor_matrix);
        const fs::path vivo_in_mp4 = write_file_bytes(dir / "vivo_plus_honor.mp4", vivo_plus_honor_mp4);

        const bytes staged_vivo = stage_single_target(
            ctx, dir, neutral_jpg_path, LPB_IMAGE_CONTAINER_JPEG, vivo_in_mp4, LPB_VIDEO_CONTAINER_MP4,
            LPB_TARGET_VIVO_MODERN, 1, 0, true, 1000000);
        static_cast<void>(validate_target_v2(ctx, staged_vivo, LPB_TARGET_VIVO_MODERN, 1, 0, true, 1000000));
        REQUIRE(contains_bytes(staged_vivo, "vivoMediaEStream"));
        REQUIRE(contains_bytes(staged_vivo, "vivoMediaExtInfo"));
        REQUIRE(contains_bytes(staged_vivo, "takenmodel"));
        REQUIRE(!contains_bytes(staged_vivo, "extend_type_matr"));

        const std::string vivo_xmp = extract_jpeg_xmp(staged_vivo);
        REQUIRE(vivo_xmp.find("xmlns:VCamera=") != std::string::npos);
        REQUIRE(vivo_xmp.find("VCamera:VMotionPhotoVersion=\"1\"") != std::string::npos);

        // Run full P2->P3 cleanup authority chain on staged_vivo -> dead xmlns:VCamera must be stripped!
        const fs::path vivo_file = write_file_bytes(dir / "vivo_source.jpg", staged_vivo);
        lpb_source_media_facts facts{};
        facts.struct_size = sizeof(facts);
        lpb_extraction_plan* ext_plan = nullptr;
        std::array<lpb_confirmed_residue, 32> residues{};
        for (auto& r : residues) r.struct_size = sizeof(r);
        size_t residue_count = 0;
        uint64_t ext_gen = 0;
        REQUIRE_OK(ctx, lpb_inspect_media_with_plan(
            ctx, to_utf8(vivo_file).c_str(), nullptr, &facts, &ext_plan,
            residues.data(), residues.size(), &residue_count, &ext_gen));
        REQUIRE(facts.protocol == LPB_SOURCE_PROTOCOL_VIVO_X300 && ext_plan != nullptr);

        const fs::path ext_img = dir / "vivo_ext.jpg";
        const fs::path ext_vid = dir / "vivo_ext.mp4";
        REQUIRE_OK(ctx, lpb_claim_extraction_plan(ctx, ext_plan, ext_gen));
        REQUIRE_OK(ctx, lpb_extract_media_with_plan_outputs_v2(
            ctx, ext_plan, to_utf8(vivo_file).c_str(), nullptr,
            to_utf8(ext_img).c_str(), to_utf8(ext_vid).c_str(), nullptr, nullptr, nullptr, 0));
        REQUIRE_OK(ctx, lpb_verify_extraction_outputs(ctx, ext_plan, ext_gen));

        lpb_cleanup_plan* clean_plan = nullptr;
        uint64_t clean_gen = 0;
        REQUIRE_OK(ctx, lpb_issue_cleanup_plan(ctx, ext_plan, ext_gen, &clean_plan, &clean_gen));
        REQUIRE_OK(ctx, lpb_finish_extraction_plan(ctx, ext_plan, ext_gen));
        REQUIRE_OK(ctx, lpb_release_extraction_plan(ctx, ext_plan));

        const fs::path clean_img = dir / "vivo_clean.jpg";
        const fs::path clean_vid = dir / "vivo_clean.mp4";
        std::array<lpb_removed_protocol_fact, 32> removed{};
        for (auto& rf : removed) rf.struct_size = sizeof(rf);
        size_t removed_count = 0;
        REQUIRE_OK(ctx, lpb_claim_cleanup_plan(ctx, clean_plan, clean_gen));
        REQUIRE_OK(ctx, lpb_clean_source_protocol_with_cleanup_plan(
            ctx, clean_plan, clean_gen,
            to_utf8(ext_img).c_str(), to_utf8(ext_vid).c_str(), nullptr,
            to_utf8(clean_img).c_str(), to_utf8(clean_vid).c_str(),
            removed.data(), removed.size(), &removed_count));
        REQUIRE_OK(ctx, lpb_finish_cleanup_plan(ctx, clean_plan, clean_gen));
        REQUIRE_OK(ctx, lpb_release_cleanup_plan(ctx, clean_plan));

        const bytes cleaned_jpg_bytes = read_file_bytes(clean_img);
        const std::string cleaned_xmp = extract_jpeg_xmp(cleaned_jpg_bytes);
        REQUIRE(cleaned_xmp.find("xmlns:VCamera") == std::string::npos);
        REQUIRE(cleaned_xmp.find("VCamera:") == std::string::npos);
        REQUIRE(cleaned_xmp.find("GCamera:MotionPhoto") == std::string::npos);

        // Retarget cleaned vivo artifacts to Google V2: zero dead xmlns:VCamera & zero leaked vivo boxes!
        const bytes retargeted_gv2 = stage_single_target(
            ctx, dir, clean_img, LPB_IMAGE_CONTAINER_JPEG, clean_vid, LPB_VIDEO_CONTAINER_MP4,
            LPB_TARGET_GOOGLE_V2, 1, 0, true, 1000000);
        static_cast<void>(validate_target_v2(ctx, retargeted_gv2, LPB_TARGET_GOOGLE_V2, 1, 0, true, 1000000));
        const std::string retargeted_xmp = extract_jpeg_xmp(retargeted_gv2);
        REQUIRE(retargeted_xmp.find("xmlns:VCamera") == std::string::npos);
        REQUIRE(!contains_bytes(retargeted_gv2, "vivoMediaEStream"));
        REQUIRE(!contains_bytes(retargeted_gv2, "vivoMediaExtInfo"));
    }

    // 3c. Huawei/Honor target preserves Honor extend_type_matr while stripping trailing vivo UUIDs.
    {
        bytes honor_plus_vivo_mp4 = base_mp4;
        append(honor_plus_vivo_mp4, honor_matrix);
        append(honor_plus_vivo_mp4, vivo_estream);
        append(honor_plus_vivo_mp4, vivo_extinfo);
        const fs::path hw_in_mp4 = write_file_bytes(dir / "honor_plus_vivo.mp4", honor_plus_vivo_mp4);

        const bytes staged_hw = stage_single_target(
            ctx, dir, neutral_jpg_path, LPB_IMAGE_CONTAINER_JPEG, hw_in_mp4, LPB_VIDEO_CONTAINER_MP4,
            LPB_TARGET_HUAWEI, 1, 0, true, 1000000);
        static_cast<void>(validate_target_v2(ctx, staged_hw, LPB_TARGET_HUAWEI, 1, 0, true, 1000000));
        REQUIRE(contains_bytes(staged_hw, "extend_type_matr"));
        REQUIRE(!contains_bytes(staged_hw, "vivoMediaEStream"));
        REQUIRE(!contains_bytes(staged_hw, "vivoMediaExtInfo"));
        REQUIRE(!contains_bytes(staged_hw, "cameralbum!"));
    }

    // 3d. P2-2: Inspector rejects nonzero MotionPhoto Item:Padding symmetrically with target_validator_v2.
    {
        const auto make_gv2_with_motion_padding = [&](std::string_view padding_attr) {
            return std::string(
                "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\">"
                "<rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">"
                "<rdf:Description rdf:about=\"\" "
                "xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" "
                "xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" "
                "xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" "
                "GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\" "
                "GCamera:MotionPhotoPresentationTimestampUs=\"1000000\">"
                "<Container:Directory><rdf:Seq>"
                "<rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Semantic=\"Primary\" Item:Mime=\"image/jpeg\" Item:Length=\"0\" Item:Padding=\"0\"/></rdf:li>"
                "<rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Semantic=\"MotionPhoto\" Item:Mime=\"video/mp4\" Item:Length=\"") +
                std::to_string(base_mp4.size()) + "\"" + std::string(padding_attr) + "/></rdf:li>"
                "</rdf:Seq></Container:Directory>"
                "</rdf:Description></rdf:RDF></x:xmpmeta>";
        };

        // Nonzero MotionPhoto Item:Padding="4" must fail closed.
        {
            bytes bad = minimal_jpeg_16x16(make_gv2_with_motion_padding(" Item:Padding=\"4\""));
            append(bad, base_mp4);
            const fs::path p = write_file_bytes(dir / "gv2_nonzero_motion_padding.jpg", bad);
            lpb_source_media_facts facts{};
            facts.struct_size = sizeof(facts);
            REQUIRE(lpb_inspect_media(ctx, to_utf8(p).c_str(), nullptr, &facts) != LPB_RESULT_OK);
        }
        // Zero and omitted MotionPhoto Item:Padding remain valid.
        for (const auto& [fname, attr] : std::array<std::pair<const char*, const char*>, 2>{{
                {"gv2_zero_motion_padding.jpg", " Item:Padding=\"0\""},
                {"gv2_absent_motion_padding.jpg", ""}}}) {
            bytes ok = minimal_jpeg_16x16(make_gv2_with_motion_padding(attr));
            append(ok, base_mp4);
            const fs::path p = write_file_bytes(dir / fname, ok);
            lpb_source_media_facts facts{};
            facts.struct_size = sizeof(facts);
            REQUIRE_OK(ctx, lpb_inspect_media(ctx, to_utf8(p).c_str(), nullptr, &facts));
            REQUIRE(facts.protocol == LPB_SOURCE_PROTOCOL_GOOGLE_MOTION_PHOTO_V2);
        }
    }

    std::cout << "  [PASS] test_google_v2_xmp_uuid_strip_and_eof_clamp\n";
}

} // namespace

int main() {
    try {
        context_guard ctx_owner;
        const temp_dir_guard dir_owner(
            fs::temp_directory_path() / ("lpb_w3_xiaomi_gv2_tests_" + std::to_string(GetCurrentProcessId())));

        test_xiaomi18_micamera_xmpmeta(ctx_owner.ctx, dir_owner.dir);
        test_xmp_rewrite_no_lpb_prefixes(ctx_owner.ctx, dir_owner.dir);
        test_google_v2_xmp_uuid_strip_and_eof_clamp(ctx_owner.ctx, dir_owner.dir);

        std::cout << "w3_xiaomi_gv2_tests: ALL PASS\n";
        return 0;
    } catch (const std::exception& ex) {
        std::cerr << "w3_xiaomi_gv2_tests FAILED: " << ex.what() << "\n";
        return 1;
    }
}
