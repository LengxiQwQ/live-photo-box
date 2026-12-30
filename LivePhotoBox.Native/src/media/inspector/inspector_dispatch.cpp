#include "media/inspector/inspector_internal.h"
#include "media/iso21496_gainmap.h"

namespace lpb::media {

using namespace inspector_detail;

lpb_result discover_media_candidate(lpb_context* context, const char* path, lpb_media_candidate_v1* out) noexcept {
    if (!context || !path || !out || out->struct_size != sizeof(*out) || out->api_version != 1)
        return LPB_RESULT_INVALID_ARGUMENT;
    *out = {}; out->struct_size = sizeof(*out); out->api_version = 1; out->flags = 1;
    try {
        windows_readonly_source source;
        const fs::path filename{std::u8string(reinterpret_cast<const char8_t*>(path))};
        if (!source.open(filename)) return LPB_RESULT_INVALID_ARGUMENT;
        out->file_size = source.size();
        constexpr uint64_t read_budget = 4ULL * 1024 * 1024;
        bool cancelled = false;
        auto read = [&](uint64_t offset, std::span<uint8_t> bytes) {
            if (lpb_context_check_cancelled(context) != LPB_RESULT_OK) { cancelled = true; return false; }
            if (bytes.size() > read_budget - out->bytes_read || offset > source.size() || bytes.size() > source.size() - offset)
                return false;
            if (!source.read_at(offset, bytes)) return false;
            out->bytes_read += bytes.size(); return true;
        };
        std::vector<uint8_t> header(static_cast<size_t>(std::min<uint64_t>(source.size(), 512 * 1024)));
        if (!read(0, header)) return cancelled ? LPB_RESULT_CANCELLED : LPB_RESULT_INVALID_ARGUMENT;
        out->image_container = detect_image_container(header);
        out->video_container = detect_video_container(header);
        std::string apple_id, vivo_id;
        bool ambiguous = false;
        if (out->image_container == LPB_IMAGE_CONTAINER_JPEG) {
            // Only actual pre-SOS metadata segments own the Apple MakerNote.
            // We do not scan compressed pixels or arbitrary strings for an ID.
            bool reached_scan = false;
            size_t p = 2;
            for (size_t steps = 0; steps < 4096 && p + 2 <= header.size(); ++steps) {
                if (header[p++] != 0xff) break;
                while (p < header.size() && header[p] == 0xff) ++p;
                if (p >= header.size()) break;
                const auto marker = header[p++];
                if (marker == 0xda) { reached_scan = true; break; }
                if (marker == 0xd9 || marker == 0 || marker == 0xd8 || (marker >= 0xd0 && marker <= 0xd7)) break;
                if (marker == 1) continue;
                if (p + 2 > header.size()) break;
                const size_t length = (static_cast<size_t>(header[p]) << 8) | header[p + 1];
                if (length < 2 || length > header.size() - p) break;
                p += length;
            }
            if (reached_scan) {
                extract_apple_cid_from_image(context, header, LPB_IMAGE_CONTAINER_JPEG, apple_id, ambiguous);
                // The signed vivo trailer is anchored at EOF. Its own lengths,
                // JSON ownership and preceding JPEG EOI must agree.
                const uint64_t tail_size = std::min<uint64_t>(source.size(), 1024 * 1024);
                const uint64_t tail_offset = source.size() - tail_size;
                std::vector<uint8_t> tail(static_cast<size_t>(tail_size));
                size_t tail_start = 0;
                if (read(tail_offset, tail) && extract_vivo_id_from_image(tail, 0, vivo_id, &tail_start)) {
                    std::array<uint8_t, 2> end{};
                    const uint64_t absolute_start = tail_offset + tail_start;
                    if (absolute_start < 2 || !read(absolute_start - 2, end) || end[0] != 0xff || end[1] != 0xd9)
                        vivo_id.clear();
                }
            }
            out->role = 1;
        } else if (out->image_container == LPB_IMAGE_CONTAINER_UNKNOWN && out->video_container != LPB_VIDEO_CONTAINER_UNKNOWN) {
            // Walk the real top-level graph with 64-bit bounds. mdat bytes are
            // never materialized; isolated owned moov/uuid boxes can be parsed.
            uint64_t p = 0; size_t moov_count = 0, vivo_count = 0, steps = 0;
            bool complete = true;
            while (p < source.size()) {
                if (++steps > 4096 || source.size() - p < 8) { complete = false; break; }
                std::array<uint8_t, 16> box{};
                if (!read(p, std::span<uint8_t>(box.data(), 8))) { complete = false; break; }
                uint64_t length = read_be32u(box.data());
                uint64_t box_header = 8;
                if (length == 1) {
                    if (!read(p + 8, std::span<uint8_t>(box.data() + 8, 8))) { complete = false; break; }
                    length = 0; for (size_t i = 8; i < 16; ++i) length = (length << 8) | box[i];
                    box_header = 16;
                } else if (length == 0) length = source.size() - p;
                if (length < box_header || length > source.size() - p) { complete = false; break; }
                const bool moov = std::memcmp(box.data() + 4, "moov", 4) == 0;
                const bool uuid = std::memcmp(box.data() + 4, "uuid", 4) == 0;
                if (moov || uuid) {
                    const uint64_t limit = moov ? 2ULL * 1024 * 1024 : 1024ULL * 1024;
                    if (length > limit) { complete = false; break; }
                    std::vector<uint8_t> owned(static_cast<size_t>(length));
                    if (!read(p, owned)) { complete = false; break; }
                    if (moov) {
                        if (++moov_count != 1) { complete = false; break; }
                        extract_apple_cid_from_video(context, owned, apple_id);
                    } else {
                        vivo_modern_inventory inventory;
                        if (!observe_vivo_modern(owned, inventory)) { complete = false; break; }
                        if (inventory.found) {
                            if (++vivo_count != 1) { complete = false; break; }
                            if (inventory.binding) vivo_id = inventory.pairing;
                        }
                    }
                }
                p += length;
            }
            if (!complete) { apple_id.clear(); vivo_id.clear(); }
            out->role = 2;
        }
        if (cancelled || lpb_context_check_cancelled(context) != LPB_RESULT_OK) return LPB_RESULT_CANCELLED;
        if (!source.capture_identity(out->identity) || !source.verify_same_identity(filename)) return LPB_RESULT_SOURCE_CHANGED;
        if (!ambiguous && (apple_id.empty() != vivo_id.empty())) {
            const auto& id = apple_id.empty() ? vivo_id : apple_id;
            if (id.size() < sizeof(out->identifier)) {
                out->protocol = apple_id.empty() ? LPB_SOURCE_PROTOCOL_VIVO_LEGACY_DUAL : LPB_SOURCE_PROTOCOL_APPLE_LIVE_PHOTO;
                std::memcpy(out->identifier, id.data(), id.size()); out->flags |= 2;
            }
        }
        return LPB_RESULT_OK;
    } catch (const std::bad_alloc&) { return LPB_RESULT_UNSUPPORTED; }
      catch (...) { return LPB_RESULT_INTERNAL_ERROR; }
}

lpb_result discover_pairing_hint(lpb_context* context, const char* path, lpb_pairing_hint_v1* out) noexcept {
    if(!context||!path||!out||out->struct_size!=sizeof(*out)||out->api_version!=1)return LPB_RESULT_INVALID_ARGUMENT;
    *out={};out->struct_size=sizeof(*out);out->api_version=1;
    try {
        windows_readonly_source lease;
        const fs::path source{std::u8string(reinterpret_cast<const char8_t*>(path))};
        if(!lease.open(source))return LPB_RESULT_INVALID_ARGUMENT;
        if(lpb_context_check_cancelled(context)!=LPB_RESULT_OK)return LPB_RESULT_CANCELLED;
        lpb_source_media_facts checked{};checked.struct_size=sizeof(checked);
        const auto inspected=inspect_source(context,path,nullptr,&checked);
        lpb_inspection_status status{};status.struct_size=sizeof(status);
        const bool legacy_orphan=inspected!=LPB_RESULT_OK&&
            lpb_get_last_inspection_status(context,&status)==LPB_RESULT_OK&&
            status.category==LPB_INSPECTION_FAILURE_AMBIGUOUS&&status.stage==LPB_INSPECTION_STAGE_PAIRING&&
            status.capability==LPB_CAPABILITY_VIVO_LEGACY;
        if(inspected!=LPB_RESULT_OK&&!legacy_orphan)return inspected;
        std::vector<uint8_t> bytes;
        if(!lease.read_all_bounded(4,1024ULL*1024*1024,bytes))return LPB_RESULT_UNSUPPORTED;
        std::string id;uint32_t protocol=0,role=0;
        const auto image=detect_image_container(bytes);
        if(image!=LPB_IMAGE_CONTAINER_UNKNOWN) {
            uint64_t end=0;size_t tail_start=0;
            if(image==LPB_IMAGE_CONTAINER_JPEG&&find_jpeg_end(bytes,end)&&extract_vivo_id_from_image(bytes,end,id,&tail_start)) {
                // No unexplained range can be hidden before the owned trailer.
                target_primary_observation primary;std::string error;
                if(!observe_target_primary(std::span<const uint8_t>(bytes.data(),tail_start),primary,error)||
                   primary.container!=LPB_IMAGE_CONTAINER_JPEG||primary.has_video||target_primary_has_live_binding(primary))return LPB_RESULT_INVALID_ARGUMENT;
                protocol=LPB_SOURCE_PROTOCOL_VIVO_LEGACY_DUAL;role=1;
            } else if(inspected==LPB_RESULT_OK&&checked.pairing_identifier[0]) {
                id=checked.pairing_identifier;protocol=LPB_SOURCE_PROTOCOL_APPLE_LIVE_PHOTO;role=1;
            }
        } else if(detect_video_container(bytes)!=LPB_VIDEO_CONTAINER_UNKNOWN) {
            vivo_modern_inventory mixed;
            if(!observe_vivo_modern(bytes,mixed))return LPB_RESULT_INVALID_ARGUMENT;
            if(mixed.found&&mixed.binding) {id=mixed.pairing;protocol=LPB_SOURCE_PROTOCOL_VIVO_LEGACY_DUAL;role=2;}
            else if(checked.pairing_identifier[0]) {id=checked.pairing_identifier;protocol=LPB_SOURCE_PROTOCOL_APPLE_LIVE_PHOTO;role=2;}
        }
        if(lpb_context_check_cancelled(context)!=LPB_RESULT_OK)return LPB_RESULT_CANCELLED;
        lpb_pairing_hint_v1 result{};result.struct_size=sizeof(result);result.api_version=1;
        if(!lease.capture_identity(result.identity)||!lease.verify_same_identity(source))return LPB_RESULT_SOURCE_CHANGED;
        result.protocol=protocol;result.role=role;
        lpb::crypto::sha256_buffer(bytes.data(),bytes.size(),result.sha256);
        if(id.size()>=sizeof(result.identifier))return LPB_RESULT_INVALID_ARGUMENT;
        std::memcpy(result.identifier,id.data(),id.size());
        *out=result;return LPB_RESULT_OK;
    }catch(...){return LPB_RESULT_INTERNAL_ERROR;}
}



// User composition inspects/authorizes each component independently. It never
// manufactures a pair or borrows another file's ContentIdentifier authority.
lpb_result inspect_independent_components(lpb_context* context,const char* primary_path,const char* secondary_path,
    uint32_t component,lpb_source_media_facts* out_facts,std::vector<lpb_confirmed_residue>* out_residues) {
    if(!context || !primary_path || !out_facts || out_facts->struct_size < sizeof(*out_facts) ||
        (component!=1 && component!=2))return LPB_RESULT_INVALID_ARGUMENT;
    try {
    auto result=inspect_source(context,primary_path,nullptr,out_facts,out_residues);
    if(component==1) {
        if(secondary_path || !out_facts->primary_image.is_present) {
            if(result==LPB_RESULT_OK) {
                set_error(context,"Independent image component inspection requires a primary image without a secondary path.");
                set_inspection_status(context,LPB_INSPECTION_FAILURE_INVALID_ARGUMENT,LPB_INSPECTION_STAGE_READ);
            }
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        if(result==LPB_RESULT_OK && out_facts->protocol!=LPB_SOURCE_PROTOCOL_NON_LIVE)return result;
        const auto primary_data=read_file_bytes(primary_path);
        uint8_t reread_hash[32]{};
        lpb::crypto::sha256_buffer(primary_data.data(), primary_data.size(), reread_hash);
        if (std::memcmp(reread_hash, out_facts->primary_sha256, 32) != 0) {
            set_error(context, "[SourceChanged] Primary image changed between initial inspection and component read.");
            return LPB_RESULT_SOURCE_CHANGED;
        }
        const auto img_cont=detect_image_container(primary_data);
        const uint64_t primary_size=primary_data.size();
        std::string single_vivo_id;uint64_t jpeg_end=0;size_t tail_start=0;
        if(img_cont==LPB_IMAGE_CONTAINER_JPEG && find_jpeg_end(primary_data,jpeg_end) &&
            extract_vivo_id_from_image(primary_data,jpeg_end,single_vivo_id,&tail_start)) {
            lpb_inspection_status status{};status.struct_size=sizeof(status);
            if(result!=LPB_RESULT_OK && (lpb_get_last_inspection_status(context,&status)!=LPB_RESULT_OK ||
                status.category!=LPB_INSPECTION_FAILURE_AMBIGUOUS || status.stage!=LPB_INSPECTION_STAGE_PAIRING ||
                status.capability!=LPB_CAPABILITY_VIVO_LEGACY)) return result;
            if(tail_start<jpeg_end || tail_start>primary_size) {
                set_error(context,"Vivo legacy primary image range is malformed.");
                set_inspection_status(context,LPB_INSPECTION_FAILURE_MALFORMED,LPB_INSPECTION_STAGE_CONTAINER,LPB_CAPABILITY_VIVO_LEGACY);
                return LPB_RESULT_INVALID_ARGUMENT;
            }
            const std::span<const uint8_t> owned(primary_data.data(),tail_start);
            lpb::media::target_primary_observation observed;std::string error;
            if(!lpb::media::observe_target_primary(owned,observed,error) ||
               observed.container!=LPB_IMAGE_CONTAINER_JPEG || observed.has_video ||
               lpb::media::target_primary_has_live_binding(observed)) {
                set_error(context,error.empty()?"Vivo legacy primary asset graph is malformed or has conflicting live ownership.":error.c_str());
                set_inspection_status(context,LPB_INSPECTION_FAILURE_MALFORMED,LPB_INSPECTION_STAGE_CONTAINER,LPB_CAPABILITY_VIVO_LEGACY);
                return LPB_RESULT_INVALID_ARGUMENT;
            }
            out_facts->auxiliary_count=0;
            out_facts->preservation_carrier_count=0;
            out_facts->gain_map={};
            out_facts->gain_map.struct_size=sizeof(lpb_gainmap_item_facts);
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
            if(std::any_of(observed.auxiliaries.begin(),observed.auxiliaries.end(),[](const auto& a){return a.semantic=="MpfAuxiliaryImage"||(a.semantic=="GainMap"&&a.selector_kind==4);})) {
                mpf_vendor_primary vendor;
                if(observe_mpf_vendor_primary(owned,vendor) && vendor.metadata_length &&
                   !publish_preservation_carrier(out_facts,primary_data,LPB_PRESERVATION_CARRIER_CONTAINER_METADATA,
                      {vendor.metadata_offset,vendor.metadata_length},"primary-metadata:VLDMAGIC","CameraMetadata","primary:0","opaque-camera-metadata")) {
                    set_error(context,"Vivo legacy JPEG camera metadata carrier cannot be published safely.");
                    set_inspection_status(context,LPB_INSPECTION_FAILURE_MALFORMED,LPB_INSPECTION_STAGE_CONTAINER,LPB_CAPABILITY_VIVO_LEGACY);
                    return LPB_RESULT_INVALID_ARGUMENT;
                }
            }
            out_facts->protocol=LPB_SOURCE_PROTOCOL_VIVO_LEGACY_DUAL;
            out_facts->primary_image.file_range.length=tail_start;
            out_facts->protocol_tail_range={tail_start,primary_size-tail_start};
            set_error(context,"");
            set_inspection_status(context,LPB_INSPECTION_FAILURE_NONE,LPB_INSPECTION_STAGE_NONE);
            set_inspection_subcode(context,LPB_INSPECTION_SUBCODE_NONE);
            return LPB_RESULT_OK;
        }
        bool rescued_mpf_apple_cid=false;
        if(result!=LPB_RESULT_OK && img_cont==LPB_IMAGE_CONTAINER_JPEG && out_facts->pairing_identifier[0]) {
            lpb_inspection_status status{};status.struct_size=sizeof(status);
            if(lpb_get_last_inspection_status(context,&status)==LPB_RESULT_OK &&
               status.category==LPB_INSPECTION_FAILURE_AMBIGUOUS &&
               status.stage==LPB_INSPECTION_STAGE_PAIRING &&
               status.capability==0) {
                std::string check_id;bool check_conflict=false;
                lpb::media::target_primary_observation observed;std::string error;
                if(extract_apple_cid_from_image(context,primary_data,img_cont,check_id,check_conflict) &&
                   !check_conflict && !check_id.empty() &&
                   lpb::media::observe_target_primary(primary_data,observed,error) &&
                   observed.container==LPB_IMAGE_CONTAINER_JPEG && !observed.has_video &&
                   !lpb::media::target_primary_has_live_binding(observed)) {
                    out_facts->auxiliary_count=0;
                    out_facts->preservation_carrier_count=0;
                    out_facts->gain_map={};
                    out_facts->gain_map.struct_size=sizeof(lpb_gainmap_item_facts);
                    bool all_published=true;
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
                        if(!added) { all_published=false; break; }
                    }
                    if(all_published && std::any_of(observed.auxiliaries.begin(),observed.auxiliaries.end(),[](const auto& a){return a.semantic=="MpfAuxiliaryImage"||(a.semantic=="GainMap"&&a.selector_kind==4);})) {
                        mpf_vendor_primary vendor;
                        if(observe_mpf_vendor_primary(primary_data,vendor) && vendor.metadata_length &&
                           !publish_preservation_carrier(out_facts,primary_data,LPB_PRESERVATION_CARRIER_CONTAINER_METADATA,
                              {vendor.metadata_offset,vendor.metadata_length},"primary-metadata:VLDMAGIC","CameraMetadata","primary:0","opaque-camera-metadata"))
                            all_published=false;
                    }
                    if(all_published) {
                        rescued_mpf_apple_cid=true;
                        set_error(context,"");
                        set_inspection_status(context,LPB_INSPECTION_FAILURE_NONE,LPB_INSPECTION_STAGE_NONE);
                        set_inspection_subcode(context,LPB_INSPECTION_SUBCODE_NONE);
                    }
                }
            }
        }
        if(result!=LPB_RESULT_OK && !rescued_mpf_apple_cid)return result;
        std::string id;bool conflict=false;
        if(extract_apple_cid_from_image(context,primary_data,img_cont,id,conflict)) {
            out_facts->protocol=LPB_SOURCE_PROTOCOL_APPLE_LIVE_PHOTO;
            if(out_residues) {
                std::string fp_0011, fp_0017, fp_0025, fp_002b;
                if (!lpb::protocols::apple::apple_image_get_tag_fingerprint(context, primary_data, img_cont, 0x0011, fp_0011) || fp_0011.empty()) {
                    set_error(context, "Apple MakerNote ContentIdentifier fingerprint could not be verified.");
                    set_inspection_status(context, LPB_INSPECTION_FAILURE_MALFORMED, LPB_INSPECTION_STAGE_METADATA, LPB_CAPABILITY_APPLE);
                    return LPB_RESULT_INVALID_ARGUMENT;
                }
                add_residue(out_residues, "apple-img-makernote-0011", LPB_SOURCE_PROTOCOL_APPLE_LIVE_PHOTO,
                    LPB_ARTIFACT_PRIMARY_IMAGE, LPB_RESIDUE_EXIF_MAKERNOTE_TAG, "0x0011", "ContentIdentifier", fp_0011.c_str(),
                    LPB_COORD_STRUCTURED_SELECTOR, LPB_REMOVAL_REBUILD_CONTAINER, 1);
                if (apple_image_has_tag(context, primary_data, img_cont, 0x0017)) {
                    if (!lpb::protocols::apple::apple_image_get_tag_fingerprint(context, primary_data, img_cont, 0x0017, fp_0017) || fp_0017.empty()) {
                        set_error(context, "Apple MakerNote tag 0x0017 fingerprint could not be verified.");
                        set_inspection_status(context, LPB_INSPECTION_FAILURE_MALFORMED, LPB_INSPECTION_STAGE_METADATA, LPB_CAPABILITY_APPLE);
                        return LPB_RESULT_INVALID_ARGUMENT;
                    }
                    add_residue(out_residues, "apple-img-makernote-0017", LPB_SOURCE_PROTOCOL_APPLE_LIVE_PHOTO,
                        LPB_ARTIFACT_PRIMARY_IMAGE, LPB_RESIDUE_EXIF_MAKERNOTE_TAG, "0x0017", "LivePhotoEntry17", fp_0017.c_str(),
                        LPB_COORD_STRUCTURED_SELECTOR, LPB_REMOVAL_REBUILD_CONTAINER, 1);
                }
                if (apple_image_has_tag(context, primary_data, img_cont, 0x0025)) {
                    if (!lpb::protocols::apple::apple_image_get_tag_fingerprint(context, primary_data, img_cont, 0x0025, fp_0025) || fp_0025.empty()) {
                        set_error(context, "Apple MakerNote tag 0x0025 fingerprint could not be verified.");
                        set_inspection_status(context, LPB_INSPECTION_FAILURE_MALFORMED, LPB_INSPECTION_STAGE_METADATA, LPB_CAPABILITY_APPLE);
                        return LPB_RESULT_INVALID_ARGUMENT;
                    }
                    add_residue(out_residues, "apple-img-makernote-0025", LPB_SOURCE_PROTOCOL_APPLE_LIVE_PHOTO,
                        LPB_ARTIFACT_PRIMARY_IMAGE, LPB_RESIDUE_EXIF_MAKERNOTE_TAG, "0x0025", "LivePhotoEntry25", fp_0025.c_str(),
                        LPB_COORD_STRUCTURED_SELECTOR, LPB_REMOVAL_REBUILD_CONTAINER, 1);
                }
                if (apple_image_has_tag(context, primary_data, img_cont, 0x002b)) {
                    if (!lpb::protocols::apple::apple_image_get_tag_fingerprint(context, primary_data, img_cont, 0x002b, fp_002b) || fp_002b.empty()) {
                        set_error(context, "Apple MakerNote tag 0x002b fingerprint could not be verified.");
                        set_inspection_status(context, LPB_INSPECTION_FAILURE_MALFORMED, LPB_INSPECTION_STAGE_METADATA, LPB_CAPABILITY_APPLE);
                        return LPB_RESULT_INVALID_ARGUMENT;
                    }
                    add_residue(out_residues, "apple-img-makernote-002b", LPB_SOURCE_PROTOCOL_APPLE_LIVE_PHOTO,
                        LPB_ARTIFACT_PRIMARY_IMAGE, LPB_RESIDUE_EXIF_MAKERNOTE_TAG, "0x002b", "LivePhotoEntry2B", fp_002b.c_str(),
                        LPB_COORD_STRUCTURED_SELECTOR, LPB_REMOVAL_REBUILD_CONTAINER, 1);
                }
            }
        }
        if (conflict) {
            set_error(context, "Apple image contains conflicting ContentIdentifiers in MakerNote.");
            set_inspection_status(context, LPB_INSPECTION_FAILURE_AMBIGUOUS, LPB_INSPECTION_STAGE_PAIRING, LPB_CAPABILITY_APPLE);
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        return LPB_RESULT_OK;
    }
    if(result!=LPB_RESULT_OK)return result;
    if(!secondary_path || out_facts->protocol!=LPB_SOURCE_PROTOCOL_NON_LIVE ||
        out_facts->pairing_identifier[0] || !out_facts->primary_image.is_present) {
        set_error(context,"Independent video component inspection requires a clean non-live primary image and a secondary video path.");
        set_inspection_status(context,out_facts->pairing_identifier[0]?LPB_INSPECTION_FAILURE_AMBIGUOUS:LPB_INSPECTION_FAILURE_INVALID_ARGUMENT,
            out_facts->pairing_identifier[0]?LPB_INSPECTION_STAGE_PAIRING:LPB_INSPECTION_STAGE_READ);
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    lpb_source_media_facts video{};video.struct_size=sizeof(video);
    result=inspect_source(context,secondary_path,nullptr,&video);
    if(result!=LPB_RESULT_OK)return result;
    if(video.primary_image.is_present || !video.motion_video.is_present) {
        set_error(context,"Secondary composition component is not a standalone video container.");
        set_inspection_status(context,LPB_INSPECTION_FAILURE_UNSUPPORTED,LPB_INSPECTION_STAGE_CONTAINER);
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    const auto sec_data=read_file_bytes(secondary_path);
    if(sec_data.empty()) {
        set_error(context,"Failed to read secondary composition video file.");
        set_inspection_status(context,LPB_INSPECTION_FAILURE_IO,LPB_INSPECTION_STAGE_READ);
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    out_facts->has_secondary_source=1;
    std::memcpy(out_facts->secondary_sha256,video.primary_sha256,32);
    out_facts->motion_video=video.motion_video;out_facts->motion_video.source_index=1;
    out_facts->timing=video.timing;
    std::string id;
    if(extract_apple_cid_from_video(context,sec_data,id)) {
        out_facts->protocol=LPB_SOURCE_PROTOCOL_APPLE_LIVE_PHOTO;
        if(out_residues) {                    std::vector<isobmff_metadata_key_track> track_keys;
                    inspect_isobmff_metadata_keys(sec_data,track_keys);
                    std::string fp_cid, fp_lp;
                    if (lpb::containers::mp4_get_mdta_key_fingerprint(sec_data, "com.apple.quicktime.content.identifier", fp_cid)) {
                        add_residue(out_residues, "apple-vid-mdta-cid", LPB_SOURCE_PROTOCOL_APPLE_LIVE_PHOTO,
                            LPB_ARTIFACT_MOTION_VIDEO, LPB_RESIDUE_QUICKTIME_MDTA_KEY, "com.apple.quicktime.content.identifier", "ContentIdentifier", fp_cid.c_str());
                    }
                    if (lpb::containers::mp4_get_mdta_key_fingerprint(sec_data, "com.apple.quicktime.live-photo", fp_lp)) {
                        add_residue(out_residues, "apple-vid-mdta-livephoto", LPB_SOURCE_PROTOCOL_APPLE_LIVE_PHOTO,
                            LPB_ARTIFACT_MOTION_VIDEO, LPB_RESIDUE_QUICKTIME_MDTA_KEY, "com.apple.quicktime.live-photo", "LivePhotoKey", fp_lp.c_str());
                    }
                    if (has_isobmff_metadata_key(track_keys,"mdta", "com.apple.quicktime.live-photo-info")) {
                        std::string fp = lpb::crypto::compute_metadata_track_fingerprint("meta", "com.apple.quicktime.live-photo-info");
                        add_residue(out_residues, "apple-vid-track-livephoto-info", LPB_SOURCE_PROTOCOL_APPLE_LIVE_PHOTO,
                            LPB_ARTIFACT_MOTION_VIDEO, LPB_RESIDUE_QUICKTIME_METADATA_TRACK, "com.apple.quicktime.live-photo-info", "LivePhotoInfoTrack", fp.c_str());
                    }
                    if (has_isobmff_metadata_key(track_keys,"mdta", "com.apple.quicktime.still-image-time")) {
                        std::string fp = lpb::crypto::compute_metadata_track_fingerprint("meta", "com.apple.quicktime.still-image-time");
                        add_residue(out_residues, "apple-vid-track-still-image-time", LPB_SOURCE_PROTOCOL_APPLE_LIVE_PHOTO,
                            LPB_ARTIFACT_MOTION_VIDEO, LPB_RESIDUE_QUICKTIME_METADATA_TRACK, "com.apple.quicktime.still-image-time", "StillImageTimeTrack", fp.c_str());
                    }
                    if (has_isobmff_metadata_key(track_keys,"mdta", "com.apple.quicktime.live-photo-still-image-transform")) {
                        std::string fp = lpb::crypto::compute_metadata_track_fingerprint("meta", "com.apple.quicktime.live-photo-still-image-transform");
                        add_residue(out_residues, "apple-vid-track-transform", LPB_SOURCE_PROTOCOL_APPLE_LIVE_PHOTO,
                            LPB_ARTIFACT_MOTION_VIDEO, LPB_RESIDUE_QUICKTIME_METADATA_TRACK, "com.apple.quicktime.live-photo-still-image-transform", "StillImageTransformTrack", fp.c_str());
                    }
                    if (has_isobmff_metadata_key(track_keys,"mdta", "com.apple.quicktime.live-photo-still-image-transform-reference-dimensions")) {
                        std::string fp = lpb::crypto::compute_metadata_track_fingerprint("meta", "com.apple.quicktime.live-photo-still-image-transform-reference-dimensions");
                        add_residue(out_residues, "apple-vid-track-reference-dimensions", LPB_SOURCE_PROTOCOL_APPLE_LIVE_PHOTO,
                            LPB_ARTIFACT_MOTION_VIDEO, LPB_RESIDUE_QUICKTIME_METADATA_TRACK, "com.apple.quicktime.live-photo-still-image-transform-reference-dimensions", "TransformReferenceDimensionsTrack", fp.c_str());
                    }        }
    } else if(extract_vivo_id_from_video(sec_data,id)) {
        out_facts->protocol=LPB_SOURCE_PROTOCOL_VIVO_LEGACY_DUAL;
        if(out_residues) {                    if (contains_text(sec_data, "vivoMediaExtInfo")) {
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
                    }        }
    }
    return LPB_RESULT_OK;
    } catch(const std::bad_alloc&) {
        set_error(context,"Independent component inspection exhausted its bounded execution allocation.");
        set_inspection_status(context,LPB_INSPECTION_FAILURE_UNSUPPORTED,LPB_INSPECTION_STAGE_READ);
        return LPB_RESULT_UNSUPPORTED;
    } catch(const std::exception& error) {
        set_error(context,error.what());return LPB_RESULT_INTERNAL_ERROR;
    } catch(...) {return LPB_RESULT_INTERNAL_ERROR;}
}

lpb_result inspect_source_with_plan(
    lpb_context* context,
    const char* primary_path,
    const char* secondary_path,
    lpb_source_media_facts* out_facts,
    lpb_extraction_plan** out_plan,
    std::vector<lpb_confirmed_residue>* out_residues,
    uint64_t* out_generation, uint32_t component) noexcept
{
    if (context == nullptr || out_facts == nullptr || out_plan == nullptr)
    {
        set_error(context, "Context, output facts, and output extraction plan are required.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    *out_plan = nullptr;
    if (out_generation != nullptr)
    {
        *out_generation = 0;
    }
    std::vector<lpb_confirmed_residue> residues;
    const lpb_result inspect_result = component ? inspect_independent_components(context, primary_path, secondary_path, component, out_facts, &residues) : inspect_source(
        context, primary_path, secondary_path, out_facts, &residues);
    if (inspect_result != LPB_RESULT_OK)
    {
        return inspect_result;
    }
    set_inspection_status(context, LPB_INSPECTION_FAILURE_NONE, LPB_INSPECTION_STAGE_NONE);
    set_inspection_subcode(context, LPB_INSPECTION_SUBCODE_NONE);

    if (out_residues != nullptr)
    {
        *out_residues = residues;
    }

    lpb_file_identity primary_identity{};
    std::wstring primary_final_path;
    if (!capture_file_identity(primary_path, primary_identity, primary_final_path))
    {
        set_error(context, "[SourceRangeUnreadable] Inspector could not capture primary source identity.");
        set_inspection_status(context, LPB_INSPECTION_FAILURE_IO, LPB_INSPECTION_STAGE_READ);
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    const bool has_secondary = secondary_path != nullptr && secondary_path[0] != '\0';
    lpb_file_identity secondary_identity{};
    std::wstring secondary_final_path;
    if (has_secondary && !capture_file_identity(secondary_path, secondary_identity, secondary_final_path))
    {
        set_error(context, "[SourceRangeUnreadable] Inspector could not capture secondary source identity.");
        set_inspection_status(context, LPB_INSPECTION_FAILURE_IO, LPB_INSPECTION_STAGE_READ);
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    try
    {
        lpb_extraction_plan_record plan{};
        plan.owner_context = context;
        plan.abi_version = LPB_NATIVE_ABI_VERSION;
        plan.plan_version = 1;
        plan.facts = *out_facts;
        plan.confirmed_residues = residues;
        plan.primary_identity = primary_identity;
        plan.secondary_identity = secondary_identity;
        plan.has_secondary = has_secondary;
        plan.primary_final_path = std::move(primary_final_path);
        plan.secondary_final_path = std::move(secondary_final_path);
        if (!generate_plan_token(context, plan.token))
        {
            set_error(context, "[InternalError] Failed to generate an opaque extraction plan token.");
            return LPB_RESULT_INTERNAL_ERROR;
        }
        std::scoped_lock lock(context->plan_mutex);
        if (context->next_plan_generation == 0)
        {
            set_error(context, "[InternalError] Extraction plan generation space is exhausted.");
            return LPB_RESULT_INTERNAL_ERROR;
        }
        const uint64_t generation = plan.generation = context->next_plan_generation++;
        context->extraction_plans.push_back(std::move(plan));
        LPB_TEST_INC(context, test_issued);
        *out_plan = plan_handle_from_token(context->extraction_plans.back().token);
        if (out_generation != nullptr)
        {
            *out_generation = generation;
        }
        return LPB_RESULT_OK;
    }
    catch (const std::exception& ex)
    {
        set_error(context, ex.what());
        return LPB_RESULT_INTERNAL_ERROR;
    }
    catch (...)
    {
        set_error(context, "Failed to allocate an extraction authority plan.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
}

int observe_source_xmp_integer(lpb_context* context, const std::vector<uint8_t>& bytes,
    lpb_image_container container, bool primary_position, bool micro_video,
    int64_t& value) noexcept {
    value = 0;
    try {
        bool invalid = false;
        const std::string packet = extract_xmp_string(context, bytes, container, &invalid);
        if (invalid) return -1;
        if (packet.empty()) return 0;
        std::vector<xmp_node> nodes;
        if (!scan_xmp_tree(packet, nodes)) return -1;
        return get_global_attribute_i64(nodes,
            primary_position ? oppo_camera_namespace : google_camera_namespace,
            primary_position ? "MotionPhotoPrimaryPresentationTimestampUs" :
                micro_video ? "MicroVideoPresentationTimestampUs" : "MotionPhotoPresentationTimestampUs", value);
    } catch (...) { value = 0; return -1; }
}

lpb_result inspect_source(
    lpb_context* context,
    const char* primary_path,
    const char* secondary_path,
    lpb_source_media_facts* out_facts,
    std::vector<lpb_confirmed_residue>* out_residues,
    bool share_existing_writer) noexcept
{
    if (!context || !primary_path || !out_facts) {
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    set_inspection_status(context, LPB_INSPECTION_FAILURE_NONE, LPB_INSPECTION_STAGE_NONE);
    set_inspection_subcode(context, LPB_INSPECTION_SUBCODE_NONE);
    // Every non-success path below must remain typed even when an older branch
    // has not supplied a more specific category yet.  Specific ambiguity,
    // unsupported, and I/O decisions override this conservative default.
    set_inspection_status(context, LPB_INSPECTION_FAILURE_MALFORMED, LPB_INSPECTION_STAGE_READ);

    if (out_residues) {
        out_residues->clear();
    }

    if (out_facts->struct_size < sizeof(lpb_source_media_facts)) {
        set_error(context, "out_facts struct_size is smaller than expected lpb_source_media_facts size.");
        set_inspection_status(context, LPB_INSPECTION_FAILURE_INVALID_ARGUMENT, LPB_INSPECTION_STAGE_READ);
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    std::memset(out_facts, 0, sizeof(lpb_source_media_facts));
    out_facts->struct_size = sizeof(lpb_source_media_facts);
    out_facts->primary_image.struct_size = sizeof(lpb_image_item_facts);
    out_facts->motion_video.struct_size = sizeof(lpb_video_item_facts);
    out_facts->gain_map.struct_size = sizeof(lpb_gainmap_item_facts);
    out_facts->timing.struct_size = sizeof(lpb_timing_facts);

    uint64_t primary_size = get_file_size(primary_path);
    if (primary_size == 0) {
        set_error(context, "Primary file is empty or does not exist.");
        set_inspection_status(context, LPB_INSPECTION_FAILURE_IO, LPB_INSPECTION_STAGE_READ);
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    std::vector<uint8_t> primary_data;
    try {
        primary_data = read_file_bytes(primary_path, 0, share_existing_writer);
    } catch (const std::bad_alloc&) {
        set_error(context, "Primary inspection snapshot allocation is unavailable; no extraction plan was issued.");
        set_inspection_status(context, LPB_INSPECTION_FAILURE_UNSUPPORTED, LPB_INSPECTION_STAGE_READ);
        return LPB_RESULT_INVALID_ARGUMENT;
    } catch (const std::length_error&) {
        set_error(context, "Primary inspection snapshot exceeds the allocator's supported length; no extraction plan was issued.");
        set_inspection_status(context, LPB_INSPECTION_FAILURE_UNSUPPORTED, LPB_INSPECTION_STAGE_READ);
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    if (primary_data.empty()) {
        set_error(context, "Failed to read primary file.");
        set_inspection_status(context, LPB_INSPECTION_FAILURE_IO, LPB_INSPECTION_STAGE_READ);
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    primary_size = primary_data.size();
    lpb::crypto::sha256_buffer(primary_data.data(), primary_data.size(), out_facts->primary_sha256);

    lpb_image_container img_cont = detect_image_container(primary_data);
    lpb_video_container vid_cont = detect_video_container(primary_data);
    uint64_t jpeg_end = 0;
    const bool has_jpeg_end = find_jpeg_end(primary_data, jpeg_end);

    if (img_cont == LPB_IMAGE_CONTAINER_JPEG && !has_jpeg_end) {
        set_error(context, "Primary JPEG image is structurally malformed or truncated.");
        set_inspection_status(context, LPB_INSPECTION_FAILURE_MALFORMED, LPB_INSPECTION_STAGE_CONTAINER);
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    std::vector<std::string> xmp_packets;
    lpb_inspection_failure_category jpeg_xmp_failure = LPB_INSPECTION_FAILURE_AMBIGUOUS;
    if (img_cont == LPB_IMAGE_CONTAINER_JPEG && jpeg_xmp_structure_invalid(primary_data, &xmp_packets, &jpeg_xmp_failure)) {
        set_error(context, "JPEG contains duplicate or malformed XMP packet(s).");
        set_inspection_status(context, jpeg_xmp_failure, LPB_INSPECTION_STAGE_METADATA);
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    out_facts->primary_image.container = img_cont;
    out_facts->primary_image.is_present = (img_cont != LPB_IMAGE_CONTAINER_UNKNOWN) ? 1 : 0;
    out_facts->primary_image.file_range.offset = 0;
    out_facts->primary_image.file_range.length = primary_size;

    // Dual file check
    if (secondary_path && std::strlen(secondary_path) > 0) {
        std::vector<uint8_t> sec_data;
        try {
            sec_data = read_file_bytes(secondary_path, 0, share_existing_writer);
        } catch (const std::bad_alloc&) {
            set_error(context, "Secondary inspection snapshot allocation is unavailable; no extraction plan was issued.");
            set_inspection_status(context, LPB_INSPECTION_FAILURE_UNSUPPORTED, LPB_INSPECTION_STAGE_READ);
            return LPB_RESULT_INVALID_ARGUMENT;
        } catch (const std::length_error&) {
            set_error(context, "Secondary inspection snapshot exceeds the allocator's supported length; no extraction plan was issued.");
            set_inspection_status(context, LPB_INSPECTION_FAILURE_UNSUPPORTED, LPB_INSPECTION_STAGE_READ);
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        uint64_t secondary_size = sec_data.size();
        if (secondary_size == 0) {
            set_error(context, "Secondary file is empty or does not exist.");
            set_inspection_status(context, LPB_INSPECTION_FAILURE_IO, LPB_INSPECTION_STAGE_READ);
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        lpb::crypto::sha256_buffer(sec_data.data(), sec_data.size(), out_facts->secondary_sha256);
        out_facts->has_secondary_source = 1;

        lpb_video_container sec_vid_cont = detect_video_container(sec_data);
        if (sec_vid_cont == LPB_VIDEO_CONTAINER_UNKNOWN) {
            set_error(context, "Secondary file is not a supported video container.");
            set_inspection_status(context, LPB_INSPECTION_FAILURE_UNSUPPORTED, LPB_INSPECTION_STAGE_CONTAINER);
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        // Validate the complete MOV media range before metadata pairing.  A
        // malformed/trailing-byte MOV must remain a container failure; if CID
        // extraction ran first, the generic "missing ContentIdentifier"
        // branch would hide that stronger diagnostic.
        if (sec_vid_cont == LPB_VIDEO_CONTAINER_MOV &&
            !is_valid_mov_container(sec_data.data(), sec_data.size())) {
            set_error(context, "Apple Live Photo secondary MOV video is structurally malformed.");
            set_inspection_status(context, LPB_INSPECTION_FAILURE_MALFORMED,
                LPB_INSPECTION_STAGE_CONTAINER, LPB_CAPABILITY_APPLE);
            return LPB_RESULT_INVALID_ARGUMENT;
        }

        // 1. Check Apple Live Photo Dual-File
        if (const auto handled = try_inspect_apple_dual_file(
                context, primary_data, img_cont, sec_data, secondary_size,
                sec_vid_cont, out_facts, out_residues); handled.has_value()) {
            return *handled;
        }

        // 2. Check Vivo Legacy Dual-File
        if (const auto handled = try_inspect_vivo_legacy_dual_file(
                context, primary_data, primary_size, jpeg_end, has_jpeg_end,
                sec_data, secondary_size, sec_vid_cont, out_facts, out_residues); handled.has_value()) {
            return *handled;
        }

        // If neither file contains Apple or Vivo pairing identity,
        // and both containers are structurally valid, this is a non-live pair.
        {
            if (img_cont == LPB_IMAGE_CONTAINER_JPEG && !has_jpeg_end) {
                set_error(context, "Primary image is a malformed or truncated JPEG.");
                set_inspection_status(context, LPB_INSPECTION_FAILURE_MALFORMED, LPB_INSPECTION_STAGE_CONTAINER);
                return LPB_RESULT_INVALID_ARGUMENT;
            }
            if (img_cont == LPB_IMAGE_CONTAINER_HEIC && !is_valid_heic_container(context, primary_data.data(), primary_data.size())) {
                set_error(context, "Primary image is a malformed HEIC container.");
                set_inspection_status(context, LPB_INSPECTION_FAILURE_MALFORMED, LPB_INSPECTION_STAGE_CONTAINER);
                return LPB_RESULT_INVALID_ARGUMENT;
            }
            if (sec_vid_cont == LPB_VIDEO_CONTAINER_MP4 && !is_valid_isobmff_media_range(sec_data.data(), sec_data.size(), 0, sec_data.size())) {
                set_error(context, "Secondary video is a malformed MP4 video.");
                set_inspection_status(context, LPB_INSPECTION_FAILURE_MALFORMED, LPB_INSPECTION_STAGE_CONTAINER);
                return LPB_RESULT_INVALID_ARGUMENT;
            }
            if (sec_vid_cont == LPB_VIDEO_CONTAINER_MOV && !is_valid_mov_container(sec_data.data(), sec_data.size())) {
                set_error(context, "Secondary video is a malformed MOV video.");
                set_inspection_status(context, LPB_INSPECTION_FAILURE_MALFORMED, LPB_INSPECTION_STAGE_CONTAINER);
                return LPB_RESULT_INVALID_ARGUMENT;
            }

            // An ordinary companion does not erase the primary's independently
            // owned GainMap/auxiliary graph. Reuse the authoritative single-image
            // observation, and refuse a hidden embedded-live source here.
            lpb_source_media_facts primary_facts{};primary_facts.struct_size=sizeof(primary_facts);
            std::vector<lpb_confirmed_residue> primary_residues;
            const auto primary_result=inspect_source(context,primary_path,nullptr,&primary_facts,&primary_residues,share_existing_writer);
            if(primary_result!=LPB_RESULT_OK)return primary_result;
            if(primary_facts.protocol!=LPB_SOURCE_PROTOCOL_NON_LIVE || !primary_facts.primary_image.is_present ||
                primary_facts.motion_video.is_present || primary_facts.pairing_identifier[0]) {
                set_error(context, "Dual-file non-live pair primary carries embedded live or pairing state.");
                set_inspection_status(context, LPB_INSPECTION_FAILURE_AMBIGUOUS, LPB_INSPECTION_STAGE_PAIRING);
                return LPB_RESULT_INVALID_ARGUMENT;
            }
            *out_facts=primary_facts;
            lpb::crypto::sha256_buffer(sec_data.data(),sec_data.size(),out_facts->secondary_sha256);
            out_facts->has_secondary_source=1;
            if(out_residues)*out_residues=std::move(primary_residues);
            return LPB_RESULT_OK;
        }
    }

    // Single file checks
    // 1. Huawei / Honor Moving Photo (ends with LIVE_)
    if (const auto handled = try_inspect_huawei_single(
            context, primary_data, primary_size, img_cont, jpeg_end,
            has_jpeg_end, xmp_packets, out_facts, out_residues); handled.has_value()) {
        return *handled;
    }

    // 2. Samsung JPEG (SEFT Trailer)
    if (const auto handled = try_inspect_samsung_jpeg(
            context, primary_data, primary_size, img_cont, jpeg_end,
            out_facts, out_residues); handled.has_value()) {
        return *handled;
    }

    // 3. Samsung HEIC (sefd box)
    if (const auto handled = try_inspect_samsung_heic(
            context, primary_data, primary_size, img_cont,
            out_facts, out_residues); handled.has_value()) {
        return *handled;
    }

    // 4. XMP-based protocols
    if (img_cont == LPB_IMAGE_CONTAINER_HEIC) {
        bool heif_xmp_invalid = false;
        std::string heif_xmp = extract_xmp_string(context, primary_data, img_cont, &heif_xmp_invalid);
        if (heif_xmp_invalid) {
            set_error(context, "HEIF contains malformed, duplicate, shadowed, or conflicting XMP items.");
            set_inspection_status(context, LPB_INSPECTION_FAILURE_AMBIGUOUS,
                LPB_INSPECTION_STAGE_METADATA);
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        if (!heif_xmp.empty()) xmp_packets.push_back(std::move(heif_xmp));
    }
    std::vector<xmp_node> nodes;
    bool xmp_parsed = false;
    if (!xmp_packets.empty()) {
        xmp_parsed = true;
        for (const auto& packet : xmp_packets) {
            if (!scan_xmp_tree(packet, nodes)) {
                xmp_parsed = false;
                break;
            }
        }
        if (!xmp_parsed) {
            const bool contains_live_property = std::any_of(xmp_packets.begin(), xmp_packets.end(), [](const std::string& packet) {
                return packet.find("MotionPhoto") != std::string::npos ||
                    packet.find("VideoLength") != std::string::npos ||
                    packet.find("MicroVideo") != std::string::npos ||
                    packet.find("VMotionPhoto") != std::string::npos ||
                    packet.find("OLivePhotoVersion") != std::string::npos ||
                    packet.find("VMediaKitVersion") != std::string::npos;
            });
            if (contains_live_property) {
                set_error(context, "Source image contains malformed or unparseable Live Photo XMP.");
                set_inspection_status(context, LPB_INSPECTION_FAILURE_MALFORMED,
                    LPB_INSPECTION_STAGE_METADATA);
                return LPB_RESULT_INVALID_ARGUMENT;
            }
        }
    }

    size_t xmp_owner_description = k_no_parent;
    if (xmp_parsed && !nodes.empty() &&
        !validate_xmp_protocol_ownership(nodes, xmp_owner_description)) {
        set_error(context, "Live Photo XMP properties and Container:Directory do not share one rdf:Description owner.");
        set_inspection_status(context, LPB_INSPECTION_FAILURE_AMBIGUOUS,
            LPB_INSPECTION_STAGE_METADATA);
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    micamera_embedded_pair micamera_pair{};
    int micamera_claim = 0;
    if (img_cont == LPB_IMAGE_CONTAINER_JPEG && xmp_parsed && !nodes.empty()) {
        micamera_claim = parse_micamera_xmpmeta_claim(nodes, primary_data, micamera_pair);
        if (micamera_claim < 0) {
            set_error(context, "MiCamera:XMPMeta is ambiguous, malformed, or does not prove a bounded JPEG subimage and PNG lenswatermark.");
            set_inspection_status(context, LPB_INSPECTION_FAILURE_AMBIGUOUS,
                LPB_INSPECTION_STAGE_METADATA);
            return LPB_RESULT_INVALID_ARGUMENT;
        }
    }

    if (xmp_parsed && !nodes.empty()) {
        const bool has_motion_item_claim = std::any_of(nodes.begin(), nodes.end(), [&](const xmp_node& node) {
            const bool is_motion_semantic =
                (node_is(node, google_item_namespace, "Semantic") && node.text_value == "MotionPhoto") ||
                std::any_of(node.attributes.begin(), node.attributes.end(), [](const xmp_attribute& attribute) {
                    return attribute.resolved_uri == google_item_namespace &&
                        local_name(attribute.name) == "Semantic" && attribute.value == "MotionPhoto";
                });
            if (!is_motion_semantic) return false;
            return std::any_of(nodes.begin(), nodes.end(), [&](const xmp_node& ancestor) {
                return node_is(ancestor, google_container_namespace, "Directory") &&
                    xmp_node_is_descendant_of(nodes, node.node_index, ancestor.node_index);
            });
        });
        const auto has_explicit_disabled_flag = [&](std::string_view uri, std::string_view local) {
            std::string_view val;
            return get_global_attribute_string(nodes, uri, local, val) > 0 && val == "0";
        };
        const bool is_vivo_candidate = has_attribute_name_in_nodes(nodes, vivo_camera_namespace, "VMotionPhotoVersion") ||
            has_attribute_name_in_nodes(nodes, vivo_camera_namespace, "VMotionPhotoFlags") ||
            has_attribute_name_in_nodes(nodes, vivo_camera_namespace, "VMotionPhotoSource") ||
            has_attribute_name_in_nodes(nodes, vivo_camera_namespace, "VMediaKitVersion");
        const bool has_oppo_video = has_attribute_name_in_nodes(nodes, oppo_camera_namespace, "VideoLength");
        const bool has_oppo_soft = has_attribute_name_in_nodes(nodes, oppo_camera_namespace, "MotionPhotoOwner") ||
            has_attribute_name_in_nodes(nodes, oppo_camera_namespace, "OLivePhotoVersion") ||
            has_attribute_name_in_nodes(nodes, oppo_camera_namespace, "MotionPhotoPrimaryPresentationTimestampUs") ||
            has_attribute_name_in_nodes(nodes, oppo_camera_namespace, "MotionPhotoEnable");
        const bool is_oppo_candidate = has_oppo_video ||
            (has_oppo_soft && !has_explicit_disabled_flag(oppo_camera_namespace, "MotionPhotoEnable"));
        const bool has_v2_strong = has_attribute_name_in_nodes(nodes, google_camera_namespace, "MotionPhotoVersion") ||
            has_attribute_name_in_nodes(nodes, google_camera_namespace, "MotionPhotoPresentationTimestampUs") || has_motion_item_claim;
        const bool is_google_v2_candidate = (has_v2_strong && !has_explicit_disabled_flag(google_camera_namespace, "MotionPhoto")) ||
            has_motion_item_claim ||
            (has_attribute_name_in_nodes(nodes, google_camera_namespace, "MotionPhoto") &&
             !has_explicit_disabled_flag(google_camera_namespace, "MotionPhoto"));
        const bool has_v1_strong = has_attribute_name_in_nodes(nodes, google_camera_namespace, "MicroVideoOffset") ||
            has_attribute_name_in_nodes(nodes, google_camera_namespace, "MicroVideoVersion") ||
            has_attribute_name_in_nodes(nodes, google_camera_namespace, "MicroVideoPresentationTimestampUs");
        const bool is_google_v1_candidate = has_attribute_name_in_nodes(nodes, google_camera_namespace, "MicroVideoOffset") ||
            (has_v1_strong && !has_explicit_disabled_flag(google_camera_namespace, "MicroVideo")) ||
            (has_attribute_name_in_nodes(nodes, google_camera_namespace, "MicroVideo") &&
             !has_explicit_disabled_flag(google_camera_namespace, "MicroVideo"));

        // Optional timing is still protocol-owned input. Reject malformed or
        // duplicate values rather than silently dropping them from confirmed facts.
        const uint64_t timing_capability = is_vivo_candidate ? LPB_CAPABILITY_VIVO_X300 :
            is_oppo_candidate ? LPB_CAPABILITY_OPPO : is_google_v2_candidate ? LPB_CAPABILITY_GOOGLE_V2 :
            is_google_v1_candidate ? LPB_CAPABILITY_GOOGLE_V1 : 0;
        const auto validate_timing = [&](std::string_view uri, std::string_view local) {
            size_t count = 0;
            for (const auto& node : nodes) {
                if (node_is(node, uri, local)) ++count;
                for (const auto& attribute : node.attributes)
                    if (attribute.resolved_uri == uri && local_name(attribute.name) == local) ++count;
            }
            if (count > 1) {
                set_error(context, "Duplicate protocol timing property in XMP.");
                set_inspection_status(context, LPB_INSPECTION_FAILURE_AMBIGUOUS,
                    LPB_INSPECTION_STAGE_METADATA, timing_capability);
                return false;
            }
            int64_t value{};
            if (get_global_attribute_i64(nodes, uri, local, value) < 0) {
                set_error(context, "Malformed protocol timing property in XMP.");
                set_inspection_status(context, LPB_INSPECTION_FAILURE_MALFORMED,
                    LPB_INSPECTION_STAGE_PROTOCOL, timing_capability);
                return false;
            }
            return true;
        };
        if (is_vivo_candidate || is_oppo_candidate || is_google_v2_candidate) {
            if (!validate_timing(google_camera_namespace, "MotionPhotoPresentationTimestampUs") ||
                (is_oppo_candidate && !validate_timing(oppo_camera_namespace, "MotionPhotoPrimaryPresentationTimestampUs")))
                return LPB_RESULT_INVALID_ARGUMENT;
        } else if (is_google_v1_candidate &&
            !validate_timing(google_camera_namespace, "MicroVideoPresentationTimestampUs")) {
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        // Valid V2 continues to ignore same-owner V1 compatibility values.
        // Vivo X300+
        // Vivo X300+
        if (is_vivo_candidate) {
            return inspect_vivo_x300(context, primary_data, primary_size,
                nodes, xmp_owner_description, out_facts, out_residues);
        }

        // OPPO / OnePlus Live Photo
        if (is_oppo_candidate) {
            return inspect_oppo_live_photo(context, primary_data, primary_size,
                img_cont, jpeg_end, has_jpeg_end, nodes, xmp_owner_description,
                out_facts, out_residues);
        }

        // Google Motion Photo V2 / Xiaomi
        // A surviving version/timestamp is incomplete protocol evidence, not
        // positive proof of NonLive. Validate the complete declaration below.
        if (is_google_v2_candidate) {
            return inspect_google_motion_photo_v2(context, primary_data, primary_size,
                img_cont, jpeg_end, has_jpeg_end, nodes, xmp_owner_description,
                micamera_claim, micamera_pair, out_facts, out_residues);
        }

        // Google MicroVideo V1
        if (is_google_v1_candidate) {
            return inspect_google_micro_video_v1(context, primary_data, primary_size,
                jpeg_end, has_jpeg_end, nodes, xmp_owner_description,
                micamera_claim, micamera_pair, out_facts, out_residues);
        }
    }

    // A complete non-live MPF image graph may retain opaque camera metadata.
    // This is an ordinary primary container inventory, not live-tail authority.
    bool retained_mpf_nonlive=false;
    if(img_cont==LPB_IMAGE_CONTAINER_JPEG&&nodes.empty()) {
        mpf_vendor_primary vendor;
        if(observe_mpf_vendor_primary(primary_data,vendor)) {
            const auto secondary_span = std::span<const uint8_t>(primary_data).subspan(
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
                set_error(context,"MPF ordinary primary auxiliary item could not be published.");
                set_inspection_status(context,LPB_INSPECTION_FAILURE_MALFORMED,LPB_INSPECTION_STAGE_CONTAINER);
                return LPB_RESULT_INVALID_ARGUMENT;
            }
            if(vendor.metadata_length&&!publish_preservation_carrier(out_facts,primary_data,LPB_PRESERVATION_CARRIER_CONTAINER_METADATA,
                {vendor.metadata_offset,vendor.metadata_length},"primary-metadata:VLDMAGIC","CameraMetadata","primary:0","opaque-camera-metadata")) {
                set_error(context,"MPF ordinary primary camera metadata carrier could not be published.");
                set_inspection_status(context,LPB_INSPECTION_FAILURE_MALFORMED,LPB_INSPECTION_STAGE_CONTAINER);
                return LPB_RESULT_INVALID_ARGUMENT;
            }
            retained_mpf_nonlive=true;
        }
    }

    // A cleaned neutral JPEG may intentionally retain an auxiliary GainMap
    // JPEG after the primary EOI.  This is not an unexplained protocol tail:
    // accept it only when the authoritative XMP Container Directory has
    // exactly Primary + GainMap, with an exact non-overlapping range.
    if (img_cont == LPB_IMAGE_CONTAINER_JPEG && xmp_parsed && !nodes.empty()) {
        container_directory_info neutral_dir;
        if (find_container_directory(nodes, neutral_dir, xmp_owner_description) && neutral_dir.items.size() == 2) {
            const container_item_info* primary_item = nullptr;
            const container_item_info* gainmap_item = nullptr;
            bool neutral_items_valid = true;
            for (const auto& item : neutral_dir.items) {
                if (item.semantic == "Primary" && primary_item == nullptr) primary_item = &item;
                else if (item.semantic == "GainMap" && gainmap_item == nullptr) gainmap_item = &item;
                else neutral_items_valid = false;
            }
            if (neutral_items_valid && primary_item != nullptr && gainmap_item != nullptr &&
                gainmap_item->mime == "image/jpeg" && gainmap_item->has_length &&
                !gainmap_item->malformed_length && gainmap_item->length > 0 &&
                gainmap_item->length < primary_size) {
                const uint64_t gainmap_offset = primary_size - gainmap_item->length;
                lpb::media::jpeg_gainmap_mpf::jpeg_info neutral_jpeg{};
                if (!lpb::media::jpeg_gainmap_mpf::parse_jpeg(
                        std::span<const uint8_t>(primary_data.data(), primary_data.size()), neutral_jpeg) ||
                    neutral_jpeg.eoi_end != jpeg_end) {
                    set_error(context, "Neutral GainMap JPEG marker or MPF structure is malformed.");
                    set_inspection_status(context, LPB_INSPECTION_FAILURE_MALFORMED,
                        LPB_INSPECTION_STAGE_CONTAINER);
                    return LPB_RESULT_INVALID_ARGUMENT;
                }
                const bool has_retained_sef = gainmap_offset >= jpeg_end &&
                    (gainmap_offset == jpeg_end || is_valid_non_motion_sef_range(
                        primary_data, jpeg_end, gainmap_offset - jpeg_end));
                const bool mpf_matches_gainmap = neutral_jpeg.mpf_status ==
                        lpb::media::jpeg_gainmap_mpf::status::absent ||
                    (neutral_jpeg.mpf_status == lpb::media::jpeg_gainmap_mpf::status::present &&
                        lpb::media::jpeg_gainmap_mpf::layout_matches(neutral_jpeg, primary_data.size(),
                            static_cast<size_t>(jpeg_end), static_cast<size_t>(gainmap_offset),
                            static_cast<size_t>(gainmap_item->length)));
                if (has_retained_sef &&
                    neutral_jpeg.mpf_status == lpb::media::jpeg_gainmap_mpf::status::present &&
                    !mpf_matches_gainmap) {
                    set_error(context, "Neutral GainMap MPF entries do not identify the exact bounded primary and GainMap ranges.");
                    set_inspection_status(context, LPB_INSPECTION_FAILURE_MALFORMED,
                        LPB_INSPECTION_STAGE_CONTAINER);
                    return LPB_RESULT_INVALID_ARGUMENT;
                }
                if (has_retained_sef && mpf_matches_gainmap &&
                    is_valid_jpeg_media_range(primary_data.data(), primary_data.size(),
                        gainmap_offset, gainmap_item->length)) {
                    const uint64_t primary_length = primary_item->has_length && primary_item->length > 0
                        ? primary_item->length : jpeg_end;
                    if (primary_length <= gainmap_offset &&
                        is_valid_jpeg_media_range(primary_data.data(), primary_data.size(), 0, primary_length)) {
                        out_facts->protocol = LPB_SOURCE_PROTOCOL_NON_LIVE;
                        out_facts->primary_image.is_present = 1;
                        out_facts->primary_image.file_range.offset = 0;
                        out_facts->primary_image.file_range.length = primary_length;
                        out_facts->gain_map.is_present = 1;
                        out_facts->gain_map.container = LPB_IMAGE_CONTAINER_JPEG;
                        out_facts->gain_map.file_range.offset = gainmap_offset;
                        out_facts->gain_map.file_range.length = gainmap_item->length;
                        // A bounded non-motion SEF carrier between the primary
                        // JPEG and the GainMap is preservation metadata, not a
                        // live-photo protocol tail.  The range was validated
                        // above by is_valid_non_motion_sef_range; publishing
                        // it as protocol_tail_range would make a neutral
                        // Samsung image fail the post-clean live binding gate.
                        out_facts->protocol_tail_range.offset = 0;
                        out_facts->protocol_tail_range.length = 0;
                        if(gainmap_offset>jpeg_end) {
                            const std::vector<uint8_t> owner(primary_data.begin(),primary_data.begin()+static_cast<ptrdiff_t>(gainmap_offset));
                            if(!publish_samsung_sef_preservation_carriers(out_facts,owner,jpeg_end,true)) {
                                set_error(context, "Neutral GainMap retained SEF preservation carriers could not be published.");
                                set_inspection_status(context, LPB_INSPECTION_FAILURE_MALFORMED, LPB_INSPECTION_STAGE_CONTAINER);
                                return LPB_RESULT_INVALID_ARGUMENT;
                            }
                        }
                        if (!publish_gainmap_auxiliary(out_facts, primary_data, LPB_IMAGE_CONTAINER_JPEG,
                                out_facts->gain_map.file_range)) {
                            set_error(context, "Neutral GainMap could not be bound to an auxiliary identity.");
                            set_inspection_status(context, LPB_INSPECTION_FAILURE_AMBIGUOUS,
                                LPB_INSPECTION_STAGE_CONTAINER);
                            return LPB_RESULT_INVALID_ARGUMENT;
                        }
                        std::string gainmap_apple_cid;
                        bool gainmap_mn_conflict = false;
                        if (extract_apple_cid_from_image(context, primary_data, img_cont, gainmap_apple_cid, gainmap_mn_conflict)) {
                            strncpy_s(out_facts->pairing_identifier, gainmap_apple_cid.c_str(), _TRUNCATE);
                        } else if (gainmap_mn_conflict) {
                            set_error(context, "Apple image contains conflicting ContentIdentifiers in MakerNote.");
                            set_inspection_status(context, LPB_INSPECTION_FAILURE_AMBIGUOUS,
                                LPB_INSPECTION_STAGE_PAIRING, LPB_CAPABILITY_APPLE);
                            return LPB_RESULT_INVALID_ARGUMENT;
                        }
                        set_inspection_status(context, LPB_INSPECTION_FAILURE_NONE, LPB_INSPECTION_STAGE_NONE);
                        return LPB_RESULT_OK;
                    }
                }
            }
        }
    }

    // 5. Single-member Apple CID or Vivo ID check
    std::string single_vivo_id;
    if (img_cont != LPB_IMAGE_CONTAINER_UNKNOWN) {
        std::string apple_cid;
        bool has_mn_conflict = false;
        if (extract_apple_cid_from_image(context, primary_data, img_cont, apple_cid, has_mn_conflict)) {
            strncpy_s(out_facts->pairing_identifier, apple_cid.c_str(), _TRUNCATE);
        } else if (has_mn_conflict) {
            set_error(context, "Apple image contains conflicting ContentIdentifiers in MakerNote.");
            set_inspection_status(context, LPB_INSPECTION_FAILURE_AMBIGUOUS,
                LPB_INSPECTION_STAGE_PAIRING, LPB_CAPABILITY_APPLE);
            return LPB_RESULT_INVALID_ARGUMENT;
        }

        if (has_jpeg_end && extract_vivo_id_from_image(primary_data, jpeg_end, single_vivo_id)) {
            strncpy_s(out_facts->pairing_identifier, single_vivo_id.c_str(), _TRUNCATE);
        }
    } else if (vid_cont != LPB_VIDEO_CONTAINER_UNKNOWN) {
        std::string apple_cid;
        if (extract_apple_cid_from_video(context, primary_data, apple_cid)) {
            strncpy_s(out_facts->pairing_identifier, apple_cid.c_str(), _TRUNCATE);
            bool cover_present = false;
            int64_t cover_us = -1;
            if (!inspect_isobmff_still_image_time(primary_data, cover_present, cover_us)) {
                set_error(context, "Apple still-image-time is malformed or ambiguous.");
                set_inspection_status(context, LPB_INSPECTION_FAILURE_MALFORMED,
                    LPB_INSPECTION_STAGE_PROTOCOL, LPB_CAPABILITY_APPLE);
                return LPB_RESULT_INVALID_ARGUMENT;
            }
            out_facts->timing.cover_timestamp_us = cover_present ? cover_us : -1;
        }
        std::string vivo_id;
        if (extract_vivo_id_from_video(primary_data, vivo_id)) {
            strncpy_s(out_facts->pairing_identifier, vivo_id.c_str(), _TRUNCATE);
        }
    }

    // 6. Non-Live validation
    if (img_cont == LPB_IMAGE_CONTAINER_JPEG) {
        if (!has_jpeg_end) {
            set_error(context, "Primary file is a malformed or truncated JPEG.");
            set_inspection_status(context, LPB_INSPECTION_FAILURE_MALFORMED, LPB_INSPECTION_STAGE_CONTAINER);
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        if (micamera_claim > 0) {
            if ((xmp_owner_description != k_no_parent &&
                    xmp_owner_description != micamera_pair.owner_description) ||
                micamera_pair.range_start() != jpeg_end || micamera_pair.range_end() != primary_size) {
                set_error(context, "Non-Live MiCamera:XMPMeta does not exactly own the complete ordered JPEG-tail auxiliary range.");
                set_inspection_status(context, LPB_INSPECTION_FAILURE_AMBIGUOUS,
                    LPB_INSPECTION_STAGE_PROTOCOL);
                return LPB_RESULT_INVALID_ARGUMENT;
            }
            if (!publish_micamera_items(out_facts, primary_data, micamera_pair)) {
                set_error(context, "Non-Live MiCamera elements could not be rebound to unique primary-owned auxiliary identities.");
                set_inspection_status(context, LPB_INSPECTION_FAILURE_AMBIGUOUS,
                    LPB_INSPECTION_STAGE_CONTAINER);
                return LPB_RESULT_INVALID_ARGUMENT;
            }
            out_facts->protocol = LPB_SOURCE_PROTOCOL_NON_LIVE;
            out_facts->primary_image.is_present = 1;
            out_facts->primary_image.file_range.offset = 0;
            out_facts->primary_image.file_range.length = primary_size;
            out_facts->protocol_tail_range.offset = 0;
            out_facts->protocol_tail_range.length = 0;
            return LPB_RESULT_OK;
        }
        // A JPEG followed by unexplained bytes is not an ordinary image. Do
        // not silently absorb an unrecognised payload into the primary range:
        // protocol-specific branches above must prove and claim every tail.
        if(retained_mpf_nonlive&&out_facts->pairing_identifier[0]) {
            set_error(context,"MPF ordinary primary retains a source pairing binding.");
            set_inspection_status(context,LPB_INSPECTION_FAILURE_AMBIGUOUS,LPB_INSPECTION_STAGE_PAIRING);
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        if (jpeg_end != primary_size && !retained_mpf_nonlive) {
            if (!single_vivo_id.empty()) {
                // 确实携带了旧版 vivo 配对标记但缺失配对视频，保留原有的配对缺失提示以供扫描/修复识别。
                set_error(context, "vivo legacy image marker has no matching video identifier; pairing is ambiguous.");
                set_inspection_status(context, LPB_INSPECTION_FAILURE_AMBIGUOUS,
                    LPB_INSPECTION_STAGE_PAIRING, LPB_CAPABILITY_VIVO_LEGACY);
                return LPB_RESULT_INVALID_ARGUMENT;
            }
            // 区分普通 JPEG 的无害填充/软件尾字节 与 疑似损坏/未认领的实况协议尾块（MP4/SEF/Huawei/XMP）。
            const std::span<const uint8_t> tail(
                primary_data.data() + static_cast<size_t>(jpeg_end),
                static_cast<size_t>(primary_size - jpeg_end));
            const auto tail_contains = [&](std::string_view needle) {
                if (tail.size() < needle.size()) return false;
                const auto* p = reinterpret_cast<const char*>(tail.data());
                return std::string_view(p, tail.size()).find(needle) != std::string_view::npos;
            };
            const bool tail_is_pure_padding = std::all_of(tail.begin(), tail.end(), [](uint8_t b) {
                return b == 0x00 || b == 0xFF || b == ' ' || b == '\t' || b == '\r' || b == '\n';
            });
            const std::span<const uint8_t> head(primary_data.data(), static_cast<size_t>(jpeg_end));
            const auto head_contains = [&](std::string_view needle) {
                if (head.size() < needle.size()) return false;
                const auto* p = reinterpret_cast<const char*>(head.data());
                return std::string_view(p, head.size()).find(needle) != std::string_view::npos;
            };
            const bool header_claims_unrecognized_motion_photo =
                !tail_is_pure_padding &&
                head_contains("<x:xmpmeta") &&
                (head_contains("MotionPhoto") || head_contains("MicroVideo"));
            const bool looks_like_unclaimed_protocol_tail =
                header_claims_unrecognized_motion_photo ||
                tail_contains("ftyp") || tail_contains("SEFH") || tail_contains("SEFT") ||
                tail_contains("MotionPhoto_Data") || tail_contains("LIVE_") ||
                tail_contains("<x:xmpmeta") || tail_contains("GCamera:") ||
                tail_contains("MicroVideo") || tail_contains("MotionPhoto");
            if (looks_like_unclaimed_protocol_tail) {
                set_error(context, "JPEG contains unexplained protocol-like trailing bytes; source protocol is ambiguous.");
                set_inspection_status(context, LPB_INSPECTION_FAILURE_AMBIGUOUS,
                    LPB_INSPECTION_STAGE_PAIRING, 0);
                return LPB_RESULT_INVALID_ARGUMENT;
            }
            // 宽进严出：微信/QQ/相机/修图软件保存的普通 JPEG 常在 EOI (FF D9) 后附带少量无害填充或非协议尾字节，
            // 直接安全截断到 jpeg_end 按普通静态照片接纳，绝不拒收用户照片。
            out_facts->protocol = LPB_SOURCE_PROTOCOL_NON_LIVE;
            out_facts->primary_image.is_present = 1;
            out_facts->primary_image.file_range.offset = 0;
            out_facts->primary_image.file_range.length = jpeg_end;
            out_facts->protocol_tail_range.offset = 0;
            out_facts->protocol_tail_range.length = 0;
            return LPB_RESULT_OK;
        }
        out_facts->protocol = LPB_SOURCE_PROTOCOL_NON_LIVE;
        out_facts->primary_image.is_present = 1;
        out_facts->primary_image.file_range.offset = 0;
        out_facts->primary_image.file_range.length = primary_size;
        out_facts->protocol_tail_range.offset = 0;
        out_facts->protocol_tail_range.length = 0;
        return LPB_RESULT_OK;
    }

    if (img_cont == LPB_IMAGE_CONTAINER_HEIC) {
        if (!is_valid_heic_container(context, primary_data.data(), primary_data.size())) {
            set_error(context, "Primary file is a malformed HEIC container.");
            set_inspection_status(context, LPB_INSPECTION_FAILURE_MALFORMED, LPB_INSPECTION_STAGE_CONTAINER);
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        if (!populate_heif_auxiliary(context, primary_data, out_facts, 0)) {
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        if (!bind_gainmap_from_heif_auxiliary(context, out_facts)) {
            set_inspection_status(context, LPB_INSPECTION_FAILURE_AMBIGUOUS,
                LPB_INSPECTION_STAGE_CONTAINER);
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        out_facts->protocol = LPB_SOURCE_PROTOCOL_NON_LIVE;
        out_facts->primary_image.is_present = 1;
        out_facts->primary_image.file_range.offset = 0;
        out_facts->primary_image.file_range.length = primary_size;
        return LPB_RESULT_OK;
    }

    if (vid_cont != LPB_VIDEO_CONTAINER_UNKNOWN) {
        if (vid_cont == LPB_VIDEO_CONTAINER_MP4) {
            if (!is_valid_isobmff_media_range(primary_data.data(), primary_data.size(), 0, primary_size)) {
                set_error(context, "Primary file is a malformed MP4 video.");
                set_inspection_status(context, LPB_INSPECTION_FAILURE_MALFORMED, LPB_INSPECTION_STAGE_CONTAINER);
                return LPB_RESULT_INVALID_ARGUMENT;
            }
        } else if (vid_cont == LPB_VIDEO_CONTAINER_MOV) {
            if (!is_valid_mov_container(primary_data.data(), primary_data.size())) {
                set_error(context, "Primary file is a malformed MOV video.");
                set_inspection_status(context, LPB_INSPECTION_FAILURE_MALFORMED, LPB_INSPECTION_STAGE_CONTAINER);
                return LPB_RESULT_INVALID_ARGUMENT;
            }
        }
        out_facts->protocol = LPB_SOURCE_PROTOCOL_NON_LIVE;
        out_facts->motion_video.is_present = 1;
        out_facts->motion_video.container = vid_cont;
        out_facts->motion_video.file_range.offset = 0;
        out_facts->motion_video.file_range.length = primary_size;
        return LPB_RESULT_OK;
    }

    set_error(context, "Primary file format is unrecognized or unsupported.");
    set_inspection_status(context, LPB_INSPECTION_FAILURE_UNSUPPORTED, LPB_INSPECTION_STAGE_CONTAINER);
    out_facts->protocol = LPB_SOURCE_PROTOCOL_UNKNOWN;
    return LPB_RESULT_INVALID_ARGUMENT;
}

#include "media/discovery_reader.h"

} // namespace lpb::media

extern "C" LPB_API lpb_result LPB_CALL lpb_get_last_inspection_subcode_v1(
    lpb_context* context,
    uint32_t* out_subcode)
{
    if (context == nullptr || out_subcode == nullptr) return LPB_RESULT_INVALID_ARGUMENT;
    try {
        std::scoped_lock lock(context->error_mutex);
        *out_subcode = context->last_inspection_subcode;
        return LPB_RESULT_OK;
    } catch (...) {
        return LPB_RESULT_INTERNAL_ERROR;
    }
}
