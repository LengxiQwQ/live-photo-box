#pragma once

#include "lpb/lpb_inspect.h"

#ifdef __cplusplus
extern "C" {
#endif

/* Claims an Inspector-issued plan before managed preflight begins.  The
   generation is returned at issuance and is part of the authority binding;
   callers cannot manufacture a valid generation for another token. */
LPB_API lpb_result LPB_CALL lpb_claim_extraction_plan(
    lpb_context* context,
    lpb_extraction_plan* plan,
    uint64_t generation);

/* Completes a managed extraction attempt.  This is also used when managed
   preflight or cancellation fails after the plan has already been claimed. */
LPB_API lpb_result LPB_CALL lpb_finish_extraction_plan(
    lpb_context* context,
    lpb_extraction_plan* plan,
    uint64_t generation);

/* Releases an Inspector-issued plan.  Releasing an already released plan is
   idempotent while its issuing context remains alive. */
LPB_API lpb_result LPB_CALL lpb_release_extraction_plan(
    lpb_context* context,
    lpb_extraction_plan* plan);


/* Production extraction entry point.  The plan is the sole source of
   extraction facts and is consumed exactly once. */
LPB_API lpb_result LPB_CALL lpb_extract_media_with_plan(
    lpb_context* context,
    lpb_extraction_plan* plan,
    const char* primary_path,
    const char* secondary_path,
    const char* output_image_path,
    const char* output_video_path,
    const char* output_gainmap_path);

/* Extended production extraction entry point.  Each output descriptor names
   one Inspector-confirmed auxiliary item that is being materialized.  The
   descriptor is only a binding for an existing plan fact; it cannot create
   authority or change the source relationship graph. */
typedef struct lpb_extraction_output
{
    uint32_t struct_size;
    uint32_t auxiliary_index;
    const char* output_path;
} lpb_extraction_output;

LPB_API lpb_result LPB_CALL lpb_extract_media_with_plan_outputs(
    lpb_context* context,
    lpb_extraction_plan* plan,
    const char* primary_path,
    const char* secondary_path,
    const char* output_image_path,
    const char* output_video_path,
    const char* output_gainmap_path,
    const lpb_extraction_output* auxiliary_outputs,
    size_t auxiliary_output_count);

/* Authority-preserving extraction entry point used by the P2 -> P3 handoff.
 * cleanup_source_path is an optional full, byte-exact copy of the primary
 * source container.  When supplied it is created and published by the same
 * handle-owned transaction as the semantic media artifacts, so later cleanup
 * never has to infer ownership by reopening a path. */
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
    size_t auxiliary_output_count);

/* Additive ordinary metadata handoff. Binds an existing Inspector-owned
 * preservation carrier, never caller ranges. Old extraction entrypoints
 * reject unrepresented ordinary records. All outputs share the same
 * source leases, one-shot plan, creator identities and rollback transaction. */
typedef struct lpb_carrier_extraction_output_v1 {
    uint32_t struct_size,version,carrier_index,reserved;
    const char* output_path;
} lpb_carrier_extraction_output_v1;
LPB_API lpb_result LPB_CALL lpb_extract_media_with_plan_outputs_v3(
    lpb_context*,lpb_extraction_plan*,const char* primary_path,const char* secondary_path,
    const char* output_image_path,const char* output_video_path,const char* output_gainmap_path,
    const char* cleanup_source_path,const lpb_extraction_output*,size_t auxiliary_output_count,
    const lpb_carrier_extraction_output_v1*,size_t carrier_output_count);

/* Rolls back only file objects whose identity was captured by Native while
 * the extraction transaction still owned their handles.  A different object
 * at the same path, even with identical bytes, is never deleted. */
LPB_API lpb_result LPB_CALL lpb_rollback_extraction_outputs(
    lpb_context* context,
    lpb_extraction_plan* plan,
    uint64_t generation);

/* Revalidates every published extraction artifact against the object identity
 * Native captured before closing its transaction handles. */
LPB_API lpb_result LPB_CALL lpb_verify_extraction_outputs(
    lpb_context* context,
    lpb_extraction_plan* plan,
    uint64_t generation);

/* Commits a successfully verified extraction.  Commit closes the
 * transaction-owned rollback handles without deleting the published files;
 * after this call the caller owns the output artifacts. */
LPB_API lpb_result LPB_CALL lpb_commit_extraction_outputs(
    lpb_context* context,
    lpb_extraction_plan* plan,
    uint64_t generation);


typedef struct lpb_cleanup_action
{
    uint32_t struct_size;
    char residue_id[64];
    lpb_source_protocol owner_protocol;
    int32_t artifact_role;
    int32_t structure_kind;
    char selector[128];
    char expected_semantic[64];
    char expected_fingerprint[64];
    int32_t coordinate_space;
    int32_t removal_mode;
    int32_t is_mandatory;
} lpb_cleanup_action;


/* Cleaner staged-output ownership record.  The Native cleaner captures this
 * from the creating handle at publish time and returns it through
 * lpb_clean_get_staged_outputs after a clean succeeds OR fails, so managed
 * rollback only ever targets the exact objects this transaction created.
 * final_path is a UTF-8 path; records longer than the fixed buffer are
 * truncated and must be treated as identity-only by the caller. */
typedef struct lpb_clean_staged_output_record
{
    uint32_t struct_size;
    int32_t artifact_role;
    uint32_t auxiliary_index;
    lpb_file_identity identity;
    char final_path[1024];
} lpb_clean_staged_output_record;

typedef struct lpb_removed_protocol_fact
{
    uint32_t struct_size;
    char protocol_name[64];
    char component[64];
    char description[128];
    char residue_id[64];
    int32_t artifact_role;
    int32_t structure_kind;
    char operation[64];
    char before_fingerprint[64];
    char after_status[64];
} lpb_removed_protocol_fact;

typedef struct lpb_cleanup_artifact_binding
{
    uint32_t struct_size;
    int32_t artifact_role;
    uint64_t expected_length;
    uint8_t expected_sha256[32];
    int32_t has_expected_sha256;
    int32_t _reserved;
} lpb_cleanup_artifact_binding;

/*
 * Strips vendor-specific Live/Motion Photo protocol metadata and container markers
 * from extracted media artifacts according to an explicit plan.
 */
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
    size_t* out_facts_count);

/* Same cleanup contract with an explicit full source-container snapshot for
 * protocols whose semantic PrimaryImage is only a slice of that container.
 * The separate SourceContainer target is mandatory when this entry point is
 * used; it is not interchangeable with the PrimaryImage target. */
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
    size_t* out_facts_count);

/* =========================================================================
 * P3 destructive authority: Native opaque CleanupPlan.
 *
 * The two DTO-based entries above are diagnostic/legacy-only: in production
 * builds they return LPB_RESULT_AUTHORITY_VIOLATION.  Destructive protocol
 * cleaning is authorized exclusively through a cleanup plan issued from a
 * trusted Native chain (an Inspector-issued extraction plan whose published
 * artifact identities were captured while the transaction owned the handles).
 * ========================================================================= */

/* Issues a cleanup-plan authority from a P2 extraction plan record.  The new
 * plan inherits the extraction record's published artifact identities (Windows
 * file id, captured path, byte length, SHA-256) plus the Inspector-confirmed
 * residues and protocol facts.  After issuance the extraction record can no
 * longer be rolled back: the artifacts are committed to the cleanup chain.
 *
 * Cross-context, stale-generation, and replay attempts fail closed. */
LPB_API lpb_result LPB_CALL lpb_issue_cleanup_plan(
    lpb_context* context,
    lpb_extraction_plan* plan,
    uint64_t generation,
    lpb_cleanup_plan** out_plan,
    uint64_t* out_generation);

LPB_API lpb_result LPB_CALL lpb_claim_cleanup_plan(
    lpb_context* context,
    lpb_cleanup_plan* plan,
    uint64_t generation);

LPB_API lpb_result LPB_CALL lpb_finish_cleanup_plan(
    lpb_context* context,
    lpb_cleanup_plan* plan,
    uint64_t generation);

LPB_API lpb_result LPB_CALL lpb_release_cleanup_plan(
    lpb_context* context,
    lpb_cleanup_plan* plan);

/* Plan-authorized destructive clean.  Before any bytes are read or written,
 * every input artifact is validated to be the exact filesystem object whose
 * identity the cleanup plan captured: same volume serial + file index, link
 * count == 1, non-reparse, recorded path, byte length and SHA-256.  A replaced
 * object with identical bytes still fails closed.  Outputs are written with
 * no-overwrite semantics (an existing destination fails closed). */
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
    size_t* out_facts_count);


/* Returns the cleaner-owned staged output records this context recorded while
 * the last plan-authorized clean ran (successful or failed).  Each record is
 * captured from the creating handle at publish time; managed code uses these
 * identities — never a pathname re-scan — as the rollback ownership basis.
 * Returns the number of records written (<= capacity). */
LPB_API size_t LPB_CALL lpb_clean_get_staged_outputs(
    lpb_context* context,
    lpb_clean_staged_output_record* out_records,
    size_t capacity);

#ifdef __cplusplus
}

static_assert(sizeof(lpb_cleanup_action) == 348, "lpb_cleanup_action size mismatch");
static_assert(sizeof(lpb_cleanup_artifact_binding) == 56, "lpb_cleanup_artifact_binding size mismatch");
static_assert(sizeof(lpb_removed_protocol_fact) == 524, "lpb_removed_protocol_fact size mismatch");
static_assert(offsetof(lpb_cleanup_action, coordinate_space) == 336, "lpb_cleanup_action.coordinate_space offset mismatch");
static_assert(offsetof(lpb_cleanup_action, removal_mode) == 340, "lpb_cleanup_action.removal_mode offset mismatch");
static_assert(offsetof(lpb_cleanup_action, is_mandatory) == 344, "lpb_cleanup_action.is_mandatory offset mismatch");

static_assert(sizeof(lpb_extraction_output) == 16, "lpb_extraction_output size mismatch");
#endif
