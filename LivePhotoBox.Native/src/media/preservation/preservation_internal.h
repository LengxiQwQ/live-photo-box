#pragma once

#include <span>
#include "livephotobox_native.h"
#include "media/icc_profile_validation.h"
#include "foundation/internal.h"
#include "foundation/sha256.h"
#include "metadata/exif.h"
#include "containers/isobmff.h"
#include "binary/binary_io.h"
#include "binary/endian.h"

#include <algorithm>
#include <cctype>
#include <cstring>
#include <fstream>
#include <limits>
#include <optional>
#include <set>
#include <string>
#include <string_view>
#include <vector>

namespace lpb::media::preservation_detail {

inline uint32_t read_le32u(const uint8_t* data) noexcept {
    return static_cast<uint32_t>(data[0])
        | (static_cast<uint32_t>(data[1]) << 8)
        | (static_cast<uint32_t>(data[2]) << 16)
        | (static_cast<uint32_t>(data[3]) << 24);
}

inline uint64_t read_be64u(const uint8_t* data) noexcept {
    return (static_cast<uint64_t>(read_be32u(data)) << 32)
        | static_cast<uint64_t>(read_be32u(data + 4));
}

class scoped_read_handle final {
public:
    explicit scoped_read_handle(HANDLE value) noexcept : value_(value) {}
    ~scoped_read_handle() noexcept { if (value_ != INVALID_HANDLE_VALUE) CloseHandle(value_); }
    scoped_read_handle(const scoped_read_handle&) = delete;
    scoped_read_handle& operator=(const scoped_read_handle&) = delete;
    HANDLE get() const noexcept { return value_; }
private:
    HANDLE value_;
};

struct canonical_entry {
    uint16_t tag;
    uint16_t type;
    uint32_t count;
    std::vector<uint8_t> value_bytes;
};

struct isobmff_box {
    std::string type;
    size_t start{};
    size_t size{};
    size_t header_size{};
    size_t body_start{};
    size_t body_size{};
};

struct ipma_association {
    uint32_t item_id{};
    uint32_t property_index{};
};

struct neutral_image_orientation {
    int32_t clockwise_rotation_degrees{};
    uint32_t reflection{ LPB_IMAGE_ORIENTATION_REFLECTION_NONE };
};

struct orientation_matrix_2x2 {
    int xx{};
    int xy{};
    int yx{};
    int yy{};
};

void sha256_to_hex_upper(const uint8_t hash[32], char out_hex[LPB_POBS_SHA256_LEN]);
bool read_file_binary(const char* path, std::vector<uint8_t>& out_data,
    bool share_existing_writer = false);
size_t get_tiff_type_size(uint16_t type);
void hash_canonical_entries(const std::vector<canonical_entry>& entries, char out_hex[LPB_POBS_SHA256_LEN]);
void observe_video_mdat(lpb_context* context, const char* media_path, lpb_preservation_observation* out);
void observe_jpeg_codestream(std::span<const uint8_t> data, lpb_preservation_observation* out);
void observe_makernote(const std::vector<uint8_t>& bytes, lpb_source_protocol protocol_hint, lpb_preservation_observation* out);
void observe_tiff_common(const uint8_t* tiff_data, size_t tiff_len, lpb_source_protocol protocol_hint, lpb_preservation_observation* out);
void observe_jpeg_exif(std::span<const uint8_t> data, lpb_source_protocol protocol_hint, lpb_preservation_observation* out);
void observe_jpeg_icc(std::span<const uint8_t> data, lpb_preservation_observation* out);
void observe_jpeg_extended_xmp(std::span<const uint8_t> data, lpb_preservation_observation* out);
bool last_error_is_confirmed_absent(lpb_context* context);
void observe_xmp_common(std::string_view xml_text, lpb_preservation_observation* out);
void observe_jpeg_xmp(std::span<const uint8_t> data, lpb_preservation_observation* out);
std::vector<isobmff_box> parse_boxes(const uint8_t* data, size_t start, size_t end);
bool parse_boxes_strict(
    const uint8_t* data,
    size_t start,
    size_t end,
    std::vector<isobmff_box>& boxes);
bool parse_ipma_box(
    std::span<const uint8_t> data,
    const isobmff_box& ipma,
    size_t property_count,
    std::vector<ipma_association>& out_associations);
bool parse_ipma_boxes(
    std::span<const uint8_t> data,
    const std::vector<const isobmff_box*>& ipma_boxes,
    size_t property_count,
    std::vector<ipma_association>& out_associations);
orientation_matrix_2x2 multiply_orientation_matrices(
    const orientation_matrix_2x2& left,
    const orientation_matrix_2x2& right) noexcept;
bool canonicalize_orientation_matrix(
    const orientation_matrix_2x2& matrix,
    neutral_image_orientation& out) noexcept;
bool normalize_exif_orientation(uint16_t value, neutral_image_orientation& out) noexcept;
bool parse_exif_orientation_value(
    const uint8_t* tiff_data,
    size_t tiff_size,
    std::optional<uint16_t>& out_orientation);
bool parse_jpeg_orientation(
    std::span<const uint8_t> data,
    neutral_image_orientation& out);
bool is_supported_heif_brand(const uint8_t* brand) noexcept;
bool parse_heif_orientation(
    std::span<const uint8_t> data,
    neutral_image_orientation& out);
bool extract_heic_item_payload(
    const uint8_t* data,
    size_t data_size,
    size_t iloc_body,
    size_t iloc_size,
    const isobmff_box* idat,
    uint32_t target_item_id,
    std::vector<uint8_t>& out_payload);
uint32_t extract_heic_primary_item_id(const uint8_t* data, const std::vector<isobmff_box>& meta_children, lpb_preservation_observation* out);
void observe_heic_codestream(std::span<const uint8_t> data, const std::vector<isobmff_box>& meta_children, uint32_t primary_id, lpb_preservation_observation* out);
void observe_heic_icc(std::span<const uint8_t> data, const std::vector<isobmff_box>& meta_children, uint32_t primary_id, lpb_preservation_observation* out);
std::string extract_heic_item_aux_type(
    std::span<const uint8_t> data,
    const std::vector<isobmff_box>& meta_children,
    uint32_t aux_item_id,
    bool* out_auxc_ipma_proof,
    bool* out_ipma_valid);
void observe_heic_aux(std::span<const uint8_t> data, const std::vector<isobmff_box>& meta_children, uint32_t primary_id, lpb_preservation_observation* out);
void observe_jpeg(lpb_context* context, std::span<const uint8_t> data, lpb_source_protocol protocol_hint, lpb_preservation_observation* out);
void observe_heic(lpb_context* context, std::span<const uint8_t> data, lpb_source_protocol protocol_hint, lpb_preservation_observation* out);

} // namespace lpb::media::preservation_detail
