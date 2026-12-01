#pragma once

#include "lpb/lpb_inspect.h"

#ifdef __cplusplus
extern "C" {
#endif

typedef struct lpb_target_writer_plan lpb_target_writer_plan;

/* ABI14: synchronous read-only target observation. x64 alignment8 / Pack8.
 * Reader and user data are borrowed only until lpb_target_validate_v1 returns.
 * Generic status1 means structural media validity, not full bitstream decode.
 * Preservation/device remain NotEvaluated/NotRun (0). */
typedef lpb_result(LPB_CALL* lpb_target_read_at_v1)(void*,uint64_t,uint8_t*,uint32_t,uint32_t*);
typedef struct lpb_target_reader_v1 {
 uint32_t struct_size,version;
 uint64_t byte_length;
 void* user;
 lpb_target_read_at_v1 read_at;
 uint64_t reserved0,reserved1;
} lpb_target_reader_v1;
typedef struct lpb_target_validation_request_v1 {
 uint32_t struct_size,version,target_profile,target_version,media_format;
 uint32_t member_count,member_index,artifact_role;
 int64_t cover_timestamp_us;
 uint32_t cover_timestamp_present,expected_video_codec,expected_auxiliary_count,flags;
 uint64_t reserved;
} lpb_target_validation_request_v1;
typedef struct lpb_target_validation_result_v1 {
 uint32_t struct_size,version,structural_status,generic_media_status;
 uint32_t preservation_status,device_status,failure_category,failure_stage;
 uint32_t observed_target_profile,observed_target_version,observed_media_format,observed_video_codec;
 uint64_t observed_byte_length,primary_offset,primary_length,video_offset,video_length;
 int64_t observed_cover_timestamp_us;
 uint32_t cover_encoding,image_width,image_height,image_orientation;
 uint32_t video_width,video_height,video_orientation,observed_auxiliary_count,rule_id,reserved;
 uint64_t failure_byte_offset;
 uint8_t observed_sha256[32];
} lpb_target_validation_result_v1;
LPB_API lpb_result LPB_CALL lpb_target_validate_v1(lpb_context*,
 const lpb_target_validation_request_v1*,const lpb_target_reader_v1*,lpb_target_validation_result_v1*);

/* Explicit map from typed OutputProfile; never cast UI/source enum. */
typedef enum lpb_target_writer_profile_v1 {
 LPB_TARGET_GOOGLE_V1=1, LPB_TARGET_GOOGLE_V2=2, LPB_TARGET_OPPO=3,
 LPB_TARGET_VIVO_MODERN=4, LPB_TARGET_SAMSUNG=5, LPB_TARGET_HUAWEI=6,
 LPB_TARGET_APPLE=7, LPB_TARGET_VIVO_LEGACY=8, LPB_TARGET_FUSION=9
} lpb_target_writer_profile_v1;
/* format: 0 JpegMp4,1 JpegMov,2 HeicMp4,3 HeicMov,4 HeicMp4Hevc.
   role: 0 PrimaryImage,1 MotionVideo. Other roles unsupported in v1.
   container uses existing lpb_image_container / lpb_video_container by role.
   video_codec uses existing lpb_video_codec; PrimaryImage requires0 (actual
   primary image coding is observed Native, not guessed from a managed codec).
   identity/sha256 are expectations checked against actual full pinned file.
   No selectors, foreign temps, historical preservation flags or raw patches. */
typedef struct lpb_target_writer_artifact_v1 {
 uint32_t struct_size, version;                         /*0,4*/
 uint32_t role, container, video_codec, reserved;       /*8..20*/
 lpb_file_identity expected_identity;                  /*24,32 bytes*/
 uint8_t sha256[32];                                   /*56*/
 char path_utf8[1024];                                 /*88*/
} lpb_target_writer_artifact_v1;                        /*1112*/
typedef struct lpb_target_writer_request_v1 {
 uint32_t struct_size,version;                         /*0,4*/
 uint32_t target_profile,target_version,media_format;   /*8,12,16*/
 uint32_t artifact_count,reserved0,reserved1;           /*20,24,28*/
 const lpb_target_writer_artifact_v1* artifacts;        /*32*/
 int64_t cover_timestamp_us;                           /*40*/
 uint32_t cover_timestamp_present,reserved2;            /*48,52*/
 char staging_directory_utf8[1024];                    /*56*/
} lpb_target_writer_request_v1;                        /*1080*/
/* cover present0 requires value0, internally remains Unknown. present1 is a
   requested target cover which Native proves lies on observed video timeline.
   No historical VerifiedPreserved/Converted authority travels in this request.
   Foundation checks actual schedule/profile/structure and retains exact input
   leases/identities/hashes/fingerprint. Normalized semantic DTOs await family work.
   Strict preservation is the only v1 policy; no degradation flag is granted. */
typedef struct lpb_target_writer_output_v1 {
 uint32_t struct_size,version;                         /*0,4*/
 uint32_t artifact_role,artifact_index,target_profile,target_version; /*8..20*/
 uint64_t generation,stage_id,byte_length;              /*24,32,40*/
 lpb_file_identity identity;                           /*48*/
 uint8_t sha256[32],request_fingerprint[32];            /*80,112*/
} lpb_target_writer_output_v1;                         /*144*/
/* states Issued0,Claimed1,Succeeded2,Failed3,Cancelled4,ReleaseRequested5,ContentRejected6;
   failure None0,Unsupported1,Malformed2,Ambiguous3,Identity4,Io5,
   CleanupFailed6,Authority7,ContentRejected8. Failure details also in last_error. */
typedef struct lpb_target_writer_status_v1 {
 uint32_t struct_size,version,state,failure_category;
 uint32_t target_profile,output_count;
 uint64_t generation;
} lpb_target_writer_status_v1;                         /*32*/
/* ABI 20: state 6 / failure 8 is a sealed content-rejected candidate, never a
 * successful Writer proof. Only the candidate read-only APIs expose its bytes.
 * Existing output/read APIs continue to accept state 2 (validated) only. */
LPB_API lpb_result LPB_CALL lpb_target_writer_prepare_v1(lpb_context*,
 const lpb_target_writer_request_v1*,lpb_target_writer_plan**);
LPB_API lpb_result LPB_CALL lpb_target_writer_stage_v1(lpb_context*,lpb_target_writer_plan*);
LPB_API lpb_result LPB_CALL lpb_target_writer_get_outputs_v1(lpb_context*,lpb_target_writer_plan*,
 lpb_target_writer_output_v1*,uint32_t,uint32_t*,lpb_target_writer_status_v1*);
LPB_API lpb_result LPB_CALL lpb_target_writer_read_stage_v1(lpb_context*,lpb_target_writer_plan*,
 uint64_t,uint64_t,uint8_t*,uint32_t,uint32_t*);
LPB_API lpb_result LPB_CALL lpb_target_writer_get_candidates_v1(lpb_context*,lpb_target_writer_plan*,
 lpb_target_writer_output_v1*,uint32_t,uint32_t*,lpb_target_writer_status_v1*);
LPB_API lpb_result LPB_CALL lpb_target_writer_read_candidate_v1(lpb_context*,lpb_target_writer_plan*,
 uint64_t,uint64_t,uint8_t*,uint32_t,uint32_t*);
LPB_API lpb_result LPB_CALL lpb_target_writer_release_v1(lpb_context*,lpb_target_writer_plan*);

/* ABI15 additive target semantics. Old v1 PODs/entry signatures remain exact.
 * Aux representation1 Embedded,2 Detached,3 Both. Selector1 JPEG directory
 * ordinal,2 HEIF item ID; request0/id0 resolves a unique observed semantic
 * owner/range and freezes its actual selector before fingerprint/issuance.
 * Native re-observes owner/selector/semantic graph;
 * a caller range/hash never establishes semantic authority on its own.
 * materialized uses role0 image, whole-file identity/hash for Detached/Both;
 * Embedded requires its entire materialized record zero. owner_index is0.
 * Stable identity is diagnostic semantic identity, distinct from content SHA.
 * Strict preservation only, no arbitrary patch/strip/degradation permission. */
typedef struct lpb_target_auxiliary_v2 {
 uint32_t struct_size,version,representation,selector_kind,selector_id,owner_index;
 uint64_t embedded_offset,byte_length;
 uint8_t sha256[32];
 char stable_identity[128],owner_identity[128],semantic[32],relationship[96];
 lpb_target_writer_artifact_v1 materialized;
} lpb_target_auxiliary_v2;
typedef struct lpb_target_writer_request_v2 {
 uint32_t struct_size,version;
 lpb_target_writer_request_v1 base;
 int64_t primary_timestamp_us;
 uint32_t primary_timestamp_present,auxiliary_count;
 const lpb_target_auxiliary_v2* auxiliaries;
 char primary_identity[128];
 uint64_t reserved;
} lpb_target_writer_request_v2;
LPB_API lpb_result LPB_CALL lpb_target_writer_prepare_v2(lpb_context*,
 const lpb_target_writer_request_v2*,lpb_target_writer_plan**);

typedef struct lpb_target_auxiliary_expectation_v2 {
 uint32_t struct_size,version,semantic,container; /*1GainMap,2Original,3MiCameraSubimage,4MiCameraLensWatermark; container is owner format for embedded PNG*/
 uint64_t byte_length;
 uint8_t sha256[32];
} lpb_target_auxiliary_expectation_v2;
typedef struct lpb_target_validation_request_v2 {
 uint32_t struct_size,version;
 lpb_target_validation_request_v1 base;
 int64_t primary_timestamp_us;
 uint32_t primary_timestamp_present,auxiliary_count;
 const lpb_target_auxiliary_expectation_v2* auxiliaries;
 uint64_t reserved;
} lpb_target_validation_request_v2;
typedef struct lpb_target_auxiliary_observed_v2 {
 uint32_t semantic,container,selector_kind,selector_id;
 uint64_t byte_offset,byte_length;
 uint8_t sha256[32];
} lpb_target_auxiliary_observed_v2;
typedef struct lpb_target_validation_result_v2 {
 uint32_t struct_size,version;
 lpb_target_validation_result_v1 base;
 int64_t observed_primary_timestamp_us;
 uint32_t primary_timestamp_encoding,auxiliary_count;
 lpb_target_auxiliary_observed_v2 auxiliaries[2];
} lpb_target_validation_result_v2;
LPB_API lpb_result LPB_CALL lpb_target_validate_v2(lpb_context*,
 const lpb_target_validation_request_v2*,const lpb_target_reader_v1*,lpb_target_validation_result_v2*);
/* Writer callback destroy requests deferred destruction. Existing outer leases keep context alive; last lease finalizes once without callbacks, or transfers ownership to a synchronous external destroy waiter. Caller must not use context after outer operation returns from a callback that requested destroy. All five Writer APIs reject callback reentry. See native-design.md for exact lifetime-owner protocol. */



/* Opaque lineage can only be minted from a successfully consumed cleanup plan
 * and its Native creating-handle output registration. Ordinary manifest rows
 * or serialized observations cannot import this authority. */
typedef struct lpb_compound_primary_observation_v1 {
    uint32_t struct_size, version;
    uint64_t known_length, opaque_length;
    uint8_t opaque_sha256[32];
} lpb_compound_primary_observation_v1;
LPB_API lpb_result LPB_CALL lpb_compound_primary_from_cleanup_v1(lpb_context*,lpb_cleanup_plan*,
    uint64_t generation,const char* stage_path,uint64_t* proof_token);
// Additive v1 entry: materialize the proof-bound opaque suffix into a closed
// self-relative ordinary-record wrapper. The registered output evidence binds
// its exact file identity/length/hash; no old ABI structure layout changes.
LPB_API lpb_result LPB_CALL lpb_compound_primary_materialize_records_v1(lpb_context*,uint64_t proof_token,
    const char* source_path,const char* output_path);
LPB_API lpb_result LPB_CALL lpb_compound_primary_inspect_v1(lpb_context*,uint64_t proof_token,
    const char* path,lpb_source_media_facts*,lpb_compound_primary_observation_v1*);
LPB_API lpb_result LPB_CALL lpb_compound_primary_release_v1(uint64_t proof_token);
LPB_API lpb_result LPB_CALL lpb_compound_primary_gainmap_v1(lpb_context*,uint64_t proof_token,
    const char* path,const char* materialized_gainmap_path,lpb_gainmap_metadata_v1*);

typedef struct lpb_target_writer_request_v3 {
    uint32_t struct_size, version;
    lpb_target_writer_request_v2 base;
    uint64_t compound_primary_token;
    uint64_t reserved;
} lpb_target_writer_request_v3;
LPB_API lpb_result LPB_CALL lpb_target_writer_prepare_v3(lpb_context*,
    const lpb_target_writer_request_v3*,lpb_target_writer_plan**);

typedef struct lpb_target_validation_request_v3 {
    uint32_t struct_size, version;
    lpb_target_validation_request_v2 base;
    lpb_compound_primary_observation_v1 compound;
    uint64_t reserved;
} lpb_target_validation_request_v3;
LPB_API lpb_result LPB_CALL lpb_target_validate_v3(lpb_context*,
    const lpb_target_validation_request_v3*,const lpb_target_reader_v1*,lpb_target_validation_result_v2*);

/* Ordinary self-relative metadata is a separate actual artifact, not an
 * auxiliary media append instruction. Version one supports one primary-owned
 * complete record block. Existing Writer/Validator versions keep their scope. */
typedef struct lpb_target_ordinary_metadata_v1 {
    uint32_t struct_size,version,kind,owner_index,flags,reserved;
    char stable_identity[128],owner_identity[128],semantic[32],relationship[96];
    lpb_target_writer_artifact_v1 materialized;
} lpb_target_ordinary_metadata_v1;
typedef struct lpb_target_writer_request_v4 {
    uint32_t struct_size,version;
    lpb_target_writer_request_v3 base;
    uint32_t metadata_count,reserved;
    const lpb_target_ordinary_metadata_v1* metadata;
    uint64_t reserved_tail;
} lpb_target_writer_request_v4;
LPB_API lpb_result LPB_CALL lpb_target_writer_prepare_v4(lpb_context*,
    const lpb_target_writer_request_v4*,lpb_target_writer_plan**);

typedef struct lpb_target_ordinary_metadata_expectation_v1 {
    uint32_t struct_size,version,kind,owner_index,flags,reserved;
    uint64_t byte_length;
    uint8_t sha256[32];
} lpb_target_ordinary_metadata_expectation_v1;
typedef struct lpb_target_validation_request_v4 {
    uint32_t struct_size,version;
    lpb_target_validation_request_v3 base;
    uint32_t metadata_count,reserved;
    const lpb_target_ordinary_metadata_expectation_v1* metadata;
    uint64_t reserved_tail;
} lpb_target_validation_request_v4;
typedef struct lpb_target_ordinary_metadata_observed_v1 {
    uint32_t kind,owner_index;
    uint64_t byte_length;
    uint8_t sha256[32];
    uint32_t chunk_count,container;
} lpb_target_ordinary_metadata_observed_v1;
typedef struct lpb_target_validation_result_v3 {
    uint32_t struct_size,version;
    lpb_target_validation_result_v2 base;
    uint32_t metadata_preservation_status,metadata_count; /* 0 unknown, 1 verified */
    lpb_target_ordinary_metadata_observed_v1 metadata;
    uint64_t reserved;
} lpb_target_validation_result_v3;
LPB_API lpb_result LPB_CALL lpb_target_validate_v4(lpb_context*,
    const lpb_target_validation_request_v4*,const lpb_target_reader_v1*,lpb_target_validation_result_v3*);

#ifdef __cplusplus
}
#endif
