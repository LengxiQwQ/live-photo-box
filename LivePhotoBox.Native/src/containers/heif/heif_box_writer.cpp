#include "containers/heif/heif_graph_internal.h"

using namespace lpb;
using lpb::containers::heif_graph_error;

using namespace lpb::containers::heif_detail;

namespace lpb::containers::heif_detail {
uint32_t read_u32_at(const uint8_t* data, size_t position) noexcept {
    return read_be32u(data + position);
}

void append_u16(std::vector<uint8_t>& output, uint16_t value) {
    output.push_back(static_cast<uint8_t>(value >> 8));
    output.push_back(static_cast<uint8_t>(value));
}

void append_u32(std::vector<uint8_t>& output, uint32_t value) {
    output.push_back(static_cast<uint8_t>(value >> 24));
    output.push_back(static_cast<uint8_t>(value >> 16));
    output.push_back(static_cast<uint8_t>(value >> 8));
    output.push_back(static_cast<uint8_t>(value));
}

void write_be_value(std::vector<uint8_t>& output, size_t position, size_t size, uint64_t value) {
    for (size_t index = 0; index < size; ++index) {
        output[position + size - index - 1] = static_cast<uint8_t>(value >> (index * 8));
    }
}

uint64_t read_be_value(const std::vector<uint8_t>& input, size_t position, size_t size) noexcept {
    uint64_t value = 0;
    for (size_t index = 0; index < size; ++index) value = (value << 8) | input[position + index];
    return value;
}

bool make_box(const char type[4], const std::vector<uint8_t>& payload,
    std::vector<uint8_t>& output) {
    if (payload.size() > std::numeric_limits<uint32_t>::max() - 8u) return false;
    output.clear();
    output.reserve(payload.size() + 8);
    append_u32(output, static_cast<uint32_t>(payload.size() + 8));
    output.insert(output.end(), type, type + 4);
    output.insert(output.end(), payload.begin(), payload.end());
    return true;
}

bool append_child(const std::vector<uint8_t>& input, const locator_box& parent,
    const std::vector<uint8_t>& child, std::vector<uint8_t>& output) {
    if (parent.header_size != 8 || parent.size > std::numeric_limits<uint32_t>::max() ||
        child.size() > std::numeric_limits<uint32_t>::max() - parent.size) return false;
    output.assign(input.begin() + static_cast<std::ptrdiff_t>(parent.start),
        input.begin() + static_cast<std::ptrdiff_t>(parent.start + parent.size));
    const uint32_t new_size = static_cast<uint32_t>(output.size() + child.size());
    output[0] = static_cast<uint8_t>(new_size >> 24);
    output[1] = static_cast<uint8_t>(new_size >> 16);
    output[2] = static_cast<uint8_t>(new_size >> 8);
    output[3] = static_cast<uint8_t>(new_size);
    output.insert(output.end(), child.begin(), child.end());
    return true;
}

bool rebuild_parent(const std::vector<uint8_t>& input, const locator_box& parent,
    size_t children_start, const std::map<std::string_view, const std::vector<uint8_t>*>& replacements,
    std::vector<uint8_t>& output, std::string& error) {
    if (parent.header_size != 8 || children_start < parent.body_start ||
        children_start > parent.start + parent.size) {
        error = "Generated HEIF contains an unsupported parent box layout.";
        return false;
    }
    std::vector<locator_box> children;
    if (!parse_children_strict(input.data(), children_start, parent.start + parent.size, children)) {
        error = "Generated HEIF has malformed nested boxes before GainMap graph assembly.";
        return false;
    }
    std::map<std::string_view, size_t> replacement_counts;
    std::vector<uint8_t> payload;
    payload.insert(payload.end(), input.begin() + static_cast<std::ptrdiff_t>(parent.start + parent.header_size),
        input.begin() + static_cast<std::ptrdiff_t>(children_start));
    for (const auto& child : children) {
        const auto replacement = replacements.find(std::string_view(child.type, 4));
        if (replacement == replacements.end()) {
            payload.insert(payload.end(), input.begin() + static_cast<std::ptrdiff_t>(child.start),
                input.begin() + static_cast<std::ptrdiff_t>(child.start + child.size));
        } else {
            ++replacement_counts[replacement->first];
            const auto& bytes = *replacement->second;
            payload.insert(payload.end(), bytes.begin(), bytes.end());
        }
    }
    for (const auto& [type, replacement] : replacements) {
        (void)replacement;
        if (replacement_counts[type] != 1) {
            error = "Generated HEIF lacks one unique box required for GainMap graph assembly.";
            return false;
        }
    }
    if (!make_box(parent.type, payload, output)) {
        error = "GainMap graph assembly exceeded a HEIF box size limit.";
        return false;
    }
    return true;
}

bool parse_ipma(const std::vector<uint8_t>& input, const locator_box& ipma,
    std::vector<ipma_entry>& entries, std::string& error) {
    entries.clear();
    if (ipma.header_size != 8 || ipma.body_size < 8) {
        error = "Generated HEIF ipma box is truncated or unsupported.";
        return false;
    }
    const size_t end = ipma.start + ipma.size;
    const uint8_t version = input[ipma.body_start];
    const uint32_t flags = (static_cast<uint32_t>(input[ipma.body_start + 1]) << 16) |
        (static_cast<uint32_t>(input[ipma.body_start + 2]) << 8) | input[ipma.body_start + 3];
    if (version > 1 || (flags & ~1u) != 0) {
        error = "Generated HEIF ipma version or flags are unsupported.";
        return false;
    }
    const bool wide = (flags & 1u) != 0;
    size_t position = ipma.body_start + 4;
    if (position + 4 > end) return false;
    const uint32_t count = read_u32_at(input.data(), position);
    position += 4;
    if (count > 65535) {
        error = "Generated HEIF ipma item count exceeds the supported writer bound.";
        return false;
    }
    std::set<uint32_t> item_ids;
    entries.reserve(count);
    for (uint32_t index = 0; index < count; ++index) {
        const size_t id_width = version == 0 ? 2 : 4;
        if (position + id_width + 1 > end) {
            error = "Generated HEIF ipma entry is truncated.";
            return false;
        }
        ipma_entry entry{};
        entry.item_id = id_width == 2 ? read_be16u(input.data() + position) : read_u32_at(input.data(), position);
        position += id_width;
        if (entry.item_id == 0 || !item_ids.insert(entry.item_id).second) {
            error = "Generated HEIF ipma contains duplicate or zero item identities.";
            return false;
        }
        const uint8_t association_count = input[position++];
        entry.associations.reserve(association_count);
        for (uint8_t association = 0; association < association_count; ++association) {
            uint16_t value = 0;
            if (wide) {
                if (position + 2 > end) {
                    error = "Generated HEIF wide ipma association is truncated.";
                    return false;
                }
                value = read_be16u(input.data() + position);
                position += 2;
            } else {
                if (position + 1 > end) {
                    error = "Generated HEIF ipma association is truncated.";
                    return false;
                }
                const uint8_t small = input[position++];
                value = static_cast<uint16_t>(((small & 0x80u) ? 0x8000u : 0u) | (small & 0x7Fu));
            }
            const uint16_t property_index = static_cast<uint16_t>(value & 0x7FFFu);
            if (property_index == 0) {
                error = "Generated HEIF ipma contains a zero property association.";
                return false;
            }
            entry.associations.push_back(value);
        }
        entries.push_back(std::move(entry));
    }
    if (position != end) {
        error = "Generated HEIF ipma has trailing bytes.";
        return false;
    }
    return true;
}

bool build_ipma(const std::vector<ipma_entry>& entries, std::vector<uint8_t>& output) {
    std::vector<uint8_t> payload{ 1, 0, 0, 1 };
    append_u32(payload, static_cast<uint32_t>(entries.size()));
    for (const auto& entry : entries) {
        if (entry.item_id == 0 || entry.associations.size() > 255) return false;
        append_u32(payload, entry.item_id);
        payload.push_back(static_cast<uint8_t>(entry.associations.size()));
        for (const uint16_t association : entry.associations) append_u16(payload, association);
    }
    return make_box("ipma", payload, output);
}

bool rebuild_iinf_with_hidden_item(const std::vector<uint8_t>& raw, const locator_box& iinf,
    uint32_t primary_item_id, uint32_t hidden_item_id,
    const std::vector<uint8_t>* appended_infe_box,
    uint32_t new_item_count, bool wide_iinf,
    std::vector<uint8_t>& out_iinf, std::string& error) {
    if (iinf.header_size != 8 || iinf.body_size < 6) {
        error = "Generated HEIF iinf box is truncated or unsupported.";
        return false;
    }
    const uint8_t old_ver = raw[iinf.body_start];
    if (old_ver > 1 || raw[iinf.body_start + 1] || raw[iinf.body_start + 2] || raw[iinf.body_start + 3]) {
        error = "Generated HEIF iinf version or flags are unsupported.";
        return false;
    }
    const size_t old_count_w = old_ver == 0 ? 2u : 4u;
    if (iinf.body_size < 4u + old_count_w) {
        error = "Generated HEIF iinf entry count is truncated.";
        return false;
    }
    std::vector<locator_box> infe_boxes;
    if (!parse_children_strict(raw.data(), iinf.body_start + 4u + old_count_w, iinf.start + iinf.size, infe_boxes)) {
        error = "Generated HEIF iinf child boxes are malformed.";
        return false;
    }
    std::vector<uint8_t> new_body;
    const bool use_wide = wide_iinf || old_ver == 1 || new_item_count > 0xFFFFu;
    if (use_wide) {
        new_body = { 1, 0, 0, 0 };
        append_u32(new_body, new_item_count);
    } else {
        new_body = { 0, 0, 0, 0 };
        append_u16(new_body, static_cast<uint16_t>(new_item_count));
    }
    bool marked_hidden = false;
    for (const auto& infe : infe_boxes) {
        if (!is_type(infe, "infe") || infe.body_size < 8) {
            error = "Generated HEIF iinf contains a non-infe or truncated child.";
            return false;
        }
        const uint8_t infe_ver = raw[infe.body_start];
        if (infe_ver != 2 && infe_ver != 3) {
            error = "Generated HEIF infe version is unsupported.";
            return false;
        }
        const size_t id_w = infe_ver == 2 ? 2u : 4u;
        if (infe.body_size < 4u + id_w + 6u) {
            error = "Generated HEIF infe body is truncated.";
            return false;
        }
        const uint32_t item_id = id_w == 2u
            ? read_be16u(raw.data() + infe.body_start + 4u)
            : read_u32_at(raw.data(), infe.body_start + 4u);
        std::vector<uint8_t> entry(
            raw.begin() + static_cast<ptrdiff_t>(infe.start),
            raw.begin() + static_cast<ptrdiff_t>(infe.start + infe.size));
        if (item_id == hidden_item_id) {
            if (marked_hidden) {
                error = "Generated HEIF iinf contains duplicate GainMap item entries.";
                return false;
            }
            // ISO/IEC 23008-12 §6.5.8 & ISO/IEC 21496-1: auxiliary GainMap item must be hidden (flags bit 0 = 1).
            entry[infe.header_size + 3u] |= 0x01u;
            marked_hidden = true;
        } else if (item_id == primary_item_id) {
            // Primary item must remain visible (flags bit 0 = 0).
            entry[infe.header_size + 3u] &= static_cast<uint8_t>(~0x01u);
        }
        new_body.insert(new_body.end(), entry.begin(), entry.end());
    }
    if (!marked_hidden) {
        error = "Generated HEIF iinf is missing the GainMap item entry to mark hidden.";
        return false;
    }
    if (appended_infe_box && !appended_infe_box->empty()) {
        new_body.insert(new_body.end(), appended_infe_box->begin(), appended_infe_box->end());
    }
    if (!make_box("iinf", new_body, out_iinf)) {
        error = "Rebuilt iinf box overflow.";
        return false;
    }
    return true;
}

bool shift_iloc_file_extents(const std::vector<uint8_t>& input, const locator_box& iloc,
    size_t insertion_point, uint64_t delta, std::vector<uint8_t>& output, std::string& error) {
    if (iloc.header_size != 8 || iloc.body_size < 8) {
        error = "Generated HEIF iloc box is truncated or unsupported.";
        return false;
    }
    output.assign(input.begin() + static_cast<std::ptrdiff_t>(iloc.start),
        input.begin() + static_cast<std::ptrdiff_t>(iloc.start + iloc.size));
    const size_t end = output.size();
    const size_t body = 8;
    const uint8_t version = output[body];
    if (version > 2 || output[body + 1] || output[body + 2] || output[body + 3]) {
        error = "Generated HEIF iloc version or flags are unsupported.";
        return false;
    }
    size_t position = body + 4;
    if (position + 2 > end) return false;
    const uint8_t byte1 = output[position++];
    const uint8_t byte2 = output[position++];
    const size_t offset_size = static_cast<size_t>(byte1 >> 4);
    const size_t length_size = static_cast<size_t>(byte1 & 0x0F);
    const size_t base_size = static_cast<size_t>(byte2 >> 4);
    const size_t index_size = version == 0 ? 0 : static_cast<size_t>(byte2 & 0x0F);
    if (offset_size > 8 || length_size > 8 || base_size > 8 || index_size > 8 ||
        (version == 0 && (byte2 & 0x0Fu) != 0)) {
        error = "Generated HEIF iloc field widths are unsupported.";
        return false;
    }
    uint32_t item_count = 0;
    if (version < 2) {
        if (position + 2 > end) return false;
        item_count = read_be16u(output.data() + position);
        position += 2;
    } else {
        if (position + 4 > end) return false;
        item_count = read_u32_at(output.data(), position);
        position += 4;
    }
    if (item_count > 1'000'000) {
        error = "Generated HEIF iloc item count exceeds the supported writer bound.";
        return false;
    }
    const auto max_for_width = [](size_t width) noexcept -> uint64_t {
        return width == 8 ? std::numeric_limits<uint64_t>::max() :
            (width == 0 ? 0 : ((uint64_t{1} << (width * 8)) - 1));
    };
    for (uint32_t item_index = 0; item_index < item_count; ++item_index) {
        const size_t id_width = version < 2 ? 2 : 4;
        if (position + id_width > end) return false;
        position += id_width;
        uint16_t construction_method = 0;
        if (version == 1 || version == 2) {
            if (position + 2 > end) return false;
            construction_method = static_cast<uint16_t>(read_be16u(output.data() + position) & 0x000Fu);
            if (construction_method > 1 || (read_be16u(output.data() + position) & 0xFFF0u) != 0) {
                error = "Generated HEIF iloc construction method is unsupported.";
                return false;
            }
            position += 2;
        }
        if (position + 2 + base_size + 2 > end) return false;
        const uint16_t data_reference = read_be16u(output.data() + position);
        position += 2;
        if (data_reference != 0) {
            error = "Generated HEIF iloc uses an external data reference.";
            return false;
        }
        const size_t base_position = position;
        const uint64_t base_offset = base_size == 0 ? 0 : read_be_value(output, position, base_size);
        position += base_size;
        const uint16_t extent_count = read_be16u(output.data() + position);
        position += 2;
        struct extent_field { size_t offset_position{}; uint64_t offset{}; bool shift{}; };
        std::vector<extent_field> extents;
        extents.reserve(extent_count);
        for (uint16_t extent = 0; extent < extent_count; ++extent) {
            if ((version == 1 || version == 2) && index_size != 0) {
                if (position + index_size > end) return false;
                position += index_size;
            }
            if (position + offset_size + length_size > end) return false;
            const size_t offset_position = position;
            const uint64_t extent_offset = offset_size == 0 ? 0 : read_be_value(output, position, offset_size);
            position += offset_size;
            const uint64_t extent_length = length_size == 0 ? 0 : read_be_value(output, position, length_size);
            position += length_size;
            if (construction_method == 0) {
                if ((extent_offset > std::numeric_limits<uint64_t>::max() - base_offset) ||
                    (extent_length != 0 && base_offset + extent_offset >
                        std::numeric_limits<uint64_t>::max() - extent_length)) {
                    error = "Generated HEIF iloc extent arithmetic overflowed.";
                    return false;
                }
                const uint64_t absolute = base_offset + extent_offset;
                const uint64_t absolute_end = absolute + extent_length;
                if (absolute < insertion_point && absolute_end > insertion_point) {
                    error = "Generated HEIF iloc extent crosses the metadata insertion boundary.";
                    return false;
                }
                extents.push_back({ offset_position, extent_offset, absolute >= insertion_point });
            } else {
                extents.push_back({ offset_position, extent_offset, false });
            }
        }
        if (construction_method == 0) {
            const bool needs_shift = std::any_of(extents.begin(), extents.end(),
                [](const extent_field& extent) { return extent.shift; });
            if (needs_shift) {
                const bool all_shift = std::all_of(extents.begin(), extents.end(),
                    [](const extent_field& extent) { return extent.shift; });
                bool can_shift_offsets = offset_size != 0 && delta <= max_for_width(offset_size);
                if (can_shift_offsets) {
                    for (const auto& extent : extents) {
                        if (extent.shift && extent.offset > max_for_width(offset_size) - delta) {
                            can_shift_offsets = false;
                            break;
                        }
                    }
                }
                if (can_shift_offsets) {
                    for (const auto& extent : extents) {
                        if (extent.shift) write_be_value(output, extent.offset_position,
                            offset_size, extent.offset + delta);
                    }
                } else if (all_shift && base_size != 0 && delta <= max_for_width(base_size) &&
                    base_offset <= max_for_width(base_size) - delta) {
                    write_be_value(output, base_position, base_size, base_offset + delta);
                } else {
                    error = "Generated HEIF iloc cannot represent shifted absolute media extents.";
                    return false;
                }
            }
        }
    }
    if (position != end) {
        error = "Generated HEIF iloc has trailing bytes.";
        return false;
    }
    return true;
}
} // namespace lpb::containers::heif_detail

namespace lpb::containers {
bool attach_gainmap_auxiliary_graph(std::span<const uint8_t> input,
    uint32_t primary_item_id, uint32_t gainmap_item_id,
    std::vector<uint8_t>& output, std::string& error) noexcept {
    output.clear();
    error.clear();
    constexpr std::string_view iso_gainmap_type = "urn:com:photo:aux:hdrgainmap";
    if (input.empty() || primary_item_id == 0 || gainmap_item_id == 0 || primary_item_id == gainmap_item_id) {
        error = "GainMap graph assembly requires exact distinct primary and auxiliary item identities.";
        return false;
    }
    try {
        constexpr uint64_t kMaxHeifBytes = 512ull * 1024ull * 1024ull;
        if (input.size() > kMaxHeifBytes) {
            error = "Generated HEIF exceeds the bounded GainMap assembly limit.";
            return false;
        }
        const std::vector<uint8_t> raw(input.begin(), input.end());
        std::vector<locator_box> top;
        if (!parse_children_strict(raw.data(), 0, raw.size(), top)) {
            error = "Generated HEIF top-level structure is malformed.";
            return false;
        }
        const locator_box* meta = nullptr;
        for (const auto& box : top) {
            if (!is_type(box, "meta")) continue;
            if (meta) { error = "Generated HEIF contains duplicate meta boxes."; return false; }
            meta = &box;
        }
        if (!meta || meta->body_size < 4 || meta->header_size != 8) {
            error = "Generated HEIF has no supported meta box.";
            return false;
        }
        std::vector<locator_box> children;
        if (!parse_children_strict(raw.data(), meta->body_start + 4, meta->start + meta->size, children)) {
            error = "Generated HEIF meta children are malformed.";
            return false;
        }
        const locator_box *pitm = nullptr, *iinf = nullptr, *iloc = nullptr, *iref = nullptr, *iprp = nullptr;
        for (const auto& box : children) {
            const locator_box** slot = is_type(box, "pitm") ? &pitm : is_type(box, "iinf") ? &iinf :
                is_type(box, "iloc") ? &iloc : is_type(box, "iref") ? &iref : is_type(box, "iprp") ? &iprp : nullptr;
            if (!slot) continue;
            if (*slot) { error = "Generated HEIF has duplicate authoritative graph boxes."; return false; }
            *slot = &box;
        }
        if (!pitm || !iinf || !iloc || !iref || !iprp || pitm->body_size < 6 || iref->body_size < 4) {
            error = "Generated HEIF lacks the boxes required for GainMap graph assembly.";
            return false;
        }
        const uint8_t pitm_version = raw[pitm->body_start];
        if (pitm_version > 1 || raw[pitm->body_start + 1] || raw[pitm->body_start + 2] || raw[pitm->body_start + 3] ||
            (pitm_version == 1 && pitm->body_size < 8)) {
            error = "Generated HEIF pitm is malformed.";
            return false;
        }
        const uint32_t primary = pitm_version == 0 ? read_be16u(raw.data() + pitm->body_start + 4) :
            read_u32_at(raw.data(), pitm->body_start + 4);
        if (primary != primary_item_id) {
            error = "Generated HEIF primary identity changed before GainMap graph assembly.";
            return false;
        }
        std::vector<locator_item> items;
        std::string parse_error;
        if (!parse_iinf(raw.data(), *iinf, items, &parse_error)) {
            error = "Generated HEIF item info is malformed: " + parse_error;
            return false;
        }
        const auto primary_item = std::find_if(items.begin(), items.end(), [primary_item_id](const locator_item& item) { return item.id == primary_item_id; });
        const auto gainmap_item = std::find_if(items.begin(), items.end(), [gainmap_item_id](const locator_item& item) { return item.id == gainmap_item_id; });
        if (primary_item == items.end() || gainmap_item == items.end() ||
            (primary_item->type != 0x68766331u && primary_item->type != 0x68657631u) ||
            (gainmap_item->type != 0x68766331u && gainmap_item->type != 0x68657631u)) {
            error = "Generated HEIF encoder did not return two distinct coded image items.";
            return false;
        }
        std::vector<lpb_media_range> xmp_ranges;
        if (!enumerate_xmp_ranges_describing_item(raw, gainmap_item_id, xmp_ranges, error) || xmp_ranges.size() != 1) {
            if (error.empty()) error = "Generated HEIF lacks exactly one XMP packet associated with the exact GainMap item.";
            return false;
        }

        const uint8_t iref_version = raw[iref->body_start];
        if (iref_version > 1 || raw[iref->body_start + 1] || raw[iref->body_start + 2] || raw[iref->body_start + 3]) {
            error = "Generated HEIF iref version or flags are unsupported.";
            return false;
        }
        std::vector<locator_box> references;
        if (!parse_children_strict(raw.data(), iref->body_start + 4, iref->start + iref->size, references)) {
            error = "Generated HEIF iref children are malformed.";
            return false;
        }
        for (const auto& reference : references) {
            if (is_type(reference, "auxl")) {
                error = "Generated HEIF already contains an auxiliary relationship before GainMap assembly.";
                return false;
            }
        }

        std::vector<locator_box> iprp_children;
        if (iprp->header_size != 8 || !parse_children_strict(raw.data(), iprp->body_start,
                iprp->start + iprp->size, iprp_children)) {
            error = "Generated HEIF iprp children are malformed or unsupported.";
            return false;
        }
        const locator_box *ipco = nullptr, *ipma = nullptr;
        for (const auto& box : iprp_children) {
            const locator_box** slot = is_type(box, "ipco") ? &ipco : is_type(box, "ipma") ? &ipma : nullptr;
            if (!slot) continue;
            if (*slot) { error = "Generated HEIF iprp has duplicate ipco/ipma boxes."; return false; }
            *slot = &box;
        }
        if (!ipco || !ipma || ipco->header_size != 8 || ipma->header_size != 8) {
            error = "Generated HEIF iprp lacks supported ipco/ipma boxes.";
            return false;
        }
        std::vector<locator_box> properties;
        if (!parse_children_strict(raw.data(), ipco->body_start, ipco->start + ipco->size, properties) ||
            properties.size() >= 0x7FFFu) {
            error = "Generated HEIF ipco property graph is malformed or too large.";
            return false;
        }
        const uint16_t property_index = static_cast<uint16_t>(properties.size() + 1);
        std::vector<ipma_entry> associations;
        if (!parse_ipma(raw, *ipma, associations, error)) return false;
        for (const auto& property : properties) {
            if (!is_type(property, "auxC")) continue;
            size_t target_property = 0;
            const size_t property_number = static_cast<size_t>(&property - properties.data()) + 1;
            const auto item_entry = std::find_if(associations.begin(), associations.end(), [gainmap_item_id](const ipma_entry& entry) {
                return entry.item_id == gainmap_item_id;
            });
            if (item_entry != associations.end()) {
                for (const uint16_t association : item_entry->associations) {
                    if ((association & 0x7FFFu) == property_number) ++target_property;
                }
            }
            if (target_property != 0) {
                error = "Generated HEIF GainMap item already has an auxiliary type property.";
                return false;
            }
        }
        std::vector<uint8_t> auxc_payload{ 0, 0, 0, 0 };
        auxc_payload.insert(auxc_payload.end(), iso_gainmap_type.begin(), iso_gainmap_type.end());
        auxc_payload.push_back(0);
        std::vector<uint8_t> auxc_box;
        std::vector<uint8_t> new_ipco;
        if (!make_box("auxC", auxc_payload, auxc_box) || !append_child(raw, *ipco, auxc_box, new_ipco)) {
            error = "GainMap auxC property could not be represented in the generated HEIF.";
            return false;
        }
        auto gainmap_entry = std::find_if(associations.begin(), associations.end(), [gainmap_item_id](const ipma_entry& entry) {
            return entry.item_id == gainmap_item_id;
        });
        if (gainmap_entry == associations.end()) {
            associations.push_back({ gainmap_item_id, { property_index } });
        } else {
            gainmap_entry->associations.push_back(property_index);
        }
        std::vector<uint8_t> new_ipma;
        if (!build_ipma(associations, new_ipma)) {
            error = "GainMap item property association could not be encoded.";
            return false;
        }
        const std::map<std::string_view, const std::vector<uint8_t>*> iprp_replacements{
            { "ipco", &new_ipco }, { "ipma", &new_ipma }
        };
        std::vector<uint8_t> new_iprp;
        if (!rebuild_parent(raw, *iprp,
                iprp->body_start, iprp_replacements, new_iprp, error)) return false;

        const size_t id_width = iref_version == 0 ? 2 : 4;
        if (id_width == 2 && (gainmap_item_id > 0xFFFFu || primary_item_id > 0xFFFFu)) {
            error = "Generated HEIF iref version cannot represent the item identities.";
            return false;
        }
        std::vector<uint8_t> auxl_payload;
        if (id_width == 2) append_u16(auxl_payload, static_cast<uint16_t>(gainmap_item_id));
        else append_u32(auxl_payload, gainmap_item_id);
        append_u16(auxl_payload, 1);
        if (id_width == 2) append_u16(auxl_payload, static_cast<uint16_t>(primary_item_id));
        else append_u32(auxl_payload, primary_item_id);
        std::vector<uint8_t> auxl_box;
        std::vector<uint8_t> new_iref;
        if (!make_box("auxl", auxl_payload, auxl_box) ||
            !append_child(raw, *iref, auxl_box, new_iref)) {
            error = "GainMap auxl reference could not be represented in the generated HEIF.";
            return false;
        }
        std::vector<uint8_t> new_iinf;
        if (!rebuild_iinf_with_hidden_item(raw, *iinf, primary_item_id, gainmap_item_id,
                nullptr, static_cast<uint32_t>(items.size()), raw[iinf->body_start] == 1, new_iinf, error)) {
            return false;
        }
        const size_t meta_end = meta->start + meta->size;
        const size_t delta = (new_iinf.size() - iinf->size) + (new_iprp.size() - iprp->size) + (new_iref.size() - iref->size);
        std::vector<uint8_t> new_iloc;
        if (!shift_iloc_file_extents(raw,
                *iloc, meta_end, delta, new_iloc, error)) return false;
        const std::map<std::string_view, const std::vector<uint8_t>*> meta_replacements{
            { "iinf", &new_iinf }, { "iloc", &new_iloc }, { "iprp", &new_iprp }, { "iref", &new_iref }
        };
        std::vector<uint8_t> new_meta;
        if (!rebuild_parent(raw, *meta,
                meta->body_start + 4, meta_replacements, new_meta, error)) return false;
        const size_t expected_delta = new_meta.size() - meta->size;
        if (expected_delta != delta || new_meta.size() > std::numeric_limits<uint32_t>::max() ||
            meta_end > input.size() || delta > kMaxHeifBytes - raw.size()) {
            error = "GainMap HEIF metadata box size calculation was inconsistent.";
            return false;
        }
        output.reserve(raw.size() + delta);
        output.insert(output.end(), raw.begin(), raw.begin() + static_cast<std::ptrdiff_t>(meta->start));
        output.insert(output.end(), new_meta.begin(), new_meta.end());
        output.insert(output.end(), raw.begin() + static_cast<std::ptrdiff_t>(meta_end), raw.end());
        std::vector<lpb_auxiliary_item_facts> parsed_auxiliaries;
        heif_graph_error graph_failure{};
        if (!parse_auxiliary_graph(output.data(), output.size(), parsed_auxiliaries, error, graph_failure) ||
            parsed_auxiliaries.size() != 1 || parsed_auxiliaries[0].item_id != gainmap_item_id ||
            std::string_view(parsed_auxiliaries[0].semantic) != "GainMap" ||
            std::string_view(parsed_auxiliaries[0].relationship) != iso_gainmap_type) {
            if (error.empty()) error = "Native HEIF structural re-read did not confirm exactly one ISO GainMap auxiliary.";
            output.clear();
            return false;
        }
        return true;
    } catch (const std::exception& ex) {
        output.clear();
        error = ex.what();
        return false;
    } catch (...) {
        output.clear();
        error = "Native HEIF GainMap graph assembly failed without a typed diagnostic.";
        return false;
    }
}

bool attach_gainmap_auxiliary_graph(std::span<const uint8_t> input,
    uint32_t primary_item_id, uint32_t gainmap_item_id,
    std::span<const uint8_t> tmap_iso21496_payload,
    uint32_t primary_width, uint32_t primary_height,
    std::vector<uint8_t>& output, std::string& error) noexcept {
    output.clear();
    error.clear();
    if (tmap_iso21496_payload.empty()) {
        return attach_gainmap_auxiliary_graph(input, primary_item_id, gainmap_item_id, output, error);
    }
    constexpr std::string_view iso_gainmap_type = "urn:com:photo:aux:hdrgainmap";
    if (input.empty() || primary_item_id == 0 || gainmap_item_id == 0 || primary_item_id == gainmap_item_id ||
        primary_width == 0 || primary_height == 0 || tmap_iso21496_payload.size() > 65536u ||
        tmap_iso21496_payload[0] != 0x00u) {
        error = "ISO 21496-1 tmap HEIF assembly requires distinct items, valid dimensions, and version-0 tmap payload.";
        return false;
    }
    try {
        constexpr uint64_t kMaxHeifBytes = 512ull * 1024ull * 1024ull;
        if (input.size() > kMaxHeifBytes) {
            error = "Generated HEIF exceeds the bounded GainMap assembly limit.";
            return false;
        }
        const std::vector<uint8_t> raw(input.begin(), input.end());
        std::vector<locator_box> top;
        if (!parse_children_strict(raw.data(), 0, raw.size(), top)) {
            error = "Generated HEIF top-level structure is malformed.";
            return false;
        }
        const locator_box* ftyp = nullptr;
        const locator_box* meta = nullptr;
        for (const auto& box : top) {
            if (is_type(box, "ftyp")) {
                if (ftyp) { error = "Generated HEIF contains duplicate ftyp boxes."; return false; }
                ftyp = &box;
            }
            if (is_type(box, "meta")) {
                if (meta) { error = "Generated HEIF contains duplicate meta boxes."; return false; }
                meta = &box;
            }
        }
        if (!ftyp || ftyp->header_size != 8 || ftyp->body_size < 8 || (ftyp->body_size - 8) % 4 != 0 ||
            !meta || meta->body_size < 4 || meta->header_size != 8 || ftyp->start >= meta->start) {
            error = "Generated HEIF has no supported ftyp/meta layout.";
            return false;
        }

        // 1. Rebuild ftyp with compatible brand 'tmap' (and 'miaf' if absent).
        std::vector<uint8_t> ftyp_payload(raw.begin() + static_cast<ptrdiff_t>(ftyp->body_start),
            raw.begin() + static_cast<ptrdiff_t>(ftyp->start + ftyp->size));
        const auto has_brand = [&](const char b[4]) {
            if (std::memcmp(ftyp_payload.data(), b, 4) == 0) return true;
            for (size_t off = 8; off + 4 <= ftyp_payload.size(); off += 4) {
                if (std::memcmp(ftyp_payload.data() + off, b, 4) == 0) return true;
            }
            return false;
        };
        if (!has_brand("miaf")) ftyp_payload.insert(ftyp_payload.end(), {'m','i','a','f'});
        if (!has_brand("tmap")) ftyp_payload.insert(ftyp_payload.end(), {'t','m','a','p'});
        std::vector<uint8_t> new_ftyp;
        if (!make_box("ftyp", ftyp_payload, new_ftyp)) {
            error = "Generated HEIF ftyp rebuild overflow.";
            return false;
        }
        const uint64_t ftyp_delta = static_cast<uint64_t>(new_ftyp.size() - ftyp->size);

        // 2. Parse meta children and validate existing item graph.
        std::vector<locator_box> children;
        if (!parse_children_strict(raw.data(), meta->body_start + 4, meta->start + meta->size, children)) {
            error = "Generated HEIF meta children are malformed.";
            return false;
        }
        const locator_box *pitm = nullptr, *iinf = nullptr, *iloc = nullptr, *iref = nullptr, *iprp = nullptr, *idat = nullptr, *grpl = nullptr;
        for (const auto& box : children) {
            const locator_box** slot =
                is_type(box, "pitm") ? &pitm : is_type(box, "iinf") ? &iinf :
                is_type(box, "iloc") ? &iloc : is_type(box, "iref") ? &iref :
                is_type(box, "iprp") ? &iprp : is_type(box, "idat") ? &idat :
                is_type(box, "grpl") ? &grpl : nullptr;
            if (!slot) continue;
            if (*slot) { error = "Generated HEIF has duplicate authoritative graph boxes."; return false; }
            *slot = &box;
        }
        if (!pitm || !iinf || !iloc || !iref || !iprp || pitm->body_size < 6 || iref->body_size < 4) {
            error = "Generated HEIF lacks the boxes required for ISO tmap GainMap assembly.";
            return false;
        }
        const uint8_t pitm_version = raw[pitm->body_start];
        if (pitm_version > 1 || raw[pitm->body_start + 1] || raw[pitm->body_start + 2] || raw[pitm->body_start + 3] ||
            (pitm_version == 1 && pitm->body_size < 8)) {
            error = "Generated HEIF pitm is malformed.";
            return false;
        }
        const uint32_t primary = pitm_version == 0 ? read_be16u(raw.data() + pitm->body_start + 4) :
            read_u32_at(raw.data(), pitm->body_start + 4);
        if (primary != primary_item_id) {
            error = "Generated HEIF primary identity changed before GainMap graph assembly.";
            return false;
        }
        std::vector<locator_item> items;
        std::string parse_error;
        if (!parse_iinf(raw.data(), *iinf, items, &parse_error)) {
            error = "Generated HEIF item info is malformed: " + parse_error;
            return false;
        }
        const auto primary_item = std::find_if(items.begin(), items.end(), [primary_item_id](const locator_item& item) { return item.id == primary_item_id; });
        const auto gainmap_item = std::find_if(items.begin(), items.end(), [gainmap_item_id](const locator_item& item) { return item.id == gainmap_item_id; });
        if (primary_item == items.end() || gainmap_item == items.end() ||
            (primary_item->type != 0x68766331u && primary_item->type != 0x68657631u) ||
            (gainmap_item->type != 0x68766331u && gainmap_item->type != 0x68657631u)) {
            error = "Generated HEIF encoder did not return two distinct coded image items.";
            return false;
        }
        std::vector<lpb_media_range> xmp_ranges;
        if (!enumerate_xmp_ranges_describing_item(raw, gainmap_item_id, xmp_ranges, error) || xmp_ranges.size() != 1) {
            if (error.empty()) error = "Generated HEIF lacks exactly one XMP packet associated with the exact GainMap item.";
            return false;
        }

        // Allocate fresh unique item_id for 'tmap' and entity group_id for 'altr',
        // excluding both existing item_ids and any pre-existing grpl entity group_ids.
        std::set<uint32_t> used_ids;
        uint32_t max_id = 0;
        for (const auto& it : items) {
            used_ids.insert(it.id);
            if (it.id > max_id) max_id = it.id;
        }
        if (grpl) {
            std::vector<locator_box> existing_groups;
            if (!parse_children_strict(raw.data(), grpl->body_start, grpl->start + grpl->size, existing_groups)) {
                error = "Generated HEIF grpl children are malformed.";
                return false;
            }
            for (const auto& grp : existing_groups) {
                if (grp.body_size < 8) {
                    error = "Generated HEIF grpl entity group box is truncated.";
                    return false;
                }
                const uint32_t existing_group_id = read_u32_at(raw.data(), grp.body_start + 4u);
                used_ids.insert(existing_group_id);
                if (existing_group_id > max_id) max_id = existing_group_id;
            }
        }
        uint32_t tmap_item_id = max_id + 1u;
        while (used_ids.count(tmap_item_id) != 0) ++tmap_item_id;
        uint32_t altr_group_id = tmap_item_id + 1u;
        while (used_ids.count(altr_group_id) != 0 || altr_group_id == tmap_item_id) ++altr_group_id;

        // 3. Rebuild iinf: mark GainMap item hidden (item_flags |= 1) and append visible 'tmap' infe entry.
        const bool wide_iinf = (items.size() + 1u) > 0xFFFFu || tmap_item_id > 0xFFFFu;
        std::vector<uint8_t> tmap_infe_body;
        if (tmap_item_id <= 0xFFFFu) {
            tmap_infe_body = { 2, 0, 0, 0 };
            append_u16(tmap_infe_body, static_cast<uint16_t>(tmap_item_id));
        } else {
            tmap_infe_body = { 3, 0, 0, 0 };
            append_u32(tmap_infe_body, tmap_item_id);
        }
        append_u16(tmap_infe_body, 0); // protection_index
        tmap_infe_body.insert(tmap_infe_body.end(), {'t','m','a','p'});
        constexpr std::string_view tmap_name = "Tone-mapped representation";
        tmap_infe_body.insert(tmap_infe_body.end(), tmap_name.begin(), tmap_name.end());
        tmap_infe_body.push_back(0);
        std::vector<uint8_t> tmap_infe_box;
        if (!make_box("infe", tmap_infe_body, tmap_infe_box)) {
            error = "tmap infe box overflow.";
            return false;
        }
        std::vector<uint8_t> new_iinf;
        if (!rebuild_iinf_with_hidden_item(raw, *iinf, primary_item_id, gainmap_item_id,
                &tmap_infe_box, static_cast<uint32_t>(items.size() + 1u), wide_iinf, new_iinf, error)) {
            return false;
        }

        // 4. Rebuild iprp: append auxC (for gainmap), plus ispe + pixi(10,10,10) + colr(nclx BT.2020/HLG) for tmap.
        std::vector<locator_box> iprp_children;
        if (iprp->header_size != 8 || !parse_children_strict(raw.data(), iprp->body_start,
                iprp->start + iprp->size, iprp_children)) {
            error = "Generated HEIF iprp children are malformed or unsupported.";
            return false;
        }
        const locator_box *ipco = nullptr, *ipma = nullptr;
        for (const auto& box : iprp_children) {
            const locator_box** slot = is_type(box, "ipco") ? &ipco : is_type(box, "ipma") ? &ipma : nullptr;
            if (!slot) continue;
            if (*slot) { error = "Generated HEIF iprp has duplicate ipco/ipma boxes."; return false; }
            *slot = &box;
        }
        if (!ipco || !ipma || ipco->header_size != 8 || ipma->header_size != 8) {
            error = "Generated HEIF iprp lacks supported ipco/ipma boxes.";
            return false;
        }
        std::vector<locator_box> properties;
        if (!parse_children_strict(raw.data(), ipco->body_start, ipco->start + ipco->size, properties) ||
            properties.size() + 4u >= 0x7FFFu) {
            error = "Generated HEIF ipco property graph is malformed or too large.";
            return false;
        }
        std::vector<ipma_entry> associations;
        if (!parse_ipma(raw, *ipma, associations, error)) return false;
        for (const auto& property : properties) {
            if (!is_type(property, "auxC")) continue;
            size_t target_property = 0;
            const size_t property_number = static_cast<size_t>(&property - properties.data()) + 1;
            const auto item_entry = std::find_if(associations.begin(), associations.end(), [gainmap_item_id](const ipma_entry& entry) {
                return entry.item_id == gainmap_item_id;
            });
            if (item_entry != associations.end()) {
                for (const uint16_t association : item_entry->associations) {
                    if ((association & 0x7FFFu) == property_number) ++target_property;
                }
            }
            if (target_property != 0) {
                error = "Generated HEIF GainMap item already has an auxiliary type property.";
                return false;
            }
        }

        const uint16_t idx_auxc = static_cast<uint16_t>(properties.size() + 1u);
        const uint16_t idx_ispe = static_cast<uint16_t>(properties.size() + 2u);
        const uint16_t idx_pixi = static_cast<uint16_t>(properties.size() + 3u);
        const uint16_t idx_colr = static_cast<uint16_t>(properties.size() + 4u);

        std::vector<uint8_t> auxc_payload{ 0, 0, 0, 0 };
        auxc_payload.insert(auxc_payload.end(), iso_gainmap_type.begin(), iso_gainmap_type.end());
        auxc_payload.push_back(0);
        std::vector<uint8_t> ispe_payload{ 0, 0, 0, 0 };
        append_u32(ispe_payload, primary_width);
        append_u32(ispe_payload, primary_height);
        std::vector<uint8_t> pixi_payload{ 0, 0, 0, 0, 3, 10, 10, 10 };
        // Matches real Huawei Mate 80 HarmonyOS tmap colr(nclx): BT.2020 (9), HLG (18), BT.2020 NCL (9), full=0.
        std::vector<uint8_t> colr_payload{ 'n','c','l','x', 0, 9, 0, 18, 0, 9, 0x00 };

        std::vector<uint8_t> auxc_box, ispe_box, pixi_box, colr_box;
        if (!make_box("auxC", auxc_payload, auxc_box) ||
            !make_box("ispe", ispe_payload, ispe_box) ||
            !make_box("pixi", pixi_payload, pixi_box) ||
            !make_box("colr", colr_payload, colr_box)) {
            error = "tmap property box assembly failed.";
            return false;
        }
        std::vector<uint8_t> new_ipco_body(raw.begin() + static_cast<ptrdiff_t>(ipco->body_start),
            raw.begin() + static_cast<ptrdiff_t>(ipco->start + ipco->size));
        new_ipco_body.insert(new_ipco_body.end(), auxc_box.begin(), auxc_box.end());
        new_ipco_body.insert(new_ipco_body.end(), ispe_box.begin(), ispe_box.end());
        new_ipco_body.insert(new_ipco_body.end(), pixi_box.begin(), pixi_box.end());
        new_ipco_body.insert(new_ipco_body.end(), colr_box.begin(), colr_box.end());
        std::vector<uint8_t> new_ipco;
        if (!make_box("ipco", new_ipco_body, new_ipco)) {
            error = "Rebuilt ipco overflow.";
            return false;
        }
        auto gainmap_entry = std::find_if(associations.begin(), associations.end(), [gainmap_item_id](const ipma_entry& entry) {
            return entry.item_id == gainmap_item_id;
        });
        if (gainmap_entry == associations.end()) {
            associations.push_back({ gainmap_item_id, { idx_auxc } });
        } else {
            gainmap_entry->associations.push_back(idx_auxc);
        }
        associations.push_back({ tmap_item_id, { idx_ispe, idx_pixi, static_cast<uint16_t>(0x8000u | idx_colr) } });
        std::vector<uint8_t> new_ipma, new_iprp;
        if (!build_ipma(associations, new_ipma) ||
            !rebuild_parent(raw, *iprp, iprp->body_start, {{"ipco", &new_ipco}, {"ipma", &new_ipma}}, new_iprp, error)) {
            return false;
        }

        // 5. Rebuild iref with auxl(gainmap->primary) AND dimg(tmap->[primary, gainmap]).
        const uint8_t iref_version = raw[iref->body_start];
        if (iref_version > 1 || raw[iref->body_start + 1] || raw[iref->body_start + 2] || raw[iref->body_start + 3]) {
            error = "Generated HEIF iref version or flags are unsupported.";
            return false;
        }
        std::vector<locator_box> existing_refs;
        if (!parse_children_strict(raw.data(), iref->body_start + 4, iref->start + iref->size, existing_refs)) {
            error = "Generated HEIF iref children are malformed.";
            return false;
        }
        for (const auto& reference : existing_refs) {
            if (is_type(reference, "auxl")) {
                error = "Generated HEIF already contains an auxiliary relationship before GainMap assembly.";
                return false;
            }
        }
        const bool wide_iref = iref_version == 1 || tmap_item_id > 0xFFFFu || primary_item_id > 0xFFFFu || gainmap_item_id > 0xFFFFu;
        const size_t old_id_w = iref_version == 0 ? 2u : 4u;
        const auto put_id = [&](std::vector<uint8_t>& buf, uint32_t id) {
            if (wide_iref) append_u32(buf, id);
            else append_u16(buf, static_cast<uint16_t>(id));
        };
        std::vector<uint8_t> new_iref_body{ static_cast<uint8_t>(wide_iref ? 1 : 0), 0, 0, 0 };
        if (wide_iref == (iref_version == 1)) {
            new_iref_body.insert(new_iref_body.end(),
                raw.begin() + static_cast<ptrdiff_t>(iref->body_start + 4),
                raw.begin() + static_cast<ptrdiff_t>(iref->start + iref->size));
        } else {
            // Re-encode existing v0 refs into v1 wide IDs.
            for (const auto& ref : existing_refs) {
                size_t rp = ref.body_start;
                const size_t rend = ref.start + ref.size;
                if (rp + old_id_w + 2 > rend) { error = "Malformed existing iref child."; return false; }
                const uint32_t frm = read_be16u(raw.data() + rp); rp += 2;
                const uint16_t rcnt = read_be16u(raw.data() + rp); rp += 2;
                if (rp + static_cast<size_t>(rcnt) * 2u != rend) { error = "Malformed existing iref targets."; return false; }
                std::vector<uint8_t> rbody;
                append_u32(rbody, frm);
                append_u16(rbody, rcnt);
                for (uint16_t k = 0; k < rcnt; ++k) {
                    append_u32(rbody, read_be16u(raw.data() + rp));
                    rp += 2;
                }
                std::vector<uint8_t> rbox;
                if (!make_box(ref.type, rbody, rbox)) return false;
                new_iref_body.insert(new_iref_body.end(), rbox.begin(), rbox.end());
            }
        }
        std::vector<uint8_t> auxl_body, dimg_body, auxl_box, dimg_box;
        put_id(auxl_body, gainmap_item_id);
        append_u16(auxl_body, 1);
        put_id(auxl_body, primary_item_id);
        put_id(dimg_body, tmap_item_id);
        append_u16(dimg_body, 2);
        put_id(dimg_body, primary_item_id);
        put_id(dimg_body, gainmap_item_id);
        if (!make_box("auxl", auxl_body, auxl_box) || !make_box("dimg", dimg_body, dimg_box)) {
            error = "iref auxl/dimg box overflow.";
            return false;
        }
        new_iref_body.insert(new_iref_body.end(), auxl_box.begin(), auxl_box.end());
        new_iref_body.insert(new_iref_body.end(), dimg_box.begin(), dimg_box.end());
        std::vector<uint8_t> new_iref;
        if (!make_box("iref", new_iref_body, new_iref)) {
            error = "Rebuilt iref box overflow.";
            return false;
        }

        // 6. Build/extend idat for tmap payload (construction_method = 1).
        std::vector<uint8_t> new_idat_body;
        if (idat) {
            new_idat_body.assign(raw.begin() + static_cast<ptrdiff_t>(idat->body_start),
                raw.begin() + static_cast<ptrdiff_t>(idat->start + idat->size));
        }
        const uint64_t tmap_idat_offset = static_cast<uint64_t>(new_idat_body.size());
        new_idat_body.insert(new_idat_body.end(), tmap_iso21496_payload.begin(), tmap_iso21496_payload.end());
        std::vector<uint8_t> new_idat;
        if (!make_box("idat", new_idat_body, new_idat)) {
            error = "Rebuilt idat box overflow.";
            return false;
        }

        // 7. Build/extend grpl with altr(group_id, entities=[tmap_item_id, primary_item_id]).
        std::vector<uint8_t> altr_body{ 0, 0, 0, 0 };
        append_u32(altr_body, altr_group_id);
        append_u32(altr_body, 2);
        append_u32(altr_body, tmap_item_id);
        append_u32(altr_body, primary_item_id);
        std::vector<uint8_t> altr_box;
        if (!make_box("altr", altr_body, altr_box)) {
            error = "altr box overflow.";
            return false;
        }
        std::vector<uint8_t> new_grpl_body;
        if (grpl) {
            new_grpl_body.assign(raw.begin() + static_cast<ptrdiff_t>(grpl->body_start),
                raw.begin() + static_cast<ptrdiff_t>(grpl->start + grpl->size));
        }
        new_grpl_body.insert(new_grpl_body.end(), altr_box.begin(), altr_box.end());
        std::vector<uint8_t> new_grpl;
        if (!make_box("grpl", new_grpl_body, new_grpl)) {
            error = "grpl box overflow.";
            return false;
        }

        // 8. Parse existing iloc entries and rebuild iloc v2 (offset=4, length=4, base=0, index=0)
        // with exact shifted file extents and the new method=1 tmap extent.
        struct iloc_ext { uint64_t offset{}; uint64_t length{}; };
        struct iloc_rec { uint32_t id{}; uint16_t method{}; std::vector<iloc_ext> extents; };
        std::vector<iloc_rec> records;
        {
            binary_reader r(raw.data(), iloc->start + iloc->size);
            if (iloc->body_size < 8 || !r.try_seek(iloc->body_start)) {
                error = "Generated HEIF iloc header is truncated.";
                return false;
            }
            uint8_t ver = 0, f0 = 0, f1 = 0, f2 = 0, b1 = 0, b2 = 0;
            if (!r.try_read_u8(ver) || !r.try_read_u8(f0) || !r.try_read_u8(f1) || !r.try_read_u8(f2) ||
                !r.try_read_u8(b1) || !r.try_read_u8(b2) || ver > 2 || f0 || f1 || f2) {
                error = "Generated HEIF iloc header is unsupported.";
                return false;
            }
            const uint8_t osz = static_cast<uint8_t>(b1 >> 4);
            const uint8_t lsz = static_cast<uint8_t>(b1 & 0x0Fu);
            const uint8_t bsz = static_cast<uint8_t>(b2 >> 4);
            const uint8_t isz = ver == 0 ? 0u : static_cast<uint8_t>(b2 & 0x0Fu);
            uint32_t cnt = 0;
            if (ver < 2) { uint16_t c16 = 0; if (!r.try_read_be16u(c16)) return false; cnt = c16; }
            else if (!r.try_read_be32u(cnt)) return false;
            records.reserve(cnt + 1u);
            for (uint32_t i = 0; i < cnt; ++i) {
                iloc_rec rec{};
                if (ver < 2) { uint16_t id16 = 0; if (!r.try_read_be16u(id16)) return false; rec.id = id16; }
                else if (!r.try_read_be32u(rec.id)) return false;
                if (ver > 0) {
                    if (!r.try_read_be16u(rec.method) || rec.method > 1) return false;
                }
                uint16_t dri = 0;
                uint64_t base = 0;
                uint16_t ec = 0;
                if (!r.try_read_be16u(dri) || dri != 0 ||
                    (bsz != 0 && !read_uint_local(r, bsz, base)) ||
                    !r.try_read_be16u(ec) || ec == 0) return false;
                for (uint16_t e = 0; e < ec; ++e) {
                    uint64_t idx = 0, off = 0, len = 0;
                    if (ver > 0 && isz != 0 && !read_uint_local(r, isz, idx)) return false;
                    if (osz != 0 && !read_uint_local(r, osz, off)) return false;
                    if (lsz != 0 && !read_uint_local(r, lsz, len)) return false;
                    rec.extents.push_back({ base + off, len });
                }
                records.push_back(std::move(rec));
            }
            if (r.position() != iloc->start + iloc->size) {
                error = "Generated HEIF iloc has trailing bytes.";
                return false;
            }
        }
        records.push_back({ tmap_item_id, 1u, { { tmap_idat_offset, static_cast<uint64_t>(tmap_iso21496_payload.size()) } } });

        const auto build_iloc = [&](std::vector<uint8_t>& iloc_out) -> bool {
            std::vector<uint8_t> payload{ 2, 0, 0, 0, 0x44, 0x00 };
            append_u32(payload, static_cast<uint32_t>(records.size()));
            for (const auto& rec : records) {
                append_u32(payload, rec.id);
                append_u16(payload, rec.method);
                append_u16(payload, 0); // data_reference_index
                append_u16(payload, static_cast<uint16_t>(rec.extents.size()));
                for (const auto& ext : rec.extents) {
                    if (ext.offset > UINT32_MAX || ext.length > UINT32_MAX) return false;
                    append_u32(payload, static_cast<uint32_t>(ext.offset));
                    append_u32(payload, static_cast<uint32_t>(ext.length));
                }
            }
            return make_box("iloc", payload, iloc_out);
        };

        std::vector<uint8_t> new_iloc, new_meta;
        const auto build_meta = [&]() -> bool {
            std::vector<uint8_t> payload(4, 0);
            for (const auto& child : children) {
                const std::vector<uint8_t>* rep =
                    is_type(child, "iinf") ? &new_iinf :
                    is_type(child, "iloc") ? &new_iloc :
                    is_type(child, "iprp") ? &new_iprp :
                    is_type(child, "iref") ? &new_iref :
                    is_type(child, "idat") ? &new_idat :
                    is_type(child, "grpl") ? &new_grpl : nullptr;
                if (rep) payload.insert(payload.end(), rep->begin(), rep->end());
                else payload.insert(payload.end(), raw.begin() + static_cast<ptrdiff_t>(child.start),
                    raw.begin() + static_cast<ptrdiff_t>(child.start + child.size));
            }
            if (!idat) payload.insert(payload.end(), new_idat.begin(), new_idat.end());
            if (!grpl) payload.insert(payload.end(), new_grpl.begin(), new_grpl.end());
            return make_box("meta", payload, new_meta);
        };

        if (!build_iloc(new_iloc) || !build_meta()) {
            error = "Failed to measure rebuilt HEIF meta box.";
            return false;
        }
        const size_t meta_end = meta->start + meta->size;
        const int64_t meta_delta = static_cast<int64_t>(new_meta.size()) - static_cast<int64_t>(meta->size);
        const int64_t post_meta_shift = static_cast<int64_t>(ftyp_delta) + meta_delta;
        for (auto& rec : records) {
            if (rec.method != 0) continue;
            for (auto& ext : rec.extents) {
                if (ext.offset >= meta_end) {
                    const int64_t shifted = static_cast<int64_t>(ext.offset) + post_meta_shift;
                    if (shifted < 0 || static_cast<uint64_t>(shifted) > UINT32_MAX) {
                        error = "Shifted iloc extent out of 32-bit range.";
                        return false;
                    }
                    ext.offset = static_cast<uint64_t>(shifted);
                } else if (ext.offset >= ftyp->start + ftyp->size) {
                    ext.offset += ftyp_delta;
                }
            }
        }
        const size_t measured_meta_size = new_meta.size();
        if (!build_iloc(new_iloc) || !build_meta() || new_meta.size() != measured_meta_size) {
            error = "Final HEIF meta box size changed during extent relocation.";
            return false;
        }

        const size_t total_size = static_cast<size_t>(static_cast<int64_t>(raw.size()) + post_meta_shift);
        if (total_size > kMaxHeifBytes) {
            error = "Assembled ISO tmap HEIF exceeds bounded size limit.";
            return false;
        }
        output.reserve(total_size);
        output.insert(output.end(), raw.begin(), raw.begin() + static_cast<ptrdiff_t>(ftyp->start));
        output.insert(output.end(), new_ftyp.begin(), new_ftyp.end());
        output.insert(output.end(), raw.begin() + static_cast<ptrdiff_t>(ftyp->start + ftyp->size),
            raw.begin() + static_cast<ptrdiff_t>(meta->start));
        output.insert(output.end(), new_meta.begin(), new_meta.end());
        output.insert(output.end(), raw.begin() + static_cast<ptrdiff_t>(meta_end), raw.end());

        std::vector<lpb_auxiliary_item_facts> parsed_auxiliaries;
        heif_graph_error graph_failure{};
        heif_tmap_gainmap_info tmap_verified{};
        if (!parse_auxiliary_graph(output.data(), output.size(), parsed_auxiliaries, error, graph_failure) ||
            parsed_auxiliaries.size() != 1 || parsed_auxiliaries[0].item_id != gainmap_item_id ||
            std::string_view(parsed_auxiliaries[0].semantic) != "GainMap" ||
            std::string_view(parsed_auxiliaries[0].relationship) != iso_gainmap_type ||
            !observe_heif_tmap_gainmap(output, tmap_verified, error) ||
            !tmap_verified.present || tmap_verified.tmap_item_id != tmap_item_id ||
            tmap_verified.base_item_id != primary_item_id ||
            tmap_verified.gainmap_item_id != gainmap_item_id ||
            !tmap_verified.has_altr_group || !tmap_verified.has_ftyp_tmap_brand ||
            tmap_verified.payload_range.length != tmap_iso21496_payload.size() ||
            tmap_verified.payload_range.offset > output.size() ||
            tmap_verified.payload_range.length > output.size() - tmap_verified.payload_range.offset ||
            !std::equal(tmap_iso21496_payload.begin(), tmap_iso21496_payload.end(),
                output.begin() + static_cast<ptrdiff_t>(tmap_verified.payload_range.offset))) {
            if (error.empty()) error = "Native HEIF structural re-read did not confirm complete ISO 21496-1 tmap GainMap graph.";
            output.clear();
            return false;
        }
        return true;
    } catch (const std::exception& ex) {
        output.clear();
        error = ex.what();
        return false;
    } catch (...) {
        output.clear();
        error = "Native ISO 21496-1 tmap HEIF assembly failed without a typed diagnostic.";
        return false;
    }
}
} // namespace lpb::containers
