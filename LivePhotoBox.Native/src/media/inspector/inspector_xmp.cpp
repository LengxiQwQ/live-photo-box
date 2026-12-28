#include "media/inspector/inspector_internal.h"

namespace lpb::media {

using namespace inspector_detail;

namespace inspector_detail {

bool is_xml_name_char(char c) noexcept {
    return std::isalnum(static_cast<unsigned char>(c)) != 0 ||
        c == ':' || c == '_' || c == '-' || c == '.';
}

std::string_view local_name(std::string_view name) noexcept {
    const size_t colon = name.rfind(':');
    return colon == std::string_view::npos ? name : name.substr(colon + 1);
}

std::string_view canonical_namespace_uri(std::string_view value) noexcept {
        while (!value.empty() && std::isspace(static_cast<unsigned char>(value.front()))) value.remove_prefix(1);
        while (!value.empty() && std::isspace(static_cast<unsigned char>(value.back()))) value.remove_suffix(1);
        if (value.size() >= 2 && ((value.front() == '"' && value.back() == '"') ||
                (value.front() == '\'' && value.back() == '\''))) {
            value.remove_prefix(1);
            value.remove_suffix(1);
            while (!value.empty() && std::isspace(static_cast<unsigned char>(value.front()))) value.remove_prefix(1);
            while (!value.empty() && std::isspace(static_cast<unsigned char>(value.back()))) value.remove_suffix(1);
        }
        if (value.size() >= 12 && value.substr(0, 6) == "&quot;" && value.substr(value.size() - 6) == "&quot;") {
            value.remove_prefix(6);
            value.remove_suffix(6);
        } else if (value.size() >= 12 && value.substr(0, 6) == "&apos;" && value.substr(value.size() - 6) == "&apos;") {
            value.remove_prefix(6);
            value.remove_suffix(6);
        }
        while (!value.empty() && std::isspace(static_cast<unsigned char>(value.front()))) value.remove_prefix(1);
        while (!value.empty() && std::isspace(static_cast<unsigned char>(value.back()))) value.remove_suffix(1);
        static constexpr std::string_view known[] = {
            google_camera_namespace, google_container_namespace, google_item_namespace,
            oppo_camera_namespace, vivo_camera_namespace
        };
        for (const auto canonical : known) {
            if (value == canonical) return canonical;
            if (value.size() == canonical.size() + 1 && value.substr(0, 8) == "https://" &&
                canonical.substr(0, 7) == "http://" && value.substr(8) == canonical.substr(7)) {
                return canonical;
            }
        }
        return value;
}

void set_namespace_binding(std::vector<namespace_binding>& bindings,
    std::string_view prefix, std::string_view uri, bool strict) {
    if(!strict)uri = canonical_namespace_uri(uri);
    for (auto& binding : bindings) {
        if (binding.first == prefix) {
            binding.second = uri;
            return;
        }
    }
    bindings.emplace_back(prefix, uri);
}

std::string_view namespace_uri_for_name(std::string_view name,
    const std::vector<namespace_binding>& bindings, bool attribute_name) noexcept {
    const size_t colon = name.find(':');
    if (colon == std::string_view::npos) {
        return attribute_name ? std::string_view{} : [&]() {
            for (auto it = bindings.rbegin(); it != bindings.rend(); ++it) {
                if (it->first.empty()) return it->second;
            }
            return std::string_view{};
        }();
    }

    const std::string_view prefix = name.substr(0, colon);
    for (auto it = bindings.rbegin(); it != bindings.rend(); ++it) {
        if (it->first == prefix) return it->second;
    }
    return {};
}

bool find_tag_end(std::string_view xml, size_t start, size_t& end) noexcept {
    char quote = 0;
    for (size_t i = start; i < xml.size(); ++i) {
        const char c = xml[i];
        if (quote != 0) {
            if (c == quote) quote = 0;
        } else if (c == '\'' || c == '"') {
            quote = c;
        } else if (c == '>') {
            end = i + 1;
            return true;
        }
    }
    return false;
}

bool parse_start_tag(std::string_view xml, size_t start, size_t end,
    std::string_view& tag_name, std::vector<xmp_attribute>& attributes) noexcept {
    if (start >= end || xml[start] != '<' || start + 1 >= end) return false;
    size_t p = start + 1;
    if (xml[p] == '/' || xml[p] == '!' || xml[p] == '?') return false;

    const size_t name_start = p;
    while (p < end && is_xml_name_char(xml[p])) ++p;
    if (p == name_start) return false;
    tag_name = xml.substr(name_start, p - name_start);

    while (p < end) {
        while (p < end && (std::isspace(static_cast<unsigned char>(xml[p])) || xml[p] == '/')) ++p;
        if (p >= end || xml[p] == '>') break;

        const size_t attr_start = p;
        while (p < end && is_xml_name_char(xml[p])) ++p;
        if (p == attr_start) return false;
        const std::string_view attr_name = xml.substr(attr_start, p - attr_start);
        while (p < end && std::isspace(static_cast<unsigned char>(xml[p]))) ++p;
        if (p >= end || xml[p] != '=') return false;
        ++p;
        while (p < end && std::isspace(static_cast<unsigned char>(xml[p]))) ++p;
        if (p >= end || (xml[p] != '\'' && xml[p] != '"')) return false;
        const char quote = xml[p++];
        const size_t value_start = p;
        while (p < end && xml[p] != quote) ++p;
        if (p >= end) return false;
        for (const auto& existing : attributes) {
            if (existing.name == attr_name) return false; // duplicate attribute rejected
        }
        attributes.push_back({ attr_name, xml.substr(value_start, p - value_start), {} });
        ++p;
    }
    return true;
}

bool parse_close_tag(std::string_view xml, size_t start, size_t end, std::string_view& tag_name) noexcept {
    if (start >= end || xml[start] != '<' || start + 2 >= end || xml[start + 1] != '/') return false;
    size_t p = start + 2;
    while (p < end && std::isspace(static_cast<unsigned char>(xml[p]))) ++p;
    const size_t name_start = p;
    while (p < end && is_xml_name_char(xml[p])) ++p;
    if (p == name_start) return false;
    tag_name = xml.substr(name_start, p - name_start);
    while (p < end && std::isspace(static_cast<unsigned char>(xml[p]))) ++p;
    return p < end && xml[p] == '>';
}

bool scan_xmp_tree(std::string_view xml, std::vector<xmp_node>& nodes, bool strict) {
    std::vector<std::vector<namespace_binding>> scopes;
    std::vector<size_t> open_stack;
    size_t p = 0;
    while ((p = xml.find('<', p)) != std::string_view::npos) {
        if (xml.substr(p, 4) == "<!--") {
            const size_t comment_end = xml.find("-->", p + 4);
            if (comment_end == std::string_view::npos || xml.substr(p + 4, comment_end - p - 4).find("--") != std::string_view::npos) return false;
            p = comment_end + 3;
            continue;
        }
        if (xml.substr(p, 9) == "<![CDATA[") {
            if (open_stack.empty()) return false;
            const size_t end = xml.find("]]>", p + 9);
            if (end == std::string_view::npos) return false;
            p = end + 3;
            continue;
        }
        if (p + 1 < xml.size() && (xml[p + 1] == '!' || xml[p + 1] == '?')) {
            if(strict&&xml[p+1]=='?') {
                const size_t pi_end=xml.find("?>",p+2);if(pi_end==std::string_view::npos)return false;
                p=pi_end+2;continue;
            }
            size_t tag_end = 0;
            if (!find_tag_end(xml, p, tag_end)) return false;
            p = tag_end;
            continue;
        }

        size_t tag_end = 0;
        if (!find_tag_end(xml, p, tag_end)) return false;

        if (p + 1 < xml.size() && xml[p + 1] == '/') {
            std::string_view closing_name;
            if (!parse_close_tag(xml, p, tag_end, closing_name)) return false;
            if (open_stack.empty()) return false;
            const size_t top_idx = open_stack.back();
            nodes[top_idx].close_start=p;
            if (nodes[top_idx].tag_name != closing_name) return false; // Mismatched closing tag
            if (nodes[top_idx].children.empty() && nodes[top_idx].content_start <= p) {
                std::string_view value = xml.substr(nodes[top_idx].content_start, p - nodes[top_idx].content_start);
                while (!value.empty() && std::isspace(static_cast<unsigned char>(value.front()))) value.remove_prefix(1);
                while (!value.empty() && std::isspace(static_cast<unsigned char>(value.back()))) value.remove_suffix(1);
                if (value.starts_with("<![CDATA[") && value.ends_with("]]>") &&
                    value.find("]]>", 9) == value.size() - 3)
                    value = value.substr(9, value.size() - 12);
                nodes[top_idx].text_value = value;
            }
            open_stack.pop_back();
            scopes.pop_back();
            p = tag_end;
            continue;
        }

        std::string_view tag_name;
        std::vector<xmp_attribute> attributes;
        if (!parse_start_tag(xml, p, tag_end, tag_name, attributes)) return false;

        std::vector<namespace_binding> bindings = scopes.empty() ?
            std::vector<namespace_binding>{} : scopes.back();
        for (const auto& attribute : attributes) {
            if (attribute.name == "xmlns") {
                set_namespace_binding(bindings, {}, attribute.value, strict);
            } else if (attribute.name.size() > 6 && attribute.name.substr(0, 6) == "xmlns:") {
                set_namespace_binding(bindings, attribute.name.substr(6), attribute.value, strict);
            }
        }

        const std::string_view tag_uri = namespace_uri_for_name(tag_name, bindings, false);
        for (auto& attr : attributes) {
            attr.resolved_uri = namespace_uri_for_name(attr.name, bindings, true);
        }

        const size_t new_idx = nodes.size();
        const size_t parent_idx = open_stack.empty() ? k_no_parent : open_stack.back();
        nodes.push_back({ new_idx, parent_idx, tag_name, tag_uri, std::move(attributes), {}, {}, tag_end, p, std::string_view::npos });
        if (parent_idx != k_no_parent) {
            nodes[parent_idx].children.push_back(new_idx);
        }

        const bool self_closing = tag_end >= 2 && xml[tag_end - 2] == '/';
        if (!self_closing) {
            open_stack.push_back(new_idx);
            scopes.push_back(std::move(bindings));
        }
        p = tag_end;
    }
    return open_stack.empty() && scopes.empty();
}

bool parse_u64_exact(std::string_view sv, uint64_t& out_val) noexcept {
    if (sv.empty()) return false;
    const char* first = sv.data();
    const char* last = first + sv.size();
    auto res = std::from_chars(first, last, out_val, 10);
    return res.ec == std::errc{} && res.ptr == last;
}

bool parse_i64_exact(std::string_view sv, int64_t& out_val) noexcept {
    if (sv.empty()) return false;
    const char* first = sv.data();
    const char* last = first + sv.size();
    auto res = std::from_chars(first, last, out_val, 10);
    return res.ec == std::errc{} && res.ptr == last;
}

bool node_is(const xmp_node& node, std::string_view uri, std::string_view local) noexcept {
    return local_name(node.tag_name) == local && node.resolved_uri == uri;
}

bool has_attribute_name_in_nodes(const std::vector<xmp_node>& nodes,
    std::string_view uri, std::string_view local) noexcept {
    for (const auto& node : nodes) {
        if (node_is(node, uri, local)) return true;
        for (const auto& attr : node.attributes) {
            if (local_name(attr.name) == local && attr.resolved_uri == uri) return true;
        }
    }
    return false;
}

int get_global_attribute_u64(const std::vector<xmp_node>& nodes,
    std::string_view uri, std::string_view local, uint64_t& out_value) noexcept {
    bool found = false;
    uint64_t current = 0;
    for (const auto& node : nodes) {
        if (node_is(node, uri, local)) {
            if (node.text_value.empty()) return -1;
            uint64_t val = 0;
            if (!parse_u64_exact(node.text_value, val)) return -1;
            if (found) return -1;
            found = true;
            current = val;
        }
        for (const auto& attr : node.attributes) {
            if (local_name(attr.name) == local && attr.resolved_uri == uri) {
                uint64_t val = 0;
                if (!parse_u64_exact(attr.value, val)) return -1;
                if (found) return -1;
                found = true;
                current = val;
            }
        }
    }
    if (found) {
        out_value = current;
        return 1;
    }
    return 0;
}

int get_global_attribute_i64(const std::vector<xmp_node>& nodes,
    std::string_view uri, std::string_view local, int64_t& out_value) noexcept {
    bool found = false;
    int64_t current = 0;
    for (const auto& node : nodes) {
        if (node_is(node, uri, local)) {
            if (node.text_value.empty()) return -1;
            int64_t val = 0;
            if (!parse_i64_exact(node.text_value, val)) return -1;
            if (found) return -1;
            found = true;
            current = val;
        }
        for (const auto& attr : node.attributes) {
            if (local_name(attr.name) == local && attr.resolved_uri == uri) {
                int64_t val = 0;
                if (!parse_i64_exact(attr.value, val)) return -1;
                if (found) return -1;
                found = true;
                current = val;
            }
        }
    }
    if (found) {
        out_value = current;
        return 1;
    }
    return 0;
}

int get_global_attribute_string(const std::vector<xmp_node>& nodes,
    std::string_view uri, std::string_view local, std::string_view& out_value) noexcept {
    bool found = false;
    std::string_view current;
    for (const auto& node : nodes) {
        if (node_is(node, uri, local)) {
            if (node.text_value.empty() || found) return -1;
            found = true;
            current = node.text_value;
        }
        for (const auto& attr : node.attributes) {
            if (local_name(attr.name) == local && attr.resolved_uri == uri) {
                if (found) return -1;
                found = true;
                current = attr.value;
            }
        }
    }
    if (found) {
        out_value = current;
        return 1;
    }
    return 0;
}

bool parse_double_exact(std::string_view text, double& out_value) noexcept {
    if (text.empty()) return false;
    const char* first = text.data();
    const char* last = first + text.size();
    const auto parsed = std::from_chars(first, last, out_value, std::chars_format::general);
    return parsed.ec == std::errc{} && parsed.ptr == last && std::isfinite(out_value);
}

iso_metadata_parse_result get_iso_gainmap_metadata(const std::vector<xmp_node>& nodes,
    iso_gainmap_metadata& out_metadata) noexcept {
    static constexpr std::string_view uri = "http://ns.adobe.com/hdr-gain-map/1.0/";
    static constexpr std::string_view names[] = {
        "Version", "GainMapMin", "GainMapMax", "Gamma", "OffsetSDR", "OffsetHDR",
        "HDRCapacityMin", "HDRCapacityMax", "BaseRenditionIsHDR"
    };
    std::string_view values[std::size(names)]{};
    size_t found_count = 0;
    bool present[std::size(names)]{};
    for (size_t index = 0; index < std::size(names); ++index) {
        const int result = get_global_attribute_string(nodes, uri, names[index], values[index]);
        if (result < 0) return iso_metadata_parse_result::malformed;
        if (result > 0) {
            present[index] = true;
            ++found_count;
        }
    }
    if (found_count == 0) return iso_metadata_parse_result::absent;
    // An isolated version declaration is emitted by some HEIF producers as
    // a top-level marker while the complete metadata is cdsc-owned by the
    // GainMap image item. The full packet is selected separately below.
    if (found_count == 1 && present[0] && values[0] == "1.0") return iso_metadata_parse_result::marker_only;
    // Per ISO 21496-1 / Adobe Gain Map XMP spec, Version ("1.0"), GainMapMax, and HDRCapacityMax are
    // required; omitted optional attributes take normative defaults, while present empty attributes are malformed.
    if (!present[0] || values[0] != "1.0" || !present[2] || values[2].empty() || !present[7] || values[7].empty())
        return iso_metadata_parse_result::malformed;

    double min = 0.0, max = 0.0, gamma = 1.0, offset_sdr = 1.0 / 64.0, offset_hdr = 1.0 / 64.0;
    double capacity_min = 0.0, capacity_max = 0.0;
    bool base_is_hdr = false;
    if ((present[1] && (values[1].empty() || !parse_double_exact(values[1], min))) ||
        !parse_double_exact(values[2], max) ||
        (present[3] && (values[3].empty() || !parse_double_exact(values[3], gamma))) ||
        (present[4] && (values[4].empty() || !parse_double_exact(values[4], offset_sdr))) ||
        (present[5] && (values[5].empty() || !parse_double_exact(values[5], offset_hdr))) ||
        (present[6] && (values[6].empty() || !parse_double_exact(values[6], capacity_min))) ||
        !parse_double_exact(values[7], capacity_max))
        return iso_metadata_parse_result::malformed;

    if (present[8]) {
        const auto eq_ci = [](std::string_view a, std::string_view b) {
            if (a.size() != b.size()) return false;
            for (size_t i = 0; i < a.size(); ++i)
                if (std::tolower(static_cast<unsigned char>(a[i])) != std::tolower(static_cast<unsigned char>(b[i])))
                    return false;
            return true;
        };
        if (eq_ci(values[8], "True")) base_is_hdr = true;
        else if (eq_ci(values[8], "False")) base_is_hdr = false;
        else return iso_metadata_parse_result::malformed;
    }

    if (gamma <= 0.0 || min > max || offset_sdr < 0.0 || offset_hdr < 0.0 ||
        capacity_min < 0.0 || capacity_max <= capacity_min)
        return iso_metadata_parse_result::malformed;

    out_metadata = {};
    out_metadata.gain_map_min.fill(min);
    out_metadata.gain_map_max.fill(max);
    out_metadata.gamma.fill(gamma);
    out_metadata.offset_sdr.fill(offset_sdr);
    out_metadata.offset_hdr.fill(offset_hdr);
    out_metadata.hdr_capacity_min = capacity_min;
    out_metadata.hdr_capacity_max = capacity_max;
    out_metadata.base_rendition_is_hdr = base_is_hdr;
    return iso_metadata_parse_result::complete;
}

std::string get_attribute_value_in_nodes(const std::vector<xmp_node>& nodes,
    std::string_view uri, std::string_view local) {
    std::string_view val;
    if (get_global_attribute_string(nodes, uri, local, val) == 1) {
        return std::string(val);
    }
    return {};
}

node_property_result get_node_property_value_checked(
    const std::vector<xmp_node>& nodes, const xmp_node& node,
    std::string_view uri, std::string_view local, std::string_view& out_value) noexcept {
    bool found_attribute = false;
    bool found_element = false;
    std::string_view attribute_value;
    std::string_view element_value;
    for (const auto& attr : node.attributes) {
        if (local_name(attr.name) != local || attr.resolved_uri != uri) continue;
        if (found_attribute) return node_property_result::malformed;
        found_attribute = true;
        attribute_value = attr.value;
    }
    for (size_t child_index : node.children) {
        if (child_index >= nodes.size()) return node_property_result::malformed;
        const auto& child = nodes[child_index];
        if (!node_is(child, uri, local)) continue;
        if (found_element || !child.children.empty() || child.text_value.empty()) {
            return node_property_result::malformed;
        }
        found_element = true;
        element_value = child.text_value;
    }
    if (found_attribute && found_element) return node_property_result::malformed;
    if (!found_attribute && !found_element) return node_property_result::absent;
    out_value = found_attribute ? attribute_value : element_value;
    return node_property_result::present;
}

bool find_container_directory(const std::vector<xmp_node>& nodes,
    container_directory_info& out_dir, size_t owner_description) {
    out_dir = {};
    const xmp_node* dir_node = nullptr;
    for (const auto& node : nodes) {
        if (node_is(node, google_container_namespace, "Directory") &&
            (owner_description == k_no_parent ||
             xmp_node_is_descendant_of(nodes, node.node_index, owner_description))) {
            if (dir_node != nullptr) return false;
            dir_node = &node;
        }
    }
    if (!dir_node) return false;
    out_dir.directory_node_index = dir_node->node_index;

    const xmp_node* seq_node = nullptr;
    for (size_t child_idx : dir_node->children) {
        if (child_idx < nodes.size() && node_is(nodes[child_idx], rdf_namespace, "Seq")) {
            if (seq_node != nullptr) return false;
            seq_node = &nodes[child_idx];
        }
    }
    if (!seq_node) return false;
    out_dir.seq_node_index = seq_node->node_index;

    for (size_t seq_item_idx : seq_node->children) {
        if (seq_item_idx >= nodes.size()) return false;
        const xmp_node& seq_item = nodes[seq_item_idx];

        const xmp_node* item_node = nullptr;
        if (node_is(seq_item, google_container_namespace, "Item")) {
            item_node = &seq_item;
        } else if (node_is(seq_item, rdf_namespace, "li")) {
            size_t container_item_count = 0;
            for (size_t li_child_idx : seq_item.children) {
                if (li_child_idx < nodes.size() && node_is(nodes[li_child_idx], google_container_namespace, "Item")) {
                    ++container_item_count;
                    item_node = &nodes[li_child_idx];
                } else if (li_child_idx >= nodes.size()) {
                    return false;
                }
            }
            if (container_item_count > 1) return false;
            if (!item_node) {
                std::string_view ignored;
                const auto semantic_result = get_node_property_value_checked(
                    nodes, seq_item, google_item_namespace, "Semantic", ignored);
                const auto mime_result = get_node_property_value_checked(
                    nodes, seq_item, google_item_namespace, "Mime", ignored);
                if (semantic_result == node_property_result::malformed ||
                    mime_result == node_property_result::malformed) {
                    return false;
                }
                if (semantic_result == node_property_result::present ||
                    mime_result == node_property_result::present) {
                    item_node = &seq_item;
                }
            }
        } else {
            // Every member of the authoritative rdf:Seq must be a direct
            // Container:Item or an rdf:li containing exactly one such item.
            return false;
        }
        // Every rdf:li in the authoritative sequence must resolve to exactly
        // one Container:Item. Ignoring a malformed/shadow child lets an
        // attacker hide duplicate declarations behind a valid first item.
        if (!item_node) return false;

        container_item_info info{};
        info.node_index = item_node->node_index;
        auto semantic_result = get_node_property_value_checked(
            nodes, *item_node, google_item_namespace, "Semantic", info.semantic);
        if (semantic_result == node_property_result::malformed) return false;
        if (semantic_result == node_property_result::absent && item_node != &seq_item) {
            const auto parent_result = get_node_property_value_checked(
                nodes, seq_item, google_item_namespace, "Semantic", info.semantic);
            if (parent_result == node_property_result::malformed) return false;
            semantic_result = parent_result;
        } else if (semantic_result == node_property_result::present && item_node != &seq_item) {
            std::string_view shadow_value;
            const auto parent_result = get_node_property_value_checked(
                nodes, seq_item, google_item_namespace, "Semantic", shadow_value);
            if (parent_result != node_property_result::absent) return false;
        }
        auto mime_result = get_node_property_value_checked(
            nodes, *item_node, google_item_namespace, "Mime", info.mime);
        if (mime_result == node_property_result::malformed) return false;
        if (mime_result == node_property_result::absent && item_node != &seq_item) {
            const auto parent_result = get_node_property_value_checked(
                nodes, seq_item, google_item_namespace, "Mime", info.mime);
            if (parent_result == node_property_result::malformed) return false;
            mime_result = parent_result;
        } else if (mime_result == node_property_result::present && item_node != &seq_item) {
            std::string_view shadow_value;
            const auto parent_result = get_node_property_value_checked(
                nodes, seq_item, google_item_namespace, "Mime", shadow_value);
            if (parent_result != node_property_result::absent) return false;
        }
        std::string_view len_str;
        auto length_result = get_node_property_value_checked(
            nodes, *item_node, google_item_namespace, "Length", len_str);
        if (length_result == node_property_result::malformed) return false;
        if (length_result == node_property_result::absent && item_node != &seq_item) {
            const auto parent_result = get_node_property_value_checked(
                nodes, seq_item, google_item_namespace, "Length", len_str);
            if (parent_result == node_property_result::malformed) return false;
            length_result = parent_result;
        } else if (length_result == node_property_result::present && item_node != &seq_item) {
            std::string_view shadow_value;
            const auto parent_result = get_node_property_value_checked(
                nodes, seq_item, google_item_namespace, "Length", shadow_value);
            if (parent_result != node_property_result::absent) return false;
        }
        if (length_result == node_property_result::present) {
            if (parse_u64_exact(len_str, info.length)) {
                info.has_length = true;
            } else {
                info.malformed_length = true;
            }
        }
        std::string_view pad_str;
        auto padding_result = get_node_property_value_checked(
            nodes, *item_node, google_item_namespace, "Padding", pad_str);
        if (padding_result == node_property_result::malformed) return false;
        if (padding_result == node_property_result::absent && item_node != &seq_item) {
            const auto parent_result = get_node_property_value_checked(
                nodes, seq_item, google_item_namespace, "Padding", pad_str);
            if (parent_result == node_property_result::malformed) return false;
            padding_result = parent_result;
        } else if (padding_result == node_property_result::present && item_node != &seq_item) {
            std::string_view shadow_value;
            const auto parent_result = get_node_property_value_checked(
                nodes, seq_item, google_item_namespace, "Padding", shadow_value);
            if (parent_result != node_property_result::absent) return false;
        }
        if (padding_result == node_property_result::present) {
            if (parse_u64_exact(pad_str, info.padding)) {
                info.has_padding = true;
            } else {
                info.malformed_padding = true;
            }
        }
        if (info.semantic.empty() || info.mime.empty()) return false;
        out_dir.items.push_back(info);
    }

    return !out_dir.items.empty();
}

bool xmp_node_is_descendant_of(const std::vector<xmp_node>& nodes,
    size_t node_index, size_t ancestor_index) noexcept {
    if (node_index >= nodes.size() || ancestor_index >= nodes.size()) return false;
    size_t current = node_index;
    while (current != k_no_parent) {
        if (current == ancestor_index) return true;
        if (current >= nodes.size()) return false;
        current = nodes[current].parent_index;
    }
    return false;
}

bool xmp_name_is_protocol_marker(std::string_view uri, std::string_view local) noexcept {
    if (uri == google_container_namespace && (local == "Directory" || local == "Item")) return true;
    if (uri == google_item_namespace && (local == "Semantic" || local == "Mime" ||
            local == "Length" || local == "Padding")) return true;
    if (uri == google_camera_namespace &&
        (local == "MotionPhoto" || local == "MotionPhotoVersion" ||
         local == "MotionPhotoPresentationTimestampUs" || local == "MicroVideo" ||
         local == "MicroVideoVersion" || local == "MicroVideoOffset" ||
         local == "MicroVideoPresentationTimestampUs")) return true;
    if (uri == oppo_camera_namespace &&
        (local == "MotionPhotoOwner" || local == "VideoLength" ||
         local == "OLivePhotoVersion" || local == "MotionPhotoPrimaryPresentationTimestampUs" ||
         local == "MotionPhotoEnable")) return true;
    if (uri == vivo_camera_namespace &&
        (local == "VMotionPhotoVersion" ||
         local == "VMotionPhotoSource" || local == "VMotionPhotoFlags" ||
         local == "VMediaKitVersion")) return true;
    return false;
}

bool xmp_node_is_protocol_marker(const xmp_node& node) noexcept {
    if (xmp_name_is_protocol_marker(node.resolved_uri, local_name(node.tag_name))) return true;
    for (const auto& attribute : node.attributes) {
        if (xmp_name_is_protocol_marker(attribute.resolved_uri, local_name(attribute.name))) return true;
    }
    return false;
}

// XMP protocol properties and Container:Directory are authoritative only
// inside one rdf:Description.  Global first-match attribute reads must never
// combine fields from separate descriptions or from an unowned directory.
bool validate_xmp_protocol_ownership(const std::vector<xmp_node>& nodes,
    size_t& out_owner_description) noexcept {
    out_owner_description = k_no_parent;
    std::vector<size_t> descriptions;
    for (const auto& node : nodes) {
        if (node_is(node, rdf_namespace, "Description")) descriptions.push_back(node.node_index);
    }
    if (descriptions.empty()) {
        for (const auto& node : nodes) {
            if (xmp_node_is_protocol_marker(node)) return false;
        }
        return true;
    }

    std::vector<size_t> owners;
    for (const size_t description : descriptions) {
        bool has_marker = false;
        for (const auto& node : nodes) {
            if (xmp_node_is_descendant_of(nodes, node.node_index, description) &&
                xmp_node_is_protocol_marker(node)) {
                has_marker = true;
                break;
            }
        }
        if (has_marker) owners.push_back(description);
    }
    if (owners.size() > 1) return false;
    if (owners.empty()) return true;

    const size_t owner = owners.front();
    for (const auto& node : nodes) {
        if (xmp_node_is_protocol_marker(node) &&
            !xmp_node_is_descendant_of(nodes, node.node_index, owner)) return false;
    }
    out_owner_description = owner;
    return true;
}

} // namespace inspector_detail

} // namespace lpb::media
