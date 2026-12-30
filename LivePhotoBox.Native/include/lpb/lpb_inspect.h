#pragma once

#include "lpb/lpb_types.h"

#ifdef __cplusplus
extern "C" {
#endif

/* ========================================================================= */
/* Phase 02A: Media Inspection, Extraction, and Native Media Conversion      */
/* ========================================================================= */

typedef enum lpb_image_container
{
    LPB_IMAGE_CONTAINER_UNKNOWN = 0,
    LPB_IMAGE_CONTAINER_JPEG = 1,
    LPB_IMAGE_CONTAINER_HEIC = 2
} lpb_image_container;

/* Native codec facts only: item graph, Exif/XMP placement and vendor semantics
 * remain the responsibility of the project HEIF structural engine. */

typedef enum lpb_video_container
{
    LPB_VIDEO_CONTAINER_UNKNOWN = 0,
    LPB_VIDEO_CONTAINER_MP4 = 1,
    LPB_VIDEO_CONTAINER_MOV = 2
} lpb_video_container;

typedef enum lpb_video_codec
{
    LPB_VIDEO_CODEC_UNKNOWN = 0,
    LPB_VIDEO_CODEC_COPY = 1,
    LPB_VIDEO_CODEC_H264 = 2,
    LPB_VIDEO_CODEC_HEVC = 3
} lpb_video_codec;

typedef enum lpb_source_protocol
{
    LPB_SOURCE_PROTOCOL_UNKNOWN = 0,
    LPB_SOURCE_PROTOCOL_NON_LIVE = 1,
    LPB_SOURCE_PROTOCOL_GOOGLE_MICRO_VIDEO_V1 = 2,
    LPB_SOURCE_PROTOCOL_GOOGLE_MOTION_PHOTO_V2 = 3,
    LPB_SOURCE_PROTOCOL_OPPO_LIVE_PHOTO = 4,
    LPB_SOURCE_PROTOCOL_VIVO_X300 = 5,
    LPB_SOURCE_PROTOCOL_VIVO_LEGACY_DUAL = 6,
    LPB_SOURCE_PROTOCOL_SAMSUNG_JPEG = 7,
    LPB_SOURCE_PROTOCOL_SAMSUNG_HEIC = 8,
    LPB_SOURCE_PROTOCOL_HUAWEI_MOVING_PHOTO = 9,
    LPB_SOURCE_PROTOCOL_HONOR_MOVING_PHOTO = 10,
    LPB_SOURCE_PROTOCOL_APPLE_LIVE_PHOTO = 11
} lpb_source_protocol;


typedef struct lpb_image_item_facts
{
    uint32_t struct_size;
    int32_t is_present;
    lpb_image_container container;
    uint32_t width;
    uint32_t height;
    lpb_media_range file_range;
} lpb_image_item_facts;

typedef struct lpb_video_item_facts
{
    uint32_t struct_size;
    int32_t is_present;
    lpb_video_container container;
    lpb_video_codec codec;
    uint32_t width;
    uint32_t height;
    int32_t rotation_degrees;
    double duration_seconds;
    double fps;
    int32_t has_audio;
    lpb_media_range file_range;
    int32_t source_index;
} lpb_video_item_facts;


typedef struct lpb_gainmap_item_facts
{
    uint32_t struct_size;
    int32_t is_present;
    lpb_image_container container;
    int32_t representation;
    int32_t ownership;
    int32_t owner_artifact_role;
    uint32_t auxiliary_index;
    uint32_t item_id;
    lpb_media_range file_range;
    char relationship[64];
} lpb_gainmap_item_facts;

/* A GainMap fact must point at exactly one entry in source_media_facts. */
#define LPB_AUXILIARY_INDEX_NONE UINT32_MAX

typedef enum lpb_auxiliary_representation { LPB_AUX_REPRESENTATION_EMBEDDED = 0, LPB_AUX_REPRESENTATION_DETACHED = 1, LPB_AUX_REPRESENTATION_MATERIALIZED = 2 } lpb_auxiliary_representation;
typedef enum lpb_auxiliary_ownership { LPB_AUX_OWNER_PRIMARY = 0, LPB_AUX_OWNER_AUXILIARY = 1 } lpb_auxiliary_ownership;
typedef enum lpb_auxiliary_codec { LPB_AUX_CODEC_UNKNOWN = 0, LPB_AUX_CODEC_JPEG = 1, LPB_AUX_CODEC_HEVC = 2, LPB_AUX_CODEC_H264 = 3, LPB_AUX_CODEC_COPY = 4 } lpb_auxiliary_codec;
typedef enum lpb_preservation_carrier_kind { LPB_PRESERVATION_CARRIER_UNKNOWN = 0, LPB_PRESERVATION_CARRIER_SAMSUNG_SEF = 1, LPB_PRESERVATION_CARRIER_PROTOCOL_TRAILER = 2, LPB_PRESERVATION_CARRIER_CONTAINER_METADATA = 3, LPB_PRESERVATION_CARRIER_OPAQUE_FRAGMENT = 4 } lpb_preservation_carrier_kind;

#define LPB_HEIF_MAX_DEPENDENCIES 64u
#define LPB_HEIF_GRAPH_COMPLETE 0x00000001u
#define LPB_HEIF_GRAPH_DERIVED 0x00000002u
#define LPB_HEIF_GRAPH_SUPPORTED_DERIVED 0x00000004u

typedef struct lpb_auxiliary_item_facts
{
    uint32_t struct_size;
    int32_t is_present;
    lpb_image_container container;
    lpb_auxiliary_representation representation;
    lpb_auxiliary_ownership ownership;
    uint32_t item_id;
    lpb_media_range file_range;
    char relationship[64];
    lpb_auxiliary_codec codec;
    int32_t source_index;
    uint8_t sha256[32];
    char stable_identity[96];
    char owner_identity[96];
    char semantic[64];
    /* HEIF graph facts are appended to preserve the ABI-v5 prefix.  A
       descriptor range is not a standalone artifact; dependencies carry the
       complete derived/grid item graph needed for truthful representation. */
    char item_type[8];
    uint32_t graph_flags;
    uint32_t dependency_count;
    uint32_t dependency_item_ids[LPB_HEIF_MAX_DEPENDENCIES];
    uint64_t dependency_offsets[LPB_HEIF_MAX_DEPENDENCIES];
    uint64_t dependency_lengths[LPB_HEIF_MAX_DEPENDENCIES];
    char dependency_item_types[LPB_HEIF_MAX_DEPENDENCIES][8];
} lpb_auxiliary_item_facts;

typedef struct lpb_preservation_carrier_facts
{
    uint32_t struct_size;
    int32_t is_present;
    lpb_preservation_carrier_kind kind;
    int32_t source_index;
    int32_t artifact_role;
    lpb_image_container container;
    lpb_auxiliary_codec codec;
    lpb_media_range file_range;
    uint8_t sha256[32];
    char stable_identity[96];
    char owner_identity[96];
    char relationship[96];
    char semantic[96];
} lpb_preservation_carrier_facts;

typedef struct lpb_timing_facts
{
    uint32_t struct_size;
    uint32_t primary_timestamp_present; /* Uses the alignment padding in earlier versions. */
    int64_t cover_timestamp_us;
    int64_t primary_timestamp_us;
    int32_t cover_frame_index;
    int32_t total_frames;
} lpb_timing_facts;

typedef struct lpb_source_media_facts
{
    uint32_t struct_size;
    lpb_source_protocol protocol;
    lpb_image_item_facts primary_image;
    lpb_video_item_facts motion_video;
    lpb_gainmap_item_facts gain_map;
    lpb_timing_facts timing;
    /* Validated source-only bytes after the extracted media ranges.  This is
       zero for formats without a protocol tail. */
    lpb_media_range protocol_tail_range;
    char pairing_identifier[128];
    uint8_t primary_sha256[32];
    uint8_t secondary_sha256[32];
    int32_t has_secondary_source;
    uint32_t auxiliary_count;
    lpb_auxiliary_item_facts auxiliary_items[8];
    uint32_t preservation_carrier_count;
    lpb_preservation_carrier_facts preservation_carriers[8];
} lpb_source_media_facts;

/* Enumerates all HEIF auxiliary items that are formally related to the
   primary item through the item-reference graph.  A zero-capacity call is a
   count query.  No magic-byte/string scan is used as an authority. */
LPB_API lpb_result LPB_CALL lpb_heif_enumerate_auxiliary_items(
    lpb_context* context,
    const uint8_t* input,
    size_t input_size,
    lpb_auxiliary_item_facts* output_items,
    size_t output_capacity,
    size_t* output_count);

/*
 * High-level Native inspection of source media files.
 * Performs deep container parsing (JPEG APP segments, ISOBMFF box trees,
 * SEF trailers, MakerNotes, XMP) in memory/file streams to identify
 * protocol and calculate exact, non-overlapping media ranges.
 */
LPB_API lpb_result LPB_CALL lpb_inspect_media(
    lpb_context* context,
    const char* primary_path,
    const char* secondary_path,
    lpb_source_media_facts* out_facts);

/*
 * Inspector-issued extraction authority.  The returned handle is owned by
 * `context`, contains the complete confirmed facts and source identities, and
 * is single-use.  It cannot be constructed by a managed caller.
 */
LPB_API lpb_result LPB_CALL lpb_inspect_media_with_plan(
    lpb_context* context,
    const char* primary_path,
    const char* secondary_path,
    lpb_source_media_facts* out_facts,
    lpb_extraction_plan** out_plan,
    lpb_confirmed_residue* out_residues,
    size_t residues_capacity,
    size_t* out_residues_count,
    uint64_t* out_plan_generation);
// Independent image (1) or video with already-neutral primary (2). Same opaque authority gates.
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
    uint64_t* out_plan_generation);


/*
 * Locates the exact byte offset and length of an Exif item in a HEIF file's ISO-BMFF container.
 */
LPB_API lpb_result LPB_CALL lpb_heif_locate_exif_item(
    lpb_context* context,
    const uint8_t* input,
    size_t input_size,
    uint64_t* out_offset,
    uint64_t* out_length);

/*
 * Locates the exact byte offset and length of an XMP item in a HEIF file's ISO-BMFF container.
 * XMP items are identified by item_type 'mime' with content_type 'application/rdf+xml'.
 */
LPB_API lpb_result LPB_CALL lpb_heif_locate_xmp_item(
    lpb_context* context,
    const uint8_t* input,
    size_t input_size,
    uint64_t* out_offset,
    uint64_t* out_length);


typedef enum lpb_media_artifact_kind
{
    LPB_ARTIFACT_PRIMARY_IMAGE = 0,
    LPB_ARTIFACT_MOTION_VIDEO = 1,
    LPB_ARTIFACT_GAIN_MAP = 2,
    LPB_ARTIFACT_AUXILIARY_ITEM = 3,
    LPB_ARTIFACT_SOURCE_CONTAINER = 4,
    LPB_ARTIFACT_METADATA_CARRIER = 5
} lpb_media_artifact_kind;

typedef enum lpb_residue_structure_kind
{
    LPB_RESIDUE_XMP_PROPERTY = 0,
    LPB_RESIDUE_XMP_CONTAINER_ITEM = 1,
    LPB_RESIDUE_EXIF_MAKERNOTE_TAG = 2,
    LPB_RESIDUE_QUICKTIME_MDTA_KEY = 3,
    LPB_RESIDUE_QUICKTIME_METADATA_TRACK = 4,
    LPB_RESIDUE_ISOBMFF_BOX = 5,
    LPB_RESIDUE_HEIF_ITEM = 6,
    LPB_RESIDUE_HEIF_PROPERTY = 7,
    LPB_RESIDUE_SEF_ENTRY = 8,
    LPB_RESIDUE_PROTOCOL_TAIL_RANGE = 9,
    LPB_RESIDUE_UUID_BOX = 10
} lpb_residue_structure_kind;

typedef enum lpb_coordinate_space
{
    LPB_COORD_ORIGINAL_SOURCE_RANGE = 0,
    LPB_COORD_EXTRACTED_ARTIFACT_RANGE = 1,
    LPB_COORD_STRUCTURED_SELECTOR = 2
} lpb_coordinate_space;

typedef enum lpb_residue_removal_mode
{
    LPB_REMOVAL_DELETE = 0,
    LPB_REMOVAL_ZERO_FILL = 1,
    LPB_REMOVAL_REBUILD_CONTAINER = 2
} lpb_residue_removal_mode;

typedef struct lpb_confirmed_residue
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
    int32_t required_after_extraction;
} lpb_confirmed_residue;

LPB_API lpb_result LPB_CALL lpb_inspect_media_with_residues(
    lpb_context* context,
    const char* primary_path,
    const char* secondary_path,
    lpb_source_media_facts* out_facts,
    lpb_confirmed_residue* out_residues,
    size_t residues_capacity,
    size_t* out_residues_count);


/* Read-only candidate hint. Does not confirm a pair or grant any mutation
 * authority. All fields except struct_size/api_version are zero on failure. */
typedef struct lpb_pairing_hint_v1 {
    uint32_t struct_size, api_version, protocol, role;
    lpb_file_identity identity;
    uint8_t sha256[32];
    char identifier[128];
} lpb_pairing_hint_v1;
// Read-only candidate discovery. Always requires complete inspection before any
// processing; no hash, extraction plan, preservation proof or mutation authority.
// flags: 1=complete inspection required, 2=pairing candidate available.
typedef struct lpb_media_candidate_v1 {
    uint32_t struct_size, api_version, flags, protocol;
    uint32_t role, image_container, video_container, reserved;
    lpb_file_identity identity;
    uint64_t file_size, bytes_read, motion_offset, motion_length;
    char identifier[128];
} lpb_media_candidate_v1;
// v2 request: exactly one capability (1 Apple ID, 2 old vivo ID, 4 single-file marker).
// Same 224-byte POD; api_version=2; flags 4 marker, 8 incomplete, 16 read failure;
// reserved reports actual read calls. No fallback or execution authority.
LPB_API lpb_result LPB_CALL lpb_discover_media_candidate_v2(
    lpb_context*, const char* source, uint32_t capability, lpb_media_candidate_v1*);

LPB_API lpb_result LPB_CALL lpb_discover_pairing_hint_v1(
    lpb_context*, const char* source, lpb_pairing_hint_v1*);

/* Additive privacy-free native inspection failure subcode v1.
 * Existing result codes, lpb_inspection_status, and all *_v1 POD layouts stay
 * unchanged. Subcodes are strictly enum values (never paths or raw text). */
typedef enum lpb_inspection_subcode
{
    LPB_INSPECTION_SUBCODE_NONE = 0,
    /* HEIF structural / item-graph rejection subcodes */
    LPB_INSPECTION_SUBCODE_HEIF_DUP_META = 101,
    LPB_INSPECTION_SUBCODE_HEIF_DUP_META_CHILD = 102,
    LPB_INSPECTION_SUBCODE_HEIF_DUP_IPCO = 103,
    LPB_INSPECTION_SUBCODE_HEIF_DUP_IPMA = 104,
    LPB_INSPECTION_SUBCODE_HEIF_DUP_IPMA_ITEM = 105,
    LPB_INSPECTION_SUBCODE_HEIF_DUP_IPMA_ASSOC = 106,
    LPB_INSPECTION_SUBCODE_HEIF_MULTI_AUXC = 107,
    LPB_INSPECTION_SUBCODE_HEIF_DUP_INFE_ID = 108,
    LPB_INSPECTION_SUBCODE_HEIF_DUP_ILOC_ID = 109,
    LPB_INSPECTION_SUBCODE_HEIF_DUP_IREF_TARGET = 110,
    LPB_INSPECTION_SUBCODE_HEIF_DUP_DIMG_SOURCE = 111,
    LPB_INSPECTION_SUBCODE_HEIF_AUXL_MULTI_TARGET = 112,
    LPB_INSPECTION_SUBCODE_HEIF_AUXL_DUP_ITEM = 113,
    LPB_INSPECTION_SUBCODE_HEIF_AUXL_DUP_REL_TYPE = 114,
    LPB_INSPECTION_SUBCODE_HEIF_DIMG_CYCLE = 115,
    LPB_INSPECTION_SUBCODE_HEIF_DIMG_SHARED_DAG = 116,
    LPB_INSPECTION_SUBCODE_HEIF_DUP_GAINMAP_BIND = 117,
    /* Huawei / Honor protocol, timing, and JPEG prefix rejection subcodes */
    LPB_INSPECTION_SUBCODE_HW_FOOTER_VERSION_OR_PAD = 201,
    LPB_INSPECTION_SUBCODE_HW_FOOTER_LIVE_BOUNDS = 202,
    LPB_INSPECTION_SUBCODE_HW_VIDEO_ISOBMFF_RANGE = 203,
    LPB_INSPECTION_SUBCODE_HW_TIMING_COVERTIME_META = 204,
    LPB_INSPECTION_SUBCODE_HW_TIMING_TIMELINE = 205,
    LPB_INSPECTION_SUBCODE_HW_TIMING_COVER_SELECT = 206,
    LPB_INSPECTION_SUBCODE_HW_PREFIX_MPF_VENDOR_REJECT = 207,
    LPB_INSPECTION_SUBCODE_HW_PREFIX_UNCLASSIFIED_GAP = 208,
    LPB_INSPECTION_SUBCODE_HW_PREFIX_GAINMAP_PAD_NON_SEF = 209,
    LPB_INSPECTION_SUBCODE_HW_PREFIX_GAINMAP_OVERLAP = 210
} lpb_inspection_subcode;

LPB_API lpb_result LPB_CALL lpb_get_last_inspection_subcode_v1(
    lpb_context* context,
    uint32_t* out_subcode);

#ifdef __cplusplus
}

static_assert(sizeof(lpb_pairing_hint_v1) == 208, "pairing hint POD size mismatch");
static_assert(sizeof(lpb_media_candidate_v1) == 224, "media candidate POD size mismatch");
static_assert(offsetof(lpb_media_candidate_v1, identifier) == 96, "media candidate identifier offset mismatch");
static_assert(offsetof(lpb_pairing_hint_v1, identifier) == 80, "pairing hint identifier offset mismatch");

static_assert(sizeof(lpb_image_item_facts) == 40, "lpb_image_item_facts size mismatch");
static_assert(sizeof(lpb_video_item_facts) == 80, "lpb_video_item_facts size mismatch");

static_assert(sizeof(lpb_gainmap_item_facts) == 112, "lpb_gainmap_item_facts size mismatch");
static_assert(sizeof(lpb_auxiliary_item_facts) == 2208, "lpb_auxiliary_item_facts size mismatch");
static_assert(sizeof(lpb_preservation_carrier_facts) == 464, "lpb_preservation_carrier_facts size mismatch");
static_assert(offsetof(lpb_gainmap_item_facts, file_range) == 32, "lpb_gainmap_item_facts.file_range offset mismatch");
static_assert(offsetof(lpb_gainmap_item_facts, relationship) == 48, "lpb_gainmap_item_facts.relationship offset mismatch");
static_assert(sizeof(lpb_timing_facts) == 32, "lpb_timing_facts size mismatch");
static_assert(sizeof(lpb_source_media_facts) == 21872, "lpb_source_media_facts size mismatch");
static_assert(sizeof(lpb_confirmed_residue) == 348, "lpb_confirmed_residue size mismatch");

static_assert(offsetof(lpb_video_item_facts, source_index) == 72, "lpb_video_item_facts.source_index offset mismatch");
static_assert(offsetof(lpb_source_media_facts, gain_map) == 128, "lpb_source_media_facts.gain_map offset mismatch");
static_assert(offsetof(lpb_source_media_facts, timing) == 240, "lpb_source_media_facts.timing offset mismatch");
static_assert(offsetof(lpb_source_media_facts, primary_sha256) == 416, "lpb_source_media_facts.primary_sha256 offset mismatch");
static_assert(offsetof(lpb_source_media_facts, secondary_sha256) == 448, "lpb_source_media_facts.secondary_sha256 offset mismatch");
static_assert(offsetof(lpb_source_media_facts, has_secondary_source) == 480, "lpb_source_media_facts.has_secondary_source offset mismatch");
static_assert(offsetof(lpb_source_media_facts, auxiliary_count) == 484, "lpb_source_media_facts.auxiliary_count offset mismatch");
static_assert(offsetof(lpb_source_media_facts, preservation_carrier_count) == 18152, "lpb_source_media_facts.preservation_carrier_count offset mismatch");
#endif
