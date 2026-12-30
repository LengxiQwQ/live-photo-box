#include "containers/heif/heif_graph_internal.h"

using namespace lpb;
using lpb::containers::heif_graph_error;

using namespace lpb::containers::heif_detail;

namespace lpb::containers::heif_detail {
// This rewrite is deliberately independent of media backend serialization.  Only
// item metadata tables and the selected packet's storage bytes are changed.

bool parse_xmp_rewrite_graph(std::span<const uint8_t> input,
    xmp_rewrite_graph& graph, std::string& error) {
    const auto fail = [&](const char* why) { error = why; return false; };
    if (input.empty() || !parse_children_strict(input.data(), 0, input.size(), graph.top))
        return fail("HEIF XMP rewrite: malformed top-level box region.");
    const locator_box* meta = nullptr;
    const locator_box* file_type = nullptr;
    for (const auto& box : graph.top) {
        if (read_be32u(input.data() + box.start) == 0)
            return fail("HEIF XMP rewrite: size-zero top-level box cannot safely precede an appended extent.");
        if (is_type(box, "moov") || is_type(box, "moof") || is_type(box, "sidx") ||
            is_type(box, "mfra") || is_type(box, "iloc"))
            return fail("HEIF XMP rewrite: top-level offset-bearing movie/index layout is unsupported.");
        if (is_type(box, "mpvd"))
            return fail("HEIF XMP rewrite: input already has a live video/trailer box.");
        if(is_type(box,"sefd")) {
            lpb::memory_random_access memory{input};lpb::protocols::sef_inventory inventory;
            if(box.start+box.size!=input.size()||!lpb::protocols::observe_sef(memory.view(),box.body_start,box.start+box.size,inventory,error)||
               inventory.begin!=box.body_start||!lpb::protocols::ordinary_sef(inventory))
                return fail("HEIF XMP rewrite: SEFD is not one final ordinary metadata inventory.");
        }
        if (is_type(box, "ftyp")) {
            if (file_type || box.body_size < 8 || (box.body_size - 8) % 4 != 0)
                return fail("HEIF XMP rewrite: duplicate or malformed file type authority.");
            file_type = &box;
        }
        if (is_type(box, "meta")) {
            if (meta) return fail("HEIF XMP rewrite: duplicate meta authority.");
            meta = &box;
        }
    }
    if (!file_type) return fail("HEIF XMP rewrite: missing file type authority.");
    if (!meta || meta->body_size < 4 || meta->header_size != 8)
        return fail("HEIF XMP rewrite: missing or unsupported meta header.");
    if (meta->size > 64u * 1024u * 1024u)
        return fail("HEIF XMP rewrite: meta exceeds the explicit 64 MiB structural resource limit.");
    graph.meta = *meta;
    if (read_be32u(input.data() + meta->body_start) != 0 ||
        !parse_children_strict(input.data(), meta->body_start + 4,
            meta->start + meta->size, graph.children))
        return fail("HEIF XMP rewrite: invalid meta fullbox or child region.");
    std::map<std::string, const locator_box*> authoritative;
    for (const auto& child : graph.children) {
        if (read_be32u(input.data() + child.start) == 0)
            return fail("HEIF XMP rewrite: size-zero meta child is unsupported.");
        if (is_type(child, "pitm") || is_type(child, "iinf") || is_type(child, "iloc") ||
            is_type(child, "iref") || is_type(child, "idat") || is_type(child, "iprp") ||
            is_type(child, "dinf")) {
            if (!authoritative.emplace(std::string(child.type, 4), &child).second)
                return fail("HEIF XMP rewrite: duplicate authoritative meta child.");
        }
    }
    if (!authoritative.count("pitm") || !authoritative.count("iinf") || !authoritative.count("iloc"))
        return fail("HEIF XMP rewrite: incomplete primary item graph.");
    const auto& pitm = *authoritative.at("pitm");
    if (pitm.body_size < 6 || input[pitm.body_start] > 1 ||
        input[pitm.body_start + 1] || input[pitm.body_start + 2] || input[pitm.body_start + 3])
        return fail("HEIF XMP rewrite: unsupported pitm version/flags.");
    const size_t primary_width = input[pitm.body_start] == 0 ? 2 : 4;
    if (pitm.body_size != 4 + primary_width)
        return fail("HEIF XMP rewrite: malformed pitm identity.");
    graph.primary = primary_width == 2 ? read_be16u(input.data() + pitm.body_start + 4)
        : read_be32u(input.data() + pitm.body_start + 4);
    graph.iinf = *authoritative.at("iinf");
    graph.iloc = *authoritative.at("iloc");
    if (!parse_iinf(input.data(), graph.iinf, graph.items, &error)) return false;
    if (graph.items.size() > 65535)
        return fail("HEIF XMP rewrite: item count exceeds the explicit 65535-item resource limit.");
    if (!find_item(graph.items, graph.primary))
        return fail("HEIF XMP rewrite: primary item identity is missing.");
    graph.has_iref = authoritative.count("iref") != 0;
    graph.has_idat = authoritative.count("idat") != 0;
    if (graph.has_iref) graph.iref = *authoritative.at("iref");
    if (graph.has_idat) graph.idat = *authoritative.at("idat");

    std::map<uint32_t, std::vector<uint32_t>> xmp_owners;
    std::vector<heif_reference> all_references;
    std::set<std::pair<std::string, uint32_t>> reference_sources;
    if (graph.has_iref) {
        if (graph.iref.body_size < 4 || input[graph.iref.body_start] > 1 ||
            input[graph.iref.body_start + 1] || input[graph.iref.body_start + 2] || input[graph.iref.body_start + 3])
            return fail("HEIF XMP rewrite: unsupported iref version/flags.");
        const size_t width = input[graph.iref.body_start] == 0 ? 2 : 4;
        std::vector<locator_box> refs;
        if (!parse_children_strict(input.data(), graph.iref.body_start + 4,
                graph.iref.start + graph.iref.size, refs))
            return fail("HEIF XMP rewrite: malformed iref child region.");
        for (const auto& ref : refs) {
            if (read_be32u(input.data() + ref.start) == 0)
                return fail("HEIF XMP rewrite: size-zero iref child is unsupported.");
            size_t p = ref.body_start;
            const size_t end = ref.start + ref.size;
            const auto read_id = [&]() -> uint32_t {
                const auto id = width == 2 ? read_be16u(input.data() + p) : read_be32u(input.data() + p);
                p += width; return id;
            };
            if (end - p < width + 2) return fail("HEIF XMP rewrite: truncated item reference.");
            const uint32_t from = read_id();
            const uint16_t count = read_be16u(input.data() + p); p += 2;
            const auto* from_item = find_item(graph.items, from);
            if (!count || !from_item || end - p != width * count ||
                !reference_sources.emplace(std::string(ref.type, 4), from).second)
                return fail("HEIF XMP rewrite: duplicate/shadow or malformed item reference.");
            const bool is_grid_dimg = is_type(ref, "dimg") && from_item->type == 0x67726964u;
            std::vector<uint32_t> targets;
            std::set<uint32_t> unique;
            for (uint16_t i = 0; i < count; ++i) {
                const uint32_t to = read_id();
                if (to == from || !find_item(graph.items, to))
                    return fail("HEIF XMP rewrite: missing/self/duplicate reference target.");
                if (!unique.insert(to).second) {
                    if (is_grid_dimg) continue;
                    return fail("HEIF XMP rewrite: missing/self/duplicate reference target.");
                }
                targets.push_back(to);
            }
            all_references.push_back({std::string(ref.type, 4), from, targets});
            if (is_type(ref, "cdsc")) xmp_owners.emplace(from, std::move(targets));
        }
    }
    graph.metadata_owners = xmp_owners;
    graph.references = all_references;
    std::map<uint32_t, std::vector<uint32_t>> dependencies;
    for (const auto& ref : all_references) if (ref.type == "dimg") dependencies.emplace(ref.from, ref.targets);
    graph.derived_dependencies = dependencies;
    std::map<uint32_t, uint8_t> visit_state;
    std::function<bool(uint32_t, size_t)> visit = [&](uint32_t id, size_t depth) {
        if (depth > 256 || visit_state[id] == 1) return false;
        if (visit_state[id] == 2) return true;
        visit_state[id] = 1;
        if (const auto at = dependencies.find(id); at != dependencies.end())
            for (const auto target : at->second) if (!visit(target, depth + 1)) return false;
        visit_state[id] = 2;
        return true;
    };
    for (const auto& [id, targets] : dependencies) {
        (void)targets;
        if (!visit(id, 0)) return fail("HEIF XMP rewrite: cyclic dimg graph or dependency depth exceeds 256.");
    }
    if (authoritative.count("iprp")) {
        std::vector<auxiliary_property> aux;
        heif_graph_error failure{};
        if (!parse_heif_auxiliary_properties(input.data(), *authoritative.at("iprp"),
                graph.items, aux, error, failure)) return false;
    }
    for (const auto& item : graph.items) {
        if (item.type != 0x6d696d65u || item.content_type.rfind("application/rdf+xml", 0) != 0) continue;
        if (item.content_type != "application/rdf+xml")
            return fail("HEIF XMP rewrite: unsupported or shadow XMP MIME content type.");
        const auto owner = xmp_owners.find(item.id);
        if (owner == xmp_owners.end() || owner->second.size() != 1)
            return fail("HEIF XMP rewrite: XMP requires one unique cdsc item owner.");
        if (owner->second.front() == graph.primary) {
            if (graph.xmp) graph.multiple_primary_xmp = true;
            else graph.xmp = item.id;
        }
    }
    if (graph.xmp) for (const auto& ref : all_references) {
        if ((ref.from == graph.xmp && ref.type != "cdsc") ||
            std::find(ref.targets.begin(), ref.targets.end(), graph.xmp) != ref.targets.end())
            return fail("HEIF XMP rewrite: selected XMP item participates in a shared or non-owner relationship.");
    }
    // Protected or encoded XMP cannot be treated as an uncompressed XML packet.
    std::vector<locator_box> infes;
    const size_t count_width = input[graph.iinf.body_start] == 0 ? 2 : 4;
    if (!parse_children_strict(input.data(), graph.iinf.body_start + 4 + count_width,
            graph.iinf.start + graph.iinf.size, infes)) return fail("HEIF XMP rewrite: malformed infe table.");
    for (const auto& infe : infes) {
        if (read_be32u(input.data() + infe.start) == 0)
            return fail("HEIF XMP rewrite: size-zero infe child is unsupported.");
        size_t p = infe.body_start + 4;
        const size_t width = input[infe.body_start] == 2 ? 2 : 4;
        const uint32_t id = width == 2 ? read_be16u(input.data() + p) : read_be32u(input.data() + p);
        p += width;
        const auto* item = find_item(graph.items, id);
        graph.item_protection.emplace(id,read_be16u(input.data()+p));
        if (!item || item->type != 0x6d696d65u || item->content_type != "application/rdf+xml") continue;
        if (read_be16u(input.data() + p) != 0)
            return fail("HEIF XMP rewrite: protected XMP item is unsupported.");
        p += 6;
        std::string name, mime, encoding;
        const size_t end = infe.start + infe.size;
        if (!read_c_string(input.data(), p, end, name)) return false;
        if (name.rfind("application/", 0) == 0) mime = name;
        else if (!read_c_string(input.data(), p, end, mime)) return false;
        if (p < end && (!read_c_string(input.data(), p, end, encoding) || !encoding.empty()))
            return fail("HEIF XMP rewrite: encoded XMP packet is unsupported.");
    }

    const auto& iloc = graph.iloc;
    binary_reader reader(input.data(), iloc.start + iloc.size);
    if (iloc.body_size < 8 || !reader.try_seek(iloc.body_start))
        return fail("HEIF XMP rewrite: truncated iloc header.");
    uint32_t fullbox = 0;
    uint8_t byte1 = 0, byte2 = 0;
    if (!reader.try_read_be32u(fullbox) || (fullbox & 0xffffffu) || (fullbox >> 24) > 2 ||
        !reader.try_read_u8(byte1) || !reader.try_read_u8(byte2))
        return fail("HEIF XMP rewrite: unsupported iloc version/flags.");
    const unsigned version = fullbox >> 24;
    const size_t offset_width = byte1 >> 4, length_width = byte1 & 15,
        base_width = byte2 >> 4, index_width = version == 0 ? 0 : byte2 & 15;
    if (offset_width > 8 || length_width == 0 || length_width > 8 || base_width > 8 || index_width > 8 ||
        (version == 0 && (byte2 & 15)))
        return fail("HEIF XMP rewrite: unsupported iloc field width or implicit extent length.");
    uint32_t count = 0;
    if (version < 2) { uint16_t small = 0; if (!reader.try_read_be16u(small)) return fail("HEIF XMP rewrite: truncated iloc count or item id."); count = small; }
    else if (!reader.try_read_be32u(count)) return fail("HEIF XMP rewrite: truncated iloc item count.");
    if (count > 65535) return fail("HEIF XMP rewrite: iloc exceeds the explicit 65535-item resource limit.");
    std::set<uint32_t> ids;
    std::vector<heif_extent> all_extents;
    for (uint32_t i = 0; i < count; ++i) {
        xmp_rewrite_location location;
        location.table_begin = reader.position();
        if (version < 2) { uint16_t small = 0; if (!reader.try_read_be16u(small)) return fail("HEIF XMP rewrite: truncated iloc count or item id."); location.id = small; }
        else if (!reader.try_read_be32u(location.id)) return fail("HEIF XMP rewrite: truncated iloc item id.");
        if (!find_item(graph.items, location.id) || !ids.insert(location.id).second)
            return fail("HEIF XMP rewrite: missing or duplicate iloc item identity.");
        uint16_t reference = 0, extents = 0;
        uint64_t base = 0;
        if ((version && !reader.try_read_be16u(location.method)) || location.method > 1 ||
            !reader.try_read_be16u(reference) || reference ||
            !read_uint_local(reader, base_width, base) || !reader.try_read_be16u(extents) || !extents)
            return fail("HEIF XMP rewrite: external reference, unsupported method, or malformed iloc entry.");
        if (location.method == 1 && !graph.has_idat)
            return fail("HEIF XMP rewrite: method1 item has no idat owner.");
        const uint64_t owner_size = location.method == 1 ? graph.idat.body_size : input.size();
        if (base > owner_size) return fail("HEIF XMP rewrite: iloc base exceeds owner.");
        for (uint16_t e = 0; e < extents; ++e) {
            uint64_t index = 0, offset = 0, length = 0;
            if (!read_uint_local(reader, index_width, index) || !read_uint_local(reader, offset_width, offset) ||
                !read_uint_local(reader, length_width, length) || !length ||
                offset > owner_size - base || length > owner_size - base - offset)
                return fail("HEIF XMP rewrite: truncated, empty, overflowing, or out-of-owner extent.");
            offset += base;
            const uint64_t absolute = offset + (location.method == 1 ? graph.idat.body_start : 0);
            if (location.method == 0) {
                bool payload_owned = false;
                for (const auto& box : graph.top) {
                    if (is_type(box, "mdat") && absolute >= box.body_start &&
                        absolute <= box.start + box.size && length <= box.start + box.size - absolute)
                        payload_owned = true;
                }
                if (graph.has_idat && absolute >= graph.idat.body_start &&
                    absolute <= graph.idat.start + graph.idat.size && length <= graph.idat.start + graph.idat.size - absolute)
                    payload_owned = true;
                if (!payload_owned)
                    return fail("HEIF XMP rewrite: method0 extent crosses or lacks a supported mdat/idat payload owner.");
            }
            all_extents.push_back({absolute, length});
            location.extents.push_back({offset, length, index});
            if (all_extents.size() > 1000000)
                return fail("HEIF XMP rewrite: exceeds the explicit one-million-extent resource limit.");
        }
        location.table_end = reader.position();
        graph.locations.push_back(std::move(location));
    }
    if (reader.position() != iloc.start + iloc.size || !ids.count(graph.primary) || (graph.xmp && !ids.count(graph.xmp)))
        return fail("HEIF XMP rewrite: trailing iloc bytes or missing primary/XMP location.");
    std::sort(all_extents.begin(), all_extents.end(), [](const heif_extent& a, const heif_extent& b) { return a.offset < b.offset; });
    for (size_t i = 1; i < all_extents.size(); ++i)
        if (all_extents[i].offset < all_extents[i-1].offset + all_extents[i-1].length)
            return fail("HEIF XMP rewrite: overlapping or aliased item extents cannot be mutated safely.");
    return true;
}

void append_u64_xmp(std::vector<uint8_t>& output, uint64_t value) {
    append_u32(output, static_cast<uint32_t>(value >> 32));
    append_u32(output, static_cast<uint32_t>(value));
}
} // namespace lpb::containers::heif_detail

namespace lpb::containers {
bool observe_item_properties(std::span<const uint8_t> input, uint32_t item_id,
    heif_primary_properties& output, std::string& error) noexcept {
    output = {}; error.clear();
    try {
        xmp_rewrite_graph graph;
        if (!parse_xmp_rewrite_graph(input, graph, error)) return false;
        const uint32_t selected = item_id ? item_id : graph.primary;
        heif_primary_properties result;
        result.item_id = selected;
        for(const auto& box:graph.top) if(is_type(box,"sefd"))
            result.ordinary_sef_range={box.body_start,box.body_size};
        const auto* item = find_item(graph.items, selected);
        // A generic HEIF brand alone does not establish HEVC encoding. Follow
        // the actual primary derived-image graph, never unrelated item types.
        std::set<uint32_t> selected_closure;
        std::function<bool(uint32_t, size_t)> hevc_primary = [&](uint32_t id, size_t depth) {
            if (depth > 256) return false;
            const auto* encoded = find_item(graph.items, id);
            const auto protection=graph.item_protection.find(id);
            if (!encoded || protection==graph.item_protection.end() || protection->second!=0) return false;
            // The parsed dependency graph is acyclic; memoize its shared DAG
            // nodes instead of re-expanding them along every incoming edge.
            if (!selected_closure.insert(id).second) return true;
            const auto children = graph.derived_dependencies.find(id);
            if (encoded->type == 0x68766331u) return children == graph.derived_dependencies.end(); // hvc1
            if (encoded->type != 0x67726964u || children == graph.derived_dependencies.end() || children->second.empty()) return false; // grid
            return std::all_of(children->second.begin(), children->second.end(),
                [&](uint32_t child) { return hevc_primary(child, depth + 1); });
        };
        if (!hevc_primary(selected, 0)) {
            error = "Target HEIC primary must be HEVC or an HEVC-backed grid."; return false;
        }
        result.item_type = item_type_string(item->type);
        for (const auto& location : graph.locations) if (location.id == selected)
            for (const auto& extent : location.extents)
                result.encoding_extents.push_back({extent.offset + (location.method == 1 ? graph.idat.body_start : 0), extent.length});
        const locator_box* iprp = nullptr;
        for (const auto& child : graph.children) if (is_type(child, "iprp")) iprp = &child;
        if (!iprp) { error = "HEIF primary properties require an owned ispe association."; return false; }
        std::vector<locator_box> property_boxes;
        if (!parse_children_strict(input.data(), iprp->body_start, iprp->start + iprp->size, property_boxes)) return false;
        const locator_box* ipco = nullptr;
        std::vector<const locator_box*> ipma_boxes;
        for (const auto& child : property_boxes) {
            if (is_type(child, "ipco")) {
                if (ipco) { error = "HEIF primary property container is duplicated."; return false; }
                ipco = &child;
            }
            if (is_type(child, "ipma")) ipma_boxes.push_back(&child);
        }
        if (!ipco || ipma_boxes.empty()) { error = "HEIF primary property association table is incomplete."; return false; }
        std::vector<locator_box> properties;
        if (!parse_children_strict(input.data(), ipco->body_start, ipco->start + ipco->size, properties)) return false;
        const std::vector<uint8_t> raw(input.begin(), input.end());
        std::vector<ipma_entry> entries;
        std::set<std::pair<uint8_t, uint32_t>> seen_ipma_vf;
        std::set<uint64_t> seen_item_properties;
        for (const locator_box* ipma_box : ipma_boxes) {
            if (ipma_box->body_size < 4) { error = "HEIF primary property association box is truncated."; return false; }
            const uint8_t ipma_ver = input[ipma_box->body_start];
            const uint32_t ipma_flags = (static_cast<uint32_t>(input[ipma_box->body_start + 1]) << 16) |
                (static_cast<uint32_t>(input[ipma_box->body_start + 2]) << 8) | input[ipma_box->body_start + 3];
            if (!seen_ipma_vf.emplace(ipma_ver, ipma_flags).second) {
                error = "HEIF primary property association table has duplicate ipma version/flags.";
                return false;
            }
            std::vector<ipma_entry> box_entries;
            if (!parse_ipma(raw, *ipma_box, box_entries, error)) return false;
            for (auto& box_entry : box_entries) {
                for (const uint16_t association : box_entry.associations) {
                    const uint64_t key = (static_cast<uint64_t>(box_entry.item_id) << 32) | (association & 0x7FFFu);
                    if (!seen_item_properties.insert(key).second) {
                        error = "HEIF primary property association table has duplicate item/property association.";
                        return false;
                    }
                }
                entries.push_back(std::move(box_entry));
            }
        }
        bool saw_size = false, saw_rotation = false, saw_mirror = false, saw_clap = false;
        bool stored_geometry_compatible=true;
        std::array<uint32_t,8> aperture{};
        struct matrix { int a,b,c,d; } accumulated{1,0,0,1};
        for (const auto& entry : entries) {
            if (!selected_closure.contains(entry.item_id)) continue;
            for (const auto association : entry.associations) {
                const size_t index = association & 0x7fffu;
                if (!index || index > properties.size()) { error = "HEIF primary property index is invalid."; return false; }
                const auto& property = properties[index - 1];
                const bool geometry=is_type(property,"irot")||is_type(property,"imir")||is_type(property,"clap");
                const bool known=is_type(property,"ispe")||geometry||is_type(property,"hvcC")||
                    is_type(property,"colr")||is_type(property,"pixi")||is_type(property,"auxC");
                if((association&0x8000U)&&!known)stored_geometry_compatible=false;
                if(entry.item_id!=selected) {
                    if(geometry)stored_geometry_compatible=false;
                    continue;
                }
                if (is_type(property, "ispe")) {
                    if (saw_size || property.body_size != 12 || read_be32u(input.data() + property.body_start)) {
                        error = "HEIF primary has malformed or duplicate ispe authority."; return false;
                    }
                    saw_size = true;
                    result.width = read_be32u(input.data() + property.body_start + 4);
                    result.height = read_be32u(input.data() + property.body_start + 8);
                    if (!result.width || !result.height) { error = "HEIF primary ispe dimensions are empty."; return false; }
                } else if (is_type(property, "irot") || is_type(property, "imir")) {
                    if (property.body_size != 1) { error = "HEIF primary transform is malformed."; return false; }
                    const uint8_t value = input[property.body_start];
                    matrix transform{1,0,0,1};
                    if (is_type(property, "irot")) {
                        if (saw_rotation || (value & 0xfc)) { error = "HEIF primary rotation is duplicate or malformed."; return false; }
                        saw_rotation = true;
                        constexpr matrix rotations[] = {{1,0,0,1},{0,1,-1,0},{-1,0,0,-1},{0,-1,1,0}};
                        transform = rotations[value];
                    } else {
                        if (saw_mirror || (value & 0xfe)) { error = "HEIF primary mirror is duplicate or malformed."; return false; }
                        saw_mirror = true;
                        transform = value ? matrix{-1,0,0,1} : matrix{1,0,0,-1};
                    }
                    accumulated = {transform.a*accumulated.a + transform.b*accumulated.c,
                        transform.a*accumulated.b + transform.b*accumulated.d,
                        transform.c*accumulated.a + transform.d*accumulated.c,
                        transform.c*accumulated.b + transform.d*accumulated.d};
                } else if (is_type(property, "clap")) {
                    if (saw_clap || property.body_size != 32) {
                        error = "HEIF primary clean aperture is duplicate or malformed."; return false;
                    }
                    saw_clap = true;
                    for (size_t i=0;i<aperture.size();++i)
                        aperture[i]=read_be32u(input.data()+property.body_start+i*4);
                }
            }
        }
        if (!saw_size) { error = "HEIF primary has no owned ispe dimensions."; return false; }
        result.has_clean_aperture = saw_clap;
        result.has_display_transform = saw_rotation || saw_mirror;
        result.stored_geometry_compatible=stored_geometry_compatible&&!saw_clap;
        if (saw_clap) {
            // This observer admits exactly integral pixel crops. Signed offset
            // numerators are relative to the centre of the encoded image;
            // validate both edges before reporting the display dimensions.
            const auto crop = [](uint32_t encoded, uint32_t n, uint32_t d,
                uint32_t offset_bits, uint32_t offset_d, uint32_t& visible) {
                if (!n || !d || !offset_d || n%d || encoded>INT32_MAX) return false;
                const uint64_t extent=n/d;
                if (extent>encoded) return false;
                const int64_t offset=offset_bits<=INT32_MAX ? static_cast<int64_t>(offset_bits) :
                    static_cast<int64_t>(offset_bits)-0x100000000LL;
                const int64_t edge_n=static_cast<int64_t>(encoded-extent)*offset_d+2*offset;
                const uint64_t edge_d=2ULL*offset_d;
                if (edge_n<0 || static_cast<uint64_t>(edge_n)%edge_d) return false;
                const uint64_t edge=static_cast<uint64_t>(edge_n)/edge_d;
                if (edge>encoded-extent) return false;
                visible=static_cast<uint32_t>(extent); return true;
            };
            if (!crop(result.width,aperture[0],aperture[1],aperture[4],aperture[5],result.width) ||
                !crop(result.height,aperture[2],aperture[3],aperture[6],aperture[7],result.height)) {
                error="HEIF primary clean aperture is fractional or outside the encoded image."; return false;
            }
        }
        constexpr matrix exif[] = {{1,0,0,1},{-1,0,0,1},{-1,0,0,-1},{1,0,0,-1},
            {0,1,1,0},{0,-1,1,0},{0,-1,-1,0},{0,1,-1,0}};
        for (uint32_t i = 0; i < 8; ++i)
            if (accumulated.a==exif[i].a && accumulated.b==exif[i].b && accumulated.c==exif[i].c && accumulated.d==exif[i].d)
                result.orientation = i + 1;
        if (!result.orientation) { error = "HEIF primary transform cannot be normalized."; return false; }
        std::string owned_xml;
        if(!read_image_item_metadata(input,selected,result.exif_payload,owned_xml,error))return false;
        error.clear(); output = std::move(result); return true;
    } catch (...) { output={}; error="HEIF primary property observation could not allocate or complete."; return false; }
}

bool observe_primary_item_properties(std::span<const uint8_t> input,
    heif_primary_properties& output,std::string& error) noexcept {
    return observe_item_properties(input,0,output,error);
}

bool read_image_item_metadata(std::span<const uint8_t> input,uint32_t image_item_id,
    std::vector<uint8_t>& exif_payload,std::string& xmp,std::string& error) noexcept {
    exif_payload.clear();xmp.clear();error.clear();
    try {
        xmp_rewrite_graph graph;if(!parse_xmp_rewrite_graph(input,graph,error))return false;
        const uint32_t selected=image_item_id?image_item_id:graph.primary;
        const auto image=[&](const locator_item* item){
            if(!item)return false;
            const auto protection=graph.item_protection.find(item->id);
            return protection!=graph.item_protection.end()&&protection->second==0&&
                (item->type==0x68766331u||item->type==0x68657631u||item->type==0x67726964u||item->type==0x746d6170u);
        };
        if(!image(find_item(graph.items,selected))){error="HEIF metadata owner is not an observed image item.";return false;}
        std::map<uint32_t,unsigned> exif_counts,xmp_counts;
        std::vector<uint8_t> selected_exif;std::string selected_xmp;
        for(const auto& item:graph.items) {
            const bool exif=item.type==0x45786966u;
            const bool xml=item.type==0x6d696d65u&&item.content_type=="application/rdf+xml";
            if(!exif&&!xml)continue;
            const auto owner=graph.metadata_owners.find(item.id);
            const auto protection=graph.item_protection.find(item.id);
            if(owner==graph.metadata_owners.end()||owner->second.size()!=1||!image(find_item(graph.items,owner->second.front()))||
                protection==graph.item_protection.end()||protection->second!=0) {
                error="HEIF ordinary metadata has no unique, unprotected image owner.";return false;
            }
            auto& counts=exif?exif_counts:xmp_counts;
            if(++counts[owner->second.front()]!=1){error="HEIF ordinary metadata has duplicate entries for one image owner.";return false;}
            for(const auto& ref:graph.references)if((ref.from==item.id&&(ref.type!="cdsc"||ref.targets!=owner->second))||
                std::find(ref.targets.begin(),ref.targets.end(),item.id)!=ref.targets.end()) {
                error="HEIF ordinary metadata participates in a shared or non-owner relation.";return false;
            }
            if(owner->second.front()!=selected)continue;
            const auto location=std::find_if(graph.locations.begin(),graph.locations.end(),[&](const auto& entry){return entry.id==item.id;});
            if(location==graph.locations.end()){error="HEIF ordinary metadata storage is absent.";return false;}
            std::vector<uint8_t> bytes;
            for(const auto& extent:location->extents) {
                if(extent.length>16ULL*1024*1024-bytes.size()){error="HEIF owned metadata exceeds its explicit resource bound.";return false;}
                const uint64_t at=extent.offset+(location->method==1?graph.idat.body_start:0);
                if(at>input.size()||extent.length>input.size()-at){error="HEIF ordinary metadata extent is outside its owner.";return false;}
                bytes.insert(bytes.end(),input.begin()+static_cast<ptrdiff_t>(at),input.begin()+static_cast<ptrdiff_t>(at+extent.length));
            }
            if(exif) {
                if(bytes.size()<12){error="HEIF Exif item is too short.";return false;}
                const auto offset=read_be32u(bytes.data());
                if(offset>bytes.size()-12 || (offset!=0 && (offset!=6 ||
                    std::memcmp(bytes.data()+4,"Exif\0\0",6)!=0))) {
                    error="HEIF Exif TIFF offset or its structured prefix is unsupported.";return false;
                }
                selected_exif={'E','x','i','f',0,0};selected_exif.insert(selected_exif.end(),bytes.begin()+4+offset,bytes.end());
            }else selected_xmp.assign(reinterpret_cast<const char*>(bytes.data()),bytes.size());
        }
        exif_payload=std::move(selected_exif);xmp=std::move(selected_xmp);return true;
    }catch(...){exif_payload.clear();xmp.clear();error="HEIF owner-specific metadata read failed.";return false;}
}

bool replace_primary_exif_payload(std::span<uint8_t> input,
    std::span<const uint8_t> exif_payload, std::string& error) noexcept {
    try {
        xmp_rewrite_graph graph;
        if (!parse_xmp_rewrite_graph(input, graph, error)) return false;
        std::vector<uint8_t> original;
        std::string xml;
        if (!read_image_item_metadata(input, graph.primary, original, xml, error) ||
            original.size() < 6 || original.size() != exif_payload.size()) return false;
        for (const auto& item : graph.items) {
            if (item.type != 0x45786966u) continue;
            const auto owner = graph.metadata_owners.find(item.id);
            if (owner == graph.metadata_owners.end() || owner->second.front() != graph.primary) continue;
            const auto location = std::find_if(graph.locations.begin(), graph.locations.end(),
                [&](const auto& entry) { return entry.id == item.id; });
            if (location == graph.locations.end()) return false;
            uint64_t total = 0;
            for (const auto& extent : location->extents) total += extent.length;
            if (total != original.size() + 4 && total != original.size() - 2) return false;
            size_t prefix = static_cast<size_t>(total - (original.size() - 6));
            size_t written = 6;
            for (const auto& extent : location->extents) {
                const auto skipped = std::min<uint64_t>(prefix, extent.length);
                prefix -= static_cast<size_t>(skipped);
                const auto count = static_cast<size_t>(extent.length - skipped);
                const auto at = extent.offset + (location->method == 1 ? graph.idat.body_start : 0) + skipped;
                std::copy_n(exif_payload.begin() + written, count, input.begin() + at);
                written += count;
            }
            std::vector<uint8_t> verified;
            return written == exif_payload.size() &&
                read_image_item_metadata(input, graph.primary, verified, xml, error) &&
                std::ranges::equal(verified, exif_payload);
        }
        return false;
    } catch (...) {
        error = "Could not replace the verified primary HEIF EXIF item.";
        return false;
    }
}

bool observe_original_file_resource(std::span<const uint8_t> input,heif_original_file_resource& output,
    std::string& error) noexcept {
    output={};error.clear();
    try {
        xmp_rewrite_graph graph;if(!parse_xmp_rewrite_graph(input,graph,error))return false;
        heif_original_file_resource found;
        constexpr std::string_view family="urn:livephotobox:asset:original-jpeg:";
        for(const auto& item:graph.items) {
            if(item.type!=0x75726920u||!item.uri_type.starts_with(family))continue;
            const auto fail=[&](const char* why){error=why;return false;};
            if(item.uri_type!=original_jpeg_resource_uri||item.name!=original_jpeg_resource_name||found.present)
                return fail("HEIF Original file resource has an unknown type/version, name or duplicate owner.");
            const auto protection=graph.item_protection.find(item.id),primary_protection=graph.item_protection.find(graph.primary);
            const auto owner=graph.metadata_owners.find(item.id);
            if(item.id==graph.primary||protection==graph.item_protection.end()||protection->second||
                primary_protection==graph.item_protection.end()||primary_protection->second||
                owner==graph.metadata_owners.end()||owner->second!=std::vector<uint32_t>{graph.primary})
                return fail("HEIF Original file resource requires one unprotected primary and a unique cdsc owner.");
            for(const auto& ref:graph.references)if((ref.from==item.id&&(ref.type!="cdsc"||ref.targets!=owner->second))||
                std::find(ref.targets.begin(),ref.targets.end(),item.id)!=ref.targets.end())
                return fail("HEIF Original file resource has a shared, reverse or non-owner relationship.");
            const auto at=std::find_if(graph.locations.begin(),graph.locations.end(),[&](const auto& location){return location.id==item.id;});
            if(at==graph.locations.end()||at->method||at->extents.size()!=1||at->extents[0].length<4||
                at->extents[0].length>32ULL*1024*1024)
                return fail("HEIF Original file resource does not own one bounded internal file extent.");
            const auto* primary=find_item(graph.items,graph.primary);
            if(!primary||(primary->type!=0x68766331u&&primary->type!=0x67726964u&&primary->type!=0x746d6170u))
                return fail("HEIF Original file resource owner is not a supported current image.");
            const locator_box* iprp=nullptr;
            for(const auto& child:graph.children)if(is_type(child,"iprp"))iprp=&child;
            if(iprp) {
                std::vector<locator_box> children;if(!parse_children_strict(input.data(),iprp->body_start,iprp->start+iprp->size,children))return false;
                const std::vector<uint8_t> raw(input.begin(),input.end());
                for(const auto& child:children)if(is_type(child,"ipma")) {
                    std::vector<ipma_entry> entries;if(!parse_ipma(raw,child,entries,error))return false;
                    for(const auto& entry:entries)if(entry.item_id==item.id&&!entry.associations.empty())
                        return fail("HEIF Original file resource cannot be a transformed or coded auxiliary image.");
                }
            }
            found={true,item.id,graph.primary,{at->extents[0].offset,at->extents[0].length}};
        }
        output=found;return true;
    }catch(...){output={};error="HEIF Original file resource observation failed.";return false;}
}

bool read_primary_xmp(std::span<const uint8_t> input, uint32_t& primary_item_id,
    std::string& xml, std::string& error) noexcept {
    primary_item_id = 0; xml.clear(); error.clear();
    try {
        xmp_rewrite_graph graph;
        if (!parse_xmp_rewrite_graph(input, graph, error)) return false;
        if (graph.multiple_primary_xmp) { xml.clear(); error = "HEIF XMP read: multiple primary-owned XMP items."; return false; }
        for (const auto& location : graph.locations) if (location.id == graph.xmp) {
            for (const auto& extent : location.extents) {
                if (extent.length > 16u * 1024u * 1024u - xml.size()) {
                    xml.clear(); error = "HEIF XMP read: exceeds the explicit 16 MiB XML resource limit."; return false;
                }
                const uint64_t absolute = extent.offset + (location.method == 1 ? graph.idat.body_start : 0);
                xml.append(reinterpret_cast<const char*>(input.data() + static_cast<size_t>(absolute)), static_cast<size_t>(extent.length));
            }
        }
        primary_item_id = graph.primary;
        return true;
    } catch (...) { xml.clear(); error = "HEIF primary XMP graph read could not allocate or complete."; return false; }
}
} // namespace lpb::containers

namespace lpb::containers {
static bool locate_primary_exif_graph(std::span<const uint8_t> input,uint64_t& offset,uint64_t& length,std::string& error) {
 xmp_rewrite_graph graph;if(!parse_xmp_rewrite_graph(input,graph,error))return false;
 std::vector<uint8_t> exif;std::string xml;if(!read_image_item_metadata(input,graph.primary,exif,xml,error)||exif.empty())return false;
 uint32_t id=0;
 for(const auto& item:graph.items)if(item.type==0x45786966u){const auto owner=graph.metadata_owners.find(item.id);
  if(owner==graph.metadata_owners.end()||owner->second.size()!=1)return false;
  if(owner->second.front()==graph.primary){if(id)return false;id=item.id;}}
 if(!id)return false;
 for(const auto& loc:graph.locations)if(loc.id==id){
  if(loc.extents.size()!=1)return false;offset=loc.extents[0].offset+(loc.method==1?graph.idat.body_start:0);
  length=loc.extents[0].length;return length&&offset<=input.size()&&length<=input.size()-offset;
 }
 return false;
}
} // namespace lpb::containers

extern "C" LPB_API lpb_result LPB_CALL lpb_heif_enumerate_auxiliary_items(
    lpb_context* context, const uint8_t* input, size_t input_size,
    lpb_auxiliary_item_facts* output_items, size_t output_capacity, size_t* output_count)
{
    if (!context || !input || !output_count || (output_capacity > 0 && !output_items)) return LPB_RESULT_INVALID_ARGUMENT;
    try {
        *output_count = 0;
        std::vector<lpb_auxiliary_item_facts> items;
        lpb::containers::heif_graph_diagnostic diagnostic;
        if (!lpb::containers::enumerate_auxiliary_items({input, input_size}, items, diagnostic)) {
            set_error(context, diagnostic.message.c_str());
            return diagnostic.code == heif_graph_error::internal_failure
                ? LPB_RESULT_INTERNAL_ERROR : LPB_RESULT_INVALID_ARGUMENT;
        }
        *output_count = items.size();
        if (output_capacity < items.size()) return LPB_RESULT_BUFFER_TOO_SMALL;
        if (!items.empty()) std::memcpy(output_items, items.data(), items.size() * sizeof(lpb_auxiliary_item_facts));
        return LPB_RESULT_OK;
    } catch (const std::exception& ex) { set_error(context, ex.what()); return LPB_RESULT_INTERNAL_ERROR; }
}

extern "C" LPB_API lpb_result LPB_CALL lpb_heif_locate_exif_item(
    lpb_context* context,
    const uint8_t* input,
    size_t input_size,
    uint64_t* out_offset,
    uint64_t* out_length)
{
    if (context == nullptr || input == nullptr || out_offset == nullptr || out_length == nullptr)
    {
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    try {
        std::string error;
        const locator_result result = locate_item(input, input_size, 0x45786966u, "Exif", out_offset, out_length, error);
        if(result!=locator_result::present) {
            uint64_t offset=0,length=0;std::string graph_error;
            if(lpb::containers::locate_primary_exif_graph({input,input_size},offset,length,graph_error)) {
                *out_offset=offset;*out_length=length;set_error(context,"");return LPB_RESULT_OK;
            }
        }
        set_error(context, error.c_str());
        return result == locator_result::present ? LPB_RESULT_OK : LPB_RESULT_INVALID_ARGUMENT;
    } catch (const std::exception& ex) {
        set_error(context, ex.what());
        return LPB_RESULT_INVALID_ARGUMENT;
    } catch (...) {
        set_error(context, "Unexpected error while parsing HEIF item metadata.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
}

extern "C" LPB_API lpb_result LPB_CALL lpb_heif_locate_xmp_item(
    lpb_context* context,
    const uint8_t* input,
    size_t input_size,
    uint64_t* out_offset,
    uint64_t* out_length)
{
    if (context == nullptr || input == nullptr || out_offset == nullptr || out_length == nullptr)
    {
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    try {
        std::string error;
        const locator_result result = locate_item(input, input_size, 0x6D696D65u, "XMP", out_offset, out_length, error);
        set_error(context, error.c_str());
        return result == locator_result::present ? LPB_RESULT_OK : LPB_RESULT_INVALID_ARGUMENT;
    } catch (const std::exception& ex) {
        set_error(context, ex.what());
        return LPB_RESULT_INVALID_ARGUMENT;
    } catch (...) {
        set_error(context, "Unexpected error while parsing HEIF item metadata.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
}

lpb_result lpb::containers::enumerate_xmp_items(
    lpb_context* context,
    const uint8_t* input,
    size_t input_size,
    lpb_media_range* output_items,
    size_t output_capacity,
    size_t* output_count) noexcept
{
    if (context == nullptr || input == nullptr || output_count == nullptr ||
        (output_capacity != 0 && output_items == nullptr)) {
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    try {
        // First obtain the authoritative item ids from the same strict iinf
        // hierarchy used by the single-item locator.  The Google HEIF
        // corpus legitimately contains several RDF items (Apple matte/HDR
        // metadata and a Google MotionPhoto packet); selecting the first one
        // would make the protocol depend on iinf ordering.
        std::vector<locator_box> top_boxes;
        std::string error;
        if (!parse_children_strict(input, 0, input_size, top_boxes)) {
            set_error(context, "Malformed top-level HEIF box region.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        const locator_box* meta = nullptr;
        for (const auto& box : top_boxes) {
            if (!is_type(box, "meta")) continue;
            if (meta != nullptr) {
                set_error(context, "Duplicate authoritative meta box.");
                return LPB_RESULT_INVALID_ARGUMENT;
            }
            meta = &box;
        }
        if (meta == nullptr || meta->body_size < 4) {
            set_error(context, "Missing or malformed meta box.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        const uint8_t* body = input + meta->body_start;
        if (body[0] != 0 || body[1] != 0 || body[2] != 0 || body[3] != 0) {
            set_error(context, "Unsupported meta FullBox version or flags.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        std::vector<locator_box> children;
        if (!parse_children_strict(input, meta->body_start + 4, meta->start + meta->size, children)) {
            set_error(context, "Malformed meta child box region.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        const locator_box* iinf = nullptr;
        const locator_box* iloc = nullptr;
        for (const auto& box : children) {
            if (is_type(box, "iinf")) {
                if (iinf != nullptr) { set_error(context, "Duplicate authoritative iinf box."); return LPB_RESULT_INVALID_ARGUMENT; }
                iinf = &box;
            } else if (is_type(box, "iloc")) {
                if (iloc != nullptr) { set_error(context, "Duplicate authoritative iloc box."); return LPB_RESULT_INVALID_ARGUMENT; }
                iloc = &box;
            }
        }
        if (iinf == nullptr || iloc == nullptr) {
            set_error(context, "Missing authoritative iinf or iloc box.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }

        std::vector<locator_item> items;
        std::string iinf_failure;
        if (!parse_iinf(input, *iinf, items, &iinf_failure)) {
            set_error(context, (std::string("Malformed or unsupported iinf/infe structure: ") + iinf_failure).c_str());
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        std::vector<lpb_media_range> ranges;
        for (const auto& item : items) {
            if (item.type != 0x6D696D65u || item.content_type.rfind("application/rdf+xml", 0) != 0) continue;
            lpb_media_range range{};
            const locator_result located = locate_item(input, input_size, 0x6D696D65u, "XMP",
                &range.offset, &range.length, error, item.id);
            if (located == locator_result::malformed) {
                set_error(context, error.c_str());
                return LPB_RESULT_INVALID_ARGUMENT;
            }
            if (located == locator_result::present) ranges.push_back(range);
        }

        *output_count = ranges.size();
        if (output_capacity < ranges.size()) return LPB_RESULT_BUFFER_TOO_SMALL;
        if (!ranges.empty()) std::memcpy(output_items, ranges.data(), ranges.size() * sizeof(lpb_media_range));
        return LPB_RESULT_OK;
    } catch (const std::exception& ex) {
        set_error(context, ex.what());
        return LPB_RESULT_INVALID_ARGUMENT;
    } catch (...) {
        set_error(context, "Unexpected error while parsing HEIF item metadata.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
}
