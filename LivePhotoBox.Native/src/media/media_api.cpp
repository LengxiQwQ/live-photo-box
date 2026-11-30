#include "containers/isobmff_mebx_transplant.h"
#include "media/media_inspector.h"
#include "media/compound_primary.h"
#include "media/jpeg_gainmap_mpf.h"
#include "media/media_extractor.h"
#include "media/image_converter.h"
#include "media/heic_backend.h"
#include "media/jpeg_backend.h"
#include "media/video_converter.h"
#include "media/media_cleaner.h"
#include "metadata/jpeg.h"
#include "protocols/clean/xmp_cleaner.h"
#include "protocols/samsung_inventory.h"
#include "media/xmp_observation.h"
#include "foundation/internal.h"
#include "foundation/sha256.h"
#include "platform/windows_filesystem.h"
#include <algorithm>
#include <cctype>
#include <cstring>
#include <limits>
#include <span>
#include <vector>

using namespace lpb;
using namespace lpb::media;

#pragma warning(disable : 4996)

namespace {
void classify_inspection_failure(lpb_context* context, lpb_result result) noexcept {
    if (!context) return;
    if (result == LPB_RESULT_OK) {
        set_inspection_status(context, LPB_INSPECTION_FAILURE_NONE, LPB_INSPECTION_STAGE_NONE);
        return;
    }
    // `inspect_source` records a typed stage/category at its decision point.
    // Never derive the public status by substring matching a diagnostic: that
    // makes ABI behavior depend on English wording and loses ambiguity vs
    // malformed semantics.
    lpb_inspection_status current{};
    current.struct_size = sizeof(current);
    if (lpb_get_last_inspection_status(context, &current) != LPB_RESULT_OK ||
        current.category == LPB_INSPECTION_FAILURE_NONE) {
        set_inspection_status(context,
            result == LPB_RESULT_INVALID_ARGUMENT ? LPB_INSPECTION_FAILURE_MALFORMED : LPB_INSPECTION_FAILURE_IO,
            LPB_INSPECTION_STAGE_READ);
    }
}

bool sha256_matches_hex(const uint8_t hash[32], const char* expected) noexcept {
    if (!expected) return false;
    for (size_t i = 0; i < 64; ++i) {
        const char c = expected[i];
        if (c == '\0') return false;
        const char want = (i % 2 == 0)
            ? "0123456789ABCDEF"[(hash[i / 2] >> 4) & 0x0F]
            : "0123456789ABCDEF"[hash[i / 2] & 0x0F];
        if (c != want && c != static_cast<char>(std::tolower(static_cast<unsigned char>(want)))) return false;
    }
    return expected[64] == '\0';
}

bool validate_gainmap_binding(lpb_context* context,
    const lpb_source_media_facts* facts) noexcept {
    if (!context || !facts || facts->struct_size < sizeof(lpb_source_media_facts)) {
        if (context) set_error(context, "GainMap binding validation received an incompatible source-facts struct.");
        return false;
    }
    if (facts->auxiliary_count > 8) {
        set_error(context, "Source facts contain more auxiliary items than the ABI capacity.");
        return false;
    }
    for (uint32_t i = 0; i < facts->auxiliary_count; ++i) {
        if (facts->auxiliary_items[i].struct_size < sizeof(lpb_auxiliary_item_facts)) {
            set_error(context, "Source facts contain an auxiliary item with an incompatible struct_size.");
            return false;
        }
    }
    if (!facts->gain_map.is_present) return true;
    if (facts->gain_map.struct_size < sizeof(lpb_gainmap_item_facts) ||
        facts->gain_map.file_range.length == 0 ||
        facts->gain_map.container == LPB_IMAGE_CONTAINER_UNKNOWN ||
        facts->gain_map.representation < LPB_AUX_REPRESENTATION_EMBEDDED ||
        facts->gain_map.representation > LPB_AUX_REPRESENTATION_MATERIALIZED ||
        facts->gain_map.ownership < LPB_AUX_OWNER_PRIMARY ||
        facts->gain_map.ownership > LPB_AUX_OWNER_AUXILIARY ||
        facts->gain_map.auxiliary_index >= facts->auxiliary_count ||
        facts->gain_map.relationship[0] == '\0') {
        set_error(context, "GainMap facts are missing a complete auxiliary identity.");
        return false;
    }
    const int32_t expected_owner_role = facts->gain_map.ownership == LPB_AUX_OWNER_PRIMARY
        ? LPB_ARTIFACT_PRIMARY_IMAGE : LPB_ARTIFACT_AUXILIARY_ITEM;
    if (facts->gain_map.owner_artifact_role != expected_owner_role) {
        set_error(context, "GainMap owner artifact role is inconsistent with ownership.");
        return false;
    }
    const auto& auxiliary = facts->auxiliary_items[facts->gain_map.auxiliary_index];
    const auto same_relationship = [](const char* left, const char* right) noexcept {
        const void* left_end = std::memchr(left, '\0', 64);
        const void* right_end = std::memchr(right, '\0', 64);
        if (!left_end || !right_end) return false;
        const size_t left_length = static_cast<const char*>(left_end) - left;
        const size_t right_length = static_cast<const char*>(right_end) - right;
        return left_length == right_length && std::memcmp(left, right, left_length) == 0;
    };
    if (!auxiliary.is_present ||
        auxiliary.container != facts->gain_map.container ||
        auxiliary.representation != facts->gain_map.representation ||
        auxiliary.ownership != facts->gain_map.ownership ||
        auxiliary.item_id != facts->gain_map.item_id ||
        auxiliary.file_range.offset != facts->gain_map.file_range.offset ||
        auxiliary.file_range.length != facts->gain_map.file_range.length ||
        !same_relationship(auxiliary.relationship, facts->gain_map.relationship)) {
        set_error(context, "GainMap facts are not bound to their referenced auxiliary entry.");
        return false;
    }
    return true;
}
}

extern "C" {

LPB_API const char* LPB_CALL lpb_get_jpeg_backend_version(void)
{
    return jpeg_backend_version();
}

LPB_API const char* LPB_CALL lpb_get_heic_backend_version(void)
{
    return heic_backend_version();
}

LPB_API lpb_result LPB_CALL lpb_inspect_heic_image(
    lpb_context* context,
    const char* input_image_path,
    lpb_heic_image_info* out_info)
{
    lpb_context_operation context_operation(context);
    if (!context_operation.acquired() || !input_image_path || !out_info ||
        out_info->struct_size < sizeof(lpb_heic_image_info)) {
        if (context) set_error(context, "HEIC image inspection received incompatible arguments.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    heic_image_facts facts{};
    const lpb_result result = inspect_heic_file(context, input_image_path, facts);
    if (result != LPB_RESULT_OK) return result;
    out_info->primary_item_id = facts.primary_item_id;
    out_info->width = facts.width;
    out_info->height = facts.height;
    out_info->source_bit_depth = facts.bit_depth;
    out_info->auxiliary_count = static_cast<uint32_t>(facts.auxiliaries.size());
    out_info->nclx_primaries = facts.color.primaries;
    out_info->nclx_transfer = facts.color.transfer;
    out_info->nclx_matrix = facts.color.matrix;
    out_info->has_alpha = facts.has_alpha ? 1 : 0;
    out_info->has_icc = facts.color.has_icc ? 1 : 0;
    out_info->has_nclx = facts.color.has_nclx ? 1 : 0;
    out_info->is_hdr_relevant = facts.hdr_relevant ? 1 : 0;
    return LPB_RESULT_OK;
}

bool read_locked_media_file(lpb_context* context, HANDLE handle, std::vector<uint8_t>& bytes,
    bool& cancelled) noexcept {
    bytes.clear();
    cancelled = false;
    if (handle == INVALID_HANDLE_VALUE) return false;
    LARGE_INTEGER file_size{};
    if (!GetFileSizeEx(handle, &file_size) || file_size.QuadPart < 4 ||
        static_cast<uint64_t>(file_size.QuadPart) > std::numeric_limits<size_t>::max()) return false;
    try {
        bytes.resize(static_cast<size_t>(file_size.QuadPart));
    } catch (...) {
        bytes.clear();
        return false;
    }
    LARGE_INTEGER start{};
    if (!SetFilePointerEx(handle, start, nullptr, FILE_BEGIN)) {
        bytes.clear();
        return false;
    }
    size_t position = 0;
    while (position < bytes.size()) {
        if (lpb_context_check_cancelled(context) == LPB_RESULT_CANCELLED) {
            bytes.clear();
            cancelled = true;
            return false;
        }
        const DWORD request_size = static_cast<DWORD>(std::min<size_t>(
            bytes.size() - position, static_cast<size_t>(std::numeric_limits<DWORD>::max())));
        DWORD read = 0;
        if (!ReadFile(handle, bytes.data() + position, request_size, &read, nullptr) || read == 0) {
            bytes.clear();
            return false;
        }
        position += read;
    }
    return position == bytes.size();
}

static lpb_result inspect_gainmap_metadata_entry(
    lpb_context* context,
    const char* primary_image_path,
    const char* materialized_gainmap_path,
    lpb_gainmap_metadata_v1* out_metadata, uint64_t compound_token)
{
    lpb_context_operation context_operation(context);
    if (!context_operation.acquired() || !primary_image_path || !out_metadata ||
        out_metadata->struct_size < sizeof(lpb_gainmap_metadata_v1) || out_metadata->api_version != 1) {
        if (context) set_error(context, "GainMap metadata v1 inspection received incompatible arguments.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    gainmap_metadata_facts metadata{};
    const lpb_result result = inspect_gainmap_metadata(context, primary_image_path,
        materialized_gainmap_path, metadata, false, compound_token);
    if (result != LPB_RESULT_OK) return result;
    if (compound_token) {
        const auto proof = lpb::media::find_compound_primary(compound_token);
        if (!proof || proof->revoked) return LPB_RESULT_AUTHORITY_VIOLATION;
    }
    if (lpb_context_check_cancelled(context) == LPB_RESULT_CANCELLED) return LPB_RESULT_CANCELLED;
    out_metadata->kind = static_cast<lpb_gainmap_metadata_kind>(metadata.kind);
    if (metadata.kind == gainmap_metadata_kind::iso) {
        std::copy(metadata.iso.gain_map_min.begin(), metadata.iso.gain_map_min.end(), out_metadata->gain_map_min);
        std::copy(metadata.iso.gain_map_max.begin(), metadata.iso.gain_map_max.end(), out_metadata->gain_map_max);
        std::copy(metadata.iso.gamma.begin(), metadata.iso.gamma.end(), out_metadata->gamma);
        std::copy(metadata.iso.offset_sdr.begin(), metadata.iso.offset_sdr.end(), out_metadata->offset_sdr);
        std::copy(metadata.iso.offset_hdr.begin(), metadata.iso.offset_hdr.end(), out_metadata->offset_hdr);
        out_metadata->hdr_capacity_min = metadata.iso.hdr_capacity_min;
        out_metadata->hdr_capacity_max = metadata.iso.hdr_capacity_max;
        out_metadata->base_rendition_is_hdr = metadata.iso.base_rendition_is_hdr ? 1 : 0;
    } else if (metadata.kind == gainmap_metadata_kind::apple) {
        out_metadata->apple_maker_note_33 = metadata.apple_maker_note_33;
        out_metadata->apple_maker_note_48 = metadata.apple_maker_note_48;
    }
    return LPB_RESULT_OK;
}

LPB_API lpb_result LPB_CALL lpb_inspect_gainmap_metadata_v1(lpb_context* context,
    const char* primary,const char* materialized,lpb_gainmap_metadata_v1* output) {
    return inspect_gainmap_metadata_entry(context,primary,materialized,output,0);
}
LPB_API lpb_result LPB_CALL lpb_compound_primary_gainmap_v1(lpb_context* context,uint64_t token,
    const char* primary,const char* materialized,lpb_gainmap_metadata_v1* output) {
    if(!token)return LPB_RESULT_AUTHORITY_VIOLATION;
    return inspect_gainmap_metadata_entry(context,primary,materialized,output,token);
}

LPB_API lpb_result LPB_CALL lpb_decode_heic_primary_image(
    lpb_context* context,
    const char* input_image_path,
    lpb_heic_primary_decode_info* out_info)
{
    lpb_context_operation context_operation(context);
    if (!context_operation.acquired() || !input_image_path || !out_info ||
        out_info->struct_size < sizeof(lpb_heic_primary_decode_info)) {
        if (context) set_error(context, "HEIC primary decode received incompatible arguments.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    pixel_surface pixels{};
    heic_image_facts facts{};
    const lpb_result result = decode_heic_primary_file(context, input_image_path, pixels, &facts);
    if (result != LPB_RESULT_OK) return result;
    out_info->primary_item_id = facts.primary_item_id;
    out_info->width = facts.width;
    out_info->height = facts.height;
    out_info->source_bit_depth = facts.bit_depth;
    out_info->decoded_signal_bit_depth = pixels.signal_bit_depth;
    out_info->decoded_storage_bit_depth = pixels.storage_bit_depth;
    out_info->nclx_primaries = facts.color.primaries;
    out_info->nclx_transfer = facts.color.transfer;
    out_info->nclx_matrix = facts.color.matrix;
    out_info->has_alpha = facts.has_alpha ? 1 : 0;
    out_info->has_icc = facts.color.has_icc ? 1 : 0;
    out_info->has_nclx = facts.color.has_nclx ? 1 : 0;
    out_info->is_hdr_relevant = facts.hdr_relevant ? 1 : 0;
    return LPB_RESULT_OK;
}

LPB_API lpb_result LPB_CALL lpb_decode_heic_auxiliary_image(
    lpb_context* context,
    const char* input_image_path,
    uint32_t auxiliary_item_id,
    lpb_heic_auxiliary_info* out_info)
{
    lpb_context_operation context_operation(context);
    if (!context_operation.acquired() || !input_image_path || auxiliary_item_id == 0 || !out_info ||
        out_info->struct_size < sizeof(lpb_heic_auxiliary_info)) {
        if (context) set_error(context, "HEIC auxiliary decode received incompatible arguments.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    pixel_surface pixels{};
    heic_auxiliary_facts facts{};
    const lpb_result result = decode_heic_auxiliary_file(context, input_image_path, auxiliary_item_id, pixels, &facts);
    if (result != LPB_RESULT_OK) return result;
    out_info->item_id = facts.item_id;
    out_info->width = facts.width;
    out_info->height = facts.height;
    out_info->source_bit_depth = facts.bit_depth;
    out_info->decoded_signal_bit_depth = pixels.signal_bit_depth;
    out_info->decoded_storage_bit_depth = pixels.storage_bit_depth;
    out_info->nclx_primaries = facts.color.primaries;
    out_info->nclx_transfer = facts.color.transfer;
    out_info->nclx_matrix = facts.color.matrix;
    out_info->has_alpha = facts.has_alpha ? 1 : 0;
    out_info->has_icc = facts.color.has_icc ? 1 : 0;
    out_info->has_nclx = facts.color.has_nclx ? 1 : 0;
    out_info->is_hdr_relevant = facts.hdr_relevant ? 1 : 0;
    const size_t type_length = std::min(facts.type.size(), sizeof(out_info->auxiliary_type) - 1);
    if (type_length > 0) std::memcpy(out_info->auxiliary_type, facts.type.data(), type_length);
    out_info->auxiliary_type[type_length] = '\0';
    return LPB_RESULT_OK;
}

LPB_API lpb_result LPB_CALL lpb_encode_heic_primary_and_secondary_jpegs(
    lpb_context* context,
    const char* primary_jpeg_path,
    const char* secondary_jpeg_path,
    const char* output_heic_path,
    int32_t quality,
    lpb_heic_encoded_images_info* out_info)
{
    lpb_context_operation context_operation(context);
    if (!context_operation.acquired() || !primary_jpeg_path || !secondary_jpeg_path || !output_heic_path || !out_info ||
        out_info->struct_size < sizeof(lpb_heic_encoded_images_info)) {
        if (context) set_error(context, "HEIC primary/secondary encode received incompatible arguments.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    jpeg_rgb_image primary_jpeg{};
    jpeg_rgb_image secondary_jpeg{};
    lpb_result result = decode_jpeg_rgb_file(context, primary_jpeg_path, primary_jpeg);
    if (result != LPB_RESULT_OK) return result;
    result = decode_jpeg_rgb_file(context, secondary_jpeg_path, secondary_jpeg);
    if (result != LPB_RESULT_OK) return result;
    pixel_surface primary{};
    primary.width = primary_jpeg.width;
    primary.height = primary_jpeg.height;
    primary.channels = 3;
    primary.signal_bit_depth = 8;
    primary.storage_bit_depth = 8;
    primary.stride = static_cast<uint64_t>(primary.width) * 3;
    primary.color.has_icc = !primary_jpeg.icc_profile.empty();
    primary.color.icc_profile = std::move(primary_jpeg.icc_profile);
    primary.pixels = std::move(primary_jpeg.pixels);
    pixel_surface secondary{};
    secondary.width = secondary_jpeg.width;
    secondary.height = secondary_jpeg.height;
    secondary.channels = 3;
    secondary.signal_bit_depth = 8;
    secondary.storage_bit_depth = 8;
    secondary.stride = static_cast<uint64_t>(secondary.width) * 3;
    secondary.color.has_icc = !secondary_jpeg.icc_profile.empty();
    secondary.color.icc_profile = std::move(secondary_jpeg.icc_profile);
    secondary.pixels = std::move(secondary_jpeg.pixels);
    heic_encoded_image_facts facts{};
    result = encode_heic_primary_and_secondary_file(context, output_heic_path, primary, secondary, quality, facts);
    if (result != LPB_RESULT_OK) return result;
    out_info->primary_item_id = facts.primary_item_id;
    out_info->secondary_item_id = facts.secondary_item_id;
    out_info->primary_width = facts.primary_width;
    out_info->primary_height = facts.primary_height;
    out_info->secondary_width = facts.secondary_width;
    out_info->secondary_height = facts.secondary_height;
    return LPB_RESULT_OK;
}

LPB_API lpb_result LPB_CALL lpb_inspect_media(
    lpb_context* context,
    const char* primary_path,
    const char* secondary_path,
    lpb_source_media_facts* out_facts)
{
    const lpb_result result = inspect_source(context, primary_path, secondary_path, out_facts);
    classify_inspection_failure(context, result);
    return result;
}

LPB_API lpb_result LPB_CALL lpb_inspect_media_with_plan(
    lpb_context* context,
    const char* primary_path,
    const char* secondary_path,
    lpb_source_media_facts* out_facts,
    lpb_extraction_plan** out_plan,
    lpb_confirmed_residue* out_residues,
    size_t residues_capacity,
    size_t* out_residues_count,
    uint64_t* out_plan_generation)
{
    if (out_plan == nullptr || out_residues_count == nullptr || out_plan_generation == nullptr)
    {
        set_error(context, "Output extraction plan, generation, and residue count are required.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    *out_plan = nullptr;
    *out_residues_count = 0;
    *out_plan_generation = 0;

    lpb_context_operation context_operation(context);
    if (!context_operation.acquired())
    {
        set_error(context, "[AuthorityViolation] Native context is being destroyed.");
        return LPB_RESULT_AUTHORITY_VIOLATION;
    }

    std::vector<lpb_confirmed_residue> residues;
    const lpb_result result = inspect_source_with_plan(
        context, primary_path, secondary_path, out_facts, out_plan, &residues,
        out_plan_generation);
    if (result != LPB_RESULT_OK)
    {
        classify_inspection_failure(context, result);
        return result;
    }

    *out_residues_count = residues.size();
    if (residues.size() > residues_capacity)
    {
        set_error(context, "The supplied residues buffer is too small for the issued extraction plan.");
        if (*out_plan != nullptr)
        {
            (void)lpb_release_extraction_plan(context, *out_plan);
            *out_plan = nullptr;
        }
        return LPB_RESULT_BUFFER_TOO_SMALL;
    }
    if (out_residues != nullptr && !residues.empty())
    {
        std::memcpy(out_residues, residues.data(), residues.size() * sizeof(lpb_confirmed_residue));
    }
    classify_inspection_failure(context, LPB_RESULT_OK);
    return LPB_RESULT_OK;
}

LPB_API lpb_result LPB_CALL lpb_inspect_component_with_plan_v1(
    lpb_context* context,
    uint32_t component,
    const char* primary_path,
    const char* secondary_path,
    lpb_source_media_facts* out_facts,
    lpb_extraction_plan** out_plan,
    lpb_confirmed_residue* out_residues,
    size_t residues_capacity,
    size_t* out_residues_count,
    uint64_t* out_plan_generation)
{
    if (component != 1 && component != 2) return LPB_RESULT_INVALID_ARGUMENT;
    if (out_plan == nullptr || out_residues_count == nullptr || out_plan_generation == nullptr)
    {
        set_error(context, "Output extraction plan, generation, and residue count are required.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    *out_plan = nullptr;
    *out_residues_count = 0;
    *out_plan_generation = 0;

    lpb_context_operation context_operation(context);
    if (!context_operation.acquired())
    {
        set_error(context, "[AuthorityViolation] Native context is being destroyed.");
        return LPB_RESULT_AUTHORITY_VIOLATION;
    }

    std::vector<lpb_confirmed_residue> residues;
    const lpb_result result = inspect_source_with_plan(
        context, primary_path, secondary_path, out_facts, out_plan, &residues,
        out_plan_generation, component);
    if (result != LPB_RESULT_OK)
    {
        classify_inspection_failure(context, result);
        return result;
    }

    *out_residues_count = residues.size();
    if (residues.size() > residues_capacity)
    {
        set_error(context, "The supplied residues buffer is too small for the issued extraction plan.");
        if (*out_plan != nullptr)
        {
            (void)lpb_release_extraction_plan(context, *out_plan);
            *out_plan = nullptr;
        }
        return LPB_RESULT_BUFFER_TOO_SMALL;
    }
    if (out_residues != nullptr && !residues.empty())
    {
        std::memcpy(out_residues, residues.data(), residues.size() * sizeof(lpb_confirmed_residue));
    }
    classify_inspection_failure(context, LPB_RESULT_OK);
    return LPB_RESULT_OK;
}

LPB_API lpb_result LPB_CALL lpb_claim_extraction_plan(
    lpb_context* context,
    lpb_extraction_plan* plan,
    uint64_t generation)
{
    lpb_context_operation context_operation(context);
    if (!context_operation.acquired() || plan == nullptr || generation == 0)
    {
        set_error(context, "[AuthorityViolation] Context, plan, and generation are required to claim an extraction plan.");
        return LPB_RESULT_AUTHORITY_VIOLATION;
    }

    try
    {
        const uint64_t token = plan_token_from_handle(plan);
        std::scoped_lock lock(context->plan_mutex);
        lpb_extraction_plan_record* record = find_plan_locked(context, token);
        if (record == nullptr || record->owner_context != context)
        {
            set_error(context, "[AuthorityViolation] Extraction plan token is not owned by this Native context.");
            return LPB_RESULT_AUTHORITY_VIOLATION;
        }
        if (record->generation != generation || record->abi_version != LPB_NATIVE_ABI_VERSION ||
            record->plan_version != 1 || record->generation == 0)
        {
            set_error(context, "[AuthorityViolation] Extraction plan generation or metadata does not match the issued authority.");
            return LPB_RESULT_AUTHORITY_VIOLATION;
        }
        if (record->state != lpb_plan_state::Issued || record->native_call_active)
        {
            set_error(context, "[PlanReplayed] Extraction plan is already claimed, released, or consumed.");
            return LPB_RESULT_PLAN_REPLAYED;
        }
        record->state = lpb_plan_state::Claimed;
        record->managed_claim_active = true;
#if defined(LPB_NATIVE_TEST_HARNESS)
        ++context->test_claimed;
#endif
        return LPB_RESULT_OK;
    }
    catch (...)
    {
        set_error(context, "[InternalError] Failed to claim the extraction authority plan.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
}

LPB_API lpb_result LPB_CALL lpb_finish_extraction_plan(
    lpb_context* context,
    lpb_extraction_plan* plan,
    uint64_t generation)
{
    lpb_context_operation context_operation(context);
    if (!context_operation.acquired() || plan == nullptr || generation == 0)
    {
        set_error(context, "[AuthorityViolation] Context, plan, and generation are required to finish an extraction plan.");
        return LPB_RESULT_AUTHORITY_VIOLATION;
    }

    try
    {
        const uint64_t token = plan_token_from_handle(plan);
        std::scoped_lock lock(context->plan_mutex);
        lpb_extraction_plan_record* record = find_plan_locked(context, token);
        if (record == nullptr || record->owner_context != context)
        {
            set_error(context, "[AuthorityViolation] Extraction plan token is not owned by this Native context.");
            return LPB_RESULT_AUTHORITY_VIOLATION;
        }
        if (record->generation != generation)
        {
            set_error(context, "[AuthorityViolation] Extraction plan generation does not match the issued authority.");
            return LPB_RESULT_AUTHORITY_VIOLATION;
        }
        if (record->native_call_active)
        {
            set_error(context, "[PlanReplayed] Cannot finish an extraction plan while its native operation is active.");
            return LPB_RESULT_PLAN_REPLAYED;
        }
        record->managed_claim_active = false;
        if (record->state == lpb_plan_state::Claimed || record->state == lpb_plan_state::ReleaseRequested)
        {
            const bool release_requested = record->state == lpb_plan_state::ReleaseRequested;
            record->state = release_requested ? lpb_plan_state::Released : lpb_plan_state::Consumed;
#if defined(LPB_NATIVE_TEST_HARNESS)
            if (release_requested)
            {
                ++context->test_released;
            }
            else
            {
                ++context->test_consumed;
            }
#endif
        }
        return LPB_RESULT_OK;
    }
    catch (...)
    {
        set_error(context, "[InternalError] Failed to finish the extraction authority plan.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
}

LPB_API lpb_result LPB_CALL lpb_release_extraction_plan(
    lpb_context* context,
    lpb_extraction_plan* plan)
{
    if (context == nullptr || plan == nullptr)
    {
        set_error(context, "Context and extraction plan are required.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    lpb_context_operation context_operation(context);
    if (!context_operation.acquired())
    {
        set_error(context, "[AuthorityViolation] Native context is being destroyed.");
        return LPB_RESULT_AUTHORITY_VIOLATION;
    }

    try
    {
        const uint64_t token = plan_token_from_handle(plan);
        std::scoped_lock lock(context->plan_mutex);
        lpb_extraction_plan_record* record = find_plan_locked(context, token);
        if (record == nullptr || record->owner_context != context)
        {
            set_error(context, "[AuthorityViolation] Extraction plan token is not owned by this Native context.");
            return LPB_RESULT_AUTHORITY_VIOLATION;
        }
        if (record->state == lpb_plan_state::Issued)
        {
            close_published_artifact_handles(*record);
            record->state = lpb_plan_state::Released;
#if defined(LPB_NATIVE_TEST_HARNESS)
            ++context->test_released;
#endif
        }
        else if (record->state == lpb_plan_state::Claimed)
        {
            record->state = (record->managed_claim_active || record->native_call_active)
                ? lpb_plan_state::ReleaseRequested
                : lpb_plan_state::Released;
        }
        else if (record->state == lpb_plan_state::Consumed)
        {
            close_published_artifact_handles(*record);
            record->state = lpb_plan_state::Released;
#if defined(LPB_NATIVE_TEST_HARNESS)
            ++context->test_released;
#endif
        }
        // ReleaseRequested and Released are idempotent.  A native call that
        // is still active retains the record until its operation lease exits.
        return LPB_RESULT_OK;
    }
    catch (...)
    {
        set_error(context, "[InternalError] Failed to release the extraction authority plan.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
}

LPB_API lpb_result LPB_CALL lpb_inspect_media_with_residues(
    lpb_context* context,
    const char* primary_path,
    const char* secondary_path,
    lpb_source_media_facts* out_facts,
    lpb_confirmed_residue* out_residues,
    size_t residues_capacity,
    size_t* out_residues_count)
{
    std::vector<lpb_confirmed_residue> residues;
    lpb_result res = inspect_source(context, primary_path, secondary_path, out_facts, &residues);
    if (res != LPB_RESULT_OK) { classify_inspection_failure(context, res); return res; }

    if (residues.size() > residues_capacity) {
        if (out_residues_count) *out_residues_count = residues.size();
        set_error(context, "The supplied residues buffer is too small.");
        classify_inspection_failure(context, LPB_RESULT_BUFFER_TOO_SMALL);
        return LPB_RESULT_BUFFER_TOO_SMALL;
    }

    if (out_residues && residues_capacity > 0) {
        for (size_t i = 0; i < residues.size(); ++i) {
            out_residues[i] = residues[i];
        }
    }
    if (out_residues_count) *out_residues_count = residues.size();
    classify_inspection_failure(context, LPB_RESULT_OK);
    return LPB_RESULT_OK;
}

LPB_API lpb_result LPB_CALL lpb_extract_media(
    lpb_context* context,
    const char* primary_path,
    const char* secondary_path,
    const lpb_source_media_facts* facts,
    const char* output_image_path,
    const char* output_video_path,
    const char* output_gainmap_path)
{
    (void)primary_path;
    (void)secondary_path;
    (void)facts;
    (void)output_image_path;
    (void)output_video_path;
    (void)output_gainmap_path;
    lpb_context_operation context_operation(context);
    if (context != nullptr && !context_operation.acquired())
    {
        return LPB_RESULT_AUTHORITY_VIOLATION;
    }
    set_error(context, "[AuthorityViolation] Raw facts-based extraction is disabled; use an Inspector-issued extraction plan.");
    return LPB_RESULT_AUTHORITY_VIOLATION;
}

#if defined(LPB_NATIVE_TEST_HARNESS)
LPB_API lpb_result LPB_CALL lpb_test_extract_media_from_facts(
    lpb_context* context,
    const char* primary_path,
    const char* secondary_path,
    const lpb_source_media_facts* facts,
    const char* output_image_path,
    const char* output_video_path,
    const char* output_gainmap_path)
{
    lpb_context_operation context_operation(context);
    if (!context_operation.acquired())
    {
        set_error(context, "[AuthorityViolation] Native context is unavailable for the test harness extraction.");
        return LPB_RESULT_AUTHORITY_VIOLATION;
    }
    if (!validate_gainmap_binding(context, facts)) return LPB_RESULT_INVALID_ARGUMENT;
    return extract_source_internal(
        context, primary_path, secondary_path, facts,
        output_image_path, output_video_path, output_gainmap_path, nullptr, 0);
}

LPB_API lpb_result LPB_CALL lpb_test_extract_media_from_facts_outputs(
    lpb_context* context,
    const char* primary_path,
    const char* secondary_path,
    const lpb_source_media_facts* facts,
    const char* output_image_path,
    const char* output_video_path,
    const char* output_gainmap_path,
    const lpb_extraction_output* auxiliary_outputs,
    size_t auxiliary_output_count)
{
    lpb_context_operation context_operation(context);
    if (!context_operation.acquired())
    {
        set_error(context, "[AuthorityViolation] Native context is unavailable for the test harness extraction.");
        return LPB_RESULT_AUTHORITY_VIOLATION;
    }
    if (!validate_gainmap_binding(context, facts)) return LPB_RESULT_INVALID_ARGUMENT;
    return extract_source_internal(
        context, primary_path, secondary_path, facts,
        output_image_path, output_video_path, output_gainmap_path,
        nullptr, nullptr, auxiliary_outputs, auxiliary_output_count);
}

/* Test-harness-only introspection used to prove that the public token is not
   the address of the authoritative registry record.  This symbol is absent
   from every production configuration. */
LPB_API uintptr_t LPB_CALL lpb_test_get_extraction_plan_record_address(
    lpb_context* context,
    lpb_extraction_plan* plan)
{
    lpb_context_operation context_operation(context);
    if (!context_operation.acquired() || plan == nullptr)
    {
        return 0;
    }
    std::scoped_lock lock(context->plan_mutex);
    lpb_extraction_plan_record* record = find_plan_locked(context, plan_token_from_handle(plan));
    return record == nullptr || record->owner_context != context
        ? 0
        : reinterpret_cast<uintptr_t>(record);
}

LPB_API uint64_t LPB_CALL lpb_test_get_context_id(lpb_context* context)
{
    lpb_context_operation context_operation(context);
    return context_operation.acquired() ? test_context_id(context) : 0;
}

LPB_API lpb_result LPB_CALL lpb_test_get_plan_accounting(
    lpb_context* context,
    lpb_test_plan_accounting* out_accounting)
{
    if (out_accounting == nullptr)
    {
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    *out_accounting = {};

    lpb_context_operation context_operation(context);
    if (!context_operation.acquired())
    {
        return LPB_RESULT_AUTHORITY_VIOLATION;
    }
    return test_get_plan_accounting(context, *out_accounting)
        ? LPB_RESULT_OK
        : LPB_RESULT_INTERNAL_ERROR;
}

LPB_API lpb_result LPB_CALL lpb_test_get_destroyed_plan_accounting(
    uint64_t context_id,
    lpb_test_plan_accounting* out_accounting)
{
    if (out_accounting == nullptr)
    {
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    *out_accounting = {};
    return test_get_destroyed_plan_accounting(context_id, *out_accounting)
        ? LPB_RESULT_OK
        : LPB_RESULT_AUTHORITY_VIOLATION;
}

LPB_API lpb_result LPB_CALL lpb_test_probe_destroyed_plan(
    uint64_t context_id,
    uint64_t plan_token)
{
    return test_probe_destroyed_plan(context_id, plan_token);
}
#endif

LPB_API lpb_result LPB_CALL lpb_extract_media_with_plan(
    lpb_context* context,
    lpb_extraction_plan* plan,
    const char* primary_path,
    const char* secondary_path,
    const char* output_image_path,
    const char* output_video_path,
    const char* output_gainmap_path)
{
    return extract_source_with_plan(
        context, plan, primary_path, secondary_path,
        output_image_path, output_video_path, output_gainmap_path,
        nullptr, nullptr, 0);
}

LPB_API lpb_result LPB_CALL lpb_extract_media_with_plan_outputs(
    lpb_context* context,
    lpb_extraction_plan* plan,
    const char* primary_path,
    const char* secondary_path,
    const char* output_image_path,
    const char* output_video_path,
    const char* output_gainmap_path,
    const lpb_extraction_output* auxiliary_outputs,
    size_t auxiliary_output_count)
{
    return extract_source_with_plan(
        context, plan, primary_path, secondary_path,
        output_image_path, output_video_path, output_gainmap_path,
        nullptr, auxiliary_outputs, auxiliary_output_count);
}

LPB_API lpb_result LPB_CALL lpb_extract_media_with_plan_outputs_v2(
    lpb_context* context,
    lpb_extraction_plan* plan,
    const char* primary_path,
    const char* secondary_path,
    const char* output_image_path,
    const char* output_video_path,
    const char* output_gainmap_path,
    const char* cleanup_source_path,
    const lpb_extraction_output* auxiliary_outputs,
    size_t auxiliary_output_count)
{

    return extract_source_with_plan(
        context, plan, primary_path, secondary_path,
        output_image_path, output_video_path, output_gainmap_path,
        cleanup_source_path, auxiliary_outputs, auxiliary_output_count);
}

LPB_API lpb_result LPB_CALL lpb_extract_media_with_plan_outputs_v3(
    lpb_context* context,lpb_extraction_plan* plan,const char* primary_path,const char* secondary_path,
    const char* output_image_path,const char* output_video_path,const char* output_gainmap_path,
    const char* cleanup_source_path,const lpb_extraction_output* auxiliary_outputs,size_t auxiliary_output_count,
    const lpb_carrier_extraction_output_v1* carrier_outputs,size_t carrier_output_count)
{
    return extract_source_with_plan(context,plan,primary_path,secondary_path,output_image_path,
        output_video_path,output_gainmap_path,cleanup_source_path,auxiliary_outputs,auxiliary_output_count,
        carrier_outputs,carrier_output_count);
}

LPB_API lpb_result LPB_CALL lpb_rollback_extraction_outputs(
    lpb_context* context,
    lpb_extraction_plan* plan,
    uint64_t generation)
{
    return rollback_extraction_outputs_with_plan(context, plan, generation);
}

LPB_API lpb_result LPB_CALL lpb_verify_extraction_outputs(
    lpb_context* context,
    lpb_extraction_plan* plan,
    uint64_t generation)
{
    return verify_extraction_outputs_with_plan(context, plan, generation);
}

LPB_API lpb_result LPB_CALL lpb_commit_extraction_outputs(
    lpb_context* context,
    lpb_extraction_plan* plan,
    uint64_t generation)
{
    return commit_extraction_outputs_with_plan(context, plan, generation);
}

#if defined(LPB_NATIVE_TEST_HARNESS)
LPB_API lpb_result LPB_CALL lpb_test_set_cleaner_publish_fault(
    lpb_context* context,
    int32_t swap_temp_source_before_publish,
    int32_t target_artifact_role)
{
    if (!context) return LPB_RESULT_INVALID_ARGUMENT;
    context->cleaner_hook.swap_temp_source_before_publish = swap_temp_source_before_publish;
    context->cleaner_hook.target_artifact_role = target_artifact_role;
    context->cleaner_hook.last_triggered_artifact_role = LPB_CLEANER_TEST_HOOK_TARGET_ANY;
    context->cleaner_hook.trigger_count = 0;
    return LPB_RESULT_OK;
}

/* Harness-only proof of where the one-shot publish race seam actually fired:
 * returns the artifact role that consumed it and how many times it fired
 * (-1 / LPB_CLEANER_TEST_HOOK_TARGET_ANY when it never fired).  Tests assert
 * these values so a test whose name claims one sink cannot silently exercise
 * another. */
LPB_API lpb_result LPB_CALL lpb_test_get_cleaner_publish_fault(
    lpb_context* context,
    int32_t* out_last_triggered_artifact_role,
    int32_t* out_trigger_count)
{
    if (!context) return LPB_RESULT_INVALID_ARGUMENT;
    if (out_last_triggered_artifact_role)
        *out_last_triggered_artifact_role = context->cleaner_hook.last_triggered_artifact_role;
    if (out_trigger_count)
        *out_trigger_count = context->cleaner_hook.trigger_count;
    return LPB_RESULT_OK;
}

LPB_API lpb_result LPB_CALL lpb_test_set_extractor_fault(
    lpb_context* context,
    lpb_extractor_fault fault,
    int32_t target_artifact,
    uint64_t trigger_after_bytes,
    lpb_extractor_step_callback callback,
    void* user_data)
{
    if (!context) return LPB_RESULT_INVALID_ARGUMENT;
    context->extractor_hook.fault = fault;

    context->extractor_hook.target_artifact = target_artifact;
    context->extractor_hook.trigger_after_bytes = trigger_after_bytes;
    context->extractor_hook.step_callback = callback;
    context->extractor_hook.callback_user_data = user_data;
    return LPB_RESULT_OK;
}

LPB_API lpb_result LPB_CALL lpb_test_set_cancel_callback(
    lpb_context* context,
    lpb_cancel_callback callback,
    void* user_data)
{
    if (!context) return LPB_RESULT_INVALID_ARGUMENT;
    context->cancel_callback = callback;
    context->user_data = user_data;
    return LPB_RESULT_OK;
}

LPB_API lpb_result LPB_CALL lpb_test_set_cleaner_snapshot_hook(
    lpb_context* context,
    lpb_cleaner_snapshot_callback callback,
    void* user_data)
{
    if (!context) return LPB_RESULT_INVALID_ARGUMENT;
    context->cleaner_post_snapshot_callback = callback;
    context->cleaner_callback_user_data = user_data;
    return LPB_RESULT_OK;
}

LPB_API lpb_result LPB_CALL lpb_test_sha256_buffer(
    const uint8_t* data,
    size_t length,
    uint8_t out_hash[32])
{
    if (!out_hash || (!data && length > 0)) return LPB_RESULT_INVALID_ARGUMENT;
    lpb::crypto::sha256_buffer(data, length, out_hash);
    return LPB_RESULT_OK;
}

LPB_API lpb_result LPB_CALL lpb_test_sha256_file(
    void* file_handle,
    uint8_t out_hash[32])
{
    if (!file_handle || file_handle == INVALID_HANDLE_VALUE || !out_hash) return LPB_RESULT_INVALID_ARGUMENT;
    if (!lpb::crypto::sha256_file(static_cast<HANDLE>(file_handle), out_hash)) {
        return LPB_RESULT_INTERNAL_ERROR;
    }
    return LPB_RESULT_OK;
}

LPB_API lpb_result LPB_CALL lpb_test_issue_cleanup_plan_from_facts(
    lpb_context* context,
    const lpb_source_media_facts* facts,
    const lpb_confirmed_residue* residues,
    size_t residue_count,
    const lpb_test_cleanup_artifact_spec* artifacts,
    size_t artifact_count,
    lpb_cleanup_plan** out_plan,
    uint64_t* out_generation)
{
    if (out_plan) *out_plan = nullptr;
    if (out_generation) *out_generation = 0;
    if (context == nullptr || facts == nullptr ||
        facts->struct_size < sizeof(lpb_source_media_facts) ||
        out_plan == nullptr || out_generation == nullptr)
    {
        set_error(context, "[AuthorityViolation] Test cleanup-plan issuance requires a context, facts, and output pointers.");
        return LPB_RESULT_AUTHORITY_VIOLATION;
    }
    if (artifact_count > 0 && artifacts == nullptr)
    {
        set_error(context, "[AuthorityViolation] Test cleanup-plan artifact specs are required when artifact_count > 0.");
        return LPB_RESULT_AUTHORITY_VIOLATION;
    }
    if (residue_count > 0 && residues == nullptr)
    {
        set_error(context, "[AuthorityViolation] Test cleanup-plan residues are required when residue_count > 0.");
        return LPB_RESULT_AUTHORITY_VIOLATION;
    }

    lpb_context_operation context_operation(context);
    if (!context_operation.acquired())
    {
        set_error(context, "[AuthorityViolation] Native context is being destroyed.");
        return LPB_RESULT_AUTHORITY_VIOLATION;
    }

    try
    {
        uint64_t token = 0;
        if (!generate_cleanup_plan_token(context, token))
        {
            set_error(context, "[InternalError] Failed to allocate a cleanup-plan token.");
            return LPB_RESULT_INTERNAL_ERROR;
        }

        lpb_cleanup_plan_record record{};
        record.owner_context = context;
        record.abi_version = LPB_NATIVE_ABI_VERSION;
        record.plan_version = 1;
        record.token = token;
        record.generation = context->next_cleanup_generation++;
        if (record.generation == 0)
        {
            record.generation = context->next_cleanup_generation++;
        }
        record.facts = *facts;
        if (residue_count > 0)
        {
            record.confirmed_residues.assign(residues, residues + residue_count);
        }
        for (size_t i = 0; i < artifact_count; ++i)
        {
            const lpb_test_cleanup_artifact_spec& spec = artifacts[i];
            if (spec.path == nullptr || spec.path[0] == '\0')
            {
                set_error(context, "[AuthorityViolation] Test cleanup-plan artifact spec has an empty path.");
                return LPB_RESULT_AUTHORITY_VIOLATION;
            }
            lpb_published_artifact_record artifact{};
            artifact.artifact_role = spec.artifact_role;
            artifact.auxiliary_index = spec.auxiliary_index;
            lpb_file_identity identity{};
            std::wstring final_path;
            if (!capture_file_identity(spec.path, identity, final_path))
            {
                set_error(context, "[AuthorityViolation] Test cleanup-plan artifact path could not be captured into a filesystem identity.");
                return LPB_RESULT_AUTHORITY_VIOLATION;
            }
            artifact.identity = identity;
            artifact.final_path = final_path;
            artifact.byte_length = identity.file_size;
            // Content evidence captured from the exact object; read the same
            // way the plan-authorized cleaner will read it back.
            HANDLE handle = CreateFileW(
                final_path.c_str(),
                GENERIC_READ,
                FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                nullptr,
                OPEN_EXISTING,
                FILE_ATTRIBUTE_NORMAL,
                nullptr);
            if (handle == INVALID_HANDLE_VALUE)
            {
                set_error(context, "[AuthorityViolation] Test cleanup-plan artifact could not be opened for hashing.");
                return LPB_RESULT_AUTHORITY_VIOLATION;
            }
            uint8_t hash[32]{};
            const bool ok = lpb::crypto::sha256_file(handle, hash);
            CloseHandle(handle);
            if (!ok)
            {
                set_error(context, "[AuthorityViolation] Test cleanup-plan artifact could not be hashed.");
                return LPB_RESULT_AUTHORITY_VIOLATION;
            }
            std::copy(std::begin(hash), std::end(hash), artifact.sha256.begin());
            record.artifacts.push_back(std::move(artifact));
        }

        std::scoped_lock lock(context->plan_mutex);
        context->cleanup_plans.push_back(std::move(record));
        ++context->test_cleanup_issued;
        *out_plan = cleanup_plan_handle_from_token(token);
        *out_generation = context->cleanup_plans.back().generation;
        return LPB_RESULT_OK;
    }
    catch (...)
    {
        set_error(context, "[InternalError] Failed to issue the test cleanup authority plan.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
}

LPB_API uintptr_t LPB_CALL lpb_test_get_cleanup_plan_record_address(
    lpb_context* context,
    lpb_cleanup_plan* plan)
{
    if (context == nullptr || plan == nullptr) return 0;
    try
    {
        const uint64_t token = cleanup_plan_token_from_handle(plan);
        std::scoped_lock lock(context->plan_mutex);
        lpb_cleanup_plan_record* record = find_cleanup_plan_locked(context, token);
        if (record == nullptr || record->owner_context != context) return 0;
        return reinterpret_cast<uintptr_t>(record);
    }
    catch (...)
    {
        return 0;
    }
}

LPB_API lpb_result LPB_CALL lpb_test_get_cleanup_plan_accounting(
    lpb_context* context,
    lpb_test_plan_accounting* out_accounting)
{
    if (out_accounting == nullptr) return LPB_RESULT_INVALID_ARGUMENT;
    if (context == nullptr || !test_get_cleanup_plan_accounting(context, *out_accounting))
    {
        return LPB_RESULT_INTERNAL_ERROR;
    }
    return LPB_RESULT_OK;
}
#endif

LPB_API size_t LPB_CALL lpb_clean_get_staged_outputs(
    lpb_context* context,
    lpb_clean_staged_output_record* out_records,
    size_t capacity)
{
    return get_cleaner_staged_outputs(context, out_records, capacity);
}

LPB_API lpb_result LPB_CALL lpb_clean_source_protocol_with_plan(
    lpb_context* context,
    const lpb_source_media_facts* facts,
    const lpb_cleanup_action* actions,
    size_t action_count,
    const lpb_cleanup_artifact_binding* targets,
    size_t target_count,
    const char* input_image_path,
    const char* input_video_path,
    const char* output_image_path,
    const char* output_video_path,
    lpb_removed_protocol_fact* out_facts,
    size_t facts_capacity,
    size_t* out_facts_count)
{
    (void)facts; (void)actions; (void)action_count; (void)targets; (void)target_count;
    (void)input_image_path; (void)input_video_path;
    (void)output_image_path; (void)output_video_path;
    (void)out_facts; (void)facts_capacity;
    if (out_facts_count) *out_facts_count = 0;
    set_error(context,
        "[AuthorityViolation] DTO cleanup entry points carry no destructive authority; "
        "issue a Native cleanup plan (lpb_issue_cleanup_plan) and call "
        "lpb_clean_source_protocol_with_cleanup_plan instead.");
    return LPB_RESULT_AUTHORITY_VIOLATION;
}

LPB_API lpb_result LPB_CALL lpb_clean_source_protocol_with_plan_and_cleanup_source(
    lpb_context* context,
    const lpb_source_media_facts* facts,
    const lpb_cleanup_action* actions,
    size_t action_count,
    const lpb_cleanup_artifact_binding* targets,
    size_t target_count,
    const char* input_image_path,
    const char* input_video_path,
    const char* cleanup_source_path,
    const lpb_cleanup_artifact_binding* cleanup_source_target,
    const char* output_image_path,
    const char* output_video_path,
    lpb_removed_protocol_fact* out_facts,
    size_t facts_capacity,
    size_t* out_facts_count)
{
    (void)facts; (void)actions; (void)action_count; (void)targets; (void)target_count;
    (void)input_image_path; (void)input_video_path; (void)cleanup_source_path;
    (void)cleanup_source_target; (void)output_image_path; (void)output_video_path;
    (void)out_facts; (void)facts_capacity;
    if (out_facts_count) *out_facts_count = 0;
    set_error(context,
        "[AuthorityViolation] DTO cleanup entry points carry no destructive authority; "
        "issue a Native cleanup plan (lpb_issue_cleanup_plan) and call "
        "lpb_clean_source_protocol_with_cleanup_plan instead.");
    return LPB_RESULT_AUTHORITY_VIOLATION;
}

LPB_API lpb_result LPB_CALL lpb_issue_cleanup_plan(
    lpb_context* context,
    lpb_extraction_plan* plan,
    uint64_t generation,
    lpb_cleanup_plan** out_plan,
    uint64_t* out_generation)
{
    if (out_plan == nullptr || out_generation == nullptr)
    {
        set_error(context, "Output cleanup plan and generation are required.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    *out_plan = nullptr;
    *out_generation = 0;

    lpb_context_operation context_operation(context);
    if (!context_operation.acquired() || plan == nullptr || generation == 0)
    {
        set_error(context, "[AuthorityViolation] Context, extraction plan, and generation are required to issue a cleanup plan.");
        return LPB_RESULT_AUTHORITY_VIOLATION;
    }

    try
    {
        const uint64_t extraction_token = plan_token_from_handle(plan);
        std::scoped_lock lock(context->plan_mutex);
        lpb_extraction_plan_record* extraction = find_plan_locked(context, extraction_token);
        if (extraction == nullptr || extraction->owner_context != context)
        {
            set_error(context, "[AuthorityViolation] Cleanup authority must be issued from an extraction plan owned by this Native context.");
            return LPB_RESULT_AUTHORITY_VIOLATION;
        }
        if (extraction->generation != generation ||
            extraction->abi_version != LPB_NATIVE_ABI_VERSION ||
            extraction->plan_version != 1)
        {
            set_error(context, "[AuthorityViolation] Extraction plan generation or metadata does not match the issued authority.");
            return LPB_RESULT_AUTHORITY_VIOLATION;
        }
        if (!extraction->extraction_succeeded || extraction->rollback_completed ||
            extraction->committed || extraction->cleanup_authority_issued)
        {
            set_error(context, "[PlanReplayed] Extraction outputs are unavailable or already committed to a cleanup authority.");
            return LPB_RESULT_PLAN_REPLAYED;
        }
        if (extraction->published_artifacts.empty())
        {
            set_error(context, "[AuthorityViolation] The extraction plan has no Native-published artifacts to authorize cleanup on.");
            return LPB_RESULT_AUTHORITY_VIOLATION;
        }
        if (extraction->native_call_active)
        {
            set_error(context, "[PlanReplayed] Cannot issue a cleanup plan while an extraction native operation is still active.");
            return LPB_RESULT_PLAN_REPLAYED;
        }

        uint64_t token = 0;
        if (!generate_cleanup_plan_token_unlocked(context, token))
        {
            set_error(context, "[InternalError] Failed to allocate a cleanup-plan token.");
            return LPB_RESULT_INTERNAL_ERROR;
        }

        lpb_cleanup_plan_record record{};
        record.owner_context = context;
        record.abi_version = LPB_NATIVE_ABI_VERSION;
        record.plan_version = 1;
        record.token = token;
        record.generation = context->next_cleanup_generation++;
        if (record.generation == 0)
        {
            record.generation = context->next_cleanup_generation++;
        }
        record.facts = extraction->facts;
        record.confirmed_residues = extraction->confirmed_residues;
        record.artifacts = extraction->published_artifacts;
        // The cleanup chain revalidates objects by path + captured identity at
        // clean time; it never reuses the extraction transaction handles.
        for (auto& artifact : record.artifacts)
        {
            artifact.rollback_handle = nullptr;
        }
        // Hand the artifacts over to the cleanup chain: the extraction record
        // can no longer roll them back.
        context->cleanup_plans.push_back(std::move(record));
        // Transfer authority only after the potentially throwing insertion.
        // On allocation failure the extraction record must retain rollback.
        extraction->cleanup_authority_issued = true;
#if defined(LPB_NATIVE_TEST_HARNESS)
        ++context->test_cleanup_issued;
#endif
        *out_plan = cleanup_plan_handle_from_token(record.token);
        *out_generation = record.generation;
        return LPB_RESULT_OK;
    }
    catch (...)
    {
        set_error(context, "[InternalError] Failed to issue the cleanup authority plan.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
}

LPB_API lpb_result LPB_CALL lpb_claim_cleanup_plan(
    lpb_context* context,
    lpb_cleanup_plan* plan,
    uint64_t generation)
{
    lpb_context_operation context_operation(context);
    if (!context_operation.acquired() || plan == nullptr || generation == 0)
    {
        set_error(context, "[AuthorityViolation] Context, cleanup plan, and generation are required to claim a cleanup plan.");
        return LPB_RESULT_AUTHORITY_VIOLATION;
    }

    try
    {
        const uint64_t token = cleanup_plan_token_from_handle(plan);
        std::scoped_lock lock(context->plan_mutex);
        lpb_cleanup_plan_record* record = find_cleanup_plan_locked(context, token);
        if (record == nullptr || record->owner_context != context)
        {
            set_error(context, "[AuthorityViolation] Cleanup plan token is not owned by this Native context.");
            return LPB_RESULT_AUTHORITY_VIOLATION;
        }
        if (record->generation != generation ||
            record->abi_version != LPB_NATIVE_ABI_VERSION ||
            record->plan_version != 1)
        {
            set_error(context, "[AuthorityViolation] Cleanup plan generation or metadata does not match the issued authority.");
            return LPB_RESULT_AUTHORITY_VIOLATION;
        }
        if (record->state != lpb_plan_state::Issued || record->native_call_active)
        {
            set_error(context, "[PlanReplayed] Cleanup plan is already claimed, released, or consumed.");
            return LPB_RESULT_PLAN_REPLAYED;
        }
        record->state = lpb_plan_state::Claimed;
        record->managed_claim_active = true;
#if defined(LPB_NATIVE_TEST_HARNESS)
        ++context->test_cleanup_claimed;
#endif
        return LPB_RESULT_OK;
    }
    catch (...)
    {
        set_error(context, "[InternalError] Failed to claim the cleanup authority plan.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
}

LPB_API lpb_result LPB_CALL lpb_finish_cleanup_plan(
    lpb_context* context,
    lpb_cleanup_plan* plan,
    uint64_t generation)
{
    lpb_context_operation context_operation(context);
    if (!context_operation.acquired() || plan == nullptr || generation == 0)
    {
        set_error(context, "[AuthorityViolation] Context, cleanup plan, and generation are required to finish a cleanup plan.");
        return LPB_RESULT_AUTHORITY_VIOLATION;
    }

    try
    {
        const uint64_t token = cleanup_plan_token_from_handle(plan);
        std::scoped_lock lock(context->plan_mutex);
        lpb_cleanup_plan_record* record = find_cleanup_plan_locked(context, token);
        if (record == nullptr || record->owner_context != context)
        {
            set_error(context, "[AuthorityViolation] Cleanup plan token is not owned by this Native context.");
            return LPB_RESULT_AUTHORITY_VIOLATION;
        }
        if (record->generation != generation ||
            record->abi_version != LPB_NATIVE_ABI_VERSION ||
            record->plan_version != 1)
        {
            set_error(context, "[AuthorityViolation] Cleanup plan generation or metadata does not match the issued authority.");
            return LPB_RESULT_AUTHORITY_VIOLATION;
        }
        if (record->native_call_active)
        {
            set_error(context, "[PlanReplayed] Cleanup plan is still in use by an active native operation.");
            return LPB_RESULT_PLAN_REPLAYED;
        }
        record->managed_claim_active = false;
        if (record->state == lpb_plan_state::Claimed)
        {
            record->state = lpb_plan_state::Consumed;
#if defined(LPB_NATIVE_TEST_HARNESS)
            ++context->test_cleanup_consumed;
#endif
        }
        else if (record->state == lpb_plan_state::ReleaseRequested)
        {
            record->state = lpb_plan_state::Released;
#if defined(LPB_NATIVE_TEST_HARNESS)
            ++context->test_cleanup_released;
#endif
        }
        else if (record->state != lpb_plan_state::Consumed &&
                 record->state != lpb_plan_state::Released)
        {
            set_error(context, "[PlanReplayed] Cleanup plan is not in a finishable state.");
            return LPB_RESULT_PLAN_REPLAYED;
        }
        return LPB_RESULT_OK;
    }
    catch (...)
    {
        set_error(context, "[InternalError] Failed to finish the cleanup authority plan.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
}

LPB_API lpb_result LPB_CALL lpb_release_cleanup_plan(
    lpb_context* context,
    lpb_cleanup_plan* plan)
{
    if (context == nullptr || plan == nullptr)
    {
        set_error(context, "Context and cleanup plan are required to release a cleanup plan.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    lpb_context_operation context_operation(context);
    if (!context_operation.acquired())
    {
        set_error(context, "[AuthorityViolation] Native context is being destroyed.");
        return LPB_RESULT_AUTHORITY_VIOLATION;
    }

    try
    {
        const uint64_t token = cleanup_plan_token_from_handle(plan);
        std::scoped_lock lock(context->plan_mutex);
        lpb_cleanup_plan_record* record = find_cleanup_plan_locked(context, token);
        if (record == nullptr || record->owner_context != context)
        {
            set_error(context, "[AuthorityViolation] Cleanup plan token is not owned by this Native context.");
            return LPB_RESULT_AUTHORITY_VIOLATION;
        }
        if (record->state == lpb_plan_state::Issued)
        {
            record->state = lpb_plan_state::Released;
#if defined(LPB_NATIVE_TEST_HARNESS)
            ++context->test_cleanup_released;
#endif
        }
        else if (record->state == lpb_plan_state::Claimed)
        {
            if (record->native_call_active)
            {
                record->state = lpb_plan_state::ReleaseRequested;
            }
            else
            {
                record->managed_claim_active = false;
                record->state = lpb_plan_state::Released;
#if defined(LPB_NATIVE_TEST_HARNESS)
                ++context->test_cleanup_released;
#endif
            }
        }
        else if (record->state == lpb_plan_state::Consumed)
        {
            record->state = lpb_plan_state::Released;
#if defined(LPB_NATIVE_TEST_HARNESS)
            ++context->test_cleanup_released;
#endif
        }
        // Released or ReleaseRequested: idempotent.
        return LPB_RESULT_OK;
    }
    catch (...)
    {
        set_error(context, "[InternalError] Failed to release the cleanup authority plan.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
}

LPB_API lpb_result LPB_CALL lpb_clean_source_protocol_with_cleanup_plan(
    lpb_context* context,
    lpb_cleanup_plan* plan,
    uint64_t generation,
    const char* input_image_path,
    const char* input_video_path,
    const char* cleanup_source_path,
    const char* output_image_path,
    const char* output_video_path,
    lpb_removed_protocol_fact* out_facts,
    size_t facts_capacity,
    size_t* out_facts_count)
{
    if (out_facts_count) *out_facts_count = 0;
    if (context == nullptr || plan == nullptr || generation == 0 ||
        input_image_path == nullptr || output_image_path == nullptr)
    {
        set_error(context, "[AuthorityViolation] Context, cleanup plan, generation, input image, and output image paths are required.");
        return LPB_RESULT_AUTHORITY_VIOLATION;
    }

    lpb_context_operation context_operation(context);
    if (!context_operation.acquired())
    {
        set_error(context, "[AuthorityViolation] Native context is being destroyed.");
        return LPB_RESULT_AUTHORITY_VIOLATION;
    }

    if (lpb_context_check_cancelled(context) == LPB_RESULT_CANCELLED)
    {
        set_error(context, "Cleanup cancelled.");
        return LPB_RESULT_CANCELLED;
    }

    try
    {
        const uint64_t token = cleanup_plan_token_from_handle(plan);
        lpb_cleanup_plan_record snapshot{};
        {
            std::scoped_lock lock(context->plan_mutex);
            lpb_cleanup_plan_record* record = find_cleanup_plan_locked(context, token);
            if (record == nullptr || record->owner_context != context)
            {
                set_error(context, "[AuthorityViolation] Cleanup plan token is not owned by this Native context.");
                return LPB_RESULT_AUTHORITY_VIOLATION;
            }
            if (record->generation != generation ||
                record->abi_version != LPB_NATIVE_ABI_VERSION ||
                record->plan_version != 1)
            {
                set_error(context, "[AuthorityViolation] Cleanup plan generation or metadata does not match the issued authority.");
                return LPB_RESULT_AUTHORITY_VIOLATION;
            }
            if (record->state == lpb_plan_state::Issued)
            {
                record->state = lpb_plan_state::Claimed;
#if defined(LPB_NATIVE_TEST_HARNESS)
                ++context->test_cleanup_claimed;
#endif
            }
            else if (record->state != lpb_plan_state::Claimed)
            {
                set_error(context, "[PlanReplayed] Cleanup plan is released or has already been consumed.");
                return LPB_RESULT_PLAN_REPLAYED;
            }
            if (record->native_call_active)
            {
                set_error(context, "[PlanReplayed] Cleanup plan is already in use by another native operation.");
                return LPB_RESULT_PLAN_REPLAYED;
            }
            record->native_call_active = true;
            try
            {
                snapshot.facts = record->facts;
                snapshot.confirmed_residues = record->confirmed_residues;
                snapshot.artifacts = record->artifacts;
            }
            catch (...)
            {
                record->native_call_active = false;
                record->state = lpb_plan_state::Consumed;
#if defined(LPB_NATIVE_TEST_HARNESS)
                ++context->test_cleanup_consumed;
#endif
                set_error(context, "[InternalError] Failed to copy the cleanup authority record.");
                return LPB_RESULT_INTERNAL_ERROR;
            }
        }

        lpb_result result = clean_source_protocol_with_cleanup_plan(
            context, snapshot,
            input_image_path, input_video_path, cleanup_source_path,
            output_image_path, output_video_path,
            out_facts, facts_capacity, out_facts_count);

        {
            std::scoped_lock lock(context->plan_mutex);
            lpb_cleanup_plan_record* record = find_cleanup_plan_locked(context, token);
            if (record != nullptr && record->owner_context == context)
            {
                record->native_call_active = false;
                record->native_clean_succeeded = result == LPB_RESULT_OK;
                if (record->state == lpb_plan_state::Claimed && !record->managed_claim_active)
                {
                    record->state = lpb_plan_state::Consumed;
#if defined(LPB_NATIVE_TEST_HARNESS)
                    ++context->test_cleanup_consumed;
#endif
                }
                else if (record->state == lpb_plan_state::ReleaseRequested)
                {
                    record->managed_claim_active = false;
                    record->state = lpb_plan_state::Released;
#if defined(LPB_NATIVE_TEST_HARNESS)
                    ++context->test_cleanup_released;
#endif
                }
            }
        }
        return result;
    }
    catch (...)
    {
        set_error(context, "[InternalError] Failed to execute the plan-authorized clean.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
}

LPB_API lpb_result LPB_CALL lpb_probe_video_repair(
    lpb_context* context, const char* path, lpb_video_item_facts* facts, uint32_t* reflection)
{
    if (!context || !reflection) return LPB_RESULT_INVALID_ARGUMENT;
    return probe_video_file(context, path, facts, reflection);
}

LPB_API lpb_result LPB_CALL lpb_probe_video_display_geometry_v1(
    lpb_context* context, const char* path, uint32_t* edges, uint32_t count)
{
    if(count!=5) return LPB_RESULT_INVALID_ARGUMENT;
    return probe_video_display_geometry(context,path,edges);
}

LPB_API lpb_result LPB_CALL lpb_probe_video(
    lpb_context* context,
    const char* video_path,
    lpb_video_item_facts* out_video_facts)
{
    return probe_video_file(context, video_path, out_video_facts);
}

LPB_API lpb_result LPB_CALL lpb_remux_video(
    lpb_context* context,
    const char* input_video_path,
    const char* output_video_path,
    lpb_video_container target_container)
{
    return remux_video_file(context, input_video_path, output_video_path, target_container);
}

LPB_API lpb_result LPB_CALL lpb_convert_image(
    lpb_context* context,
    const char* input_image_path,
    const char* output_image_path,
    lpb_image_container target_container,
    int32_t quality,
    int32_t* out_reencoded)
{
    return convert_image_file(context, input_image_path, output_image_path, target_container, quality, out_reencoded);
}

LPB_API lpb_result LPB_CALL lpb_convert_image_v2(lpb_context* context,const char* input_path,const char* output_path,
    const lpb_image_conversion_request_v2* request,lpb_image_conversion_proof_v1* proof) {
    return convert_image_file_v2(context,input_path,output_path,request,proof);
}

LPB_API lpb_result LPB_CALL lpb_resolve_unspecified_jpeg_orientation_v1(lpb_context* context,const char* input_path,const char* output_path,
    const lpb_unspecified_jpeg_orientation_request_v1* request,lpb_image_conversion_proof_v1* proof) {
    return resolve_unspecified_jpeg_orientation_file(context,input_path,output_path,request,proof);
}

LPB_API lpb_result LPB_CALL lpb_transform_jpeg_losslessly(
    lpb_context* context,
    const char* input_image_path,
    const char* output_image_path,
    lpb_jpeg_transform transform)
{
    return transform_jpeg_losslessly(context, input_image_path, output_image_path, static_cast<int32_t>(transform));
}

LPB_API lpb_result LPB_CALL lpb_transcode_video_v2(
    lpb_context* context,
    const char* input_video_path,
    const char* output_video_path,
    lpb_video_container target_container,
    lpb_video_codec target_codec,
    int32_t crf,
    lpb_video_backend_diagnostics* out_diagnostics)
{
    if (!out_diagnostics || out_diagnostics->struct_size != sizeof(lpb_video_backend_diagnostics)) {
        if (context) set_error(context, "Video backend diagnostics output has an incompatible struct size.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    return transcode_video_file(context, input_video_path, output_video_path, target_container, target_codec, crf,
        nullptr, 0, out_diagnostics);
}

LPB_API lpb_result LPB_CALL lpb_transcode_video_v4(
    lpb_context* context,const char* input,const char* output,
    lpb_video_container container,lpb_video_codec codec,int32_t crf,
    const lpb_video_preservation_request_v1* request,
    lpb_video_backend_diagnostics* diagnostics,lpb_video_preservation_result_v2* proof)
{
    static_assert(sizeof(lpb_video_preservation_result_v2)==192);
    const bool valid=proof && proof->struct_size==sizeof(*proof) && proof->api_version==2;
    if(proof && proof->struct_size==sizeof(*proof)) {
        *proof={};proof->struct_size=sizeof(*proof);proof->api_version=2;
    }
    const bool request_valid = request && request->struct_size == sizeof(*request) &&
        (request->api_version >= 1 && request->api_version <= 3) &&
        (request->policy <= 2) &&
        (request->api_version == 3 ? ((request->reserved & ~3u) == 0) : (request->reserved == 0));
    if(!context || !valid || !request_valid || !diagnostics || diagnostics->struct_size != sizeof(*diagnostics)) {
        if(context) set_error(context,"Complete video proof request/result has an incompatible size, version, policy or reserved field.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    proof->metadata.struct_size=sizeof(proof->metadata);proof->metadata.api_version=1;proof->metadata.policy=request->policy;
    const auto result=transcode_video_file(context,input,output,container,codec,crf,nullptr,0,diagnostics,
        &proof->metadata,codec==LPB_VIDEO_CODEC_COPY?proof:nullptr,request->api_version==2,
        request->api_version==3,(request->api_version==3 && (request->reserved & 1u) != 0),(request->api_version==3 && (request->reserved & 2u) != 0));
    if(result!=LPB_RESULT_OK) {
        *proof={};proof->struct_size=sizeof(*proof);proof->api_version=2;
    }
    return result;
}

LPB_API lpb_result LPB_CALL lpb_reassemble_jpeg_gainmap(
    lpb_context* context,
    const char* primary_jpeg_path,
    const char* gainmap_jpeg_path,
    const char* output_path,
    const char* expected_gainmap_sha256)
{
    if (!context || !primary_jpeg_path || !gainmap_jpeg_path || !output_path || !expected_gainmap_sha256) {
        if (context) set_error(context, "Invalid arguments for GainMap JPEG reassembly.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    if (lpb_context_check_cancelled(context) == LPB_RESULT_CANCELLED) {
        set_error(context, "GainMap reassembly cancelled.");
        return LPB_RESULT_CANCELLED;
    }

    if (paths_alias(primary_jpeg_path, output_path) || paths_alias(gainmap_jpeg_path, output_path)) {
        set_error(context, "Output path must not match input paths.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    struct input_handle_guard {
        HANDLE value{INVALID_HANDLE_VALUE};
        ~input_handle_guard() noexcept {
            if (value != INVALID_HANDLE_VALUE && value != nullptr) CloseHandle(value);
        }
    };

    const auto p_primary = utf8_to_path(primary_jpeg_path);
    const auto p_gainmap = utf8_to_path(gainmap_jpeg_path);
    const auto p_output = utf8_to_path(output_path);
    input_handle_guard primary_handle{CreateFileW(p_primary.c_str(), GENERIC_READ, FILE_SHARE_READ,
        nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr)};
    if (primary_handle.value == INVALID_HANDLE_VALUE) {
        set_error(context, "Failed to open primary JPEG file.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    input_handle_guard gainmap_handle{CreateFileW(p_gainmap.c_str(), GENERIC_READ, FILE_SHARE_READ,
        nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr)};
    if (gainmap_handle.value == INVALID_HANDLE_VALUE) {
        set_error(context, "Failed to open GainMap JPEG file.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    try {
        std::vector<uint8_t> primary_bytes;
        std::vector<uint8_t> gainmap_bytes;
        bool cancelled = false;
        if (!read_locked_media_file(context, primary_handle.value, primary_bytes, cancelled)) {
            set_error(context, cancelled ? "GainMap reassembly cancelled."
                : "Failed to read the locked primary JPEG artifact.");
            return cancelled ? LPB_RESULT_CANCELLED : LPB_RESULT_INVALID_ARGUMENT;
        }
        if (!read_locked_media_file(context, gainmap_handle.value, gainmap_bytes, cancelled)) {
            set_error(context, cancelled ? "GainMap reassembly cancelled."
                : "Failed to read the locked GainMap JPEG artifact.");
            return cancelled ? LPB_RESULT_CANCELLED : LPB_RESULT_INVALID_ARGUMENT;
        }

        const std::span<const uint8_t> primary_span(primary_bytes.data(), primary_bytes.size());
        const std::span<const uint8_t> gainmap_span(gainmap_bytes.data(), gainmap_bytes.size());
        lpb::media::jpeg_gainmap_mpf::jpeg_info primary_info{};
        if (!lpb::media::jpeg_gainmap_mpf::parse_jpeg(primary_span, primary_info) ||
            primary_info.mpf_status == lpb::media::jpeg_gainmap_mpf::status::malformed ||
            (primary_info.mpf_status == lpb::media::jpeg_gainmap_mpf::status::present &&
                primary_info.mpf.entries[0].relative_offset != 0)) {
            set_error(context, "Cleaned primary JPEG has a malformed MPF index or invalid primary-image entry.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        if (!lpb::media::jpeg_gainmap_mpf::valid_jpeg_media_range(gainmap_span, 0, gainmap_bytes.size())) {
            set_error(context, "Detached GainMap artifact is not one bounded JPEG range with valid padding.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }

        uint8_t actual_gainmap_sha[32]{};
        lpb::crypto::sha256_buffer(gainmap_bytes.data(), gainmap_bytes.size(), actual_gainmap_sha);
        if (!sha256_matches_hex(actual_gainmap_sha, expected_gainmap_sha256)) {
            set_error(context, "GainMap artifact identity changed before final consumption.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }

        std::string source_xmp;
        if (!lpb::metadata::extract_standard_jpeg_xmp(primary_span, source_xmp)) {
            set_error(context, "Cleaned primary must contain exactly one readable standard XMP packet for GainMap reassembly.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        std::string owner_xmp;
        lpb::protocols::clean::neutral_gainmap_directory directory{};
        if (!lpb::protocols::clean::canonicalize_neutral_gainmap_directory(
                source_xmp, gainmap_bytes.size(), owner_xmp, directory) ||
            directory.source_item_count < 2 || directory.gainmap_ordinal == 0 ||
            directory.gainmap_ordinal >= directory.source_item_count) {
            set_error(context, "Cleaned primary XMP does not describe one unambiguous Primary plus exact GainMap directory.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }

        if (primary_info.mpf_status == lpb::media::jpeg_gainmap_mpf::status::present) {
            if (primary_info.mpf.image_count != directory.source_item_count ||
                directory.source_item_count > lpb::media::jpeg_gainmap_mpf::max_mpf_image_count ||
                directory.gainmap_ordinal >= primary_info.mpf.image_count ||
                primary_info.mpf.entries[directory.gainmap_ordinal].size != gainmap_bytes.size()) {
                set_error(context, "Source MPF image order/count does not uniquely identify the exact XMP GainMap item.");
                return LPB_RESULT_INVALID_ARGUMENT;
            }
            for (const auto& item : directory.source_items) {
                if (item.semantic == "Primary" || item.semantic == "GainMap") continue;
                if (item.ordinal >= primary_info.mpf.image_count || !item.has_length ||
                    primary_info.mpf.entries[item.ordinal].size != item.length ||
                    primary_info.mpf.entries[item.ordinal].absolute_offset < primary_bytes.size()) {
                    set_error(context, "An extra XMP item still maps to bytes in the cleaned owner or lacks an exact detached MPF range.");
                    return LPB_RESULT_INVALID_ARGUMENT;
                }
            }
        } else if (directory.source_item_count != 2) {
            set_error(context, "Extra XMP directory items cannot be detached safely without a matching MPF index.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }

        // The original Samsung directory's padding includes the removed live
        // tag header/table. Bind replacement padding to the actual retained
        // ordinary SEF inventory, rather than retaining a stale number.
        bool sef_padding_rebased=false;
        const uint64_t retained_padding=primary_bytes.size()-primary_info.eoi_end;
        if(retained_padding) {
            memory_random_access memory{primary_span};lpb::protocols::sef_inventory inventory;std::string error;
            if(!lpb::protocols::observe_sef(memory.view(),primary_info.eoi_end,primary_bytes.size(),inventory,error)||
               inventory.begin!=primary_info.eoi_end||!lpb::protocols::ordinary_sef(inventory)) {
                set_error(context,"GainMap primary trailing metadata is not a complete ordinary SEF inventory.");return LPB_RESULT_INVALID_ARGUMENT;
            }
        }
        // Detached preparation can leave no suffix at all. The old Primary
        // padding is then just as stale as when a smaller SEF suffix remains.
        // Rebase the derived coordinate to the held bytes in both cases.
        target_xmp_observation owner_layout;xmp_observation_failure owner_failure{};
        if(!observe_target_xmp(owner_xmp,owner_layout,owner_failure)||owner_layout.items.empty()) {
            set_error(context,"Cannot observe the canonical GainMap owner padding.");return LPB_RESULT_INVALID_ARGUMENT;
        }
        if(owner_layout.items.front().padding!=retained_padding) {
            std::string adjusted;xmp_observation_failure why{};
            if(!rewrite_target_primary_padding(owner_xmp,retained_padding,adjusted,why)) {
                set_error(context,"Cannot bind GainMap Primary padding to the retained metadata extent.");return LPB_RESULT_INVALID_ARGUMENT;
            }
            owner_xmp=std::move(adjusted);sef_padding_rebased=true;
        }
        std::vector<uint8_t> canonical_primary_bytes;
        if (owner_xmp != source_xmp) {
            if (owner_xmp.size() != source_xmp.size()&&!sef_padding_rebased) {
                set_error(context, "Neutral Container Directory normalization must preserve the XMP packet length.");
                return LPB_RESULT_INVALID_ARGUMENT;
            }
            std::string xmp_error;
            const std::span<const uint8_t> owner_xmp_bytes(
                reinterpret_cast<const uint8_t*>(owner_xmp.data()), owner_xmp.size());
            const lpb_result replace_result = lpb::metadata::replace_standard_jpeg_xmp_unchecked(
                primary_span, owner_xmp_bytes, canonical_primary_bytes, xmp_error);
            if (replace_result != LPB_RESULT_OK) {
                set_error(context, xmp_error.c_str());
                return replace_result;
            }
        } else {
            canonical_primary_bytes = primary_bytes;
        }

        const std::span<const uint8_t> canonical_primary_span(
            canonical_primary_bytes.data(), canonical_primary_bytes.size());
        lpb::media::jpeg_gainmap_mpf::jpeg_info canonical_primary_info{};
        if (!lpb::media::jpeg_gainmap_mpf::parse_jpeg(canonical_primary_span, canonical_primary_info) ||
            canonical_primary_info.mpf_status != primary_info.mpf_status ||
            canonical_primary_info.eoi_end == 0 ||
            (canonical_primary_info.mpf_status == lpb::media::jpeg_gainmap_mpf::status::present &&
                canonical_primary_info.mpf.image_count != directory.source_item_count)) {
            set_error(context, "XMP normalization changed or invalidated the source JPEG/MPF structure.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }

        if (canonical_primary_bytes.size() > std::numeric_limits<size_t>::max() - gainmap_bytes.size()) {
            set_error(context, "Combined GainMap JPEG size exceeds the supported address range.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        std::vector<uint8_t> output_bytes;
        output_bytes.resize(canonical_primary_bytes.size() + gainmap_bytes.size());
        std::copy(canonical_primary_bytes.begin(), canonical_primary_bytes.end(), output_bytes.begin());
        std::copy(gainmap_bytes.begin(), gainmap_bytes.end(),
            output_bytes.begin() + static_cast<std::ptrdiff_t>(canonical_primary_bytes.size()));

        const std::span<uint8_t> output_span(output_bytes.data(), output_bytes.size());
        if (canonical_primary_info.mpf_status == lpb::media::jpeg_gainmap_mpf::status::present &&
            !lpb::media::jpeg_gainmap_mpf::patch_layout(output_span, canonical_primary_info.mpf,
                canonical_primary_info.eoi_end, canonical_primary_bytes.size(), gainmap_bytes.size())) {
            set_error(context, "MPF GainMap ranges cannot be represented without truncation.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }

        lpb::media::jpeg_gainmap_mpf::jpeg_info output_info{};
        const std::span<const uint8_t> validated_output(output_bytes.data(), output_bytes.size());
        if (!lpb::media::jpeg_gainmap_mpf::parse_jpeg(validated_output, output_info) ||
            output_info.mpf_status != canonical_primary_info.mpf_status ||
            (canonical_primary_info.mpf_status == lpb::media::jpeg_gainmap_mpf::status::present &&
                !lpb::media::jpeg_gainmap_mpf::layout_matches(output_info, output_bytes.size(),
                    canonical_primary_info.eoi_end, canonical_primary_bytes.size(), gainmap_bytes.size())) ||
            output_info.mpf.image_count != (canonical_primary_info.mpf_status ==
                    lpb::media::jpeg_gainmap_mpf::status::present ? 2u : 0u) ||
            output_info.eoi_end != canonical_primary_info.eoi_end ||
            !lpb::media::jpeg_gainmap_mpf::valid_jpeg_media_range(
                validated_output, canonical_primary_bytes.size(), gainmap_bytes.size()) ||
            std::memcmp(output_bytes.data() + canonical_primary_bytes.size(), gainmap_bytes.data(), gainmap_bytes.size()) != 0) {
            set_error(context, "Reassembled JPEG failed its MPF, bounded-range, or GainMap byte-identity check.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }

        std::string final_xmp;
        lpb::protocols::clean::neutral_gainmap_directory final_directory{};
        std::string verified_xmp;
        target_xmp_observation final_layout;xmp_observation_failure final_failure{};
        if (!lpb::metadata::extract_standard_jpeg_xmp(validated_output, final_xmp) ||
            !lpb::protocols::clean::canonicalize_neutral_gainmap_directory(
                final_xmp, gainmap_bytes.size(), verified_xmp, final_directory) ||
            verified_xmp != final_xmp || final_directory.source_item_count != 2 ||
            final_directory.gainmap_ordinal != 1 ||
            !observe_target_xmp(final_xmp,final_layout,final_failure) || final_layout.items.empty() ||
            final_layout.items.front().padding != canonical_primary_bytes.size()-canonical_primary_info.eoi_end) {
            set_error(context, "Reassembled JPEG does not have a canonical Primary plus GainMap Container Directory.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }

        windows_owned_output output;
        if (!output.create(p_output, L"lpb-gainmap") ||
            !output.write_all(validated_output) || !output.flush()) {
            static_cast<void>(abort_owned_output_and_report(context, output,
                "Failed to write and flush an owned staging file for GainMap reassembly."));
            return LPB_RESULT_INTERNAL_ERROR;
        }
        uint64_t staged_size = 0;
        const lpb::random_access_reader staged_reader = output.reader();
        if (!output.size(staged_size) || staged_size != output_bytes.size() ||
            staged_reader.length != output_bytes.size() || staged_reader.read_at == nullptr) {
            static_cast<void>(abort_owned_output_and_report(context, output,
                "Owned staging file size or identity could not be verified."));
            return LPB_RESULT_INTERNAL_ERROR;
        }
        std::array<uint8_t, 64 * 1024> verify_buffer{};
        for (size_t offset = 0; offset < output_bytes.size();) {
            if (lpb_context_check_cancelled(context) == LPB_RESULT_CANCELLED) {
                return abort_owned_output_and_report(context, output,
                    "[Cancelled] GainMap reassembly cancelled.")
                    ? LPB_RESULT_CANCELLED : LPB_RESULT_INTERNAL_ERROR;
            }
            const size_t count = std::min(verify_buffer.size(), output_bytes.size() - offset);
            std::span<uint8_t> block(verify_buffer.data(), count);
            if (!staged_reader.read_exact(offset, block) ||
                std::memcmp(block.data(), output_bytes.data() + offset, count) != 0) {
                static_cast<void>(abort_owned_output_and_report(context, output,
                    "Owned staging file does not match the structurally validated JPEG bytes."));
                return LPB_RESULT_INTERNAL_ERROR;
            }
            offset += count;
        }
        if (lpb_context_check_cancelled(context) == LPB_RESULT_CANCELLED) {
            return abort_owned_output_and_report(context, output,
                "[Cancelled] GainMap reassembly cancelled.")
                ? LPB_RESULT_CANCELLED : LPB_RESULT_INTERNAL_ERROR;
        }
        if (!output.publish_registered_no_replace(context, LPB_ARTIFACT_PRIMARY_IMAGE, p_output)) {
            static_cast<void>(abort_owned_output_and_report(context, output,
                "Failed to publish the verified GainMap JPEG without replacement."));
            return LPB_RESULT_INTERNAL_ERROR;
        }
        return LPB_RESULT_OK;
    } catch (...) {
        set_error(context, "GainMap JPEG reassembly failed before publication.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
}

}


// Additive read-only v1 evidence endpoint; existing conversion ABI is unchanged.
LPB_API lpb_result LPB_CALL lpb_inspect_video_inventory_v1(lpb_context* context,
    const char* path, uint8_t* buffer, size_t capacity, size_t* required) {
    if (!context || !path || !required || (!buffer && capacity)) return LPB_RESULT_INVALID_ARGUMENT;
    *required=0;
    if(lpb_writer_callback_active(context))return LPB_RESULT_AUTHORITY_VIOLATION;
    lpb_context_operation operation(context);if(!operation.acquired())return LPB_RESULT_AUTHORITY_VIOLATION;
    try {
        if(lpb_context_check_cancelled(context)!=LPB_RESULT_OK)return LPB_RESULT_CANCELLED;
        windows_readonly_source source;
        if(!source.open(utf8_to_path(path)))return LPB_RESULT_INVALID_ARGUMENT;
        std::string json;
        auto reader=source.reader();
        std::array<uint8_t,32> header{};
        const size_t prefix=static_cast<size_t>(std::min<uint64_t>(header.size(),reader.length));
        if(!reader.read_exact(0,std::span<uint8_t>(header).first(prefix)))return LPB_RESULT_INVALID_ARGUMENT;
        struct range_reader { lpb::random_access_reader file; uint64_t offset;lpb_context* context;
            static bool read(void* user,uint64_t at,std::span<uint8_t> bytes) noexcept {
                auto& r=*static_cast<range_reader*>(user);
                return lpb_context_check_cancelled(r.context)==LPB_RESULT_OK&&at<=UINT64_MAX-r.offset&&r.file.read_exact(r.offset+at,bytes);
            }
        } range{reader,0,context};
        reader={reader.length,&range,range_reader::read};
        if(detect_image_container(std::span<const uint8_t>(header).first(prefix))!=LPB_IMAGE_CONTAINER_UNKNOWN) {
            lpb_source_media_facts facts{};facts.struct_size=sizeof(facts);
            const auto status=inspect_source(context,path,nullptr,&facts);
            if(status!=LPB_RESULT_OK || !facts.motion_video.is_present || facts.motion_video.source_index!=0 ||
                facts.motion_video.file_range.offset>reader.length ||
                facts.motion_video.file_range.length>reader.length-facts.motion_video.file_range.offset)return LPB_RESULT_UNSUPPORTED;
            range.offset=facts.motion_video.file_range.offset;
            reader={facts.motion_video.file_range.length,&range,range_reader::read};
        }
        if(!inspect_isobmff_asset_inventory(reader,json))return lpb_context_check_cancelled(context)==LPB_RESULT_CANCELLED?LPB_RESULT_CANCELLED:LPB_RESULT_UNSUPPORTED;
        *required=json.size();
        if(capacity<json.size())return LPB_RESULT_BUFFER_TOO_SMALL;
        if(!json.empty())std::memcpy(buffer,json.data(),json.size());
        return LPB_RESULT_OK;
    }catch(...){return LPB_RESULT_INTERNAL_ERROR;}
}

LPB_API lpb_result LPB_CALL lpb_discover_pairing_hint_v1(lpb_context* context,const char* source,lpb_pairing_hint_v1* hint) {
    return lpb::media::discover_pairing_hint(context,source,hint);
}

LPB_API lpb_result LPB_CALL lpb_discover_media_candidate_v1(lpb_context* context,const char* source,lpb_media_candidate_v1* candidate) {
    return lpb::media::discover_media_candidate(context,source,candidate);
}

LPB_API lpb_result LPB_CALL lpb_discover_media_candidate_v2(lpb_context* c,const char* p,uint32_t capability,lpb_media_candidate_v1* out) {
    return lpb::media::discover_media_candidate_v2(c,p,capability,out);
}

extern "C" LPB_API lpb_result LPB_CALL lpb_normalize_jpeg_compatible(
    lpb_context* context, const char* input, const char* output, int32_t* reencoded) {
    return lpb::media::normalize_jpeg_compatible(context,input,output,reencoded);
}
