#pragma once

#include "lpb/lpb_inspect.h"

#ifdef __cplusplus
extern "C" {
#endif

// Repair selected image metadata in a new output. Action and change
// bits: 1 removes confirmed thumbnails/previews, 2 aligns HEIF EXIF orientation.
// With null output the structural checks run in memory without writing.
LPB_API lpb_result LPB_CALL lpb_repair_image_exif(
    lpb_context* context, const char* source, const char* output,
    uint32_t actions, uint32_t* changed);


// Repair-only Samsung single-file normalization. Actions follow the existing
// repair toggles: 1 JPEG direction, 2 thumbnail cleanup, 4 HEIF direction,
// 8 main plus autoplay video direction. Null output performs diagnosis only.
typedef struct lpb_samsung_repair_request_v1 {
    uint32_t struct_size, api_version, actions, reserved;
    lpb_file_identity expected_identity;
    uint8_t source_sha256[32];
} lpb_samsung_repair_request_v1;
typedef struct lpb_samsung_repair_result_v1 {
    uint32_t struct_size, api_version, changed, reencoded;
    uint32_t image_orientation, main_rotation, autoplay_rotation, flags;
    char details[2048];
} lpb_samsung_repair_result_v1;
LPB_API lpb_result LPB_CALL lpb_repair_samsung_v1(lpb_context*, const char* source,
    const char* workspace_directory, const char* output,
    const lpb_samsung_repair_request_v1*, lpb_samsung_repair_result_v1*);

/* Repair-only Huawei single-file normalization. Same action bits as Samsung;
 * video is inspected and retained byte-for-byte, never transcoded. Null output
 * diagnoses. pending identifies selected actions that could not complete.
 * Source identity/hash remain mandatory for diagnosis and execution. */
typedef struct lpb_huawei_repair_request_v1 {
    uint32_t struct_size, api_version, actions, reserved;
    lpb_file_identity expected_identity;
    uint8_t source_sha256[32];
} lpb_huawei_repair_request_v1;
typedef struct lpb_huawei_repair_result_v1 {
    uint32_t struct_size, api_version, changed, pending;
    uint32_t image_orientation, main_rotation, reflection, metadata_changes;
    char details[2048];
} lpb_huawei_repair_result_v1;
LPB_API lpb_result LPB_CALL lpb_repair_huawei_v1(lpb_context*, const char* source,
    const char* output, const lpb_huawei_repair_request_v1*, lpb_huawei_repair_result_v1*);


/* Target Writer v1: x64 alignment8 / managed Pack8. Existing PODs unchanged. */

/* ========================================================================= */
/* P3 Preservation Observation — Native media fact capture                   */
/* ========================================================================= */

/* Length of a null-terminated hex SHA256 string (64 chars + null) */
#define LPB_POBS_SHA256_LEN 65

/* Presence flags (low 16 bits of lpb_preservation_observation.flags) */
#define LPB_POBS_HAS_EXIF         0x00000001u
#define LPB_POBS_HAS_GPS          0x00000002u
#define LPB_POBS_HAS_ICC          0x00000004u
#define LPB_POBS_HAS_MAKERNOTE    0x00000008u
#define LPB_POBS_HAS_XMP          0x00000010u
#define LPB_POBS_HAS_EXTENDED_XMP 0x00000020u
#define LPB_POBS_HAS_HEIC_AUX     0x00000040u
#define LPB_POBS_HAS_VIDEO_MDAT   0x00000080u
#define LPB_POBS_HAS_GAINMAP_META 0x00000100u
#define LPB_POBS_HAS_HEIC_GAINMAP_SEMANTIC 0x00000200u

/* Error/status flags (high 16 bits) — presence of these → UnableToVerify in C# */
#define LPB_POBS_EXIF_PARSE_ERROR    0x00010000u
#define LPB_POBS_ICC_PARSE_ERROR     0x00020000u
#define LPB_POBS_MAKERNOTE_MALFORMED 0x00040000u
#define LPB_POBS_XMP_MALFORMED       0x00080000u
#define LPB_POBS_HEIC_AUX_AMBIGUOUS  0x00100000u
#define LPB_POBS_CODESTREAM_ERROR    0x00200000u

typedef struct lpb_preservation_observation
{
    uint32_t struct_size;
    uint32_t flags;                        /* LPB_POBS_HAS_* | LPB_POBS_*_ERROR */

    /* Image codestream SHA256:
       JPEG: entropy-coded scan (SOS payload before EOI)
       HEIC: primary item payload */
    char image_codestream_sha256[LPB_POBS_SHA256_LEN];

    /* SHA256 of canonical IFD0 tags (excluding pointers 0x8769, 0x8825):
       Each entry serialized as: u16_tag_BE u16_type_BE u32_count_BE <value_bytes>
       sorted ascending by tag, then hashed. */
    char exif_ifd0_nonptr_sha256[LPB_POBS_SHA256_LEN];

    /* SHA256 of canonical ExifIFD tags (excluding MakerNote 0x927C),
       same serialization as above. */
    char exif_exif_ifd_sha256[LPB_POBS_SHA256_LEN];

    /* DateTimeOriginal (tag 0x9003) as ASCII string, null-terminated.
       Empty string if absent. */
    char datetime_original[32];

    /* Orientation tag (0x0112) value; 0 if absent. */
    uint16_t orientation;
    uint16_t _pad0;

    /* SHA256 of canonical GPS IFD tags (all tags, same serialization). */
    char gps_sha256[LPB_POBS_SHA256_LEN];

    /* SHA256 of reassembled ICC profile bytes:
       JPEG: reassemble all APP2 ICC chunks in sequence order
       HEIC: colr property body payload for primary item */
    char icc_sha256[LPB_POBS_SHA256_LEN];

    /* SHA256 of non-live-protocol MakerNote content:
       Apple (protocol_hint == LPB_SOURCE_PROTOCOL_APPLE_LIVE_PHOTO):
         hash canonical IFD entries excluding tags 0x0011, 0x0017, 0x0025, 0x002b
       All others: hash full MakerNote bytes.
       Empty string if no MakerNote or MakerNote malformed. */
    char makernote_nonlive_sha256[LPB_POBS_SHA256_LEN];

    /* SHA256 of XMP non-protocol content:
       Extract XMP from JPEG APP1 or HEIC XMP item,
       remove properties from live-protocol namespaces (see implementation notes),
       serialize remaining properties canonically, hash.
       hdrgm/GainMap namespaces are preserved in this hash.
       Set LPB_POBS_HAS_GAINMAP_META if hdrgm or GainMap properties found. */
    char xmp_nonprotocol_sha256[LPB_POBS_SHA256_LEN];

    /* SHA256 of extended XMP APP1 payloads (JPEG only):
       Concatenate all extended XMP APP1 segment payloads in document order, hash.
       Empty string if none present. */
    char extended_xmp_sha256[LPB_POBS_SHA256_LEN];

    /* HEIC auxiliary item relationship:
       primary_item_id: from pitm box
       aux_item_id: ID of the auxl-referenced auxiliary item
       aux_from/to_item_id: raw iref auxl fromId/toId
       aux_item_sha256: SHA256 of auxiliary item payload
       aux_type: null-terminated aux_type string from infe (e.g. "urn:mpeg:hevc:2015:auxid:1")
       LPB_POBS_HEIC_AUX_AMBIGUOUS set if duplicate/shadow iref, self-reference,
         or multiple candidate relations found. */
    uint32_t heic_primary_item_id;
    uint32_t heic_aux_item_id;
    uint32_t heic_aux_from_item_id;
    uint32_t heic_aux_to_item_id;
    char heic_aux_item_sha256[LPB_POBS_SHA256_LEN];
    char heic_aux_type[128];

    /* SHA256 of mdat payload (video artifact: stream mdat box contents).
       Empty string if not a video or mdat not found. */
    char video_mdat_sha256[LPB_POBS_SHA256_LEN];
} lpb_preservation_observation;

/*
 * Captures preservation-relevant media facts from a file as SHA256 fingerprints.
 * protocol_hint: used for vendor-specific MakerNote semantics (which tags are "live").
 * container_hint: LPB_IMAGE_CONTAINER_JPEG or LPB_IMAGE_CONTAINER_HEIC for images;
 *   LPB_IMAGE_CONTAINER_UNKNOWN for video (triggers mdat SHA mode).
 * All fields in out_observation are zero-initialized by the caller via struct_size.
 * Returns LPB_RESULT_OK on success (even if some optional regions not found).
 * Returns error only for fatal I/O failures (file not found, etc.).
 */
LPB_API lpb_result LPB_CALL lpb_capture_preservation_observation(
    lpb_context* context,
    const char* media_path,
    lpb_source_protocol protocol_hint,
    lpb_image_container container_hint,
    lpb_preservation_observation* out_observation);

/* Normalized visual orientation of a final image artifact. This is a separate,
   versioned semantic observation; it does not extend or reinterpret the
   EXIF-only orientation field in lpb_preservation_observation. */
#define LPB_IMAGE_ORIENTATION_API_V1 1u
#define LPB_IMAGE_ORIENTATION_STATUS_UNKNOWN 0u
#define LPB_IMAGE_ORIENTATION_STATUS_VERIFIED 1u
#define LPB_IMAGE_ORIENTATION_REFLECTION_NONE 0u
#define LPB_IMAGE_ORIENTATION_REFLECTION_HORIZONTAL 1u
#define LPB_IMAGE_ORIENTATION_EVIDENCE_UNKNOWN 0u
#define LPB_IMAGE_ORIENTATION_EVIDENCE_VERIFIED 1u

typedef struct lpb_image_orientation_observation_v1
{
    uint32_t struct_size;
    uint32_t api_version;
    uint32_t status;
    int32_t clockwise_rotation_degrees;
    uint32_t reflection;
    uint32_t rotation_evidence;
    uint32_t reflection_evidence;
    uint32_t reserved0;
} lpb_image_orientation_observation_v1;

/* Reads orientation from the final image's media semantics only. JPEG uses
   EXIF Orientation; HEIC uses irot/imir properties associated with the pitm
   primary item. The normalized convention applies clockwise rotation first,
   then optional horizontal reflection in display coordinates. container_hint
   identifies the expected image container and is checked against the signature. */
LPB_API lpb_result LPB_CALL lpb_observe_image_orientation_v1(
    lpb_context* context,
    const char* image_path,
    lpb_image_container container_hint,
    lpb_image_orientation_observation_v1* out_observation);

/* Final video timeline facts. Presence is independent of numeric zero. Source
   protocol time is promoted only after source/final presentation validation. */
#define LPB_NEUTRAL_TIMING_COVER_PRESENT 1u
#define LPB_NEUTRAL_TIMING_PRIMARY_PRESENT 2u
#define LPB_NEUTRAL_TIMING_COVER_FRAME_PRESENT 4u
#define LPB_NEUTRAL_TIMING_TOTAL_FRAMES_PRESENT 8u
#define LPB_NEUTRAL_TIMING_DURATION_PRESENT 16u
#define LPB_NEUTRAL_TIMING_SECONDARY_PRESENT 32u
#define LPB_NEUTRAL_TIMING_UNKNOWN 0
#define LPB_NEUTRAL_TIMING_EXPLICIT 1
#define LPB_NEUTRAL_TIMING_PROTOCOL_DEFAULT 2
#define LPB_NEUTRAL_TIMING_NOT_APPLICABLE 3
#define LPB_NEUTRAL_TIMING_VERIFIED_PRESERVED 1
#define LPB_NEUTRAL_TIMING_MAPPED 2

typedef struct lpb_neutral_timing_observation_v1 {
    uint32_t struct_size;
    uint32_t presence_flags;
    int32_t source_evidence;
    int32_t final_applicability;
    int64_t cover_timestamp_us;
    int64_t primary_timestamp_us;
    int32_t cover_frame_index;
    int32_t total_frames;
    int64_t final_duration_us;
    uint8_t primary_sha256[32];
    uint8_t secondary_sha256[32];
    uint8_t final_video_sha256[32];
} lpb_neutral_timing_observation_v1;

LPB_API lpb_result LPB_CALL lpb_observe_final_first_frame_v1(lpb_context*,const char*,int64_t*,uint8_t* sha256);
// Independently selected video timing, bound to source and final hashes.
// Same observation layout; no factory pair is inferred and no authority issued.
LPB_API lpb_result LPB_CALL lpb_observe_composition_timing_v1(lpb_context*,const char* primary,
    const char* selected_video,const char* final_video,lpb_neutral_timing_observation_v1*);
LPB_API lpb_result LPB_CALL lpb_observe_neutral_timing_v1(
    lpb_context* context, const char* primary_path, const char* secondary_path,
    const char* final_video_path, lpb_neutral_timing_observation_v1* out_observation);


/* Preservation Check Outcomes (Maps to C# PreservationCheckStatus) */
#define LPB_PRESERVATION_STATUS_VERIFIED_PRESERVED     0
#define LPB_PRESERVATION_STATUS_FAILED                 1
#define LPB_PRESERVATION_STATUS_UNABLE_TO_VERIFY       2
#define LPB_PRESERVATION_STATUS_NOT_APPLICABLE         3
#define LPB_PRESERVATION_STATUS_SEMANTICALLY_PRESERVED 4

#define LPB_DETACHED_GAINMAP_NOT_EXPECTED                0u
#define LPB_DETACHED_GAINMAP_EXPECTED_AND_VERIFIED       1u
#define LPB_DETACHED_GAINMAP_EXPECTED_MISSING_OR_CHANGED 2u

/* Category of preservation check */
typedef enum lpb_preservation_check_category {
    LPB_PCHECK_MEDIA_PAYLOAD = 1,
    LPB_PCHECK_EXIF = 2,
    LPB_PCHECK_ORIENTATION = 3,
    LPB_PCHECK_GPS = 4,
    LPB_PCHECK_ICC = 5,
    LPB_PCHECK_MAKERNOTE = 6,
    LPB_PCHECK_XMP_NON_TARGET = 7,
    LPB_PCHECK_EXTENDED_XMP = 8,
    LPB_PCHECK_HDR_GAINMAP = 9,
    LPB_PCHECK_HDR = 9,
    LPB_PCHECK_GAINMAP = 10,
    LPB_PCHECK_VIDEO_STREAMS = 11,
    LPB_PCHECK_AUDIO_STREAMS = 12,
    LPB_PCHECK_TIMING = 13
} lpb_preservation_check_category;

/* A single verdict */
typedef struct lpb_preservation_verdict {
    uint32_t category; /* lpb_preservation_check_category */
    uint32_t status;   /* LPB_PRESERVATION_STATUS_* */
    char details[256]; /* Human readable detail string generated by Native */
} lpb_preservation_verdict;

/*
 * Compares pre and post observations based on protocol rules and outputs a list of verdicts.
 *
 * detached_gainmap_state: explicit state of the expected detached GainMap
 * working artifact.  NotExpected is distinct from a missing or changed
 * artifact so tampering cannot become NotApplicable.
 * out_verdicts: Caller-allocated array to receive verdicts.
 * max_verdicts: Capacity of out_verdicts (recommend >= 16).
 * out_count: Number of verdicts populated.
 * out_overall_passed: Returns 1 if all applicable checks passed, 0 if any failed.
 */
LPB_API lpb_result LPB_CALL lpb_verify_preservation(
    lpb_context* context,
    const lpb_preservation_observation* pre,
    const lpb_preservation_observation* post,
    lpb_source_protocol protocol,
    uint32_t detached_gainmap_state,
    lpb_preservation_verdict* out_verdicts,
    size_t max_verdicts,
    size_t* out_count,
    uint8_t* out_overall_passed);

#ifdef __cplusplus
}

static_assert(sizeof(lpb_preservation_observation) == 844, "lpb_preservation_observation size mismatch");
static_assert(sizeof(lpb_image_orientation_observation_v1) == 32, "lpb_image_orientation_observation_v1 size mismatch");
static_assert(offsetof(lpb_image_orientation_observation_v1, api_version) == 4, "lpb_image_orientation_observation_v1.api_version offset mismatch");
static_assert(offsetof(lpb_image_orientation_observation_v1, status) == 8, "lpb_image_orientation_observation_v1.status offset mismatch");
static_assert(offsetof(lpb_image_orientation_observation_v1, clockwise_rotation_degrees) == 12, "lpb_image_orientation_observation_v1.clockwise_rotation_degrees offset mismatch");
static_assert(offsetof(lpb_image_orientation_observation_v1, reflection) == 16, "lpb_image_orientation_observation_v1.reflection offset mismatch");
static_assert(offsetof(lpb_image_orientation_observation_v1, rotation_evidence) == 20, "lpb_image_orientation_observation_v1.rotation_evidence offset mismatch");
static_assert(offsetof(lpb_image_orientation_observation_v1, reflection_evidence) == 24, "lpb_image_orientation_observation_v1.reflection_evidence offset mismatch");
static_assert(offsetof(lpb_image_orientation_observation_v1, reserved0) == 28, "lpb_image_orientation_observation_v1.reserved0 offset mismatch");
static_assert(sizeof(lpb_preservation_verdict) == 264, "lpb_preservation_verdict size mismatch");
#endif
