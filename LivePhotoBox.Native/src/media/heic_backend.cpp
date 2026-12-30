#include "media/heic_backend.h"

#include "containers/heif_internal.h"
#include "foundation/internal.h"
#include "foundation/sha256_core.h"
#include "platform/windows_filesystem.h"

#include <libheif/heif.h>

#include <algorithm>
#include <cstring>
#include <filesystem>
#include <limits>

namespace fs = std::filesystem;

namespace {
constexpr uint64_t kMaxCompressedBytes = 512ull * 1024ull * 1024ull;
constexpr uint64_t kMaxPixels = 100ull * 1024ull * 1024ull;

bool okay(heif_error error) noexcept { return error.code == heif_error_Ok; }

bool read_file_bounded(const fs::path& path, std::vector<uint8_t>& bytes) noexcept {
    windows_readonly_source input;
    return input.open(path) && input.read_all_bounded(1, kMaxCompressedBytes, bytes);
}

bool safe_dimensions(uint32_t width, uint32_t height, uint32_t channels, uint32_t bytes_per_sample,
    uint64_t& row_bytes, uint64_t& total_bytes) noexcept {
    if (width == 0 || height == 0 || channels == 0 || bytes_per_sample == 0 ||
        static_cast<uint64_t>(width) * height > kMaxPixels) return false;
    row_bytes = static_cast<uint64_t>(width) * channels * bytes_per_sample;
    total_bytes = row_bytes * height;
    return row_bytes / channels / bytes_per_sample == width &&
        total_bytes / height == row_bytes && total_bytes <= std::numeric_limits<size_t>::max();
}

void read_color_facts(const heif_image_handle* handle, lpb::media::pixel_color_facts& output) noexcept {
    output = {};
    const size_t icc_size = heif_image_handle_get_raw_color_profile_size(handle);
    if (icc_size > 0 && icc_size <= 4u * 1024u * 1024u) {
        try { output.icc_profile.resize(icc_size); }
        catch (...) { output = {}; return; }
        if (okay(heif_image_handle_get_raw_color_profile(handle, output.icc_profile.data()))) {
            output.has_icc = true;
        } else {
            output.icc_profile.clear();
        }
    }
    heif_color_profile_nclx* nclx = nullptr;
    if (okay(heif_image_handle_get_nclx_color_profile(handle, &nclx)) && nclx) {
        output.has_nclx = true;
        output.primaries = static_cast<uint16_t>(nclx->color_primaries);
        output.transfer = static_cast<uint16_t>(nclx->transfer_characteristics);
        output.matrix = static_cast<uint16_t>(nclx->matrix_coefficients);
        output.full_range = nclx->full_range_flag != 0;
        heif_nclx_color_profile_free(nclx);
    }
}

bool is_hdr_transfer(uint16_t transfer) noexcept {
    return transfer == heif_transfer_characteristic_ITU_R_BT_2100_0_PQ ||
        transfer == heif_transfer_characteristic_ITU_R_BT_2100_0_HLG;
}

bool fill_auxiliary_facts(const heif_image_handle* auxiliary, lpb::media::heic_auxiliary_facts& output) noexcept {
    output = {};
    if (!auxiliary) return false;
    const int width = heif_image_handle_get_width(auxiliary);
    const int height = heif_image_handle_get_height(auxiliary);
    const int bits = heif_image_handle_get_luma_bits_per_pixel(auxiliary);
    if (width <= 0 || height <= 0 || bits <= 0 || static_cast<uint64_t>(width) * height > kMaxPixels) return false;
    output.item_id = heif_image_handle_get_item_id(auxiliary);
    output.width = static_cast<uint32_t>(width);
    output.height = static_cast<uint32_t>(height);
    output.bit_depth = static_cast<uint32_t>(bits);
    output.has_alpha = heif_image_handle_has_alpha_channel(auxiliary) != 0;
    read_color_facts(auxiliary, output.color);
    output.hdr_relevant = output.bit_depth > 8 || is_hdr_transfer(output.color.transfer);
    const char* type = nullptr;
    const heif_error type_result = heif_image_handle_get_auxiliary_type(auxiliary, &type);
    if (okay(type_result) && type) output.type = type;
    if (type) heif_image_handle_release_auxiliary_type(auxiliary, &type);
    return output.item_id != 0;
}

bool fill_facts(const heif_image_handle* primary, lpb::media::heic_image_facts& output) noexcept {
    const int width = heif_image_handle_get_width(primary);
    const int height = heif_image_handle_get_height(primary);
    const int bits = heif_image_handle_get_luma_bits_per_pixel(primary);
    if (width <= 0 || height <= 0 || bits <= 0 || static_cast<uint64_t>(width) * height > kMaxPixels) return false;
    output = {};
    output.primary_item_id = heif_image_handle_get_item_id(primary);
    output.width = static_cast<uint32_t>(width);
    output.height = static_cast<uint32_t>(height);
    output.bit_depth = static_cast<uint32_t>(bits);
    output.has_alpha = heif_image_handle_has_alpha_channel(primary) != 0;
    read_color_facts(primary, output.color);
    output.hdr_relevant = output.bit_depth > 8 || is_hdr_transfer(output.color.transfer);

    const int count = heif_image_handle_get_number_of_auxiliary_images(primary, 0);
    if (count < 0 || count > 64) return false;
    std::vector<heif_item_id> ids(static_cast<size_t>(count));
    if (count && heif_image_handle_get_list_of_auxiliary_image_IDs(primary, 0, ids.data(), count) != count) return false;
    try { output.auxiliaries.reserve(static_cast<size_t>(count)); }
    catch (...) { return false; }
    for (const auto id : ids) {
        heif_image_handle* aux = nullptr;
        if (!okay(heif_image_handle_get_auxiliary_image_handle(primary, id, &aux)) || !aux) return false;
        lpb::media::heic_auxiliary_facts fact{};
        const bool valid = fill_auxiliary_facts(aux, fact) && fact.item_id == id;
        heif_image_handle_release(aux);
        if (!valid) return false;
        output.auxiliaries.push_back(std::move(fact));
    }
    return true;
}

struct heif_context_owner {
    heif_context* value{heif_context_alloc()};
    ~heif_context_owner() { if (value) heif_context_free(value); }
};
struct heif_handle_owner {
    heif_image_handle* value{};
    ~heif_handle_owner() { if (value) heif_image_handle_release(value); }
};
struct heif_image_owner {
    heif_image* value{};
    ~heif_image_owner() { if (value) heif_image_release(value); }
};
struct heif_encoder_owner {
    heif_encoder* value{};
    ~heif_encoder_owner() { if (value) heif_encoder_release(value); }
};
struct heif_decode_options_owner {
    heif_decoding_options* value{heif_decoding_options_alloc()};
    ~heif_decode_options_owner() { if (value) heif_decoding_options_free(value); }
};
struct heif_encode_options_owner {
    heif_encoding_options* value{heif_encoding_options_alloc()};
    ~heif_encode_options_owner() { if (value) heif_encoding_options_free(value); }
};
struct heif_nclx_owner {
    heif_color_profile_nclx* value{heif_nclx_color_profile_alloc()};
    ~heif_nclx_owner() { if (value) heif_nclx_color_profile_free(value); }
};

lpb_result decode_image_handle(lpb_context* context, const heif_image_handle* handle,
    lpb::media::pixel_surface& output,bool stored_geometry = false) noexcept {
    output = {};
    if (!context || !handle) return LPB_RESULT_INVALID_ARGUMENT;
    const int source_bits = heif_image_handle_get_luma_bits_per_pixel(handle);
    if (source_bits < 8 || source_bits > 16) {
        set_error(context, "HEIC image uses an unsupported source bit depth.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    heif_image_owner decoded;
    heif_decode_options_owner options;
    if (!options.value) {
        set_error(context, "libheif could not allocate decode options.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
    options.value->strict_decoding = 1;
    options.value->ignore_transformations = stored_geometry ? 1 : 0;
    options.value->convert_hdr_to_8bit = 0;
    options.value->output_image_nclx_profile_passthrough = 1;
    options.value->num_library_threads = 1;
    options.value->num_codec_threads = 1;
    const heif_chroma chroma = source_bits > 8 ? heif_chroma_interleaved_RRGGBB_LE : heif_chroma_interleaved_RGB;
    const heif_error decode_result = heif_decode_image(handle, &decoded.value, heif_colorspace_RGB, chroma, options.value);
    if (!okay(decode_result) || !decoded.value) {
        set_error(context, decode_result.message && *decode_result.message
            ? decode_result.message
            : "libheif/libde265 could not decode the HEIC primary with HDR downconversion disabled.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    const int width = heif_image_get_primary_width(decoded.value);
    const int height = heif_image_get_primary_height(decoded.value);
    const int range_bits = heif_image_get_bits_per_pixel_range(decoded.value, heif_channel_interleaved);
    const uint32_t storage_bits = source_bits > 8 ? 16u : 8u;
    uint64_t row_bytes{}, total_bytes{};
    size_t source_stride{};
    const uint8_t* source = heif_image_get_plane_readonly2(decoded.value, heif_channel_interleaved, &source_stride);
    if (!source || width <= 0 || height <= 0 || range_bits < 8 || range_bits > 16 ||
        !safe_dimensions(static_cast<uint32_t>(width), static_cast<uint32_t>(height), 3, storage_bits / 8, row_bytes, total_bytes) ||
        source_stride < row_bytes) {
        set_error(context, "HEIC decoded pixel plane has invalid dimensions or stride.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    try { output.pixels.resize(static_cast<size_t>(total_bytes)); }
    catch (...) { set_error(context, "HEIC decoded pixel allocation failed."); return LPB_RESULT_INTERNAL_ERROR; }
    for (uint32_t y = 0; y < static_cast<uint32_t>(height); ++y) {
        std::memcpy(output.pixels.data() + static_cast<size_t>(y * row_bytes), source + y * source_stride, static_cast<size_t>(row_bytes));
    }
    output.width = static_cast<uint32_t>(width);
    output.height = static_cast<uint32_t>(height);
    output.channels = 3;
    output.signal_bit_depth = static_cast<uint32_t>(range_bits);
    output.storage_bit_depth = storage_bits;
    output.stride = row_bytes;
    read_color_facts(handle, output.color);
    return LPB_RESULT_OK;
}

heif_error write_owned_output(heif_context*, const void* bytes, size_t size, void* user) {
    auto* output = static_cast<windows_owned_output*>(user);
    if (output && output->write_all(std::span<const uint8_t>(static_cast<const uint8_t*>(bytes), size))) return {heif_error_Ok, heif_suberror_Unspecified, ""};
    return {heif_error_Encoding_error, heif_suberror_Cannot_write_output_data, "LivePhotoBox owned output write failed"};
}

heif_error write_vector_output(heif_context*, const void* bytes, size_t size, void* user) noexcept {
    auto* output = static_cast<std::vector<uint8_t>*>(user);
    if (!output || (!bytes && size) || output->size() > kMaxCompressedBytes ||
        size > kMaxCompressedBytes - output->size()) {
        return {heif_error_Encoding_error, heif_suberror_Cannot_write_output_data, "LivePhotoBox bounded HEIF buffer write failed"};
    }
    try {
        const auto* first = static_cast<const uint8_t*>(bytes);
        output->insert(output->end(), first, first + size);
        return {heif_error_Ok, heif_suberror_Unspecified, ""};
    } catch (...) {
        return {heif_error_Encoding_error, heif_suberror_Cannot_write_output_data, "LivePhotoBox HEIF buffer allocation failed"};
    }
}
} // namespace

namespace lpb::media {

const char* heic_backend_version() noexcept { return "libheif " LIBHEIF_VERSION; }

lpb_result validate_heic_bytes(lpb_context* context,std::span<const uint8_t> bytes) noexcept {
    try {
        if(!context||bytes.empty())return LPB_RESULT_INVALID_ARGUMENT;
        heif_context_owner file;heif_handle_owner primary;
        if(!file.value||!okay(heif_context_read_from_memory_without_copy(file.value,bytes.data(),bytes.size(),nullptr))||
            !okay(heif_context_get_primary_image_handle(file.value,&primary.value))||!primary.value)return LPB_RESULT_INVALID_ARGUMENT;
        heic_image_facts facts;
        if(!fill_facts(primary.value,facts))return LPB_RESULT_INVALID_ARGUMENT;
        pixel_surface decoded;
        auto result=decode_image_handle(context,primary.value,decoded);
        if(result!=LPB_RESULT_OK)return result;
        // Every declared auxiliary image must decode under its own media
        // semantics as well; mere item/range presence never establishes it.
        for(const auto& auxiliary:facts.auxiliaries) {
            heif_handle_owner handle;
            if(!okay(heif_image_handle_get_auxiliary_image_handle(primary.value,auxiliary.item_id,&handle.value))||!handle.value)
                return LPB_RESULT_INVALID_ARGUMENT;
            result=decode_image_handle(context,handle.value,decoded);
            if(result!=LPB_RESULT_OK)return result;
        }
        lpb::containers::heif_tmap_gainmap_info tmap_info{};
        std::string tmap_error;
        if (lpb::containers::observe_heif_tmap_gainmap(bytes, tmap_info, tmap_error) &&
            tmap_info.present && tmap_info.gainmap_item_id != 0) {
            const bool already_decoded = std::any_of(facts.auxiliaries.begin(), facts.auxiliaries.end(),
                [&](const auto& a) { return a.item_id == tmap_info.gainmap_item_id; });
            if (!already_decoded) {
                heif_handle_owner gm_handle;
                if (!okay(heif_context_get_image_handle(file.value, tmap_info.gainmap_item_id, &gm_handle.value)) || !gm_handle.value)
                    return LPB_RESULT_INVALID_ARGUMENT;
                result = decode_image_handle(context, gm_handle.value, decoded);
                if (result != LPB_RESULT_OK) return result;
            }
        }
        return LPB_RESULT_OK;
    }catch(...){set_error(context,"HEIF bounded-byte decoder failed at exception boundary.");return LPB_RESULT_INTERNAL_ERROR;}
}

lpb_result inspect_heic_bytes(lpb_context* context,std::span<const uint8_t> bytes,heic_image_facts& facts) noexcept {
    facts={};
    try {
        heif_context_owner file;heif_handle_owner primary;
        if(!context||bytes.empty()||!file.value||
            !okay(heif_context_read_from_memory_without_copy(file.value,bytes.data(),bytes.size(),nullptr))||
            !okay(heif_context_get_primary_image_handle(file.value,&primary.value))||!primary.value||!fill_facts(primary.value,facts))
            return LPB_RESULT_INVALID_ARGUMENT;
        return LPB_RESULT_OK;
    }catch(...){facts={};return LPB_RESULT_INTERNAL_ERROR;}
}

lpb_result inspect_heic_file(lpb_context* context, const char* input_path, heic_image_facts& output) noexcept {
    output = {};
    if (!context || !input_path) return LPB_RESULT_INVALID_ARGUMENT;
    std::vector<uint8_t> bytes;
    if (!read_file_bounded(utf8_to_path(input_path), bytes)) {
        set_error(context, "HEIC input is unavailable or exceeds the configured safety limit.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    heif_context_owner file;
    heif_handle_owner primary;
    if (!file.value || !okay(heif_context_read_from_memory_without_copy(file.value, bytes.data(), bytes.size(), nullptr)) ||
        !okay(heif_context_get_primary_image_handle(file.value, &primary.value)) || !primary.value ||
        !fill_facts(primary.value, output)) {
        set_error(context, "libheif rejected the HEIC primary image or its auxiliary graph.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    return LPB_RESULT_OK;
}

lpb_result decode_heic_primary_file(lpb_context* context, const char* input_path, pixel_surface& output,
    heic_image_facts* out_facts,bool stored_geometry) noexcept {
    output = {};
    heic_image_facts facts{};
    if (!context || !input_path) return LPB_RESULT_INVALID_ARGUMENT;
    std::vector<uint8_t> bytes;
    if (!read_file_bounded(utf8_to_path(input_path), bytes)) {
        set_error(context, "HEIC input is unavailable or exceeds the configured safety limit.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    heif_context_owner file;
    heif_handle_owner primary;
    if (!file.value ||
        !okay(heif_context_read_from_memory_without_copy(file.value, bytes.data(), bytes.size(), nullptr)) ||
        !okay(heif_context_get_primary_image_handle(file.value, &primary.value)) || !primary.value ||
        !fill_facts(primary.value, facts)) {
        set_error(context, "libheif rejected the HEIC primary image or its auxiliary graph.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    const lpb_result decoded = decode_image_handle(context, primary.value, output,stored_geometry);
    if (decoded != LPB_RESULT_OK) return decoded;
    if (out_facts) *out_facts = std::move(facts);
    return LPB_RESULT_OK;
}

lpb_result decode_heic_item_file(lpb_context* context,const char* path,uint32_t id,pixel_surface& output,bool stored_geometry) noexcept {
    output={};std::vector<uint8_t> bytes;
    if(!context||!path||!id||!read_file_bounded(utf8_to_path(path),bytes))return LPB_RESULT_INVALID_ARGUMENT;
    heif_context_owner file;heif_handle_owner image;
    if(!file.value||!okay(heif_context_read_from_memory_without_copy(file.value,bytes.data(),bytes.size(),nullptr))||
        !okay(heif_context_get_image_handle(file.value,id,&image.value))||!image.value)return LPB_RESULT_UNSUPPORTED;
    return decode_image_handle(context,image.value,output,stored_geometry);
}

lpb_result decode_heic_auxiliary_file(lpb_context* context, const char* input_path,
    uint32_t auxiliary_item_id, pixel_surface& output, heic_auxiliary_facts* out_facts,bool stored_geometry) noexcept {
    output = {};
    if (out_facts) *out_facts = {};
    if (!context || !input_path || auxiliary_item_id == 0) return LPB_RESULT_INVALID_ARGUMENT;
    std::vector<uint8_t> bytes;
    if (!read_file_bounded(utf8_to_path(input_path), bytes)) {
        set_error(context, "HEIC input is unavailable or exceeds the configured safety limit.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    heif_context_owner file;
    heif_handle_owner primary;
    heif_handle_owner auxiliary;
    if (!file.value ||
        !okay(heif_context_read_from_memory_without_copy(file.value, bytes.data(), bytes.size(), nullptr)) ||
        !okay(heif_context_get_primary_image_handle(file.value, &primary.value)) || !primary.value) {
        set_error(context, "HEIC container or primary image could not be opened.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    if (!okay(heif_image_handle_get_auxiliary_image_handle(primary.value, auxiliary_item_id, &auxiliary.value)) || !auxiliary.value) {
        // Pure ISO/IEC 21496-1 'tmap' HEICs (e.g. Huawei Mate 80) reference the GainMap
        // via dimg(tmap -> [primary, gainmap]) rather than auxl; open by exact verified item ID.
        lpb::containers::heif_tmap_gainmap_info tmap_info{};
        std::string tmap_error;
        if (!lpb::containers::observe_heif_tmap_gainmap(bytes, tmap_info, tmap_error) ||
            !tmap_info.present || tmap_info.gainmap_item_id != auxiliary_item_id ||
            !okay(heif_context_get_image_handle(file.value, auxiliary_item_id, &auxiliary.value)) || !auxiliary.value) {
            set_error(context, "HEIC auxiliary item is absent or cannot be opened through the primary auxiliary or tmap graph.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }
    }
    heic_auxiliary_facts facts{};
    if (!fill_auxiliary_facts(auxiliary.value, facts) || facts.item_id != auxiliary_item_id) {
        set_error(context, "HEIC auxiliary item has invalid pixel or color facts.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    const lpb_result decoded = decode_image_handle(context, auxiliary.value, output,stored_geometry);
    if (decoded != LPB_RESULT_OK) return decoded;
    if (out_facts) *out_facts = std::move(facts);
    return LPB_RESULT_OK;
}

namespace {
bool is_encodable_sdr_surface(const pixel_surface& input) noexcept {
    uint64_t row_bytes{}, total_bytes{};
    return input.width != 0 && input.height != 0 && input.channels == 3 &&
        input.signal_bit_depth == 8 && input.storage_bit_depth == 8 &&
        input.stride == static_cast<uint64_t>(input.width) * 3 &&
        safe_dimensions(input.width, input.height, 3, 1, row_bytes, total_bytes) &&
        input.pixels.size() == total_bytes;
}

bool make_encoded_image(const pixel_surface& input, heif_image_owner& image) noexcept {
    if (!okay(heif_image_create(static_cast<int>(input.width), static_cast<int>(input.height),
            heif_colorspace_RGB, heif_chroma_interleaved_RGB, &image.value)) || !image.value ||
        !okay(heif_image_add_plane(image.value, heif_channel_interleaved,
            static_cast<int>(input.width), static_cast<int>(input.height), 8))) return false;
    size_t dst_stride{};
    uint8_t* destination = heif_image_get_plane2(image.value, heif_channel_interleaved, &dst_stride);
    if (!destination || dst_stride < input.stride) return false;
    for (uint32_t y = 0; y < input.height; ++y) {
        std::memcpy(destination + y * dst_stride, input.pixels.data() + static_cast<size_t>(y * input.stride),
            static_cast<size_t>(input.stride));
    }
    if (input.color.has_icc) {
        if (input.color.icc_profile.empty() || input.color.has_nclx) return false;
        return okay(heif_image_set_raw_color_profile(image.value, "prof",
            input.color.icc_profile.data(), input.color.icc_profile.size()));
    }
    if (input.color.has_nclx) {
        heif_nclx_owner nclx;
        if (!nclx.value) return false;
        nclx.value->version = 1;
        nclx.value->color_primaries = static_cast<heif_color_primaries>(input.color.primaries);
        nclx.value->transfer_characteristics = static_cast<heif_transfer_characteristics>(input.color.transfer);
        nclx.value->matrix_coefficients = static_cast<heif_matrix_coefficients>(input.color.matrix);
        nclx.value->full_range_flag = input.color.full_range ? 1 : 0;
        return okay(heif_image_set_nclx_color_profile(image.value, nclx.value));
    }
    // Unknown input color stays unknown; do not synthesize an sRGB/BT.709 label.
    return true;
}

bool icc_profile_matches_observation(const lpb_preservation_observation& observation,
    std::span<const uint8_t> profile) noexcept {
    if (profile.empty() || observation.icc_sha256[0] == '\0') return false;
    uint8_t hash[32]{};
    lpb::crypto::sha256_buffer(profile.data(), profile.size(), hash);
    constexpr char digits[] = "0123456789ABCDEF";
    std::array<char, LPB_POBS_SHA256_LEN> actual{};
    for (size_t i = 0; i < 32; ++i) {
        actual[i * 2] = digits[hash[i] >> 4];
        actual[i * 2 + 1] = digits[hash[i] & 0x0F];
    }
    return std::memcmp(actual.data(), observation.icc_sha256, LPB_POBS_SHA256_LEN) == 0;
}

lpb_result encoded_primary_color_matches(lpb_context* context, windows_owned_output& staged,
    const pixel_surface& expected) noexcept {
    const lpb::random_access_reader staged_reader = staged.reader();
    if (staged_reader.length == 0 || staged_reader.length > kMaxCompressedBytes ||
        staged_reader.length > std::numeric_limits<size_t>::max()) {
        set_error(context, "Owned staged HEIF bytes could not be read within the configured safety limit.");
        return LPB_RESULT_INTERNAL_ERROR;
    }

    std::vector<uint8_t> staged_bytes;
    try { staged_bytes.resize(static_cast<size_t>(staged_reader.length)); }
    catch (...) {
        set_error(context, "Owned staged HEIF bytes could not be allocated for validation.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
    if (!staged_reader.read_exact(0, staged_bytes)) {
        set_error(context, "Owned staged HEIF bytes could not be read from the retained file handle.");
        return LPB_RESULT_INTERNAL_ERROR;
    }

    lpb_preservation_observation observation{};
    observation.struct_size = sizeof(observation);
    const lpb_result observation_result = lpb_media_capture_preservation_observation_bytes(context,
        staged_bytes, LPB_SOURCE_PROTOCOL_UNKNOWN, LPB_IMAGE_CONTAINER_HEIC, &observation);
    if (lpb_context_check_cancelled(context) == LPB_RESULT_CANCELLED) {
        set_error(context, "[Cancelled] Staged HEIF color validation was cancelled.");
        return LPB_RESULT_CANCELLED;
    }
    if (observation_result != LPB_RESULT_OK) {
        set_error(context, "Owned staged HEIF bytes could not be structurally inspected.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    if ((observation.flags & LPB_POBS_ICC_PARSE_ERROR) != 0) {
        set_error(context, "Staged HEIF primary color graph is malformed or ambiguous.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    heif_context_owner file;
    heif_handle_owner primary;
    heic_image_facts actual{};
    if (!file.value || !okay(heif_context_read_from_memory_without_copy(file.value,
            staged_bytes.data(), staged_bytes.size(), nullptr)) ||
        !okay(heif_context_get_primary_image_handle(file.value, &primary.value)) || !primary.value ||
        !fill_facts(primary.value, actual)) {
        set_error(context, "Owned staged HEIF bytes do not contain one readable primary image.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    const bool observed_icc = (observation.flags & LPB_POBS_HAS_ICC) != 0;
    if (actual.color.has_nclx && !expected.color.has_nclx) {
        set_error(context, "Staged HEIF primary has an unexpected NCLX color property.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    if (expected.color.has_icc && !actual.color.has_icc) {
        set_error(context, "Staged HEIF primary is missing the expected ICC profile.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    if (!expected.color.has_icc && (actual.color.has_icc || observed_icc)) {
        set_error(context, "Staged HEIF primary has an unexpected ICC profile.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    if (expected.color.has_icc && !observed_icc) {
        set_error(context, "Staged HEIF primary color graph is missing a primary-associated ICC profile.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    if (expected.color.has_icc && (actual.color.icc_profile != expected.color.icc_profile ||
            !icc_profile_matches_observation(observation, expected.color.icc_profile))) {
        set_error(context, "Staged HEIF primary ICC bytes do not match the trusted source profile.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    if (expected.color.has_nclx && !actual.color.has_nclx) {
        set_error(context, "Staged HEIF primary is missing the expected NCLX color property.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    if (expected.color.has_nclx && (actual.color.primaries != expected.color.primaries ||
        actual.color.transfer != expected.color.transfer || actual.color.matrix != expected.color.matrix ||
        actual.color.full_range != expected.color.full_range)) {
        set_error(context, "Staged HEIF primary NCLX values do not match the trusted source representation.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    return LPB_RESULT_OK;
}

lpb_result encode_heic_images(lpb_context* context, const char* output_path, const pixel_surface& primary,
    const pixel_surface* secondary, int32_t quality, heic_encoded_image_facts* facts,
    std::span<const uint8_t> secondary_xmp = {}, std::vector<uint8_t>* output_bytes = nullptr,
    std::span<const uint8_t> primary_exif = {},std::span<const uint8_t> primary_xmp = {},
    std::span<const uint8_t> secondary_exif = {},bool preserve_unmapped_color = false) noexcept {
    if (facts) *facts = {};
    if (output_bytes) output_bytes->clear();
    // A mapped HEIF Exif item may retain the old TIFF thumbnail and append its
    // normalized replacement. The JPEG APP1 segment limit is not an HEIF item
    // limit. Keep the old ordinary seam's bound; complete HDR has the same
    // explicit16MiB metadata ceiling as its owner-specific re-reader.
    const size_t exif_limit=preserve_unmapped_color?16U*1024U*1024U:65527U;
    if (!context || (!output_path && !output_bytes) || !is_encodable_sdr_surface(primary) ||
        (secondary && !is_encodable_sdr_surface(*secondary)) || quality < 1 || quality > 100 ||
        !heif_have_encoder_for_format(heif_compression_HEVC) ||
        (!secondary_xmp.empty() && (!output_bytes || !secondary ||
            secondary_xmp.size() > static_cast<size_t>(std::numeric_limits<int>::max())))||
        ((!primary_exif.empty()||!primary_xmp.empty()||!secondary_exif.empty())&&!output_bytes)||
        (!secondary_exif.empty()&&!secondary)||
        primary_exif.size()>exif_limit||primary_xmp.size()>65533U||secondary_exif.size()>exif_limit) {
        if (context) set_error(context, "HEIC encode requires 8-bit RGB project-owned surfaces and the libheif x265 HEVC encoder.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    heif_context_owner file;
    heif_image_owner primary_image;
    heif_image_owner secondary_image;
    heif_handle_owner primary_handle;
    heif_handle_owner secondary_handle;
    heif_encoder_owner encoder;
    heif_encode_options_owner options;
    if (!file.value || !options.value || !make_encoded_image(primary, primary_image) ||
        (secondary && !make_encoded_image(*secondary, secondary_image)) ||
        !okay(heif_context_get_encoder_for_format(file.value, heif_compression_HEVC, &encoder.value)) || !encoder.value ||
        !okay(heif_encoder_set_lossy_quality(encoder.value, quality))) {
        set_error(context, "libheif/x265 HEIC encoder setup failed.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
    // libheif converts RGB to the encoder's YCbCr input and supplies sRGB-like
    // defaults when no source NCLX exists. For ordinary single-image R4 output,
    // those defaults are not an authorized ICC-to-CICP mapping. Keep the HEIF
    // item free of NCLX and make the HEVC bitstream say that these facts are
    // unknown as well. Existing codec-only multi-image calls retain their
    // behavior; complete metadata calls explicitly request this for both
    // images. A trusted explicit NCLX is left to the encoder unchanged.
    if ((!secondary||preserve_unmapped_color) && !primary.color.has_nclx &&
        (!secondary||!secondary->color.has_nclx) &&
        (!okay(heif_encoder_set_parameter_string(encoder.value, "x265:colorprim", "unknown")) ||
            !okay(heif_encoder_set_parameter_string(encoder.value, "x265:transfer", "unknown")) ||
        !okay(heif_encoder_set_parameter_string(encoder.value, "x265:colormatrix", "unknown")))) {
        set_error(context, "x265 could not be configured to preserve unknown HEVC color-description values.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
    if (!okay(heif_context_encode_image(file.value, primary_image.value, encoder.value, options.value, &primary_handle.value)) ||
        !primary_handle.value) {
        set_error(context, "libheif/x265 HEIC primary image encode failed.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
    if (secondary && (!okay(heif_context_encode_image(file.value, secondary_image.value, encoder.value,
            options.value, &secondary_handle.value)) || !secondary_handle.value)) {
        set_error(context, "libheif/x265 HEIC secondary image encode failed.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
    if (!okay(heif_context_set_primary_image(file.value, primary_handle.value))) {
        set_error(context, "libheif could not select the encoded HEIC primary image.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
    if((!primary_exif.empty()&&!okay(heif_context_add_exif_metadata(file.value,primary_handle.value,
            primary_exif.data(),static_cast<int>(primary_exif.size()))))||
        (!primary_xmp.empty()&&!okay(heif_context_add_XMP_metadata(file.value,primary_handle.value,
            primary_xmp.data(),static_cast<int>(primary_xmp.size()))))) {
        set_error(context,"libheif could not attach the complete primary Exif/XMP to its exact image owner.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
    if (facts) {
        facts->primary_item_id = heif_image_handle_get_item_id(primary_handle.value);
        facts->primary_width = primary.width;
        facts->primary_height = primary.height;
        if (secondary) {
            facts->secondary_item_id = heif_image_handle_get_item_id(secondary_handle.value);
            facts->secondary_width = secondary->width;
            facts->secondary_height = secondary->height;
        }
        if (facts->primary_item_id == 0 || (secondary && (facts->secondary_item_id == 0 || facts->secondary_item_id == facts->primary_item_id))) {
            set_error(context, "libheif did not produce distinct HEIC image item identities.");
            return LPB_RESULT_INTERNAL_ERROR;
        }
    }
    if (!secondary_xmp.empty() &&
        !okay(heif_context_add_XMP_metadata(file.value, secondary_handle.value,
            secondary_xmp.data(), static_cast<int>(secondary_xmp.size())))) {
        set_error(context, "libheif could not attach the complete GainMap XMP to the exact secondary item.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
    if (!secondary_exif.empty() &&
        !okay(heif_context_add_exif_metadata(file.value, secondary_handle.value,
            secondary_exif.data(), static_cast<int>(secondary_exif.size())))) {
        set_error(context, "libheif could not attach auxiliary Exif to its exact secondary image owner.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
    if (output_bytes) {
        heif_writer writer{};
        writer.writer_api_version = 1;
        writer.write = write_vector_output;
        if (!okay(heif_context_write(file.value, &writer, output_bytes)) || output_bytes->empty()) {
            output_bytes->clear();
            set_error(context, "libheif/x265 failed to encode bounded HEIF bytes before semantic graph assembly.");
            return LPB_RESULT_INTERNAL_ERROR;
        }
        return LPB_RESULT_OK;
    }
    windows_owned_output output;
    const fs::path destination_path = utf8_to_path(output_path);
    if (!output.create(destination_path, L"lpb-heic-encode")) {
        static_cast<void>(abort_owned_output_and_report(context, output,
            "Failed to create an owned HEIC staging file."));
        return LPB_RESULT_INTERNAL_ERROR;
    }
    heif_writer writer{};
    writer.writer_api_version = 1;
    writer.write = write_owned_output;
    if (!okay(heif_context_write(file.value, &writer, &output)) || !output.flush() || !output.ready_to_consume()) {
        static_cast<void>(abort_owned_output_and_report(context, output,
            "libheif/x265 HEIC encode failed before publication."));
        return LPB_RESULT_INTERNAL_ERROR;
    }
    const lpb_result color_validation = encoded_primary_color_matches(context, output, primary);
    if (color_validation != LPB_RESULT_OK) {
        if (lpb_context_check_cancelled(context) == LPB_RESULT_CANCELLED) {
            set_error(context, "[Cancelled] HEIC color validation was cancelled before publication.");
            return abort_owned_output_and_report(context, output, nullptr)
                ? LPB_RESULT_CANCELLED : LPB_RESULT_INTERNAL_ERROR;
        }
        if (!abort_owned_output_and_report(context, output, nullptr)) return LPB_RESULT_INTERNAL_ERROR;
        return color_validation;
    }
    const lpb_result cancellation = lpb_context_check_cancelled(context);
    if (cancellation != LPB_RESULT_OK) {
        return abort_owned_output_and_report(context, output,
            "[Cancelled] HEIC encoding was cancelled before publication.")
            ? cancellation : LPB_RESULT_INTERNAL_ERROR;
    }
    if (!output.publish_registered_no_replace(
            context, LPB_ARTIFACT_PRIMARY_IMAGE, destination_path)) {
        static_cast<void>(abort_owned_output_and_report(context, output,
            "Failed to publish the validated owned HEIC without replacing an existing artifact."));
        return LPB_RESULT_INTERNAL_ERROR;
    }
    return LPB_RESULT_OK;
}
} // namespace

lpb_result encode_heic_file(lpb_context* context, const char* output_path, const pixel_surface& input,
    int32_t quality) noexcept {
    return encode_heic_images(context, output_path, input, nullptr, quality, nullptr);
}

lpb_result encode_heic_primary_metadata_bytes(lpb_context* context,const pixel_surface& input,int32_t quality,
    std::span<const uint8_t> exif_tiff,std::span<const uint8_t> xmp,std::vector<uint8_t>& output) noexcept {
    return encode_heic_images(context,nullptr,input,nullptr,quality,nullptr,{},&output,exif_tiff,xmp);
}

lpb_result encode_heic_primary_and_secondary_file(lpb_context* context, const char* output_path,
    const pixel_surface& primary, const pixel_surface& secondary, int32_t quality,
    heic_encoded_image_facts& output) noexcept {
    return encode_heic_images(context, output_path, primary, &secondary, quality, &output);
}

lpb_result encode_heic_primary_and_gainmap_bytes(lpb_context* context,
    const pixel_surface& primary, const pixel_surface& gainmap, int32_t quality,
    std::span<const uint8_t> gainmap_xmp, std::vector<uint8_t>& output,
    heic_encoded_image_facts& facts) noexcept {
    if (gainmap_xmp.empty()) {
        output.clear();
        facts = {};
        if (context) set_error(context, "HEIF GainMap encoding requires complete metadata attached to its exact item.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    return encode_heic_images(context, nullptr, primary, &gainmap, quality, &facts, gainmap_xmp, &output);
}

lpb_result encode_heic_primary_and_gainmap_metadata_bytes(lpb_context* context,
    const pixel_surface& primary,const pixel_surface& gainmap,int32_t quality,
    std::span<const uint8_t> primary_exif,std::span<const uint8_t> primary_xmp,
    std::span<const uint8_t> gainmap_exif,std::span<const uint8_t> gainmap_xmp,
    std::vector<uint8_t>& output,heic_encoded_image_facts& facts) noexcept {
    if(gainmap_xmp.empty()) {
        output.clear();facts={};
        if(context)set_error(context,"HEIF GainMap metadata encoding requires complete XMP bound to the auxiliary owner.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    return encode_heic_images(context,nullptr,primary,&gainmap,quality,&facts,gainmap_xmp,&output,
        primary_exif,primary_xmp,gainmap_exif,true);
}
} // namespace lpb::media
