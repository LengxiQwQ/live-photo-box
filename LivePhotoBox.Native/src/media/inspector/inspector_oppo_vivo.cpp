#include "media/inspector/inspector_internal.h"

namespace lpb::media {

using namespace inspector_detail;

namespace {

bool check_vivo_x300(
    const std::vector<xmp_node>& nodes,
    size_t owner_description,
    uint64_t file_size,
    uint64_t& out_primary_len,
    uint64_t& out_gm_offset,
    uint64_t& out_gm_len,
    uint64_t& out_video_offset,
    uint64_t& out_video_len)
{
    container_directory_info dir;
    if (!find_container_directory(nodes, dir, owner_description) ||
        (dir.items.size() != 2 && dir.items.size() != 3)) {
        return false;
    }

    const auto& item0 = dir.items[0];
    const auto& item1 = dir.items[1];

    if (item0.semantic != "Primary" || item0.mime != "image/jpeg" ||
        item0.malformed_length || item0.malformed_padding ||
        (item0.has_length && item0.length != 0) ||
        (item0.has_padding && item0.padding != 0)) {
        return false;
    }
    const container_item_info* gainmap = nullptr;
    const container_item_info* motion = nullptr;
    if (dir.items.size() == 2) {
        if (item1.semantic != "MotionPhoto" || item1.mime != "video/mp4" ||
            !item1.has_length || item1.malformed_length || item1.length == 0 ||
            !item1.has_padding || item1.malformed_padding || item1.padding != 0) {
            return false;
        }
        motion = &item1;
    } else {
        const auto& item2 = dir.items[2];
        if (item1.semantic != "GainMap" || item1.mime != "image/jpeg" ||
            !item1.has_length || item1.malformed_length || item1.length == 0 ||
            item1.has_padding || item1.malformed_padding ||
            item2.semantic != "MotionPhoto" || item2.mime != "video/mp4" ||
            !item2.has_length || item2.malformed_length || item2.length == 0 ||
            !item2.has_padding || item2.malformed_padding || item2.padding != 0) {
            return false;
        }
        gainmap = &item1;
        motion = &item2;
    }

    if (motion == nullptr || motion->length == 0) {
        return false;
    }

    const uint64_t gainmap_length = gainmap != nullptr ? gainmap->length : 0;
    const uint64_t motion_length = motion->length;

    if (motion_length >= file_size || gainmap_length > file_size - motion_length ||
        file_size - motion_length - gainmap_length == 0) {
        return false;
    }

    out_video_len = motion_length;
    out_video_offset = file_size - motion_length;
    out_gm_len = gainmap_length;
    out_gm_offset = out_video_offset - gainmap_length;
    out_primary_len = out_gm_offset;
    return true;
}

bool extract_vivo_id_from_bytes(const uint8_t* data, size_t start, size_t end, std::string& out) {
    constexpr std::string_view key = "\"com.android.camera.livephoto\":\"";
    if (!data || start > end || end - start < key.size()) return false;
    const std::string_view bytes(reinterpret_cast<const char*>(data), end);
    const size_t key_pos = bytes.find(key, start);
    if (key_pos == std::string_view::npos || key_pos + key.size() > end) return false;
    const size_t value_start = key_pos + key.size();
    const size_t value_end = bytes.find('"', value_start);
    if (value_end == std::string_view::npos || value_end > end) return false;
    const std::string_view id = bytes.substr(value_start, value_end - value_start);
    if (id.empty() || id.size() > 127) return false;
    out.assign(id);
    return true;
}

} // namespace

namespace inspector_detail {

bool extract_vivo_id_from_image(const std::vector<uint8_t>& data, uint64_t jpeg_end, std::string& out,
    size_t* tail_start) {
    constexpr std::string_view marker="cameralbum!";
    constexpr uint8_t tail[]={255,255,255,255,0x1b,0x2a,0x39,0x48,0x57,0x66,0x75,0x84,0x93,0xa2,0xb3};
    if(jpeg_end>data.size() || data.size()<marker.size()+19+4)return false;
    const auto bytes=std::string_view(reinterpret_cast<const char*>(data.data()),data.size());
    const size_t album=bytes.rfind(marker);
    if(album==std::string_view::npos || album<jpeg_end || album<8 ||
       album+marker.size()>data.size() || data.size()-album-marker.size()<19)return false;
    const size_t record=album+marker.size();const uint32_t record_length=read_be32u(data.data()+record);
    if(record_length<19 || record_length!=data.size()-record ||
       !std::equal(std::begin(tail),std::end(tail),data.end()-sizeof(tail)))return false;
    const uint32_t json_length=read_be32u(data.data()+album-4);
    if(json_length>album-8)return false;
    const size_t start=album-8-json_length;
    if(start<jpeg_end || std::memcmp(data.data()+start,"vivo",4))return false;
    const size_t json_start=start+4,json_end=album-4;
    lpb::media::vivo_json_detail::parser json{std::span<const uint8_t>(data),json_start,json_end};
    if(!json.object(true) || json.p!=json_end)return false;
    const lpb::media::vivo_json_member* pairing=nullptr;
    for(const auto& item:json.root) if(item.key=="com.android.camera.livephoto") {if(pairing)return false;pairing=&item;}
    const size_t id_length=record_length-19;
    if(!pairing || !pairing->string_value || pairing->value.empty() || pairing->value.size()>127 ||
       pairing->value.size()!=id_length || std::memcmp(data.data()+record+4,pairing->value.data(),id_length))return false;
    out=pairing->value;if(tail_start)*tail_start=start;return true;
}

bool extract_vivo_id_from_video(const std::vector<uint8_t>& data, std::string& out) {
    constexpr std::string_view user_type = "vivoMediaExtInfo";
    size_t p = 0;
    while (p < data.size()) {
        isobmff_box_header box{};
        if (!try_read_box_header(data.data(), p, data.size(), box)) return false;
        if (box.size >= box.header_size + 16 && std::memcmp(data.data() + p + 4, "uuid", 4) == 0 &&
            std::memcmp(data.data() + p + box.header_size, user_type.data(), user_type.size()) == 0) {
            return extract_vivo_id_from_bytes(data.data(), p + box.header_size + 16, p + box.size, out);
        }
        p += box.size;
    }
    return false;
}

std::optional<lpb_result> try_inspect_vivo_legacy_dual_file(
    lpb_context* context,
    const std::vector<uint8_t>& primary_data,
    uint64_t primary_size,
    uint64_t jpeg_end,
    bool has_jpeg_end,
    const std::vector<uint8_t>& sec_data,
    uint64_t secondary_size,
    lpb_video_container sec_vid_cont,
    lpb_source_media_facts* out_facts,
    std::vector<lpb_confirmed_residue>* out_residues) noexcept
{
    // 2. Check Vivo Legacy Dual-File
    std::string vivo_image_id;
    std::string vivo_video_id;
    size_t vivo_tail_start=0;
    const bool vivo_img_ok = has_jpeg_end && extract_vivo_id_from_image(primary_data, jpeg_end, vivo_image_id, &vivo_tail_start);
    const bool vivo_vid_ok = extract_vivo_id_from_video(sec_data, vivo_video_id);

    if (vivo_img_ok && vivo_vid_ok) {
        const bool secondary_structurally_valid = sec_vid_cont != LPB_VIDEO_CONTAINER_MP4 ||
            is_valid_isobmff_media_range(sec_data.data(), sec_data.size(), 0, sec_data.size());
        if (!secondary_structurally_valid) {
            set_error(context, "Vivo legacy secondary video is not a valid ISO-BMFF container.");
            set_inspection_status(context, LPB_INSPECTION_FAILURE_MALFORMED, LPB_INSPECTION_STAGE_CONTAINER, LPB_CAPABILITY_VIVO_LEGACY);
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        if (vivo_image_id == vivo_video_id) {
            out_facts->protocol = LPB_SOURCE_PROTOCOL_VIVO_LEGACY_DUAL;
            out_facts->motion_video.is_present = 1;
            out_facts->motion_video.container = sec_vid_cont;
            out_facts->motion_video.file_range.offset = 0;
            out_facts->motion_video.file_range.length = secondary_size;
            out_facts->motion_video.source_index = 1;
            lpb::media::target_primary_observation observed;std::string image_error;
            const std::span<const uint8_t> owned_primary(primary_data.data(),vivo_tail_start);
            if(!lpb::media::observe_target_primary(owned_primary,observed,image_error) ||
               observed.container!=LPB_IMAGE_CONTAINER_JPEG || observed.has_video ||
               lpb::media::target_primary_has_live_binding(observed)) {
                set_error(context,image_error.empty()?"Vivo legacy primary asset graph is malformed or has conflicting live ownership.":image_error.c_str());
                set_inspection_status(context,LPB_INSPECTION_FAILURE_MALFORMED,LPB_INSPECTION_STAGE_CONTAINER,LPB_CAPABILITY_VIVO_LEGACY);
                return LPB_RESULT_INVALID_ARGUMENT;
            }
            for(const auto& asset:observed.auxiliaries) {
                bool added=false;
                if(asset.semantic=="GainMap") added=publish_gainmap_auxiliary(out_facts,primary_data,LPB_IMAGE_CONTAINER_JPEG,asset.range);
                else {
                    const char* identity=asset.semantic=="MpfAuxiliaryImage"?"mpf-image:2":
                        asset.semantic=="MiCameraSubimage"?"micamera:xmpmeta:subimage":
                        asset.semantic=="MiCameraLensWatermark"?"micamera:xmpmeta:lenswatermark":
                        asset.semantic=="Original"?"auxiliary:original:0":nullptr;
                    if(identity)added=publish_auxiliary_item(out_facts,primary_data,LPB_IMAGE_CONTAINER_JPEG,
                        asset.range,LPB_AUX_REPRESENTATION_EMBEDDED,LPB_AUX_OWNER_PRIMARY,asset.selector_id,
                        asset.relationship.c_str(),asset.semantic.c_str(),identity,"primary:0",
                        asset.semantic=="MiCameraLensWatermark"?LPB_AUX_CODEC_COPY:LPB_AUX_CODEC_JPEG);
                }
                if(!added) {
                    set_error(context,"Vivo legacy JPEG auxiliary ownership cannot be published safely.");
                    set_inspection_status(context,LPB_INSPECTION_FAILURE_MALFORMED,LPB_INSPECTION_STAGE_CONTAINER,LPB_CAPABILITY_VIVO_LEGACY);
                    return LPB_RESULT_INVALID_ARGUMENT;
                }
            }
            if(std::any_of(observed.auxiliaries.begin(),observed.auxiliaries.end(),[](const auto& a){return a.semantic=="MpfAuxiliaryImage";})) {
                mpf_vendor_primary vendor;
                if(observe_mpf_vendor_primary(owned_primary,vendor) && vendor.metadata_length &&
                   !publish_preservation_carrier(out_facts,primary_data,LPB_PRESERVATION_CARRIER_CONTAINER_METADATA,
                     {vendor.metadata_offset,vendor.metadata_length},"primary-metadata:VLDMAGIC","CameraMetadata","primary:0","opaque-camera-metadata")) {
                    set_error(context,"Vivo legacy JPEG camera metadata carrier cannot be published safely.");
                    set_inspection_status(context,LPB_INSPECTION_FAILURE_MALFORMED,LPB_INSPECTION_STAGE_CONTAINER,LPB_CAPABILITY_VIVO_LEGACY);
                    return LPB_RESULT_INVALID_ARGUMENT;
                }
            }
            out_facts->primary_image.file_range.length=vivo_tail_start;
            out_facts->protocol_tail_range.offset=vivo_tail_start;
            out_facts->protocol_tail_range.length=primary_size-vivo_tail_start;
            strncpy_s(out_facts->pairing_identifier, vivo_image_id.c_str(), _TRUNCATE);

            if (out_residues) {
                if (contains_text(sec_data, "vivoMediaExtInfo")) {
                    std::string fp_uuid;
                    size_t p_box = 0;
                    while (p_box < sec_data.size()) {
                        isobmff_box_header box{};
                        if (!try_read_box_header(sec_data.data(), p_box, sec_data.size(), box)) break;
                        if (box.size >= 24 && std::memcmp(sec_data.data() + p_box + 4, "uuid", 4) == 0 &&
                            std::memcmp(sec_data.data() + p_box + box.header_size, "vivoMediaExtInfo", 16) == 0) {
                            fp_uuid = lpb::crypto::compute_isobmff_box_fingerprint("uuid", box.size, sec_data.data() + p_box + box.header_size, box.size - box.header_size);
                            break;
                        }
                        p_box += box.size;
                    }
                    add_residue(out_residues, "vivo-legacy-vid-uuid", LPB_SOURCE_PROTOCOL_VIVO_LEGACY_DUAL,
                        LPB_ARTIFACT_MOTION_VIDEO, LPB_RESIDUE_UUID_BOX, "vivoMediaExtInfo", "vivoMediaExtInfo", fp_uuid.c_str());
                }
                std::string fp_lp, fp_it, fp_gallery;
                if (lpb::containers::mp4_get_mdta_key_fingerprint(sec_data, "com.android.camera.livephoto", fp_lp)) {
                    add_residue(out_residues, "vivo-legacy-vid-mdta-livephoto", LPB_SOURCE_PROTOCOL_VIVO_LEGACY_DUAL,
                        LPB_ARTIFACT_MOTION_VIDEO, LPB_RESIDUE_QUICKTIME_MDTA_KEY, "com.android.camera.livephoto", "com.android.camera.livephoto", fp_lp.c_str());
                }
                if (lpb::containers::mp4_get_mdta_key_fingerprint(sec_data, "com.android.camera.imageTime", fp_it)) {
                    add_residue(out_residues, "vivo-legacy-vid-mdta-imagetime", LPB_SOURCE_PROTOCOL_VIVO_LEGACY_DUAL,
                        LPB_ARTIFACT_MOTION_VIDEO, LPB_RESIDUE_QUICKTIME_MDTA_KEY, "com.android.camera.imageTime", "com.android.camera.imageTime", fp_it.c_str());
                }
                if (lpb::containers::mp4_get_mdta_key_fingerprint(sec_data, "com.vivo.gallery.livePhoto", fp_gallery)) {
                    add_residue(out_residues, "vivo-legacy-vid-mdta-gallery", LPB_SOURCE_PROTOCOL_VIVO_LEGACY_DUAL,
                        LPB_ARTIFACT_MOTION_VIDEO, LPB_RESIDUE_QUICKTIME_MDTA_KEY, "com.vivo.gallery.livePhoto", "com.vivo.gallery.livePhoto", fp_gallery.c_str());
                }
            }
            return LPB_RESULT_OK;
        } else {
            set_error(context, "Vivo legacy dual-file pairing identifier mismatch.");
            set_inspection_status(context, LPB_INSPECTION_FAILURE_AMBIGUOUS,
                LPB_INSPECTION_STAGE_PAIRING, LPB_CAPABILITY_VIVO_LEGACY);
            return LPB_RESULT_INVALID_ARGUMENT;
        }
    }
    if (vivo_img_ok && !vivo_vid_ok) {
        set_error(context, "Vivo legacy dual-file pairing mismatch: missing pairing identifier on secondary video.");
        set_inspection_status(context, LPB_INSPECTION_FAILURE_AMBIGUOUS,
            LPB_INSPECTION_STAGE_PAIRING, LPB_CAPABILITY_VIVO_LEGACY);
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    if (!vivo_img_ok && vivo_vid_ok) {
        set_error(context, "Vivo legacy dual-file pairing mismatch: missing pairing identifier on primary image.");
        set_inspection_status(context, LPB_INSPECTION_FAILURE_AMBIGUOUS,
            LPB_INSPECTION_STAGE_PAIRING, LPB_CAPABILITY_VIVO_LEGACY);
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    return std::nullopt;
}

lpb_result inspect_vivo_x300(
    lpb_context* context,
    const std::vector<uint8_t>& primary_data,
    uint64_t primary_size,
    const std::vector<xmp_node>& nodes,
    size_t xmp_owner_description,
    lpb_source_media_facts* out_facts,
    std::vector<lpb_confirmed_residue>* out_residues) noexcept
{
    set_inspection_status(context, LPB_INSPECTION_FAILURE_MALFORMED,
        LPB_INSPECTION_STAGE_PROTOCOL, LPB_CAPABILITY_VIVO_X300);
    uint64_t v_ver = 0;
    int v_res = get_global_attribute_u64(nodes, vivo_camera_namespace, "VMotionPhotoVersion", v_ver);
    if (v_res < 0) {
        set_error(context, "Conflicting or malformed VCamera:VMotionPhotoVersion attribute.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    if (v_res == 0) {
        set_error(context, "Vivo X300+ Live Photo candidate missing required VCamera:VMotionPhotoVersion.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    if (v_ver != 1) {
        set_error(context, "Vivo X300+ Live Photo candidate has unsupported VCamera:VMotionPhotoVersion (must be 1).");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    uint64_t pri_len = 0, gm_off = 0, gm_len = 0, vid_off = 0, vid_len = 0;
    if (!check_vivo_x300(nodes, xmp_owner_description, primary_size,
            pri_len, gm_off, gm_len, vid_off, vid_len)) {
        set_error(context, "Vivo X300+ XMP contains invalid or missing container directory or malformed items.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    if (gm_len != 0 && !is_valid_jpeg_media_range(primary_data.data(), primary_data.size(), gm_off, gm_len)) {
        set_error(context, "Vivo X300+ GainMap range is not a valid JPEG.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    uint64_t observed_primary_end = 0;
    // The XMP directory's Primary boundary must be either the exact JPEG EOI
    // or a complete JPEG followed by one strictly validated ordinary vivo
    // camera/gallery trailer (optional self-partitioning EStream + "vivo" +
    // ordinary JSON + BE32 + "cameralbum!"). Never absorb trailer bytes into
    // the neutral JPEG artifact.
    if (!find_jpeg_end(primary_data, observed_primary_end) ||
        observed_primary_end == 0 || observed_primary_end > pri_len ||
        pri_len != gm_off ||
        !is_valid_jpeg_media_range(primary_data.data(), primary_data.size(), 0, observed_primary_end)) {
        set_error(context, "Vivo X300+ Primary range is not the complete declared JPEG image.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    if (observed_primary_end < pri_len) {
        const auto gap = std::span<const uint8_t>(primary_data).subspan(
            static_cast<size_t>(observed_primary_end),
            static_cast<size_t>(pri_len - observed_primary_end));
        if (!observe_vivo_ordinary_jpeg_trailer(gap)) {
            set_error(context, "Vivo X300+ contains unexplained or malformed bytes between Primary JPEG and the next resource.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }
    }
    if (!is_valid_isobmff_media_range(primary_data.data(), primary_data.size(), vid_off, vid_len)) {
        set_error(context, "Vivo X300+ video range is not a valid ISO-BMFF MP4.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    out_facts->protocol = LPB_SOURCE_PROTOCOL_VIVO_X300;
    out_facts->primary_image.file_range.offset = 0;
    out_facts->primary_image.file_range.length = observed_primary_end;
    if (gm_len != 0) {
        out_facts->gain_map.is_present = 1;
        out_facts->gain_map.container = LPB_IMAGE_CONTAINER_JPEG;
        out_facts->gain_map.file_range.offset = gm_off;
        out_facts->gain_map.file_range.length = gm_len;
        if (!publish_gainmap_auxiliary(out_facts, primary_data, LPB_IMAGE_CONTAINER_JPEG,
                out_facts->gain_map.file_range)) {
            set_error(context, "Vivo X300+ GainMap could not be bound to an auxiliary identity.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }
    }
    out_facts->motion_video.is_present = 1;
    out_facts->motion_video.container = LPB_VIDEO_CONTAINER_MP4;
    out_facts->motion_video.file_range.offset = vid_off;
    out_facts->motion_video.file_range.length = vid_len;

    const auto modern_movie=std::span<const uint8_t>(primary_data).subspan(static_cast<size_t>(vid_off),static_cast<size_t>(vid_len));
    vivo_modern_inventory modern;
    if(!observe_vivo_modern(modern_movie,modern)) {
        set_error(context,"Malformed, duplicate or shadowed modern vivo video mixed metadata ownership.");return LPB_RESULT_INVALID_ARGUMENT;
    }

    isobmff_video_presentation_timeline timeline{};
    std::vector<const isobmff_video_presentation_sample*> visible_samples;
    if (inspect_isobmff_video_presentation_timeline(modern_movie, timeline)) {
        for (const auto& sample : timeline.presentation_order) {
            if (sample.visible) visible_samples.push_back(&sample);
        }
    }
    const auto ceiling_us = [](int64_t time_100ns) noexcept -> int64_t {
        return time_100ns / 10 + (time_100ns % 10 != 0 ? 1 : 0);
    };
    const auto resolve_time_100ns_frame = [&](int64_t time_100ns, size_t& out_index) -> bool {
        if (visible_samples.empty() || time_100ns < 0) return false;
        const auto* last = visible_samples.back();
        if (last->normalized_time_100ns > INT64_MAX - last->duration_100ns) return false;
        if (time_100ns < visible_samples.front()->normalized_time_100ns || time_100ns >= last->normalized_time_100ns + last->duration_100ns) return false;
        out_index = 0;
        for (size_t i = 1; i < visible_samples.size() && visible_samples[i]->normalized_time_100ns <= time_100ns; ++i) out_index = i;
        return true;
    };
    const auto resolve_time_frame = [&](int64_t us, size_t& out_index) -> bool {
        if (us < 0 || us > INT64_MAX / 10) return false;
        return resolve_time_100ns_frame(us * 10, out_index);
    };

    out_facts->timing.cover_timestamp_us = -1;
    out_facts->timing.cover_frame_index = -1;
    if (!visible_samples.empty() && visible_samples.size() <= static_cast<size_t>(INT32_MAX)) {
        out_facts->timing.total_frames = static_cast<int32_t>(visible_samples.size());
    }
    if (modern.found && modern.has_new_cover_time) {
        if (modern.new_cover_time_ms > static_cast<uint64_t>(INT64_MAX / 1000)) {
            set_error(context, "Vivo X300+ newCoverTime overflows supported microsecond range.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        const int64_t cover_us = static_cast<int64_t>(modern.new_cover_time_ms) * 1000;
        if (!visible_samples.empty()) {
            if (modern.has_image_time && modern.image_time >= visible_samples.size()) {
                set_error(context, "Vivo X300+ imageTime frame index exceeds video frame count.");
                return LPB_RESULT_INVALID_ARGUMENT;
            }
            const auto* last = visible_samples.back();
            size_t resolved_idx = 0;
            bool cover_resolved = false;
            if (last->normalized_time_100ns <= INT64_MAX - last->duration_100ns &&
                static_cast<int64_t>(modern.new_cover_time_ms) == (last->normalized_time_100ns + last->duration_100ns) / 10000) {
                const size_t last_idx = visible_samples.size() - 1;
                out_facts->timing.cover_frame_index = static_cast<int32_t>(last_idx);
                out_facts->timing.cover_timestamp_us = ceiling_us(visible_samples[last_idx]->normalized_time_100ns);
                cover_resolved = true;
            } else if (resolve_time_frame(cover_us, resolved_idx)) {
                out_facts->timing.cover_frame_index = static_cast<int32_t>(resolved_idx);
                out_facts->timing.cover_timestamp_us = cover_us;
                cover_resolved = true;
            }
            if (cover_resolved && modern.has_image_time) {
                out_facts->timing.primary_timestamp_present = 1;
                out_facts->timing.primary_timestamp_us = ceiling_us(visible_samples[static_cast<size_t>(modern.image_time)]->normalized_time_100ns);
            }
        } else {
            out_facts->timing.cover_timestamp_us = cover_us;
        }
    } else if (modern.found && modern.has_image_time) {
        if (!visible_samples.empty()) {
            if (modern.image_time >= visible_samples.size()) {
                set_error(context, "Vivo X300+ imageTime frame index exceeds video frame count.");
                return LPB_RESULT_INVALID_ARGUMENT;
            }
            const size_t idx = static_cast<size_t>(modern.image_time);
            out_facts->timing.cover_frame_index = static_cast<int32_t>(idx);
            out_facts->timing.cover_timestamp_us = ceiling_us(visible_samples[idx]->normalized_time_100ns);
        }
    } else {
        int64_t cover_time = 0;
        const int xmp_state = get_global_attribute_i64(nodes, google_camera_namespace, "MotionPhotoPresentationTimestampUs", cover_time);
        if (xmp_state < 0 || (xmp_state > 0 && cover_time < -1)) {
            set_error(context, "Conflicting or malformed GCamera:MotionPhotoPresentationTimestampUs attribute.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        if (xmp_state == 0 || cover_time == -1) {
            if (!visible_samples.empty()) {
                const auto* last = visible_samples.back();
                size_t mid_idx = 0;
                if (last->normalized_time_100ns <= INT64_MAX - last->duration_100ns &&
                    resolve_time_100ns_frame((last->normalized_time_100ns + last->duration_100ns) / 2, mid_idx)) {
                    out_facts->timing.cover_frame_index = static_cast<int32_t>(mid_idx);
                    out_facts->timing.cover_timestamp_us = ceiling_us(visible_samples[mid_idx]->normalized_time_100ns);
                }
            }
        } else if (visible_samples.empty()) {
            out_facts->timing.cover_timestamp_us = cover_time;
        } else {
            size_t resolved_idx = 0;
            if (resolve_time_frame(cover_time, resolved_idx)) {
                out_facts->timing.cover_timestamp_us = cover_time;
                out_facts->timing.cover_frame_index = static_cast<int32_t>(resolved_idx);
            }
        }
    }
    empty_audio_placeholder placeholder;
    if(modern.binding&&!observe_empty_audio_placeholder(modern_movie,placeholder)) {
        set_error(context,"Ambiguous or unsupported empty-audio placeholder relationship.");return LPB_RESULT_INVALID_ARGUMENT;
    }
    if(placeholder.found) {
        const auto owned=modern_movie.subspan(placeholder.begin,placeholder.end-placeholder.begin);
        const std::string fingerprint=lpb::crypto::compute_isobmff_box_fingerprint("trak",owned.size(),owned.data(),owned.size());
        add_residue(out_residues,"vivo-modern-empty-audio",LPB_SOURCE_PROTOCOL_VIVO_X300,
            LPB_ARTIFACT_MOTION_VIDEO,LPB_RESIDUE_QUICKTIME_METADATA_TRACK,"soun:no-sample-table","EmptyAudioPlaceholder",fingerprint.c_str(),
            LPB_COORD_STRUCTURED_SELECTOR,LPB_REMOVAL_REBUILD_CONTAINER);
    }
    if(modern.binding||modern.compatibility||modern.has_gallery_edit_key) {
        const auto owned=modern_movie.subspan(modern.box_begin,modern.box_end-modern.box_begin);
        const std::string fingerprint=lpb::crypto::compute_isobmff_box_fingerprint("uuid",owned.size(),owned.data(),owned.size());
        add_residue(out_residues,"vivo-modern-vid-binding",LPB_SOURCE_PROTOCOL_VIVO_X300,
            LPB_ARTIFACT_MOTION_VIDEO,LPB_RESIDUE_UUID_BOX,"vivoMediaExtInfo","vivoMediaExtInfo.live-fields",fingerprint.c_str(),
            LPB_COORD_STRUCTURED_SELECTOR,LPB_REMOVAL_REBUILD_CONTAINER);
    }
    if (out_residues) {
        if (has_attribute_name_in_nodes(nodes, google_camera_namespace, "MotionPhoto")) {
            std::string val = get_attribute_value_in_nodes(nodes, google_camera_namespace, "MotionPhoto");
            std::string fp = lpb::crypto::compute_xmp_property_fingerprint(google_camera_namespace, "MotionPhoto", val);
            add_residue(out_residues, "google-v2-xmp-motionphoto", LPB_SOURCE_PROTOCOL_VIVO_X300,
                LPB_ARTIFACT_PRIMARY_IMAGE, LPB_RESIDUE_XMP_PROPERTY, "GCamera:MotionPhoto", "MotionPhoto", fp.c_str());
        }
        if (has_attribute_name_in_nodes(nodes, google_camera_namespace, "MotionPhotoVersion")) {
            std::string val = get_attribute_value_in_nodes(nodes, google_camera_namespace, "MotionPhotoVersion");
            std::string fp = lpb::crypto::compute_xmp_property_fingerprint(google_camera_namespace, "MotionPhotoVersion", val);
            add_residue(out_residues, "google-v2-xmp-version", LPB_SOURCE_PROTOCOL_VIVO_X300,
                LPB_ARTIFACT_PRIMARY_IMAGE, LPB_RESIDUE_XMP_PROPERTY, "GCamera:MotionPhotoVersion", "MotionPhotoVersion", fp.c_str());
        }
        if (has_attribute_name_in_nodes(nodes, vivo_camera_namespace, "VMotionPhotoVersion")) {
            std::string val = get_attribute_value_in_nodes(nodes, vivo_camera_namespace, "VMotionPhotoVersion");
            std::string fp = lpb::crypto::compute_xmp_property_fingerprint(vivo_camera_namespace, "VMotionPhotoVersion", val);
            add_residue(out_residues, "vivo-xmp-version", LPB_SOURCE_PROTOCOL_VIVO_X300,
                LPB_ARTIFACT_PRIMARY_IMAGE, LPB_RESIDUE_XMP_PROPERTY, "VMotionPhotoVersion", "VMotionPhotoVersion", fp.c_str());
        }
        if (has_attribute_name_in_nodes(nodes, vivo_camera_namespace, "VMotionPhotoSource")) {
            std::string val = get_attribute_value_in_nodes(nodes, vivo_camera_namespace, "VMotionPhotoSource");
            std::string fp = lpb::crypto::compute_xmp_property_fingerprint(vivo_camera_namespace, "VMotionPhotoSource", val);
            add_residue(out_residues, "vivo-xmp-source", LPB_SOURCE_PROTOCOL_VIVO_X300,
                LPB_ARTIFACT_PRIMARY_IMAGE, LPB_RESIDUE_XMP_PROPERTY, "VMotionPhotoSource", "VMotionPhotoSource", fp.c_str());
        }
        if (has_attribute_name_in_nodes(nodes, vivo_camera_namespace, "VMotionPhotoFlags")) {
            std::string val = get_attribute_value_in_nodes(nodes, vivo_camera_namespace, "VMotionPhotoFlags");
            std::string fp = lpb::crypto::compute_xmp_property_fingerprint(vivo_camera_namespace, "VMotionPhotoFlags", val);
            add_residue(out_residues, "vivo-xmp-flags", LPB_SOURCE_PROTOCOL_VIVO_X300,
                LPB_ARTIFACT_PRIMARY_IMAGE, LPB_RESIDUE_XMP_PROPERTY, "VMotionPhotoFlags", "VMotionPhotoFlags", fp.c_str());
        }
        if (has_attribute_name_in_nodes(nodes, vivo_camera_namespace, "VMediaKitVersion")) {
            std::string val = get_attribute_value_in_nodes(nodes, vivo_camera_namespace, "VMediaKitVersion");
            std::string fp = lpb::crypto::compute_xmp_property_fingerprint(vivo_camera_namespace, "VMediaKitVersion", val);
            add_residue(out_residues, "vivo-xmp-mediakit", LPB_SOURCE_PROTOCOL_VIVO_X300,
                LPB_ARTIFACT_PRIMARY_IMAGE, LPB_RESIDUE_XMP_PROPERTY, "VMediaKitVersion", "VMediaKitVersion", fp.c_str());
        }
        if (has_attribute_name_in_nodes(nodes, google_camera_namespace, "MotionPhotoPresentationTimestampUs")) {
            std::string val = get_attribute_value_in_nodes(nodes, google_camera_namespace, "MotionPhotoPresentationTimestampUs");
            std::string fp = lpb::crypto::compute_xmp_property_fingerprint(google_camera_namespace, "MotionPhotoPresentationTimestampUs", val);
            add_residue(out_residues, "google-v2-xmp-pts", LPB_SOURCE_PROTOCOL_VIVO_X300,
                LPB_ARTIFACT_PRIMARY_IMAGE, LPB_RESIDUE_XMP_PROPERTY, "GCamera:MotionPhotoPresentationTimestampUs", "MotionPhotoPresentationTimestampUs", fp.c_str());
        }
        container_directory_info v_dir;
        if (find_container_directory(nodes, v_dir, xmp_owner_description)) {
            for (const auto& item : v_dir.items) {
                if (item.semantic == "MotionPhoto") {
                    std::string fp = lpb::crypto::compute_xmp_container_item_fingerprint(
                        item.semantic, item.mime, item.length, item.padding, item.has_padding);
                    add_residue(out_residues, "google-v2-container-item-motionphoto", LPB_SOURCE_PROTOCOL_VIVO_X300,
                        LPB_ARTIFACT_PRIMARY_IMAGE, LPB_RESIDUE_XMP_CONTAINER_ITEM, "Item:Semantic=MotionPhoto", "MotionPhoto", fp.c_str());
                    break;
                }
            }
        }
    }
    return LPB_RESULT_OK;
}

lpb_result inspect_oppo_live_photo(
    lpb_context* context,
    const std::vector<uint8_t>& primary_data,
    uint64_t primary_size,
    lpb_image_container img_cont,
    uint64_t jpeg_end,
    bool has_jpeg_end,
    const std::vector<xmp_node>& nodes,
    size_t xmp_owner_description,
    lpb_source_media_facts* out_facts,
    std::vector<lpb_confirmed_residue>* out_residues) noexcept
{
    set_inspection_status(context, LPB_INSPECTION_FAILURE_MALFORMED,
        LPB_INSPECTION_STAGE_PROTOCOL, LPB_CAPABILITY_OPPO);
    std::string_view g_mp;
    int g_mp_res = get_global_attribute_string(nodes, google_camera_namespace, "MotionPhoto", g_mp);
    if (g_mp_res <= 0 || g_mp != "1") {
        set_error(context, "OPPO Live Photo candidate missing required GCamera:MotionPhoto=\"1\".");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    uint64_t g_mp_ver = 0;
    int g_mp_ver_res = get_global_attribute_u64(nodes, google_camera_namespace, "MotionPhotoVersion", g_mp_ver);
    if (g_mp_ver_res <= 0 || g_mp_ver != 1) {
        set_error(context, "OPPO Live Photo candidate missing required GCamera:MotionPhotoVersion=1.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    std::string_view op_owner;
    int op_owner_res = get_global_attribute_string(nodes, oppo_camera_namespace, "MotionPhotoOwner", op_owner);
    if (op_owner_res <= 0 || op_owner != "oplus") {
        set_error(context, "OPPO Live Photo candidate missing or invalid OpCamera:MotionPhotoOwner (must be \"oplus\").");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    uint64_t olive_ver = 0;
    int olive_res = get_global_attribute_u64(nodes, oppo_camera_namespace, "OLivePhotoVersion", olive_ver);
    if (olive_res < 0) {
        set_error(context, "Conflicting or malformed OpCamera:OLivePhotoVersion attribute.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    if (olive_res == 0 || (olive_ver != 1 && olive_ver != 2)) {
        set_error(context, "OPPO Live Photo candidate missing or unsupported OpCamera:OLivePhotoVersion (must be 1 or 2).");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    uint64_t op_vid_len = 0;
    int op_res = get_global_attribute_u64(nodes, oppo_camera_namespace, "VideoLength", op_vid_len);
    if (op_res <= 0 || op_vid_len == 0) {
        set_error(context, "OPPO VideoLength attribute is missing, malformed, conflicting, or zero.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    container_directory_info dir;
    if (!find_container_directory(nodes, dir, xmp_owner_description) || dir.items.empty()) {
        set_error(context, "OPPO Live Photo candidate missing or malformed Container:Directory.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    const auto& pri_item = dir.items[0];
    if (pri_item.semantic != "Primary") {
        set_error(context, "OPPO Live Photo Container:Directory Primary item must be first.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    if (pri_item.mime.empty()) {
        set_error(context, "OPPO Live Photo Primary item missing required Mime attribute.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    if (img_cont != LPB_IMAGE_CONTAINER_JPEG || pri_item.mime != "image/jpeg") {
        set_error(context, "OPPO Live Photo Primary item MIME must be image/jpeg for JPEG container.");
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
            set_error(context, "OPPO Live Photo Container:Directory contains unrecognized item.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }
    }

    if (primary_count != 1 || motion_count != 1 || dir.items.back().semantic != "MotionPhoto") {
        set_error(context, "OPPO Live Photo Container:Directory must have exactly 1 Primary and 1 MotionPhoto (last).");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    if (gainmap_count > 1) {
        set_error(context, "OPPO Live Photo Container:Directory contains duplicate GainMap items.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    if (original_count > 1) {
        set_error(context, "OPPO Live Photo Container:Directory contains duplicate Original items.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    if (motion_item->mime != "video/mp4") {
        set_error(context, "OPPO Live Photo MotionPhoto item MIME must be video/mp4.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    if (!motion_item->has_length || motion_item->length < op_vid_len || motion_item->malformed_length) {
        set_error(context, "OPPO MotionPhoto item length is smaller than VideoLength, missing, or malformed.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    if (gainmap_item != nullptr) {
        if (gainmap_item->mime != "image/jpeg") {
            set_error(context, "OPPO Live Photo GainMap item MIME must be image/jpeg.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        if (!gainmap_item->has_length || gainmap_item->length == 0 || gainmap_item->malformed_length || gainmap_item->malformed_padding) {
            set_error(context, "OPPO Live Photo GainMap item length or padding is missing, malformed, or zero.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }
    }

    if (original_item != nullptr) {
        if (original_item->mime != "image/jpeg") {
            set_error(context, "OPPO Live Photo Original item MIME must be image/jpeg.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        if (!original_item->has_length || original_item->length == 0 || original_item->malformed_length || original_item->malformed_padding) {
            set_error(context, "OPPO Live Photo Original item length or padding is missing, malformed, or zero.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }
    }
    if (pri_item.malformed_padding || motion_item->malformed_padding) {
        set_error(context, "OPPO Live Photo Primary or MotionPhoto item padding is malformed.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    const uint64_t motion_item_len = motion_item->length;
    if (motion_item_len >= primary_size) {
        set_error(context, "OPPO MotionPhoto item length exceeds file size.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    const uint64_t motion_item_offset = primary_size - motion_item_len;
    const uint64_t video_offset = motion_item_offset;
    const uint64_t pure_vid_len = op_vid_len;
    const uint64_t tail_len = motion_item_len - pure_vid_len;
    const uint64_t tail_offset = video_offset + pure_vid_len;

    if (!is_valid_isobmff_media_range(primary_data.data(), primary_data.size(), video_offset, pure_vid_len)) {
        set_error(context, "OPPO video range is not a valid ISO-BMFF MP4.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    out_facts->protocol = LPB_SOURCE_PROTOCOL_OPPO_LIVE_PHOTO;
    out_facts->motion_video.is_present = 1;
    out_facts->motion_video.container = LPB_VIDEO_CONTAINER_MP4;
    out_facts->motion_video.file_range.offset = video_offset;
    out_facts->motion_video.file_range.length = pure_vid_len;

    if (tail_len > 0) {
        out_facts->protocol_tail_range.offset = tail_offset;
        out_facts->protocol_tail_range.length = tail_len;
        opaque_camera_record_inventory ordinary_records;
        uint64_t extracted_video_length=0;
        if (!bind_opaque_camera_records_source(primary_data,video_offset,pure_vid_len,
                ordinary_records,extracted_video_length) ||
            !publish_preservation_carrier(out_facts,primary_data,LPB_PRESERVATION_CARRIER_OPAQUE_FRAGMENT,
                {ordinary_records.block_offset,ordinary_records.block_length},"camera-records:0",
                "OpaqueCameraRecords","primary:0","self-relative-record-directory-v1")) {
            set_error(context,"[UnsupportedLayout] Ordinary camera records have no complete validated source partition.");
            return LPB_RESULT_UNSUPPORTED;
        }
        out_facts->motion_video.file_range.length=extracted_video_length;
    }

    // Walk declared Container:Directory items backward from MotionPhoto so any order
    // (e.g. [Primary, GainMap, Original, MotionPhoto] or [Primary, Original, GainMap, MotionPhoto])
    // and optional Item:Padding values resolve to exact byte ranges.
    uint64_t next_res_offset = motion_item_offset;
    for (size_t idx = dir.items.size() - 1; idx > 1; --idx) {
        const auto& item = dir.items[idx - 1];
        const uint64_t pad = item.has_padding ? item.padding : 0;
        if (pad >= next_res_offset) {
            set_error(context, "OPPO auxiliary item padding exceeds image boundary.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        next_res_offset -= pad;

        if (item.semantic == "Original") {
            const uint64_t orig_len = item.length;
            if (orig_len >= next_res_offset) {
                set_error(context, "OPPO Original length exceeds image boundary.");
                return LPB_RESULT_INVALID_ARGUMENT;
            }
            const uint64_t orig_off = next_res_offset - orig_len;
            if (!is_valid_jpeg_or_composite_media_range(primary_data.data(), primary_data.size(), orig_off, orig_len)) {
                set_error(context, "OPPO Original range is not a valid JPEG.");
                return LPB_RESULT_INVALID_ARGUMENT;
            }
            if (!publish_auxiliary_item(
                    out_facts, primary_data, LPB_IMAGE_CONTAINER_JPEG,
                    { orig_off, orig_len }, LPB_AUX_REPRESENTATION_MATERIALIZED,
                    LPB_AUX_OWNER_PRIMARY, 0, "Original", "Original",
                    "oppo:container:item:Original", "primary:0", LPB_AUX_CODEC_JPEG)) {
                set_error(context, "OPPO Original could not be bound to a unique auxiliary identity.");
                return LPB_RESULT_INVALID_ARGUMENT;
            }
            next_res_offset = orig_off;
        } else if (item.semantic == "GainMap") {
            const uint64_t gm_len = item.length;
            if (gm_len >= next_res_offset) {
                set_error(context, "OPPO GainMap length exceeds image boundary.");
                return LPB_RESULT_INVALID_ARGUMENT;
            }
            const uint64_t gm_off = next_res_offset - gm_len;
            if (!is_valid_jpeg_media_range(primary_data.data(), primary_data.size(), gm_off, gm_len)) {
                set_error(context, "OPPO GainMap range is not a valid JPEG.");
                return LPB_RESULT_INVALID_ARGUMENT;
            }
            out_facts->gain_map.is_present = 1;
            out_facts->gain_map.container = LPB_IMAGE_CONTAINER_JPEG;
            out_facts->gain_map.file_range.offset = gm_off;
            out_facts->gain_map.file_range.length = gm_len;
            if (!publish_gainmap_auxiliary(out_facts, primary_data, LPB_IMAGE_CONTAINER_JPEG,
                    out_facts->gain_map.file_range)) {
                set_error(context, "OPPO GainMap could not be bound to an auxiliary identity.");
                return LPB_RESULT_INVALID_ARGUMENT;
            }
            next_res_offset = gm_off;
        }
    }

    if (!has_jpeg_end || jpeg_end > next_res_offset ||
        !is_valid_jpeg_media_range(primary_data.data(), primary_data.size(), 0, jpeg_end)) {
        set_error(context, "OPPO primary JPEG boundary is malformed or overlaps the next resource.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    // The verified OPPO sample carries a 16-byte zero alignment gap
    // before the first appended resource even though its Primary item
    // omits Padding.  Treat only an all-zero gap as vendor alignment;
    // never absorb it into the neutral JPEG artifact.
    if (jpeg_end < next_res_offset) {
        const auto gap_begin = primary_data.begin() + static_cast<std::ptrdiff_t>(jpeg_end);
        const auto gap_end = primary_data.begin() + static_cast<std::ptrdiff_t>(next_res_offset);
        if (!std::all_of(gap_begin, gap_end, [](uint8_t byte) { return byte == 0; })) {
            set_error(context, "OPPO contains undeclared non-zero bytes between Primary JPEG and the next resource.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }
    }

    out_facts->primary_image.file_range.offset = 0;
    out_facts->primary_image.file_range.length = jpeg_end;

    int64_t cover_time = 0;
    const bool has_current_cover = get_global_attribute_i64(nodes, google_camera_namespace,
        "MotionPhotoPresentationTimestampUs", cover_time) > 0;
    int64_t primary_time = 0;
    if (get_global_attribute_i64(nodes, oppo_camera_namespace,
            "MotionPhotoPrimaryPresentationTimestampUs", primary_time) > 0 && primary_time >= 0) {
        out_facts->timing.primary_timestamp_present = 1;
        out_facts->timing.primary_timestamp_us = primary_time;
        if (!has_current_cover) cover_time = primary_time;
    }
    out_facts->timing.cover_timestamp_us = cover_time;

    if (out_residues) {
        if (has_attribute_name_in_nodes(nodes, oppo_camera_namespace, "OLivePhotoVersion")) {
            std::string val = get_attribute_value_in_nodes(nodes, oppo_camera_namespace, "OLivePhotoVersion");
            std::string fp = lpb::crypto::compute_xmp_property_fingerprint(oppo_camera_namespace, "OLivePhotoVersion", val);
            add_residue(out_residues, "oppo-xmp-version", LPB_SOURCE_PROTOCOL_OPPO_LIVE_PHOTO,
                LPB_ARTIFACT_PRIMARY_IMAGE, LPB_RESIDUE_XMP_PROPERTY, "OLivePhotoVersion", "OLivePhotoVersion", fp.c_str());
        }
        if (has_attribute_name_in_nodes(nodes, oppo_camera_namespace, "VideoLength")) {
            std::string val = get_attribute_value_in_nodes(nodes, oppo_camera_namespace, "VideoLength");
            std::string fp = lpb::crypto::compute_xmp_property_fingerprint(oppo_camera_namespace, "VideoLength", val);
            add_residue(out_residues, "oppo-xmp-videolength", LPB_SOURCE_PROTOCOL_OPPO_LIVE_PHOTO,
                LPB_ARTIFACT_PRIMARY_IMAGE, LPB_RESIDUE_XMP_PROPERTY, "VideoLength", "VideoLength", fp.c_str());
        }
        if (has_attribute_name_in_nodes(nodes, oppo_camera_namespace, "MotionPhotoOwner")) {
            std::string val = get_attribute_value_in_nodes(nodes, oppo_camera_namespace, "MotionPhotoOwner");
            std::string fp = lpb::crypto::compute_xmp_property_fingerprint(oppo_camera_namespace, "MotionPhotoOwner", val);
            add_residue(out_residues, "oppo-xmp-owner", LPB_SOURCE_PROTOCOL_OPPO_LIVE_PHOTO,
                LPB_ARTIFACT_PRIMARY_IMAGE, LPB_RESIDUE_XMP_PROPERTY, "MotionPhotoOwner", "MotionPhotoOwner", fp.c_str());
        }
        if (has_attribute_name_in_nodes(nodes, oppo_camera_namespace, "MotionPhotoPrimaryPresentationTimestampUs")) {
            std::string val = get_attribute_value_in_nodes(nodes, oppo_camera_namespace, "MotionPhotoPrimaryPresentationTimestampUs");
            std::string fp = lpb::crypto::compute_xmp_property_fingerprint(oppo_camera_namespace, "MotionPhotoPrimaryPresentationTimestampUs", val);
            add_residue(out_residues, "oppo-xmp-pts", LPB_SOURCE_PROTOCOL_OPPO_LIVE_PHOTO,
                LPB_ARTIFACT_PRIMARY_IMAGE, LPB_RESIDUE_XMP_PROPERTY, "MotionPhotoPrimaryPresentationTimestampUs", "MotionPhotoPrimaryPresentationTimestampUs", fp.c_str());
        }
        if (has_attribute_name_in_nodes(nodes, google_camera_namespace, "MotionPhotoPresentationTimestampUs")) {
            std::string val = get_attribute_value_in_nodes(nodes, google_camera_namespace, "MotionPhotoPresentationTimestampUs");
            std::string fp = lpb::crypto::compute_xmp_property_fingerprint(google_camera_namespace, "MotionPhotoPresentationTimestampUs", val);
            add_residue(out_residues, "google-v2-xmp-pts", LPB_SOURCE_PROTOCOL_OPPO_LIVE_PHOTO,
                LPB_ARTIFACT_PRIMARY_IMAGE, LPB_RESIDUE_XMP_PROPERTY, "GCamera:MotionPhotoPresentationTimestampUs", "MotionPhotoPresentationTimestampUs", fp.c_str());
        }
        if (has_attribute_name_in_nodes(nodes, oppo_camera_namespace, "MotionPhotoEnable")) {
            std::string val = get_attribute_value_in_nodes(nodes, oppo_camera_namespace, "MotionPhotoEnable");
            std::string fp = lpb::crypto::compute_xmp_property_fingerprint(oppo_camera_namespace, "MotionPhotoEnable", val);
            add_residue(out_residues, "oppo-xmp-enable", LPB_SOURCE_PROTOCOL_OPPO_LIVE_PHOTO,
                LPB_ARTIFACT_PRIMARY_IMAGE, LPB_RESIDUE_XMP_PROPERTY, "MotionPhotoEnable", "MotionPhotoEnable", fp.c_str());
        }
        container_directory_info oppo_dir;
        if (find_container_directory(nodes, oppo_dir, xmp_owner_description)) {
            for (const auto& item : oppo_dir.items) {
                if (item.semantic == "MotionPhoto") {
                    std::string fp = lpb::crypto::compute_xmp_container_item_fingerprint(
                        item.semantic, item.mime, item.length, item.padding, item.has_padding);
                    add_residue(out_residues, "oppo-container-item-motionphoto", LPB_SOURCE_PROTOCOL_OPPO_LIVE_PHOTO,
                        LPB_ARTIFACT_PRIMARY_IMAGE, LPB_RESIDUE_XMP_CONTAINER_ITEM, "Item:Semantic=MotionPhoto", "MotionPhoto", fp.c_str());
                    break;
                }
            }
        }
        if (has_attribute_name_in_nodes(nodes, google_camera_namespace, "MotionPhoto")) {
            std::string val = get_attribute_value_in_nodes(nodes, google_camera_namespace, "MotionPhoto");
            std::string fp = lpb::crypto::compute_xmp_property_fingerprint(google_camera_namespace, "MotionPhoto", val);
            add_residue(out_residues, "google-v2-xmp-motionphoto", LPB_SOURCE_PROTOCOL_OPPO_LIVE_PHOTO,
                LPB_ARTIFACT_PRIMARY_IMAGE, LPB_RESIDUE_XMP_PROPERTY, "GCamera:MotionPhoto", "MotionPhoto", fp.c_str());
        }
        if (has_attribute_name_in_nodes(nodes, google_camera_namespace, "MotionPhotoVersion")) {
            std::string val = get_attribute_value_in_nodes(nodes, google_camera_namespace, "MotionPhotoVersion");
            std::string fp = lpb::crypto::compute_xmp_property_fingerprint(google_camera_namespace, "MotionPhotoVersion", val);
            add_residue(out_residues, "google-v2-xmp-version", LPB_SOURCE_PROTOCOL_OPPO_LIVE_PHOTO,
                LPB_ARTIFACT_PRIMARY_IMAGE, LPB_RESIDUE_XMP_PROPERTY, "GCamera:MotionPhotoVersion", "MotionPhotoVersion", fp.c_str());
        }
    }
    return LPB_RESULT_OK;
}

} // namespace inspector_detail

} // namespace lpb::media
