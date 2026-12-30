#include "media/inspector/inspector_internal.h"
#include "media/iso21496_gainmap.h"

namespace lpb::containers {
uint32_t last_heif_graph_subcode() noexcept;
} // namespace lpb::containers

namespace lpb::media {

using namespace inspector_detail;

namespace inspector_detail {

bool bind_gainmap_from_heif_auxiliary(lpb_context* context,
    lpb_source_media_facts* facts) noexcept {
    if (!context || !facts) return false;
    constexpr std::string_view apple_gainmap_relationship =
        "urn:com:apple:photo:2020:aux:hdrgainmap";
    constexpr std::string_view samsung_gainmap_relationship =
        "urn:com:samsung:photo:2024:aux:hdrgainmap";
    constexpr std::string_view iso_gainmap_relationship =
        "urn:com:photo:aux:hdrgainmap";
    size_t gainmap_index = std::numeric_limits<size_t>::max();
    for (size_t i = 0; i < facts->auxiliary_count; ++i) {
        const std::string_view relationship(facts->auxiliary_items[i].relationship);
        if (relationship != apple_gainmap_relationship && relationship != samsung_gainmap_relationship &&
            relationship != iso_gainmap_relationship) continue;
        if (gainmap_index != std::numeric_limits<size_t>::max()) {
            set_error(context, "HEIF contains duplicate GainMap auxiliary relationships.");
            set_inspection_subcode(context, LPB_INSPECTION_SUBCODE_HEIF_DUP_GAINMAP_BIND);
            return false;
        }
        gainmap_index = i;
    }
    if (gainmap_index == std::numeric_limits<size_t>::max()) return true;

    const auto& auxiliary = facts->auxiliary_items[gainmap_index];
    if (!auxiliary.is_present || auxiliary.struct_size < sizeof(lpb_auxiliary_item_facts) ||
        auxiliary.file_range.length == 0 || auxiliary.item_id == 0) {
        set_error(context, "HEIF GainMap auxiliary relationship is not bound to a valid item.");
        return false;
    }
    auto& gain_map = facts->gain_map;
    gain_map.struct_size = sizeof(lpb_gainmap_item_facts);
    gain_map.is_present = 1;
    gain_map.container = auxiliary.container;
    gain_map.representation = static_cast<int32_t>(auxiliary.representation);
    gain_map.ownership = static_cast<int32_t>(auxiliary.ownership);
    gain_map.owner_artifact_role = auxiliary.ownership == LPB_AUX_OWNER_PRIMARY
        ? LPB_ARTIFACT_PRIMARY_IMAGE
        : LPB_ARTIFACT_AUXILIARY_ITEM;
    gain_map.auxiliary_index = static_cast<uint32_t>(gainmap_index);
    gain_map.item_id = auxiliary.item_id;
    gain_map.file_range = auxiliary.file_range;
    strncpy_s(gain_map.relationship, auxiliary.relationship, _TRUNCATE);
    return true;
}

bool populate_heif_auxiliary(lpb_context* context, std::span<const uint8_t> data,
    lpb_source_media_facts* facts, uint64_t capability) noexcept {
    if (!context || !facts) return false;
    std::vector<lpb_auxiliary_item_facts> items;
    lpb::containers::heif_graph_diagnostic diagnostic;
    facts->auxiliary_count = 0;
    if (!lpb::containers::enumerate_auxiliary_items(data, items, diagnostic)) {
        set_error(context, diagnostic.message.c_str());
        set_inspection_status(context, lpb::containers::inspection_category(diagnostic.code),
            LPB_INSPECTION_STAGE_CONTAINER, capability);
        set_inspection_subcode(context, lpb::containers::last_heif_graph_subcode());
        return false;
    }
    if (items.size() > std::size(facts->auxiliary_items)) {
        set_error(context, "HEIF auxiliary item count exceeds the source-facts ABI capacity.");
        set_inspection_status(context, LPB_INSPECTION_FAILURE_UNSUPPORTED,
            LPB_INSPECTION_STAGE_CONTAINER, capability);
        return false;
    }
    std::copy(items.begin(), items.end(), facts->auxiliary_items);
    facts->auxiliary_count = static_cast<uint32_t>(items.size());
    // Live SEF/MPVD framing is validated by the source protocol parser. It is
    // not part of the image-item storage graph and cannot own this resource.
    size_t resource_graph_end=data.size();memory_random_access memory{data};
    for(const auto& box:scan_top_level_boxes(memory.view()))
        if(!std::memcmp(box.type,"sefd",4)||!std::memcmp(box.type,"mpvd",4))resource_graph_end=std::min(resource_graph_end,static_cast<size_t>(box.offset));
    lpb::containers::heif_original_file_resource original;std::string error;
    if(!lpb::containers::observe_original_file_resource(std::span<const uint8_t>(data).first(resource_graph_end),original,error)) {
        set_error(context,error.c_str());set_inspection_status(context,LPB_INSPECTION_FAILURE_MALFORMED,LPB_INSPECTION_STAGE_CONTAINER,capability);return false;
    }
    if(original.present) {
        if(!lpb::media::observe_original_jpeg_asset(std::span<const uint8_t>(data).subspan(
            static_cast<size_t>(original.range.offset),static_cast<size_t>(original.range.length)),error)) {
            set_error(context,error.c_str());set_inspection_status(context,LPB_INSPECTION_FAILURE_MALFORMED,LPB_INSPECTION_STAGE_CONTAINER,capability);return false;
        }
        const std::string identity="heif:original-file:"+std::to_string(original.item_id);
        if(!publish_auxiliary_item(facts,data,LPB_IMAGE_CONTAINER_JPEG,original.range,LPB_AUX_REPRESENTATION_EMBEDDED,
            LPB_AUX_OWNER_PRIMARY,original.item_id,"Original","Original",identity.c_str(),"primary:0",LPB_AUX_CODEC_JPEG)) {
            set_error(context,"HEIF Original file resource exceeds complete auxiliary inventory capacity.");
            set_inspection_status(context,LPB_INSPECTION_FAILURE_UNSUPPORTED,LPB_INSPECTION_STAGE_CONTAINER,capability);return false;
        }
        auto& file=facts->auxiliary_items[facts->auxiliary_count-1];strncpy_s(file.item_type,"uri ",_TRUNCATE);
        file.graph_flags=LPB_HEIF_GRAPH_COMPLETE;
    }
    return true;
}

} // namespace inspector_detail

lpb_result inspect_gainmap_metadata(lpb_context* context, const char* primary_path,
    const char* materialized_gainmap_path, gainmap_metadata_facts& out_metadata,
    bool share_existing_writer, uint64_t compound_token) noexcept {
    out_metadata = {};
    if (!context || !primary_path || primary_path[0] == '\0') return LPB_RESULT_INVALID_ARGUMENT;
    try {
        const auto load_bounded = [share_existing_writer](const char* path,
            std::vector<uint8_t>& bytes) {
            if (!path || path[0] == '\0') return false;
            std::error_code ec;
            const uintmax_t size = fs::file_size(utf8_to_path(path), ec);
            if (ec || size == 0 || size > 512ull * 1024ull * 1024ull ||
                size > std::numeric_limits<size_t>::max()) return false;
            bytes = read_file_bytes(path, static_cast<size_t>(size), share_existing_writer);
            return bytes.size() == static_cast<size_t>(size);
        };

        lpb_source_media_facts source_facts{};
        source_facts.struct_size = sizeof(source_facts);
        lpb_compound_primary_observation_v1 compound{sizeof(compound),1};
        const lpb_result inspection = compound_token
            ? lpb_compound_primary_inspect_v1(context,compound_token,primary_path,&source_facts,&compound)
            : inspect_source(context, primary_path, nullptr, &source_facts, nullptr, share_existing_writer);
        if (inspection != LPB_RESULT_OK || !source_facts.gain_map.is_present ||
            source_facts.gain_map.auxiliary_index >= source_facts.auxiliary_count) {
            set_error(context, "GainMap metadata inspection requires one freshly inspected auxiliary binding.");
            return inspection == LPB_RESULT_OK ? LPB_RESULT_INVALID_ARGUMENT : inspection;
        }
        size_t semantic_gainmap_count = 0;
        const lpb_auxiliary_item_facts* bound_auxiliary = nullptr;
        for (uint32_t index = 0; index < source_facts.auxiliary_count; ++index) {
            const auto& auxiliary = source_facts.auxiliary_items[index];
            if (std::string_view(auxiliary.semantic) == "GainMap") {
                ++semantic_gainmap_count;
                if (index == source_facts.gain_map.auxiliary_index) bound_auxiliary = &auxiliary;
            }
        }
        if (semantic_gainmap_count != 1 || !bound_auxiliary ||
            !bound_auxiliary->is_present || bound_auxiliary->item_id != source_facts.gain_map.item_id ||
            bound_auxiliary->file_range.offset != source_facts.gain_map.file_range.offset ||
            bound_auxiliary->file_range.length != source_facts.gain_map.file_range.length ||
            std::string_view(bound_auxiliary->relationship) != std::string_view(source_facts.gain_map.relationship)) {
            set_error(context, "GainMap metadata identity is duplicate, stale, or inconsistent with the inspected auxiliary graph.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }

        std::vector<uint8_t> primary_bytes;
        if (!load_bounded(primary_path, primary_bytes)) {
            set_error(context, "GainMap metadata inspection could not read a bounded primary image.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        const lpb_image_container container = detect_image_container(primary_bytes);
        if(compound_token) {
            uint8_t digest[32]{};lpb::crypto::sha256_buffer(primary_bytes.data(),primary_bytes.size(),digest);
            if(std::memcmp(digest,source_facts.primary_sha256,32))return LPB_RESULT_SOURCE_CHANGED;
        }
        if ((container != LPB_IMAGE_CONTAINER_JPEG && container != LPB_IMAGE_CONTAINER_HEIC) ||
            source_facts.gain_map.container != container) {
            set_error(context, "GainMap metadata container disagrees with the freshly inspected source identity.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }

        std::vector<iso_gainmap_metadata> iso_candidates;
        bool saw_malformed_iso = false;
        bool saw_apple_version = false;
        const auto inspect_packet = [&](std::string_view packet) {
            std::vector<xmp_node> nodes;
            if (packet.empty() || !scan_xmp_tree(packet, nodes)) {
                saw_malformed_iso = true;
                return;
            }
            iso_gainmap_metadata metadata{};
            switch (get_iso_gainmap_metadata(nodes, metadata)) {
            case iso_metadata_parse_result::absent:
            case iso_metadata_parse_result::marker_only:
                break;
            case iso_metadata_parse_result::complete:
                iso_candidates.push_back(metadata);
                break;
            case iso_metadata_parse_result::malformed:
                saw_malformed_iso = true;
                break;
            }
            constexpr std::string_view apple_uri = "http://ns.apple.com/HDRGainMap/1.0/";
            std::string_view version;
            const int apple_version = get_global_attribute_string(nodes, apple_uri, "HDRGainMapVersion", version);
            if (apple_version < 0) saw_malformed_iso = true;
            else if (apple_version == 1 && !version.empty()) saw_apple_version = true;
        };

        if (container == LPB_IMAGE_CONTAINER_JPEG) {
            bool invalid_xmp = false;
            std::string packet = extract_xmp_string(context, primary_bytes, container, &invalid_xmp);
            if (invalid_xmp) {
                set_error(context, "JPEG GainMap XMP is malformed or ambiguous.");
                return LPB_RESULT_INVALID_ARGUMENT;
            }
            if (!packet.empty()) inspect_packet(packet);
            bool inspected_embedded_gainmap = false;
            std::vector<uint8_t> gainmap_jpeg_bytes;
            if (source_facts.gain_map.representation == LPB_AUX_REPRESENTATION_EMBEDDED &&
                source_facts.gain_map.file_range.length > 0 &&
                source_facts.gain_map.file_range.offset <= primary_bytes.size() &&
                source_facts.gain_map.file_range.length <= primary_bytes.size() -
                    static_cast<size_t>(source_facts.gain_map.file_range.offset)) {
                const size_t offset = static_cast<size_t>(source_facts.gain_map.file_range.offset);
                const size_t length = static_cast<size_t>(source_facts.gain_map.file_range.length);
                if (!is_valid_jpeg_media_range(primary_bytes.data(), primary_bytes.size(), offset, length)) {
                    set_error(context, "Embedded GainMap range is not one complete JPEG codestream.");
                    return LPB_RESULT_INVALID_ARGUMENT;
                }
                gainmap_jpeg_bytes.assign(primary_bytes.begin() + static_cast<std::ptrdiff_t>(offset),
                    primary_bytes.begin() + static_cast<std::ptrdiff_t>(offset + length));
                std::string map_packet = extract_xmp_string(context, gainmap_jpeg_bytes,
                    LPB_IMAGE_CONTAINER_JPEG, &invalid_xmp);
                if (invalid_xmp) {
                    set_error(context, "Embedded GainMap XMP is malformed or ambiguous.");
                    return LPB_RESULT_INVALID_ARGUMENT;
                }
                if (!map_packet.empty()) inspect_packet(map_packet);
                inspected_embedded_gainmap = true;
            }
            if (!inspected_embedded_gainmap && materialized_gainmap_path && materialized_gainmap_path[0] != '\0') {
                if (!load_bounded(materialized_gainmap_path, gainmap_jpeg_bytes) ||
                    detect_image_container(gainmap_jpeg_bytes) != LPB_IMAGE_CONTAINER_JPEG) {
                    set_error(context, "Materialized GainMap metadata source is not a bounded JPEG artifact.");
                    return LPB_RESULT_INVALID_ARGUMENT;
                }
                std::string map_packet = extract_xmp_string(context, gainmap_jpeg_bytes, LPB_IMAGE_CONTAINER_JPEG, &invalid_xmp);
                if (invalid_xmp) {
                    set_error(context, "Materialized GainMap XMP is malformed or ambiguous.");
                    return LPB_RESULT_INVALID_ARGUMENT;
                }
                if (!map_packet.empty()) inspect_packet(map_packet);
            }
            if (iso_candidates.empty() && !saw_malformed_iso && !gainmap_jpeg_bytes.empty()) {
                std::vector<uint8_t> iso_payload;
                const auto iso_extract = extract_jpeg_iso21496_payload(gainmap_jpeg_bytes, iso_payload);
                if (iso_extract == jpeg_iso21496_extract_result::malformed) {
                    saw_malformed_iso = true;
                } else if (iso_extract == jpeg_iso21496_extract_result::payload_present) {
                    iso_gainmap_metadata parsed{};
                    if (parse_iso21496_payload(iso_payload, false, parsed)) {
                        iso_candidates.push_back(parsed);
                    } else {
                        saw_malformed_iso = true;
                    }
                }
            }
        } else {
            std::vector<lpb_media_range> ranges;
            constexpr std::string_view iso_relationship = "urn:com:photo:aux:hdrgainmap";
            if (std::string_view(source_facts.gain_map.relationship) == iso_relationship) {
                std::string relationship_error;
                if (!containers::enumerate_xmp_ranges_describing_item(primary_bytes,
                        source_facts.gain_map.item_id, ranges, relationship_error) || ranges.size() > 1) {
                    set_error(context, relationship_error.empty()
                        ? "ISO HEIF GainMap XMP item relationship is malformed or duplicated."
                        : relationship_error.c_str());
                    return LPB_RESULT_INVALID_ARGUMENT;
                }
            } else {
                size_t count = 0;
                const lpb_result count_result = lpb::containers::enumerate_xmp_items(context,
                    primary_bytes.data(), primary_bytes.size(), nullptr, 0, &count);
                if (count_result == LPB_RESULT_BUFFER_TOO_SMALL) {
                    if (count == 0 || count > 64) {
                        set_error(context, "HEIF GainMap XMP item count is outside the supported bound.");
                        return LPB_RESULT_INVALID_ARGUMENT;
                    }
                    ranges.resize(count);
                    size_t actual_count = count;
                    if (lpb::containers::enumerate_xmp_items(context, primary_bytes.data(), primary_bytes.size(),
                            ranges.data(), ranges.size(), &actual_count) != LPB_RESULT_OK || actual_count != count) {
                        set_error(context, "HEIF GainMap XMP item graph is malformed or changed during inspection.");
                        return LPB_RESULT_INVALID_ARGUMENT;
                    }
                } else if (count_result != LPB_RESULT_OK) {
                    set_error(context, "HEIF GainMap XMP item enumeration failed.");
                    return LPB_RESULT_INVALID_ARGUMENT;
                }
            }
            for (const auto& range : ranges) {
                if (range.length == 0 || range.offset > primary_bytes.size() ||
                    range.length > primary_bytes.size() - static_cast<size_t>(range.offset)) {
                    set_error(context, "HEIF GainMap XMP extent is outside the source file.");
                    return LPB_RESULT_INVALID_ARGUMENT;
                }
                const std::string packet = extract_xml_fragment(std::string_view(
                    reinterpret_cast<const char*>(primary_bytes.data() + static_cast<size_t>(range.offset)),
                    static_cast<size_t>(range.length)));
                inspect_packet(packet);
            }
            if (iso_candidates.empty() && !saw_malformed_iso && !saw_apple_version) {
                containers::heif_tmap_gainmap_info tmap_info{};
                std::string tmap_error;
                if (!containers::observe_heif_tmap_gainmap(primary_bytes, tmap_info, tmap_error)) {
                    set_error(context, tmap_error.empty() ? "HEIF tmap GainMap graph is malformed." : tmap_error.c_str());
                    return LPB_RESULT_INVALID_ARGUMENT;
                }
                if (tmap_info.present && tmap_info.gainmap_item_id == source_facts.gain_map.item_id) {
                    if (tmap_info.payload_range.offset > primary_bytes.size() ||
                        tmap_info.payload_range.length > primary_bytes.size() - static_cast<size_t>(tmap_info.payload_range.offset)) {
                        saw_malformed_iso = true;
                    } else {
                        const auto tmap_span = std::span<const uint8_t>(primary_bytes).subspan(
                            static_cast<size_t>(tmap_info.payload_range.offset),
                            static_cast<size_t>(tmap_info.payload_range.length));
                        iso_gainmap_metadata parsed{};
                        if (parse_iso21496_payload(tmap_span, true, parsed)) {
                            iso_candidates.push_back(parsed);
                        } else {
                            saw_malformed_iso = true;
                        }
                    }
                } else if (std::string_view(source_facts.gain_map.relationship) == iso_relationship && ranges.empty()) {
                    set_error(context, "ISO HEIF GainMap requires either an XMP packet or a valid ISO/IEC 21496-1 tmap payload.");
                    return LPB_RESULT_INVALID_ARGUMENT;
                }
            }
        }

        if (saw_malformed_iso || iso_candidates.size() > 1) {
            set_inspection_status(context,
                saw_malformed_iso ? LPB_INSPECTION_FAILURE_MALFORMED : LPB_INSPECTION_FAILURE_AMBIGUOUS,
                LPB_INSPECTION_STAGE_METADATA);
            set_error(context, "GainMap metadata is malformed, duplicated, shadowed, or ambiguous.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        if (iso_candidates.size() == 1) {
            out_metadata.kind = gainmap_metadata_kind::iso;
            out_metadata.iso = iso_candidates.front();
            return LPB_RESULT_OK;
        }

        if (container == LPB_IMAGE_CONTAINER_HEIC && saw_apple_version &&
            std::string_view(source_facts.gain_map.relationship) == "urn:com:apple:photo:2020:aux:hdrgainmap" &&
            protocols::apple::apple_image_get_float_tag(context, primary_bytes, container, 33,
                out_metadata.apple_maker_note_33) &&
            protocols::apple::apple_image_get_float_tag(context, primary_bytes, container, 48,
                out_metadata.apple_maker_note_48)) {
            double headroom{};
            if (apple_gainmap_headroom(out_metadata.apple_maker_note_33,
                    out_metadata.apple_maker_note_48, headroom) && headroom > 1.0) {
                out_metadata.kind = gainmap_metadata_kind::apple;
                return LPB_RESULT_OK;
            }
        }
        set_error(context, "GainMap metadata lacks a complete supported ISO or Apple mapping.");
        out_metadata = {};
        return LPB_RESULT_INVALID_ARGUMENT;
    } catch (const std::bad_alloc&) {
        set_error(context, "GainMap inspection snapshot allocation is unavailable.");
        set_inspection_status(context, LPB_INSPECTION_FAILURE_UNSUPPORTED, LPB_INSPECTION_STAGE_METADATA);
        out_metadata = {};
        return LPB_RESULT_INVALID_ARGUMENT;
    } catch (const std::length_error&) {
        set_error(context, "GainMap inspection snapshot exceeds the allocator's supported length.");
        set_inspection_status(context, LPB_INSPECTION_FAILURE_UNSUPPORTED, LPB_INSPECTION_STAGE_METADATA);
        out_metadata = {};
        return LPB_RESULT_INVALID_ARGUMENT;
    } catch (const std::exception& ex) {
        set_error(context, ex.what());
        out_metadata = {};
        return LPB_RESULT_INTERNAL_ERROR;
    } catch (...) {
        set_error(context, "GainMap metadata inspection failed without a typed diagnostic.");
        out_metadata = {};
        return LPB_RESULT_INTERNAL_ERROR;
    }
}

} // namespace lpb::media
