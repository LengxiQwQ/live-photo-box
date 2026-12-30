#include "containers/heif/heif_graph_internal.h"

using namespace lpb;
using lpb::containers::heif_graph_error;

using namespace lpb::containers::heif_detail;

namespace lpb::containers {
void set_last_heif_graph_subcode(uint32_t subcode) noexcept;
} // namespace lpb::containers

namespace lpb::containers::heif_detail {
    bool parse_children_strict(const uint8_t* data, size_t start, size_t end,
        std::vector<locator_box>& out) {
        out.clear();
        if (!data || start > end) return false;
        size_t p = start;
        while (p < end) {
            if (end - p < 8) return false;
            isobmff_box_header header{};
            if (!try_read_box_header(data, p, end, header) ||
                header.size < header.header_size || header.size > end - p) {
                return false;
            }
            locator_box box{};
            box.start = p;
            box.size = header.size;
            box.header_size = header.header_size;
            box.body_start = p + header.header_size;
            box.body_size = header.size - header.header_size;
            std::memcpy(box.type, data + p + 4, 4);
            box.type[4] = '\0';
            out.push_back(box);
            p += header.size;
        }
        return p == end;
    }

    bool is_type(const locator_box& box, const char* type) noexcept {
        return std::memcmp(box.type, type, 4) == 0;
    }

    bool read_c_string(const uint8_t* data, size_t& p, size_t end, std::string& value) {
        value.clear();
        if (!data || p > end) return false;
        const size_t start = p;
        while (p < end && data[p] != 0) ++p;
        if (p == end) return false;
        if (p - start > 4096) return false;
        value.assign(reinterpret_cast<const char*>(data + start), p - start);
        ++p;
        return true;
    }



    bool parse_heif_auxiliary_properties(const uint8_t* data, const locator_box& iprp,
        const std::vector<locator_item>& items, std::vector<auxiliary_property>& auxc_items,
        std::string& error, heif_graph_error& failure) {
        auxc_items.clear();
        if (iprp.body_size < 8) { error = "HEIF iprp box is truncated."; return false; }
        std::vector<locator_box> children;
        if (!parse_children_strict(data, iprp.body_start, iprp.start + iprp.size, children)) {
            error = "Malformed HEIF iprp children."; return false;
        }
        const locator_box* ipco = nullptr;
        std::vector<const locator_box*> ipma_boxes;
        for (const auto& child : children) {
            if (is_type(child, "ipco")) {
                if (ipco) {
                    lpb::containers::set_last_heif_graph_subcode(LPB_INSPECTION_SUBCODE_HEIF_DUP_IPCO);
                    failure = heif_graph_error::duplicate_identity;
                    error = "Duplicate HEIF ipco box.";
                    return false;
                }
                ipco = &child;
            } else if (is_type(child, "ipma")) {
                ipma_boxes.push_back(&child);
            }
        }
        if (!ipco || ipco->body_size == 0) { error = "HEIF auxiliary properties are incomplete."; return false; }
        std::vector<std::string> auxiliary_types(1);
        std::vector<locator_box> properties;
        if (!parse_children_strict(data, ipco->body_start, ipco->start + ipco->size, properties)) {
            error = "Malformed HEIF ipco properties."; return false;
        }
        for (const auto& property : properties) {
            std::string auxiliary_type;
            if (is_type(property, "auxC")) {
                if (property.body_size < 5 || data[property.body_start] || data[property.body_start + 1] ||
                    data[property.body_start + 2] || data[property.body_start + 3]) {
                    error = "Malformed HEIF auxC property."; return false;
                }
                size_t p = property.body_start + 4;
                std::string aux_type;
                // ISO/IEC 23008-12 §6.5.8 permits optional aux_subtype[] bytes after the NUL terminator.
                if (!read_c_string(data, p, property.start + property.size, aux_type) || aux_type.empty()) {
                    error = "HEIF auxC property has no auxiliary type."; return false;
                }
                auxiliary_type = std::move(aux_type);
            }
            auxiliary_types.push_back(std::move(auxiliary_type));
        }
        // ISO/IEC 14496-12 §8.11.14 permits 0..N ipma boxes in iprp with distinct (version, flags).
        std::set<std::pair<uint8_t, uint32_t>> seen_version_flags;
        std::set<uint64_t> seen_item_property_pairs;
        for (const locator_box* ipma : ipma_boxes) {
            if (ipma->body_size < 8) { error = "HEIF ipma box is truncated."; return false; }
            const uint8_t version = data[ipma->body_start];
            const uint32_t flags = (static_cast<uint32_t>(data[ipma->body_start + 1]) << 16) |
                (static_cast<uint32_t>(data[ipma->body_start + 2]) << 8) | data[ipma->body_start + 3];
            if (version > 1 || (flags & ~1u) != 0) {
                failure = heif_graph_error::unsupported_layout;
                error = "Unsupported HEIF ipma version or flags.";
                return false;
            }
            if (!seen_version_flags.emplace(version, flags).second) {
                lpb::containers::set_last_heif_graph_subcode(LPB_INSPECTION_SUBCODE_HEIF_DUP_IPMA);
                failure = heif_graph_error::duplicate_identity;
                error = "Duplicate HEIF ipma box with identical version and flags.";
                return false;
            }
            size_t p = ipma->body_start + 4;
            const size_t end = ipma->start + ipma->size;
            if (p + 4 > end) {
                error = "HEIF ipma entry count is truncated.";
                return false;
            }
            const uint32_t entry_count = read_be32u(data + p);
            p += 4;
            const size_t id_size = version == 0 ? 2u : 4u;
            if (entry_count > (end - p) / (id_size + 1u)) {
                error = "HEIF ipma entry table is truncated.";
                return false;
            }
            std::set<uint32_t> seen_items_in_box;
            for (uint32_t i = 0; i < entry_count; ++i) {
                uint32_t item_id = 0;
                if (version == 0) {
                    if (p + 2 > end) { error = "Truncated HEIF ipma field."; return false; }
                    item_id = read_be16u(data + p);
                    p += 2;
                } else {
                    if (p + 4 > end) { error = "Truncated HEIF ipma field."; return false; }
                    item_id = read_be32u(data + p);
                    p += 4;
                }
                if (item_id == 0 || std::find_if(items.begin(), items.end(), [&](const locator_item& item) { return item.id == item_id; }) == items.end()) {
                    failure = heif_graph_error::missing_reference;
                    error = "HEIF ipma references an unknown item.";
                    return false;
                }
                if (!seen_items_in_box.insert(item_id).second) {
                    lpb::containers::set_last_heif_graph_subcode(LPB_INSPECTION_SUBCODE_HEIF_DUP_IPMA_ITEM);
                    failure = heif_graph_error::duplicate_identity;
                    error = "Duplicate HEIF ipma item.";
                    return false;
                }
                if (p >= end) { error = "Truncated HEIF ipma association count."; return false; }
                const uint8_t association_count = data[p++];
                for (uint8_t a = 0; a < association_count; ++a) {
                    uint32_t association = 0;
                    if (flags & 1u) {
                        if (p + 2 > end) { error = "Truncated HEIF ipma field."; return false; }
                        association = read_be16u(data + p) & 0x7FFFu;
                        p += 2;
                    } else {
                        if (p >= end) { error = "Truncated HEIF ipma association."; return false; }
                        association = data[p++] & 0x7Fu;
                    }
                    if (association == 0 || association >= auxiliary_types.size()) {
                        error = "HEIF ipma has an invalid property association.";
                        return false;
                    }
                    const uint64_t assoc_key = (static_cast<uint64_t>(item_id) << 32) | association;
                    if (!seen_item_property_pairs.insert(assoc_key).second) {
                        lpb::containers::set_last_heif_graph_subcode(LPB_INSPECTION_SUBCODE_HEIF_DUP_IPMA_ASSOC);
                        failure = heif_graph_error::duplicate_identity;
                        error = "Duplicate HEIF ipma property association.";
                        return false;
                    }
                    if (!auxiliary_types[association].empty()) {
                        const auto prior = std::find_if(auxc_items.begin(), auxc_items.end(),
                            [&](const auxiliary_property& value) { return value.item_id == item_id; });
                        if (prior != auxc_items.end()) {
                            lpb::containers::set_last_heif_graph_subcode(LPB_INSPECTION_SUBCODE_HEIF_MULTI_AUXC);
                            failure = heif_graph_error::duplicate_identity;
                            error = "HEIF item has multiple auxiliary type properties.";
                            return false;
                        }
                        auxc_items.push_back({ item_id, auxiliary_types[association] });
                    }
                }
            }
            if (p != end) { error = "HEIF ipma has trailing bytes."; return false; }
        }
        return true;
    }

    bool parse_iinf(const uint8_t* data, const locator_box& iinf,
        std::vector<locator_item>& out_items, std::string* failure,
        heif_graph_error* graph_failure) {
        const auto fail = [&](const char* reason, heif_graph_error code = heif_graph_error::malformed) {
            if (graph_failure) *graph_failure = code;
            if (failure) *failure = reason;
            return false;
        };
        out_items.clear();
        if (iinf.body_size < 6) return fail("iinf body too short");
        size_t p = iinf.body_start;
        const size_t end = iinf.start + iinf.size;
        const uint8_t version = data[p++];
        if (version > 1 || data[p] != 0 || data[p + 1] != 0 || data[p + 2] != 0) return fail("iinf version or flags", heif_graph_error::unsupported_layout);
        p += 3;
        uint32_t count = 0;
        if (version == 0) {
            if (p + 2 > end) return fail("iinf count truncated");
            count = read_be16u(data + p);
            p += 2;
        } else {
            if (p + 4 > end) return fail("iinf count truncated");
            count = read_be32u(data + p);
            p += 4;
        }
        if (count > 1'000'000u) return fail("iinf count too large", heif_graph_error::capacity_exceeded);

        std::vector<locator_box> children;
        if (!parse_children_strict(data, p, end, children)) return fail("iinf child boxes malformed");
        if (children.size() != count) return fail("iinf child count mismatch");
        std::vector<uint32_t> seen_ids;
        seen_ids.reserve(children.size());
        for (const auto& child : children) {
            if (!is_type(child, "infe") || child.body_size < 8) return fail("iinf contains non-infe or short child");
            size_t q = child.body_start;
            const size_t child_end = child.start + child.size;
            const uint8_t infe_version = data[q++];
            const uint32_t infe_flags = (static_cast<uint32_t>(data[q]) << 16) |
                (static_cast<uint32_t>(data[q + 1]) << 8) | data[q + 2];
            // The corpus uses the defined infe flag bit 0; other flags are
            // outside this locator's supported layout.
            if (infe_version < 2 || infe_version > 3 || (infe_flags & ~1u) != 0) return fail("infe version or flags", heif_graph_error::unsupported_layout);
            q += 3;
            uint32_t item_id = 0;
            if (infe_version == 2) {
                if (q + 2 > child_end) return fail("infe item id truncated");
                item_id = read_be16u(data + q);
                q += 2;
            } else {
                if (q + 4 > child_end) return fail("infe item id truncated");
                item_id = read_be32u(data + q);
                q += 4;
            }
            if (item_id == 0) return fail("zero infe item id");
            if (std::find(seen_ids.begin(), seen_ids.end(), item_id) != seen_ids.end()) {
                lpb::containers::set_last_heif_graph_subcode(LPB_INSPECTION_SUBCODE_HEIF_DUP_INFE_ID);
                return fail("duplicate infe item id", heif_graph_error::duplicate_identity);
            }
            seen_ids.push_back(item_id);
            if (q + 2 + 4 > child_end) return fail("infe type truncated");
            q += 2; // item_protection_index
            const uint32_t item_type = read_be32u(data + q);
            q += 4;

            std::string item_name;
            if (!read_c_string(data, q, child_end, item_name)) return fail("infe item_name unterminated");
            std::string content_type,item_uri_type;
            if (item_type == 0x6D696D65u) { // mime
                // Both layouts occur in the corpus: the canonical form has an
                // empty item_name before content_type, while some producers
                // omit that empty field.  In either form every consumed field
                // must be NUL-terminated and the child must end exactly at
                // the final supported field.
                if (!item_name.empty() && item_name.rfind("application/", 0) == 0) {
                    content_type = item_name;
                    item_name.clear();
                } else if (!read_c_string(data, q, child_end, content_type)) {
                    return fail("infe content_type unterminated");
                }
                // content_encoding is optional in the field layout, but if present it
                // must still be a complete NUL-terminated field.
                if (q < child_end) {
                    std::string content_encoding;
                    if (!read_c_string(data, q, child_end, content_encoding)) return fail("infe content_encoding unterminated");
                }
            } else if (item_type == 0x75726920u) { // 'uri '
                // ISO/IEC 14496-12 item_uri_type is a required
                // NUL-terminated field following item_name.  Apple uses
                // this for auxiliary style metadata in otherwise valid HEIF.
                if (!read_c_string(data, q, child_end, item_uri_type) || item_uri_type.empty()) {
                    return fail("infe item_uri_type missing or unterminated");
                }
            }
            if (q != child_end) return fail("infe trailing bytes");
            out_items.push_back({ item_id,item_type,std::move(content_type),std::move(item_name),std::move(item_uri_type) });
        }
        return true;
    }

    bool read_uint_local(binary_reader& reader, size_t size, uint64_t& value) {
        if (size > 8 || reader.remaining() < size) return false;
        value = 0;
        for (size_t i = 0; i < size; ++i) {
            uint8_t b = 0;
            if (!reader.try_read_u8(b)) return false;
            if (value > (std::numeric_limits<uint64_t>::max() >> 8)) return false;
            value = (value << 8) | b;
        }
        return true;
    }

    bool parse_iloc_for_item(binary_reader& reader, size_t iloc_body, size_t iloc_end,
        uint32_t target_item_id, uint64_t data_size, uint64_t idat_body, uint64_t idat_size, bool has_idat,
        uint64_t* out_offset, uint64_t* out_length, bool* out_found) {
        if (iloc_body > iloc_end || iloc_end > reader.size()) return false;
        if (out_found) *out_found = false;
        if (!reader.try_seek(iloc_body)) return false;
        
        uint8_t iloc_version = 0;
        if (!reader.try_read_u8(iloc_version)) return false;
        if (iloc_version > 2) return false;
        uint8_t flag0 = 0, flag1 = 0, flag2 = 0;
        if (!reader.try_read_u8(flag0) || !reader.try_read_u8(flag1) || !reader.try_read_u8(flag2)) return false;
        if (flag0 != 0 || flag1 != 0 || flag2 != 0) return false;
        
        uint8_t byte1 = 0, byte2 = 0;
        if (!reader.try_read_u8(byte1) || !reader.try_read_u8(byte2)) return false;
        
        uint8_t offset_size = (byte1 >> 4) & 0x0F;
        uint8_t length_size = byte1 & 0x0F;
        uint8_t base_offset_size = (byte2 >> 4) & 0x0F;
        uint8_t index_size = (iloc_version == 1 || iloc_version == 2) ? (byte2 & 0x0F) : 0;
        if (iloc_version == 0 && (byte2 & 0x0F) != 0) return false;
        const auto valid_field_size = [](uint8_t size) noexcept { return size == 0 || size == 4 || size == 8; };
        if (iloc_version > 2 || !valid_field_size(offset_size) || !valid_field_size(length_size) ||
            !valid_field_size(base_offset_size) || !valid_field_size(index_size)) return false;
        
        uint32_t item_count = 0;
        if (iloc_version < 2) {
            uint16_t count16 = 0;
            if (!reader.try_read_be16u(count16)) return false;
            item_count = count16;
        } else {
            if (!reader.try_read_be32u(item_count)) return false;
        }
        if (reader.position() > iloc_end) return false;
        // Bound allocation by entries that can physically fit in this iloc box.
        const size_t minimum_item_bytes = static_cast<size_t>(iloc_version < 2 ? 2u : 4u) +
            static_cast<size_t>(iloc_version == 0 ? 0u : 2u) + 2u +
            static_cast<size_t>(base_offset_size) + 2u;
        if (static_cast<size_t>(item_count) > (iloc_end - reader.position()) / minimum_item_bytes) {
            return false;
        }

        bool found_target = false;
        std::vector<uint32_t> seen_item_ids;
        seen_item_ids.reserve(item_count);
        for (uint32_t i = 0; i < item_count; i++) {
            uint32_t item_id = 0;
            if (iloc_version < 2) {
                uint16_t id16 = 0;
                if (!reader.try_read_be16u(id16)) return false;
                item_id = id16;
            } else {
                if (!reader.try_read_be32u(item_id)) return false;
            }
            if (item_id == 0 || std::find(seen_item_ids.begin(), seen_item_ids.end(), item_id) != seen_item_ids.end()) return false;
            seen_item_ids.push_back(item_id);
            
            uint16_t construction_method = 0;
            if (iloc_version == 1 || iloc_version == 2) {
                if (!reader.try_read_be16u(construction_method)) return false;
                if ((construction_method & 0xFFF0u) != 0 || construction_method > 1) return false;
            }
            uint16_t data_reference_index = 0;
            if (!reader.try_read_be16u(data_reference_index)) return false;
            if (data_reference_index != 0) return false;
            if (reader.position() > iloc_end) return false;
            
            uint64_t base_offset = 0;
            if (base_offset_size > 0) {
                if (!read_uint_local(reader, base_offset_size, base_offset)) return false;
            }
            
            uint16_t extent_count = 0;
            if (!reader.try_read_be16u(extent_count)) return false;
            
            if (item_id == target_item_id && (found_target || extent_count != 1)) return false;
            for (uint16_t j = 0; j < extent_count; j++) {
                if ((iloc_version == 1 || iloc_version == 2) && index_size > 0) {
                    uint64_t ignored = 0;
                    if (!read_uint_local(reader, index_size, ignored)) return false;
                }
                
                uint64_t extent_offset = 0;
                if (offset_size > 0 && !read_uint_local(reader, offset_size, extent_offset)) return false;
                
                uint64_t extent_length = 0;
                if (length_size > 0 && !read_uint_local(reader, length_size, extent_length)) return false;

                const uint64_t owner_base = construction_method == 1 ? idat_body : 0;
                const uint64_t owner_size = construction_method == 1 ? idat_size : data_size;
                if (construction_method == 1 && !has_idat) return false;
                if (base_offset > owner_size || extent_offset > owner_size - base_offset ||
                    extent_length > owner_size - base_offset - extent_offset) return false;
                if (item_id == target_item_id) {
                    if (extent_length == 0 || owner_base > data_size || base_offset > data_size - owner_base ||
                        extent_offset > data_size - owner_base - base_offset ||
                        extent_length > data_size - owner_base - base_offset - extent_offset) return false;
                    *out_offset = owner_base + base_offset + extent_offset;
                    *out_length = extent_length;
                    found_target = true;
                }
            }
            if (reader.position() > iloc_end) return false;
            if (item_id == target_item_id) continue;
        }
        if (out_found) *out_found = found_target;
        return reader.position() == iloc_end;
    }

    locator_result locate_item(const uint8_t* input, size_t input_size, uint32_t wanted_type,
        const char* label, uint64_t* out_offset, uint64_t* out_length, std::string& error,
        uint32_t preferred_item_id) {
        if (!input || !out_offset || !out_length) {
            error = "Invalid locator arguments.";
            return locator_result::malformed;
        }
        std::vector<locator_box> top_boxes;
        if (!parse_children_strict(input, 0, input_size, top_boxes)) {
            error = "Malformed top-level HEIF box region.";
            return locator_result::malformed;
        }
        const locator_box* meta = nullptr;
        for (const auto& box : top_boxes) {
            if (!is_type(box, "meta")) continue;
            if (meta) {
                error = "Duplicate authoritative meta box.";
                return locator_result::malformed;
            }
            meta = &box;
        }
        if (!meta || meta->body_size < 4) {
            error = "Missing or malformed meta box.";
            return locator_result::malformed;
        }
        const size_t meta_end = meta->start + meta->size;
        const uint8_t* meta_body = input + meta->body_start;
        if (meta_body[0] != 0 || meta_body[1] != 0 || meta_body[2] != 0 || meta_body[3] != 0) {
            error = "Unsupported meta FullBox version or flags.";
            return locator_result::malformed;
        }
        std::vector<locator_box> children;
        if (!parse_children_strict(input, meta->body_start + 4, meta_end, children)) {
            error = "Malformed meta child box region.";
            return locator_result::malformed;
        }
        const locator_box* iinf = nullptr;
        const locator_box* iloc = nullptr;
        const locator_box* idat = nullptr;
        const locator_box* pitm = nullptr;
        const locator_box* iref = nullptr;
        for (const auto& box : children) {
            if (is_type(box, "iinf")) {
                if (iinf) { error = "Duplicate authoritative iinf box."; return locator_result::malformed; }
                iinf = &box;
            } else if (is_type(box, "iloc")) {
                if (iloc) { error = "Duplicate authoritative iloc box."; return locator_result::malformed; }
                iloc = &box;
            } else if (is_type(box, "idat")) {
                if (idat) { error = "Duplicate idat box."; return locator_result::malformed; }
                idat = &box;
            } else if (is_type(box, "pitm")) {
                if (pitm) { error = "Duplicate authoritative pitm box."; return locator_result::malformed; }
                pitm = &box;
            } else if (is_type(box, "iref")) {
                if (iref) { error = "Duplicate authoritative iref box."; return locator_result::malformed; }
                iref = &box;
            }
        }
        if (!iinf || !iloc) {
            error = "Missing authoritative iinf or iloc box.";
            return locator_result::malformed;
        }

        std::vector<locator_item> items;
        std::string iinf_failure;
        if (!parse_iinf(input, *iinf, items, &iinf_failure)) {
            error = "Malformed or unsupported iinf/infe structure: " + iinf_failure;
            return locator_result::malformed;
        }
        std::vector<uint32_t> target_item_ids;
        for (const auto& item : items) {
            const bool is_target = wanted_type == 0x6D696D65u
                ? item.type == 0x6D696D65u && item.content_type.rfind("application/rdf+xml", 0) == 0
                : item.type == wanted_type;
            if (is_target) target_item_ids.push_back(item.id);
        }

        if (preferred_item_id != 0 &&
            std::find(target_item_ids.begin(), target_item_ids.end(), preferred_item_id) == target_item_ids.end()) {
            error = std::string("Confirmed absent: requested ") + label + " item is not an XMP item.";
            return locator_result::absent;
        }
        // Apple Exif authority is a one-to-one graph: there must be exactly
        // one Exif item in the validated iinf, and that item must be the one
        // reached through the primary's sole cdsc relation.  Do not select
        // the first owned candidate while silently leaving an extra,
        // unowned/shadow Exif item in the file.
        if (wanted_type == 0x45786966u && target_item_ids.size() > 1) {
            error = "Ambiguous authoritative graph: multiple Exif items.";
            return locator_result::malformed;
        }
        uint32_t target_item_id = preferred_item_id != 0
            ? preferred_item_id
            : (target_item_ids.empty() ? 0 : target_item_ids.front());
        // The pitm -> cdsc owner relation is an Apple Exif authority rule.
        // Do not apply it to the generic XMP locator: Google Motion Photo
        // HEIFs may contain multiple RDF/XMP items whose ownership is
        // described by their own metadata and which were accepted by the
        // pre-owner-graph locator.  Treating those items as Apple Exif would
        // make an otherwise valid Google candidate disappear as NonLive.
        const bool requires_primary_cdsc = wanted_type == 0x45786966u;
        if (requires_primary_cdsc && !target_item_ids.empty()) {
            if (!pitm || !iref || pitm->body_size < 6 || iref->body_size < 4) {
                error = std::string("Ambiguous authoritative graph: multiple ") + label + " items.";
                return locator_result::malformed;
            }

            const uint8_t pitm_version = input[pitm->body_start];
            if (input[pitm->body_start + 1] || input[pitm->body_start + 2] || input[pitm->body_start + 3] ||
                pitm_version > 1 || (pitm_version == 1 && pitm->body_size < 8)) {
                error = "Malformed authoritative pitm box.";
                return locator_result::malformed;
            }
            const uint32_t primary_item_id = pitm_version == 0
                ? read_be16u(input + pitm->body_start + 4)
                : read_be32u(input + pitm->body_start + 4);

            const uint8_t iref_version = input[iref->body_start];
            if (iref_version > 1 || input[iref->body_start + 1] ||
                input[iref->body_start + 2] || input[iref->body_start + 3]) {
                error = "Malformed authoritative iref box.";
                return locator_result::malformed;
            }
            std::vector<locator_box> references;
            if (!parse_children_strict(input, iref->body_start + 4, iref->start + iref->size, references)) {
                error = "Malformed authoritative iref children.";
                return locator_result::malformed;
            }

            std::vector<uint32_t> primary_owned_candidates;
            for (const auto& reference : references) {
                if (!is_type(reference, "cdsc")) continue;
                size_t rp = reference.body_start;
                const size_t reference_end = reference.start + reference.size;
                uint32_t from_item_id = 0;
                if (iref_version == 0) {
                    if (rp + 4 > reference_end) { error = "Malformed HEIF cdsc reference."; return locator_result::malformed; }
                    from_item_id = read_be16u(input + rp); rp += 2;
                } else {
                    if (rp + 6 > reference_end) { error = "Malformed HEIF cdsc reference."; return locator_result::malformed; }
                    from_item_id = read_be32u(input + rp); rp += 4;
                }
                const uint16_t reference_count = read_be16u(input + rp); rp += 2;
                if (reference_count == 0) { error = "Malformed empty HEIF cdsc reference."; return locator_result::malformed; }
                bool describes_primary = false;
                std::vector<uint32_t> reference_targets;
                for (uint16_t index = 0; index < reference_count; ++index) {
                    uint32_t to_item_id = 0;
                    if (iref_version == 0) {
                        if (rp + 2 > reference_end) { error = "Truncated HEIF cdsc reference."; return locator_result::malformed; }
                        to_item_id = read_be16u(input + rp); rp += 2;
                    } else {
                        if (rp + 4 > reference_end) { error = "Truncated HEIF cdsc reference."; return locator_result::malformed; }
                        to_item_id = read_be32u(input + rp); rp += 4;
                    }
                    if (std::find(reference_targets.begin(), reference_targets.end(), to_item_id) != reference_targets.end()) {
                        error = "Duplicate HEIF cdsc target in authoritative iref.";
                        return locator_result::malformed;
                    }
                    reference_targets.push_back(to_item_id);
                    if (std::find_if(items.begin(), items.end(), [&](const locator_item& item) { return item.id == to_item_id; }) == items.end() ||
                        std::find_if(items.begin(), items.end(), [&](const locator_item& item) { return item.id == from_item_id; }) == items.end() ||
                        to_item_id == from_item_id) {
                        error = "HEIF cdsc relation references an unknown or identical item.";
                        return locator_result::malformed;
                    }
                    describes_primary = describes_primary || to_item_id == primary_item_id;
                }
                if (rp != reference_end) { error = "HEIF cdsc reference has trailing bytes."; return locator_result::malformed; }
                if (describes_primary &&
                    std::find(target_item_ids.begin(), target_item_ids.end(), from_item_id) != target_item_ids.end()) {
                    if (reference_count != 1) {
                        error = "Ambiguous HEIF cdsc relation for the primary item.";
                        return locator_result::malformed;
                    }
                    if (std::find(primary_owned_candidates.begin(), primary_owned_candidates.end(), from_item_id) != primary_owned_candidates.end()) {
                        error = "Duplicate HEIF cdsc relation to the primary item.";
                        return locator_result::malformed;
                    }
                    primary_owned_candidates.push_back(from_item_id);
                }
            }
            if (primary_owned_candidates.size() != 1) {
                error = std::string("Ambiguous authoritative graph: ") + label +
                    " does not have exactly one cdsc owner relation to pitm.";
                return locator_result::malformed;
            }
            target_item_id = primary_owned_candidates.front();
        }

        binary_reader reader(input, input_size);
        const uint64_t idat_body = idat ? static_cast<uint64_t>(idat->body_start) : 0;
        const uint64_t idat_size = idat ? static_cast<uint64_t>(idat->body_size) : 0;
        bool found_location = false;
        if (!parse_iloc_for_item(reader, iloc->body_start, iloc->start + iloc->size,
            target_item_id, input_size, idat_body, idat_size, idat != nullptr,
            out_offset, out_length, &found_location)) {
            error = "Malformed or unsupported iloc structure.";
            return locator_result::malformed;
        }
        if (target_item_id == 0) {
            error = std::string("Confirmed absent: no ") + label + " item in validated iinf.";
            return locator_result::absent;
        }
        if (!found_location) {
            error = std::string("Malformed authoritative graph: ") + label + " item has no iloc entry.";
            return locator_result::malformed;
        }
        return locator_result::present;
    }




    std::string item_type_string(uint32_t type) {
        std::string value(4, '\0');
        value[0] = static_cast<char>((type >> 24) & 0xFFu);
        value[1] = static_cast<char>((type >> 16) & 0xFFu);
        value[2] = static_cast<char>((type >> 8) & 0xFFu);
        value[3] = static_cast<char>(type & 0xFFu);
        return value;
    }

    const heif_item_location* find_location(
        const std::vector<heif_item_location>& locations, uint32_t id) {
        const auto it = std::find_if(locations.begin(), locations.end(),
            [id](const heif_item_location& value) { return value.id == id; });
        return it == locations.end() ? nullptr : &*it;
    }

    const locator_item* find_item(const std::vector<locator_item>& items, uint32_t id) {
        const auto it = std::find_if(items.begin(), items.end(),
            [id](const locator_item& value) { return value.id == id; });
        return it == items.end() ? nullptr : &*it;
    }

    bool is_supported_derived_type(uint32_t type) noexcept {
        return type == 0x67726964u /* grid */ || type == 0x746D6170u /* tmap */;
    }
} // namespace lpb::containers::heif_detail
