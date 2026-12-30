#include "media/preservation/preservation_internal.h"
#include "containers/heif_internal.h"

using namespace lpb::media::preservation_detail;

namespace lpb::media::preservation_detail {
std::vector<isobmff_box> parse_boxes(const uint8_t* data, size_t start, size_t end) {
    std::vector<isobmff_box> boxes;
    size_t p = start;
    while (p + 8 <= end) {
        isobmff_box_header hdr{};
        if (!try_read_box_header(data, p, end, hdr)) break;
        if (hdr.size < 8 || p + hdr.size > end) break;
        char type_str[5]{};
        std::memcpy(type_str, data + p + 4, 4);
        isobmff_box box;
        box.type = type_str;
        box.start = p;
        box.size = hdr.size;
        box.header_size = hdr.header_size;
        box.body_start = p + hdr.header_size;
        box.body_size = hdr.size - hdr.header_size;
        boxes.push_back(std::move(box));
        p += hdr.size;
    }
    return boxes;
}

bool parse_boxes_strict(
    const uint8_t* data,
    size_t start,
    size_t end,
    std::vector<isobmff_box>& boxes) {
    boxes.clear();
    if (!data || start > end) return false;
    size_t p = start;
    while (p < end) {
        if (end - p < 8) return false;
        isobmff_box_header hdr{};
        if (!try_read_box_header(data, p, end, hdr) || hdr.size < 8 || hdr.size > end - p) return false;
        char type_str[5]{};
        std::memcpy(type_str, data + p + 4, 4);
        isobmff_box box;
        box.type = type_str;
        box.start = p;
        box.size = hdr.size;
        box.header_size = hdr.header_size;
        box.body_start = p + hdr.header_size;
        box.body_size = hdr.size - hdr.header_size;
        boxes.push_back(std::move(box));
        p += hdr.size;
    }
    return p == end;
}


bool parse_ipma_box(
    std::span<const uint8_t> data,
    const isobmff_box& ipma,
    size_t property_count,
    std::vector<ipma_association>& out_associations)
{
    if (ipma.body_size < 8 || ipma.start > data.size() || ipma.size > data.size() - ipma.start) return false;
    size_t p = ipma.body_start;
    const size_t end = ipma.start + ipma.size;
    if (p + 4 > end) return false;

    const uint8_t version = data[p++];
    if (version > 1) return false;
    const uint32_t flags = (static_cast<uint32_t>(data[p]) << 16) |
                           (static_cast<uint32_t>(data[p + 1]) << 8) |
                           static_cast<uint32_t>(data[p + 2]);
    p += 3;
    // Only the large_property_index bit is supported; all reserved flags fail closed.
    if ((flags & ~1u) != 0) return false;
    const bool large_index = (flags & 1u) != 0;

    if (p + 4 > end) return false;
    const uint32_t entry_count = read_be32u(data.data() + p);
    p += 4;
    // An entry consumes an item id and an association count even when it has no
    // properties. Validate this byte budget before trusting the count for reserve.
    // This also bounds allocations to actual container bytes, not a declared count.
    const size_t id_size = version == 0 ? 2 : 4;
    if (entry_count > (end - p) / (id_size + 1)) return false;
    // Observation is a bounded capability, not an unbounded item-graph loader.
    // Retain the full v0 item-id domain for v1 too, with up to 16 associations
    // per budgeted item on average. Larger graphs yield Unknown/parse-error;
    // no partial association proof is consumed by any caller.
    constexpr size_t max_observed_items = 65536;
    constexpr size_t max_observed_associations = 1048576;
    if (entry_count > max_observed_items) return false;
    // Ordered sets give deterministic O(log n) duplicate checks even for
    // attacker-chosen ids; a hash table can still have adversarial collisions.
    std::set<uint32_t> seen_items;
    std::set<uint64_t> seen_associations;

    for (uint32_t i = 0; i < entry_count; ++i) {
        if (p > end || id_size + 1 > end - p) return false;
        const uint32_t item_id = version == 0 ? read_be16u(data.data() + p) : read_be32u(data.data() + p);
        p += id_size;
        if (!seen_items.insert(item_id).second) return false;

        const uint8_t association_count = data[p++];
        if (association_count > max_observed_associations - seen_associations.size()) return false;
        for (uint8_t a = 0; a < association_count; ++a) {
            const size_t association_size = large_index ? 2 : 1;
            if (association_size > end - p) return false;
            const uint32_t raw = large_index ? read_be16u(data.data() + p) : data[p];
            p += association_size;
            const uint32_t property_index = large_index ? (raw & 0x7FFFu) : (raw & 0x7Fu);
            if (property_index == 0 || property_index > property_count) return false;
            const uint64_t association = (static_cast<uint64_t>(item_id) << 32) | property_index;
            if (!seen_associations.insert(association).second) return false;
            out_associations.push_back({ item_id, property_index });
        }
    }

    return p == end;
}

bool parse_ipma_boxes(
    std::span<const uint8_t> data,
    const std::vector<const isobmff_box*>& ipma_boxes,
    size_t property_count,
    std::vector<ipma_association>& out_associations)
{
    out_associations.clear();
    // ISO/IEC 14496-12 §8.11.14 permits 0..N ipma boxes with distinct (version, flags).
    constexpr size_t max_observed_associations = 1048576;
    std::set<std::pair<uint8_t, uint32_t>> seen_version_flags;
    std::set<uint64_t> seen_associations;
    for (const isobmff_box* ipma : ipma_boxes) {
        if (!ipma || ipma->body_size < 8 || ipma->start > data.size() || ipma->size > data.size() - ipma->start) {
            return false;
        }
        const uint8_t version = data[ipma->body_start];
        const uint32_t flags = (static_cast<uint32_t>(data[ipma->body_start + 1]) << 16) |
                               (static_cast<uint32_t>(data[ipma->body_start + 2]) << 8) |
                               static_cast<uint32_t>(data[ipma->body_start + 3]);
        if (version > 1 || (flags & ~1u) != 0) return false;
        if (!seen_version_flags.emplace(version, flags).second) return false;

        std::vector<ipma_association> box_associations;
        if (!parse_ipma_box(data, *ipma, property_count, box_associations)) return false;
        if (box_associations.size() > max_observed_associations - seen_associations.size()) return false;
        for (const auto& assoc : box_associations) {
            const uint64_t key = (static_cast<uint64_t>(assoc.item_id) << 32) | assoc.property_index;
            if (!seen_associations.insert(key).second) return false;
            out_associations.push_back(assoc);
        }
    }
    return true;
}

bool parse_iinf_item_ids(
    std::span<const uint8_t> data,
    const std::vector<isobmff_box>& meta_children,
    bool& has_iinf,
    std::set<uint32_t>& out_ids)
{
    has_iinf = false;
    out_ids.clear();
    const isobmff_box* iinf = nullptr;
    for (const auto& b : meta_children) {
        if (b.type == "iinf") {
            if (iinf) return false;
            iinf = &b;
        }
    }
    if (!iinf) return true;
    has_iinf = true;
    if (iinf->body_size < 6 || iinf->start > data.size() || iinf->size > data.size() - iinf->start) return false;
    size_t p = iinf->body_start;
    const size_t end = iinf->start + iinf->size;
    const uint8_t ver = data[p++];
    if (ver > 1 || data[p] != 0 || data[p + 1] != 0 || data[p + 2] != 0) return false;
    p += 3;
    uint32_t count = 0;
    if (ver == 0) {
        if (p + 2 > end) return false;
        count = read_be16u(data.data() + p);
        p += 2;
    } else {
        if (p + 4 > end) return false;
        count = read_be32u(data.data() + p);
        p += 4;
    }
    std::vector<isobmff_box> children;
    if (!parse_boxes_strict(data.data(), p, end, children) || children.size() != count) return false;
    for (const auto& child : children) {
        if (child.type != "infe" || child.body_size < 8) return false;
        const uint8_t infe_ver = data[child.body_start];
        if (infe_ver < 2 || infe_ver > 3) return false;
        const size_t id_pos = child.body_start + 4;
        const size_t id_size = infe_ver == 2 ? 2u : 4u;
        if (id_pos + id_size > child.start + child.size) return false;
        const uint32_t item_id = infe_ver == 2
            ? read_be16u(data.data() + id_pos)
            : read_be32u(data.data() + id_pos);
        if (item_id == 0 || !out_ids.insert(item_id).second) return false;
    }
    return true;
}
} // namespace lpb::media::preservation_detail

namespace lpb::media::preservation_detail {
bool extract_heic_item_payload(
    const uint8_t* data,
    size_t data_size,
    size_t iloc_body,
    size_t iloc_size,
    const isobmff_box* idat,
    uint32_t target_item_id,
    std::vector<uint8_t>& out_payload) {
    if (!data || iloc_body > data_size || iloc_size > data_size - iloc_body || iloc_size < 8) return false;
    size_t p = iloc_body;
    const size_t end = iloc_body + iloc_size;

    const uint8_t ver = data[p++];
    if (ver > 2 || p + 3 > end) return false;
    // iloc is a FullBox, and this implementation does not support reserved flags.
    if (data[p] != 0 || data[p + 1] != 0 || data[p + 2] != 0) return false;
    p += 3;

    if (p + 2 > end) return false;
    const uint8_t b1 = data[p++];
    const uint8_t b2 = data[p++];
    const uint8_t offset_size = (b1 >> 4) & 0x0F;
    const uint8_t length_size = b1 & 0x0F;
    const uint8_t base_offset_size = (b2 >> 4) & 0x0F;
    const uint8_t index_size = (ver == 1 || ver == 2) ? (b2 & 0x0F) : 0;
    if (ver == 0 && (b2 & 0x0F) != 0) return false;

    const auto valid_sz = [](uint8_t s) noexcept { return s == 0 || s == 4 || s == 8; };
    if (!valid_sz(offset_size) || !valid_sz(length_size) ||
        !valid_sz(base_offset_size) || !valid_sz(index_size)) return false;

    uint32_t item_count = 0;
    if (ver < 2) {
        if (p + 2 > end) return false;
        item_count = read_be16u(data + p);
        p += 2;
    } else {
        if (p + 4 > end) return false;
        item_count = read_be32u(data + p);
        p += 4;
    }

    bool found_target = false;
    uint64_t target_offset = 0;
    uint64_t target_length = 0;
    const auto read_uint_sz = [&](uint8_t sz, uint64_t& value) noexcept {
        if (sz > 8 || p > end || sz > end - p) return false;
        value = 0;
        for (uint8_t i = 0; i < sz; ++i) {
            if (value > (std::numeric_limits<uint64_t>::max() >> 8)) return false;
            value = (value << 8) | data[p++];
        }
        return true;
    };

    for (uint32_t i = 0; i < item_count; ++i) {
        if (p > end || (ver < 2 ? 2u : 4u) > end - p) return false;
        const uint32_t item_id = ver < 2 ? read_be16u(data + p) : read_be32u(data + p);
        p += ver < 2 ? 2 : 4;

        uint16_t construction_method = 0;
        if (ver == 1 || ver == 2) {
            if (p + 2 > end) return false;
            construction_method = read_be16u(data + p);
            p += 2;
            if ((construction_method & 0xFFF0u) != 0 || construction_method > 1) return false;
        }

        if (p + 2 > end) return false;
        const uint16_t data_reference_index = read_be16u(data + p);
        p += 2;
        if (data_reference_index != 0) return false;

        uint64_t base_offset = 0;
        if (!read_uint_sz(base_offset_size, base_offset)) return false;
        if (p + 2 > end) return false;
        const uint16_t extent_count = read_be16u(data + p);
        p += 2;
        if (item_id == target_item_id && (found_target || extent_count != 1)) return false;

        for (uint16_t e = 0; e < extent_count; ++e) {
            if ((ver == 1 || ver == 2) && index_size > 0) {
                uint64_t ignored_index = 0;
                if (!read_uint_sz(index_size, ignored_index)) return false;
            }
            uint64_t extent_offset = 0;
            uint64_t extent_length = 0;
            if (!read_uint_sz(offset_size, extent_offset) || !read_uint_sz(length_size, extent_length)) return false;
            const uint64_t owner_start = construction_method == 1 ? (idat ? idat->body_start : 0) : 0;
            const uint64_t owner_size = construction_method == 1 ? (idat ? idat->body_size : 0) : data_size;
            if (construction_method == 1 && !idat) return false;
            if (base_offset > owner_size || extent_offset > owner_size - base_offset ||
                extent_length > owner_size - base_offset - extent_offset) return false;
            if (item_id == target_item_id) {
                if (extent_length == 0) return false;
                target_offset = owner_start + base_offset + extent_offset;
                target_length = extent_length;
                found_target = true;
            }
        }
    }

    if (!found_target || p != end || target_offset > data_size || target_length > data_size - target_offset) return false;
    out_payload.assign(data + target_offset, data + target_offset + target_length);
    return !out_payload.empty();
}

uint32_t extract_heic_primary_item_id(const uint8_t* data, const std::vector<isobmff_box>& meta_children, lpb_preservation_observation* out) {
    const isobmff_box* pitm = nullptr;
    for (const auto& b : meta_children) {
        if (b.type == "pitm") {
            if (pitm) {
                out->flags |= LPB_POBS_CODESTREAM_ERROR; // Duplicate pitm rejected
                return 0;
            }
            pitm = &b;
        }
    }
    if (!pitm) {
        out->flags |= LPB_POBS_CODESTREAM_ERROR; // Missing pitm rejected
        return 0;
    }
    if (pitm->body_size < 4) {
        out->flags |= LPB_POBS_CODESTREAM_ERROR; // Malformed pitm
        return 0;
    }
    uint8_t ver = data[pitm->body_start];
    if (data[pitm->body_start + 1] != 0 || data[pitm->body_start + 2] != 0 || data[pitm->body_start + 3] != 0) {
        out->flags |= LPB_POBS_CODESTREAM_ERROR;
        return 0;
    }
    if (ver == 0 && pitm->body_size == 6) {
        uint32_t id = read_be16u(data + pitm->body_start + 4);
        if (id == 0) {
            out->flags |= LPB_POBS_CODESTREAM_ERROR;
            return 0;
        }
        return id;
    } else if (ver == 1 && pitm->body_size == 8) {
        uint32_t id = read_be32u(data + pitm->body_start + 4);
        if (id == 0) {
            out->flags |= LPB_POBS_CODESTREAM_ERROR;
            return 0;
        }
        return id;
    }
    out->flags |= LPB_POBS_CODESTREAM_ERROR;
    return 0;
}

void observe_heic_codestream(std::span<const uint8_t> data, const std::vector<isobmff_box>& meta_children, uint32_t primary_id, lpb_preservation_observation* out) {
    if (primary_id == 0) {
        out->flags |= LPB_POBS_CODESTREAM_ERROR;
        return;
    }

    const isobmff_box* iloc = nullptr;
    for (const auto& b : meta_children) {
        if (b.type == "iloc") {
            if (iloc) {
                out->flags |= LPB_POBS_CODESTREAM_ERROR;
                return;
            }
            iloc = &b;
        }
    }
    if (!iloc) {
        out->flags |= LPB_POBS_CODESTREAM_ERROR;
        return;
    }

    const isobmff_box* idat = nullptr;
    for (const auto& b : meta_children) {
        if (b.type == "idat") {
            if (idat) {
                out->flags |= LPB_POBS_CODESTREAM_ERROR;
                return;
            }
            idat = &b;
        }
    }

    std::vector<uint8_t> payload;
    if (extract_heic_item_payload(data.data(), data.size(), iloc->body_start, iloc->body_size, idat, primary_id, payload)) {
        uint8_t hash[32];
        lpb::crypto::sha256_buffer(payload.data(), payload.size(), hash);
        sha256_to_hex_upper(hash, out->image_codestream_sha256);
    } else {
        out->flags |= LPB_POBS_CODESTREAM_ERROR;
    }
}

void observe_heic_icc(std::span<const uint8_t> data, const std::vector<isobmff_box>& meta_children, uint32_t primary_id, lpb_preservation_observation* out) {
    const isobmff_box* iprp = nullptr;
    for (const auto& b : meta_children) {
        if (b.type == "iprp") {
            if (iprp) {
                out->flags |= LPB_POBS_ICC_PARSE_ERROR; // Duplicate iprp rejected
                return;
            }
            iprp = &b;
        }
    }
    if (!iprp) {
        for (const auto& b : meta_children) {
            if (b.type == "ipma") {
                out->flags |= LPB_POBS_ICC_PARSE_ERROR;
                return;
            }
        }
        return;
    }
    if (iprp->body_size < 8) {
        out->flags |= LPB_POBS_ICC_PARSE_ERROR;
        return;
    }

    std::vector<isobmff_box> iprp_children;
    if (!parse_boxes_strict(data.data(), iprp->body_start, iprp->start + iprp->size, iprp_children)) {
        out->flags |= LPB_POBS_ICC_PARSE_ERROR;
        return;
    }
    const isobmff_box* ipco = nullptr;
    std::vector<const isobmff_box*> ipma_boxes;
    for (const auto& b : iprp_children) {
        if (b.type == "ipco") {
            if (ipco) {
                out->flags |= LPB_POBS_ICC_PARSE_ERROR; // Duplicate ipco rejected
                return;
            }
            ipco = &b;
        } else if (b.type == "ipma") {
            ipma_boxes.push_back(&b);
        }
    }
    for (const auto& b : meta_children) {
        if (b.type == "ipma") {
            ipma_boxes.push_back(&b);
        }
    }

    if (!ipco) {
        if (!ipma_boxes.empty()) out->flags |= LPB_POBS_ICC_PARSE_ERROR;
        return;
    }
    if (ipco->body_size == 0) {
        if (!ipma_boxes.empty()) out->flags |= LPB_POBS_ICC_PARSE_ERROR;
        return;
    }

    std::vector<isobmff_box> prop_boxes;
    if (!parse_boxes_strict(data.data(), ipco->body_start, ipco->start + ipco->size, prop_boxes)) {
        out->flags |= LPB_POBS_ICC_PARSE_ERROR;
        return;
    }
    std::vector<std::pair<size_t, const isobmff_box*>> colr_props;
    for (size_t i = 0; i < prop_boxes.size(); ++i) {
        if (prop_boxes[i].type == "colr") {
            colr_props.push_back({ i + 1, &prop_boxes[i] });
        }
    }

    std::vector<ipma_association> associations;
    if (!ipma_boxes.empty() && !parse_ipma_boxes(data, ipma_boxes, prop_boxes.size(), associations)) {
        out->flags |= LPB_POBS_ICC_PARSE_ERROR;
        return;
    }

    if (colr_props.empty()) return;

    // Colr properties exist, so we MUST verify ownership for primary_id via ipma
    if (primary_id == 0 || ipma_boxes.empty()) {
        out->flags |= LPB_POBS_ICC_PARSE_ERROR;
        return;
    }

    std::vector<const isobmff_box*> matching_colrs;
    for (const auto& cp : colr_props) {
        size_t matches = 0;
        for (const auto& association : associations) {
            if (association.item_id == primary_id && association.property_index == cp.first) ++matches;
        }
        if (matches > 1) {
            // Duplicate association to the same colr property
            out->flags |= LPB_POBS_ICC_PARSE_ERROR;
            return;
        }
        if (matches == 1) {
            matching_colrs.push_back(cp.second);
        }
    }

    // ISO/IEC 23008-12 §6.5.5.1 allows a primary item to carry 0-1 ICC colr (prof/rICC)
    // AND 0-1 nclx colr simultaneously (e.g. Display P3 ICC + nclx on iPhone/Android HEICs),
    // and allows 0 primary colr boxes when only auxiliary items have colr boxes.
    const isobmff_box* icc_colr = nullptr;
    const isobmff_box* nclx_colr = nullptr;
    for (const isobmff_box* candidate : matching_colrs) {
        if (candidate->body_size < 4 ||
            candidate->body_start > data.size() ||
            candidate->body_size > data.size() - candidate->body_start) {
            out->flags |= LPB_POBS_ICC_PARSE_ERROR;
            return;
        }
        const uint8_t* ct = data.data() + candidate->body_start;
        if (std::memcmp(ct, "prof", 4) == 0 || std::memcmp(ct, "rICC", 4) == 0) {
            if (icc_colr != nullptr) {
                out->flags |= LPB_POBS_ICC_PARSE_ERROR;
                return;
            }
            icc_colr = candidate;
        } else if (std::memcmp(ct, "nclx", 4) == 0) {
            if (nclx_colr != nullptr) {
                out->flags |= LPB_POBS_ICC_PARSE_ERROR;
                return;
            }
            nclx_colr = candidate;
        } else {
            out->flags |= LPB_POBS_ICC_PARSE_ERROR;
            return;
        }
    }

    if (icc_colr == nullptr) {
        return;
    }

    const size_t profile_offset = icc_colr->body_start + 4;
    const size_t profile_size = icc_colr->body_size - 4;
    if (profile_size == 0) {
        out->flags |= LPB_POBS_ICC_PARSE_ERROR;
        return;
    }

    // JPEG observes the concatenated ICC_PROFILE payload, not APP2 framing.
    // Hash the HEIF prof/rICC payload only as well, so a byte-preserved profile
    // has the same project-owned fingerprint across JPEG <-> HEIC containers.
    uint8_t hash[32];
    lpb::crypto::sha256_buffer(data.data() + profile_offset, profile_size, hash);
    sha256_to_hex_upper(hash, out->icc_sha256);
    out->flags |= LPB_POBS_HAS_ICC;
}

std::string extract_heic_item_aux_type(
    std::span<const uint8_t> data,
    const std::vector<isobmff_box>& meta_children,
    uint32_t aux_item_id,
    bool* out_auxc_ipma_proof,
    bool* out_ipma_valid)
{
    if (out_auxc_ipma_proof) *out_auxc_ipma_proof = false;
    if (out_ipma_valid) *out_ipma_valid = true;
    // GainMap classification is authoritative only through iprp -> ipco(auxC)
    // plus a complete ipma association.  iinf names/content types are not a
    // semantic proof and must never be used as a fallback.
    const isobmff_box* iprp = nullptr;
    for (const auto& b : meta_children) {
        if (b.type == "iprp") {
            if (iprp) {
                if (out_ipma_valid) *out_ipma_valid = false;
                return "";
            }
            iprp = &b;
        }
    }
    if (!iprp) return "";
    if (iprp->body_size == 0) return "";

    isobmff_box ipco{};
    bool has_ipco = false;
    std::vector<isobmff_box> ipma_boxes;
    std::vector<isobmff_box> iprp_children;
    if (!parse_boxes_strict(data.data(), iprp->body_start, iprp->start + iprp->size, iprp_children)) {
        if (out_ipma_valid) *out_ipma_valid = false;
        return "";
    }
    for (const auto& b : iprp_children) {
        if (b.type == "ipco") {
            if (has_ipco) {
                if (out_ipma_valid) *out_ipma_valid = false;
                return "";
            }
            ipco = b;
            has_ipco = true;
        } else if (b.type == "ipma") {
            ipma_boxes.push_back(b);
        }
    }
    for (const auto& b : meta_children) {
        if (b.type == "ipma") {
            ipma_boxes.push_back(b);
        }
    }

    if (!has_ipco) return "";
    std::vector<isobmff_box> prop_boxes;
    if (!parse_boxes_strict(data.data(), ipco.body_start, ipco.start + ipco.size, prop_boxes)) {
        if (out_ipma_valid) *out_ipma_valid = false;
        return "";
    }
    std::vector<std::pair<size_t, std::string>> auxc_props;
    for (size_t i = 0; i < prop_boxes.size(); ++i) {
        const auto& prop = prop_boxes[i];
        if (prop.type != "auxC") continue;
        if (prop.body_size < 5) {
            if (out_ipma_valid) *out_ipma_valid = false;
            return "";
        }
        const size_t body = prop.body_start;
        const size_t end = prop.start + prop.size;
        if (data[body] != 0 || data[body + 1] != 0 || data[body + 2] != 0 || data[body + 3] != 0) {
            if (out_ipma_valid) *out_ipma_valid = false;
            return "";
        }
        size_t p = body + 4;
        const size_t text_start = p;
        while (p < end && data[p] != 0) ++p;
        if (p == end || p == text_start) {
            if (out_ipma_valid) *out_ipma_valid = false;
            return "";
        }
        // Per ISO/IEC 23008-12 §6.5.8, auxC permits optional aux_subtype[] bytes after the NUL terminator
        // (used by iPhone Portrait depth/matte and Android/Samsung HEIC auxiliaries).
        auxc_props.push_back({ i + 1, std::string(reinterpret_cast<const char*>(data.data() + text_start), p - text_start) });
    }

    if (auxc_props.empty()) return "";
    if (ipma_boxes.empty()) return auxc_props.size() == 1 ? auxc_props.front().second : "";

    std::vector<const isobmff_box*> ipma_ptrs;
    ipma_ptrs.reserve(ipma_boxes.size());
    for (const auto& box : ipma_boxes) ipma_ptrs.push_back(&box);

    std::vector<ipma_association> associations;
    if (!parse_ipma_boxes(data, ipma_ptrs, prop_boxes.size(), associations)) {
        if (out_ipma_valid) *out_ipma_valid = false;
        return "";
    }
    std::string resolved_type;
    size_t matched = 0;
    for (const auto& association : associations) {
        if (association.item_id != aux_item_id) continue;
        for (const auto& ap : auxc_props) {
            if (ap.first == association.property_index) {
                resolved_type = ap.second;
                ++matched;
            }
        }
    }
    if (matched > 1) {
        if (out_ipma_valid) *out_ipma_valid = false;
        return "";
    }
    if (matched != 1) {
        // This is diagnostic type text only.  It is deliberately not marked as
        // an ipma proof, so it can never classify a GainMap on its own.
        return auxc_props.size() == 1 ? auxc_props.front().second : "";
    }
    if (out_auxc_ipma_proof) *out_auxc_ipma_proof = true;
    return resolved_type;
}

void observe_heic_aux(std::span<const uint8_t> data, const std::vector<isobmff_box>& meta_children, uint32_t primary_id, lpb_preservation_observation* out) {
    if (primary_id == 0) return;

    const isobmff_box* iref = nullptr;
    for (const auto& b : meta_children) {
        if (b.type == "iref") {
            if (iref) {
                out->flags |= (LPB_POBS_HAS_HEIC_AUX | LPB_POBS_HEIC_AUX_AMBIGUOUS);
                return;
            }
            iref = &b;
        }
    }
    if (!iref) return;
    if (iref->body_size < 4) {
        out->flags |= (LPB_POBS_HAS_HEIC_AUX | LPB_POBS_HEIC_AUX_AMBIGUOUS);
        return;
    }

    uint8_t iref_ver = data[iref->body_start];
    if (iref_ver > 1 || data[iref->body_start + 1] != 0 ||
        data[iref->body_start + 2] != 0 || data[iref->body_start + 3] != 0) {
        out->flags |= (LPB_POBS_HAS_HEIC_AUX | LPB_POBS_HEIC_AUX_AMBIGUOUS);
        return;
    }

    std::vector<isobmff_box> iref_children;
    if (!parse_boxes_strict(data.data(), iref->body_start + 4, iref->start + iref->size, iref_children)) {
        out->flags |= (LPB_POBS_HAS_HEIC_AUX | LPB_POBS_HEIC_AUX_AMBIGUOUS);
        return;
    }
    bool has_iinf = false;
    std::set<uint32_t> known_item_ids;
    if (!parse_iinf_item_ids(data, meta_children, has_iinf, known_item_ids)) {
        out->flags |= (LPB_POBS_HAS_HEIC_AUX | LPB_POBS_HEIC_AUX_AMBIGUOUS);
        return;
    }
    struct aux_rel {
        uint32_t from_id;
        uint32_t to_id;
        uint32_t aux_id;
    };
    std::vector<aux_rel> candidate_relations;
    std::vector<std::pair<uint32_t, uint32_t>> seen_pairs;
    bool duplicate_found = false;
    bool invalid_rel = false;

    for (const auto& ref_box : iref_children) {
        if (ref_box.type == "auxl") {
            size_t p = ref_box.body_start;
            size_t end = ref_box.start + ref_box.size;
            const size_t id_size = iref_ver == 0 ? 2u : 4u;
            if (p + id_size + 2u > end) {
                out->flags |= (LPB_POBS_HAS_HEIC_AUX | LPB_POBS_HEIC_AUX_AMBIGUOUS);
                return;
            }
            const uint32_t from_id = iref_ver == 0
                ? read_be16u(data.data() + p)
                : read_be32u(data.data() + p);
            p += id_size;
            const uint16_t ref_count = read_be16u(data.data() + p);
            p += 2;
            if (ref_count == 0 || p + static_cast<size_t>(ref_count) * id_size > end) {
                out->flags |= (LPB_POBS_HAS_HEIC_AUX | LPB_POBS_HEIC_AUX_AMBIGUOUS);
                return;
            }
            if (from_id == 0 || (has_iinf && !known_item_ids.contains(from_id))) {
                invalid_rel = true;
            }
            std::set<uint32_t> seen_targets_in_box;
            for (uint16_t r = 0; r < ref_count; ++r) {
                const uint32_t to_id = iref_ver == 0
                    ? read_be16u(data.data() + p)
                    : read_be32u(data.data() + p);
                p += id_size;
                if (to_id == 0 || from_id == to_id || (has_iinf && !known_item_ids.contains(to_id))) {
                    invalid_rel = true;
                }
                if (!seen_targets_in_box.insert(to_id).second) {
                    duplicate_found = true;
                }
                if (from_id == primary_id) {
                    invalid_rel = true;
                } else if (to_id == primary_id) {
                    auto pair = std::make_pair(from_id, to_id);
                    if (std::find(seen_pairs.begin(), seen_pairs.end(), pair) != seen_pairs.end()) {
                        duplicate_found = true;
                    }
                    seen_pairs.push_back(pair);
                    candidate_relations.push_back({ from_id, to_id, from_id });
                }
            }
            if (p != end) invalid_rel = true;
        }
    }

    if (duplicate_found || invalid_rel) {
        out->flags |= (LPB_POBS_HAS_HEIC_AUX | LPB_POBS_HEIC_AUX_AMBIGUOUS);
        return;
    }

    lpb::containers::heif_tmap_gainmap_info tmap_info{};
    std::string tmap_error;
    if (!lpb::containers::observe_heif_tmap_gainmap(data, tmap_info, tmap_error)) {
        // Malformed or duplicate tmap graph must fail closed as ambiguous GainMap auxiliary.
        out->flags |= (LPB_POBS_HAS_HEIC_AUX | LPB_POBS_HEIC_AUX_AMBIGUOUS);
        return;
    }
    if (tmap_info.present && (tmap_info.base_item_id != primary_id || tmap_info.gainmap_item_id == 0)) {
        out->flags |= (LPB_POBS_HAS_HEIC_AUX | LPB_POBS_HEIC_AUX_AMBIGUOUS);
        return;
    }

    const auto bind_pure_tmap = [&]() {
        const isobmff_box* iloc = nullptr;
        const isobmff_box* idat = nullptr;
        for (const auto& b : meta_children) {
            if (b.type == "iloc") {
                if (iloc) {
                    out->flags |= (LPB_POBS_HAS_HEIC_AUX | LPB_POBS_HEIC_AUX_AMBIGUOUS);
                    return;
                }
                iloc = &b;
            } else if (b.type == "idat") {
                if (idat) {
                    out->flags |= (LPB_POBS_HAS_HEIC_AUX | LPB_POBS_HEIC_AUX_AMBIGUOUS);
                    return;
                }
                idat = &b;
            }
        }
        std::vector<uint8_t> aux_payload;
        if (!iloc || !extract_heic_item_payload(data.data(), data.size(), iloc->body_start, iloc->body_size,
                idat, tmap_info.gainmap_item_id, aux_payload)) {
            out->flags |= (LPB_POBS_HAS_HEIC_AUX | LPB_POBS_HEIC_AUX_AMBIGUOUS);
            return;
        }
        out->heic_primary_item_id = primary_id;
        out->heic_aux_item_id = tmap_info.gainmap_item_id;
        out->heic_aux_from_item_id = tmap_info.tmap_item_id;
        out->heic_aux_to_item_id = primary_id;
        uint8_t hash[32]{};
        lpb::crypto::sha256_buffer(aux_payload.data(), aux_payload.size(), hash);
        sha256_to_hex_upper(hash, out->heic_aux_item_sha256);
        constexpr std::string_view kIsoType = "urn:com:photo:aux:hdrgainmap";
        std::memcpy(out->heic_aux_type, kIsoType.data(), kIsoType.size());
        out->heic_aux_type[kIsoType.size()] = '\0';
        out->flags |= (LPB_POBS_HAS_HEIC_AUX | LPB_POBS_HAS_HEIC_GAINMAP_SEMANTIC);
    };

    if (candidate_relations.empty()) {
        // Pure ISO/IEC 21496-1 'tmap' HEICs (e.g. Huawei Mate 80) bind the GainMap
        // through iref/dimg(tmap -> [primary, gainmap]) with zero auxl/auxC boxes.
        if (tmap_info.present) {
            bind_pure_tmap();
        }
        return;
    }

    std::vector<uint32_t> seen_aux_ids;
    for (const auto& rel : candidate_relations) {
        if (std::find(seen_aux_ids.begin(), seen_aux_ids.end(), rel.aux_id) != seen_aux_ids.end()) {
            out->flags |= (LPB_POBS_HAS_HEIC_AUX | LPB_POBS_HEIC_AUX_AMBIGUOUS);
            return;
        }
        seen_aux_ids.push_back(rel.aux_id);
    }

    struct resolved_candidate {
        aux_rel rel;
        std::string aux_type;
        bool is_gainmap;
    };
    std::vector<resolved_candidate> resolved;
    std::vector<resolved_candidate> gainmap_candidates;

    for (const auto& rel : candidate_relations) {
        bool auxc_ipma_proof = false;
        bool ipma_valid = true;
        std::string aux_type = extract_heic_item_aux_type(
            data, meta_children, rel.aux_id, &auxc_ipma_proof, &ipma_valid);
        if (!ipma_valid) {
            out->flags |= (LPB_POBS_HAS_HEIC_AUX | LPB_POBS_HEIC_AUX_AMBIGUOUS);
            return;
        }
        const bool is_gainmap = auxc_ipma_proof &&
            (aux_type == "urn:com:apple:photo:2020:aux:hdrgainmap" ||
             aux_type == "urn:com:samsung:photo:2024:aux:hdrgainmap" ||
             aux_type == "urn:com:photo:aux:hdrgainmap");
        resolved_candidate rc{ rel, std::move(aux_type), is_gainmap };
        if (is_gainmap) {
            gainmap_candidates.push_back(rc);
        }
        resolved.push_back(std::move(rc));
    }

    if (gainmap_candidates.size() > 1) {
        out->flags |= (LPB_POBS_HAS_HEIC_AUX | LPB_POBS_HEIC_AUX_AMBIGUOUS);
        return;
    }

    const resolved_candidate* selected = nullptr;
    if (gainmap_candidates.size() == 1) {
        if (tmap_info.present && tmap_info.gainmap_item_id != gainmap_candidates[0].rel.aux_id) {
            // auxl GainMap and tmap GainMap disagree on item identity -> fail closed.
            out->flags |= (LPB_POBS_HAS_HEIC_AUX | LPB_POBS_HEIC_AUX_AMBIGUOUS);
            return;
        }
        selected = &gainmap_candidates[0];
    } else if (tmap_info.present) {
        bind_pure_tmap();
        return;
    } else if (resolved.size() == 1) {
        selected = &resolved[0];
    } else {
        return;
    }

    const auto& rel = selected->rel;
    out->heic_primary_item_id = primary_id;
    out->heic_aux_item_id = rel.aux_id;
    out->heic_aux_from_item_id = rel.from_id;
    out->heic_aux_to_item_id = rel.to_id;

    const isobmff_box* iloc = nullptr;
    for (const auto& b : meta_children) {
        if (b.type == "iloc") {
            iloc = &b;
            break;
        }
    }

    if (!iloc) {
        out->flags |= (LPB_POBS_HAS_HEIC_AUX | LPB_POBS_HEIC_AUX_AMBIGUOUS);
        return;
    }

    const isobmff_box* idat = nullptr;
    for (const auto& b : meta_children) {
        if (b.type == "idat") {
            if (idat) {
                out->flags |= (LPB_POBS_HAS_HEIC_AUX | LPB_POBS_HEIC_AUX_AMBIGUOUS);
                return;
            }
            idat = &b;
        }
    }

    std::vector<uint8_t> aux_payload;
    if (!extract_heic_item_payload(data.data(), data.size(), iloc->body_start, iloc->body_size, idat, rel.aux_id, aux_payload)) {
        out->flags |= (LPB_POBS_HAS_HEIC_AUX | LPB_POBS_HEIC_AUX_AMBIGUOUS);
        return;
    }

    uint8_t hash[32];
    lpb::crypto::sha256_buffer(aux_payload.data(), aux_payload.size(), hash);
    sha256_to_hex_upper(hash, out->heic_aux_item_sha256);

    if (!selected->aux_type.empty()) {
        size_t copy_len = std::min(selected->aux_type.size(), sizeof(out->heic_aux_type) - 1);
        std::memcpy(out->heic_aux_type, selected->aux_type.c_str(), copy_len);
        out->heic_aux_type[copy_len] = '\0';
    }

    out->flags |= LPB_POBS_HAS_HEIC_AUX;
    if (selected->is_gainmap) out->flags |= LPB_POBS_HAS_HEIC_GAINMAP_SEMANTIC;
}

void observe_jpeg(lpb_context* context, std::span<const uint8_t> data, lpb_source_protocol protocol_hint, lpb_preservation_observation* out) {
    observe_jpeg_codestream(data, out);
    if (lpb_context_check_cancelled(context) != LPB_RESULT_OK) return;

    observe_jpeg_exif(data, protocol_hint, out);
    if (lpb_context_check_cancelled(context) != LPB_RESULT_OK) return;

    observe_jpeg_icc(data, out);
    if (lpb_context_check_cancelled(context) != LPB_RESULT_OK) return;

    observe_jpeg_xmp(data, out);
    if (lpb_context_check_cancelled(context) != LPB_RESULT_OK) return;

    observe_jpeg_extended_xmp(data, out);
}

void observe_heic(lpb_context* context, std::span<const uint8_t> data, lpb_source_protocol protocol_hint, lpb_preservation_observation* out) {
    std::vector<isobmff_box> top_boxes;
    if (!parse_boxes_strict(data.data(), 0, data.size(), top_boxes)) {
        out->flags |= LPB_POBS_CODESTREAM_ERROR;
        return;
    }
    const isobmff_box* meta = nullptr;
    for (const auto& b : top_boxes) {
        if (b.type == "meta") {
            if (meta) {
                out->flags |= LPB_POBS_CODESTREAM_ERROR;
                return;
            }
            meta = &b;
        }
    }

    if (!meta || meta->body_size < 4) {
        out->flags |= LPB_POBS_CODESTREAM_ERROR;
        return;
    }
    if (data[meta->body_start] != 0 || data[meta->body_start + 1] != 0 ||
        data[meta->body_start + 2] != 0 || data[meta->body_start + 3] != 0) {
        out->flags |= LPB_POBS_CODESTREAM_ERROR;
        return;
    }

    std::vector<isobmff_box> meta_children;
    if (!parse_boxes_strict(data.data(), meta->body_start + 4, meta->start + meta->size, meta_children)) {
        out->flags |= LPB_POBS_CODESTREAM_ERROR;
        // The region is not authoritative and no facts are consumed.  Keep a
        // conservative ambiguity marker when a structurally recognizable iref
        // prefix was present, so callers do not mistake the failure for a
        // clean "no auxiliary" result.
        const auto partial_children = parse_boxes(data.data(), meta->body_start + 4, meta->start + meta->size);
        for (const auto& child : partial_children) {
            if (child.type == "iref") {
                out->flags |= (LPB_POBS_HAS_HEIC_AUX | LPB_POBS_HEIC_AUX_AMBIGUOUS);
                break;
            }
        }
        return;
    }
    uint32_t primary_id = extract_heic_primary_item_id(data.data(), meta_children, out);
    out->heic_primary_item_id = primary_id;

    observe_heic_codestream(data, meta_children, primary_id, out);
    if (lpb_context_check_cancelled(context) != LPB_RESULT_OK) return;

    // Exif item
    uint64_t exif_offset = 0;
    uint64_t exif_len = 0;
    const lpb_result exif_result = lpb_heif_locate_exif_item(context, data.data(), data.size(), &exif_offset, &exif_len);
    if (exif_result == LPB_RESULT_OK) {
        if (exif_offset < data.size() && exif_len > 4 && exif_offset + exif_len <= data.size()) {
            size_t item_start = static_cast<size_t>(exif_offset);
            size_t item_len = static_cast<size_t>(exif_len);
            uint32_t tiff_hdr_off = read_be32u(data.data() + item_start);

            size_t candidate_starts[] = {
                item_start + 4 + tiff_hdr_off,
                item_start + 10,
                item_start + 4,
                item_start
            };

            for (size_t tiff_start : candidate_starts) {
                if (tiff_start + 4 <= item_start + item_len) {
                    bool is_tiff = (data[tiff_start] == 0x49 && data[tiff_start + 1] == 0x49 && data[tiff_start + 2] == 0x2A && data[tiff_start + 3] == 0x00) ||
                                  (data[tiff_start] == 0x4D && data[tiff_start + 1] == 0x4D && data[tiff_start + 2] == 0x00 && data[tiff_start + 3] == 0x2A);
                    if (is_tiff) {
                        observe_tiff_common(data.data() + tiff_start, (item_start + item_len) - tiff_start, protocol_hint, out);
                        break;
                    }
                }
            }
        }
    } else if (!last_error_is_confirmed_absent(context)) {
        out->flags |= LPB_POBS_EXIF_PARSE_ERROR;
    }
    if (lpb_context_check_cancelled(context) != LPB_RESULT_OK) return;

    observe_heic_icc(data, meta_children, primary_id, out);
    if (lpb_context_check_cancelled(context) != LPB_RESULT_OK) return;

    // XMP item
    uint64_t xmp_offset = 0;
    uint64_t xmp_len = 0;
    const lpb_result xmp_result = lpb_heif_locate_xmp_item(context, data.data(), data.size(), &xmp_offset, &xmp_len);
    if (xmp_result == LPB_RESULT_OK) {
        if (xmp_offset < data.size() && xmp_len > 0 && xmp_offset + xmp_len <= data.size()) {
            std::string_view xml_text(reinterpret_cast<const char*>(data.data() + xmp_offset), static_cast<size_t>(xmp_len));
            observe_xmp_common(xml_text, out);
        }
    } else if (!last_error_is_confirmed_absent(context)) {
        out->flags |= LPB_POBS_XMP_MALFORMED;
    }
    if (lpb_context_check_cancelled(context) != LPB_RESULT_OK) return;

    observe_heic_aux(data, meta_children, primary_id, out);
}
} // namespace lpb::media::preservation_detail
