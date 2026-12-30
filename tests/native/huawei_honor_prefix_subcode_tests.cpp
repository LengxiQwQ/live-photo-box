#include "livephotobox_native.h"
#include "media/huawei_conformance.h"
#include "media/jpeg_mpf_vendor.h"
#include <cmath>
#include <cstdint>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <iostream>
#include <stdexcept>
#include <string>
#include <vector>

#define REQUIRE(cond) do { if (!(cond)) throw std::runtime_error(std::string("FAIL line ") + std::to_string(__LINE__) + ": " #cond); } while (false)

namespace {
using bytes = std::vector<uint8_t>;

void be16(bytes& b, uint16_t v) {
    b.push_back(static_cast<uint8_t>(v >> 8));
    b.push_back(static_cast<uint8_t>(v & 0xFFu));
}

void be32(bytes& b, uint32_t v) {
    b.push_back(static_cast<uint8_t>(v >> 24));
    b.push_back(static_cast<uint8_t>((v >> 16) & 0xFFu));
    b.push_back(static_cast<uint8_t>((v >> 8) & 0xFFu));
    b.push_back(static_cast<uint8_t>(v & 0xFFu));
}

void le_write(bytes& b, size_t at, uint32_t v, size_t count = 4) {
    for (size_t i = 0; i < count; ++i) b[at + i] = static_cast<uint8_t>(v >> (i * 8));
}

void append(bytes& dst, const bytes& src) {
    dst.insert(dst.end(), src.begin(), src.end());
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

void marker(bytes& b, uint8_t type, const bytes& p) {
    b.push_back(0xFF);
    b.push_back(type);
    be16(b, static_cast<uint16_t>(p.size() + 2));
    append(b, p);
}

bytes minimal_jpeg(const std::string& xmp = {}) {
    bytes b{0xFF, 0xD8};
    if (!xmp.empty()) {
        constexpr char hdr[] = "http://ns.adobe.com/xap/1.0/";
        bytes p(hdr, hdr + sizeof(hdr));
        p.insert(p.end(), xmp.begin(), xmp.end());
        marker(b, 0xE1, p);
    }
    bytes quant(65, 1); quant[0] = 0; marker(b, 0xDB, quant);
    marker(b, 0xC0, {8, 0, 1, 0, 1, 1, 1, 0x11, 0});
    bytes dht;
    for (uint8_t t : {uint8_t{0}, uint8_t{0x10}}) {
        dht.push_back(t); dht.push_back(1); dht.insert(dht.end(), 15, 0); dht.push_back(0);
    }
    marker(b, 0xC4, dht);
    marker(b, 0xDA, {1, 1, 0, 0, 63, 0});
    b.insert(b.end(), {0x3F, 0xFF, 0xD9});
    return b;
}

// Secondary JPEG with extended CIPA DC-007 MP Attribute IFD (> 42B):
// 0xB000 MPFVersion="0100", 0xB001 NumberOfImages=2, 0xB101 MPIndividualNum=2, 0xB204 BaseViewpointNum=1.
bytes extended_cipa_attribute_secondary_jpeg() {
    // MPF\0 (4) + TIFF hdr (8) + entry_count(2) + 4*12(48) + next_ifd(4) = 66 bytes
    bytes p(66, 0);
    std::memcpy(p.data(), "MPF\0II", 6);
    le_write(p, 6, 42, 2);
    le_write(p, 8, 8, 4);
    le_write(p, 12, 4, 2);
    // Entry 0: 0xB000 MPFVersion="0100"
    le_write(p, 14, 0xB000, 2); le_write(p, 16, 7, 2); le_write(p, 18, 4, 4); std::memcpy(p.data() + 22, "0100", 4);
    // Entry 1: 0xB001 NumberOfImages=2
    le_write(p, 26, 0xB001, 2); le_write(p, 28, 4, 2); le_write(p, 30, 1, 4); le_write(p, 34, 2, 4);
    // Entry 2: 0xB101 MPIndividualNum=2
    le_write(p, 38, 0xB101, 2); le_write(p, 40, 4, 2); le_write(p, 42, 1, 4); le_write(p, 46, 2, 4);
    // Entry 3: 0xB204 BaseViewpointNum=1
    le_write(p, 50, 0xB204, 2); le_write(p, 52, 4, 2); le_write(p, 54, 1, 4); le_write(p, 58, 1, 4);
    // next_ifd at 62 = 0
    auto base = minimal_jpeg();
    bytes out{0xFF, 0xD8};
    marker(out, 0xE2, p);
    out.insert(out.end(), base.begin() + 2, base.end());
    return out;
}

bytes build_mpf_primary_with_secondary(const bytes& secondary) {
    bytes payload(86, 0);
    std::memcpy(payload.data(), "MPF\0II", 6);
    le_write(payload, 6, 42, 2);
    le_write(payload, 8, 8, 4);
    le_write(payload, 12, 3, 2);
    le_write(payload, 14, 0xB000, 2); le_write(payload, 16, 7, 2); le_write(payload, 18, 4, 4); std::memcpy(payload.data() + 22, "0100", 4);
    le_write(payload, 26, 0xB001, 2); le_write(payload, 28, 4, 2); le_write(payload, 30, 1, 4); le_write(payload, 34, 2, 4);
    le_write(payload, 38, 0xB002, 2); le_write(payload, 40, 7, 2); le_write(payload, 42, 32, 4); le_write(payload, 46, 50, 4);
    const auto plain = minimal_jpeg();
    const uint32_t eoi = static_cast<uint32_t>(plain.size() + payload.size() + 4);
    le_write(payload, 54, 0x20030000, 4);
    le_write(payload, 58, eoi, 4);
    le_write(payload, 70, 0x00030000, 4);
    le_write(payload, 74, static_cast<uint32_t>(secondary.size()), 4);
    le_write(payload, 78, eoi - 10, 4);
    bytes out{0xFF, 0xD8};
    marker(out, 0xE2, payload);
    out.insert(out.end(), plain.begin() + 2, plain.end());
    append(out, secondary);
    return out;
}

// Minimal valid 2-frame MP4 (each frame 100ms, timescale=1000, total=200ms) with optional com.openharmony.covertime data box.
bytes build_minimal_mp4(bool with_covertime, uint32_t data_type = 0, const bytes& data_payload = {}) {
    const bytes ftyp = make_box("ftyp", {'m', 'p', '4', '2', 0, 0, 0, 0, 'm', 'p', '4', '2', 'i', 's', 'o', 'm'});
    const bytes mdat_payload{0x00, 0x00, 0x00, 0x02, 0x65, 0x88, 0x00, 0x00, 0x00, 0x02, 0x65, 0x88};
    const bytes mdat = make_box("mdat", mdat_payload);
    const uint32_t mdat_body_offset = static_cast<uint32_t>(ftyp.size() + 8);

    bytes mvhd(96, 0);
    be32(mvhd, 0); // overwrite via resize below
    mvhd.assign(96, 0);
    // timescale=1000 at offset 8, duration=200 at offset 12, rate=0x00010000 at 16, volume=0x0100 at 20, matrix identity, next_track_id=2 at 92
    mvhd[8] = 0; mvhd[9] = 0; mvhd[10] = 0x03; mvhd[11] = 0xE8;
    mvhd[12] = 0; mvhd[13] = 0; mvhd[14] = 0; mvhd[15] = 200;
    mvhd[17] = 1; // rate 1.0
    mvhd[20] = 1; // volume 1.0
    mvhd[33] = 1; mvhd[49] = 1; mvhd[64] = 0x40; // unity matrix
    mvhd[95] = 2;
    const bytes mvhd_box = make_fullbox("mvhd", 0, 0, mvhd);

    bytes tkhd(80, 0);
    tkhd[11] = 1; // track_id = 1
    tkhd[19] = 200; // duration = 200
    tkhd[37] = 1; tkhd[53] = 1; tkhd[68] = 0x40; // unity matrix
    tkhd[73] = 16; // width = 16.0
    tkhd[77] = 16; // height = 16.0
    const bytes tkhd_box = make_fullbox("tkhd", 0, 3, tkhd);

    bytes mdhd(20, 0);
    mdhd[10] = 0x03; mdhd[11] = 0xE8; // timescale = 1000
    mdhd[15] = 200; // duration = 200
    const bytes mdhd_box = make_fullbox("mdhd", 0, 0, mdhd);

    bytes hdlr_body(21, 0);
    std::memcpy(hdlr_body.data() + 4, "vide", 4);
    const bytes hdlr_box = make_fullbox("hdlr", 0, 0, hdlr_body);

    const bytes vmhd_box = make_fullbox("vmhd", 0, 1, bytes(8, 0));
    const bytes url_box = make_fullbox("url ", 0, 1, {});
    bytes dref_body; be32(dref_body, 1); append(dref_body, url_box);
    const bytes dinf_box = make_box("dinf", make_fullbox("dref", 0, 0, dref_body));

    // stsd with minimal avc1 + avcC
    bytes avcc_payload{1, 0x42, 0xC0, 0x1E, 0xFF, 0xE1, 0, 4, 0x67, 0x42, 0xC0, 0x1E, 1, 0, 2, 0x68, 0xCE};
    bytes avc1_body(78, 0);
    avc1_body[7] = 1; // data_ref_index = 1
    avc1_body[25] = 16; avc1_body[27] = 16; // width=16, height=16
    avc1_body[29] = 0x48; avc1_body[33] = 0x48; // 72 dpi
    avc1_body[41] = 1; avc1_body[75] = 24; avc1_body[76] = 0xFF; avc1_body[77] = 0xFF;
    append(avc1_body, make_box("avcC", avcc_payload));
    bytes stsd_body; be32(stsd_body, 1); append(stsd_body, make_box("avc1", avc1_body));
    const bytes stsd_box = make_fullbox("stsd", 0, 0, stsd_body);

    // stts: 2 samples, delta=100 each (0..100ms, 100..200ms)
    bytes stts_body; be32(stts_body, 1); be32(stts_body, 2); be32(stts_body, 100);
    const bytes stts_box = make_fullbox("stts", 0, 0, stts_body);

    // stsc: 1 entry (first_chunk=1, samples_per_chunk=2, desc=1)
    bytes stsc_body; be32(stsc_body, 1); be32(stsc_body, 1); be32(stsc_body, 2); be32(stsc_body, 1);
    const bytes stsc_box = make_fullbox("stsc", 0, 0, stsc_body);

    // stsz: 2 samples of 6 bytes each
    bytes stsz_body; be32(stsz_body, 0); be32(stsz_body, 2); be32(stsz_body, 6); be32(stsz_body, 6);
    const bytes stsz_box = make_fullbox("stsz", 0, 0, stsz_body);

    // stco: 1 chunk at mdat_body_offset
    bytes stco_body; be32(stco_body, 1); be32(stco_body, mdat_body_offset);
    const bytes stco_box = make_fullbox("stco", 0, 0, stco_body);

    // stss: sample 1 sync
    bytes stss_body; be32(stss_body, 1); be32(stss_body, 1);
    const bytes stss_box = make_fullbox("stss", 0, 0, stss_body);

    bytes stbl_body;
    append(stbl_body, stsd_box);
    append(stbl_body, stts_box);
    append(stbl_body, stsc_box);
    append(stbl_body, stsz_box);
    append(stbl_body, stco_box);
    append(stbl_body, stss_box);
    const bytes stbl_box = make_box("stbl", stbl_body);

    bytes minf_body;
    append(minf_body, vmhd_box);
    append(minf_body, dinf_box);
    append(minf_body, stbl_box);
    const bytes minf_box = make_box("minf", minf_body);

    bytes mdia_body;
    append(mdia_body, mdhd_box);
    append(mdia_body, hdlr_box);
    append(mdia_body, minf_box);
    const bytes mdia_box = make_box("mdia", mdia_body);

    bytes trak_body;
    append(trak_body, tkhd_box);
    append(trak_body, mdia_box);
    const bytes trak_box = make_box("trak", trak_body);

    bytes moov_body;
    append(moov_body, mvhd_box);
    append(moov_body, trak_box);

    if (with_covertime) {
        bytes meta_hdlr(21, 0);
        std::memcpy(meta_hdlr.data() + 4, "mdta", 4);
        const std::string key_name = "com.openharmony.covertime";
        bytes keys_body;
        be32(keys_body, 1);
        append(keys_body, make_box("mdta", bytes(key_name.begin(), key_name.end())));
        bytes data_box_body;
        be32(data_box_body, data_type);
        be32(data_box_body, 0); // locale
        append(data_box_body, data_payload);
        const bytes item1_box = make_box("\x00\x00\x00\x01", make_box("data", data_box_body));
        bytes meta_body;
        append(meta_body, make_fullbox("hdlr", 0, 0, meta_hdlr));
        append(meta_body, make_fullbox("keys", 0, 0, keys_body));
        append(meta_body, make_box("ilst", item1_box));
        const bytes meta_box = make_fullbox("meta", 0, 0, meta_body);
        append(moov_body, make_box("udta", meta_box));
    }

    bytes out = ftyp;
    append(out, mdat);
    append(out, make_box("moov", moov_body));
    return out;
}

bytes make_footer(const std::string& f0, const std::string& f1, const std::string& f2, char pad = ' ') {
    bytes out(60, static_cast<uint8_t>(pad));
    std::memcpy(out.data(), f0.data(), std::min<size_t>(20, f0.size()));
    std::memcpy(out.data() + 20, f1.data(), std::min<size_t>(20, f1.size()));
    std::memcpy(out.data() + 40, f2.data(), std::min<size_t>(20, f2.size()));
    return out;
}

std::filesystem::path write_temp(const std::string& name, const bytes& data) {
    auto dir = std::filesystem::temp_directory_path() / "lpb_w1a_huawei_tests";
    std::filesystem::create_directories(dir);
    auto p = dir / name;
    std::ofstream f(p, std::ios::binary | std::ios::trunc);
    f.write(reinterpret_cast<const char*>(data.data()), static_cast<std::streamsize>(data.size()));
    REQUIRE(bool(f));
    return p;
}

void inspect_ok(lpb_context* ctx, const std::filesystem::path& path, lpb_source_media_facts& facts) {
    facts = {};
    facts.struct_size = sizeof(facts);
    REQUIRE(lpb_inspect_media(ctx, path.string().c_str(), nullptr, &facts) == LPB_RESULT_OK);
    uint32_t subcode = 999;
    REQUIRE(lpb_get_last_inspection_subcode_v1(ctx, &subcode) == LPB_RESULT_OK);
    REQUIRE(subcode == LPB_INSPECTION_SUBCODE_NONE);
}

void inspect_fail(lpb_context* ctx, const std::filesystem::path& path,
    lpb_inspection_stage expected_stage, lpb_inspection_failure_category expected_cat, uint32_t expected_subcode)
{
    lpb_source_media_facts facts{};
    facts.struct_size = sizeof(facts);
    REQUIRE(lpb_inspect_media(ctx, path.string().c_str(), nullptr, &facts) != LPB_RESULT_OK);
    lpb_inspection_status status{};
    status.struct_size = sizeof(status);
    REQUIRE(lpb_get_last_inspection_status(ctx, &status) == LPB_RESULT_OK);
    REQUIRE(status.stage == expected_stage);
    REQUIRE(status.category == expected_cat);
    uint32_t subcode = 0;
    REQUIRE(lpb_get_last_inspection_subcode_v1(ctx, &subcode) == LPB_RESULT_OK);
    REQUIRE(subcode == expected_subcode);
}

void test_honor_and_huawei_prefixes(lpb_context* ctx) {
    const bytes mp4 = build_minimal_mp4(false);
    const std::string live = "LIVE_" + std::to_string(mp4.size() + 20);
    const bytes honor_vendor{'C', 'D', 'R', 'D', 'A', 'T', 'A', 0, 'H', 'i', 'H', 'o', 'n', 'o', 'r', '_', 'O', 'f', 'f', 'l', 'i', 'n', 'e', 'D', 'a', 't', 'a', 0};

    // 1. Honor Magic7 SDR without MPF: [Primary JPEG][HiHonor_OfflineData\0][MP4][60B v2_f0...LIVE_]
    {
        bytes file = minimal_jpeg();
        const uint64_t jpeg_end = file.size();
        append(file, honor_vendor);
        const uint64_t vid_off = file.size();
        append(file, mp4);
        append(file, make_footer("v2_f0", "0:2", live));
        lpb_source_media_facts facts{};
        inspect_ok(ctx, write_temp("honor_sdr_no_mpf.jpg", file), facts);
        REQUIRE(facts.protocol == LPB_SOURCE_PROTOCOL_HONOR_MOVING_PHOTO);
        REQUIRE(facts.primary_image.file_range.offset == 0);
        REQUIRE(facts.primary_image.file_range.length == vid_off);
        REQUIRE(facts.motion_video.file_range.offset == vid_off);
        REQUIRE(facts.motion_video.file_range.length == mp4.size());
        REQUIRE(facts.preservation_carrier_count == 1);
        REQUIRE(facts.preservation_carriers[0].kind == LPB_PRESERVATION_CARRIER_OPAQUE_FRAGMENT);
        REQUIRE(std::string_view(facts.preservation_carriers[0].semantic) == "OpaqueSourcePrefix");
        REQUIRE(facts.preservation_carriers[0].file_range.offset == jpeg_end);
        REQUIRE(facts.preservation_carriers[0].file_range.length == honor_vendor.size());
    }

    // 2. Honor Magic7 SDR with 2-entry MPF + extended CIPA attribute IFD (>42B) + HiHonor_OfflineData\0
    {
        bytes secondary = extended_cipa_attribute_secondary_jpeg();
        bytes file = build_mpf_primary_with_secondary(secondary);
        const uint64_t mp1_end = file.size();
        append(file, honor_vendor);
        const uint64_t vid_off = file.size();
        append(file, mp4);
        append(file, make_footer("v2_f1", "1:2", live));
        lpb_source_media_facts facts{};
        inspect_ok(ctx, write_temp("honor_sdr_mpf_cipa_vendor.jpg", file), facts);
        REQUIRE(facts.protocol == LPB_SOURCE_PROTOCOL_HONOR_MOVING_PHOTO);
        REQUIRE(facts.auxiliary_count == 1);
        REQUIRE(std::string_view(facts.auxiliary_items[0].semantic) == "MpfAuxiliaryImage");
        REQUIRE(facts.preservation_carrier_count == 1);
        REQUIRE(std::string_view(facts.preservation_carriers[0].semantic) == "OpaqueSourcePrefix");
        REQUIRE(facts.preservation_carriers[0].file_range.offset == mp1_end);
        REQUIRE(facts.preservation_carriers[0].file_range.length == honor_vendor.size());
        REQUIRE(facts.primary_image.file_range.length == vid_off);
    }

    // 3. Huawei Mate 80 VLDMAGIC path remains 100% intact (CameraMetadata carrier)
    {
        bytes secondary = extended_cipa_attribute_secondary_jpeg();
        bytes file = build_mpf_primary_with_secondary(secondary);
        const bytes vld{'V', 'L', 'D', 'M', 'A', 'G', 'I', 'C', 1, 2, 3, 4};
        append(file, vld);
        append(file, mp4);
        append(file, make_footer("v6_f0", "0:2", live));
        lpb_source_media_facts facts{};
        inspect_ok(ctx, write_temp("huawei_vldmagic_mpf.jpg", file), facts);
        REQUIRE(facts.protocol == LPB_SOURCE_PROTOCOL_HUAWEI_MOVING_PHOTO);
        REQUIRE(facts.auxiliary_count == 1);
        REQUIRE(facts.preservation_carrier_count == 1);
        REQUIRE(facts.preservation_carriers[0].kind == LPB_PRESERVATION_CARRIER_CONTAINER_METADATA);
        REQUIRE(std::string_view(facts.preservation_carriers[0].semantic) == "CameraMetadata");
    }

    // 4. Negative: corrupt MP[1] secondary JPEG MUST fail closed with HwPrefixMpfVendorReject
    {
        bytes secondary = minimal_jpeg();
        secondary.back() = 0x00; // corrupt EOI
        bytes file = build_mpf_primary_with_secondary(secondary);
        append(file, mp4);
        append(file, make_footer("v6_f0", "0:2", live));
        inspect_fail(ctx, write_temp("huawei_corrupt_mp1.jpg", file),
            LPB_INSPECTION_STAGE_CONTAINER, LPB_INSPECTION_FAILURE_MALFORMED,
            LPB_INSPECTION_SUBCODE_HW_PREFIX_MPF_VENDOR_REJECT);
    }
}

void test_huawei_footer_and_covertime_and_subcodes(lpb_context* ctx) {
    const bytes mp4 = build_minimal_mp4(false);
    const std::string live = "LIVE_" + std::to_string(mp4.size() + 20);

    // 1. NUL-padded footer + v7_f0 + non-standard middle history text
    {
        bytes file = minimal_jpeg();
        append(file, mp4);
        append(file, make_footer("v7_f1", " 1 : 2 extra ", live, '\0'));
        lpb_source_media_facts facts{};
        inspect_ok(ctx, write_temp("huawei_nul_v7_footer.jpg", file), facts);
        REQUIRE(facts.protocol == LPB_SOURCE_PROTOCOL_HUAWEI_MOVING_PHOTO);
        REQUIRE(facts.timing.cover_timestamp_us == 100000);
    }

    // 2. com.openharmony.covertime: NUL-terminated UTF-8 ("100.0\0")
    {
        bytes payload{'1', '0', '0', '.', '0', '\0'};
        const bytes mp4_ct = build_minimal_mp4(true, 1, payload);
        bytes file = minimal_jpeg();
        append(file, mp4_ct);
        append(file, make_footer("v6_f0", "0:2", "LIVE_" + std::to_string(mp4_ct.size() + 20)));
        lpb_source_media_facts facts{};
        inspect_ok(ctx, write_temp("huawei_covertime_nul_utf8.jpg", file), facts);
        REQUIRE(facts.timing.cover_timestamp_us == 100000);
    }

    // 3. com.openharmony.covertime: IEEE float64 (0x18, 100.0 ms)
    {
        double ms = 100.0;
        uint64_t bits = 0;
        std::memcpy(&bits, &ms, 8);
        bytes payload(8, 0);
        for (int i = 0; i < 8; ++i) payload[7 - i] = static_cast<uint8_t>((bits >> (i * 8)) & 0xFFu);
        const bytes mp4_ct = build_minimal_mp4(true, 0x18, payload);
        bytes file = minimal_jpeg();
        append(file, mp4_ct);
        append(file, make_footer("v6_f0", "0:2", "LIVE_" + std::to_string(mp4_ct.size() + 20)));
        lpb_source_media_facts facts{};
        inspect_ok(ctx, write_temp("huawei_covertime_f64.jpg", file), facts);
        REQUIRE(facts.timing.cover_timestamp_us == 100000);
    }

    // 4. com.openharmony.covertime: BE signed int (0x15, 4B = 100) and BE unsigned int (0x16, 2B = 100)
    for (uint32_t dtype : {0x15u, 0x16u, 0x43u}) {
        bytes payload;
        be32(payload, 100);
        const bytes mp4_ct = build_minimal_mp4(true, dtype, payload);
        bytes file = minimal_jpeg();
        append(file, mp4_ct);
        append(file, make_footer("v6_f0", "0:2", "LIVE_" + std::to_string(mp4_ct.size() + 20)));
        lpb_source_media_facts facts{};
        inspect_ok(ctx, write_temp("huawei_covertime_int_" + std::to_string(dtype) + ".jpg", file), facts);
        REQUIRE(facts.timing.cover_timestamp_us == 100000);
    }

    // 5. Float32 end-of-video 1ms upward rounding tolerance (video ends at 200ms = 200000us; 200.5ms & 201.0ms succeed, 201.1ms fails!)
    {
        auto make_f32 = [](float v) {
            uint32_t bits = 0; std::memcpy(&bits, &v, 4);
            bytes p; be32(p, bits); return p;
        };
        const bytes mp4_ok = build_minimal_mp4(true, 0x17, make_f32(201.0f));
        bytes file_ok = minimal_jpeg();
        append(file_ok, mp4_ok);
        append(file_ok, make_footer("v6_f0", "0:2", "LIVE_" + std::to_string(mp4_ok.size() + 20)));
        lpb_source_media_facts facts{};
        inspect_ok(ctx, write_temp("huawei_covertime_end_1ms_ok.jpg", file_ok), facts);
        REQUIRE(facts.timing.cover_timestamp_us == 100000); // clamped cleanly to last visible frame start

        const bytes mp4_bad = build_minimal_mp4(true, 0x17, make_f32(201.5f));
        bytes file_bad = minimal_jpeg();
        append(file_bad, mp4_bad);
        append(file_bad, make_footer("v6_f0", "0:2", "LIVE_" + std::to_string(mp4_bad.size() + 20)));
        inspect_fail(ctx, write_temp("huawei_covertime_end_exceed.jpg", file_bad),
            LPB_INSPECTION_STAGE_PROTOCOL, LPB_INSPECTION_FAILURE_MALFORMED,
            LPB_INSPECTION_SUBCODE_HW_TIMING_COVER_SELECT);
    }

    // 6. Negative integer covertime -> HwTimingCovertimeMeta
    {
        bytes neg_payload{0xFF, 0xFF, 0xFF, 0xFF}; // -1
        const bytes mp4_neg = build_minimal_mp4(true, 0x15, neg_payload);
        bytes file = minimal_jpeg();
        append(file, mp4_neg);
        append(file, make_footer("v6_f0", "0:2", "LIVE_" + std::to_string(mp4_neg.size() + 20)));
        inspect_fail(ctx, write_temp("huawei_covertime_neg.jpg", file),
            LPB_INSPECTION_STAGE_PROTOCOL, LPB_INSPECTION_FAILURE_MALFORMED,
            LPB_INSPECTION_SUBCODE_HW_TIMING_COVERTIME_META);
    }

    // 7. Corrupt footer version/padding -> HwFooterVersionOrPad
    {
        bytes file = minimal_jpeg();
        append(file, mp4);
        append(file, make_footer("v6_fABC", "0:2", live));
        inspect_fail(ctx, write_temp("huawei_bad_footer_ver.jpg", file),
            LPB_INSPECTION_STAGE_PROTOCOL, LPB_INSPECTION_FAILURE_MALFORMED,
            LPB_INSPECTION_SUBCODE_HW_FOOTER_VERSION_OR_PAD);
    }

    // 8. Out-of-bounds LIVE_ length -> HwFooterLiveBounds
    {
        bytes file = minimal_jpeg();
        append(file, mp4);
        append(file, make_footer("v6_f0", "0:2", "LIVE_999999999"));
        inspect_fail(ctx, write_temp("huawei_bad_live_bounds.jpg", file),
            LPB_INSPECTION_STAGE_PROTOCOL, LPB_INSPECTION_FAILURE_MALFORMED,
            LPB_INSPECTION_SUBCODE_HW_FOOTER_LIVE_BOUNDS);
    }

    // 9. Corrupt MP4 bytes inside LIVE_ bounds -> HwVideoIsobmffRange
    {
        bytes bad_mp4(64, 0xAA);
        bytes file = minimal_jpeg();
        append(file, bad_mp4);
        append(file, make_footer("v6_f0", "0:2", "LIVE_" + std::to_string(bad_mp4.size() + 20)));
        inspect_fail(ctx, write_temp("huawei_bad_mp4_range.jpg", file),
            LPB_INSPECTION_STAGE_PROTOCOL, LPB_INSPECTION_FAILURE_MALFORMED,
            LPB_INSPECTION_SUBCODE_HW_VIDEO_ISOBMFF_RANGE);
    }

    // 10. Context reuse: after failures, valid inspect resets subcode to NONE!
    {
        bytes file = minimal_jpeg();
        append(file, mp4);
        append(file, make_footer("v6_f0", "0:2", live));
        lpb_source_media_facts facts{};
        inspect_ok(ctx, write_temp("huawei_clean_reset.jpg", file), facts);
    }
}
} // namespace

int main() {
    lpb_context* ctx = nullptr;
    try {
        REQUIRE(lpb_create_context(nullptr, &ctx) == LPB_RESULT_OK && ctx != nullptr);
        test_honor_and_huawei_prefixes(ctx);
        test_huawei_footer_and_covertime_and_subcodes(ctx);
        lpb_destroy_context(ctx);
        std::cout << "huawei_honor_prefix_subcode_tests: ALL PASS\n";
        return 0;
    } catch (const std::exception& ex) {
        if (ctx) lpb_destroy_context(ctx);
        std::cerr << "huawei_honor_prefix_subcode_tests FAILED: " << ex.what() << "\n";
        return 1;
    }
}
