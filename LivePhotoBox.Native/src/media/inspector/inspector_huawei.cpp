#include "media/inspector/inspector_internal.h"
#include "media/iso21496_gainmap.h"

namespace lpb::media {

using namespace inspector_detail;

namespace {

bool check_huawei_moving_photo(
    const std::vector<uint8_t>& data,
    uint64_t file_size,
    uint64_t& out_video_offset,
    uint64_t& out_video_len,
    int64_t& out_cover_time_us,
    bool& is_honor,
    uint32_t& out_failure_subcode)
{
    out_failure_subcode = LPB_INSPECTION_SUBCODE_NONE;
    if (data.size() != file_size || data.size() < 20) return false;
    const auto* tail_marker = data.data() + data.size() - 20;
    const bool has_live_marker = std::memcmp(tail_marker, "LIVE_", 5) == 0;
    if (data.size() < 60) {
        if (has_live_marker) out_failure_subcode = LPB_INSPECTION_SUBCODE_HW_FOOTER_VERSION_OR_PAD;
        return false;
    }
    lpb::media::huawei_footer_observation footer;
    const bool has_legacy_frame = lpb::media::observe_huawei_footer(std::span<const uint8_t>(data).last(60), footer);
    if (!has_legacy_frame) {
        const auto* legacy = data.data() + data.size() - 60;
        if (legacy[0] == 'v' && legacy[1] >= '0' && legacy[1] <= '9' && legacy[2] == '_' && legacy[3] == 'f') {
            if (has_live_marker) out_failure_subcode = LPB_INSPECTION_SUBCODE_HW_FOOTER_VERSION_OR_PAD;
            return false;
        }
        // LIVE_ is the source identification marker. Older/minimal sources
        // need not carry the legacy album frame field. Do not invent timing.
        if (!has_live_marker) return false;
        uint64_t length = 0; size_t digits = 0;
        for (size_t i = 5; i < 20; ++i) {
            const uint8_t c = tail_marker[i];
            if (c == ' ' || c == 0) {
                for (size_t j = i; j < 20; ++j) {
                    if (tail_marker[j] != ' ' && tail_marker[j] != 0) {
                        out_failure_subcode = LPB_INSPECTION_SUBCODE_HW_FOOTER_VERSION_OR_PAD;
                        return false;
                    }
                }
                break;
            }
            if (c < '0' || c > '9' || length > (UINT64_MAX - (c - '0')) / 10) {
                out_failure_subcode = LPB_INSPECTION_SUBCODE_HW_FOOTER_VERSION_OR_PAD;
                return false;
            }
            length = length * 10 + (c - '0'); ++digits;
        }
        if (!digits || length <= 20) {
            out_failure_subcode = !digits
                ? LPB_INSPECTION_SUBCODE_HW_FOOTER_VERSION_OR_PAD
                : LPB_INSPECTION_SUBCODE_HW_FOOTER_LIVE_BOUNDS;
            return false;
        }
        footer.movie_length = length - 20;
    }
    const uint64_t trailer_start = file_size - 60;
    if (footer.movie_length >= trailer_start) {
        out_failure_subcode = LPB_INSPECTION_SUBCODE_HW_FOOTER_LIVE_BOUNDS;
        return false;
    }
    out_video_len = footer.movie_length;
    out_video_offset = trailer_start - out_video_len;
    // LIVE_ owns the COMPLETE bounded MP4, including legal top-level UUID
    // stabilization boxes after moov. Neither moov end nor text search can
    // choose the media boundary. Unowned non-box suffix bytes fail closed.
    if (!is_valid_isobmff_media_range(data.data(), data.size(), out_video_offset, out_video_len)) {
        out_failure_subcode = LPB_INSPECTION_SUBCODE_HW_VIDEO_ISOBMFF_RANGE;
        return false;
    }
    is_honor = footer.variant == 2;
    uint32_t total_frames = 0;
    if (!lpb::media::observe_huawei_source_timing(
            std::span<const uint8_t>(data).subspan(static_cast<size_t>(out_video_offset), static_cast<size_t>(out_video_len)),
            has_legacy_frame ? footer.frame : UINT32_MAX, out_cover_time_us, total_frames)) {
        out_failure_subcode = lpb::media::last_huawei_timing_subcode();
        return false;
    }
    return true;
}

} // namespace

namespace inspector_detail {

std::optional<lpb_result> try_inspect_huawei_single(
    lpb_context* context,
    const std::vector<uint8_t>& primary_data,
    uint64_t primary_size,
    lpb_image_container img_cont,
    uint64_t jpeg_end,
    bool has_jpeg_end,
    const std::vector<std::string>& xmp_packets,
    lpb_source_media_facts* out_facts,
    std::vector<lpb_confirmed_residue>* out_residues) noexcept
{
    // 1. Huawei / Honor Moving Photo (ends with LIVE_)
    int64_t huawei_cover_time_us = 0;
    bool is_honor = false;
    uint64_t huawei_vid_off = 0, huawei_vid_len = 0;
    uint32_t huawei_failure_subcode = LPB_INSPECTION_SUBCODE_NONE;
    if (check_huawei_moving_photo(primary_data, primary_size, huawei_vid_off, huawei_vid_len, huawei_cover_time_us, is_honor, huawei_failure_subcode)) {
        uint64_t huawei_primary_length = huawei_vid_off;
        if (img_cont == LPB_IMAGE_CONTAINER_HEIC) {
            lpb::memory_random_access input{primary_data};
            uint64_t wrapped_primary_length = 0;
            if (lpb::media::observe_huawei_heif_motion_envelope(input.view(), huawei_vid_off,
                    huawei_vid_len, wrapped_primary_length))
                huawei_primary_length = wrapped_primary_length;
        }
        const bool primary_valid = img_cont == LPB_IMAGE_CONTAINER_JPEG
            // The protocol report defines the embedded MP4 as an ftyp box
            // located after JPEG EOI; real Huawei/Honor files may keep
            // vendor-owned bytes between those two boundaries.  LIVE_ plus
            // the exact MP4 range claims that composite prefix, so adjacency
            // is not a protocol requirement.
            ? (has_jpeg_end && jpeg_end <= huawei_vid_off &&
               is_valid_jpeg_media_range(primary_data.data(), primary_data.size(), 0, jpeg_end))
            : img_cont == LPB_IMAGE_CONTAINER_HEIC
                ? is_valid_heic_container(context, primary_data.data(), static_cast<size_t>(huawei_primary_length))
                : false;
        if (!primary_valid) {
            set_error(context, "Huawei/Honor primary image range is malformed.");
            set_inspection_status(context, LPB_INSPECTION_FAILURE_MALFORMED,
                LPB_INSPECTION_STAGE_CONTAINER, LPB_CAPABILITY_HUAWEI_HONOR);
            return LPB_RESULT_INVALID_ARGUMENT;
        }

        if (img_cont == LPB_IMAGE_CONTAINER_HEIC) {
            const std::span<const uint8_t> heic_prefix(
                primary_data.data(), static_cast<size_t>(huawei_primary_length));
            if (!populate_heif_auxiliary(context, heic_prefix, out_facts, LPB_CAPABILITY_HUAWEI_HONOR)) {
                return LPB_RESULT_INVALID_ARGUMENT;
            }
            if (!bind_gainmap_from_heif_auxiliary(context, out_facts)) {
                set_inspection_status(context, LPB_INSPECTION_FAILURE_AMBIGUOUS,
                    LPB_INSPECTION_STAGE_CONTAINER, LPB_CAPABILITY_HUAWEI_HONOR);
                return LPB_RESULT_INVALID_ARGUMENT;
            }
        }

        uint64_t huawei_primary_padding = 0;
        if (img_cont == LPB_IMAGE_CONTAINER_JPEG && !xmp_packets.empty()) {
            std::vector<xmp_node> huawei_xmp_nodes;
            bool huawei_xmp_valid = true;
            for (const auto& packet : xmp_packets) {
                if (!scan_xmp_tree(packet, huawei_xmp_nodes)) {
                    huawei_xmp_valid = false;
                    break;
                }
            }
            if (!huawei_xmp_valid) {
                set_error(context, "Huawei/Honor JPEG contains malformed XMP metadata.");
                set_inspection_status(context, LPB_INSPECTION_FAILURE_MALFORMED,
                    LPB_INSPECTION_STAGE_METADATA, LPB_CAPABILITY_HUAWEI_HONOR);
                return LPB_RESULT_INVALID_ARGUMENT;
            }

            size_t huawei_xmp_owner_description = k_no_parent;
            const bool has_unique_xmp_owner =
                validate_xmp_protocol_ownership(huawei_xmp_nodes, huawei_xmp_owner_description);
            if (has_unique_xmp_owner && google_v2_jpeg_ownership_is_structurally_valid(
                    huawei_xmp_nodes, huawei_xmp_owner_description, primary_data, jpeg_end, has_jpeg_end)) {
                set_error(context, "Huawei/Honor LIVE_ and Google Motion Photo V2 both claim valid ownership of this JPEG.");
                set_inspection_status(context, LPB_INSPECTION_FAILURE_AMBIGUOUS, LPB_INSPECTION_STAGE_PROTOCOL);
                return LPB_RESULT_INVALID_ARGUMENT;
            }

            container_directory_info directory;
            if (find_container_directory(huawei_xmp_nodes, directory)) {
                const container_item_info* primary_item = nullptr;
                const container_item_info* gainmap_item = nullptr;
                for (const auto& item : directory.items) {
                    if (item.semantic == "Primary") {
                        if (primary_item != nullptr) {
                            set_error(context, "Huawei/Honor Container:Directory contains duplicate Primary items.");
                            set_inspection_status(context, LPB_INSPECTION_FAILURE_AMBIGUOUS,
                                LPB_INSPECTION_STAGE_METADATA, LPB_CAPABILITY_HUAWEI_HONOR);
                            return LPB_RESULT_INVALID_ARGUMENT;
                        }
                        primary_item = &item;
                        continue;
                    }
                    if (item.semantic != "GainMap") continue;
                    if (gainmap_item != nullptr) {
                        set_error(context, "Huawei/Honor Container:Directory contains duplicate GainMap items.");
                        set_inspection_status(context, LPB_INSPECTION_FAILURE_AMBIGUOUS,
                            LPB_INSPECTION_STAGE_METADATA, LPB_CAPABILITY_HUAWEI_HONOR);
                        return LPB_RESULT_INVALID_ARGUMENT;
                    }
                    gainmap_item = &item;
                }
                if (gainmap_item != nullptr) {
                    if (primary_item != nullptr) {
                        if (primary_item->malformed_padding) {
                            set_error(context, "Huawei/Honor Primary directory item padding is malformed.");
                            set_inspection_status(context, LPB_INSPECTION_FAILURE_MALFORMED,
                                LPB_INSPECTION_STAGE_CONTAINER, LPB_CAPABILITY_HUAWEI_HONOR);
                            return LPB_RESULT_INVALID_ARGUMENT;
                        }
                        if (primary_item->has_padding) huawei_primary_padding = primary_item->padding;
                    }
                    if (huawei_primary_padding > huawei_vid_off - jpeg_end) {
                        set_error(context, "Huawei/Honor GainMap directory item does not own a valid JPEG range after Primary EOI.");
                        set_inspection_status(context, LPB_INSPECTION_FAILURE_MALFORMED,
                            LPB_INSPECTION_STAGE_CONTAINER, LPB_CAPABILITY_HUAWEI_HONOR);
                        return LPB_RESULT_INVALID_ARGUMENT;
                    }
                    if (huawei_primary_padding > 0) {
                        memory_random_access sef_memory{primary_data};
                        lpb::protocols::sef_inventory sef_inv;
                        std::string sef_error;
                        if (huawei_primary_padding < 20 ||
                            std::memcmp(primary_data.data() + jpeg_end + huawei_primary_padding - 4, "SEFT", 4) != 0 ||
                            !lpb::protocols::observe_sef(sef_memory.view(), jpeg_end, jpeg_end + huawei_primary_padding, sef_inv, sef_error) ||
                            sef_inv.begin != jpeg_end || !lpb::protocols::ordinary_sef(sef_inv)) {
                            set_error(context, "Huawei/Honor Primary padding before GainMap is not a validated ordinary SEF inventory.");
                            set_inspection_status(context, LPB_INSPECTION_FAILURE_MALFORMED,
                                LPB_INSPECTION_STAGE_CONTAINER, LPB_CAPABILITY_HUAWEI_HONOR);
                            set_inspection_subcode(context, LPB_INSPECTION_SUBCODE_HW_PREFIX_GAINMAP_PAD_NON_SEF);
                            return LPB_RESULT_INVALID_ARGUMENT;
                        }
                    }
                    const uint64_t gainmap_offset = jpeg_end + huawei_primary_padding;
                    if (gainmap_item->mime != "image/jpeg" || !gainmap_item->has_length ||
                        gainmap_item->malformed_length || gainmap_item->length == 0 ||
                        gainmap_item->length > huawei_vid_off - gainmap_offset ||
                        !is_valid_jpeg_media_range(primary_data.data(), primary_data.size(),
                            gainmap_offset, gainmap_item->length)) {
                        set_error(context, "Huawei/Honor GainMap directory item does not own a valid JPEG range after Primary EOI.");
                        set_inspection_status(context, LPB_INSPECTION_FAILURE_MALFORMED,
                            LPB_INSPECTION_STAGE_CONTAINER, LPB_CAPABILITY_HUAWEI_HONOR);
                        return LPB_RESULT_INVALID_ARGUMENT;
                    }
                    out_facts->gain_map.is_present = 1;
                    out_facts->gain_map.container = LPB_IMAGE_CONTAINER_JPEG;
                    out_facts->gain_map.file_range.offset = gainmap_offset;
                    out_facts->gain_map.file_range.length = gainmap_item->length;
                    if (!publish_gainmap_auxiliary(out_facts, primary_data, LPB_IMAGE_CONTAINER_JPEG,
                            out_facts->gain_map.file_range)) {
                        set_error(context, "Huawei/Honor GainMap could not be bound to an auxiliary identity.");
                        set_inspection_status(context, LPB_INSPECTION_FAILURE_AMBIGUOUS,
                            LPB_INSPECTION_STAGE_CONTAINER, LPB_CAPABILITY_HUAWEI_HONOR);
                        return LPB_RESULT_INVALID_ARGUMENT;
                    }
                }
            }
        }
        bool retained_mpf_vendor=false;
        if(img_cont==LPB_IMAGE_CONTAINER_JPEG&&!out_facts->gain_map.is_present) {
            const std::span<const uint8_t> jpeg_prefix(primary_data.data(), static_cast<size_t>(huawei_vid_off));
            mpf_vendor_primary vendor;
            if(observe_mpf_vendor_primary(jpeg_prefix,vendor)) {
                const auto secondary_span = jpeg_prefix.subspan(
                    static_cast<size_t>(vendor.auxiliary_offset), static_cast<size_t>(vendor.auxiliary_length));
                const bool is_iso_gainmap = has_valid_jpeg_iso21496_gainmap(secondary_span);
                const bool published_aux = is_iso_gainmap
                    ? publish_gainmap_auxiliary(out_facts, primary_data, LPB_IMAGE_CONTAINER_JPEG,
                        {vendor.auxiliary_offset, vendor.auxiliary_length}, LPB_AUX_REPRESENTATION_EMBEDDED,
                        LPB_AUX_OWNER_PRIMARY, 2, "gain-map", "mpf-image:2")
                    : publish_auxiliary_item(out_facts, primary_data, LPB_IMAGE_CONTAINER_JPEG,
                        {vendor.auxiliary_offset, vendor.auxiliary_length}, LPB_AUX_REPRESENTATION_EMBEDDED,
                        LPB_AUX_OWNER_PRIMARY, 2, "mpf-image", "MpfAuxiliaryImage", "mpf-image:2", "primary:0", LPB_AUX_CODEC_JPEG);
                if(!published_aux) {
                    set_error(context,"Huawei/Honor MPF auxiliary item could not be published.");
                    set_inspection_status(context,LPB_INSPECTION_FAILURE_MALFORMED,LPB_INSPECTION_STAGE_CONTAINER,LPB_CAPABILITY_HUAWEI_HONOR);
                    set_inspection_subcode(context,LPB_INSPECTION_SUBCODE_HW_PREFIX_MPF_VENDOR_REJECT);
                    return LPB_RESULT_INVALID_ARGUMENT;
                }
                if(vendor.metadata_length&&!publish_preservation_carrier(out_facts,primary_data,LPB_PRESERVATION_CARRIER_CONTAINER_METADATA,
                    {vendor.metadata_offset,vendor.metadata_length},"primary-metadata:VLDMAGIC","CameraMetadata","primary:0","opaque-camera-metadata")) {
                    set_error(context,"Huawei/Honor camera metadata carrier could not be published.");
                    set_inspection_status(context,LPB_INSPECTION_FAILURE_MALFORMED,LPB_INSPECTION_STAGE_CONTAINER,LPB_CAPABILITY_HUAWEI_HONOR);
                    set_inspection_subcode(context,LPB_INSPECTION_SUBCODE_HW_PREFIX_MPF_VENDOR_REJECT);
                    return LPB_RESULT_INVALID_ARGUMENT;
                }
                retained_mpf_vendor=true;
            }
            else {
                jpeg_gainmap_mpf::jpeg_info inventory;
                if(!jpeg_gainmap_mpf::parse_jpeg(jpeg_prefix,inventory) ||
                   inventory.mpf_status==jpeg_gainmap_mpf::status::malformed ||
                   inventory.eoi_end!=jpeg_end) {
                    set_error(context,"Huawei/Honor MPF prefix cannot be retained as a complete image inventory.");
                    set_inspection_status(context,LPB_INSPECTION_FAILURE_MALFORMED,LPB_INSPECTION_STAGE_CONTAINER,LPB_CAPABILITY_HUAWEI_HONOR);
                    set_inspection_subcode(context,LPB_INSPECTION_SUBCODE_HW_PREFIX_MPF_VENDOR_REJECT);
                    return LPB_RESULT_INVALID_ARGUMENT;
                }
                if(inventory.mpf_status==jpeg_gainmap_mpf::status::present &&
                   !jpeg_gainmap_mpf::singleton_primary(inventory)) {
                    // Valid 2-entry MPF followed by non-VLDMAGIC Honor/Huawei vendor trailer (e.g. HiHonor_OfflineData):
                    // publish MP[1] as GainMap (if ISO/IEC 21496-1) or MpfAuxiliaryImage, and [mp1_end, huawei_vid_off) as OpaqueSourcePrefix.
                    const auto& first=inventory.mpf.entries[0];
                    const auto& second=inventory.mpf.entries[1];
                    const bool valid_two_entry =
                        inventory.mpf.image_count==2 &&
                        first.absolute_offset==0 && first.size==jpeg_end &&
                        !first.dependent_image_1 && !first.dependent_image_2 &&
                        second.absolute_offset==jpeg_end && second.size>0 &&
                        second.size<=huawei_vid_off-second.absolute_offset &&
                        !second.dependent_image_1 && !second.dependent_image_2 &&
                        valid_mpf_owned_secondary(jpeg_prefix.subspan(static_cast<size_t>(second.absolute_offset), second.size));
                    if(!valid_two_entry) {
                        set_error(context,"Huawei/Honor MPF prefix cannot be retained as a complete image inventory.");
                        set_inspection_status(context,LPB_INSPECTION_FAILURE_MALFORMED,LPB_INSPECTION_STAGE_CONTAINER,LPB_CAPABILITY_HUAWEI_HONOR);
                        set_inspection_subcode(context,LPB_INSPECTION_SUBCODE_HW_PREFIX_MPF_VENDOR_REJECT);
                        return LPB_RESULT_INVALID_ARGUMENT;
                    }
                    const uint64_t mp1_end=second.absolute_offset+second.size;
                    const auto secondary_span = jpeg_prefix.subspan(static_cast<size_t>(second.absolute_offset), second.size);
                    const bool is_iso_gainmap = has_valid_jpeg_iso21496_gainmap(secondary_span);
                    const bool published_aux = is_iso_gainmap
                        ? publish_gainmap_auxiliary(out_facts, primary_data, LPB_IMAGE_CONTAINER_JPEG,
                            {second.absolute_offset, second.size}, LPB_AUX_REPRESENTATION_EMBEDDED,
                            LPB_AUX_OWNER_PRIMARY, 2, "gain-map", "mpf-image:2")
                        : publish_auxiliary_item(out_facts, primary_data, LPB_IMAGE_CONTAINER_JPEG,
                            {second.absolute_offset, second.size}, LPB_AUX_REPRESENTATION_EMBEDDED,
                            LPB_AUX_OWNER_PRIMARY, 2, "mpf-image", "MpfAuxiliaryImage", "mpf-image:2", "primary:0", LPB_AUX_CODEC_JPEG);
                    if(!published_aux) {
                        set_error(context,"Huawei/Honor MPF auxiliary item could not be published.");
                        set_inspection_status(context,LPB_INSPECTION_FAILURE_MALFORMED,LPB_INSPECTION_STAGE_CONTAINER,LPB_CAPABILITY_HUAWEI_HONOR);
                        set_inspection_subcode(context,LPB_INSPECTION_SUBCODE_HW_PREFIX_MPF_VENDOR_REJECT);
                        return LPB_RESULT_INVALID_ARGUMENT;
                    }
                    if(mp1_end<huawei_vid_off && !publish_preservation_carrier(out_facts,primary_data,LPB_PRESERVATION_CARRIER_OPAQUE_FRAGMENT,
                        {mp1_end,huawei_vid_off-mp1_end},"opaque-source-prefix:0","OpaqueSourcePrefix","primary:0","preserved-source-prefix")) {
                        set_error(context,"Huawei/Honor opaque source prefix carrier could not be published.");
                        set_inspection_status(context,LPB_INSPECTION_FAILURE_MALFORMED,LPB_INSPECTION_STAGE_CONTAINER,LPB_CAPABILITY_HUAWEI_HONOR);
                        set_inspection_subcode(context,LPB_INSPECTION_SUBCODE_HW_PREFIX_UNCLASSIFIED_GAP);
                        return LPB_RESULT_INVALID_ARGUMENT;
                    }
                    retained_mpf_vendor=true;
                }
                else if(jpeg_end<huawei_vid_off) {
                    // SDR Honor/Huawei with vendor trailer between JPEG EOI and embedded MP4 (e.g. HiHonor_OfflineData):
                    // primary JPEG [0, jpeg_end) is already strictly validated; publish [jpeg_end, huawei_vid_off) as OpaqueSourcePrefix.
                    if(!publish_preservation_carrier(out_facts,primary_data,LPB_PRESERVATION_CARRIER_OPAQUE_FRAGMENT,
                        {jpeg_end,huawei_vid_off-jpeg_end},"opaque-source-prefix:0","OpaqueSourcePrefix","primary:0","preserved-source-prefix")) {
                        set_error(context,"Huawei/Honor opaque source prefix carrier could not be published.");
                        set_inspection_status(context,LPB_INSPECTION_FAILURE_MALFORMED,LPB_INSPECTION_STAGE_CONTAINER,LPB_CAPABILITY_HUAWEI_HONOR);
                        set_inspection_subcode(context,LPB_INSPECTION_SUBCODE_HW_PREFIX_UNCLASSIFIED_GAP);
                        return LPB_RESULT_INVALID_ARGUMENT;
                    }
                    retained_mpf_vendor=true;
                }
            }
        }
        if(img_cont==LPB_IMAGE_CONTAINER_JPEG&&out_facts->gain_map.is_present&&!retained_mpf_vendor) {
            const uint64_t known_end=out_facts->gain_map.file_range.offset+out_facts->gain_map.file_range.length;
            if(known_end>huawei_vid_off) {
                set_error(context,"Huawei/Honor GainMap range overlaps the embedded motion video.");
                set_inspection_status(context,LPB_INSPECTION_FAILURE_MALFORMED,LPB_INSPECTION_STAGE_CONTAINER,LPB_CAPABILITY_HUAWEI_HONOR);
                set_inspection_subcode(context,LPB_INSPECTION_SUBCODE_HW_PREFIX_GAINMAP_OVERLAP);
                return LPB_RESULT_INVALID_ARGUMENT;
            }
            if(known_end<huawei_vid_off) {
                if(!publish_preservation_carrier(out_facts,primary_data,LPB_PRESERVATION_CARRIER_OPAQUE_FRAGMENT,
                    {known_end,huawei_vid_off-known_end},"opaque-source-prefix:0","OpaqueSourcePrefix","primary:0","preserved-source-prefix")) {
                    set_error(context,"Huawei/Honor opaque source prefix carrier could not be published.");
                    set_inspection_status(context,LPB_INSPECTION_FAILURE_MALFORMED,LPB_INSPECTION_STAGE_CONTAINER,LPB_CAPABILITY_HUAWEI_HONOR);
                    set_inspection_subcode(context,LPB_INSPECTION_SUBCODE_HW_PREFIX_UNCLASSIFIED_GAP);
                    return LPB_RESULT_INVALID_ARGUMENT;
                }
                retained_mpf_vendor=true; // full static prefix; later access requires Native lineage
            }
        }
        out_facts->protocol = is_honor ? LPB_SOURCE_PROTOCOL_HONOR_MOVING_PHOTO : LPB_SOURCE_PROTOCOL_HUAWEI_MOVING_PHOTO;
        out_facts->primary_image.file_range.offset = 0;
        // The protocol report defines JPEG extraction at the first EOI.  Any
        // vendor-owned bytes before the embedded ftyp are part of the live
        // wrapper, not part of the neutral primary JPEG artifact, except a
        // validated ordinary SEF padding block owned by Primary before GainMap.
        out_facts->primary_image.file_range.length = img_cont == LPB_IMAGE_CONTAINER_JPEG&&!retained_mpf_vendor
            ? (jpeg_end + huawei_primary_padding)
            : huawei_primary_length;
        out_facts->motion_video.is_present = 1;
        out_facts->motion_video.container = LPB_VIDEO_CONTAINER_MP4;
        out_facts->motion_video.file_range.offset = huawei_vid_off;
        out_facts->motion_video.file_range.length = huawei_vid_len;
        const uint64_t video_end = huawei_vid_off + huawei_vid_len;
        if (video_end < primary_size) {
            out_facts->protocol_tail_range.offset = video_end;
            out_facts->protocol_tail_range.length = primary_size - video_end;
        }
        out_facts->timing.cover_timestamp_us = huawei_cover_time_us;

        if (out_residues) {
            const auto p = out_facts->protocol;
            if (out_facts->protocol_tail_range.length > 0) {
                const uint8_t* tail_bytes = primary_data.data() + out_facts->protocol_tail_range.offset;
                size_t tail_len = static_cast<size_t>(out_facts->protocol_tail_range.length);
                std::string fp_tail = lpb::crypto::compute_tail_range_fingerprint("LIVE_", tail_bytes, tail_len);
                add_residue(out_residues, "huawei-img-tail-live", p,
                    LPB_ARTIFACT_PRIMARY_IMAGE, LPB_RESIDUE_PROTOCOL_TAIL_RANGE, "tail:LIVE_", "LiveTail", fp_tail.c_str(),
                    LPB_COORD_ORIGINAL_SOURCE_RANGE, LPB_REMOVAL_DELETE, 0);
            }
            std::span<const uint8_t> vid_span(primary_data.data() + huawei_vid_off, static_cast<size_t>(huawei_vid_len));
            std::string fp_oh, fp_hw, fp_ct;
            if (lpb::containers::mp4_get_mdta_key_fingerprint(vid_span, "com.openharmony.movingphoto", fp_oh)) {
                add_residue(out_residues, "huawei-vid-mdta-openharmony", p,
                    LPB_ARTIFACT_MOTION_VIDEO, LPB_RESIDUE_QUICKTIME_MDTA_KEY, "com.openharmony.movingphoto", "com.openharmony.movingphoto", fp_oh.c_str(),
                    LPB_COORD_STRUCTURED_SELECTOR, LPB_REMOVAL_DELETE, 1);
            }
            if (lpb::containers::mp4_get_mdta_key_fingerprint(vid_span, "com.huawei.movingphoto", fp_hw)) {
                add_residue(out_residues, "huawei-vid-mdta-huawei", p,
                    LPB_ARTIFACT_MOTION_VIDEO, LPB_RESIDUE_QUICKTIME_MDTA_KEY, "com.huawei.movingphoto", "com.huawei.movingphoto", fp_hw.c_str(),
                    LPB_COORD_STRUCTURED_SELECTOR, LPB_REMOVAL_DELETE, 1);
            }
            if (lpb::containers::mp4_get_mdta_key_fingerprint(vid_span, "com.openharmony.covertime", fp_ct)) {
                add_residue(out_residues, "huawei-vid-mdta-covertime", p,
                    LPB_ARTIFACT_MOTION_VIDEO, LPB_RESIDUE_QUICKTIME_MDTA_KEY, "com.openharmony.covertime", "com.openharmony.covertime", fp_ct.c_str(),
                    LPB_COORD_STRUCTURED_SELECTOR, LPB_REMOVAL_DELETE, 1);
            }
            std::vector<isobmff_metadata_key_track> track_keys;
            inspect_isobmff_metadata_keys(vid_span,track_keys);
            if (has_isobmff_metadata_key(track_keys,"mdta", "com.openharmony.timed_metadata.movingphoto")) {
                std::string fp_tr = lpb::crypto::compute_metadata_track_fingerprint("meta", "com.openharmony.timed_metadata.movingphoto");
                add_residue(out_residues, "huawei-vid-track-movingphoto", p,
                    LPB_ARTIFACT_MOTION_VIDEO, LPB_RESIDUE_QUICKTIME_METADATA_TRACK, "com.openharmony.timed_metadata.movingphoto", "com.openharmony.timed_metadata.movingphoto", fp_tr.c_str(),
                    LPB_COORD_STRUCTURED_SELECTOR, LPB_REMOVAL_DELETE, 1);
            }
        }
        return LPB_RESULT_OK;
    } else if (primary_data.size() >= 20 &&
               std::memcmp(primary_data.data() + primary_data.size() - 20, "LIVE_", 5) == 0) {
        set_error(context, "Huawei/Honor Moving Photo trailer is malformed or video range is corrupt.");
        set_inspection_status(context, LPB_INSPECTION_FAILURE_MALFORMED,
            LPB_INSPECTION_STAGE_PROTOCOL, LPB_CAPABILITY_HUAWEI_HONOR);
        set_inspection_subcode(context, huawei_failure_subcode);
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    return std::nullopt;
}

} // namespace inspector_detail

} // namespace lpb::media
