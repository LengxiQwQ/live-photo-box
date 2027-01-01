#include "media/inspector/inspector_internal.h"

namespace lpb::media {

using namespace inspector_detail;

namespace {

bool append_xml_codepoint(uint32_t value, std::string& output) {
    if (!(value == 0x9 || value == 0xA || value == 0xD ||
            (value >= 0x20 && value <= 0xD7FF) ||
            (value >= 0xE000 && value <= 0xFFFD) ||
            (value >= 0x10000 && value <= 0x10FFFF))) {
        return false;
    }
    if (value <= 0x7F) {
        output.push_back(static_cast<char>(value));
    } else if (value <= 0x7FF) {
        output.push_back(static_cast<char>(0xC0 | (value >> 6)));
        output.push_back(static_cast<char>(0x80 | (value & 0x3F)));
    } else if (value <= 0xFFFF) {
        output.push_back(static_cast<char>(0xE0 | (value >> 12)));
        output.push_back(static_cast<char>(0x80 | ((value >> 6) & 0x3F)));
        output.push_back(static_cast<char>(0x80 | (value & 0x3F)));
    } else {
        output.push_back(static_cast<char>(0xF0 | (value >> 18)));
        output.push_back(static_cast<char>(0x80 | ((value >> 12) & 0x3F)));
        output.push_back(static_cast<char>(0x80 | ((value >> 6) & 0x3F)));
        output.push_back(static_cast<char>(0x80 | (value & 0x3F)));
    }
    return true;
}

bool decode_micamera_xml_attribute(std::string_view encoded, std::string& decoded) {
    if (encoded.size() > 64 * 1024) return false;
    decoded.clear();
    decoded.reserve(encoded.size());
    for (size_t index = 0; index < encoded.size();) {
        if (encoded[index] != '&') {
            decoded.push_back(encoded[index++]);
            continue;
        }
        const size_t semicolon = encoded.find(';', index + 1);
        if (semicolon == std::string_view::npos || semicolon - index > 12) return false;
        const std::string_view entity = encoded.substr(index + 1, semicolon - index - 1);
        if (entity == "amp") decoded.push_back('&');
        else if (entity == "lt") decoded.push_back('<');
        else if (entity == "gt") decoded.push_back('>');
        else if (entity == "quot") decoded.push_back('"');
        else if (entity == "apos") decoded.push_back('\'');
        else if (entity.size() > 1 && entity.front() == '#') {
            uint32_t codepoint = 0;
            const bool hexadecimal = entity.size() > 2 && (entity[1] == 'x' || entity[1] == 'X');
            const std::string_view digits = entity.substr(hexadecimal ? 2 : 1);
            if (digits.empty()) return false;
            const auto parsed = std::from_chars(digits.data(), digits.data() + digits.size(),
                codepoint, hexadecimal ? 16 : 10);
            if (parsed.ec != std::errc{} || parsed.ptr != digits.data() + digits.size() ||
                !append_xml_codepoint(codepoint, decoded)) return false;
        } else {
            return false;
        }
        index = semicolon + 1;
    }
    return true;
}

bool strip_optional_micamera_xml_declaration(std::string_view& xml) noexcept {
    if (xml.size() > 64 * 1024) return false;
    while (!xml.empty() && std::isspace(static_cast<unsigned char>(xml.front()))) xml.remove_prefix(1);
    if (xml.substr(0, 5) == "<?xml") {
        if (xml.size() <= 5 ||
            !std::isspace(static_cast<unsigned char>(xml[5]))) return false;
        const size_t declaration_end = xml.find("?>", 5);
        if (declaration_end == std::string_view::npos || declaration_end > 512) return false;
        const std::string_view declaration = xml.substr(5, declaration_end - 5);
        if (declaration.find('<') != std::string_view::npos ||
            declaration.find('?') != std::string_view::npos ||
            std::any_of(declaration.begin(), declaration.end(),
                [](char ch) { const unsigned char c = static_cast<unsigned char>(ch); return c < 0x20 && c != 9 && c != 10 && c != 13; })) {
            return false;
        }
        xml.remove_prefix(declaration_end + 2);
        while (!xml.empty() && std::isspace(static_cast<unsigned char>(xml.front()))) xml.remove_prefix(1);
    }
    return true;
}

bool micamera_description_has_no_assets(std::string_view xml) {
    // This documented camera-description form contains no referenced bytes.
    // Preserve its ordinary attributes; it is never an asset/range authority.
    if (!strip_optional_micamera_xml_declaration(xml)) return false;
    while (!xml.empty() && std::isspace(static_cast<unsigned char>(xml.back()))) xml.remove_suffix(1);
    size_t end=0;std::string_view name;std::vector<xmp_attribute> attributes;
    if(xml.size()>64*1024||!find_tag_end(xml,0,end)||end!=xml.size()||end<2||xml[end-2]!='/'||
       !parse_start_tag(xml,0,end,name,attributes)||name!="video_madrid_image")return false;
    const auto whitespace=[](std::string_view text){return std::all_of(text.begin(),text.end(),[](unsigned char c){return std::isspace(c)!=0;});};
    bool offset=false,length=false;size_t cursor=1+name.size();
    for(const auto& attribute:attributes) {
        const size_t at=static_cast<size_t>(attribute.name.data()-xml.data());
        if(at<=cursor||!whitespace(xml.substr(cursor,at-cursor))||attribute.name.find(':')!=std::string_view::npos||
           attribute.value.find('<')!=std::string_view::npos||
           std::any_of(attribute.value.begin(),attribute.value.end(),[](unsigned char c){return c<0x20&&c!=9&&c!=10&&c!=13;}))return false;
        std::string value_text;if(!decode_micamera_xml_attribute(attribute.value,value_text))return false;
        cursor=static_cast<size_t>(attribute.value.data()-xml.data())+attribute.value.size()+1;
        if(attribute.name=="offset"||attribute.name=="length") {
            uint64_t value=0;if(!parse_u64_exact(value_text,value)||value)return false;
            if(attribute.name=="offset")offset=true;else length=true;
        }
    }
    return offset&&length&&cursor<=xml.size()-2&&whitespace(xml.substr(cursor,xml.size()-2-cursor));
}

bool parse_micamera_xmpmeta_fragment(std::string_view xml, micamera_embedded_pair& out_pair) {
    out_pair = {};
    if (!strip_optional_micamera_xml_declaration(xml)) return false;
    size_t position = 0;
    const auto skip_space = [&]() {
        while (position < xml.size() && std::isspace(static_cast<unsigned char>(xml[position]))) ++position;
    };

    bool found_subimage = false;
    bool found_lenswatermark = false;
    while (true) {
        skip_space();
        if (position == xml.size()) break;
        size_t tag_end = 0;
        if (xml[position] != '<' || !find_tag_end(xml, position, tag_end) ||
            tag_end < 3 || xml[tag_end - 2] != '/') return false;

        std::string_view tag_name;
        std::vector<xmp_attribute> attributes;
        if (!parse_start_tag(xml, position, tag_end, tag_name, attributes) ||
            tag_name.find(':') != std::string_view::npos) return false;
        const bool is_subimage = tag_name == "subimage";
        const bool is_lenswatermark = tag_name == "lenswatermark";
        if ((!is_subimage && !is_lenswatermark) ||
            (is_subimage && found_subimage) || (is_lenswatermark && found_lenswatermark)) return false;

        micamera_embedded_item item;
        bool has_offset = false;
        bool has_length = false;
        std::vector<std::string_view> seen_attributes;
        seen_attributes.reserve(attributes.size());
        for (const auto& attribute : attributes) {
            if (attribute.name.find(':') != std::string_view::npos) return false;
            if (std::find(seen_attributes.begin(), seen_attributes.end(), attribute.name) != seen_attributes.end()) {
                return false;
            }
            seen_attributes.push_back(attribute.name);
            if (attribute.name == "offset") {
                has_offset = parse_u64_exact(attribute.value, item.offset);
                if (!has_offset) return false;
            } else if (attribute.name == "length") {
                has_length = parse_u64_exact(attribute.value, item.length);
                if (!has_length) return false;
            } else if (attribute.name == "width" || attribute.name == "height" ||
                attribute.name == "paddingx" || attribute.name == "paddingy" ||
                attribute.name == "rotation") {
                uint64_t ignored = 0;
                if (!parse_u64_exact(attribute.value, ignored) ||
                    ((attribute.name == "width" || attribute.name == "height") && ignored == 0)) return false;
            } else {
                // Ignore benign vendor/Leica/timestamp watermark attributes on <subimage>/<lenswatermark>,
                // while still rejecting malformed XML characters or invalid entities.
                if (attribute.value.find('<') != std::string_view::npos ||
                    std::any_of(attribute.value.begin(), attribute.value.end(),
                        [](unsigned char c) { return c < 0x20 && c != 9 && c != 10 && c != 13; })) {
                    return false;
                }
                std::string decoded_attr;
                if (!decode_micamera_xml_attribute(attribute.value, decoded_attr)) return false;
            }
        }
        if (!has_offset || !has_length || item.offset == 0 || item.length == 0 || item.length > item.offset) return false;

        if (is_subimage) {
            out_pair.subimage = item;
            found_subimage = true;
        } else {
            out_pair.lenswatermark = item;
            found_lenswatermark = true;
        }
        position = tag_end;
    }
    out_pair.has_subimage = found_subimage;
    out_pair.has_lenswatermark = found_lenswatermark;
    return found_subimage || found_lenswatermark;
}

// Google Motion Photo V2 HEIC stores the motion resource as the payload of a
// top-level mpvd box.  The box header is alignment/presentation framing and is
// not part of the declared video item length.  Keep this resolution entirely
// hierarchy-aware; no JPEG EOI or byte-tail signature is involved.
bool locate_google_heic_motion_payload(
    const std::vector<uint8_t>& data,
    size_t& out_primary_end,
    size_t& out_video_offset,
    size_t& out_video_length,
    isobmff_box_header& out_mpvd) noexcept {
    out_primary_end = 0;
    out_video_offset = 0;
    out_video_length = 0;
    out_mpvd = {};
    if (data.empty()) return false;

    size_t pos = 0;
    bool saw_ftyp = false;
    bool saw_meta = false;
    bool saw_mpvd = false;
    while (pos < data.size()) {
        isobmff_box_header box{};
        if (!try_read_box_header(data.data(), pos, data.size(), box)) return false;
        const bool is_ftyp = std::memcmp(data.data() + pos + 4, "ftyp", 4) == 0;
        const bool is_meta = std::memcmp(data.data() + pos + 4, "meta", 4) == 0;
        const bool is_mpvd = std::memcmp(data.data() + pos + 4, "mpvd", 4) == 0;
        if (pos == 0) {
            if (!is_ftyp) return false;
            saw_ftyp = true;
        } else if (is_ftyp) {
            return false;
        }
        if (is_meta) {
            if (saw_meta) return false;
            saw_meta = true;
        }
        if (is_mpvd) {
            if (saw_mpvd || box.size <= box.header_size) return false;
            if (pos + box.size != data.size()) return false;
            saw_mpvd = true;
            out_primary_end = pos;
            out_video_offset = pos + box.header_size;
            out_video_length = box.size - box.header_size;
            out_mpvd = box;
        }
        pos += box.size;
    }
    return saw_ftyp && saw_meta && saw_mpvd && out_primary_end > 0 &&
        out_video_offset <= data.size() && out_video_length <= data.size() - out_video_offset;
}

} // namespace

namespace inspector_detail {

// Returns 0 when absent, 1 for a uniquely owned and structurally valid claim,
// and -1 for any MiCamera:XMPMeta lookalike that cannot be proven exactly.
int parse_micamera_xmpmeta_claim(
    const std::vector<xmp_node>& nodes,
    const std::vector<uint8_t>& data,
    micamera_embedded_pair& out_pair, uint64_t full_length) {
    if (!full_length) full_length=data.size();
    if (full_length<data.size()) return -1;
    size_t candidate_count = 0;
    size_t exact_attribute_count = 0;
    std::string_view encoded_value;
    size_t owner_description = k_no_parent;
    for (const auto& node : nodes) {
        if (local_name(node.tag_name) == "XMPMeta") ++candidate_count;
        for (const auto& attribute : node.attributes) {
            if (local_name(attribute.name) != "XMPMeta") continue;
            ++candidate_count;
            if (attribute.resolved_uri == micamera_namespace) {
                ++exact_attribute_count;
                if (node_is(node, rdf_namespace, "Description")) {
                    encoded_value = attribute.value;
                    owner_description = node.node_index;
                }
            }
        }
    }
    if (candidate_count == 0) return 0;
    if (candidate_count != 1 || exact_attribute_count != 1 || owner_description == k_no_parent) return -1;

    std::string inner_xml;
    if (!decode_micamera_xml_attribute(encoded_value, inner_xml)) return -1;
    if(micamera_description_has_no_assets(inner_xml))return 0;
    if(!parse_micamera_xmpmeta_fragment(inner_xml, out_pair)) return -1;

    const auto bounded_jpeg_range = [&](const micamera_embedded_item& item, uint64_t& start) {
        if (item.offset > full_length || item.length > item.offset) return false;
        start = full_length - item.offset;
        return start<=data.size() && item.length <= data.size() - static_cast<size_t>(start);
    };
    uint64_t subimage_start = 0;
    uint64_t lenswatermark_start = 0;
    if (out_pair.has_subimage) {
        if (!bounded_jpeg_range(out_pair.subimage, subimage_start) ||
            !is_valid_jpeg_media_range(data.data(), data.size(), subimage_start, out_pair.subimage.length)) return -1;
    }
    if (out_pair.has_lenswatermark) {
        if (!bounded_jpeg_range(out_pair.lenswatermark, lenswatermark_start) ||
            !is_valid_png_media_range(data, lenswatermark_start, out_pair.lenswatermark.length)) return -1;
    }
    if (out_pair.has_subimage && out_pair.has_lenswatermark) {
        if (subimage_start >= lenswatermark_start ||
            subimage_start + out_pair.subimage.length != lenswatermark_start) return -1;
    }

    out_pair.owner_description = owner_description;
    if (out_pair.has_subimage) out_pair.subimage.offset = subimage_start;
    if (out_pair.has_lenswatermark) out_pair.lenswatermark.offset = lenswatermark_start;
    return 1;
}

bool google_v2_jpeg_ownership_is_structurally_valid(
    const std::vector<xmp_node>& nodes,
    size_t owner_description,
    const std::vector<uint8_t>& data,
    size_t jpeg_end,
    bool has_jpeg_end) {
    if (!has_attribute_name_in_nodes(nodes, google_camera_namespace, "MotionPhoto")) return false;

    std::string_view motion_photo_value;
    if (get_global_attribute_string(nodes, google_camera_namespace, "MotionPhoto", motion_photo_value) != 1 ||
        motion_photo_value != "1") {
        return false;
    }

    uint64_t version = 0;
    if (get_global_attribute_u64(nodes, google_camera_namespace, "MotionPhotoVersion", version) != 1 ||
        version != 1) {
        return false;
    }

    container_directory_info directory;
    if (!find_container_directory(nodes, directory, owner_description) || directory.items.empty() ||
        directory.items.front().semantic != "Primary") {
        return false;
    }

    const container_item_info* motion_item = nullptr;
    const container_item_info* gainmap_item = nullptr;
    size_t primary_count = 0;
    size_t motion_count = 0;
    size_t gainmap_count = 0;
    for (const auto& item : directory.items) {
        if (item.semantic == "Primary") {
            ++primary_count;
        } else if (item.semantic == "MotionPhoto") {
            ++motion_count;
            motion_item = &item;
        } else if (item.semantic == "GainMap") {
            ++gainmap_count;
            gainmap_item = &item;
        } else {
            return false;
        }
    }
    if (primary_count != 1 || motion_count != 1 || gainmap_count > 1 ||
        directory.items.back().semantic != "MotionPhoto" || motion_item == nullptr) {
        return false;
    }

    const container_item_info& primary_item = directory.items.front();
    if (primary_item.mime != "image/jpeg" || primary_item.malformed_length || primary_item.malformed_padding ||
        (motion_item->mime != "video/mp4" && motion_item->mime != "video/quicktime") ||
        !motion_item->has_length || motion_item->length == 0 || motion_item->malformed_length) {
        return false;
    }

    if (gainmap_item != nullptr &&
        (gainmap_item->mime != "image/jpeg" || !gainmap_item->has_length ||
         gainmap_item->length == 0 || gainmap_item->malformed_length)) {
        return false;
    }

    const uint64_t primary_size = data.size();
    const uint64_t motion_length = motion_item->length;
    if (motion_length >= primary_size) return false;
    const uint64_t video_offset = primary_size - motion_length;
    if (!is_valid_isobmff_media_range(data.data(), data.size(), video_offset, motion_length)) return false;

    uint64_t next_resource_offset = video_offset;
    if (gainmap_item != nullptr) {
        if (gainmap_item->length >= video_offset) return false;
        const uint64_t gainmap_offset = video_offset - gainmap_item->length;
        if (!is_valid_jpeg_media_range(data.data(), data.size(), gainmap_offset, gainmap_item->length)) return false;
        next_resource_offset = gainmap_offset;
    }

    uint64_t primary_length = 0;
    if (primary_item.has_length && primary_item.length > 0) {
        primary_length = primary_item.length;
        if (primary_length > next_resource_offset ||
            (primary_item.has_padding && primary_item.padding != next_resource_offset - primary_length) ||
            (!primary_item.has_padding && primary_length != next_resource_offset) ||
            !is_valid_jpeg_media_range(data.data(), data.size(), 0, primary_length)) {
            return false;
        }
    } else {
        if (!has_jpeg_end || jpeg_end > next_resource_offset) return false;
        primary_length = jpeg_end;
        if ((primary_item.has_padding && primary_item.padding != next_resource_offset - primary_length) ||
            (!primary_item.has_padding && primary_length != next_resource_offset)) {
            return false;
        }
    }

    return true;
}

lpb_result inspect_google_motion_photo_v2(
    lpb_context* context,
    const std::vector<uint8_t>& primary_data,
    uint64_t primary_size,
    lpb_image_container img_cont,
    uint64_t jpeg_end,
    bool has_jpeg_end,
    const std::vector<xmp_node>& nodes,
    size_t xmp_owner_description,
    int micamera_claim,
    const micamera_embedded_pair& micamera_pair,
    lpb_source_media_facts* out_facts,
    std::vector<lpb_confirmed_residue>* out_residues) noexcept
{
    set_inspection_status(context, LPB_INSPECTION_FAILURE_MALFORMED,
        LPB_INSPECTION_STAGE_PROTOCOL, LPB_CAPABILITY_GOOGLE_V2);

    std::string_view mp_val;
    int mp_res = get_global_attribute_string(nodes, google_camera_namespace, "MotionPhoto", mp_val);
    if (mp_res < 0) {
        set_error(context, "Conflicting or malformed MotionPhoto attributes in XMP.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    if (mp_res == 0 || mp_val != "1") {
        set_error(context, "Google Motion Photo is not enabled (MotionPhoto must be 1).");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    uint64_t mp_ver = 0;
    int mp_ver_res = get_global_attribute_u64(nodes, google_camera_namespace, "MotionPhotoVersion", mp_ver);
    if (mp_ver_res < 0) {
        set_error(context, "Conflicting or malformed MotionPhotoVersion attribute in XMP.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    if (mp_ver_res == 0) {
        set_error(context, "Google Motion Photo V2 missing MotionPhotoVersion attribute.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    if (mp_ver != 1) {
        set_error(context, "Unsupported Google Motion Photo version (must be 1).");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    // Resolve the authoritative Directory once before dispatching to
    // the HEIC or JPEG range validator. Both branches consume this
    // same parsed ownership graph.
    container_directory_info dir;
    if (!find_container_directory(nodes, dir, xmp_owner_description) || dir.items.empty()) {
        set_error(context, "Google Motion Photo V2 has MotionPhoto=1 but missing or malformed Container:Directory.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    if (img_cont == LPB_IMAGE_CONTAINER_HEIC) {
        size_t primary_end = 0;
        size_t video_offset = 0;
        size_t video_length = 0;
        isobmff_box_header mpvd_box{};
        if (!locate_google_heic_motion_payload(primary_data, primary_end,
                video_offset, video_length, mpvd_box) ||
            !is_valid_heic_container(context, primary_data.data(), primary_end) ||
            !is_valid_isobmff_media_range(primary_data.data(), primary_data.size(),
                video_offset, video_length)) {
            set_error(context, "Google Motion Photo V2 HEIC mpvd or video payload is malformed.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }

        const auto& heic_primary_item = dir.items[0];
        const container_item_info* heic_motion_item = nullptr;
        size_t heic_primary_count = 0;
        size_t heic_motion_count = 0;
        for (const auto& item : dir.items) {
            if (item.semantic == "Primary") {
                ++heic_primary_count;
            } else if (item.semantic == "MotionPhoto") {
                ++heic_motion_count;
                heic_motion_item = &item;
            } else {
                set_error(context, "Google Motion Photo V2 HEIC Container:Directory contains an unsupported item.");
                return LPB_RESULT_INVALID_ARGUMENT;
            }
        }
        const bool valid_heic_mime = heic_primary_item.mime == "image/heic" || heic_primary_item.mime == "image/heif";
        const bool valid_video_mime = heic_motion_item != nullptr &&
            (heic_motion_item->mime == "video/quicktime" || heic_motion_item->mime == "video/mp4");
        if (heic_primary_count != 1 || heic_motion_count != 1 ||
            dir.items.size() != 2 || heic_motion_item == nullptr ||
            dir.items.back().semantic != "MotionPhoto" ||
            !valid_heic_mime || !valid_video_mime ||
            heic_primary_item.malformed_length || heic_primary_item.malformed_padding ||
            !heic_motion_item->has_length || heic_motion_item->malformed_length ||
            heic_motion_item->length != video_length ||
            (heic_motion_item->has_padding && heic_motion_item->padding != 0)) {
            set_error(context, "Google Motion Photo V2 HEIC Container:Directory does not match mpvd ownership.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        if (heic_primary_item.has_length && heic_primary_item.length != 0 &&
            heic_primary_item.length != primary_end) {
            set_error(context, "Google Motion Photo V2 HEIC Primary length does not match the HEIF range.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        if (!heic_primary_item.has_padding ||
            primary_end > video_offset ||
            video_offset - primary_end != heic_primary_item.padding) {
            set_error(context, "Google Motion Photo V2 HEIC Primary padding does not match the mpvd framing header.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        if (!populate_heif_auxiliary(context, primary_data, out_facts, LPB_CAPABILITY_GOOGLE_V2)) {
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        if (!bind_gainmap_from_heif_auxiliary(context, out_facts)) {
            set_inspection_status(context, LPB_INSPECTION_FAILURE_AMBIGUOUS,
                LPB_INSPECTION_STAGE_CONTAINER, LPB_CAPABILITY_GOOGLE_V2);
            return LPB_RESULT_INVALID_ARGUMENT;
        }

        out_facts->protocol = LPB_SOURCE_PROTOCOL_GOOGLE_MOTION_PHOTO_V2;
        out_facts->primary_image.file_range.offset = 0;
        out_facts->primary_image.file_range.length = primary_end;
        out_facts->motion_video.is_present = 1;
        out_facts->motion_video.container = heic_motion_item->mime == "video/mp4"
            ? LPB_VIDEO_CONTAINER_MP4
            : LPB_VIDEO_CONTAINER_MOV;
        out_facts->motion_video.file_range.offset = video_offset;
        out_facts->motion_video.file_range.length = video_length;
        out_facts->protocol_tail_range.offset = primary_end;
        out_facts->protocol_tail_range.length = video_offset - primary_end;
        int64_t cover_time = 0;
        if (get_global_attribute_i64(nodes, google_camera_namespace,
                "MotionPhotoPresentationTimestampUs", cover_time) > 0) {
            out_facts->timing.cover_timestamp_us = cover_time;
        }
        if (out_residues) {
            if (has_attribute_name_in_nodes(nodes, google_camera_namespace, "MotionPhoto")) {
                std::string val = get_attribute_value_in_nodes(nodes, google_camera_namespace, "MotionPhoto");
                std::string fp = lpb::crypto::compute_xmp_property_fingerprint(
                    google_camera_namespace, "MotionPhoto", val);
                add_residue(out_residues, "google-v2-xmp-motionphoto",
                    LPB_SOURCE_PROTOCOL_GOOGLE_MOTION_PHOTO_V2, LPB_ARTIFACT_PRIMARY_IMAGE,
                    LPB_RESIDUE_XMP_PROPERTY, "GCamera:MotionPhoto", "MotionPhoto", fp.c_str());
            }
            if (has_attribute_name_in_nodes(nodes, google_camera_namespace, "MotionPhotoVersion")) {
                std::string val = get_attribute_value_in_nodes(nodes, google_camera_namespace, "MotionPhotoVersion");
                std::string fp = lpb::crypto::compute_xmp_property_fingerprint(
                    google_camera_namespace, "MotionPhotoVersion", val);
                add_residue(out_residues, "google-v2-xmp-version",
                    LPB_SOURCE_PROTOCOL_GOOGLE_MOTION_PHOTO_V2, LPB_ARTIFACT_PRIMARY_IMAGE,
                    LPB_RESIDUE_XMP_PROPERTY, "GCamera:MotionPhotoVersion", "MotionPhotoVersion", fp.c_str());
            }
            if (has_attribute_name_in_nodes(nodes, google_camera_namespace, "MotionPhotoPresentationTimestampUs")) {
                std::string val = get_attribute_value_in_nodes(nodes, google_camera_namespace, "MotionPhotoPresentationTimestampUs");
                std::string fp = lpb::crypto::compute_xmp_property_fingerprint(
                    google_camera_namespace, "MotionPhotoPresentationTimestampUs", val);
                add_residue(out_residues, "google-v2-xmp-pts",
                    LPB_SOURCE_PROTOCOL_GOOGLE_MOTION_PHOTO_V2, LPB_ARTIFACT_PRIMARY_IMAGE,
                    LPB_RESIDUE_XMP_PROPERTY, "GCamera:MotionPhotoPresentationTimestampUs",
                    "MotionPhotoPresentationTimestampUs", fp.c_str());
            }
            std::string fp_item = lpb::crypto::compute_xmp_container_item_fingerprint(
                heic_motion_item->semantic, heic_motion_item->mime,
                heic_motion_item->length, heic_motion_item->padding,
                heic_motion_item->has_padding);
            add_residue(out_residues, "google-v2-container-item-motionphoto",
                LPB_SOURCE_PROTOCOL_GOOGLE_MOTION_PHOTO_V2, LPB_ARTIFACT_PRIMARY_IMAGE,
                LPB_RESIDUE_XMP_CONTAINER_ITEM, "Item:Semantic=MotionPhoto", "MotionPhoto", fp_item.c_str());
            std::string fp_mpvd = lpb::crypto::compute_isobmff_box_fingerprint(
                "mpvd", mpvd_box.size, primary_data.data() + mpvd_box.start, mpvd_box.size);
            add_residue(out_residues, "google-v2-heic-box-mpvd",
                LPB_SOURCE_PROTOCOL_GOOGLE_MOTION_PHOTO_V2, LPB_ARTIFACT_PRIMARY_IMAGE,
                LPB_RESIDUE_ISOBMFF_BOX, "mpvd", "mpvd", fp_mpvd.c_str(),
                LPB_COORD_STRUCTURED_SELECTOR, LPB_REMOVAL_REBUILD_CONTAINER, 0);
        }
        return LPB_RESULT_OK;
    }
    if (img_cont != LPB_IMAGE_CONTAINER_JPEG) {
        set_error(context, "Google Motion Photo V2 requires JPEG container.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    const auto& pri_item = dir.items[0];
    if (pri_item.semantic != "Primary") {
        set_error(context, "Google Motion Photo V2 Container:Directory Primary item must be first.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    if (pri_item.mime.empty()) {
        set_error(context, "Google Motion Photo V2 Primary item missing required Mime attribute.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    if (pri_item.mime != "image/jpeg") {
        set_error(context, "Google Motion Photo V2 Primary item MIME must be image/jpeg for JPEG container.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    if (pri_item.malformed_length) {
        set_error(context, "Google Motion Photo V2 Primary item Length attribute is malformed.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    if (pri_item.malformed_padding) {
        set_error(context, "Google Motion Photo V2 Primary item Padding attribute is malformed.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    const container_item_info* motion_item = nullptr;
    const container_item_info* gainmap_item = nullptr;
    const container_item_info* original_item = nullptr;
    size_t primary_count = 0, motion_count = 0, gainmap_count = 0, original_count = 0;
    for (const auto& item : dir.items) {
        if (item.semantic == "Primary") {
            ++primary_count;
        } else if (item.semantic == "MotionPhoto") {
            ++motion_count;
            motion_item = &item;
        } else if (item.semantic == "GainMap") {
            ++gainmap_count;
            gainmap_item = &item;
        } else if (item.semantic == "Original") {
            ++original_count;
            original_item = &item;
        } else {
            set_error(context, "Google Motion Photo V2 Container:Directory contains unrecognized item.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }
    }

    if (primary_count != 1) {
        set_error(context, "Google Motion Photo V2 must have exactly one Primary item.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    if (motion_count != 1 || dir.items.back().semantic != "MotionPhoto") {
        set_error(context, "Google Motion Photo V2 must have exactly one MotionPhoto item as the last item.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    if (gainmap_count > 1) {
        set_error(context, "Google Motion Photo V2 Container:Directory contains duplicate GainMap items.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    if (original_count > 1) {
        set_error(context, "Google Motion Photo V2 Container:Directory contains duplicate Original items.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    if (motion_item->mime != "video/mp4" && motion_item->mime != "video/quicktime") {
        set_error(context, "Google Motion Photo V2 MotionPhoto item MIME must be video/mp4 or video/quicktime.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    if (!motion_item->has_length || motion_item->length == 0 || motion_item->malformed_length ||
        motion_item->malformed_padding || (motion_item->has_padding && motion_item->padding != 0)) {
        set_error(context, "Google Motion Photo V2 missing, malformed, or nonzero-padding MotionPhoto item.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    if (gainmap_item != nullptr) {
        if (gainmap_item->mime != "image/jpeg") {
            set_error(context, "Google Motion Photo V2 GainMap item MIME must be image/jpeg.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        if (!gainmap_item->has_length || gainmap_item->length == 0 || gainmap_item->malformed_length || gainmap_item->malformed_padding) {
            set_error(context, "Google Motion Photo V2 GainMap item length must be greater than zero.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }
    }

    if (original_item != nullptr) {
        if (original_item->mime != "image/jpeg") {
            set_error(context, "Google Motion Photo V2 Original item MIME must be image/jpeg.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        if (!original_item->has_length || original_item->length == 0 || original_item->malformed_length || original_item->malformed_padding) {
            set_error(context, "Google Motion Photo V2 Original item length must be greater than zero.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }
    }

    const uint64_t mp_vid_len = motion_item->length;
    if (mp_vid_len >= primary_size) {
        set_error(context, "Google Motion Photo V2 video length exceeds file size.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    const uint64_t vid_offset = primary_size - mp_vid_len;
    if (!is_valid_isobmff_media_range(primary_data.data(), primary_data.size(), vid_offset, mp_vid_len)) {
        set_error(context, "Google Motion Photo V2 video range is not a valid ISO-BMFF container.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    uint64_t next_resource_offset = vid_offset;
    uint64_t gm_offset = 0;
    uint64_t gm_len = 0;
    uint64_t orig_offset = 0;
    uint64_t orig_len = 0;
    for (size_t idx = dir.items.size() - 1; idx > 1; --idx) {
        const auto& item = dir.items[idx - 1];
        const uint64_t pad = item.has_padding ? item.padding : 0;
        if (pad >= next_resource_offset) {
            set_error(context, "Google Motion Photo V2 auxiliary item padding exceeds image offset.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        next_resource_offset -= pad;

        if (item.semantic == "Original") {
            orig_len = item.length;
            if (orig_len >= next_resource_offset) {
                set_error(context, "Google Motion Photo V2 Original length exceeds image offset.");
                return LPB_RESULT_INVALID_ARGUMENT;
            }
            orig_offset = next_resource_offset - orig_len;
            if (!is_valid_jpeg_or_composite_media_range(primary_data.data(), primary_data.size(), orig_offset, orig_len)) {
                set_error(context, "Google Motion Photo V2 Original range is not a valid JPEG.");
                return LPB_RESULT_INVALID_ARGUMENT;
            }
            next_resource_offset = orig_offset;
        } else if (item.semantic == "GainMap") {
            gm_len = item.length;
            if (gm_len >= next_resource_offset) {
                set_error(context, "Google Motion Photo V2 GainMap length exceeds image offset.");
                return LPB_RESULT_INVALID_ARGUMENT;
            }
            gm_offset = next_resource_offset - gm_len;
            if (!is_valid_jpeg_media_range(primary_data.data(), primary_data.size(), gm_offset, gm_len)) {
                set_error(context, "Google Motion Photo V2 GainMap range is not a valid JPEG.");
                return LPB_RESULT_INVALID_ARGUMENT;
            }
            next_resource_offset = gm_offset;
        }
    }

    uint64_t pri_len = 0;
    if (pri_item.has_length && pri_item.length > 0) {
        pri_len = pri_item.length;
        if (pri_len > next_resource_offset) {
            set_error(context, "Google Motion Photo V2 Primary item length exceeds next resource offset.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        if (pri_item.has_padding) {
            if (next_resource_offset < pri_len || pri_item.padding != next_resource_offset - pri_len) {
                set_error(context, "Google Motion Photo V2 Primary length + padding does not equal next resource offset.");
                return LPB_RESULT_INVALID_ARGUMENT;
            }
        } else {
            if (pri_len != next_resource_offset) {
                set_error(context, "Google Motion Photo V2 Primary length does not equal next resource offset.");
                return LPB_RESULT_INVALID_ARGUMENT;
            }
        }
        if (!is_valid_jpeg_media_range(primary_data.data(), primary_data.size(), 0, pri_len)) {
            set_error(context, "Google Motion Photo V2 Primary JPEG range is not a valid JPEG.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }
    } else {
        if (!has_jpeg_end || jpeg_end > next_resource_offset) {
            set_error(context, "Google Motion Photo V2 cannot determine valid Primary JPEG boundary.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        pri_len = jpeg_end;
        if (pri_item.has_padding) {
            if (next_resource_offset < pri_len || pri_item.padding != next_resource_offset - pri_len) {
                set_error(context, "Google Motion Photo V2 Primary jpeg_end + padding does not equal next resource offset.");
                return LPB_RESULT_INVALID_ARGUMENT;
            }
        } else {
            if (pri_len != next_resource_offset) {
                set_error(context, "Google Motion Photo V2 contains undeclared bytes between Primary JPEG and next resource.");
                return LPB_RESULT_INVALID_ARGUMENT;
            }
        }
    }

    if(micamera_claim>0) {
        if(micamera_pair.owner_description!=xmp_owner_description||gainmap_item||dir.items.size()!=2||
            micamera_pair.range_start()!=jpeg_end||
            micamera_pair.range_end()!=vid_offset||
            !publish_micamera_items(out_facts,primary_data,micamera_pair)) {
            set_error(context,"MiCamera assets do not uniquely own the complete V2 Primary padding.");
            set_inspection_status(context,LPB_INSPECTION_FAILURE_AMBIGUOUS,
                LPB_INSPECTION_STAGE_CONTAINER,LPB_CAPABILITY_GOOGLE_V2);
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        pri_len = vid_offset;
    }
    out_facts->protocol = LPB_SOURCE_PROTOCOL_GOOGLE_MOTION_PHOTO_V2;
    out_facts->motion_video.is_present = 1;
    out_facts->motion_video.container = (motion_item->mime == "video/quicktime") ? LPB_VIDEO_CONTAINER_MOV : LPB_VIDEO_CONTAINER_MP4;
    out_facts->motion_video.file_range.offset = vid_offset;
    out_facts->motion_video.file_range.length = mp_vid_len;

    if (gainmap_item != nullptr) {
        out_facts->gain_map.is_present = 1;
        out_facts->gain_map.container = LPB_IMAGE_CONTAINER_JPEG;
        out_facts->gain_map.file_range.offset = gm_offset;
        out_facts->gain_map.file_range.length = gm_len;
        if (!publish_gainmap_auxiliary(out_facts, primary_data, LPB_IMAGE_CONTAINER_JPEG,
                out_facts->gain_map.file_range)) {
            set_error(context, "Google Motion Photo GainMap could not be bound to an auxiliary identity.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }
    }

    if (original_item != nullptr) {
        if (!publish_auxiliary_item(
                out_facts, primary_data, LPB_IMAGE_CONTAINER_JPEG,
                { orig_offset, orig_len }, LPB_AUX_REPRESENTATION_MATERIALIZED,
                LPB_AUX_OWNER_PRIMARY, 0, "Original", "Original",
                "google-v2:container:item:Original", "primary:0", LPB_AUX_CODEC_JPEG)) {
            set_error(context, "Google Motion Photo Original could not be bound to a unique auxiliary identity.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }
    }

    out_facts->primary_image.file_range.offset = 0;
    out_facts->primary_image.file_range.length = pri_len;

    int64_t cover_time = 0;
    if (get_global_attribute_i64(nodes, google_camera_namespace, "MotionPhotoPresentationTimestampUs", cover_time) > 0) {
        out_facts->timing.cover_timestamp_us = cover_time;
    }

    if (out_residues) {
        if (has_attribute_name_in_nodes(nodes, google_camera_namespace, "MotionPhoto")) {
            std::string val = get_attribute_value_in_nodes(nodes, google_camera_namespace, "MotionPhoto");
            std::string fp = lpb::crypto::compute_xmp_property_fingerprint(google_camera_namespace, "MotionPhoto", val);
            add_residue(out_residues, "google-v2-xmp-motionphoto", LPB_SOURCE_PROTOCOL_GOOGLE_MOTION_PHOTO_V2,
                LPB_ARTIFACT_PRIMARY_IMAGE, LPB_RESIDUE_XMP_PROPERTY, "GCamera:MotionPhoto", "MotionPhoto", fp.c_str());
        }
        if (has_attribute_name_in_nodes(nodes, google_camera_namespace, "MotionPhotoVersion")) {
            std::string val = get_attribute_value_in_nodes(nodes, google_camera_namespace, "MotionPhotoVersion");
            std::string fp = lpb::crypto::compute_xmp_property_fingerprint(google_camera_namespace, "MotionPhotoVersion", val);
            add_residue(out_residues, "google-v2-xmp-version", LPB_SOURCE_PROTOCOL_GOOGLE_MOTION_PHOTO_V2,
                LPB_ARTIFACT_PRIMARY_IMAGE, LPB_RESIDUE_XMP_PROPERTY, "GCamera:MotionPhotoVersion", "MotionPhotoVersion", fp.c_str());
        }
        if (has_attribute_name_in_nodes(nodes, google_camera_namespace, "MotionPhotoPresentationTimestampUs")) {
            std::string val = get_attribute_value_in_nodes(nodes, google_camera_namespace, "MotionPhotoPresentationTimestampUs");
            std::string fp = lpb::crypto::compute_xmp_property_fingerprint(google_camera_namespace, "MotionPhotoPresentationTimestampUs", val);
            add_residue(out_residues, "google-v2-xmp-pts", LPB_SOURCE_PROTOCOL_GOOGLE_MOTION_PHOTO_V2,
                LPB_ARTIFACT_PRIMARY_IMAGE, LPB_RESIDUE_XMP_PROPERTY, "GCamera:MotionPhotoPresentationTimestampUs", "MotionPhotoPresentationTimestampUs", fp.c_str());
        }
        std::string fp_item = lpb::crypto::compute_xmp_container_item_fingerprint(
            motion_item->semantic, motion_item->mime, motion_item->length, motion_item->padding, motion_item->has_padding);
        add_residue(out_residues, "google-v2-container-item-motionphoto", LPB_SOURCE_PROTOCOL_GOOGLE_MOTION_PHOTO_V2,
            LPB_ARTIFACT_PRIMARY_IMAGE, LPB_RESIDUE_XMP_CONTAINER_ITEM, "Item:Semantic=MotionPhoto", "MotionPhoto", fp_item.c_str());
    }
    return LPB_RESULT_OK;
}

lpb_result inspect_google_micro_video_v1(
    lpb_context* context,
    const std::vector<uint8_t>& primary_data,
    uint64_t primary_size,
    uint64_t jpeg_end,
    bool has_jpeg_end,
    const std::vector<xmp_node>& nodes,
    size_t xmp_owner_description,
    int micamera_claim,
    const micamera_embedded_pair& micamera_pair,
    lpb_source_media_facts* out_facts,
    std::vector<lpb_confirmed_residue>* out_residues) noexcept
{
    set_inspection_status(context, LPB_INSPECTION_FAILURE_MALFORMED,
        LPB_INSPECTION_STAGE_PROTOCOL, LPB_CAPABILITY_GOOGLE_V1);
    uint64_t mv_val = 0;
    int mv_val_res = get_global_attribute_u64(nodes, google_camera_namespace, "MicroVideo", mv_val);
    if (mv_val_res < 0) {
        set_error(context, "Conflicting or malformed MicroVideo attribute in XMP.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    if (mv_val_res == 0) {
        set_error(context, "Google MicroVideo candidate missing required MicroVideo attribute.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    if (mv_val != 1) {
        set_error(context, "Google MicroVideo is not enabled (MicroVideo must be 1).");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    uint64_t mv_ver = 0;
    int mv_ver_res = get_global_attribute_u64(nodes, google_camera_namespace, "MicroVideoVersion", mv_ver);
    if (mv_ver_res < 0) {
        set_error(context, "Conflicting or malformed MicroVideoVersion attribute in XMP.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    if (mv_ver_res == 0) {
        set_error(context, "Google MicroVideo candidate missing MicroVideoVersion attribute.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    if (mv_ver != 1) {
        set_error(context, "Unsupported Google MicroVideo version (must be 1).");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    uint64_t mv_offset = 0;
    int mv_res = get_global_attribute_u64(nodes, google_camera_namespace, "MicroVideoOffset", mv_offset);
    if (mv_res < 0) {
        set_error(context, "Conflicting or malformed MicroVideoOffset attribute in XMP.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    if (mv_res == 0) {
        set_error(context, "Google MicroVideo candidate missing MicroVideoOffset attribute.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    if (mv_offset == 0 || mv_offset >= primary_size) {
        set_error(context, "Google MicroVideo V1 offset is zero or exceeds file size.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    const uint64_t vid_offset = primary_size - mv_offset;
    if (!is_valid_isobmff_media_range(primary_data.data(), primary_data.size(), vid_offset, mv_offset)) {
        set_error(context, "Google MicroVideo V1 video range is not a valid ISO-BMFF container.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    // The XMP offset identifies the video payload, not an opaque
    // extension of the JPEG. Keep the primary artifact at the
    // structurally validated JPEG boundary and account for any
    // report-observed inter-resource padding explicitly.
    if (!has_jpeg_end || jpeg_end > vid_offset ||
        !is_valid_jpeg_media_range(primary_data.data(), primary_data.size(), 0, jpeg_end)) {
        set_error(context, "Google MicroVideo V1 primary JPEG range is malformed or overlaps the video.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    if (micamera_claim > 0 &&
        (micamera_pair.owner_description != xmp_owner_description ||
         micamera_pair.range_start() != jpeg_end ||
         micamera_pair.range_end() != vid_offset)) {
        set_error(context, "MiCamera:XMPMeta does not exactly own the complete ordered Google MicroVideo V1 inter-resource gap.");
        set_inspection_status(context, LPB_INSPECTION_FAILURE_AMBIGUOUS,
            LPB_INSPECTION_STAGE_PROTOCOL, LPB_CAPABILITY_GOOGLE_V1);
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    if (micamera_claim > 0 && !publish_micamera_items(out_facts, primary_data, micamera_pair)) {
        set_error(context, "MiCamera embedded JPEG elements could not be bound to unique primary-owned auxiliary identities.");
        set_inspection_status(context, LPB_INSPECTION_FAILURE_AMBIGUOUS,
            LPB_INSPECTION_STAGE_CONTAINER, LPB_CAPABILITY_GOOGLE_V1);
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    out_facts->protocol = LPB_SOURCE_PROTOCOL_GOOGLE_MICRO_VIDEO_V1;
    out_facts->motion_video.is_present = 1;
    out_facts->motion_video.container = LPB_VIDEO_CONTAINER_MP4;
    out_facts->motion_video.file_range.offset = vid_offset;
    out_facts->motion_video.file_range.length = mv_offset;
    out_facts->primary_image.file_range.offset = 0;
    out_facts->primary_image.file_range.length = micamera_claim > 0 ? vid_offset : jpeg_end;
    if (micamera_claim == 0 && jpeg_end < vid_offset) {
        out_facts->protocol_tail_range.offset = jpeg_end;
        out_facts->protocol_tail_range.length = vid_offset - jpeg_end;
    }
    int64_t cover_time = 0;
    if (get_global_attribute_i64(nodes, google_camera_namespace, "MicroVideoPresentationTimestampUs", cover_time) > 0) {
        out_facts->timing.cover_timestamp_us = cover_time;
    }

    if (out_residues) {
        std::string val_mv = get_attribute_value_in_nodes(nodes, google_camera_namespace, "MicroVideo");
        std::string fp_mv = lpb::crypto::compute_xmp_property_fingerprint(google_camera_namespace, "MicroVideo", val_mv);
        add_residue(out_residues, "google-v1-xmp-microvideo", LPB_SOURCE_PROTOCOL_GOOGLE_MICRO_VIDEO_V1,
            LPB_ARTIFACT_PRIMARY_IMAGE, LPB_RESIDUE_XMP_PROPERTY, "GCamera:MicroVideo", "MicroVideo", fp_mv.c_str());

        std::string val_ver = get_attribute_value_in_nodes(nodes, google_camera_namespace, "MicroVideoVersion");
        std::string fp_ver = lpb::crypto::compute_xmp_property_fingerprint(google_camera_namespace, "MicroVideoVersion", val_ver);
        add_residue(out_residues, "google-v1-xmp-version", LPB_SOURCE_PROTOCOL_GOOGLE_MICRO_VIDEO_V1,
            LPB_ARTIFACT_PRIMARY_IMAGE, LPB_RESIDUE_XMP_PROPERTY, "GCamera:MicroVideoVersion", "MicroVideoVersion", fp_ver.c_str());

        std::string val_off = get_attribute_value_in_nodes(nodes, google_camera_namespace, "MicroVideoOffset");
        std::string fp_off = lpb::crypto::compute_xmp_property_fingerprint(google_camera_namespace, "MicroVideoOffset", val_off);
        add_residue(out_residues, "google-v1-xmp-offset", LPB_SOURCE_PROTOCOL_GOOGLE_MICRO_VIDEO_V1,
            LPB_ARTIFACT_PRIMARY_IMAGE, LPB_RESIDUE_XMP_PROPERTY, "GCamera:MicroVideoOffset", "MicroVideoOffset", fp_off.c_str());

        if (has_attribute_name_in_nodes(nodes, google_camera_namespace, "MicroVideoPresentationTimestampUs")) {
            std::string val_pts = get_attribute_value_in_nodes(nodes, google_camera_namespace, "MicroVideoPresentationTimestampUs");
            std::string fp_pts = lpb::crypto::compute_xmp_property_fingerprint(google_camera_namespace, "MicroVideoPresentationTimestampUs", val_pts);
            add_residue(out_residues, "google-v1-xmp-pts", LPB_SOURCE_PROTOCOL_GOOGLE_MICRO_VIDEO_V1,
                LPB_ARTIFACT_PRIMARY_IMAGE, LPB_RESIDUE_XMP_PROPERTY, "GCamera:MicroVideoPresentationTimestampUs", "MicroVideoPresentationTimestampUs", fp_pts.c_str());
        }
    }
    return LPB_RESULT_OK;
}

} // namespace inspector_detail

int observe_micamera_assets(const std::vector<uint8_t>& prefix, std::string_view packet,
    uint64_t full_length, lpb_media_range& subimage, lpb_media_range& watermark) noexcept {
    subimage={};watermark={};
    try {
        if(packet.empty())return 0;
        std::vector<xmp_node> nodes;
        if(!scan_xmp_tree(packet,nodes))return -1;
        micamera_embedded_pair pair;
        const int result=parse_micamera_xmpmeta_claim(nodes,prefix,pair,full_length);
        if(result==1){
            subimage=pair.has_subimage?lpb_media_range{pair.subimage.offset,pair.subimage.length}:lpb_media_range{};
            watermark=pair.has_lenswatermark?lpb_media_range{pair.lenswatermark.offset,pair.lenswatermark.length}:lpb_media_range{};
        }
        return result;
    }catch(...){return -1;}
}

bool remove_micamera_asset_description(std::string_view packet,std::string& output) noexcept {
    output.clear();
    try {
        std::vector<xmp_node> nodes;
        if(!scan_xmp_tree(packet,nodes))return false;
        const xmp_attribute* selected=nullptr;
        for(const auto& node:nodes) {
            if(local_name(node.tag_name)=="XMPMeta")return false;
            for(const auto& attr:node.attributes)if(local_name(attr.name)=="XMPMeta") {
                if(selected||attr.resolved_uri!=micamera_namespace||!node_is(node,rdf_namespace,"Description"))return false;
                selected=&attr;
            }
        }
        if(!selected)return false;
        std::string decoded;micamera_embedded_pair pair;
        if(!decode_micamera_xml_attribute(selected->value,decoded)||!parse_micamera_xmpmeta_fragment(decoded,pair))return false;
        const size_t first=static_cast<size_t>(selected->name.data()-packet.data());
        const size_t end=static_cast<size_t>(selected->value.data()-packet.data())+selected->value.size();
        if(first>=end||end>=packet.size()||(packet[end]!='"'&&packet[end]!='\''))return false;
        output=packet;output.erase(first,end+1-first);
        std::vector<xmp_node> observed;return scan_xmp_tree(output,observed);
    }catch(...){output.clear();return false;}
}

bool rebase_micamera_offsets_delta(std::string_view packet,int64_t delta,std::string& output) noexcept {
    output.clear();
    try {
        std::vector<xmp_node> nodes;
        if(!scan_xmp_tree(packet,nodes))return false;
        std::string_view encoded;size_t candidates=0;
        for(const auto& node:nodes){
            if(local_name(node.tag_name)=="XMPMeta")++candidates;
            for(const auto& attr:node.attributes)if(local_name(attr.name)=="XMPMeta"){
                ++candidates;
                if(attr.resolved_uri==micamera_namespace&&node_is(node,rdf_namespace,"Description"))encoded=attr.value;
            }
        }
        if(!candidates){output=packet;return true;}
        if(candidates!=1||encoded.empty())return false;
        std::string decoded;
        micamera_embedded_pair pair;
        if(!decode_micamera_xml_attribute(encoded,decoded))return false;
        if(micamera_description_has_no_assets(decoded)){output=packet;return true;}
        if(!parse_micamera_xmpmeta_fragment(decoded,pair))return false;
        // Only numeric coordinate values change. Keep the original escaped
        // fragment, whitespace, ordinary attributes and surrounding packet.
        std::string replacement(encoded);
        struct edit {size_t at,length;std::string text;};std::vector<edit> edits;
        std::vector<uint64_t> offsets;
        if(pair.has_subimage)offsets.push_back(pair.subimage.offset);
        if(pair.has_lenswatermark)offsets.push_back(pair.lenswatermark.offset);
        for(const auto old:offsets){
            uint64_t updated = 0;
            if (delta >= 0) {
                const uint64_t add = static_cast<uint64_t>(delta);
                if (old > UINT64_MAX - add) return false;
                updated = old + add;
            } else {
                const uint64_t sub = static_cast<uint64_t>(-(delta + 1)) + 1ULL;
                if (old < sub) return false;
                updated = old - sub;
            }
            const std::string needle="offset=&quot;"+std::to_string(old)+"&quot;";
            const size_t at=encoded.find(needle);
            if(at==std::string_view::npos||encoded.find(needle,at+needle.size())!=std::string_view::npos)return false;
            edits.push_back({at+13,std::to_string(old).size(),std::to_string(updated)});
        }
        std::sort(edits.begin(),edits.end(),[](const edit& a,const edit& b){return a.at>b.at;});
        for(const auto& edit:edits)replacement.replace(edit.at,edit.length,edit.text);
        output=packet;
        output.replace(static_cast<size_t>(encoded.data()-packet.data()),encoded.size(),replacement);
        return true;
    }catch(...){output.clear();return false;}
}

bool rebase_micamera_offsets(std::string_view packet,uint64_t appended_length,std::string& output) noexcept {
    if (appended_length > static_cast<uint64_t>(INT64_MAX)) { output.clear(); return false; }
    return rebase_micamera_offsets_delta(packet, static_cast<int64_t>(appended_length), output);
}

} // namespace lpb::media
