#if defined(LPB_NATIVE_TEST_HARNESS)

#include "foundation/internal.h"
#include "foundation/sha256.h"
#include "containers/isobmff_mebx_transplant.h"
#include "media/media_extractor.h"

#include <algorithm>
#include <atomic>
#include <cstring>
#include <iterator>
#include <mutex>
#include <utility>
#include <vector>

using namespace lpb::media;

namespace
{
std::atomic<uint64_t> g_next_test_context_id{1};
std::mutex g_destroyed_context_archive_mutex;
std::vector<lpb_test_destroyed_context_archive> g_destroyed_context_archives;

bool is_live_plan_state(lpb_plan_state state) noexcept
{
    return state == lpb_plan_state::Issued ||
        state == lpb_plan_state::Claimed ||
        state == lpb_plan_state::ReleaseRequested;
}

bool validate_gainmap_binding(lpb_context* context,
    const lpb_source_media_facts* facts) noexcept
{
    if (!context || !facts || facts->struct_size < sizeof(lpb_source_media_facts))
    {
        if (context) set_error(context, "GainMap binding validation received an incompatible source-facts struct.");
        return false;
    }
    if (facts->auxiliary_count > 8)
    {
        set_error(context, "Source facts contain more auxiliary items than the ABI capacity.");
        return false;
    }
    for (uint32_t i = 0; i < facts->auxiliary_count; ++i)
    {
        if (facts->auxiliary_items[i].struct_size < sizeof(lpb_auxiliary_item_facts))
        {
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
        facts->gain_map.relationship[0] == '\0')
    {
        set_error(context, "GainMap facts are missing a complete auxiliary identity.");
        return false;
    }
    const int32_t expected_owner_role = facts->gain_map.ownership == LPB_AUX_OWNER_PRIMARY
        ? LPB_ARTIFACT_PRIMARY_IMAGE : LPB_ARTIFACT_AUXILIARY_ITEM;
    if (facts->gain_map.owner_artifact_role != expected_owner_role)
    {
        set_error(context, "GainMap owner artifact role is inconsistent with ownership.");
        return false;
    }
    const auto& auxiliary = facts->auxiliary_items[facts->gain_map.auxiliary_index];
    const auto same_relationship = [](const char* left, const char* right) noexcept
    {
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
        !same_relationship(auxiliary.relationship, facts->gain_map.relationship))
    {
        set_error(context, "GainMap facts are not bound to their referenced auxiliary entry.");
        return false;
    }
    return true;
}
} // namespace

void test_assign_context_id(lpb_context* context) noexcept
{
    if (context == nullptr)
    {
        return;
    }
    context->test_context_id = g_next_test_context_id.fetch_add(1, std::memory_order_relaxed);
    if (context->test_context_id == 0)
    {
        context->test_context_id = g_next_test_context_id.fetch_add(1, std::memory_order_relaxed);
    }
}

uint64_t test_context_id(const lpb_context* context) noexcept
{
    return context == nullptr ? 0 : context->test_context_id;
}

bool test_get_plan_accounting(
    lpb_context* context,
    lpb_test_plan_accounting& accounting) noexcept
{
    accounting = {};
    if (context == nullptr)
    {
        return false;
    }

    try
    {
        std::scoped_lock lock(context->plan_mutex);
        accounting.context_id = context->test_context_id;
        accounting.issued = context->test_issued;
        accounting.claimed = context->test_claimed;
        accounting.consumed = context->test_consumed;
        accounting.released = context->test_released;
        accounting.registry_record_count = context->extraction_plans.size();
        accounting.live_plan_count = 0;
        for (const auto& record : context->extraction_plans)
        {
            if (is_live_plan_state(record.state))
            {
                ++accounting.live_plan_count;
            }
        }
        accounting.context_destroyed = 0;
        return true;
    }
    catch (...)
    {
        accounting = {};
        return false;
    }
}

bool test_get_cleanup_plan_accounting(
    lpb_context* context,
    lpb_test_plan_accounting& accounting) noexcept
{
    accounting = {};
    if (context == nullptr)
    {
        return false;
    }

    try
    {
        std::scoped_lock lock(context->plan_mutex);
        accounting.context_id = context->test_context_id;
        accounting.issued = context->test_cleanup_issued;
        accounting.claimed = context->test_cleanup_claimed;
        accounting.consumed = context->test_cleanup_consumed;
        accounting.released = context->test_cleanup_released;
        accounting.registry_record_count = context->cleanup_plans.size();
        accounting.live_plan_count = 0;
        for (const auto& record : context->cleanup_plans)
        {
            if (is_live_plan_state(record.state))
            {
                ++accounting.live_plan_count;
            }
        }
        accounting.context_destroyed = 0;
        return true;
    }
    catch (...)
    {
        accounting = {};
        return false;
    }
}

bool test_get_destroyed_plan_accounting(
    uint64_t context_id,
    lpb_test_plan_accounting& accounting) noexcept
{
    accounting = {};
    if (context_id == 0)
    {
        return false;
    }

    try
    {
        std::scoped_lock lock(g_destroyed_context_archive_mutex);
        for (const auto& archive : g_destroyed_context_archives)
        {
            if (archive.accounting.context_id == context_id)
            {
                accounting = archive.accounting;
                return true;
            }
        }
    }
    catch (...)
    {
        accounting = {};
    }
    return false;
}

lpb_result test_probe_destroyed_plan(
    uint64_t context_id,
    uint64_t plan_token) noexcept
{
    if (context_id == 0 || plan_token == 0)
    {
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    try
    {
        std::scoped_lock lock(g_destroyed_context_archive_mutex);
        for (const auto& archive : g_destroyed_context_archives)
        {
            if (archive.accounting.context_id != context_id)
            {
                continue;
            }
            for (uint64_t token : archive.plan_tokens)
            {
                if (token == plan_token)
                {
                    return LPB_RESULT_PLAN_REPLAYED;
                }
            }
            return LPB_RESULT_AUTHORITY_VIOLATION;
        }
    }
    catch (...)
    {
        return LPB_RESULT_INTERNAL_ERROR;
    }
    return LPB_RESULT_AUTHORITY_VIOLATION;
}

void test_archive_destroyed_context(lpb_context* context) noexcept
{
    if (context == nullptr)
    {
        return;
    }

    try
    {
        lpb_test_destroyed_context_archive archive{};
        {
            std::scoped_lock lock(context->plan_mutex);
            archive.accounting.context_id = context->test_context_id;
            archive.accounting.issued = context->test_issued;
            archive.accounting.claimed = context->test_claimed;
            archive.accounting.consumed = context->test_consumed;
            archive.accounting.registry_record_count = context->extraction_plans.size();
            archive.accounting.live_plan_count = 0;
            for (auto& record : context->extraction_plans)
            {
                archive.plan_tokens.push_back(record.token);
                if (is_live_plan_state(record.state))
                {
                    ++archive.accounting.live_plan_count;
                }
                if (record.state != lpb_plan_state::Released)
                {
                    record.state = lpb_plan_state::Released;
                    ++context->test_released;
                    ++archive.accounting.released_on_context_destroy;
                }
            }
            archive.accounting.released = context->test_released;
            archive.accounting.live_plan_count = 0;
            archive.accounting.registry_record_count = 0;
            archive.accounting.context_destroyed = 1;
        }

        std::scoped_lock archive_lock(g_destroyed_context_archive_mutex);
        g_destroyed_context_archives.push_back(std::move(archive));
    }
    catch (...)
    {
        // Test accounting must never change production destruction semantics.
    }
}

extern "C" {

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
    if (!lpb::crypto::sha256_file(static_cast<HANDLE>(file_handle), out_hash))
    {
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
        LPB_TEST_INC(context, test_cleanup_issued);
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

LPB_API lpb_result LPB_CALL lpb_test_preserve_isobmff_additional_tracks_v1(
    const uint8_t* source_data,
    size_t source_size,
    const uint8_t* stage_data,
    size_t stage_size,
    uint32_t rotation,
    uint8_t* out_buffer,
    size_t out_capacity,
    size_t* out_size)
{
    if (!source_data || source_size == 0U || !stage_data || stage_size == 0U || !out_size)
        return LPB_RESULT_INVALID_ARGUMENT;
    *out_size = 0U;
    std::vector<uint8_t> output;
    if (!lpb::media::preserve_isobmff_additional_tracks(
            std::span<const uint8_t>(source_data, source_size),
            std::span<const uint8_t>(stage_data, stage_size),
            output,
            rotation))
    {
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    *out_size = output.size();
    if (!out_buffer || out_capacity < output.size())
        return LPB_RESULT_BUFFER_TOO_SMALL;
    std::memcpy(out_buffer, output.data(), output.size());
    return LPB_RESULT_OK;
}

} // extern "C"

#endif /* defined(LPB_NATIVE_TEST_HARNESS) */
