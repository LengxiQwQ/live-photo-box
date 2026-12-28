#include "media/inspector/inspector_internal.h"

namespace lpb::media {

using namespace inspector_detail;

namespace {

int check_samsung_sef_jpeg(
    lpb_context* context,
    const std::vector<uint8_t>& data,
    uint64_t& out_video_offset,
    uint64_t& out_video_len)
{
    lpb_result res = lpb_samsung_sef_parse(context, data.data(), data.size(), &out_video_offset, &out_video_len);
    if (res == LPB_RESULT_OK) {
        return 1;
    }
    if (context != nullptr) {
        std::scoped_lock lock(context->error_mutex);
        if (context->last_error == "MotionPhoto_Data entry not found in SEF.") {
            context->last_error.clear();
            return 0;
        }
    }
    return -1;
}

bool check_samsung_sef_heic(
    const std::vector<uint8_t>& data,
    uint64_t& out_video_offset,
    uint64_t& out_video_len,
    isobmff_box_header& out_sefd_box)
{
    out_sefd_box = {};
    size_t pos = 0;
    bool found_mpvd = false;
    bool found_sefd = false;
    isobmff_box_header sefd_box{};
    uint64_t video_offset = 0;
    uint64_t video_length = 0;
    while (pos + 8 <= data.size()) {
        isobmff_box_header box{};
        if (!try_read_box_header(data.data(), pos, data.size(), box)) return false;
        if (std::memcmp(data.data() + pos + 4, "mpvd", 4) == 0) {
            if (found_mpvd) return false;
            found_mpvd = true;
            const size_t candidate_video_start = pos + box.header_size;
            size_t candidate_video_end = pos + box.size;
            size_t nested_pos = candidate_video_start;
            while (nested_pos < candidate_video_end) {
                isobmff_box_header nested{};
                if (!try_read_box_header(data.data(), nested_pos, candidate_video_end, nested)) return false;
                if (std::memcmp(data.data() + nested_pos + 4, "sefd", 4) == 0) {
                    if (found_sefd) return false;
                    if (nested_pos + nested.size != pos + box.size) return false;
                    found_sefd = true;
                    sefd_box = nested;
                    candidate_video_end = nested_pos;
                    break;
                }
                nested_pos += nested.size;
            }
            if (candidate_video_end <= candidate_video_start ||
                !is_valid_isobmff_media_range(data.data(), data.size(), candidate_video_start,
                    candidate_video_end - candidate_video_start)) return false;
            video_offset = candidate_video_start;
            video_length = candidate_video_end - candidate_video_start;
        } else if (std::memcmp(data.data() + pos + 4, "sefd", 4) == 0) {
            if (found_sefd || box.header_size != 8) return false;
            found_sefd = true;
            sefd_box = box;
        }
        pos += box.size;
    }
    if (!found_mpvd || !found_sefd || pos != data.size() || sefd_box.size < 16) return false;

    const auto le16 = [&](size_t at) noexcept -> uint16_t {
        return static_cast<uint16_t>(data[at]) | (static_cast<uint16_t>(data[at + 1]) << 8);
    };
    const auto le32 = [&](size_t at) noexcept -> uint32_t {
        return static_cast<uint32_t>(data[at]) | (static_cast<uint32_t>(data[at + 1]) << 8) |
            (static_cast<uint32_t>(data[at + 2]) << 16) | (static_cast<uint32_t>(data[at + 3]) << 24);
    };
    const size_t sefd_end = sefd_box.start + sefd_box.size;
    const size_t footer = sefd_end - 8;
    if (std::memcmp(data.data() + footer + 4, "SEFT", 4) != 0) return false;
    const uint32_t total_size = le32(footer);
    if (total_size < 12 || static_cast<uint64_t>(total_size) > sefd_box.size - 8) return false;
    const size_t sefh = footer - static_cast<size_t>(total_size);
    if (sefh < sefd_box.start + sefd_box.header_size || sefh + 12 > footer ||
        std::memcmp(data.data() + sefh, "SEFH", 4) != 0) return false;
    const uint32_t count = le32(sefh + 8);
    if (count > (footer - (sefh + 12)) / 12 || sefh + 12 + static_cast<size_t>(count) * 12 != footer) return false;

    bool found_motion = false;
    std::vector<std::pair<size_t, size_t>> payloads;
    for (uint32_t i = 0; i < count; ++i) {
        const size_t entry = sefh + 12 + static_cast<size_t>(i) * 12;
        const uint16_t prefix = le16(entry);
        const uint16_t marker = le16(entry + 2);
        const uint32_t offset = le32(entry + 4);
        const uint32_t size = le32(entry + 8);
        if (size < 8 || static_cast<uint64_t>(offset) > sefh || size > offset) return false;
        const size_t payload = sefh - static_cast<size_t>(offset);
        const size_t payload_end = payload + static_cast<size_t>(size);
        if (payload < sefd_box.start + sefd_box.header_size || payload_end > sefh ||
            le16(payload) != prefix || le16(payload + 2) != marker) return false;
        for (const auto& range : payloads) {
            if (payload < range.second && range.first < payload_end) return false;
        }
        payloads.emplace_back(payload, payload_end);
        const uint32_t name_size = le32(payload + 4);
        if (name_size > size - 8) return false;
        if (marker == 0x0A30) {
            if (found_motion || prefix != 0 || name_size != 16 || size != 36 ||
                std::memcmp(data.data() + payload + 8, "MotionPhoto_Data", 16) != 0 ||
                std::memcmp(data.data() + payload + 24, "mpv2", 4) != 0 ||
                read_be32u(data.data() + payload + 28) != video_offset ||
                read_be32u(data.data() + payload + 32) != video_length) return false;
            found_motion = true;
        }
    }
    if (found_motion) {
        out_video_offset = video_offset;
        out_video_len = video_length;
        out_sefd_box = sefd_box;
    }
    return found_motion;
}

// Parse the complete Samsung directory and return only non-MotionPhoto
// entries.  The directory/index itself is returned separately as a carrier;
// the motion entries are source-protocol residue and are deliberately not
// represented as preservation data.
bool collect_samsung_sef_preservation_entries(
    const std::vector<uint8_t>& data,
    uint64_t trailer_offset,
    bool reject_motion_entries,
    size_t& out_sefh,
    std::vector<samsung_sef_preservation_entry>& out_entries) noexcept {
    out_sefh = 0;
    out_entries.clear();
    if (trailer_offset > data.size() || data.size() - static_cast<size_t>(trailer_offset) < 16) return false;

    const size_t start = static_cast<size_t>(trailer_offset);
    const size_t end = data.size();
    const size_t footer = end - 8;
    if (std::memcmp(data.data() + footer + 4, "SEFT", 4) != 0) return false;

    const auto read_le16 = [&](size_t at) noexcept -> uint16_t {
        return static_cast<uint16_t>(data[at]) | (static_cast<uint16_t>(data[at + 1]) << 8);
    };
    const auto read_le32 = [&](size_t at) noexcept -> uint32_t {
        return static_cast<uint32_t>(data[at]) |
            (static_cast<uint32_t>(data[at + 1]) << 8) |
            (static_cast<uint32_t>(data[at + 2]) << 16) |
            (static_cast<uint32_t>(data[at + 3]) << 24);
    };

    const uint32_t total_size = read_le32(footer);
    const size_t trailer_length = end - start;
    if (total_size < 12 || static_cast<uint64_t>(total_size) > trailer_length - 8) return false;
    const size_t sefh = footer - static_cast<size_t>(total_size);
    if (sefh < start || sefh + 12 > footer || std::memcmp(data.data() + sefh, "SEFH", 4) != 0) return false;

    const uint32_t entry_count = read_le32(sefh + 8);
    if (entry_count > (footer - (sefh + 12)) / 12 ||
        sefh + 12 + static_cast<size_t>(entry_count) * 12 != footer) return false;

    std::vector<std::pair<size_t, size_t>> payload_ranges;
    std::vector<std::string> identities;
    payload_ranges.reserve(entry_count);
    out_entries.reserve(entry_count);
    identities.reserve(entry_count);

    for (uint32_t i = 0; i < entry_count; ++i) {
        const size_t directory_entry = sefh + 12 + static_cast<size_t>(i) * 12;
        const uint16_t prefix = read_le16(directory_entry);
        const uint16_t marker = read_le16(directory_entry + 2);
        const uint32_t back_offset = read_le32(directory_entry + 4);
        const uint32_t payload_size = read_le32(directory_entry + 8);
        if (payload_size < 8 || static_cast<uint64_t>(back_offset) > static_cast<uint64_t>(sefh - start) ||
            payload_size > back_offset) return false;

        const size_t payload = sefh - static_cast<size_t>(back_offset);
        if (payload < start || payload > sefh - static_cast<size_t>(payload_size)) return false;
        const size_t payload_end = payload + static_cast<size_t>(payload_size);
        if (read_le16(payload) != prefix || read_le16(payload + 2) != marker) return false;
        for (const auto& prior : payload_ranges) {
            if (payload < prior.second && prior.first < payload_end) return false;
        }
        payload_ranges.emplace_back(payload, payload_end);

        const uint32_t name_size = read_le32(payload + 4);
        if (name_size > payload_size - 8) return false;
        std::string name(reinterpret_cast<const char*>(data.data() + payload + 8), name_size);

        const bool is_motion_data = marker == 0x0A30;
        const bool is_motion_version = marker == 0x0A31;
        const bool is_motion_autoplay = marker == 0x0A33;
        if (is_motion_data || is_motion_version || is_motion_autoplay) {
            if (reject_motion_entries) return false;
            if (is_motion_data) {
                if (prefix != 0 || name_size != 16 || payload_size < 24 || name != "MotionPhoto_Data" ||
                    !is_valid_isobmff_media_range(data.data(), data.size(), payload + 24, payload_size - 24)) {
                    return false;
                }
            } else if (is_motion_version) {
                if (prefix != 0 || name_size != 19 || payload_size < 31 || name != "MotionPhoto_Version") {
                    return false;
                }
            } else {
                const bool valid_name = (name_size == 20 && name == "MotionPhoto_AutoPlay") ||
                    (name_size == 21 && name.size() == 21 && std::memcmp(name.data(), "MotionPhoto_AutoPlay\0", 21) == 0);
                if (prefix != 0 || !valid_name || payload_size <= 8 + name_size ||
                    !is_valid_isobmff_media_range(data.data(), data.size(), payload + 8 + name_size, payload_size - 8 - name_size)) {
                    return false;
                }
            }
            continue;
        }

        const std::string identity = "samsung:sef:entry:" + std::to_string(marker) + ":" + name;
        if (identity.size() >= 96 || name.size() >= 96 ||
            std::find(identities.begin(), identities.end(), identity) != identities.end()) return false;
        identities.push_back(identity);
        out_entries.push_back(samsung_sef_preservation_entry{ marker, payload, payload_size, std::move(name) });
    }

    out_sefh = sefh;
    return true;
}

// Samsung JPEG keeps the Google Motion Photo directory in XMP, but its
// private SEF trailer places the MotionPhoto_Data payload after additional
// trailer entries.  Therefore the GainMap cannot be located by subtracting
// all Item:Length values from the SEF video offset.  The formal ownership
// relation for this layout is:
//
//   JPEG EOI | GainMap(Item:Length) | Primary:Padding | SEF video
//
// The SEF parser supplies the authoritative video range; this helper only
// publishes a GainMap when the XMP directory and both independent ranges agree
// exactly.  0 = no declared GainMap, 1 = published, -1 = malformed/shadowed
// declaration.
int bind_samsung_jpeg_gainmap(
    lpb_context* context,
    const std::vector<uint8_t>& data,
    uint64_t jpeg_end,
    uint64_t video_offset,
    uint64_t video_length,
    lpb_source_media_facts* facts) noexcept {
    if (!context || !facts || jpeg_end > data.size() ||
        video_offset > data.size() || video_length > data.size() - video_offset) {
        return -1;
    }

    const std::string xmp = extract_xmp_string(context, data, LPB_IMAGE_CONTAINER_JPEG);
    if (xmp.empty()) return 0;

    std::vector<xmp_node> nodes;
    if (!scan_xmp_tree(xmp, nodes)) {
        set_error(context, "Samsung JPEG XMP directory is malformed.");
        return -1;
    }

    container_directory_info directory;
    if (!find_container_directory(nodes, directory)) {
        if (has_attribute_name_in_nodes(nodes, google_camera_namespace, "MotionPhoto")) {
            set_error(context, "Samsung JPEG MotionPhoto XMP directory is malformed.");
            return -1;
        }
        return 0;
    }

    const container_item_info* primary = nullptr;
    const container_item_info* gainmap = nullptr;
    const container_item_info* motion = nullptr;
    size_t primary_count = 0;
    size_t gainmap_count = 0;
    size_t motion_count = 0;
    for (const auto& item : directory.items) {
        if (item.semantic == "Primary") {
            ++primary_count;
            primary = &item;
        } else if (item.semantic == "GainMap") {
            ++gainmap_count;
            gainmap = &item;
        } else if (item.semantic == "MotionPhoto") {
            ++motion_count;
            motion = &item;
        } else {
            set_error(context, "Samsung JPEG XMP directory contains an unsupported item.");
            return -1;
        }
    }

    if (primary_count != 1 || motion_count != 1 || directory.items.front().semantic != "Primary" ||
        directory.items.back().semantic != "MotionPhoto" ||
        (gainmap_count > 1) || (gainmap_count != 0 && directory.items.size() != 3) ||
        (gainmap_count == 0 && directory.items.size() != 2) ||
        primary == nullptr || motion == nullptr ||
        primary->mime != "image/jpeg" || motion->mime != "video/mp4") {
        set_error(context, "Samsung JPEG XMP directory has duplicate, shadowed, or malformed ownership.");
        return -1;
    }

    if (gainmap == nullptr) return 0;
    if (directory.items[1].semantic != "GainMap" || gainmap->mime != "image/jpeg" ||
        !gainmap->has_length || gainmap->malformed_length || gainmap->length == 0 ||
        !primary->has_padding || primary->malformed_padding ||
        primary->malformed_length ||
        !motion->has_length || motion->malformed_length || motion->length == 0 ||
        (primary->has_length && primary->length != 0 && primary->length != jpeg_end) ||
        (motion->has_padding && (motion->malformed_padding || motion->padding != 0)) ||
        gainmap->length > std::numeric_limits<uint64_t>::max() - jpeg_end) {
        set_error(context, "Samsung JPEG GainMap XMP declaration is malformed.");
        return -1;
    }

    const uint64_t gainmap_offset = jpeg_end;
    const uint64_t gainmap_end = gainmap_offset + gainmap->length;
    if (gainmap_end > data.size() || video_offset < gainmap_end ||
        video_offset - gainmap_end != primary->padding ||
        !is_valid_jpeg_media_range(data.data(), data.size(), gainmap_offset, gainmap->length) ||
        video_length == 0 ||
        video_offset + video_length > data.size()) {
        set_error(context, "Samsung JPEG GainMap range does not match the SEF video ownership.");
        return -1;
    }

    // The ordered XMP directory is the stable identity for JPEG auxiliary
    // media (there is no HEIF numeric item id).  Use its one-based directory
    // position rather than the old zero identity so the GainMap cannot be
    // rebound by a caller merely matching a byte range.
    const uint32_t stable_item_id = 2;
    if (!publish_gainmap_auxiliary(facts, data, LPB_IMAGE_CONTAINER_JPEG,
        { gainmap_offset, gainmap->length }, LPB_AUX_REPRESENTATION_EMBEDDED,
        LPB_AUX_OWNER_PRIMARY, stable_item_id, "gain-map", "samsung-jpeg:container:item:2")) {
        set_error(context, "Samsung JPEG GainMap could not be bound to an auxiliary identity.");
        return -1;
    }
    return 1;
}

} // namespace

namespace inspector_detail {

// Neutral Samsung JPEGs may retain non-live SEF metadata after the motion
// entry is removed.  Validate that bounded trailer as a real SEF directory;
// this is deliberately not a byte-pattern allowance for arbitrary JPEG tail
// data.  Motion entries are rejected because they would be live ownership.
bool is_valid_non_motion_sef_range(
    const std::vector<uint8_t>& data, uint64_t offset, uint64_t length) noexcept
{
    if (offset > data.size() || length < 16 || length > data.size() - static_cast<size_t>(offset)) return false;
    const size_t start = static_cast<size_t>(offset);
    const size_t end = start + static_cast<size_t>(length);
    if (std::memcmp(data.data() + end - 4, "SEFT", 4) != 0) return false;
    const auto read_le16 = [&](size_t at) noexcept -> uint16_t {
        return static_cast<uint16_t>(data[at]) | (static_cast<uint16_t>(data[at + 1]) << 8);
    };
    const auto read_le32 = [&](size_t at) noexcept -> uint32_t {
        return static_cast<uint32_t>(data[at]) |
            (static_cast<uint32_t>(data[at + 1]) << 8) |
            (static_cast<uint32_t>(data[at + 2]) << 16) |
            (static_cast<uint32_t>(data[at + 3]) << 24);
    };
    const size_t footer = end - 8;
    const uint32_t total_size = read_le32(footer);
    if (total_size < 12 || static_cast<uint64_t>(total_size) > length - 8) return false;
    const size_t sefh = footer - static_cast<size_t>(total_size);
    if (sefh < start || std::memcmp(data.data() + sefh, "SEFH", 4) != 0 || sefh + 12 > footer) return false;
    const uint32_t count = read_le32(sefh + 8);
    if (count > (footer - (sefh + 12)) / 12 || sefh + 12 + static_cast<size_t>(count) * 12 != footer) return false;

    std::vector<std::pair<size_t, size_t>> payloads;
    payloads.reserve(count);
    for (uint32_t i = 0; i < count; ++i) {
        const size_t entry = sefh + 12 + static_cast<size_t>(i) * 12;
        const uint16_t prefix = read_le16(entry);
        const uint16_t marker = read_le16(entry + 2);
        const uint32_t back_offset = read_le32(entry + 4);
        const uint32_t payload_size = read_le32(entry + 8);
        if (marker == 0x0A30 || marker == 0x0A31 || marker == 0x0A33 || payload_size < 8 ||
            static_cast<uint64_t>(back_offset) > static_cast<uint64_t>(sefh - start) ||
            payload_size > back_offset) return false;
        const size_t payload = sefh - static_cast<size_t>(back_offset);
        const size_t payload_end = payload + static_cast<size_t>(payload_size);
        if (payload < start || payload_end > sefh ||
            read_le16(payload) != prefix || read_le16(payload + 2) != marker) return false;
        const uint32_t name_size = read_le32(payload + 4);
        if (name_size > payload_size - 8) return false;
        for (const auto& prior : payloads) {
            if (payload < prior.second && prior.first < payload_end) return false;
        }
        payloads.emplace_back(payload, payload_end);
    }
    std::sort(payloads.begin(), payloads.end());
    size_t cursor = start;
    for (const auto& payload : payloads) {
        if (payload.first != cursor) return false;
        cursor = payload.second;
    }
    return cursor == sefh;
}

bool publish_samsung_sef_preservation_carriers(
    lpb_source_media_facts* facts,
    const std::vector<uint8_t>& source_data,
    uint64_t trailer_offset,
    bool reject_motion_entries, lpb_image_container container) noexcept {
    if(container==LPB_IMAGE_CONTAINER_HEIC) {
        memory_random_access memory{source_data};lpb::protocols::sef_inventory inventory;std::string error;
        if(!lpb::protocols::observe_sef(memory.view(),trailer_offset,source_data.size(),inventory,error)||inventory.begin!=trailer_offset||
           (reject_motion_entries&&!lpb::protocols::ordinary_sef(inventory)))return false;
        bool ordinary_present=false;
        for(const auto& tag:inventory.tags) {
            if(tag.marker==0x0a30||tag.marker==0x0a31||tag.marker==0x0a33)continue;
            ordinary_present=true;
            const std::string identity="samsung:sef:entry:"+std::to_string(tag.marker)+":"+tag.name;
            const std::string relationship="SEFH/SEFT:"+tag.name;
            if(identity.size()>=96||relationship.size()>=96||!publish_preservation_carrier(facts,source_data,LPB_PRESERVATION_CARRIER_SAMSUNG_SEF,
                {tag.offset,tag.size},identity.c_str(),tag.name.c_str(),"primary:0",relationship.c_str(),0,container))return false;
        }
        // A directory indexing only removed live entries has no independent
        // ordinary preservation role. Do not demand its retention as an asset.
        if(!ordinary_present)return true;
        return publish_preservation_carrier(facts,source_data,LPB_PRESERVATION_CARRIER_SAMSUNG_SEF,
            {inventory.table,source_data.size()-inventory.table},"samsung:sef:index-trailer","SamsungSEFIndexTrailer","primary:0","SEFH/SEFT",0,container);
    }
    size_t sefh = 0;
    std::vector<samsung_sef_preservation_entry> entries;
    if (!collect_samsung_sef_preservation_entries(
            source_data, trailer_offset, reject_motion_entries, sefh, entries) ||
        entries.size() + 1 > 8) {
        return false;
    }

    for (const auto& entry : entries) {
        const std::string identity = "samsung:sef:entry:" + std::to_string(entry.marker) + ":" + entry.name;
        const std::string relationship = "SEFH/SEFT:" + entry.name;
        if (relationship.size() >= 96 ||
            !publish_preservation_carrier(
                facts, source_data, LPB_PRESERVATION_CARRIER_SAMSUNG_SEF,
                { entry.payload_offset, entry.payload_length }, identity.c_str(), entry.name.c_str(),
                "primary:0", relationship.c_str(), 0, container,
                LPB_AUX_CODEC_UNKNOWN, LPB_ARTIFACT_PRIMARY_IMAGE)) {
            return false;
        }
    }

    return publish_preservation_carrier(
        facts, source_data, LPB_PRESERVATION_CARRIER_SAMSUNG_SEF,
        { sefh, source_data.size() - sefh }, "samsung:sef:index-trailer", "SamsungSEFIndexTrailer",
        "primary:0", "SEFH/SEFT", 0, container, LPB_AUX_CODEC_UNKNOWN,
        LPB_ARTIFACT_PRIMARY_IMAGE);
}

std::optional<lpb_result> try_inspect_samsung_jpeg(
    lpb_context* context,
    const std::vector<uint8_t>& primary_data,
    uint64_t primary_size,
    lpb_image_container img_cont,
    uint64_t jpeg_end,
    lpb_source_media_facts* out_facts,
    std::vector<lpb_confirmed_residue>* out_residues) noexcept
{
    // 2. Samsung JPEG (SEFT Trailer)
    if (img_cont == LPB_IMAGE_CONTAINER_JPEG && primary_data.size() >= 8 &&
        std::memcmp(primary_data.data() + primary_data.size() - 4, "SEFT", 4) == 0) {
        uint64_t sef_vid_off = 0, sef_vid_len = 0;
        int sef_res = check_samsung_sef_jpeg(context, primary_data, sef_vid_off, sef_vid_len);
        if (sef_res < 0) {
            set_inspection_status(context, LPB_INSPECTION_FAILURE_MALFORMED,
                LPB_INSPECTION_STAGE_PROTOCOL, LPB_CAPABILITY_SAMSUNG_JPEG);
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        if (sef_res > 0) {
            if (!is_valid_jpeg_media_range(primary_data.data(), primary_data.size(), 0, jpeg_end) ||
                !is_valid_isobmff_media_range(primary_data.data(), primary_data.size(), sef_vid_off, sef_vid_len)) {
                set_error(context, "Samsung JPEG primary or embedded video range is malformed.");
                set_inspection_status(context, LPB_INSPECTION_FAILURE_MALFORMED,
                    LPB_INSPECTION_STAGE_CONTAINER, LPB_CAPABILITY_SAMSUNG_JPEG);
                return LPB_RESULT_INVALID_ARGUMENT;
            }
            out_facts->protocol = LPB_SOURCE_PROTOCOL_SAMSUNG_JPEG;
            out_facts->primary_image.file_range.offset = 0;
            out_facts->primary_image.file_range.length = jpeg_end;
            out_facts->motion_video.is_present = 1;
            out_facts->motion_video.container = LPB_VIDEO_CONTAINER_MP4;
            out_facts->motion_video.file_range.offset = sef_vid_off;
            out_facts->motion_video.file_range.length = sef_vid_len;

            const int gainmap_result = bind_samsung_jpeg_gainmap(
                context, primary_data, jpeg_end, sef_vid_off, sef_vid_len, out_facts);
            if (gainmap_result < 0) {
                set_inspection_status(context, LPB_INSPECTION_FAILURE_MALFORMED,
                    LPB_INSPECTION_STAGE_CONTAINER, LPB_CAPABILITY_SAMSUNG_JPEG);
                return LPB_RESULT_INVALID_ARGUMENT;
            }

            if (!publish_samsung_sef_preservation_carriers(
                    out_facts, primary_data, jpeg_end, false)) {
                set_error(context, "Samsung non-motion SEF preservation entries could not be represented.");
                set_inspection_status(context, LPB_INSPECTION_FAILURE_AMBIGUOUS,
                    LPB_INSPECTION_STAGE_CONTAINER, LPB_CAPABILITY_SAMSUNG_JPEG);
                return LPB_RESULT_INVALID_ARGUMENT;
            }

            if (out_residues) {
                std::string fp_0a30, fp_0a31;
                lpb::protocols::samsung_sef_get_entry_fingerprint(primary_data.data(), primary_data.size(), 0x0A30, fp_0a30);
                add_residue(out_residues, "samsung-jpeg-sef-0a30", LPB_SOURCE_PROTOCOL_SAMSUNG_JPEG,
                    LPB_ARTIFACT_PRIMARY_IMAGE, LPB_RESIDUE_SEF_ENTRY, "0x0A30:MotionPhoto_Data", "MotionPhoto_Data", fp_0a30.c_str(),
                    LPB_COORD_STRUCTURED_SELECTOR, LPB_REMOVAL_REBUILD_CONTAINER, 1);
                if (lpb::protocols::samsung_sef_has_tag(primary_data.data(), primary_data.size(), 0x0A31)) {
                    lpb::protocols::samsung_sef_get_entry_fingerprint(primary_data.data(), primary_data.size(), 0x0A31, fp_0a31);
                    add_residue(out_residues, "samsung-jpeg-sef-0a31", LPB_SOURCE_PROTOCOL_SAMSUNG_JPEG,
                        LPB_ARTIFACT_PRIMARY_IMAGE, LPB_RESIDUE_SEF_ENTRY, "0x0A31:MotionPhoto_Version", "MotionPhoto_Version", fp_0a31.c_str(),
                        LPB_COORD_STRUCTURED_SELECTOR, LPB_REMOVAL_REBUILD_CONTAINER, 1);
                }
                if (lpb::protocols::samsung_sef_has_tag(primary_data.data(), primary_data.size(), 0x0A33)) {
                    std::string fp_0a33;
                    lpb::protocols::samsung_sef_get_entry_fingerprint(primary_data.data(), primary_data.size(), 0x0A33, fp_0a33);
                    add_residue(out_residues, "samsung-jpeg-sef-0a33", LPB_SOURCE_PROTOCOL_SAMSUNG_JPEG,
                        LPB_ARTIFACT_PRIMARY_IMAGE, LPB_RESIDUE_SEF_ENTRY, "0x0A33:MotionPhoto_AutoPlay", "MotionPhoto_AutoPlay", fp_0a33.c_str(),
                        LPB_COORD_STRUCTURED_SELECTOR, LPB_REMOVAL_REBUILD_CONTAINER, 1);
                }
                std::string xmp_s = extract_xmp_string(context, primary_data, img_cont);
                if (!xmp_s.empty()) {
                    std::vector<xmp_node> xmp_nodes;
                    if (scan_xmp_tree(xmp_s, xmp_nodes)) {
                        if (has_attribute_name_in_nodes(xmp_nodes, google_camera_namespace, "MotionPhoto")) {
                            std::string val = get_attribute_value_in_nodes(xmp_nodes, google_camera_namespace, "MotionPhoto");
                            std::string fp = lpb::crypto::compute_xmp_property_fingerprint(google_camera_namespace, "MotionPhoto", val);
                            add_residue(out_residues, "samsung-jpeg-xmp-motionphoto", LPB_SOURCE_PROTOCOL_SAMSUNG_JPEG,
                                LPB_ARTIFACT_PRIMARY_IMAGE, LPB_RESIDUE_XMP_PROPERTY, "GCamera:MotionPhoto", "MotionPhoto", fp.c_str());
                        }
                        if (has_attribute_name_in_nodes(xmp_nodes, google_camera_namespace, "MotionPhotoVersion")) {
                            std::string val = get_attribute_value_in_nodes(xmp_nodes, google_camera_namespace, "MotionPhotoVersion");
                            std::string fp = lpb::crypto::compute_xmp_property_fingerprint(google_camera_namespace, "MotionPhotoVersion", val);
                            add_residue(out_residues, "samsung-jpeg-xmp-version", LPB_SOURCE_PROTOCOL_SAMSUNG_JPEG,
                                LPB_ARTIFACT_PRIMARY_IMAGE, LPB_RESIDUE_XMP_PROPERTY, "GCamera:MotionPhotoVersion", "MotionPhotoVersion", fp.c_str());
                        }
                        if (has_attribute_name_in_nodes(xmp_nodes, google_camera_namespace, "MotionPhotoPresentationTimestampUs")) {
                            std::string val = get_attribute_value_in_nodes(xmp_nodes, google_camera_namespace, "MotionPhotoPresentationTimestampUs");
                            std::string fp = lpb::crypto::compute_xmp_property_fingerprint(google_camera_namespace, "MotionPhotoPresentationTimestampUs", val);
                            add_residue(out_residues, "samsung-jpeg-xmp-pts", LPB_SOURCE_PROTOCOL_SAMSUNG_JPEG,
                                LPB_ARTIFACT_PRIMARY_IMAGE, LPB_RESIDUE_XMP_PROPERTY, "GCamera:MotionPhotoPresentationTimestampUs", "MotionPhotoPresentationTimestampUs", fp.c_str());
                        }
                        container_directory_info s_dir;
                        if (find_container_directory(xmp_nodes, s_dir)) {
                            for (const auto& item : s_dir.items) {
                                if (item.semantic == "MotionPhoto") {
                                    std::string fp = lpb::crypto::compute_xmp_container_item_fingerprint(
                                        item.semantic, item.mime, item.length, item.padding, item.has_padding);
                                    add_residue(out_residues, "samsung-jpeg-container-item-motionphoto", LPB_SOURCE_PROTOCOL_SAMSUNG_JPEG,
                                        LPB_ARTIFACT_PRIMARY_IMAGE, LPB_RESIDUE_XMP_CONTAINER_ITEM, "Item:Semantic=MotionPhoto", "MotionPhoto", fp.c_str());
                                    break;
                                }
                            }
                        }
                    }
                }
            }
            return LPB_RESULT_OK;
        }

        // lpb_samsung_sef_parse validates the complete SEFH/SEFT directory
        // and every payload before reporting the distinguished "no
        // MotionPhoto_Data" result.  A rebuilt trailer containing only
        // non-live Samsung entries is therefore a valid neutral JPEG
        // container, not an unexplained byte tail.
        out_facts->protocol = LPB_SOURCE_PROTOCOL_NON_LIVE;
        out_facts->primary_image.is_present = 1;
        out_facts->primary_image.file_range.offset = 0;
        out_facts->primary_image.file_range.length = primary_size;
        if (jpeg_end >= primary_size ||
            !is_valid_non_motion_sef_range(primary_data, jpeg_end, primary_size - jpeg_end) ||
            !publish_samsung_sef_preservation_carriers(
                out_facts, primary_data, jpeg_end, true)) {
            set_error(context, "Samsung non-motion SEF trailer could not be represented as a preservation carrier.");
            set_inspection_status(context, LPB_INSPECTION_FAILURE_AMBIGUOUS,
                LPB_INSPECTION_STAGE_CONTAINER, LPB_CAPABILITY_SAMSUNG_JPEG);
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        // The remaining structured SEF entries are preserved non-live
        // auxiliary metadata, not an active live-photo protocol tail.
        out_facts->protocol_tail_range.offset = 0;
        out_facts->protocol_tail_range.length = 0;
        return LPB_RESULT_OK;
    }
    return std::nullopt;
}

std::optional<lpb_result> try_inspect_samsung_heic(
    lpb_context* context,
    const std::vector<uint8_t>& primary_data,
    uint64_t primary_size,
    lpb_image_container img_cont,
    lpb_source_media_facts* out_facts,
    std::vector<lpb_confirmed_residue>* out_residues) noexcept
{
    // 3. Samsung HEIC (sefd box)
    if (img_cont == LPB_IMAGE_CONTAINER_HEIC) {
        bool has_sefd_box = false;
        bool has_nested_sefd_box = false;
        bool has_mpvd_box = false;
        isobmff_box_header sefd_box_hdr{};
        isobmff_box_header mpvd_box_hdr{};
        size_t bpos = 0;
        while (bpos + 8 <= primary_data.size()) {
            isobmff_box_header bh{};
            if (!try_read_box_header(primary_data.data(), bpos, primary_data.size(), bh)) break;
            if (std::memcmp(primary_data.data() + bpos + 4, "sefd", 4) == 0) {
                has_sefd_box = true;
                sefd_box_hdr = bh;
            } else if (std::memcmp(primary_data.data() + bpos + 4, "mpvd", 4) == 0) {
                has_mpvd_box = true;
                mpvd_box_hdr = bh;
                size_t nested_pos = bh.start + bh.header_size;
                const size_t nested_end = bh.start + bh.size;
                while (nested_pos < nested_end) {
                    isobmff_box_header nested{};
                    if (!try_read_box_header(primary_data.data(), nested_pos, nested_end, nested)) break;
                    if (std::memcmp(primary_data.data() + nested_pos + 4, "sefd", 4) == 0) {
                        has_nested_sefd_box = true;
                        break;
                    }
                    nested_pos += nested.size;
                }
            }
            bpos += bh.size;
        }
        bool retained_ordinary_sefd=false;
        if(has_sefd_box&&!has_mpvd_box&&!has_nested_sefd_box) {
            memory_random_access memory{primary_data};lpb::protocols::sef_inventory inventory;std::string error;
            const auto top=scan_top_level_boxes(memory.view());size_t carriers=0;
            for(const auto& box:top)if(!std::memcmp(box.type,"sefd",4))++carriers;
            retained_ordinary_sefd=carriers==1&&sefd_box_hdr.start+sefd_box_hdr.size==primary_data.size()&&
                lpb::protocols::observe_sef(memory.view(),sefd_box_hdr.start+sefd_box_hdr.header_size,primary_data.size(),inventory,error)&&
                inventory.begin==sefd_box_hdr.start+sefd_box_hdr.header_size&&lpb::protocols::ordinary_sef(inventory)&&
                publish_samsung_sef_preservation_carriers(out_facts,primary_data,inventory.begin,true,LPB_IMAGE_CONTAINER_HEIC);
        }
        if ((has_sefd_box || has_nested_sefd_box)&&!retained_ordinary_sefd) {
            uint64_t heic_vid_off = 0, heic_vid_len = 0;
            if (!check_samsung_sef_heic(primary_data, heic_vid_off, heic_vid_len, sefd_box_hdr)) {
                set_error(context, "Samsung HEIC sefd box or SEF directory is malformed.");
                set_inspection_status(context, LPB_INSPECTION_FAILURE_MALFORMED,
                    LPB_INSPECTION_STAGE_PROTOCOL, LPB_CAPABILITY_SAMSUNG_HEIC);
                return LPB_RESULT_INVALID_ARGUMENT;
            }
            if (!populate_heif_auxiliary(context, primary_data, out_facts, LPB_CAPABILITY_SAMSUNG_HEIC)) {
                return LPB_RESULT_INVALID_ARGUMENT;
            }
            if (!bind_gainmap_from_heif_auxiliary(context, out_facts)) {
                set_inspection_status(context, LPB_INSPECTION_FAILURE_AMBIGUOUS,
                    LPB_INSPECTION_STAGE_CONTAINER, LPB_CAPABILITY_SAMSUNG_HEIC);
                return LPB_RESULT_INVALID_ARGUMENT;
            }
            out_facts->protocol = LPB_SOURCE_PROTOCOL_SAMSUNG_HEIC;
            out_facts->primary_image.file_range.offset = 0;
            out_facts->primary_image.file_range.length = primary_size;
            out_facts->motion_video.is_present = 1;
            out_facts->motion_video.container = LPB_VIDEO_CONTAINER_MP4;
            out_facts->motion_video.file_range.offset = heic_vid_off;
            out_facts->motion_video.file_range.length = heic_vid_len;
            if(!publish_samsung_sef_preservation_carriers(out_facts,primary_data,sefd_box_hdr.start+sefd_box_hdr.header_size,false,LPB_IMAGE_CONTAINER_HEIC)) {
                set_error(context,"Samsung HEIC ordinary SEF carriers cannot be bound.");
                set_inspection_status(context, LPB_INSPECTION_FAILURE_AMBIGUOUS,
                    LPB_INSPECTION_STAGE_CONTAINER, LPB_CAPABILITY_SAMSUNG_HEIC);
                return LPB_RESULT_INVALID_ARGUMENT;
            }

            if (out_residues) {
                if (has_mpvd_box) {
                    std::string fp_mpvd = lpb::crypto::compute_isobmff_box_fingerprint(
                        "mpvd", mpvd_box_hdr.size, primary_data.data() + mpvd_box_hdr.start, mpvd_box_hdr.size);
                    add_residue(out_residues, "samsung-heic-box-mpvd", LPB_SOURCE_PROTOCOL_SAMSUNG_HEIC,
                        LPB_ARTIFACT_PRIMARY_IMAGE, LPB_RESIDUE_ISOBMFF_BOX, "mpvd", "mpvd", fp_mpvd.c_str());
                }
                if (sefd_box_hdr.size != 0) {
                    std::string fp_sefd = lpb::crypto::compute_isobmff_box_fingerprint(
                        "sefd", sefd_box_hdr.size, primary_data.data() + sefd_box_hdr.start, sefd_box_hdr.size);
                    add_residue(out_residues, "samsung-heic-box-sefd-motion", LPB_SOURCE_PROTOCOL_SAMSUNG_HEIC,
                        LPB_ARTIFACT_PRIMARY_IMAGE, LPB_RESIDUE_ISOBMFF_BOX, "sefd", "sefd", fp_sefd.c_str());
                }
                std::string xmp_s = extract_xmp_string(context, primary_data, img_cont);
                if (!xmp_s.empty()) {
                    std::vector<xmp_node> xmp_nodes;
                    if (scan_xmp_tree(xmp_s, xmp_nodes)) {
                        if (has_attribute_name_in_nodes(xmp_nodes, google_camera_namespace, "MotionPhoto")) {
                            std::string val = get_attribute_value_in_nodes(xmp_nodes, google_camera_namespace, "MotionPhoto");
                            std::string fp = lpb::crypto::compute_xmp_property_fingerprint(google_camera_namespace, "MotionPhoto", val);
                            add_residue(out_residues, "samsung-heic-xmp-motionphoto", LPB_SOURCE_PROTOCOL_SAMSUNG_HEIC,
                                LPB_ARTIFACT_PRIMARY_IMAGE, LPB_RESIDUE_XMP_PROPERTY, "GCamera:MotionPhoto", "MotionPhoto", fp.c_str());
                        }
                        if (has_attribute_name_in_nodes(xmp_nodes, google_camera_namespace, "MotionPhotoVersion")) {
                            std::string val = get_attribute_value_in_nodes(xmp_nodes, google_camera_namespace, "MotionPhotoVersion");
                            std::string fp = lpb::crypto::compute_xmp_property_fingerprint(google_camera_namespace, "MotionPhotoVersion", val);
                            add_residue(out_residues, "samsung-heic-xmp-version", LPB_SOURCE_PROTOCOL_SAMSUNG_HEIC,
                                LPB_ARTIFACT_PRIMARY_IMAGE, LPB_RESIDUE_XMP_PROPERTY, "GCamera:MotionPhotoVersion", "MotionPhotoVersion", fp.c_str());
                        }
                        if (has_attribute_name_in_nodes(xmp_nodes, google_camera_namespace, "MotionPhotoPresentationTimestampUs")) {
                            std::string val = get_attribute_value_in_nodes(xmp_nodes, google_camera_namespace, "MotionPhotoPresentationTimestampUs");
                            std::string fp = lpb::crypto::compute_xmp_property_fingerprint(google_camera_namespace, "MotionPhotoPresentationTimestampUs", val);
                            add_residue(out_residues, "samsung-heic-xmp-pts", LPB_SOURCE_PROTOCOL_SAMSUNG_HEIC,
                                LPB_ARTIFACT_PRIMARY_IMAGE, LPB_RESIDUE_XMP_PROPERTY, "GCamera:MotionPhotoPresentationTimestampUs", "MotionPhotoPresentationTimestampUs", fp.c_str());
                        }
                        container_directory_info s_dir;
                        if (find_container_directory(xmp_nodes, s_dir)) {
                            for (const auto& item : s_dir.items) {
                                if (item.semantic == "MotionPhoto") {
                                    std::string fp = lpb::crypto::compute_xmp_container_item_fingerprint(
                                        item.semantic, item.mime, item.length, item.padding, item.has_padding);
                                    add_residue(out_residues, "samsung-heic-container-item-motionphoto", LPB_SOURCE_PROTOCOL_SAMSUNG_HEIC,
                                        LPB_ARTIFACT_PRIMARY_IMAGE, LPB_RESIDUE_XMP_CONTAINER_ITEM, "Item:Semantic=MotionPhoto", "MotionPhoto", fp.c_str());
                                    break;
                                }
                            }
                        }
                    }
                }
            }
            return LPB_RESULT_OK;
        }
    }
    return std::nullopt;
}

} // namespace inspector_detail

} // namespace lpb::media
