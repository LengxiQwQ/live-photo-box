#pragma once

#include "media/jpeg_observation.h"
#include "platform/windows_filesystem.h"
#include "media/xmp_observation.h"
#include "media/media_inspector.h"
#include "media/target_writer.h"
#include "media/target_primary_observation.h"
#include "media/huawei_conformance.h"
#include "media/neutral_timing.h"
#include "metadata/exif.h"
#include "media/jpeg_gainmap_mpf.h"
#include "media/jpeg_mpf_vendor.h"
#include "media/video_converter.h"
#include "foundation/internal.h"
#include "foundation/sha256.h"
#include "foundation/residue_fingerprint.h"
#include "media/vivo_modern_inventory.h"
#include "media/empty_audio_placeholder.h"
#include "media/opaque_camera_records.h"
#include "protocols/apple.h"
#include "protocols/samsung_sef.h"
#include "protocols/samsung_inventory.h"
#include "containers/mp4_strip.h"
#include "containers/heif_internal.h"
#include "binary/binary_io.h"
#include "containers/isobmff.h"
#include "containers/isobmff_metadata_keys.h"
#include <fstream>
#include <filesystem>
#include <algorithm>
#include <array>
#include <cctype>
#include <cstring>
#include <string_view>
#include <utility>
#include <vector>
#include <cstdlib>
#include <charconv>
#include <cmath>
#include <map>
#include <new>
#include <stdexcept>
#include <optional>

namespace fs = std::filesystem;

namespace lpb::media {
uint32_t last_huawei_timing_subcode() noexcept;
} // namespace lpb::media

namespace lpb::media::inspector_detail {

using namespace_binding = std::pair<std::string_view, std::string_view>;

struct xmp_attribute {
    std::string_view name;
    std::string_view value;
    std::string_view resolved_uri;
};

inline constexpr size_t k_no_parent = std::numeric_limits<size_t>::max();

struct xmp_node {
    size_t node_index{0};
    size_t parent_index{k_no_parent};
    std::string_view tag_name;
    std::string_view resolved_uri;
    std::vector<xmp_attribute> attributes;
    std::vector<size_t> children;
    std::string_view text_value;
    size_t content_start{0};
    size_t tag_start{0},close_start{std::string_view::npos};
};

inline constexpr std::string_view google_camera_namespace = "http://ns.google.com/photos/1.0/camera/";
inline constexpr std::string_view google_container_namespace = "http://ns.google.com/photos/1.0/container/";
inline constexpr std::string_view google_item_namespace = "http://ns.google.com/photos/1.0/container/item/";
inline constexpr std::string_view oppo_camera_namespace = "http://ns.oplus.com/photos/1.0/camera/";
inline constexpr std::string_view vivo_camera_namespace = "http://ns.vivo.com/photos/1.0/camera/";
inline constexpr std::string_view micamera_namespace = "http://ns.xiaomi.com/photos/1.0/camera/";
inline constexpr std::string_view rdf_namespace = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";

enum class iso_metadata_parse_result { absent, marker_only, complete, malformed };

struct container_item_info {
    std::string_view semantic;
    std::string_view mime;
    uint64_t length{0};
    uint64_t padding{0};
    bool has_length{false};
    bool has_padding{false};
    bool malformed_length{false};
    bool malformed_padding{false};
    size_t node_index{0};
};

struct container_directory_info {
    size_t directory_node_index{k_no_parent};
    size_t seq_node_index{k_no_parent};
    std::vector<container_item_info> items;
};

enum class node_property_result : uint8_t {
    absent = 0,
    present = 1,
    malformed = 2,
};

struct micamera_embedded_item {
    uint64_t offset{0};
    uint64_t length{0};
};

struct micamera_embedded_pair {
    size_t owner_description{k_no_parent};
    micamera_embedded_item subimage;
    micamera_embedded_item lenswatermark;
    bool has_subimage{false};
    bool has_lenswatermark{false};

    uint64_t range_start() const noexcept {
        return has_subimage ? subimage.offset : lenswatermark.offset;
    }

    uint64_t range_end() const noexcept {
        return has_lenswatermark
            ? (lenswatermark.offset + lenswatermark.length)
            : (subimage.offset + subimage.length);
    }
};

struct samsung_sef_preservation_entry {
    uint16_t marker{0};
    size_t payload_offset{0};
    size_t payload_length{0};
    std::string name;
};

bool is_xml_name_char(char c) noexcept;

std::string_view local_name(std::string_view name) noexcept;

std::string_view canonical_namespace_uri(std::string_view value) noexcept;

void set_namespace_binding(std::vector<namespace_binding>& bindings,
    std::string_view prefix, std::string_view uri, bool strict = false);

std::string_view namespace_uri_for_name(std::string_view name,
    const std::vector<namespace_binding>& bindings, bool attribute_name) noexcept;

bool find_tag_end(std::string_view xml, size_t start, size_t& end) noexcept;

bool parse_start_tag(std::string_view xml, size_t start, size_t end,
    std::string_view& tag_name, std::vector<xmp_attribute>& attributes) noexcept;

bool parse_close_tag(std::string_view xml, size_t start, size_t end, std::string_view& tag_name) noexcept;

bool scan_xmp_tree(std::string_view xml, std::vector<xmp_node>& nodes, bool strict = false);

bool parse_u64_exact(std::string_view sv, uint64_t& out_val) noexcept;

bool parse_i64_exact(std::string_view sv, int64_t& out_val) noexcept;

bool node_is(const xmp_node& node, std::string_view uri, std::string_view local) noexcept;

bool has_attribute_name_in_nodes(const std::vector<xmp_node>& nodes,
    std::string_view uri, std::string_view local) noexcept;

int get_global_attribute_u64(const std::vector<xmp_node>& nodes,
    std::string_view uri, std::string_view local, uint64_t& out_value) noexcept;

int get_global_attribute_i64(const std::vector<xmp_node>& nodes,
    std::string_view uri, std::string_view local, int64_t& out_value) noexcept;

int get_global_attribute_string(const std::vector<xmp_node>& nodes,
    std::string_view uri, std::string_view local, std::string_view& out_value) noexcept;

bool parse_double_exact(std::string_view text, double& out_value) noexcept;

iso_metadata_parse_result get_iso_gainmap_metadata(const std::vector<xmp_node>& nodes,
    iso_gainmap_metadata& out_metadata) noexcept;

std::string get_attribute_value_in_nodes(const std::vector<xmp_node>& nodes,
    std::string_view uri, std::string_view local);

node_property_result get_node_property_value_checked(
    const std::vector<xmp_node>& nodes, const xmp_node& node,
    std::string_view uri, std::string_view local, std::string_view& out_value) noexcept;

bool find_container_directory(const std::vector<xmp_node>& nodes,
    container_directory_info& out_dir, size_t owner_description = k_no_parent);

bool xmp_node_is_descendant_of(const std::vector<xmp_node>& nodes,
    size_t node_index, size_t ancestor_index) noexcept;

bool xmp_name_is_protocol_marker(std::string_view uri, std::string_view local) noexcept;

bool xmp_node_is_protocol_marker(const xmp_node& node) noexcept;

bool validate_xmp_protocol_ownership(const std::vector<xmp_node>& nodes,
    size_t& out_owner_description) noexcept;

std::vector<uint8_t> read_file_bytes(const char* path, size_t max_bytes = 0,
    bool share_existing_writer = false);

uint64_t get_file_size(const char* path);

std::string extract_xml_fragment(std::string_view sv);

std::string extract_xmp_string(lpb_context* context, const std::vector<uint8_t>& data,
    lpb_image_container container, bool* out_invalid = nullptr);

bool find_jpeg_end(const std::vector<uint8_t>& data, uint64_t& out_end) noexcept;

bool is_valid_jpeg_media_range(
    const uint8_t* data,
    size_t total_size,
    uint64_t offset,
    uint64_t length) noexcept;

bool is_valid_png_media_range(
    const std::vector<uint8_t>& data,
    uint64_t offset,
    uint64_t length) noexcept;

bool is_valid_jpeg_or_composite_media_range(
    const uint8_t* data,
    size_t total_size,
    uint64_t offset,
    uint64_t length) noexcept;

bool jpeg_xmp_structure_invalid(const std::vector<uint8_t>& data,
    std::vector<std::string>* out_packets = nullptr,
    lpb_inspection_failure_category* out_failure = nullptr);

bool is_valid_heic_container(lpb_context* context, const uint8_t* data, size_t size) noexcept;

bool is_valid_mov_container(const uint8_t* data, size_t size) noexcept;

bool contains_text(std::span<const uint8_t> data, std::string_view value);

void add_residue(
    std::vector<lpb_confirmed_residue>* out_residues,
    const char* id,
    lpb_source_protocol owner_protocol,
    lpb_media_artifact_kind artifact_role,
    lpb_residue_structure_kind structure_kind,
    const char* selector,
    const char* expected_semantic = "",
    const char* expected_fingerprint = "",
    lpb_coordinate_space coordinate_space = LPB_COORD_STRUCTURED_SELECTOR,
    lpb_residue_removal_mode removal_mode = LPB_REMOVAL_DELETE,
    int32_t required_after_extraction = 1);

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
    lpb_auxiliary_codec codec = LPB_AUX_CODEC_UNKNOWN,
    int32_t source_index = 0) noexcept;

bool publish_micamera_embedded_items(
    lpb_source_media_facts* facts,
    const std::vector<uint8_t>& source_data,
    const micamera_embedded_pair& pair) noexcept;

inline bool publish_micamera_items(
    lpb_source_media_facts* facts,
    const std::vector<uint8_t>& source_data,
    const micamera_embedded_pair& pair) noexcept {
    if (!pair.has_subimage && !pair.has_lenswatermark) return false;
    if (pair.has_subimage && !publish_auxiliary_item(
            facts, source_data, LPB_IMAGE_CONTAINER_JPEG,
            { pair.subimage.offset, pair.subimage.length },
            LPB_AUX_REPRESENTATION_EMBEDDED, LPB_AUX_OWNER_PRIMARY, 0,
            "micamera-xmpmeta-subimage", "MiCameraSubimage",
            "micamera:xmpmeta:subimage", "primary:0", LPB_AUX_CODEC_JPEG)) {
        return false;
    }
    if (pair.has_lenswatermark && !publish_auxiliary_item(
            facts, source_data, LPB_IMAGE_CONTAINER_JPEG,
            { pair.lenswatermark.offset, pair.lenswatermark.length },
            LPB_AUX_REPRESENTATION_EMBEDDED, LPB_AUX_OWNER_PRIMARY, 0,
            "micamera-xmpmeta-lenswatermark", "MiCameraLensWatermark",
            "micamera:xmpmeta:lenswatermark", "primary:0", LPB_AUX_CODEC_COPY)) {
        return false;
    }
    return true;
}

bool publish_gainmap_auxiliary(lpb_source_media_facts* facts,
    const std::vector<uint8_t>& source_data,
    lpb_image_container container, lpb_media_range range,
    lpb_auxiliary_representation representation = LPB_AUX_REPRESENTATION_EMBEDDED,
    lpb_auxiliary_ownership ownership = LPB_AUX_OWNER_PRIMARY,
    uint32_t item_id = 0,
    const char* relationship = "gain-map",
    const char* stable_identity = nullptr) noexcept;

bool publish_preservation_carrier(
    lpb_source_media_facts* facts,
    const std::vector<uint8_t>& source_data,
    lpb_preservation_carrier_kind kind,
    lpb_media_range range,
    const char* stable_identity,
    const char* semantic,
    const char* owner_identity,
    const char* relationship,
    int32_t source_index = 0,
    lpb_image_container container = LPB_IMAGE_CONTAINER_JPEG,
    lpb_auxiliary_codec codec = LPB_AUX_CODEC_UNKNOWN,
    lpb_media_artifact_kind artifact_role = LPB_ARTIFACT_PRIMARY_IMAGE) noexcept;

bool extract_apple_cid_from_owned_exif(const uint8_t* data, size_t start,
    size_t end, std::string& out, bool& out_has_conflict,
    uint32_t* out_makernote_count = nullptr);

bool extract_apple_cid_from_image(lpb_context* context, const std::vector<uint8_t>& data,
    lpb_image_container container, std::string& out, bool& out_has_conflict);

bool extract_apple_cid_from_video(lpb_context* context, const std::vector<uint8_t>& data, std::string& out);

bool apple_image_has_tag(lpb_context* context, const std::vector<uint8_t>& data,
    lpb_image_container container, uint16_t tag);

bool is_valid_non_motion_sef_range(
    const std::vector<uint8_t>& data, uint64_t offset, uint64_t length) noexcept;

bool publish_samsung_sef_preservation_carriers(
    lpb_source_media_facts* facts,
    const std::vector<uint8_t>& source_data,
    uint64_t trailer_offset,
    bool reject_motion_entries, lpb_image_container container=LPB_IMAGE_CONTAINER_JPEG) noexcept;

int parse_micamera_xmpmeta_claim(
    const std::vector<xmp_node>& nodes,
    const std::vector<uint8_t>& data,
    micamera_embedded_pair& out_pair, uint64_t full_length = 0);

bool google_v2_jpeg_ownership_is_structurally_valid(
    const std::vector<xmp_node>& nodes,
    size_t owner_description,
    const std::vector<uint8_t>& data,
    size_t jpeg_end,
    bool has_jpeg_end);

bool extract_vivo_id_from_image(const std::vector<uint8_t>& data, uint64_t jpeg_end, std::string& out,
    size_t* tail_start = nullptr);

bool extract_vivo_id_from_video(const std::vector<uint8_t>& data, std::string& out);

bool bind_gainmap_from_heif_auxiliary(lpb_context* context,
    lpb_source_media_facts* facts) noexcept;

bool populate_heif_auxiliary(lpb_context* context, std::span<const uint8_t> data,
    lpb_source_media_facts* facts, uint64_t capability) noexcept;

std::optional<lpb_result> try_inspect_apple_dual_file(
    lpb_context* context,
    const std::vector<uint8_t>& primary_data,
    lpb_image_container img_cont,
    const std::vector<uint8_t>& sec_data,
    uint64_t secondary_size,
    lpb_video_container sec_vid_cont,
    lpb_source_media_facts* out_facts,
    std::vector<lpb_confirmed_residue>* out_residues) noexcept;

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
    std::vector<lpb_confirmed_residue>* out_residues) noexcept;

std::optional<lpb_result> try_inspect_huawei_single(
    lpb_context* context,
    const std::vector<uint8_t>& primary_data,
    uint64_t primary_size,
    lpb_image_container img_cont,
    uint64_t jpeg_end,
    bool has_jpeg_end,
    const std::vector<std::string>& xmp_packets,
    lpb_source_media_facts* out_facts,
    std::vector<lpb_confirmed_residue>* out_residues) noexcept;

std::optional<lpb_result> try_inspect_samsung_jpeg(
    lpb_context* context,
    const std::vector<uint8_t>& primary_data,
    uint64_t primary_size,
    lpb_image_container img_cont,
    uint64_t jpeg_end,
    lpb_source_media_facts* out_facts,
    std::vector<lpb_confirmed_residue>* out_residues) noexcept;

std::optional<lpb_result> try_inspect_samsung_heic(
    lpb_context* context,
    const std::vector<uint8_t>& primary_data,
    uint64_t primary_size,
    lpb_image_container img_cont,
    lpb_source_media_facts* out_facts,
    std::vector<lpb_confirmed_residue>* out_residues) noexcept;

lpb_result inspect_vivo_x300(
    lpb_context* context,
    const std::vector<uint8_t>& primary_data,
    uint64_t primary_size,
    const std::vector<xmp_node>& nodes,
    size_t xmp_owner_description,
    lpb_source_media_facts* out_facts,
    std::vector<lpb_confirmed_residue>* out_residues) noexcept;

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
    std::vector<lpb_confirmed_residue>* out_residues) noexcept;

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
    std::vector<lpb_confirmed_residue>* out_residues) noexcept;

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
    std::vector<lpb_confirmed_residue>* out_residues) noexcept;

} // namespace lpb::media::inspector_detail
