#pragma once

#if defined(LPB_NATIVE_TEST_HARNESS)

#include "lpb/lpb_inspect.h"

#ifdef __cplusplus
extern "C" {
#endif

/* Test-harness-only resource accounting. These declarations are intentionally
   absent from production builds and are never part of the production export
   surface. The post-destruction queries use only an archived context id and
   integer token, never a freed native pointer. */
typedef struct lpb_test_plan_accounting
{
    uint64_t context_id;
    uint64_t issued;
    uint64_t claimed;
    uint64_t consumed;
    uint64_t released;
    uint64_t live_plan_count;
    uint64_t registry_record_count;
    uint64_t released_on_context_destroy;
    uint32_t context_destroyed;
    uint32_t reserved;
} lpb_test_plan_accounting;

LPB_API uint64_t LPB_CALL lpb_test_get_context_id(lpb_context* context);
LPB_API lpb_result LPB_CALL lpb_test_set_cleaner_publish_fault(
    lpb_context* context,
    int32_t swap_temp_source_before_publish,
    int32_t target_artifact_role);
LPB_API lpb_result LPB_CALL lpb_test_get_cleaner_publish_fault(
    lpb_context* context,
    int32_t* out_last_triggered_artifact_role,
    int32_t* out_trigger_count);
LPB_API lpb_result LPB_CALL lpb_test_get_plan_accounting(
    lpb_context* context,
    lpb_test_plan_accounting* out_accounting);
LPB_API lpb_result LPB_CALL lpb_test_get_destroyed_plan_accounting(
    uint64_t context_id,
    lpb_test_plan_accounting* out_accounting);
LPB_API lpb_result LPB_CALL lpb_test_probe_destroyed_plan(
    uint64_t context_id,
    uint64_t plan_token);

/* Test-only authority issuance for cleaner unit tests.  It mirrors what the
   production lpb_issue_cleanup_plan derives from a P2 extraction record, but
   the artifact identities are captured from the caller-supplied paths at
   issue time.  This symbol is absent from production builds; production
   destructive authority always originates from a trusted Native extraction
   plan. */
typedef struct lpb_test_cleanup_artifact_spec
{
    int32_t artifact_role;
    uint32_t auxiliary_index;
    const char* path;
} lpb_test_cleanup_artifact_spec;

LPB_API lpb_result LPB_CALL lpb_test_issue_cleanup_plan_from_facts(
    lpb_context* context,
    const lpb_source_media_facts* facts,
    const lpb_confirmed_residue* residues,
    size_t residue_count,
    const lpb_test_cleanup_artifact_spec* artifacts,
    size_t artifact_count,
    lpb_cleanup_plan** out_plan,
    uint64_t* out_generation);

/* Test-only introspection proving the public cleanup-plan token is not the
   address of the authoritative registry record. */
LPB_API uintptr_t LPB_CALL lpb_test_get_cleanup_plan_record_address(
    lpb_context* context,
    lpb_cleanup_plan* plan);

LPB_API lpb_result LPB_CALL lpb_test_get_cleanup_plan_accounting(
    lpb_context* context,
    lpb_test_plan_accounting* out_accounting);

/* Test-only hook for deterministic fault injection and mid-stream synchronization */

LPB_API lpb_result LPB_CALL lpb_test_set_extractor_fault(
    lpb_context* context,
    lpb_extractor_fault fault,
    int32_t target_artifact,
    uint64_t trigger_after_bytes,
    lpb_extractor_step_callback callback,
    void* user_data);

LPB_API lpb_result LPB_CALL lpb_test_set_cleaner_snapshot_hook(
    lpb_context* context,
    lpb_cleaner_snapshot_callback callback,
    void* user_data);

/* Test-only: replaces the context cancellation callback (used by re-entrancy
 * authority tests that attempt a raw destructive mutation from inside the
 * cancellation callback on the same thread). */
LPB_API lpb_result LPB_CALL lpb_test_set_cancel_callback(
    lpb_context* context,
    lpb_cancel_callback callback,
    void* user_data);

/* Test-only helper to verify native SHA-256 implementation against standard test vectors */
LPB_API lpb_result LPB_CALL lpb_test_sha256_buffer(
    const uint8_t* data,
    size_t length,
    uint8_t out_hash[32]);

/* Test-only helper to verify native SHA-256 streaming file hashing and error handling */
LPB_API lpb_result LPB_CALL lpb_test_sha256_file(
    void* file_handle,
    uint8_t out_hash[32]);

/* Test-only helper to directly exercise preserve_isobmff_additional_tracks on synthetic/adversarial stages */
LPB_API lpb_result LPB_CALL lpb_test_preserve_isobmff_additional_tracks_v1(
    const uint8_t* source_data,
    size_t source_size,
    const uint8_t* stage_data,
    size_t stage_size,
    uint32_t rotation,
    uint8_t* out_buffer,
    size_t out_capacity,
    size_t* out_size);

#ifdef __cplusplus
}
#endif

#endif /* defined(LPB_NATIVE_TEST_HARNESS) */
