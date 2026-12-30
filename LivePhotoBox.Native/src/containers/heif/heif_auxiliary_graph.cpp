#include "containers/heif/heif_graph_internal.h"
#include <unordered_set>

using namespace lpb;
using lpb::containers::heif_graph_error;

using namespace lpb::containers::heif_detail;

namespace lpb::containers {
namespace {
thread_local uint32_t g_last_heif_graph_subcode = LPB_INSPECTION_SUBCODE_NONE;

bool is_heif_gainmap_relationship(std::string_view relationship) noexcept {
    return relationship == "urn:com:apple:photo:2020:aux:hdrgainmap" ||
           relationship == "urn:com:samsung:photo:2024:aux:hdrgainmap" ||
           relationship == "urn:com:photo:aux:hdrgainmap";
}
} // namespace

uint32_t last_heif_graph_subcode() noexcept {
    return g_last_heif_graph_subcode;
}

void set_last_heif_graph_subcode(uint32_t subcode) noexcept {
    g_last_heif_graph_subcode = subcode;
}
} // namespace lpb::containers

namespace lpb::containers::heif_detail {
    bool parse_auxiliary_graph(const uint8_t* input, size_t input_size,
        std::vector<lpb_auxiliary_item_facts>& output, std::string& error, heif_graph_error& failure) {
        lpb::containers::set_last_heif_graph_subcode(LPB_INSPECTION_SUBCODE_NONE);
        failure = heif_graph_error::malformed;
        output.clear();
        std::vector<locator_box> top;
        if (!parse_children_strict(input, 0, input_size, top)) {
            error = "Malformed HEIF top-level box region.";
            return false;
        }

        const locator_box* meta = nullptr;
        for (const auto& box : top) {
            if (!is_type(box, "meta")) continue;
            if (meta != nullptr) {
                lpb::containers::set_last_heif_graph_subcode(LPB_INSPECTION_SUBCODE_HEIF_DUP_META);
                failure = heif_graph_error::duplicate_identity;
                error = "Duplicate HEIF meta box.";
                return false;
            }
            meta = &box;
        }
        if (meta == nullptr || meta->body_size < 4) {
            error = "Missing HEIF meta box.";
            return false;
        }
        if (input[meta->body_start] != 0 || input[meta->body_start + 1] != 0 ||
            input[meta->body_start + 2] != 0 || input[meta->body_start + 3] != 0) {
            failure = heif_graph_error::unsupported_layout; error = "Unsupported HEIF meta version or flags.";
            return false;
        }

        std::vector<locator_box> children;
        if (!parse_children_strict(input, meta->body_start + 4, meta->start + meta->size, children)) {
            error = "Malformed HEIF meta children.";
            return false;
        }
        const locator_box *pitm = nullptr, *iinf = nullptr, *iloc = nullptr,
            *iref = nullptr, *idat = nullptr, *iprp = nullptr;
        for (const auto& box : children) {
            const locator_box** slot =
                is_type(box, "pitm") ? &pitm :
                is_type(box, "iinf") ? &iinf :
                is_type(box, "iloc") ? &iloc :
                is_type(box, "iref") ? &iref :
                is_type(box, "idat") ? &idat :
                is_type(box, "iprp") ? &iprp : nullptr;
            if (slot != nullptr) {
                if (*slot != nullptr) {
                    lpb::containers::set_last_heif_graph_subcode(LPB_INSPECTION_SUBCODE_HEIF_DUP_META_CHILD);
                    failure = heif_graph_error::duplicate_identity;
                    error = "Duplicate HEIF authoritative child box.";
                    return false;
                }
                *slot = &box;
            }
        }
        if (pitm == nullptr || iinf == nullptr || iloc == nullptr || pitm->body_size < 6) {
            error = "HEIF primary/item location graph is incomplete.";
            return false;
        }

        const uint8_t pitm_version = input[pitm->body_start];
        if (pitm_version > 1 || input[pitm->body_start + 1] != 0 ||
            input[pitm->body_start + 2] != 0 || input[pitm->body_start + 3] != 0) {
            error = "Malformed HEIF pitm box.";
            return false;
        }
        uint32_t primary_id = 0;
        if (pitm_version == 0) {
            primary_id = read_be16u(input + pitm->body_start + 4);
        } else {
            if (pitm->body_size < 8) { error = "Malformed HEIF pitm item id."; return false; }
            primary_id = read_be32u(input + pitm->body_start + 4);
        }

        std::vector<locator_item> items;
        std::string iinf_error;
        if (!parse_iinf(input, *iinf, items, &iinf_error, &failure)) {
            error = "Malformed HEIF iinf: " + iinf_error;
            return false;
        }
        if (find_item(items, primary_id) == nullptr) {
            error = "HEIF pitm references an unknown item.";
            return false;
        }

        std::vector<auxiliary_property> auxiliary_properties;
        if (iprp != nullptr && !parse_heif_auxiliary_properties(
            input, *iprp, items, auxiliary_properties, error, failure)) {
            return false;
        }

        binary_reader reader(input, iloc->start + iloc->size);
        if (iloc->body_size < 8 || !reader.try_seek(iloc->body_start)) {
            error = "Malformed HEIF iloc header.";
            return false;
        }
        uint8_t version = 0, flags0 = 0, flags1 = 0, flags2 = 0, byte1 = 0, byte2 = 0;
        if (!reader.try_read_u8(version) || !reader.try_read_u8(flags0) ||
            !reader.try_read_u8(flags1) || !reader.try_read_u8(flags2) ||
            !reader.try_read_u8(byte1) || !reader.try_read_u8(byte2) ||
            version > 2 || flags0 != 0 || flags1 != 0 || flags2 != 0) {
            error = "Malformed HEIF iloc header.";
            return false;
        }
        const uint8_t offset_size = static_cast<uint8_t>((byte1 >> 4) & 0x0F);
        const uint8_t length_size = static_cast<uint8_t>(byte1 & 0x0F);
        const uint8_t base_size = static_cast<uint8_t>((byte2 >> 4) & 0x0F);
        const uint8_t index_size = version == 0 ? 0 : static_cast<uint8_t>(byte2 & 0x0F);
        const auto valid_field_size = [](uint8_t value) noexcept {
            return value == 0 || value == 4 || value == 8;
        };
        if (!valid_field_size(offset_size) || !valid_field_size(length_size) ||
            !valid_field_size(base_size) || !valid_field_size(index_size)) {
            failure = heif_graph_error::unsupported_layout; error = "Unsupported HEIF iloc field size.";
            return false;
        }

        uint32_t item_count = 0;
        if (version < 2) {
            uint16_t count16 = 0;
            if (!reader.try_read_be16u(count16)) { error = "Malformed HEIF iloc item count."; return false; }
            item_count = count16;
        } else if (!reader.try_read_be32u(item_count)) {
            error = "Malformed HEIF iloc item count.";
            return false;
        }

        // Bound allocation by entries that can physically fit in this iloc.
        const size_t minimum_item_bytes = (version < 2 ? 2u : 4u) +
            (version == 0 ? 0u : 2u) + 2u + base_size + 2u +
            index_size + offset_size + length_size;
        if (item_count > reader.remaining() / minimum_item_bytes) {
            error = "Truncated HEIF iloc item table.";
            return false;
        }
        std::vector<heif_item_location> locations;
        locations.reserve(item_count);
        std::set<uint32_t> located_ids;
        std::vector<heif_extent> all_extents;
        for (uint32_t index = 0; index < item_count; ++index) {
            uint32_t item_id = 0;
            if (version < 2) {
                uint16_t id16 = 0;
                if (!reader.try_read_be16u(id16)) { error = "Truncated HEIF iloc item id."; return false; }
                item_id = id16;
            } else if (!reader.try_read_be32u(item_id)) {
                error = "Truncated HEIF iloc item id.";
                return false;
            }
            if (item_id == 0 || find_item(items, item_id) == nullptr) {
                failure = heif_graph_error::missing_reference;
                error = "HEIF iloc references an unknown item.";
                return false;
            }
            if (!located_ids.insert(item_id).second) {
                lpb::containers::set_last_heif_graph_subcode(LPB_INSPECTION_SUBCODE_HEIF_DUP_ILOC_ID);
                failure = heif_graph_error::duplicate_identity;
                error = "Duplicate HEIF iloc item.";
                return false;
            }

            uint16_t construction_method = 0;
            if (version != 0) {
                if (!reader.try_read_be16u(construction_method)) {
                    error = "Truncated HEIF iloc construction method."; return false;
                }
                if (construction_method > 1) {
                    failure = heif_graph_error::unsupported_layout; error = "Unsupported HEIF iloc construction method.";
                    return false;
                }
            }
            uint16_t data_reference_index = 0;
            if (!reader.try_read_be16u(data_reference_index)) {
                error = "Truncated HEIF iloc data reference."; return false;
            }
            if (data_reference_index != 0) {
                failure = heif_graph_error::unsupported_layout; error = "Unsupported HEIF iloc data reference.";
                return false;
            }
            uint64_t base_offset = 0;
            if (base_size != 0 && !read_uint_local(reader, base_size, base_offset)) {
                error = "Truncated HEIF iloc base offset.";
                return false;
            }
            uint16_t extent_count = 0;
            if (!reader.try_read_be16u(extent_count) || extent_count == 0) {
                error = "HEIF iloc item has no extents.";
                return false;
            }

            const uint64_t owner_base = construction_method == 1
                ? (idat == nullptr ? 0 : static_cast<uint64_t>(idat->body_start)) : 0;
            const uint64_t owner_size = construction_method == 1
                ? (idat == nullptr ? 0 : static_cast<uint64_t>(idat->body_size))
                : static_cast<uint64_t>(input_size);
            if (construction_method == 1 && idat == nullptr) {
                error = "HEIF iloc construction method 1 has no idat owner.";
                return false;
            }
            if (base_offset > owner_size) {
                error = "HEIF iloc extent owner is invalid.";
                return false;
            }

            heif_item_location location;
            location.id = item_id;
            const locator_item* item = find_item(items, item_id);
            location.type = item->type;
            location.content_type = item->content_type;
            uint64_t total_length = 0;
            for (uint16_t extent_index = 0; extent_index < extent_count; ++extent_index) {
                uint64_t ignored_index = 0, extent_offset = 0, extent_length = 0;
                if (version != 0 && index_size != 0 &&
                    !read_uint_local(reader, index_size, ignored_index)) {
                    error = "Truncated HEIF iloc extent index.";
                    return false;
                }
                if (offset_size != 0 && !read_uint_local(reader, offset_size, extent_offset)) {
                    error = "Truncated HEIF iloc extent offset.";
                    return false;
                }
                if (length_size != 0 && !read_uint_local(reader, length_size, extent_length)) {
                    error = "Truncated HEIF iloc extent length.";
                    return false;
                }
                if (extent_length == 0 || extent_offset > owner_size - base_offset ||
                    extent_length > owner_size - base_offset - extent_offset) {
                    error = "HEIF iloc extent is empty or out of bounds.";
                    return false;
                }
                const uint64_t absolute = owner_base + base_offset + extent_offset;
                if (absolute > input_size || extent_length > input_size - absolute) {
                    error = "HEIF iloc absolute extent is out of bounds.";
                    return false;
                }
                location.extents.push_back({ absolute, extent_length });
                all_extents.push_back({ absolute, extent_length });
                if (total_length > std::numeric_limits<uint64_t>::max() - extent_length) {
                    error = "HEIF iloc extent length overflow.";
                    return false;
                }
                total_length += extent_length;
            }
            if (location.extents.size() == 1) {
                location.contiguous = location.extents.front();
            } else {
                const heif_extent first = location.extents.front();
                uint64_t expected = first.offset;
                for (const heif_extent extent : location.extents) {
                    if (extent.offset != expected || expected > std::numeric_limits<uint64_t>::max() - extent.length) {
                        error = "HEIF iloc multi-extent item is non-contiguous.";
                        return false;
                    }
                    expected += extent.length;
                }
                location.contiguous = { first.offset, total_length };
            }
            locations.push_back(std::move(location));
        }
        if (reader.position() != iloc->start + iloc->size) {
            error = "HEIF iloc has trailing bytes.";
            return false;
        }
        if (find_location(locations, primary_id) == nullptr) {
            error = "HEIF primary item has no valid iloc extent.";
            return false;
        }

        std::sort(all_extents.begin(), all_extents.end(),
            [](const heif_extent& left, const heif_extent& right) {
                return left.offset < right.offset;
            });
        for (size_t i = 1; i < all_extents.size(); ++i) {
            const uint64_t previous_end = all_extents[i - 1].offset + all_extents[i - 1].length;
            if (all_extents[i].offset < previous_end) {
                error = "HEIF iloc extents overlap.";
                return false;
            }
        }

        std::vector<heif_reference> references;
        if (iref != nullptr) {
            if (iref->body_size < 4) { error = "Malformed HEIF iref box."; return false; }
            const uint8_t reference_version = input[iref->body_start];
            if (reference_version > 1 || input[iref->body_start + 1] != 0 ||
                input[iref->body_start + 2] != 0 || input[iref->body_start + 3] != 0) {
                failure = heif_graph_error::unsupported_layout; error = "Unsupported HEIF iref version or flags.";
                return false;
            }
            std::vector<locator_box> reference_boxes;
            if (!parse_children_strict(input, iref->body_start + 4, iref->start + iref->size, reference_boxes)) {
                error = "Malformed HEIF iref children.";
                return false;
            }
            for (const locator_box& reference_box : reference_boxes) {
                if (!is_type(reference_box, "dimg") && !is_type(reference_box, "auxl") &&
                    !is_type(reference_box, "thmb") && !is_type(reference_box, "cdsc")) {
                    // Tolerate standard/vendor HEIF relationship boxes (e.g. iOS 17/18 prem/base/exbl/tbas/vdep/crtt).
                    continue;
                }
                size_t position = reference_box.body_start;
                const size_t end = reference_box.start + reference_box.size;
                const size_t id_width = reference_version == 0 ? 2 : 4;
                if (position + id_width + 2 > end) {
                    error = "Truncated HEIF relationship reference.";
                    return false;
                }
                auto read_id = [&](uint32_t& value) {
                    if (position + id_width > end) return false;
                    value = id_width == 2 ? read_be16u(input + position) : read_be32u(input + position);
                    position += id_width;
                    return true;
                };
                heif_reference reference;
                reference.type.assign(reference_box.type, 4);
                if (!read_id(reference.from)) { error = "Truncated HEIF relationship source."; return false; }
                uint16_t count = read_be16u(input + position);
                position += 2;
                const locator_item* from_item = find_item(items, reference.from);
                if (count == 0 || from_item == nullptr) {
                    error = "HEIF relationship has an unknown or empty source.";
                    return false;
                }
                const bool is_grid_dimg = reference.type == "dimg" && from_item->type == 0x67726964u;
                std::set<uint32_t> relation_targets;
                for (uint16_t i = 0; i < count; ++i) {
                    uint32_t target = 0;
                    if (!read_id(target)) { error = "Truncated HEIF relationship target."; return false; }
                    if (find_item(items, target) == nullptr || target == reference.from) {
                        error = "HEIF relationship references a missing or identical item.";
                        return false;
                    }
                    if (!relation_targets.insert(target).second) {
                        if (is_grid_dimg) {
                            // ISO/IEC 23008-12 §6.6.2.3.1 permits repeated tile IDs inside grid dimg.
                            continue;
                        }
                        lpb::containers::set_last_heif_graph_subcode(LPB_INSPECTION_SUBCODE_HEIF_DUP_IREF_TARGET);
                        failure = heif_graph_error::duplicate_identity;
                        error = "Duplicate HEIF relationship dependency edge.";
                        return false;
                    }
                    reference.targets.push_back(target);
                }
                if (position != end) {
                    error = "HEIF relationship has trailing bytes.";
                    return false;
                }
                references.push_back(std::move(reference));
            }
        }

        std::map<uint32_t, std::vector<uint32_t>> dimg_dependencies;
        std::map<uint32_t, std::vector<uint32_t>> primary_auxiliary_owners;
        std::set<uint32_t> primary_owned_auxiliary;
        std::set<uint32_t> tmap_gainmap_items;
        bool saw_primary_gainmap = false;
        for (const heif_reference& reference : references) {
            const locator_item* source_item = find_item(items, reference.from);
            if (reference.type == "dimg") {
                if (source_item == nullptr || !is_supported_derived_type(source_item->type)) {
                    failure = heif_graph_error::unsupported_layout; error = "Unsupported HEIF derived item type in dimg relationship.";
                    return false;
                }
                if (!dimg_dependencies.emplace(reference.from, reference.targets).second) {
                    lpb::containers::set_last_heif_graph_subcode(LPB_INSPECTION_SUBCODE_HEIF_DUP_DIMG_SOURCE);
                    failure = heif_graph_error::duplicate_identity;
                    error = "Shadow HEIF dimg relationship for derived item.";
                    return false;
                }
            } else if (reference.type == "auxl") {
                uint32_t auxiliary_id = 0;
                const bool targets_primary = std::find(
                    reference.targets.begin(), reference.targets.end(), primary_id) != reference.targets.end();
                if (reference.from == primary_id) {
                    lpb::containers::set_last_heif_graph_subcode(LPB_INSPECTION_SUBCODE_HEIF_AUXL_MULTI_TARGET);
                    failure = heif_graph_error::duplicate_identity;
                    error = "Shadow or ambiguous HEIF auxiliary relationship from primary.";
                    return false;
                }
                if (targets_primary) {
                    // ISO/IEC 23008-12 §6.5.8 permits an auxiliary item to reference multiple master/derived items.
                    auxiliary_id = reference.from;
                }
                if (auxiliary_id != 0) {
                    if (!primary_owned_auxiliary.insert(auxiliary_id).second) {
                        lpb::containers::set_last_heif_graph_subcode(LPB_INSPECTION_SUBCODE_HEIF_AUXL_DUP_ITEM);
                        failure = heif_graph_error::duplicate_identity;
                        error = "Shadow HEIF auxiliary relationship has multiple primary owners.";
                        return false;
                    }
                    const auto property = std::find_if(auxiliary_properties.begin(), auxiliary_properties.end(),
                        [auxiliary_id](const auxiliary_property& value) { return value.item_id == auxiliary_id; });
                    const std::string relationship = property == auxiliary_properties.end()
                        ? "auxl" : property->type;
                    if (lpb::containers::is_heif_gainmap_relationship(relationship)) {
                        if (saw_primary_gainmap) {
                            lpb::containers::set_last_heif_graph_subcode(LPB_INSPECTION_SUBCODE_HEIF_AUXL_DUP_REL_TYPE);
                            failure = heif_graph_error::duplicate_identity;
                            error = "Shadow HEIF GainMap auxiliary relationship is not unique.";
                            return false;
                        }
                        saw_primary_gainmap = true;
                    }
                    primary_auxiliary_owners[auxiliary_id].push_back(primary_id);
                }
            }
        }

        // ISO/IEC 21496-1 HEIF derived tone-map ('tmap') items bind
        // dimg(tmap_id -> [primary_id, gainmap_id]) with optional grpl/altr.
        // Deduplicate cleanly when a file (e.g. Samsung HEIC or dual-compat output)
        // carries BOTH auxl+auxC AND tmap pointing to the same gainmap_id.
        for (const auto& [derived_id, targets] : dimg_dependencies) {
            const locator_item* derived_item = find_item(items, derived_id);
            if (derived_item == nullptr || derived_item->type != 0x746D6170u /* 'tmap' */ ||
                derived_id == primary_id || targets.size() != 2 || targets[0] != primary_id) {
                continue;
            }
            const uint32_t gainmap_id = targets[1];
            if (gainmap_id == primary_id || find_item(items, gainmap_id) == nullptr ||
                find_location(locations, gainmap_id) == nullptr ||
                find_location(locations, derived_id) == nullptr) {
                continue;
            }
            if (primary_owned_auxiliary.count(gainmap_id) != 0) {
                const auto property = std::find_if(auxiliary_properties.begin(), auxiliary_properties.end(),
                    [gainmap_id](const auxiliary_property& value) { return value.item_id == gainmap_id; });
                const std::string relationship = property == auxiliary_properties.end()
                    ? "auxl" : property->type;
                if (!lpb::containers::is_heif_gainmap_relationship(relationship)) {
                    if (saw_primary_gainmap) {
                        lpb::containers::set_last_heif_graph_subcode(LPB_INSPECTION_SUBCODE_HEIF_AUXL_DUP_REL_TYPE);
                        failure = heif_graph_error::duplicate_identity;
                        error = "Shadow HEIF GainMap auxiliary relationship is not unique.";
                        return false;
                    }
                    saw_primary_gainmap = true;
                    tmap_gainmap_items.insert(gainmap_id);
                }
            } else {
                if (saw_primary_gainmap) {
                    lpb::containers::set_last_heif_graph_subcode(LPB_INSPECTION_SUBCODE_HEIF_AUXL_DUP_REL_TYPE);
                    failure = heif_graph_error::duplicate_identity;
                    error = "Shadow HEIF GainMap auxiliary relationship is not unique.";
                    return false;
                }
                saw_primary_gainmap = true;
                primary_owned_auxiliary.insert(gainmap_id);
                tmap_gainmap_items.insert(gainmap_id);
                primary_auxiliary_owners[gainmap_id].push_back(primary_id);
            }
        }

        std::map<uint32_t, uint8_t> visit_state;
        std::map<uint32_t, std::vector<uint32_t>> transitive_dependencies;
        std::function<bool(uint32_t, size_t)> visit = [&](uint32_t item_id, size_t depth) {
            uint8_t& state = visit_state[item_id];
            if (state == 1) {
                lpb::containers::set_last_heif_graph_subcode(LPB_INSPECTION_SUBCODE_HEIF_DIMG_CYCLE);
                failure = heif_graph_error::reference_cycle;
                error = "HEIF dimg dependency cycle detected.";
                return false;
            }
            if (state == 2) return true;
            if (depth > LPB_HEIF_MAX_DEPENDENCIES) {
                failure = heif_graph_error::capacity_exceeded;
                error = "HEIF dependency depth exceeds the supported capacity.";
                return false;
            }
            state = 1;
            const locator_item* item = find_item(items, item_id);
            if (item == nullptr || find_location(locations, item_id) == nullptr) {
                error = "HEIF dimg dependency references a missing tile/item.";
                return false;
            }
            const auto dependency_it = dimg_dependencies.find(item_id);
            if (dependency_it != dimg_dependencies.end()) {
                if (!is_supported_derived_type(item->type)) {
                    failure = heif_graph_error::unsupported_layout; error = "Unsupported HEIF derived item type.";
                    return false;
                }
                auto& flattened = transitive_dependencies[item_id];
                const bool is_aux_item = primary_owned_auxiliary.count(item_id) != 0;
                const size_t dep_cap = is_aux_item ? LPB_HEIF_MAX_DEPENDENCIES : 4096U;
                std::unordered_set<uint32_t> seen_deps;
                for (uint32_t dependency_id : dependency_it->second) {
                    if (!visit(dependency_id, depth + 1)) return false;
                    if (seen_deps.insert(dependency_id).second) {
                        if (flattened.size() >= dep_cap) {
                            failure = heif_graph_error::capacity_exceeded; error = "HEIF derived dependency graph exceeds the supported capacity.";
                            return false;
                        }
                        flattened.push_back(dependency_id);
                    }
                    const auto child_it = transitive_dependencies.find(dependency_id);
                    if (child_it != transitive_dependencies.end()) {
                        for (uint32_t nested_id : child_it->second) {
                            if (seen_deps.insert(nested_id).second) {
                                if (flattened.size() >= dep_cap) {
                                    failure = heif_graph_error::capacity_exceeded; error = "HEIF derived dependency graph exceeds the supported capacity.";
                                    return false;
                                }
                                flattened.push_back(nested_id);
                            }
                        }
                    }
                }
            }
            state = 2;
            return true;
        };

        for (const auto& dependency : dimg_dependencies) {
            if (!visit(dependency.first, 0)) return false;
        }

        for (uint32_t auxiliary_id : primary_owned_auxiliary) {
            const locator_item* item = find_item(items, auxiliary_id);
            const heif_item_location* location = find_location(locations, auxiliary_id);
            if (item == nullptr || location == nullptr) {
                error = "HEIF auxiliary item has a missing iloc range.";
                return false;
            }
            const auto dependency_it = dimg_dependencies.find(auxiliary_id);
            const std::vector<uint32_t>* dependencies = dependency_it == dimg_dependencies.end()
                ? nullptr : &dependency_it->second;
            const auto property = std::find_if(auxiliary_properties.begin(), auxiliary_properties.end(),
                [auxiliary_id](const auxiliary_property& value) { return value.item_id == auxiliary_id; });
            const std::string relationship =
                (property != auxiliary_properties.end() && lpb::containers::is_heif_gainmap_relationship(property->type))
                    ? property->type
                    : (tmap_gainmap_items.count(auxiliary_id) != 0
                        ? std::string("urn:com:photo:aux:hdrgainmap")
                        : (property == auxiliary_properties.end() ? std::string("auxl") : property->type));
            if (relationship.size() >= sizeof(lpb_auxiliary_item_facts::relationship)) {
                failure = heif_graph_error::capacity_exceeded; error = "HEIF auxiliary relationship exceeds the source-facts ABI capacity.";
                return false;
            }
            lpb_auxiliary_item_facts facts{};
            facts.struct_size = sizeof(facts);
            facts.is_present = 1;
            facts.container = LPB_IMAGE_CONTAINER_HEIC;
            facts.representation = LPB_AUX_REPRESENTATION_EMBEDDED;
            facts.ownership = LPB_AUX_OWNER_PRIMARY;
            facts.item_id = auxiliary_id;
            facts.file_range = { location->contiguous.offset, location->contiguous.length };
            facts.codec = item->type == 0x6D696D65u && item->content_type.find("jpeg") != std::string::npos
                ? LPB_AUX_CODEC_JPEG : LPB_AUX_CODEC_HEVC;
            facts.source_index = 0;
            lpb::crypto::sha256_buffer(input + static_cast<size_t>(location->contiguous.offset),
                static_cast<size_t>(location->contiguous.length), facts.sha256);
            const std::string item_type = item_type_string(item->type);
            const std::string stable_identity = "heif:item:" + std::to_string(auxiliary_id);
            copy_fixed_string(facts.item_type, item_type);
            copy_fixed_string(facts.stable_identity, stable_identity);
            copy_fixed_string(facts.owner_identity, "primary:0");
            copy_fixed_string(facts.relationship, relationship);
            copy_fixed_string(facts.semantic,
                relationship == "urn:com:apple:photo:2020:aux:hdrgainmap" ||
                relationship == "urn:com:samsung:photo:2024:aux:hdrgainmap" ||
                relationship == "urn:com:photo:aux:hdrgainmap" ? "GainMap" : "Auxiliary");
            facts.graph_flags = LPB_HEIF_GRAPH_COMPLETE;
            if (dependencies != nullptr) {
                facts.graph_flags |= LPB_HEIF_GRAPH_DERIVED | LPB_HEIF_GRAPH_SUPPORTED_DERIVED;
                facts.dependency_count = static_cast<uint32_t>(dependencies->size());
                for (size_t i = 0; i < dependencies->size(); ++i) {
                    const heif_item_location* dependency_location = find_location(locations, (*dependencies)[i]);
                    const locator_item* dependency_item = find_item(items, (*dependencies)[i]);
                    if (dependency_location == nullptr || dependency_item == nullptr) {
                        error = "HEIF dimg dependency references a missing tile/item.";
                        return false;
                    }
                    facts.dependency_item_ids[i] = (*dependencies)[i];
                    facts.dependency_offsets[i] = dependency_location->contiguous.offset;
                    facts.dependency_lengths[i] = dependency_location->contiguous.length;
                    copy_fixed_string(facts.dependency_item_types[i], item_type_string(dependency_item->type));
                }
            }
            output.push_back(facts);
            if (output.size() > 8) {
                failure = heif_graph_error::capacity_exceeded; error = "HEIF auxiliary item count exceeds the source-facts ABI capacity.";
                return false;
            }
        }
        failure = heif_graph_error::none;
        return true;
    }
} // namespace lpb::containers::heif_detail

namespace lpb::containers {
lpb_inspection_failure_category inspection_category(heif_graph_error error) noexcept {
    switch (error) {
    case heif_graph_error::none: return LPB_INSPECTION_FAILURE_NONE;
    case heif_graph_error::duplicate_identity:
    case heif_graph_error::reference_cycle: return LPB_INSPECTION_FAILURE_AMBIGUOUS;
    case heif_graph_error::unsupported_layout:
    case heif_graph_error::capacity_exceeded: return LPB_INSPECTION_FAILURE_UNSUPPORTED;
    default: return LPB_INSPECTION_FAILURE_MALFORMED;
    }
}

bool observe_heif_tmap_gainmap(std::span<const uint8_t> input,
    heif_tmap_gainmap_info& out, std::string& error) noexcept {
    out = {};
    error.clear();
    if (input.empty()) return true;
    try {
        std::vector<locator_box> top;
        if (!parse_children_strict(input.data(), 0, input.size(), top)) {
            error = "Malformed HEIF top-level box region.";
            return false;
        }
        bool has_ftyp_tmap = false;
        const locator_box* meta = nullptr;
        for (const auto& box : top) {
            if (is_type(box, "ftyp") && box.body_size >= 8) {
                if (std::memcmp(input.data() + box.body_start, "tmap", 4) == 0) has_ftyp_tmap = true;
                for (size_t off = box.body_start + 8; off + 4 <= box.start + box.size; off += 4) {
                    if (std::memcmp(input.data() + off, "tmap", 4) == 0) has_ftyp_tmap = true;
                }
            }
            if (is_type(box, "meta")) {
                if (meta) { error = "Duplicate HEIF meta box."; return false; }
                meta = &box;
            }
        }
        if (!meta || meta->body_size < 4) return true;
        std::vector<locator_box> children;
        if (!parse_children_strict(input.data(), meta->body_start + 4, meta->start + meta->size, children)) {
            error = "Malformed HEIF meta children.";
            return false;
        }
        const locator_box *pitm = nullptr, *iinf = nullptr, *iloc = nullptr, *iref = nullptr, *idat = nullptr, *grpl = nullptr;
        for (const auto& box : children) {
            if (is_type(box, "pitm")) pitm = &box;
            else if (is_type(box, "iinf")) iinf = &box;
            else if (is_type(box, "iloc")) iloc = &box;
            else if (is_type(box, "iref")) iref = &box;
            else if (is_type(box, "idat")) idat = &box;
            else if (is_type(box, "grpl")) grpl = &box;
        }
        if (!pitm || !iinf || !iloc || !iref || pitm->body_size < 6 || iref->body_size < 4) return true;
        const uint8_t pitm_ver = input[pitm->body_start];
        if (pitm_ver > 1 || (pitm_ver == 1 && pitm->body_size < 8)) {
            error = "Malformed HEIF pitm box.";
            return false;
        }
        const uint32_t primary_id = pitm_ver == 0
            ? read_be16u(input.data() + pitm->body_start + 4)
            : read_be32u(input.data() + pitm->body_start + 4);

        std::vector<locator_item> items;
        if (!parse_iinf(input.data(), *iinf, items, &error)) return false;

        const uint8_t iref_ver = input[iref->body_start];
        if (iref_ver > 1) { error = "Unsupported HEIF iref version."; return false; }
        std::vector<locator_box> refs;
        if (!parse_children_strict(input.data(), iref->body_start + 4, iref->start + iref->size, refs)) {
            error = "Malformed HEIF iref children.";
            return false;
        }
        const size_t id_w = iref_ver == 0 ? 2u : 4u;
        uint32_t found_tmap = 0, found_gm = 0;
        for (const auto& ref : refs) {
            if (!is_type(ref, "dimg")) continue;
            size_t p = ref.body_start;
            const size_t end = ref.start + ref.size;
            if (p + id_w + 2 > end) { error = "Truncated HEIF dimg reference."; return false; }
            const uint32_t from = id_w == 2 ? read_be16u(input.data() + p) : read_be32u(input.data() + p);
            p += id_w;
            const uint16_t count = read_be16u(input.data() + p);
            p += 2;
            const locator_item* from_item = find_item(items, from);
            if (!from_item || from_item->type != 0x746D6170u || from == primary_id || count != 2) continue;
            if (p + 2 * id_w != end) { error = "Malformed HEIF tmap dimg reference."; return false; }
            const uint32_t t0 = id_w == 2 ? read_be16u(input.data() + p) : read_be32u(input.data() + p);
            p += id_w;
            const uint32_t t1 = id_w == 2 ? read_be16u(input.data() + p) : read_be32u(input.data() + p);
            if (t0 != primary_id || t1 == primary_id || !find_item(items, t1)) continue;
            if (found_tmap != 0) {
                error = "Duplicate HEIF tmap derived items referencing primary.";
                return false;
            }
            found_tmap = from;
            found_gm = t1;
        }
        if (found_tmap == 0) return true;

        binary_reader reader(input.data(), input.size());
        uint64_t offset = 0, length = 0;
        bool located = false;
        const uint64_t idat_body = idat ? static_cast<uint64_t>(idat->body_start) : 0;
        const uint64_t idat_size = idat ? static_cast<uint64_t>(idat->body_size) : 0;
        if (!parse_iloc_for_item(reader, iloc->body_start, iloc->start + iloc->size,
                found_tmap, input.size(), idat_body, idat_size, idat != nullptr,
                &offset, &length, &located) || !located || length == 0) {
            error = "HEIF tmap item lacks a valid contiguous iloc extent.";
            return false;
        }

        bool has_altr = false;
        if (grpl) {
            std::vector<locator_box> groups;
            if (parse_children_strict(input.data(), grpl->body_start, grpl->start + grpl->size, groups)) {
                for (const auto& grp : groups) {
                    if (!is_type(grp, "altr") || grp.body_size < 12) continue;
                    const uint32_t entity_count = read_be32u(input.data() + grp.body_start + 8);
                    if (grp.body_size != 12 + static_cast<size_t>(entity_count) * 4u) continue;
                    bool has_tmap_ent = false, has_prim_ent = false;
                    for (uint32_t i = 0; i < entity_count; ++i) {
                        const uint32_t ent = read_be32u(input.data() + grp.body_start + 12 + static_cast<size_t>(i) * 4u);
                        if (ent == found_tmap) has_tmap_ent = true;
                        if (ent == primary_id) has_prim_ent = true;
                    }
                    if (has_tmap_ent && has_prim_ent) has_altr = true;
                }
            }
        }

        out.present = true;
        out.tmap_item_id = found_tmap;
        out.base_item_id = primary_id;
        out.gainmap_item_id = found_gm;
        out.payload_range = { offset, length };
        out.has_altr_group = has_altr;
        out.has_ftyp_tmap_brand = has_ftyp_tmap;
        return true;
    } catch (const std::exception& ex) {
        out = {};
        error = ex.what();
        return false;
    } catch (...) {
        out = {};
        error = "HEIF tmap inspection failed.";
        return false;
    }
}

bool enumerate_auxiliary_items(std::span<const uint8_t> input,
    std::vector<lpb_auxiliary_item_facts>& items, heif_graph_diagnostic& diagnostic) noexcept {
    diagnostic = {};
    items.clear();
    try {
        if (parse_auxiliary_graph(input.data(), input.size(), items, diagnostic.message, diagnostic.code))
            return true;
    } catch (const std::bad_alloc&) {
        diagnostic.code = heif_graph_error::capacity_exceeded;
        diagnostic.message = "HEIF graph allocation is unavailable.";
    } catch (const std::length_error&) {
        diagnostic.code = heif_graph_error::capacity_exceeded;
        diagnostic.message = "HEIF graph exceeds the allocator's supported capacity.";
    } catch (const std::exception& ex) {
        diagnostic.code = heif_graph_error::internal_failure;
        diagnostic.message = ex.what();
    } catch (...) {
        diagnostic.code = heif_graph_error::internal_failure;
        diagnostic.message = "HEIF graph inspection failed.";
    }
    // Never return a partially populated graph on failure.
    items.clear();
    return false;
}

bool enumerate_xmp_ranges_describing_item(std::span<const uint8_t> input,
    uint32_t described_item_id, std::vector<lpb_media_range>& ranges,
    std::string& error) noexcept {
    ranges.clear();
    error.clear();
    if (input.empty() || described_item_id == 0) {
        error = "XMP relationship inspection requires a bounded file and item identity.";
        return false;
    }
    try {
        std::vector<locator_box> top;
        if (!parse_children_strict(input.data(), 0, input.size(), top)) {
            error = "Malformed HEIF top-level boxes during XMP relationship inspection.";
            return false;
        }
        const locator_box* meta = nullptr;
        for (const auto& box : top) {
            if (!is_type(box, "meta")) continue;
            if (meta) { error = "Duplicate HEIF meta boxes during XMP relationship inspection."; return false; }
            meta = &box;
        }
        if (!meta || meta->body_size < 4) { error = "HEIF meta box is missing or truncated."; return false; }
        std::vector<locator_box> children;
        if (!parse_children_strict(input.data(), meta->body_start + 4, meta->start + meta->size, children)) {
            error = "Malformed HEIF meta children during XMP relationship inspection.";
            return false;
        }
        const locator_box *iinf = nullptr, *iloc = nullptr, *iref = nullptr;
        for (const auto& box : children) {
            const locator_box** slot = is_type(box, "iinf") ? &iinf : is_type(box, "iloc") ? &iloc :
                is_type(box, "iref") ? &iref : nullptr;
            if (!slot) continue;
            if (*slot) { error = "Duplicate authoritative HEIF item graph box."; return false; }
            *slot = &box;
        }
        if (!iinf || !iloc || !iref || iref->body_size < 4) {
            error = "HEIF lacks an item info, location, or reference box.";
            return false;
        }
        std::vector<locator_item> items;
        std::string parse_error;
        if (!parse_iinf(input.data(), *iinf, items, &parse_error)) {
            error = "Malformed HEIF item info: " + parse_error;
            return false;
        }
        const auto item_by_id = [&](uint32_t id) -> const locator_item* {
            const auto found = std::find_if(items.begin(), items.end(), [id](const locator_item& item) { return item.id == id; });
            return found == items.end() ? nullptr : &*found;
        };
        std::vector<uint32_t> xmp_ids;
        for (const auto& item : items) {
            if (item.type == 0x6D696D65u && item.content_type.rfind("application/rdf+xml", 0) == 0) {
                xmp_ids.push_back(item.id);
            }
        }
        if (xmp_ids.empty()) return true;
        const uint8_t version = input[iref->body_start];
        if (version > 1 || input[iref->body_start + 1] || input[iref->body_start + 2] || input[iref->body_start + 3]) {
            error = "HEIF iref version or flags are malformed.";
            return false;
        }
        std::vector<locator_box> references;
        if (!parse_children_strict(input.data(), iref->body_start + 4, iref->start + iref->size, references)) {
            error = "Malformed HEIF iref children during XMP relationship inspection.";
            return false;
        }
        std::set<uint32_t> described_xmp_ids, described_exif_ids;
        for (const auto& reference : references) {
            if (!is_type(reference, "cdsc")) continue;
            size_t position = reference.body_start;
            const size_t end = reference.start + reference.size;
            const size_t id_width = version == 0 ? 2 : 4;
            if (position + id_width + 2 > end) { error = "Truncated HEIF cdsc relation."; return false; }
            const uint32_t from_id = id_width == 2 ? read_be16u(input.data() + position) : read_u32_at(input.data(), position);
            position += id_width;
            const uint16_t target_count = read_be16u(input.data() + position);
            position += 2;
            if (target_count == 0) { error = "Empty HEIF cdsc relation."; return false; }
            bool describes_target = false;
            std::set<uint32_t> targets;
            for (uint16_t index = 0; index < target_count; ++index) {
                if (position + id_width > end) { error = "Truncated HEIF cdsc target."; return false; }
                const uint32_t target_id = id_width == 2 ? read_be16u(input.data() + position) : read_u32_at(input.data(), position);
                position += id_width;
                if (!targets.insert(target_id).second || !item_by_id(target_id)) {
                    error = "Duplicate or unknown HEIF cdsc target item.";
                    return false;
                }
                describes_target = describes_target || target_id == described_item_id;
            }
            if (position != end || !item_by_id(from_id) || from_id == described_item_id) {
                error = "Malformed HEIF cdsc item identity or trailing bytes.";
                return false;
            }
            if (!describes_target) continue;
            // Exif and XMP may independently describe the same image. Exif is
            // not an XMP candidate, but its ownership must still be unique.
            if (item_by_id(from_id)->type == 0x45786966u) {
                const auto* owner = item_by_id(described_item_id);
                if (target_count != 1 || !owner ||
                    (owner->type != 0x68766331u && owner->type != 0x68657631u &&
                     owner->type != 0x67726964u && owner->type != 0x746d6170u) ||
                    !described_exif_ids.insert(from_id).second) {
                    error = "HEIF Exif metadata relationship to the image is ambiguous or duplicated.";
                    return false;
                }
                continue;
            }
            if (target_count != 1 || std::find(xmp_ids.begin(), xmp_ids.end(), from_id) == xmp_ids.end() ||
                !described_xmp_ids.insert(from_id).second) {
                error = "HEIF XMP metadata relationship to the GainMap is ambiguous or duplicated.";
                return false;
            }
            uint64_t offset = 0, length = 0;
            const locator_result located = locate_item(input.data(), input.size(), 0x6D696D65u, "XMP",
                &offset, &length, error, from_id);
            if (located != locator_result::present || length == 0) {
                if (error.empty()) error = "HEIF GainMap XMP item has no valid iloc extent.";
                return false;
            }
            ranges.push_back({ offset, length });
        }
        return true;
    } catch (const std::exception& ex) {
        ranges.clear();
        error = ex.what();
        return false;
    } catch (...) {
        ranges.clear();
        error = "HEIF XMP relationship inspection failed without a typed diagnostic.";
        return false;
    }
}
} // namespace lpb::containers
