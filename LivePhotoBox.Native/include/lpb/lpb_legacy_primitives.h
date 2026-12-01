#pragma once

#include "lpb/lpb_inspect.h"
#include "lpb/lpb_convert.h"

#ifdef __cplusplus
extern "C" {
#endif

/*
 * Builds a vivo <= X200 JPEG payload from the complete UTF-8 `vivo{...}` JSON.
 * When replace_existing is non-zero, the last existing vivo tail within the
 * final 2 MiB is removed before the new tail is appended.
 */
LPB_API lpb_result LPB_CALL lpb_vivo_rewrite_image_metadata(
    lpb_context* context,
    const uint8_t* input,
    size_t input_size,
    const uint8_t* vivo_json,
    size_t vivo_json_size,
    int32_t replace_existing,
    uint8_t* output,
    size_t output_size,
    size_t* required_size);

/*
 * Replaces top-level vivoMediaExtInfo uuid boxes and appends the new vivo
 * metadata box, preserving the Legacy writer's stco/co64 adjustment behavior.
 */
LPB_API lpb_result LPB_CALL lpb_vivo_rewrite_video_metadata(
    lpb_context* context,
    const uint8_t* input,
    size_t input_size,
    const uint8_t* vivo_json,
    size_t vivo_json_size,
    uint8_t* output,
    size_t output_size,
    size_t* required_size);

/*
 * Builds the 60-byte HUAWEI Moving Photo tail marker.
 * prefix should be null-terminated (e.g. "v6_f").
 */
LPB_API lpb_result LPB_CALL lpb_huawei_build_tail(
    lpb_context* context,
    int32_t cover_frame,
    int32_t total_frames,
    uint64_t mp4_size,
    int32_t original_cover_ms,
    int32_t original_duration_ms,
    const char* prefix,
    uint8_t* output,
    size_t output_size,
    size_t* required_size);

/*
 * Patches a HEIC file's ftyp box to include the "tmap" compatible brand.
 * Modifies the data in-place. Requires at least 16 bytes.
 */
LPB_API lpb_result LPB_CALL lpb_huawei_patch_heic_ftyp(
    lpb_context* context,
    uint8_t* data,
    size_t data_size);

/*
 * Patches an MP4 file's ftyp brand and (c)too atom in-place for Huawei compatibility.
 * Modifies the data in-place without changing the size or offsets.
 */
LPB_API lpb_result LPB_CALL lpb_huawei_patch_mp4(
    lpb_context* context,
    uint8_t* data,
    size_t data_size);


LPB_API lpb_result LPB_CALL lpb_samsung_sef_parse(
    lpb_context* context,
    const uint8_t* input,
    size_t input_size,
    uint64_t* out_video_offset,
    uint64_t* out_video_size);


/*
 * Builds a complete Samsung SEF trailer for appending after image data.
 * JPEG: returns [tag_data | SEFH/SEFT].
 * HEIC: returns [mpvd box containing video + sefd box with tag_data + SEFH/SEFT].
 * video_data: raw MP4 video bytes.
 * is_heic: non-zero for HEIC output, zero for JPEG.
 * image_size: retained for ABI compatibility; HEIC mpv2 offsets are relative
 * to the emitted mpvd box and therefore start at byte 8.
 */
LPB_API lpb_result LPB_CALL lpb_samsung_sef_build_trailer(
    lpb_context* context,
    const uint8_t* video_data,
    size_t video_size,
    int32_t is_heic,
    uint64_t image_size,
    uint8_t* output,
    size_t output_size,
    size_t* out_written);

LPB_API lpb_result LPB_CALL lpb_mp4_strip_uuid_box(
    lpb_context* context,
    const uint8_t* input,
    size_t input_size,
    const uint8_t* user_type_16,
    uint8_t* output,
    size_t output_size,
    size_t* out_written);

LPB_API lpb_result LPB_CALL lpb_mp4_strip_stsd_tracks(
    lpb_context* context,
    const uint8_t* input,
    size_t input_size,
    const char** key_fragments,
    size_t fragment_count,
    uint8_t* output,
    size_t output_size,
    size_t* out_written);

LPB_API lpb_result LPB_CALL lpb_mp4_strip_mdta_keys(
    lpb_context* context,
    const uint8_t* input,
    size_t input_size,
    const char** name_starts,
    size_t name_starts_count,
    const char** name_contains,
    size_t name_contains_count,
    const char** value_contains,
    size_t value_contains_count,
    uint8_t* output,
    size_t output_size,
    size_t* out_written);

LPB_API lpb_result LPB_CALL lpb_jpeg_inject_xmp(
    lpb_context* context,
    const uint8_t* input,
    size_t input_size,
    const uint8_t* xmp_xml,
    size_t xmp_xml_size,
    uint8_t* output,
    size_t output_size,
    size_t* out_written);

/*
 * Strips Apple Live Photo proprietary EXIF MakerNote entries (e.g. 0x0011, 0x0017, 0x002b)
 * in-place for both JPEG and HEIC files.
 * Returns LPB_RESULT_OK on success or if MakerNote does not exist.
 */
LPB_API lpb_result LPB_CALL lpb_apple_strip_live_photo_entries(
    lpb_context* context,
    uint8_t* data,
    size_t data_size);

/*
 * Selectively strips Apple Live Photo proprietary EXIF MakerNote entries (e.g. 0x0011, 0x0017, 0x0025, 0x002b)
 * in-place for both JPEG and HEIC files according to the supplied authorized_tags array.
 * Only tags present in authorized_tags are stripped; all other MakerNote tags are strictly preserved.
 * The stripped tags are returned in out_stripped_tags up to max_stripped_tags, and out_stripped_count
 * receives the total number of stripped tags.
 */
LPB_API lpb_result LPB_CALL lpb_apple_strip_live_photo_entries_selective(
    lpb_context* context,
    uint8_t* data,
    size_t data_size,
    const uint16_t* authorized_tags,
    size_t authorized_count,
    uint16_t* out_stripped_tags,
    size_t max_stripped_tags,
    size_t* out_stripped_count);

/*
 * Overwrites the Apple MakerNote in-place with a minimal 70-byte block containing
 * the provided content_id (UUID). Used during merge/split if MakerNote already exists.
 */
LPB_API lpb_result LPB_CALL lpb_apple_write_content_identifier(
    lpb_context* context,
    uint8_t* data,
    size_t data_size,
    const char* content_id);

/*
 * Injects a constructed MakerNote into a JPEG's APP1 Exif segment.
 * Adjusts all TIFF/ExifIFD pointers internally.
 */
LPB_API lpb_result LPB_CALL lpb_apple_inject_makernote_jpeg(
    lpb_context* context,
    const uint8_t* input,
    size_t input_size,
    const uint8_t* makernote,
    size_t makernote_size,
    uint8_t* output,
    size_t output_size,
    size_t* out_written);

/*
 * Injects a constructed MakerNote into a HEIC file's Exif item.
 * If the new Exif data is larger than the original item's extent, it relocates
 * the Exif item payload to the end of the mdat box.
 */
LPB_API lpb_result LPB_CALL lpb_apple_inject_makernote_heic(
    lpb_context* context,
    const uint8_t* input,
    size_t input_size,
    const uint8_t* makernote,
    size_t makernote_size,
    uint8_t* output,
    size_t output_size,
    size_t* out_written);


/*
 * Legacy caller-facts extraction ABI retained for binary compatibility only.
 * It always returns LPB_RESULT_AUTHORITY_VIOLATION; production extraction must
 * use lpb_extract_media_with_plan below.
 */
LPB_API lpb_result LPB_CALL lpb_extract_media(
    lpb_context* context,
    const char* primary_path,
    const char* secondary_path,
    const lpb_source_media_facts* facts,
    const char* output_image_path,
    const char* output_video_path,
    const char* output_gainmap_path);


/*
 * Transcodes video natively.
 * If target codec is COPY or matches source codec, performs native stream remuxing.
 * Otherwise uses Windows Media Foundation with a software-forced policy.  The
 * versioned v2 API returns a POD diagnostic record; it never guesses hardware
 * selection from an encoder display name.
 */
LPB_API lpb_result LPB_CALL lpb_transcode_video_v2(
    lpb_context* context,
    const char* input_video_path,
    const char* output_video_path,
    lpb_video_container target_container,
    lpb_video_codec target_codec,
    int32_t crf,
    lpb_video_backend_diagnostics* out_diagnostics);


LPB_API lpb_result LPB_CALL lpb_discover_media_candidate_v1(
    lpb_context*, const char* source, lpb_media_candidate_v1*);

#ifdef __cplusplus
}
#endif
