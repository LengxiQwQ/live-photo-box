#include "media/inspector/inspector_internal.h"

namespace lpb::media {

using namespace inspector_detail;

namespace inspector_detail {

std::vector<uint8_t> read_file_bytes(const char* path, size_t max_bytes,
    bool share_existing_writer) {
    if (!path) return {};
    auto p = utf8_to_path(path);
    // P3 holds a DELETE-capable lease over staged outputs until post-clean
    // inspection finishes.  Inspection is read-only, so it must explicitly
    // share DELETE instead of making the owner weaken that lease.
    HANDLE handle = CreateFileW(
        p.c_str(),
        GENERIC_READ,
        FILE_SHARE_READ | FILE_SHARE_DELETE | (share_existing_writer ? FILE_SHARE_WRITE : 0),
        nullptr,
        OPEN_EXISTING,
        FILE_ATTRIBUTE_NORMAL | FILE_FLAG_SEQUENTIAL_SCAN,
        nullptr);
    if (handle == INVALID_HANDLE_VALUE) return {};

    LARGE_INTEGER file_size{};
    if (!GetFileSizeEx(handle, &file_size) || file_size.QuadPart <= 0) {
        CloseHandle(handle);
        return {};
    }

    const auto size = static_cast<uint64_t>(file_size.QuadPart);
    if (size > static_cast<uint64_t>(std::numeric_limits<size_t>::max())) {
        CloseHandle(handle);
        return {};
    }

    size_t to_read = (max_bytes > 0 && max_bytes < static_cast<size_t>(size))
        ? max_bytes 
        : static_cast<size_t>(size);

    std::vector<uint8_t> buffer;
    try {
        buffer.resize(to_read);
    } catch (...) {
        // The opened source handle must not leak if vector allocation fails.
        CloseHandle(handle);
        throw;
    }
    size_t offset = 0;
    while (offset < to_read) {
        const DWORD requested = static_cast<DWORD>(std::min<size_t>(to_read - offset, 1024 * 1024));
        DWORD read = 0;
        if (!ReadFile(handle, buffer.data() + offset, requested, &read, nullptr) || read == 0) {
            CloseHandle(handle);
            return {};
        }
        offset += read;
    }

    CloseHandle(handle);
    return buffer;
}

uint64_t get_file_size(const char* path) {
    if (!path) return 0;
    auto p = utf8_to_path(path);
    std::error_code ec;
    auto size = fs::file_size(p, ec);
    return ec ? 0 : size;
}

std::string extract_xml_fragment(std::string_view sv) {
    const std::string start_tag = "<x:xmpmeta";
    const std::string end_tag = "</x:xmpmeta>";

    auto start_pos = sv.find(start_tag);
    if (start_pos != std::string_view::npos) {
        auto end_pos = sv.find(end_tag, start_pos);
        if (end_pos != std::string_view::npos) {
            return std::string(sv.substr(start_pos, end_pos + end_tag.length() - start_pos));
        }
    }

    const std::string rdf_start = "<rdf:RDF";
    const std::string rdf_end = "</rdf:RDF>";
    start_pos = sv.find(rdf_start);
    if (start_pos != std::string_view::npos) {
        auto end_pos = sv.find(rdf_end, start_pos);
        if (end_pos != std::string_view::npos) {
            return std::string(sv.substr(start_pos, end_pos + rdf_end.length() - start_pos));
        }
    }

    // Legal namespace aliases (including a bare RDF root) carry the same
    // semantics. Only accept a complete single root; never search opaque bytes
    // for another prefix or let a nested RDF node become the packet owner.
    while(!sv.empty()&&std::isspace(static_cast<unsigned char>(sv.front())))sv.remove_prefix(1);
    while(!sv.empty()&&std::isspace(static_cast<unsigned char>(sv.back())))sv.remove_suffix(1);
    std::vector<xmp_node> nodes;
    if(!scan_xmp_tree(sv,nodes,true)||nodes.empty())return {};
    const auto& root=nodes.front();
    if(root.tag_start!=0||root.parent_index!=k_no_parent||root.close_start==std::string_view::npos||
       sv.find('>',root.close_start)+1!=sv.size())return {};
    size_t roots=0,rdfs=0;
    for(const auto& node:nodes) {
        if(node.parent_index==k_no_parent)++roots;
        if(node_is(node,"http://www.w3.org/1999/02/22-rdf-syntax-ns#","RDF")) {
            if(node.node_index!=0&&!(node.parent_index==0&&node_is(root,"adobe:ns:meta/","xmpmeta")))return {};
            ++rdfs;
        }
    }
    if(roots==1&&rdfs==1&&(node_is(root,"adobe:ns:meta/","xmpmeta")||
        node_is(root,"http://www.w3.org/1999/02/22-rdf-syntax-ns#","RDF")))return std::string(sv);
    return {};
}

std::string extract_xmp_string(lpb_context* context, const std::vector<uint8_t>& data,
    lpb_image_container container, bool* out_invalid) {
    if (out_invalid) *out_invalid = false;
    if (container == LPB_IMAGE_CONTAINER_JPEG) {
        if (data.size() < 2 || data[0] != 0xFF || data[1] != 0xD8) return {};
        constexpr char xmp_header[] = "http://ns.adobe.com/xap/1.0/\0";
        // The literal has an explicit separator NUL plus the compiler-added
        // terminator; only the former belongs to the APP1 XMP header.
        constexpr size_t xmp_header_size = sizeof(xmp_header) - 1;
        size_t p = 2;
        while (p + 2 <= data.size()) {
            if (data[p] != 0xFF) return {};
            while (p < data.size() && data[p] == 0xFF) ++p;
            if (p >= data.size()) return {};
            const uint8_t marker = data[p++];
            if (marker == 0xDA || marker == 0xD9) break;
            if (marker == 0x00 || (marker >= 0xD0 && marker <= 0xD7)) continue;
            if (p + 2 > data.size()) return {};
            const size_t segment_length = (static_cast<size_t>(data[p]) << 8) | data[p + 1];
            if (segment_length < 2 || segment_length - 2 > data.size() - (p + 2)) return {};
            const size_t payload = p + 2;
            const size_t payload_size = segment_length - 2;
            if (marker == 0xE1 && payload_size >= xmp_header_size &&
                std::memcmp(data.data() + payload, xmp_header, xmp_header_size) == 0) {
                return extract_xml_fragment(std::string_view(
                    reinterpret_cast<const char*>(data.data() + payload + xmp_header_size),
                    payload_size - xmp_header_size));
            }
            p = payload + payload_size;
        }
        return {};
    }

    if (container == LPB_IMAGE_CONTAINER_HEIC) {
        size_t range_count = 0;
        const lpb_result count_result = lpb::containers::enumerate_xmp_items(
            context, data.data(), data.size(), nullptr, 0, &range_count);
        if (count_result != LPB_RESULT_BUFFER_TOO_SMALL || range_count == 0) return {};

        std::vector<lpb_media_range> ranges(range_count);
        if (lpb::containers::enumerate_xmp_items(context, data.data(), data.size(),
                ranges.data(), ranges.size(), &range_count) != LPB_RESULT_OK) {
            if (out_invalid) *out_invalid = true;
            return {};
        }

        std::string fallback;
        std::string relevant_packet;
        size_t motion_packet_count = 0;
        size_t relevant_packet_count = 0;
        for (const auto& range : ranges) {
            if (range.offset > data.size() || range.length > data.size() - static_cast<size_t>(range.offset)) {
                if (out_invalid) *out_invalid = true;
                return {};
            }
            const std::string packet = extract_xml_fragment(std::string_view(
                reinterpret_cast<const char*>(data.data() + static_cast<size_t>(range.offset)),
                static_cast<size_t>(range.length)));
            if (packet.empty()) {
                if (out_invalid) *out_invalid = true;
                return {};
            }

            if (fallback.empty()) fallback = packet;
            std::vector<xmp_node> packet_nodes;
            if (!scan_xmp_tree(packet, packet_nodes)) {
                if (out_invalid) *out_invalid = true;
                return {};
            }
            container_directory_info directory;
            bool has_motion_item = false;
            if (find_container_directory(packet_nodes, directory)) {
                for (const auto& item : directory.items) {
                    if (item.semantic == "MotionPhoto") {
                        has_motion_item = true;
                        break;
                    }
                }
            }
            const bool has_motion_attribute = has_attribute_name_in_nodes(
                packet_nodes, google_camera_namespace, "MotionPhoto");
            // Ownership and packet relevance must use the same namespace-aware
            // vocabulary; a vendor-only declaration must not hide behind the first item.
            const bool has_relevant_protocol_property = std::any_of(
                packet_nodes.begin(), packet_nodes.end(), xmp_node_is_protocol_marker);
            if (has_relevant_protocol_property) {
                ++relevant_packet_count;
                relevant_packet = packet;
            }
            if (has_motion_attribute || has_motion_item) {
                ++motion_packet_count;
            }
        }

        // Multiple RDF items are legal in HEIF.  A MotionPhoto packet is
        // authoritative only when exactly one candidate contains the formal
        // GCamera/Container motion declaration; otherwise fail closed.
        if (motion_packet_count > 1 || relevant_packet_count > 1 ||
            motion_packet_count > relevant_packet_count) {
            if (out_invalid) *out_invalid = true;
            return {};
        }
        // A single relevant packet is returned even when it is incomplete.
        // The protocol-specific validator must then reject the missing formal
        // fields instead of silently falling back to an unrelated first item.
        return relevant_packet_count == 1 ? relevant_packet : fallback;
    }
    return {};
}

// Returns the first structurally valid JPEG end marker. Bytes after this
// marker belong to an embedded payload/trailer and are not image bytes.
bool find_jpeg_end(const std::vector<uint8_t>& data, uint64_t& out_end) noexcept
{
    if (data.size() < 4 || data[0] != 0xFF || data[1] != 0xD8) return false;
    size_t pos = 2;
    while (pos + 1 < data.size())
    {
        if (data[pos] != 0xFF) return false;
        while (pos < data.size() && data[pos] == 0xFF) ++pos;
        if (pos >= data.size()) return false;
        uint8_t marker = data[pos++];
        if (marker == 0x00 || marker == 0xFF || marker == 0xD8 || (marker >= 0xD0 && marker <= 0xD7)) return false;
        if (marker == 0x01) continue; // TEM standalone marker
        if (marker == 0xD9) { out_end = pos; return true; }
        if (marker == 0xDA)
        {
            if (pos + 2 > data.size()) return false;
            const size_t len = (static_cast<size_t>(data[pos]) << 8) | data[pos + 1];
            if (len < 2 || len > data.size() - pos) return false;
            pos += len;
            bool reentered_marker = false;
            while (pos + 1 < data.size())
            {
                if (data[pos] == 0xFF)
                {
                    size_t mpos = pos + 1;
                    while (mpos < data.size() && data[mpos] == 0xFF) ++mpos;
                    if (mpos >= data.size()) return false;
                    const uint8_t scan_marker = data[mpos];
                    if (scan_marker == 0xD9) { out_end = mpos + 1; return true; }
                    if (scan_marker == 0x00 || (scan_marker >= 0xD0 && scan_marker <= 0xD7))
                    { pos = mpos + 1; continue; }
                    // Inter-scan marker (Progressive JPEG DHT/SOS/DRI/etc.): return to outer marker parser.
                    pos = mpos - 1;
                    reentered_marker = true;
                    break;
                }
                ++pos;
            }
            if (reentered_marker) continue;
            return false;
        }
        if (pos + 2 > data.size()) return false;
        const size_t len = (static_cast<size_t>(data[pos]) << 8) | data[pos + 1];
        if (len < 2 || len > data.size() - pos) return false;
        pos += len;
    }
    return false;
}

bool is_valid_jpeg_media_range(
    const uint8_t* data,
    size_t total_size,
    uint64_t offset,
    uint64_t length) noexcept
{
    if (!data || offset > total_size || length < 4 || length > total_size - static_cast<size_t>(offset)) return false;
    const size_t start = static_cast<size_t>(offset);
    const size_t end = start + static_cast<size_t>(length);
    if (data[start] != 0xFF || data[start + 1] != 0xD8) return false;

    size_t pos = start + 2;
    while (pos + 1 < end)
    {
        if (data[pos] != 0xFF) return false;
        while (pos < end && data[pos] == 0xFF) ++pos;
        if (pos >= end) return false;
        uint8_t marker = data[pos++];
        if (marker == 0x00 || marker == 0xFF || marker == 0xD8 || (marker >= 0xD0 && marker <= 0xD7)) return false;
        if (marker == 0x01) continue; // TEM standalone marker
        if (marker == 0xD9)
        {
            while (pos < end && (data[pos] == 0x00 || data[pos] == 0xFF)) ++pos;
            return pos == end;
        }
        if (marker == 0xDA)
        {
            if (pos + 2 > end) return false;
            const size_t len = (static_cast<size_t>(data[pos]) << 8) | data[pos + 1];
            if (len < 2 || len > end - pos) return false;
            pos += len;
            bool reentered_marker = false;
            while (pos + 1 < end)
            {
                if (data[pos] == 0xFF)
                {
                    size_t mpos = pos + 1;
                    while (mpos < end && data[mpos] == 0xFF) ++mpos;
                    if (mpos >= end) return false;
                    const uint8_t scan_marker = data[mpos];
                    if (scan_marker == 0xD9)
                    {
                        pos = mpos + 1;
                        while (pos < end && (data[pos] == 0x00 || data[pos] == 0xFF)) ++pos;
                        return pos == end;
                    }
                    if (scan_marker == 0x00 || (scan_marker >= 0xD0 && scan_marker <= 0xD7))
                    {
                        pos = mpos + 1;
                        continue;
                    }
                    // Inter-scan marker (Progressive JPEG): resume outer marker loop.
                    pos = mpos - 1;
                    reentered_marker = true;
                    break;
                }
                ++pos;
            }
            if (reentered_marker) continue;
            return false;
        }
        if (pos + 2 > end) return false;
        const size_t len = (static_cast<size_t>(data[pos]) << 8) | data[pos + 1];
        if (len < 2 || len > end - pos) return false;
        pos += len;
    }
    return false;
}

bool is_valid_png_media_range(
    const std::vector<uint8_t>& data,
    uint64_t offset,
    uint64_t length) noexcept {
    static constexpr uint8_t signature[] = { 0x89, 'P', 'N', 'G', 0x0D, 0x0A, 0x1A, 0x0A };
    if (offset > data.size() || length > static_cast<uint64_t>(data.size()) - offset) return false;

    const size_t start = static_cast<size_t>(offset);
    const size_t end = start + static_cast<size_t>(length);
    if (length < sizeof(signature) ||
        std::memcmp(data.data() + start, signature, sizeof(signature)) != 0) return false;

    size_t position = start + sizeof(signature);
    bool first_chunk = true;
    bool found_idat = false;
    while (position < end) {
        if (end - position < 12) return false;
        const uint32_t chunk_length = read_be32u(data.data() + position);
        const uint8_t* chunk_type = data.data() + position + 4;
        if (static_cast<uint64_t>(chunk_length) > static_cast<uint64_t>(end - position - 12)) return false;
        const size_t chunk_end = position + 12 + static_cast<size_t>(chunk_length);

        if (first_chunk) {
            if (std::memcmp(chunk_type, "IHDR", 4) != 0 || chunk_length != 13 ||
                read_be32u(data.data() + position + 8) == 0 ||
                read_be32u(data.data() + position + 12) == 0) return false;
            first_chunk = false;
        } else if (std::memcmp(chunk_type, "IHDR", 4) == 0) {
            return false;
        }

        if (std::memcmp(chunk_type, "IDAT", 4) == 0) found_idat = true;
        if (std::memcmp(chunk_type, "IEND", 4) == 0) {
            return chunk_length == 0 && found_idat && chunk_end == end;
        }
        position = chunk_end;
    }

    return false;
}

bool is_valid_jpeg_or_composite_media_range(
    const uint8_t* data,
    size_t total_size,
    uint64_t offset,
    uint64_t length) noexcept
{
    if (!data || offset > total_size || length < 4 || length > total_size - static_cast<size_t>(offset)) return false;
    size_t cur = static_cast<size_t>(offset);
    const size_t end = cur + static_cast<size_t>(length);
    while (cur < end) {
        if (cur + 4 > end || data[cur] != 0xFF || data[cur + 1] != 0xD8) return false;
        size_t pos = cur + 2;
        bool found_eoi = false;
        while (pos + 1 < end) {
            if (data[pos] != 0xFF) return false;
            while (pos < end && data[pos] == 0xFF) ++pos;
            if (pos >= end) return false;
            uint8_t marker = data[pos++];
            if (marker == 0x00 || marker == 0xFF || marker == 0xD8 || (marker >= 0xD0 && marker <= 0xD7)) return false;
            if (marker == 0x01) continue; // TEM standalone marker
            if (marker == 0xD9) {
                while (pos + 1 < end && data[pos] == 0xFF && data[pos + 1] == 0xFF) ++pos;
                found_eoi = true;
                cur = pos;
                break;
            }
            if (marker == 0xDA) {
                if (pos + 2 > end) return false;
                const size_t len = (static_cast<size_t>(data[pos]) << 8) | data[pos + 1];
                if (len < 2 || len > end - pos) return false;
                pos += len;
                bool reentered = false;
                while (pos + 1 < end) {
                    if (data[pos] == 0xFF) {
                        size_t mpos = pos + 1;
                        while (mpos < end && data[mpos] == 0xFF) ++mpos;
                        if (mpos >= end) return false;
                        const uint8_t scan_marker = data[mpos];
                        if (scan_marker == 0xD9) {
                            pos = mpos + 1;
                            while (pos + 1 < end && data[pos] == 0xFF && data[pos + 1] == 0xFF) ++pos;
                            found_eoi = true;
                            cur = pos;
                            break;
                        }
                        if (scan_marker == 0x00 || (scan_marker >= 0xD0 && scan_marker <= 0xD7)) {
                            pos = mpos + 1;
                            continue;
                        }
                        pos = mpos - 1;
                        reentered = true;
                        break;
                    }
                    ++pos;
                }
                if (reentered) continue;
                break;
            }
            if (pos + 2 > end) return false;
            const size_t len = (static_cast<size_t>(data[pos]) << 8) | data[pos + 1];
            if (len < 2 || len > end - pos) return false;
            pos += len;
        }
        if (!found_eoi) return false;
    }
    while (cur < end && (data[cur] == 0x00 || data[cur] == 0xFF)) ++cur;
    return cur == end;
}

bool jpeg_xmp_structure_invalid(const std::vector<uint8_t>& data,
    std::vector<std::string>* out_packets,
    lpb_inspection_failure_category* out_failure) {
    if (out_failure) *out_failure = LPB_INSPECTION_FAILURE_AMBIGUOUS;
    if (out_packets) out_packets->clear();
    if (data.size() < 2 || data[0] != 0xFF || data[1] != 0xD8) return false;
    constexpr char header[] = "http://ns.adobe.com/xap/1.0/\0";
    constexpr size_t header_size = sizeof(header) - 1;
    constexpr char extension_header[] = "http://ns.adobe.com/xmp/extension/\0";
    constexpr size_t extension_header_size = sizeof(extension_header) - 1;
    struct extension_chunk { std::string guid; uint32_t total{}; uint32_t offset{}; std::vector<uint8_t> bytes; };
    size_t p = 2; size_t packet_count = 0; std::string standard_xml;
    std::vector<extension_chunk> extensions;
    while (p + 2 <= data.size()) {
        if (data[p] != 0xFF) return true;
        while (p < data.size() && data[p] == 0xFF) ++p;
        if (p >= data.size()) return true;
        const uint8_t marker = data[p++];
        if (marker == 0xDA || marker == 0xD9) break;
        if (marker == 0x00 || (marker >= 0xD0 && marker <= 0xD7)) continue;
        if (p + 2 > data.size()) return true;
        const size_t length = (static_cast<size_t>(data[p]) << 8) | data[p + 1];
        if (length < 2 || length - 2 > data.size() - (p + 2)) return true;
        const size_t payload = p + 2, payload_size = length - 2;
        if (marker == 0xE1 && payload_size >= header_size && std::memcmp(data.data() + payload, header, header_size) == 0) {
            ++packet_count;
            const std::string xml = extract_xml_fragment(std::string_view(reinterpret_cast<const char*>(data.data() + payload + header_size), payload_size - header_size));
            std::vector<xmp_node> nodes;
            if (xml.empty() || !scan_xmp_tree(xml, nodes)) {
                return true;
            }
            if (!standard_xml.empty()) return true;
            standard_xml = xml;
        } else if (marker == 0xE1 && payload_size >= extension_header_size + 32 + 8 &&
                   std::memcmp(data.data() + payload, extension_header, extension_header_size) == 0) {
            const size_t fields = payload + extension_header_size;
            std::string guid(reinterpret_cast<const char*>(data.data() + fields), 32);
            for (char c : guid) if (!std::isxdigit(static_cast<unsigned char>(c))) return true;
            const uint32_t total = (static_cast<uint32_t>(data[fields + 32]) << 24) |
                (static_cast<uint32_t>(data[fields + 33]) << 16) |
                (static_cast<uint32_t>(data[fields + 34]) << 8) | data[fields + 35];
            const uint32_t offset = (static_cast<uint32_t>(data[fields + 36]) << 24) |
                (static_cast<uint32_t>(data[fields + 37]) << 16) |
                (static_cast<uint32_t>(data[fields + 38]) << 8) | data[fields + 39];
            const size_t chunk_start = fields + 40;
            const size_t chunk_size = payload + payload_size - chunk_start;
            if (total == 0 || offset > total || chunk_size > static_cast<size_t>(total - offset)) return true;
            for (const auto& prior : extensions) {
                if (prior.guid == guid && prior.total != total) return true;
                if (prior.guid == guid && prior.offset == offset) return true;
            }
            extensions.push_back({ std::move(guid), total, offset,
                std::vector<uint8_t>(data.begin() + static_cast<std::ptrdiff_t>(chunk_start),
                    data.begin() + static_cast<std::ptrdiff_t>(chunk_start + chunk_size)) });
        }
        p = payload + payload_size;
    }
    if (packet_count > 1) return true;
    if (extensions.empty()) {
        if (out_packets && !standard_xml.empty()) out_packets->push_back(standard_xml);
        return false;
    }
    if (standard_xml.empty() || standard_xml.find(extensions.front().guid) == std::string::npos) return true;
    const std::string& guid = extensions.front().guid;
    const uint32_t total = extensions.front().total;
    for (const auto& chunk : extensions) if (chunk.guid != guid || chunk.total != total) return true;
    // Complete non-overlapping coverage cannot contain more bytes than the
    // actual APP1 payloads. Check this before allocating a declared-size buffer.
    uint64_t supplied_bytes = 0;
    for (const auto& chunk : extensions) supplied_bytes += chunk.bytes.size();
    if (supplied_bytes != total) {
        if (out_failure) *out_failure = LPB_INSPECTION_FAILURE_MALFORMED;
        return true;
    }
    std::vector<uint8_t> reconstructed(total, 0);
    std::vector<uint8_t> covered(total, 0);
    for (const auto& chunk : extensions) {
        for (size_t i = 0; i < chunk.bytes.size(); ++i) {
            const size_t at = static_cast<size_t>(chunk.offset) + i;
            if (covered[at] != 0) return true;
            covered[at] = 1;
            reconstructed[at] = chunk.bytes[i];
        }
    }
    for (uint8_t bit : covered) if (bit == 0) return true;
    const std::string extended_xml(reinterpret_cast<const char*>(reconstructed.data()), reconstructed.size());
    std::vector<xmp_node> extended_nodes;
    if (extended_xml.empty() || !scan_xmp_tree(extended_xml, extended_nodes)) return true;
    if (out_packets) {
        out_packets->reserve(2);
        out_packets->push_back(standard_xml);
        out_packets->push_back(extended_xml);
    }
    return false;
}

bool is_valid_heic_container(lpb_context* context, const uint8_t* data, size_t size) noexcept {
    (void)context;
    if (!data || size < 12) return false;
    size_t pos = 0;
    bool saw_ftyp = false;
    while (pos < size) {
        isobmff_box_header box{};
        if (!try_read_box_header(data, pos, size, box)) return false;
        if (pos == 0) {
            if (std::memcmp(data + pos + 4, "ftyp", 4) != 0) return false;
            saw_ftyp = true;
        }
        pos += box.size;
    }
    if (!saw_ftyp || pos != size) return false;

    // The authoritative auxiliary graph is enumerated later when facts are
    // published.  The primary container gate remains structural here so
    // metadata-only HEIFs without an auxiliary relation remain readable.
    return true;
}

bool is_valid_mov_container(const uint8_t* data, size_t size) noexcept {
    // MOV may legally omit ftyp, but still needs an actual video track and
    // sample tables.  The validator is hierarchy-aware and does not accept
    // arbitrary box-type byte hits.
    return is_valid_mov_media_range(data, size, 0, size);
}

bool contains_text(std::span<const uint8_t> data, std::string_view value)
{
    if (value.empty() || data.size() < value.size()) return false;
    const auto* begin = data.data();
    const auto* end = begin + data.size();
    return std::search(begin, end, value.begin(), value.end()) != end;
}

void add_residue(
    std::vector<lpb_confirmed_residue>* out_residues,
    const char* id,
    lpb_source_protocol owner_protocol,
    lpb_media_artifact_kind artifact_role,
    lpb_residue_structure_kind structure_kind,
    const char* selector,
    const char* expected_semantic,
    const char* expected_fingerprint,
    lpb_coordinate_space coordinate_space,
    lpb_residue_removal_mode removal_mode,
    int32_t required_after_extraction)
{
    if (!out_residues) return;
    lpb_confirmed_residue r{};
    r.struct_size = sizeof(lpb_confirmed_residue);
    strncpy_s(r.residue_id, id, _TRUNCATE);
    r.owner_protocol = owner_protocol;
    r.artifact_role = artifact_role;
    r.structure_kind = structure_kind;
    strncpy_s(r.selector, selector, _TRUNCATE);
    if (expected_semantic) strncpy_s(r.expected_semantic, expected_semantic, _TRUNCATE);
    if (expected_fingerprint) strncpy_s(r.expected_fingerprint, expected_fingerprint, _TRUNCATE);
    r.coordinate_space = coordinate_space;
    r.removal_mode = removal_mode;
    r.required_after_extraction = required_after_extraction;
    out_residues->push_back(r);
}

bool publish_auxiliary_item(
    lpb_source_media_facts* facts,
    std::span<const uint8_t> source_data,
    lpb_image_container container,
    lpb_media_range range,
    lpb_auxiliary_representation representation,
    lpb_auxiliary_ownership ownership,
    uint32_t item_id,
    const char* relationship,
    const char* semantic,
    const char* stable_identity,
    const char* owner_identity,
    lpb_auxiliary_codec codec,
    int32_t source_index) noexcept {
    if (!facts || facts->auxiliary_count >= 8 || range.length == 0 || !relationship ||
        !semantic || !stable_identity || !owner_identity ||
        range.offset > source_data.size() || range.length > source_data.size() - static_cast<size_t>(range.offset)) return false;
    const uint32_t auxiliary_index = facts->auxiliary_count;
    auto& item = facts->auxiliary_items[auxiliary_index];
    item.struct_size = sizeof(lpb_auxiliary_item_facts);
    item.is_present = 1;
    item.container = container;
    item.representation = representation;
    item.ownership = ownership;
    item.item_id = item_id == 0 ? auxiliary_index + 1 : item_id;
    item.file_range = range;
    strncpy_s(item.relationship, relationship, _TRUNCATE);
    item.codec = codec;
    item.source_index = source_index;
    lpb::crypto::sha256_buffer(source_data.data() + static_cast<size_t>(range.offset),
        static_cast<size_t>(range.length), item.sha256);
    strncpy_s(item.stable_identity, stable_identity, _TRUNCATE);
    strncpy_s(item.owner_identity, owner_identity, _TRUNCATE);
    strncpy_s(item.semantic, semantic, _TRUNCATE);
    ++facts->auxiliary_count;

    return true;
}

bool publish_micamera_embedded_items(
    lpb_source_media_facts* facts,
    const std::vector<uint8_t>& source_data,
    const micamera_embedded_pair& pair) noexcept {
    return publish_auxiliary_item(
            facts, source_data, LPB_IMAGE_CONTAINER_JPEG,
            { pair.subimage.offset, pair.subimage.length },
            LPB_AUX_REPRESENTATION_EMBEDDED, LPB_AUX_OWNER_PRIMARY, 0,
            "micamera-xmpmeta-subimage", "MiCameraSubimage",
            "micamera:xmpmeta:subimage", "primary:0", LPB_AUX_CODEC_JPEG) &&
        publish_auxiliary_item(
            facts, source_data, LPB_IMAGE_CONTAINER_JPEG,
            { pair.lenswatermark.offset, pair.lenswatermark.length },
            LPB_AUX_REPRESENTATION_EMBEDDED, LPB_AUX_OWNER_PRIMARY, 0,
            "micamera-xmpmeta-lenswatermark", "MiCameraLensWatermark",
            "micamera:xmpmeta:lenswatermark", "primary:0", LPB_AUX_CODEC_COPY);
}

bool publish_gainmap_auxiliary(lpb_source_media_facts* facts,
    const std::vector<uint8_t>& source_data,
    lpb_image_container container, lpb_media_range range,
    lpb_auxiliary_representation representation,
    lpb_auxiliary_ownership ownership,
    uint32_t item_id,
    const char* relationship,
    const char* stable_identity) noexcept {
    const uint32_t next_index = facts ? facts->auxiliary_count : 0;
    const uint32_t auxiliary_index = next_index;
    std::string generated_identity = "auxiliary:gainmap:" + std::to_string(next_index);
    if (!publish_auxiliary_item(
            facts, source_data, container, range, representation, ownership, item_id,
            relationship, "GainMap", stable_identity ? stable_identity : generated_identity.c_str(),
            ownership == LPB_AUX_OWNER_PRIMARY ? "primary:0" : "auxiliary:0",
            container == LPB_IMAGE_CONTAINER_JPEG ? LPB_AUX_CODEC_JPEG : LPB_AUX_CODEC_HEVC)) {
        return false;
    }

    auto& gain_map = facts->gain_map;
    gain_map.struct_size = sizeof(lpb_gainmap_item_facts);
    gain_map.is_present = 1;
    gain_map.container = container;
    gain_map.representation = static_cast<int32_t>(representation);
    gain_map.ownership = static_cast<int32_t>(ownership);
    gain_map.owner_artifact_role = ownership == LPB_AUX_OWNER_PRIMARY
        ? LPB_ARTIFACT_PRIMARY_IMAGE : LPB_ARTIFACT_AUXILIARY_ITEM;
    gain_map.auxiliary_index = auxiliary_index;
    gain_map.item_id = facts->auxiliary_items[auxiliary_index].item_id;
    gain_map.file_range = range;
    strncpy_s(gain_map.relationship, relationship, _TRUNCATE);
    return true;
}

bool publish_preservation_carrier(
    lpb_source_media_facts* facts,
    const std::vector<uint8_t>& source_data,
    lpb_preservation_carrier_kind kind,
    lpb_media_range range,
    const char* stable_identity,
    const char* semantic,
    const char* owner_identity,
    const char* relationship,
    int32_t source_index,
    lpb_image_container container,
    lpb_auxiliary_codec codec,
    lpb_media_artifact_kind artifact_role) noexcept {
    if (!facts || facts->preservation_carrier_count >= 8 || range.length == 0 ||
        !stable_identity || !semantic || !owner_identity || !relationship ||
        range.offset > source_data.size() || range.length > source_data.size() - static_cast<size_t>(range.offset)) {
        return false;
    }
    auto& carrier = facts->preservation_carriers[facts->preservation_carrier_count];
    carrier = {};
    carrier.struct_size = sizeof(lpb_preservation_carrier_facts);
    carrier.is_present = 1;
    carrier.kind = kind;
    carrier.source_index = source_index;
    carrier.artifact_role = artifact_role;
    carrier.container = container;
    carrier.codec = codec;
    carrier.file_range = range;
    lpb::crypto::sha256_buffer(source_data.data() + static_cast<size_t>(range.offset),
        static_cast<size_t>(range.length), carrier.sha256);
    strncpy_s(carrier.stable_identity, stable_identity, _TRUNCATE);
    strncpy_s(carrier.semantic, semantic, _TRUNCATE);
    strncpy_s(carrier.owner_identity, owner_identity, _TRUNCATE);
    strncpy_s(carrier.relationship, relationship, _TRUNCATE);
    ++facts->preservation_carrier_count;
    return true;
}

} // namespace inspector_detail

lpb_image_container detect_image_container(std::span<const uint8_t> header) noexcept {
    if (header.size() >= 2 && header[0] == 0xFF && header[1] == 0xD8) {
        return LPB_IMAGE_CONTAINER_JPEG;
    }
    if (header.size() >= 12 && header[4] == 'f' && header[5] == 't' && header[6] == 'y' && header[7] == 'p') {
        std::string_view brand(reinterpret_cast<const char*>(header.data() + 8), 4);
        if (brand == "heic" || brand == "heix" || brand == "heim" || brand == "heis" ||
            brand == "mif1" || brand == "msf1") {
            return LPB_IMAGE_CONTAINER_HEIC;
        }
    }
    return LPB_IMAGE_CONTAINER_UNKNOWN;
}

lpb_video_container detect_video_container(std::span<const uint8_t> header) noexcept {
    if (header.size() >= 12 && header[4] == 'f' && header[5] == 't' && header[6] == 'y' && header[7] == 'p') {
        std::string_view brand(reinterpret_cast<const char*>(header.data() + 8), 4);
        if (brand == "qt  ") return LPB_VIDEO_CONTAINER_MOV;
        return LPB_VIDEO_CONTAINER_MP4;
    }
    // Some iPhone QuickTime files omit ftyp and begin with the standard
    // 8-byte wide placeholder followed by mdat.  The complete probe later
    // validates moov/mdat and tracks; this header-level classification only
    // needs to recognize the container for dual-file Apple inspection.
    if (header.size() >= 16 &&
        header[4] == 'w' && header[5] == 'i' && header[6] == 'd' && header[7] == 'e' &&
        header[12] == 'm' && header[13] == 'd' && header[14] == 'a' && header[15] == 't') {
        return LPB_VIDEO_CONTAINER_MOV;
    }
    if (header.size() >= 8 && header[4] == 'm' && header[5] == 'o' && header[6] == 'o' && header[7] == 'v') {
        return LPB_VIDEO_CONTAINER_MOV;
    }
    return LPB_VIDEO_CONTAINER_UNKNOWN;
}

} // namespace lpb::media
