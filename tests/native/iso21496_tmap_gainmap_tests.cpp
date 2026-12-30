#include "livephotobox_native.h"
#include "containers/heif_internal.h"
#include "media/iso21496_gainmap.h"
#include "media/gainmap_math.h"
#include "media/huawei_conformance.h"
#include <array>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <exception>
#include <filesystem>
#include <fstream>
#include <iostream>
#include <map>
#include <stdexcept>
#include <string>
#include <vector>

void set_error(lpb_context*, const char*) noexcept { std::terminate(); }

#define REQUIRE(cond) do { if (!(cond)) throw std::runtime_error(std::string("FAIL line ") + std::to_string(__LINE__) + ": " #cond); } while (false)

namespace {
using bytes = std::vector<uint8_t>;

bytes hex_to_bytes(std::string_view hex) {
    REQUIRE(hex.size() % 2 == 0);
    bytes out;
    out.reserve(hex.size() / 2);
    auto nibble = [](char c) -> uint8_t {
        if (c >= '0' && c <= '9') return static_cast<uint8_t>(c - '0');
        if (c >= 'a' && c <= 'f') return static_cast<uint8_t>(c - 'a' + 10);
        if (c >= 'A' && c <= 'F') return static_cast<uint8_t>(c - 'A' + 10);
        throw std::runtime_error("bad hex");
    };
    for (size_t i = 0; i < hex.size(); i += 2) {
        out.push_back(static_cast<uint8_t>((nibble(hex[i]) << 4) | nibble(hex[i + 1])));
    }
    return out;
}

void put_u16(bytes& b, uint16_t v) {
    b.push_back(static_cast<uint8_t>(v >> 8));
    b.push_back(static_cast<uint8_t>(v & 0xFFu));
}

void put_u32(bytes& b, uint32_t v) {
    b.push_back(static_cast<uint8_t>(v >> 24));
    b.push_back(static_cast<uint8_t>((v >> 16) & 0xFFu));
    b.push_back(static_cast<uint8_t>((v >> 8) & 0xFFu));
    b.push_back(static_cast<uint8_t>(v & 0xFFu));
}

void append(bytes& dst, const bytes& src) {
    dst.insert(dst.end(), src.begin(), src.end());
}

bytes make_box(const char type[4], const bytes& payload) {
    bytes out;
    put_u32(out, static_cast<uint32_t>(payload.size() + 8));
    out.insert(out.end(), type, type + 4);
    append(out, payload);
    return out;
}

bytes make_fullbox(const char type[4], uint8_t ver, uint32_t flags, const bytes& body) {
    bytes payload;
    payload.push_back(ver);
    payload.push_back(static_cast<uint8_t>((flags >> 16) & 0xFFu));
    payload.push_back(static_cast<uint8_t>((flags >> 8) & 0xFFu));
    payload.push_back(static_cast<uint8_t>(flags & 0xFFu));
    append(payload, body);
    return make_box(type, payload);
}

bytes make_infe(uint16_t id, const char type[4], const std::string& name = {}, const std::string& content_type = {}) {
    bytes body;
    put_u16(body, id);
    put_u16(body, 0);
    body.insert(body.end(), type, type + 4);
    body.insert(body.end(), name.begin(), name.end());
    body.push_back(0);
    if (std::memcmp(type, "mime", 4) == 0) {
        body.insert(body.end(), content_type.begin(), content_type.end());
        body.push_back(0);
    }
    return make_fullbox("infe", 2, 0, body);
}

bytes make_ref(const char type[4], uint16_t from, const std::vector<uint16_t>& targets) {
    bytes body;
    put_u16(body, from);
    put_u16(body, static_cast<uint16_t>(targets.size()));
    for (uint16_t t : targets) put_u16(body, t);
    return make_box(type, body);
}

bytes make_auxc(const std::string& urn) {
    bytes body(urn.begin(), urn.end());
    body.push_back(0);
    return make_fullbox("auxC", 0, 0, body);
}

struct item_spec {
    uint16_t id;
    std::string type;
    bytes payload;
    bool in_idat{false};
    std::string content_type{};
};

bytes build_tmap_heif(
    uint16_t primary_id,
    const std::vector<item_spec>& items,
    const std::vector<bytes>& refs,
    const bytes& iprp_box,
    const bytes& grpl_box = {},
    bool include_tmap_brand = true)
{
    bytes ftyp_body{'h','e','i','c',0,0,0,0,'m','i','f','1','h','e','i','c'};
    if (include_tmap_brand) ftyp_body.insert(ftyp_body.end(), {'t','m','a','p'});
    const bytes ftyp = make_box("ftyp", ftyp_body);

    bytes iinf_body;
    put_u16(iinf_body, static_cast<uint16_t>(items.size()));
    for (const auto& it : items) append(iinf_body, make_infe(it.id, it.type.c_str(), {}, it.content_type));
    const bytes iinf = make_fullbox("iinf", 0, 0, iinf_body);

    bytes pitm_body;
    put_u16(pitm_body, primary_id);
    const bytes pitm = make_fullbox("pitm", 0, 0, pitm_body);

    bytes iref_body;
    for (const auto& r : refs) append(iref_body, r);
    const bytes iref = refs.empty() ? bytes{} : make_fullbox("iref", 0, 0, iref_body);

    bytes idat_payload, mdat_payload;
    std::vector<uint32_t> idat_offsets(items.size(), 0);
    for (size_t i = 0; i < items.size(); ++i) {
        if (items[i].in_idat) {
            idat_offsets[i] = static_cast<uint32_t>(idat_payload.size());
            append(idat_payload, items[i].payload);
        } else {
            append(mdat_payload, items[i].payload);
        }
    }
    const bytes idat = idat_payload.empty() ? bytes{} : make_box("idat", idat_payload);

    auto make_meta = [&](uint32_t mdat_body_offset) {
        bytes iloc_body;
        iloc_body.push_back(0x44); // offset=4, length=4
        iloc_body.push_back(0x00); // base=0, index=0
        put_u16(iloc_body, static_cast<uint16_t>(items.size()));
        uint32_t mdat_cursor = mdat_body_offset;
        for (size_t i = 0; i < items.size(); ++i) {
            const auto& it = items[i];
            put_u16(iloc_body, it.id);
            put_u16(iloc_body, it.in_idat ? 1 : 0); // construction_method
            put_u16(iloc_body, 0); // data_reference_index
            put_u16(iloc_body, 1); // extent_count
            if (it.in_idat) {
                put_u32(iloc_body, idat_offsets[i]);
                put_u32(iloc_body, static_cast<uint32_t>(it.payload.size()));
            } else {
                put_u32(iloc_body, mdat_cursor);
                put_u32(iloc_body, static_cast<uint32_t>(it.payload.size()));
                mdat_cursor += static_cast<uint32_t>(it.payload.size());
            }
        }
        const bytes iloc = make_fullbox("iloc", 1, 0, iloc_body);
        bytes meta_body;
        append(meta_body, pitm);
        append(meta_body, iinf);
        append(meta_body, iloc);
        if (!idat.empty()) append(meta_body, idat);
        if (!iref.empty()) append(meta_body, iref);
        if (!iprp_box.empty()) append(meta_body, iprp_box);
        if (!grpl_box.empty()) append(meta_body, grpl_box);
        return make_fullbox("meta", 0, 0, meta_body);
    };

    bytes meta = make_meta(0);
    meta = make_meta(static_cast<uint32_t>(ftyp.size() + meta.size() + 8));
    bytes out = ftyp;
    append(out, meta);
    append(out, make_box("mdat", mdat_payload));
    return out;
}

void marker(bytes& b, uint8_t code, const bytes& p) {
    b.push_back(0xFF);
    b.push_back(code);
    put_u16(b, static_cast<uint16_t>(p.size() + 2));
    append(b, p);
}

void le_write(bytes& b, size_t at, uint32_t v, size_t count = 4) {
    for (size_t i = 0; i < count; ++i) b[at + i] = static_cast<uint8_t>(v >> (i * 8));
}

bytes minimal_jpeg() {
    bytes b{0xFF, 0xD8};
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

std::filesystem::path write_temp(const std::string& name, const bytes& data) {
    auto dir = std::filesystem::temp_directory_path() / "lpb_w2a_iso21496_tests";
    std::filesystem::create_directories(dir);
    auto p = dir / name;
    std::ofstream f(p, std::ios::binary | std::ios::trunc);
    f.write(reinterpret_cast<const char*>(data.data()), static_cast<std::streamsize>(data.size()));
    REQUIRE(bool(f));
    return p;
}

void test_iso21496_binary_codec_parity() {
    // 1. Exact bytes from real 华为Mate80.heic tmap[25] (62B) and 华为-Mate80.jpg APP2 (61B)
    const bytes huawei_heic_tmap = hex_to_bytes(
        "00000000004000000000000f42400020c85d000f424000000000000f424000211c45000f4240000f4240000f424000000000000f424000000000000f4240");
    const bytes huawei_jpg_app2(huawei_heic_tmap.begin() + 1, huawei_heic_tmap.end());
    REQUIRE(huawei_heic_tmap.size() == 62);
    REQUIRE(huawei_jpg_app2.size() == 61);

    lpb::media::iso_gainmap_metadata meta_heic{}, meta_jpg{};
    REQUIRE(lpb::media::parse_iso21496_payload(huawei_heic_tmap, true, meta_heic));
    REQUIRE(lpb::media::parse_iso21496_payload(huawei_jpg_app2, false, meta_jpg));
    REQUIRE(!meta_heic.base_rendition_is_hdr);
    REQUIRE(std::fabs(meta_heic.hdr_capacity_min - 0.0) < 1e-12);
    REQUIRE(std::fabs(meta_heic.hdr_capacity_max - 2.148445) < 1e-9);
    REQUIRE(std::fabs(meta_heic.gain_map_min[0] - 0.0) < 1e-12);
    REQUIRE(std::fabs(meta_heic.gain_map_max[0] - 2.169925) < 1e-9);
    REQUIRE(std::fabs(meta_heic.gamma[0] - 1.0) < 1e-12);
    REQUIRE(meta_heic.hdr_capacity_max == meta_jpg.hdr_capacity_max);
    REQUIRE(meta_heic.gain_map_max[0] == meta_jpg.gain_map_max[0]);

    // Bit-for-bit round-trip parity!
    bytes roundtrip_tmap, roundtrip_app2;
    REQUIRE(lpb::media::serialize_iso21496_payload(meta_heic, true, roundtrip_tmap));
    REQUIRE(lpb::media::serialize_iso21496_payload(meta_jpg, false, roundtrip_app2));
    REQUIRE(roundtrip_tmap == huawei_heic_tmap);
    REQUIRE(roundtrip_app2 == huawei_jpg_app2);

    // 2. Exact bytes from real 荣耀.jpg APP2 (61B)
    const bytes honor_app2 = hex_to_bytes(
        "000000004000000000000f4240002530d6000f424000000000000f4240002530d6000f4240000f4240000f424000000001000f424000000001000f4240");
    lpb::media::iso_gainmap_metadata meta_honor{};
    REQUIRE(lpb::media::parse_iso21496_payload(honor_app2, false, meta_honor));
    REQUIRE(std::fabs(meta_honor.hdr_capacity_max - 2.437334) < 1e-9);
    REQUIRE(std::fabs(meta_honor.offset_sdr[0] - 1e-6) < 1e-12);
    bytes roundtrip_honor;
    REQUIRE(lpb::media::serialize_iso21496_payload(meta_honor, false, roundtrip_honor));
    REQUIRE(roundtrip_honor == honor_app2);

    // 3. Exact bytes from real vivo.jpg APP2 (61B, negative signed gain_map_min!)
    const bytes vivo_app2 = hex_to_bytes(
        "00000000400000000000000001001b255b00100000ff5c471b01000000001b255b00100000000000010000000100791065100000000079106510000000");
    lpb::media::iso_gainmap_metadata meta_vivo{};
    REQUIRE(lpb::media::parse_iso21496_payload(vivo_app2, false, meta_vivo));
    REQUIRE(meta_vivo.gain_map_min[0] < -0.63 && meta_vivo.gain_map_min[0] > -0.65);
    REQUIRE(meta_vivo.gain_map_max[0] > 1.69 && meta_vivo.gain_map_max[0] < 1.70);

    // 4. Exact bytes from real 三星.heic tmap[56] (62B)
    const bytes samsung_tmap = hex_to_bytes(
        "0000000000400000000000000001009333330040000000000000000000010093333300400000000000010000000100000000000000010000000000000001");
    lpb::media::iso_gainmap_metadata meta_samsung{};
    REQUIRE(lpb::media::parse_iso21496_payload(samsung_tmap, true, meta_samsung));
    REQUIRE(std::fabs(meta_samsung.hdr_capacity_max - 2.3) < 1e-5);

    // 5. 3-channel multichannel payload (141B / 142B) round-trip
    lpb::media::iso_gainmap_metadata multi{};
    multi.gain_map_min = { -0.5, -0.25, 0.0 };
    multi.gain_map_max = { 2.0, 2.25, 2.5 };
    multi.gamma = { 1.0, 1.1, 1.2 };
    multi.offset_sdr = { 0.01, 0.02, 0.03 };
    multi.offset_hdr = { 0.01, 0.02, 0.03 };
    multi.hdr_capacity_min = 0.0;
    multi.hdr_capacity_max = 2.5;
    bytes multi_tmap;
    REQUIRE(lpb::media::serialize_iso21496_payload(multi, true, multi_tmap));
    REQUIRE(multi_tmap.size() == 142);
    lpb::media::iso_gainmap_metadata multi_parsed{};
    REQUIRE(lpb::media::parse_iso21496_payload(multi_tmap, true, multi_parsed));
    for (size_t c = 0; c < 3; ++c) {
        REQUIRE(std::fabs(multi_parsed.gain_map_min[c] - multi.gain_map_min[c]) < 1e-6);
        REQUIRE(std::fabs(multi_parsed.gain_map_max[c] - multi.gain_map_max[c]) < 1e-6);
        REQUIRE(std::fabs(multi_parsed.gamma[c] - multi.gamma[c]) < 1e-6);
    }

    // 6. Negative fail-closed checks
    lpb::media::iso_gainmap_metadata bad{};
    bytes bad_ver = huawei_heic_tmap; bad_ver[0] = 1;
    REQUIRE(!lpb::media::parse_iso21496_payload(bad_ver, true, bad));
    bytes bad_min_ver = huawei_jpg_app2; bad_min_ver[1] = 1;
    REQUIRE(!lpb::media::parse_iso21496_payload(bad_min_ver, false, bad));
    bytes bad_flags = huawei_jpg_app2; bad_flags[4] = 0x20;
    REQUIRE(!lpb::media::parse_iso21496_payload(bad_flags, false, bad));
    bytes bad_den = huawei_jpg_app2; std::fill_n(bad_den.begin() + 9, 4, uint8_t{0});
    REQUIRE(!lpb::media::parse_iso21496_payload(bad_den, false, bad));
    REQUIRE(!lpb::media::parse_iso21496_payload(std::span<const uint8_t>(huawei_jpg_app2).first(30), false, bad));
}

void test_pure_tmap_heif_and_dedup(lpb_context* ctx) {
    const bytes tmap_payload = hex_to_bytes(
        "00000000004000000000000f42400020c85d000f424000000000000f424000211c45000f4240000f4240000f424000000000000f424000000000000f4240");

    // 1. Pure ISO 21496-1 tmap HEIF: ZERO auxl, ZERO auxC, ZERO XMP!
    bytes altr_body{0, 0, 0, 0};
    put_u32(altr_body, 10); // group_id
    put_u32(altr_body, 2);  // count
    put_u32(altr_body, 3);  // tmap
    put_u32(altr_body, 1);  // primary
    const bytes grpl = make_box("grpl", make_box("altr", altr_body));

    const bytes pure_tmap = build_tmap_heif(
        1,
        {
            {1, "hvc1", {1, 2, 3, 4}, false},
            {2, "hvc1", {5, 6, 7, 8}, false},
            {3, "tmap", tmap_payload, true},
        },
        { make_ref("dimg", 3, {1, 2}) },
        {},
        grpl,
        true);

    auto pure_path = write_temp("pure_tmap_no_auxl_no_xmp.heic", pure_tmap);
    lpb_source_media_facts facts{};
    facts.struct_size = sizeof(facts);
    REQUIRE(lpb_inspect_media(ctx, pure_path.string().c_str(), nullptr, &facts) == LPB_RESULT_OK);
    REQUIRE(facts.auxiliary_count == 1);
    REQUIRE(facts.gain_map.is_present == 1);
    REQUIRE(facts.gain_map.item_id == 2);
    REQUIRE(std::string_view(facts.gain_map.relationship) == "urn:com:photo:aux:hdrgainmap");

    lpb_gainmap_metadata_v1 gm_meta{};
    gm_meta.struct_size = sizeof(gm_meta);
    gm_meta.api_version = 1;
    REQUIRE(lpb_inspect_gainmap_metadata_v1(ctx, pure_path.string().c_str(), nullptr, &gm_meta) == LPB_RESULT_OK);
    REQUIRE(gm_meta.kind == LPB_GAINMAP_METADATA_ISO);
    REQUIRE(std::fabs(gm_meta.hdr_capacity_max - 2.148445) < 1e-9);
    REQUIRE(std::fabs(gm_meta.gain_map_max[0] - 2.169925) < 1e-9);

    lpb_preservation_observation pobs{};
    pobs.struct_size = sizeof(pobs);
    REQUIRE(lpb_capture_preservation_observation(ctx, pure_path.string().c_str(),
        LPB_SOURCE_PROTOCOL_NON_LIVE, LPB_IMAGE_CONTAINER_HEIC, &pobs) == LPB_RESULT_OK);
    REQUIRE((pobs.flags & LPB_POBS_HAS_HEIC_GAINMAP_SEMANTIC) != 0);
    REQUIRE((pobs.flags & LPB_POBS_HEIC_AUX_AMBIGUOUS) == 0);
    REQUIRE(pobs.heic_aux_item_id == 2);

    lpb::containers::heif_tmap_gainmap_info tmap_info{};
    std::string err;
    REQUIRE(lpb::containers::observe_heif_tmap_gainmap(pure_tmap, tmap_info, err));
    REQUIRE(tmap_info.present && tmap_info.has_altr_group && tmap_info.has_ftyp_tmap_brand);
    REQUIRE(tmap_info.tmap_item_id == 3 && tmap_info.base_item_id == 1 && tmap_info.gainmap_item_id == 2);

    // 2. Dual Samsung/ISO HEIF: BOTH auxl(2->1)+auxC AND tmap(3)->dimg([1,2]) -> deduplicates to 1 GainMap!
    bytes ipco_body = make_auxc("urn:com:samsung:photo:2024:aux:hdrgainmap");
    bytes ipma_body;
    put_u32(ipma_body, 1);
    put_u16(ipma_body, 2); ipma_body.push_back(1); ipma_body.push_back(1);
    bytes iprp_body;
    append(iprp_body, make_box("ipco", ipco_body));
    append(iprp_body, make_fullbox("ipma", 0, 0, ipma_body));
    const bytes dual_dedup = build_tmap_heif(
        1,
        {
            {1, "hvc1", {1, 2, 3, 4}, false},
            {2, "hvc1", {5, 6, 7, 8}, false},
            {3, "tmap", tmap_payload, true},
        },
        { make_ref("auxl", 2, {1}), make_ref("dimg", 3, {1, 2}) },
        make_box("iprp", iprp_body),
        grpl,
        true);
    auto dedup_path = write_temp("dual_tmap_auxl_dedup.heic", dual_dedup);
    facts = {}; facts.struct_size = sizeof(facts);
    REQUIRE(lpb_inspect_media(ctx, dedup_path.string().c_str(), nullptr, &facts) == LPB_RESULT_OK);
    REQUIRE(facts.auxiliary_count == 1);
    REQUIRE(facts.gain_map.is_present == 1);
    REQUIRE(facts.gain_map.item_id == 2);
    REQUIRE(std::string_view(facts.gain_map.relationship) == "urn:com:samsung:photo:2024:aux:hdrgainmap");

    // 3. Conflicting tmap (item 4) + auxl (item 2) pointing to DIFFERENT gainmap items -> FAIL CLOSED!
    const bytes dual_conflict = build_tmap_heif(
        1,
        {
            {1, "hvc1", {1, 2, 3, 4}, false},
            {2, "hvc1", {5, 6, 7, 8}, false},
            {3, "tmap", tmap_payload, true},
            {4, "hvc1", {9, 10, 11, 12}, false},
        },
        { make_ref("auxl", 2, {1}), make_ref("dimg", 3, {1, 4}) },
        make_box("iprp", iprp_body),
        grpl,
        true);
    auto conflict_path = write_temp("dual_tmap_auxl_conflict.heic", dual_conflict);
    facts = {}; facts.struct_size = sizeof(facts);
    REQUIRE(lpb_inspect_media(ctx, conflict_path.string().c_str(), nullptr, &facts) != LPB_RESULT_OK);
    uint32_t subcode = 0;
    REQUIRE(lpb_get_last_inspection_subcode_v1(ctx, &subcode) == LPB_RESULT_OK);
    REQUIRE(subcode == LPB_INSPECTION_SUBCODE_HEIF_AUXL_DUP_REL_TYPE);

    // Preservation observer must also fail closed as ambiguous on auxl vs tmap conflict and duplicate tmap.
    lpb_preservation_observation conflict_pobs{};
    conflict_pobs.struct_size = sizeof(conflict_pobs);
    REQUIRE(lpb_capture_preservation_observation(ctx, conflict_path.string().c_str(),
        LPB_SOURCE_PROTOCOL_NON_LIVE, LPB_IMAGE_CONTAINER_HEIC, &conflict_pobs) == LPB_RESULT_OK);
    REQUIRE((conflict_pobs.flags & LPB_POBS_HAS_HEIC_AUX) != 0);
    REQUIRE((conflict_pobs.flags & LPB_POBS_HEIC_AUX_AMBIGUOUS) != 0);

    const bytes dup_tmap = build_tmap_heif(
        1,
        {
            {1, "hvc1", {1, 2, 3, 4}, false},
            {2, "hvc1", {5, 6, 7, 8}, false},
            {3, "tmap", tmap_payload, true},
            {4, "tmap", tmap_payload, true},
        },
        { make_ref("dimg", 3, {1, 2}), make_ref("dimg", 4, {1, 2}) },
        {},
        grpl,
        true);
    auto dup_tmap_path = write_temp("dup_tmap_malformed.heic", dup_tmap);
    lpb_preservation_observation dup_pobs{};
    dup_pobs.struct_size = sizeof(dup_pobs);
    REQUIRE(lpb_capture_preservation_observation(ctx, dup_tmap_path.string().c_str(),
        LPB_SOURCE_PROTOCOL_NON_LIVE, LPB_IMAGE_CONTAINER_HEIC, &dup_pobs) == LPB_RESULT_OK);
    REQUIRE((dup_pobs.flags & LPB_POBS_HAS_HEIC_AUX) != 0);
    REQUIRE((dup_pobs.flags & LPB_POBS_HEIC_AUX_AMBIGUOUS) != 0);
}

std::map<uint32_t, uint32_t> read_infe_flags_from_heif(const bytes& heif) {
    auto u32 = [&](size_t off) -> uint32_t {
        return (uint32_t(heif[off]) << 24) | (uint32_t(heif[off + 1]) << 16) |
               (uint32_t(heif[off + 2]) << 8) | uint32_t(heif[off + 3]);
    };
    auto u16 = [&](size_t off) -> uint16_t {
        return static_cast<uint16_t>((uint16_t(heif[off]) << 8) | uint16_t(heif[off + 1]));
    };
    size_t meta_start = 0, meta_end = 0;
    for (size_t p = 0; p + 8 <= heif.size();) {
        const uint32_t sz = u32(p);
        REQUIRE(sz >= 8 && p + sz <= heif.size());
        if (std::memcmp(heif.data() + p + 4, "meta", 4) == 0) {
            meta_start = p + 12;
            meta_end = p + sz;
            break;
        }
        p += sz;
    }
    REQUIRE(meta_start > 0 && meta_start < meta_end);
    size_t iinf_start = 0, iinf_end = 0;
    for (size_t p = meta_start; p + 8 <= meta_end;) {
        const uint32_t sz = u32(p);
        REQUIRE(sz >= 8 && p + sz <= meta_end);
        if (std::memcmp(heif.data() + p + 4, "iinf", 4) == 0) {
            iinf_start = p + 8;
            iinf_end = p + sz;
            break;
        }
        p += sz;
    }
    REQUIRE(iinf_start > 0 && iinf_start + 6 <= iinf_end);
    const uint8_t iinf_ver = heif[iinf_start];
    size_t q = iinf_start + 4 + (iinf_ver == 0 ? 2 : 4);
    std::map<uint32_t, uint32_t> out;
    while (q + 8 <= iinf_end) {
        const uint32_t sz = u32(q);
        REQUIRE(sz >= 16 && q + sz <= iinf_end);
        REQUIRE(std::memcmp(heif.data() + q + 4, "infe", 4) == 0);
        const uint8_t ver = heif[q + 8];
        const uint32_t flags = (uint32_t(heif[q + 9]) << 16) | (uint32_t(heif[q + 10]) << 8) | uint32_t(heif[q + 11]);
        const uint32_t id = ver == 2 ? u16(q + 12) : u32(q + 12);
        out[id] = flags;
        q += sz;
    }
    REQUIRE(q == iinf_end);
    return out;
}

void test_attach_gainmap_marks_gainmap_infe_hidden() {
    const bytes tmap_payload = hex_to_bytes(
        "00000000004000000000000f42400020c85d000f424000000000000f424000211c45000f4240000f4240000f424000000000000f424000000000000f4240");
    const std::string xmp_str =
        "<x:xmpmeta xmlns:x='adobe:ns:meta/'><rdf:RDF xmlns:rdf='http://www.w3.org/1999/02/22-rdf-syntax-ns#'>"
        "<rdf:Description rdf:about='' xmlns:hdrgm='http://ns.adobe.com/hdr-gain-map/1.0/' hdrgm:Version='1.0'/>"
        "</rdf:RDF></x:xmpmeta>";
    bytes xmp_bytes(xmp_str.begin(), xmp_str.end());

    bytes ispe_body;
    put_u32(ispe_body, 64);
    put_u32(ispe_body, 48);
    bytes ipco_body = make_fullbox("ispe", 0, 0, ispe_body);
    bytes ipma_body;
    put_u32(ipma_body, 2);
    put_u16(ipma_body, 1); ipma_body.push_back(1); ipma_body.push_back(1);
    put_u16(ipma_body, 2); ipma_body.push_back(1); ipma_body.push_back(1);
    bytes iprp_body;
    append(iprp_body, make_box("ipco", ipco_body));
    append(iprp_body, make_fullbox("ipma", 0, 0, ipma_body));

    // Pre-existing grpl group with group_id = 4 (equals max_item_id + 1) to test group_id collision avoidance.
    bytes existing_grp_body{0, 0, 0, 0};
    put_u32(existing_grp_body, 4);
    put_u32(existing_grp_body, 1);
    put_u32(existing_grp_body, 1);
    const bytes existing_grpl = make_box("grpl", make_box("altr", existing_grp_body));

    const bytes base_heif = build_tmap_heif(
        1,
        {
            {1, "hvc1", {1, 2, 3, 4}, false},
            {2, "hvc1", {5, 6, 7, 8}, false},
            {3, "mime", xmp_bytes, false, "application/rdf+xml"},
        },
        { make_ref("cdsc", 3, {2}) },
        make_box("iprp", iprp_body),
        existing_grpl,
        false);

    // 1. ISO 21496-1 tmap overload
    bytes tmap_out;
    std::string err;
    REQUIRE(lpb::containers::attach_gainmap_auxiliary_graph(base_heif, 1, 2, tmap_payload, 64, 48, tmap_out, err));
    lpb::containers::heif_tmap_gainmap_info info{};
    REQUIRE(lpb::containers::observe_heif_tmap_gainmap(tmap_out, info, err));
    REQUIRE(info.present && info.base_item_id == 1 && info.gainmap_item_id == 2 && info.tmap_item_id > 4);
    const auto tmap_flags = read_infe_flags_from_heif(tmap_out);
    REQUIRE((tmap_flags.at(1) & 1u) == 0u);
    REQUIRE((tmap_flags.at(2) & 1u) == 1u);
    REQUIRE((tmap_flags.at(info.tmap_item_id) & 1u) == 0u);

    // 2. Legacy auxl-only overload
    bytes auxl_out;
    REQUIRE(lpb::containers::attach_gainmap_auxiliary_graph(base_heif, 1, 2, auxl_out, err));
    const auto auxl_flags = read_infe_flags_from_heif(auxl_out);
    REQUIRE((auxl_flags.at(1) & 1u) == 0u);
    REQUIRE((auxl_flags.at(2) & 1u) == 1u);
}

void test_mpf_iso21496_jpeg_without_xmp(lpb_context* ctx) {
    // Primary JPEG + MPF -> Secondary JPEG with APP2 ISO 21496-1 (61B, ZERO XMP) + VLDMAGIC!
    const bytes app2_payload = hex_to_bytes(
        "000000004000000000000f42400020c85d000f424000000000000f424000211c45000f4240000f4240000f424000000000000f424000000000000f4240");
    bytes secondary;
    REQUIRE(lpb::media::insert_jpeg_iso21496_app2(minimal_jpeg(), app2_payload, secondary));

    bytes mpf_payload(86, 0);
    std::memcpy(mpf_payload.data(), "MPF\0II", 6);
    le_write(mpf_payload, 6, 42, 2);
    le_write(mpf_payload, 8, 8, 4);
    le_write(mpf_payload, 12, 3, 2);
    le_write(mpf_payload, 14, 0xB000, 2); le_write(mpf_payload, 16, 7, 2); le_write(mpf_payload, 18, 4, 4); std::memcpy(mpf_payload.data() + 22, "0100", 4);
    le_write(mpf_payload, 26, 0xB001, 2); le_write(mpf_payload, 28, 4, 2); le_write(mpf_payload, 30, 1, 4); le_write(mpf_payload, 34, 2, 4);
    le_write(mpf_payload, 38, 0xB002, 2); le_write(mpf_payload, 40, 7, 2); le_write(mpf_payload, 42, 32, 4); le_write(mpf_payload, 46, 50, 4);

    const bytes plain = minimal_jpeg();
    const uint32_t eoi = static_cast<uint32_t>(plain.size() + mpf_payload.size() + 4);
    le_write(mpf_payload, 54, 0x20030000, 4);
    le_write(mpf_payload, 58, eoi, 4);
    le_write(mpf_payload, 70, 0x00050000, 4);
    le_write(mpf_payload, 74, static_cast<uint32_t>(secondary.size()), 4);
    le_write(mpf_payload, 78, eoi - 10, 4);

    bytes file{0xFF, 0xD8};
    marker(file, 0xE2, mpf_payload);
    file.insert(file.end(), plain.begin() + 2, plain.end());
    append(file, secondary);
    const bytes vld{'V','L','D','M','A','G','I','C', 1, 2, 3, 4};
    append(file, vld);

    auto path = write_temp("mate80_style_iso21496_no_xmp.jpg", file);
    lpb_source_media_facts facts{};
    facts.struct_size = sizeof(facts);
    REQUIRE(lpb_inspect_media(ctx, path.string().c_str(), nullptr, &facts) == LPB_RESULT_OK);
    REQUIRE(facts.protocol == LPB_SOURCE_PROTOCOL_NON_LIVE);
    REQUIRE(facts.gain_map.is_present == 1);
    REQUIRE(facts.auxiliary_count == 1);
    REQUIRE(std::string_view(facts.auxiliary_items[0].semantic) == "GainMap");
    REQUIRE(facts.preservation_carrier_count == 1);
    REQUIRE(std::string_view(facts.preservation_carriers[0].semantic) == "CameraMetadata");

    lpb_gainmap_metadata_v1 gm{};
    gm.struct_size = sizeof(gm);
    gm.api_version = 1;
    REQUIRE(lpb_inspect_gainmap_metadata_v1(ctx, path.string().c_str(), nullptr, &gm) == LPB_RESULT_OK);
    REQUIRE(gm.kind == LPB_GAINMAP_METADATA_ISO);
    REQUIRE(std::fabs(gm.hdr_capacity_max - 2.148445) < 1e-9);
    REQUIRE(std::fabs(gm.gain_map_max[0] - 2.169925) < 1e-9);
}
} // namespace

int main() {
    lpb_context* ctx = nullptr;
    try {
        REQUIRE(lpb_create_context(nullptr, &ctx) == LPB_RESULT_OK && ctx != nullptr);
        test_iso21496_binary_codec_parity();
        test_pure_tmap_heif_and_dedup(ctx);
        test_attach_gainmap_marks_gainmap_infe_hidden();
        test_mpf_iso21496_jpeg_without_xmp(ctx);
        lpb_destroy_context(ctx);
        std::cout << "iso21496_tmap_gainmap_tests: ALL PASS\n";
        return 0;
    } catch (const std::exception& ex) {
        if (ctx) lpb_destroy_context(ctx);
        std::cerr << "iso21496_tmap_gainmap_tests FAILED: " << ex.what() << "\n";
        return 1;
    }
}
