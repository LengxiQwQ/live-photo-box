#include "livephotobox_native.h"
#include "containers/heif_internal.h"
#include <cstdint>
#include <cstring>
#include <exception>
#include <filesystem>
#include <fstream>
#include <iostream>
#include <stdexcept>
#include <string>
#include <vector>

// Matches tests/native/target_heif_xmp_tests.cpp: linking portable_core's
// heif_item_metadata.obj for context-free observe_primary_item_properties
// requires set_error, which is never called by context-free helpers.
void set_error(lpb_context*, const char*) noexcept { std::terminate(); }

#define REQUIRE(cond) do { if (!(cond)) throw std::runtime_error(std::string("FAIL line ") + std::to_string(__LINE__) + ": " #cond); } while (false)

namespace {
using bytes = std::vector<uint8_t>;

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

bytes make_infe(uint16_t id, const char type[4]) {
    bytes body;
    put_u16(body, id);
    put_u16(body, 0);
    body.insert(body.end(), type, type + 4);
    body.push_back(0); // item_name
    return make_fullbox("infe", 2, 0, body);
}

bytes make_auxc(const std::string& urn, const bytes& subtype = {}) {
    bytes body(urn.begin(), urn.end());
    body.push_back(0);
    append(body, subtype);
    return make_fullbox("auxC", 0, 0, body);
}

bytes make_ispe(uint32_t w, uint32_t h) {
    bytes body;
    put_u32(body, w);
    put_u32(body, h);
    return make_fullbox("ispe", 0, 0, body);
}

bytes make_colr_prof(const bytes& icc) {
    bytes body{'p', 'r', 'o', 'f'};
    append(body, icc);
    return make_box("colr", body);
}

bytes make_ref(const char type[4], uint16_t from, const std::vector<uint16_t>& targets) {
    bytes body;
    put_u16(body, from);
    put_u16(body, static_cast<uint16_t>(targets.size()));
    for (uint16_t t : targets) put_u16(body, t);
    return make_box(type, body);
}

struct heif_item_spec {
    uint16_t id;
    std::string type;
    bytes payload;
};

bytes build_heif(
    uint16_t primary_id,
    const std::vector<heif_item_spec>& items,
    const std::vector<bytes>& refs,
    const bytes& iprp_box)
{
    bytes ftyp_body{'h', 'e', 'i', 'c', 0, 0, 0, 0, 'm', 'i', 'f', '1'};
    const bytes ftyp = make_box("ftyp", ftyp_body);

    bytes iinf_body;
    put_u16(iinf_body, static_cast<uint16_t>(items.size()));
    for (const auto& it : items) append(iinf_body, make_infe(it.id, it.type.c_str()));
    const bytes iinf = make_fullbox("iinf", 0, 0, iinf_body);

    bytes pitm_body;
    put_u16(pitm_body, primary_id);
    const bytes pitm = make_fullbox("pitm", 0, 0, pitm_body);

    bytes iref_body;
    for (const auto& r : refs) append(iref_body, r);
    const bytes iref = refs.empty() ? bytes{} : make_fullbox("iref", 0, 0, iref_body);

    bytes mdat_payload;
    for (const auto& it : items) append(mdat_payload, it.payload);

    auto make_meta = [&](uint32_t mdat_body_offset) {
        bytes iloc_body;
        iloc_body.push_back(0x44); // offset=4, length=4
        iloc_body.push_back(0x00); // base=0, index=0
        put_u16(iloc_body, static_cast<uint16_t>(items.size()));
        uint32_t cursor = mdat_body_offset;
        for (const auto& it : items) {
            put_u16(iloc_body, it.id);
            put_u16(iloc_body, 0); // data_reference_index
            put_u16(iloc_body, 1); // extent_count
            put_u32(iloc_body, cursor);
            put_u32(iloc_body, static_cast<uint32_t>(it.payload.size()));
            cursor += static_cast<uint32_t>(it.payload.size());
        }
        const bytes iloc = make_fullbox("iloc", 0, 0, iloc_body);
        bytes meta_body;
        append(meta_body, pitm);
        append(meta_body, iinf);
        append(meta_body, iloc);
        if (!iref.empty()) append(meta_body, iref);
        if (!iprp_box.empty()) append(meta_body, iprp_box);
        return make_fullbox("meta", 0, 0, meta_body);
    };

    bytes meta = make_meta(0);
    meta = make_meta(static_cast<uint32_t>(ftyp.size() + meta.size() + 8));
    bytes out = ftyp;
    append(out, meta);
    append(out, make_box("mdat", mdat_payload));
    return out;
}

std::filesystem::path write_temp(const std::string& name, const bytes& data) {
    auto dir = std::filesystem::temp_directory_path() / "lpb_w1a_heif_tests";
    std::filesystem::create_directories(dir);
    auto p = dir / name;
    std::ofstream f(p, std::ios::binary | std::ios::trunc);
    f.write(reinterpret_cast<const char*>(data.data()), static_cast<std::streamsize>(data.size()));
    REQUIRE(bool(f));
    return p;
}

void inspect_expect_ok(lpb_context* ctx, const std::filesystem::path& path, lpb_source_media_facts& facts) {
    facts = {};
    facts.struct_size = sizeof(facts);
    const std::string utf8 = path.string();
    REQUIRE(lpb_inspect_media(ctx, utf8.c_str(), nullptr, &facts) == LPB_RESULT_OK);
    uint32_t subcode = 999;
    REQUIRE(lpb_get_last_inspection_subcode_v1(ctx, &subcode) == LPB_RESULT_OK);
    REQUIRE(subcode == LPB_INSPECTION_SUBCODE_NONE);
}

void inspect_expect_fail(lpb_context* ctx, const std::filesystem::path& path,
    lpb_inspection_failure_category expected_cat, uint32_t expected_subcode)
{
    lpb_source_media_facts facts{};
    facts.struct_size = sizeof(facts);
    const std::string utf8 = path.string();
    REQUIRE(lpb_inspect_media(ctx, utf8.c_str(), nullptr, &facts) != LPB_RESULT_OK);
    lpb_inspection_status status{};
    status.struct_size = sizeof(status);
    REQUIRE(lpb_get_last_inspection_status(ctx, &status) == LPB_RESULT_OK);
    REQUIRE(status.category == expected_cat);
    REQUIRE(status.stage == LPB_INSPECTION_STAGE_CONTAINER);
    uint32_t subcode = 0;
    REQUIRE(lpb_get_last_inspection_subcode_v1(ctx, &subcode) == LPB_RESULT_OK);
    REQUIRE(subcode == expected_subcode);
}

void test_multi_ipma(lpb_context* ctx) {
    // ISO/IEC 14496-12 §8.11.14: flags=0 (7-bit property index) + flags=1 (15-bit property index) in same iprp.
    // Put 130 dummy properties so auxC sits at index 130 (> 127), while ispe=1 and colr=2 sit in ipma(flags=0).
    bytes ipco_body;
    append(ipco_body, make_ispe(4032, 3024));                                       // prop 1
    append(ipco_body, make_colr_prof(bytes{1, 2, 3, 4, 5, 6, 7, 8}));               // prop 2
    for (int i = 3; i <= 129; ++i) append(ipco_body, make_box("free", {0, 0}));     // props 3..129
    append(ipco_body, make_auxc("urn:com:apple:photo:2020:aux:hdrgainmap"));        // prop 130

    // ipma #1: version=0, flags=0 -> item 1 -> [1 (ispe), 2 (colr)]
    bytes ipma0_body;
    put_u32(ipma0_body, 1); // entry_count
    put_u16(ipma0_body, 1); // item_id = 1
    ipma0_body.push_back(2); // assoc_count = 2
    ipma0_body.push_back(1); // ispe
    ipma0_body.push_back(2); // colr
    const bytes ipma0 = make_fullbox("ipma", 0, 0, ipma0_body);

    // ipma #2: version=0, flags=1 -> item 2 -> [130 (auxC)], AND item 1 -> [129 (free)] (same item split across ipma boxes)
    bytes ipma1_body;
    put_u32(ipma1_body, 2); // entry_count
    put_u16(ipma1_body, 1); // item_id = 1
    ipma1_body.push_back(1);
    put_u16(ipma1_body, 129);
    put_u16(ipma1_body, 2); // item_id = 2
    ipma1_body.push_back(1);
    put_u16(ipma1_body, 130);
    const bytes ipma1 = make_fullbox("ipma", 0, 1, ipma1_body);

    bytes iprp_body;
    append(iprp_body, make_box("ipco", ipco_body));
    append(iprp_body, ipma0);
    append(iprp_body, ipma1);

    const bytes data = build_heif(
        1,
        { {1, "hvc1", {1, 2, 3, 4}}, {2, "hvc1", {5, 6, 7, 8}} },
        { make_ref("auxl", 2, {1}) },
        make_box("iprp", iprp_body));

    auto path = write_temp("multi_ipma_valid.heic", data);
    lpb_source_media_facts facts{};
    inspect_expect_ok(ctx, path, facts);
    REQUIRE(facts.auxiliary_count == 1);
    REQUIRE(facts.gain_map.is_present == 1);
    REQUIRE(facts.gain_map.item_id == 2);

    // Also verify observe_primary_item_properties reads ispe from ipma #1 even when ipma #2 follows!
    lpb::containers::heif_primary_properties props{};
    std::string err;
    REQUIRE(lpb::containers::observe_primary_item_properties(data, props, err));
    REQUIRE(props.width == 4032 && props.height == 3024);

    // Also verify preservation_heic.cpp handles multi-ipma cleanly (ICC + GainMap)!
    lpb_preservation_observation pobs{};
    pobs.struct_size = sizeof(pobs);
    REQUIRE(lpb_capture_preservation_observation(ctx, path.string().c_str(),
        LPB_SOURCE_PROTOCOL_NON_LIVE, LPB_IMAGE_CONTAINER_HEIC, &pobs) == LPB_RESULT_OK);
    REQUIRE((pobs.flags & LPB_POBS_ICC_PARSE_ERROR) == 0);
    REQUIRE((pobs.flags & LPB_POBS_HAS_ICC) != 0);
    REQUIRE((pobs.flags & LPB_POBS_HEIC_AUX_AMBIGUOUS) == 0);
    REQUIRE((pobs.flags & LPB_POBS_HAS_HEIC_GAINMAP_SEMANTIC) != 0);

    // Also verify preservation_orientation.cpp observes multi-ipma identity & irot/imir transforms!
    lpb_image_orientation_observation_v1 orient{};
    orient.struct_size = sizeof(orient);
    orient.api_version = LPB_IMAGE_ORIENTATION_API_V1;
    REQUIRE(lpb_observe_image_orientation_v1(ctx, path.string().c_str(), LPB_IMAGE_CONTAINER_HEIC, &orient) == LPB_RESULT_OK);
    REQUIRE(orient.status == LPB_IMAGE_ORIENTATION_STATUS_VERIFIED);
    REQUIRE(orient.clockwise_rotation_degrees == 0);
    REQUIRE(orient.reflection == LPB_IMAGE_ORIENTATION_REFLECTION_NONE);

    // Split irot (prop 3 in ipma flags=0, angle=3 -> 270 CCW / 90 CW) and imir (prop 129 in ipma flags=1, axis=1 -> H-flip).
    bytes orient_ipco_body;
    append(orient_ipco_body, make_ispe(4032, 3024));                                       // prop 1
    append(orient_ipco_body, make_colr_prof(bytes{1, 2, 3, 4, 5, 6, 7, 8}));               // prop 2
    append(orient_ipco_body, make_box("irot", {3}));                                       // prop 3 (90 deg CW)
    for (int i = 4; i <= 128; ++i) append(orient_ipco_body, make_box("free", {0, 0}));     // props 4..128
    append(orient_ipco_body, make_box("imir", {1}));                                       // prop 129 (H-mirror)
    append(orient_ipco_body, make_auxc("urn:com:apple:photo:2020:aux:hdrgainmap"));        // prop 130

    bytes orient_ipma0_body;
    put_u32(orient_ipma0_body, 1);
    put_u16(orient_ipma0_body, 1);
    orient_ipma0_body.push_back(3);
    orient_ipma0_body.push_back(1);
    orient_ipma0_body.push_back(2);
    orient_ipma0_body.push_back(3); // irot
    bytes orient_iprp_body;
    append(orient_iprp_body, make_box("ipco", orient_ipco_body));
    append(orient_iprp_body, make_fullbox("ipma", 0, 0, orient_ipma0_body));
    append(orient_iprp_body, ipma1); // item 1 -> prop 129 (imir), item 2 -> prop 130 (auxC)

    const bytes orient_data = build_heif(
        1,
        { {1, "hvc1", {1, 2, 3, 4}}, {2, "hvc1", {5, 6, 7, 8}} },
        { make_ref("auxl", 2, {1}) },
        make_box("iprp", orient_iprp_body));
    auto orient_path = write_temp("multi_ipma_orient_valid.heic", orient_data);
    orient = {};
    orient.struct_size = sizeof(orient);
    orient.api_version = LPB_IMAGE_ORIENTATION_API_V1;
    REQUIRE(lpb_observe_image_orientation_v1(ctx, orient_path.string().c_str(), LPB_IMAGE_CONTAINER_HEIC, &orient) == LPB_RESULT_OK);
    REQUIRE(orient.status == LPB_IMAGE_ORIENTATION_STATUS_VERIFIED);
    REQUIRE(orient.clockwise_rotation_degrees == 90);
    REQUIRE(orient.reflection == LPB_IMAGE_ORIENTATION_REFLECTION_HORIZONTAL);

    // Negative: duplicate (version=0, flags=0) ipma boxes must fail closed with HeifDupIpma.
    bytes dup_iprp_body;
    append(dup_iprp_body, make_box("ipco", ipco_body));
    append(dup_iprp_body, ipma0);
    bytes ipma0_dup_body;
    put_u32(ipma0_dup_body, 1);
    put_u16(ipma0_dup_body, 2);
    ipma0_dup_body.push_back(1);
    ipma0_dup_body.push_back(3);
    append(dup_iprp_body, make_fullbox("ipma", 0, 0, ipma0_dup_body));
    const bytes dup_ipma_data = build_heif(
        1,
        { {1, "hvc1", {1, 2, 3, 4}}, {2, "hvc1", {5, 6, 7, 8}} },
        { make_ref("auxl", 2, {1}) },
        make_box("iprp", dup_iprp_body));
    auto dup_vf_path = write_temp("multi_ipma_dup_vf.heic", dup_ipma_data);
    inspect_expect_fail(ctx, dup_vf_path,
        LPB_INSPECTION_FAILURE_AMBIGUOUS, LPB_INSPECTION_SUBCODE_HEIF_DUP_IPMA);
    orient = {};
    orient.struct_size = sizeof(orient);
    orient.api_version = LPB_IMAGE_ORIENTATION_API_V1;
    REQUIRE(lpb_observe_image_orientation_v1(ctx, dup_vf_path.string().c_str(), LPB_IMAGE_CONTAINER_HEIC, &orient) == LPB_RESULT_OK);
    REQUIRE(orient.status == LPB_IMAGE_ORIENTATION_STATUS_UNKNOWN);

    // Negative: duplicate (item_id, property_index) across two distinct (version, flags) ipma boxes -> HeifDupIpmaAssoc.
    bytes cross_dup_body;
    put_u32(cross_dup_body, 1);
    put_u16(cross_dup_body, 1);
    cross_dup_body.push_back(1);
    put_u16(cross_dup_body, 1); // prop 1 already associated with item 1 in ipma0!
    bytes cross_iprp_body;
    append(cross_iprp_body, make_box("ipco", ipco_body));
    append(cross_iprp_body, ipma0);
    append(cross_iprp_body, make_fullbox("ipma", 0, 1, cross_dup_body));
    const bytes cross_dup_data = build_heif(
        1,
        { {1, "hvc1", {1, 2, 3, 4}}, {2, "hvc1", {5, 6, 7, 8}} },
        { make_ref("auxl", 2, {1}) },
        make_box("iprp", cross_iprp_body));
    auto cross_dup_path = write_temp("multi_ipma_dup_assoc.heic", cross_dup_data);
    inspect_expect_fail(ctx, cross_dup_path,
        LPB_INSPECTION_FAILURE_AMBIGUOUS, LPB_INSPECTION_SUBCODE_HEIF_DUP_IPMA_ASSOC);
    orient = {};
    orient.struct_size = sizeof(orient);
    orient.api_version = LPB_IMAGE_ORIENTATION_API_V1;
    REQUIRE(lpb_observe_image_orientation_v1(ctx, cross_dup_path.string().c_str(), LPB_IMAGE_CONTAINER_HEIC, &orient) == LPB_RESULT_OK);
    REQUIRE(orient.status == LPB_IMAGE_ORIENTATION_STATUS_UNKNOWN);
}

void test_multi_target_auxl_and_non_gainmap_urn(lpb_context* ctx) {
    // ISO/IEC 23008-12 §6.5.8:
    // - aux item 2 references BOTH primary item 1 and alternate derived item 3 via single auxl box [1, 3].
    // - non-GainMap aux items 4 and 5 share the SAME auxC URN (with distinct aux_subtype bytes),
    //   and aux items 6 and 7 both omit auxC!
    bytes ipco_body;
    append(ipco_body, make_auxc("urn:com:apple:photo:2020:aux:hdrgainmap"));              // prop 1
    append(ipco_body, make_auxc("urn:com:apple:photo:2020:aux:semanticskinmatte", {1}));  // prop 2
    append(ipco_body, make_auxc("urn:com:apple:photo:2020:aux:semanticskinmatte", {2}));  // prop 3

    bytes ipma_body;
    put_u32(ipma_body, 3);
    put_u16(ipma_body, 2); ipma_body.push_back(1); ipma_body.push_back(1);
    put_u16(ipma_body, 4); ipma_body.push_back(1); ipma_body.push_back(2);
    put_u16(ipma_body, 5); ipma_body.push_back(1); ipma_body.push_back(3);

    bytes iprp_body;
    append(iprp_body, make_box("ipco", ipco_body));
    append(iprp_body, make_fullbox("ipma", 0, 0, ipma_body));

    const bytes data = build_heif(
        1,
        {
            {1, "hvc1", {1, 1, 1, 1}},
            {2, "hvc1", {2, 2, 2, 2}},
            {3, "hvc1", {3, 3, 3, 3}},
            {4, "hvc1", {4, 4, 4, 4}},
            {5, "hvc1", {5, 5, 5, 5}},
            {6, "hvc1", {6, 6, 6, 6}},
            {7, "hvc1", {7, 7, 7, 7}},
        },
        {
            make_ref("auxl", 2, {1, 3}),
            make_ref("auxl", 4, {1}),
            make_ref("auxl", 5, {1}),
            make_ref("auxl", 6, {1}),
            make_ref("auxl", 7, {1}),
        },
        make_box("iprp", iprp_body));

    auto path = write_temp("multi_target_auxl_valid.heic", data);
    lpb_source_media_facts facts{};
    inspect_expect_ok(ctx, path, facts);
    REQUIRE(facts.auxiliary_count == 5);
    REQUIRE(facts.gain_map.is_present == 1);
    REQUIRE(facts.gain_map.item_id == 2);

    // preservation_heic.cpp must also accept valid multi-target auxl without setting ambiguous!
    lpb_preservation_observation pobs{};
    pobs.struct_size = sizeof(pobs);
    REQUIRE(lpb_capture_preservation_observation(ctx, path.string().c_str(),
        LPB_SOURCE_PROTOCOL_NON_LIVE, LPB_IMAGE_CONTAINER_HEIC, &pobs) == LPB_RESULT_OK);
    REQUIRE((pobs.flags & LPB_POBS_HEIC_AUX_AMBIGUOUS) == 0);
    REQUIRE((pobs.flags & LPB_POBS_HAS_HEIC_GAINMAP_SEMANTIC) != 0);
    REQUIRE(pobs.heic_aux_item_id == 2);

    // Negative 1: duplicate targets inside same auxl box [1, 1] -> HeifDupIrefTarget.
    const bytes dup_target = build_heif(
        1,
        { {1, "hvc1", {1, 2, 3, 4}}, {2, "hvc1", {5, 6, 7, 8}} },
        { make_ref("auxl", 2, {1, 1}) },
        {});
    inspect_expect_fail(ctx, write_temp("auxl_dup_target.heic", dup_target),
        LPB_INSPECTION_FAILURE_AMBIGUOUS, LPB_INSPECTION_SUBCODE_HEIF_DUP_IREF_TARGET);

    // Negative 2: auxl with from == primary_id -> HeifAuxlMultiTarget.
    const bytes from_primary = build_heif(
        1,
        { {1, "hvc1", {1, 2, 3, 4}}, {2, "hvc1", {5, 6, 7, 8}} },
        { make_ref("auxl", 1, {2}) },
        {});
    inspect_expect_fail(ctx, write_temp("auxl_from_primary.heic", from_primary),
        LPB_INSPECTION_FAILURE_AMBIGUOUS, LPB_INSPECTION_SUBCODE_HEIF_AUXL_MULTI_TARGET);

    // Negative 3: dual GainMap auxl conflict must stay fail-closed -> HeifAuxlDupRelType.
    bytes dual_gm_ipco;
    append(dual_gm_ipco, make_auxc("urn:com:apple:photo:2020:aux:hdrgainmap"));
    append(dual_gm_ipco, make_auxc("urn:com:photo:aux:hdrgainmap"));
    bytes dual_gm_ipma;
    put_u32(dual_gm_ipma, 2);
    put_u16(dual_gm_ipma, 2); dual_gm_ipma.push_back(1); dual_gm_ipma.push_back(1);
    put_u16(dual_gm_ipma, 3); dual_gm_ipma.push_back(1); dual_gm_ipma.push_back(2);
    bytes dual_gm_iprp;
    append(dual_gm_iprp, make_box("ipco", dual_gm_ipco));
    append(dual_gm_iprp, make_fullbox("ipma", 0, 0, dual_gm_ipma));
    const bytes dual_gm = build_heif(
        1,
        { {1, "hvc1", {1, 2, 3, 4}}, {2, "hvc1", {5, 6, 7, 8}}, {3, "hvc1", {9, 10, 11, 12}} },
        { make_ref("auxl", 2, {1}), make_ref("auxl", 3, {1}) },
        make_box("iprp", dual_gm_iprp));
    inspect_expect_fail(ctx, write_temp("auxl_dual_gainmap.heic", dual_gm),
        LPB_INSPECTION_FAILURE_AMBIGUOUS, LPB_INSPECTION_SUBCODE_HEIF_AUXL_DUP_REL_TYPE);
}

void test_shared_dimg_dag_and_repeated_grid_tiles(lpb_context* ctx) {
    // 1. Shared acyclic dimg DAG (diamond):
    //    tmap(1) -> [grid(2), grid(3)], where BOTH grid(2) and grid(3) share tile hvc1(4),
    //    AND grid(2) repeats tile 4 twice [4, 5, 4] (ISO/IEC 23008-12 §6.6.2.3.1)!
    bytes ipco_body;
    append(ipco_body, make_auxc("urn:com:apple:photo:2020:aux:hdrgainmap"));
    bytes ipma_body;
    put_u32(ipma_body, 1);
    put_u16(ipma_body, 6); ipma_body.push_back(1); ipma_body.push_back(1);
    bytes iprp_body;
    append(iprp_body, make_box("ipco", ipco_body));
    append(iprp_body, make_fullbox("ipma", 0, 0, ipma_body));

    const bytes dag_data = build_heif(
        1,
        {
            {1, "tmap", {1, 1, 1, 1}},
            {2, "grid", {2, 2, 2, 2}},
            {3, "grid", {3, 3, 3, 3}},
            {4, "hvc1", {4, 4, 4, 4}},
            {5, "hvc1", {5, 5, 5, 5}},
            {6, "grid", {6, 6, 6, 6}},
            {7, "hvc1", {7, 7, 7, 7}},
        },
        {
            make_ref("dimg", 1, {2, 3}),
            make_ref("dimg", 2, {4, 5, 4}), // repeated tile 4 in grid
            make_ref("dimg", 3, {4, 5}),    // shared acyclic nodes 4 & 5
            make_ref("dimg", 6, {7, 7}),    // repeated tile in auxiliary grid
            make_ref("auxl", 6, {1}),
        },
        make_box("iprp", iprp_body));

    lpb_source_media_facts facts{};
    inspect_expect_ok(ctx, write_temp("shared_dimg_dag_valid.heic", dag_data), facts);
    REQUIRE(facts.auxiliary_count == 1);
    REQUIRE(facts.gain_map.is_present == 1);
    REQUIRE(facts.auxiliary_items[0].item_id == 6);
    REQUIRE(facts.auxiliary_items[0].dependency_count == 1); // deduplicated [7, 7] -> [7]
    REQUIRE(facts.auxiliary_items[0].dependency_item_ids[0] == 7);

    // 2. Negative: true cycle in dimg MUST still fail closed with HeifDimgCycle!
    const bytes cycle_data = build_heif(
        1,
        { {1, "hvc1", {1, 2, 3, 4}}, {2, "grid", {5, 6, 7, 8}}, {3, "grid", {9, 10, 11, 12}} },
        { make_ref("dimg", 2, {3}), make_ref("dimg", 3, {2}), make_ref("auxl", 2, {1}) },
        {});
    inspect_expect_fail(ctx, write_temp("dimg_cycle.heic", cycle_data),
        LPB_INSPECTION_FAILURE_AMBIGUOUS, LPB_INSPECTION_SUBCODE_HEIF_DIMG_CYCLE);

    // 3. Negative: repeated target on non-grid (tmap) dimg must fail closed with HeifDupIrefTarget!
    const bytes dup_tmap = build_heif(
        1,
        { {1, "tmap", {1, 2, 3, 4}}, {2, "hvc1", {5, 6, 7, 8}} },
        { make_ref("dimg", 1, {2, 2}) },
        {});
    inspect_expect_fail(ctx, write_temp("tmap_dup_target.heic", dup_tmap),
        LPB_INSPECTION_FAILURE_AMBIGUOUS, LPB_INSPECTION_SUBCODE_HEIF_DUP_IREF_TARGET);
}
} // namespace

int main() {
    lpb_context* ctx = nullptr;
    try {
        REQUIRE(lpb_create_context(nullptr, &ctx) == LPB_RESULT_OK && ctx != nullptr);
        test_multi_ipma(ctx);
        test_multi_target_auxl_and_non_gainmap_urn(ctx);
        test_shared_dimg_dag_and_repeated_grid_tiles(ctx);
        lpb_destroy_context(ctx);
        std::cout << "heif_iso_compliance_tests: ALL PASS\n";
        return 0;
    } catch (const std::exception& ex) {
        if (ctx) lpb_destroy_context(ctx);
        std::cerr << "heif_iso_compliance_tests FAILED: " << ex.what() << "\n";
        return 1;
    }
}
