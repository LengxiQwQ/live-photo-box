#include "media/image_converter.h"



#include "containers/heif_internal.h"



#include "media/hdr_image_exif_mapping.h"

#include "media/target_primary_observation.h"
#include "media/jpeg_observation.h"

#include "media/pixel_orientation.h"







#include "foundation/internal.h"



#include "media/heic_backend.h"



#include "media/jpeg_backend.h"



#include "media/media_inspector.h"



#include "platform/windows_filesystem.h"



#include "foundation/sha256_core.h"







#include <algorithm>



#include <array>



#include <cstring>



#include <filesystem>







namespace fs = std::filesystem;







namespace lpb::media {



namespace {



lpb_result fast_file_copy(lpb_context* context, const char* input_path, const char* output_path) noexcept {



    if (!context || !input_path || !output_path) return LPB_RESULT_INVALID_ARGUMENT;



    const fs::path source = utf8_to_path(input_path);



    const fs::path destination = utf8_to_path(output_path);



    windows_owned_output output;



    if (!output.create(destination, L"lpb-image-copy") || !output.copy_from_readonly(source)) {



        static_cast<void>(abort_owned_output_and_report(context, output,



            "Failed to stage image through an owned output."));



        return LPB_RESULT_INTERNAL_ERROR;



    }



    const lpb_result cancellation = lpb_context_check_cancelled(context);



    if (cancellation != LPB_RESULT_OK) {



        return abort_owned_output_and_report(context, output,



            "[Cancelled] Image copy was cancelled before publication.")



            ? cancellation : LPB_RESULT_INTERNAL_ERROR;



    }



    if (!output.publish_registered_no_replace(context, LPB_ARTIFACT_PRIMARY_IMAGE, destination)) {



        static_cast<void>(abort_owned_output_and_report(context, output,



            "Failed to copy image through an owned output."));



        return LPB_RESULT_INTERNAL_ERROR;



    }



    return LPB_RESULT_OK;



}







bool read_header(const windows_readonly_source& input, uint8_t (&header)[16]) noexcept {



    if (input.size() < 8) return false;



    const size_t to_read = static_cast<size_t>(std::min<uint64_t>(input.size(), sizeof(header)));



    return input.read_at(0, std::span<uint8_t>(header, to_read));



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



// Keep useful EXIF without publishing obsolete geometry or silently wiping metadata.
bool map_best_effort_exif(lpb_context* context, std::vector<uint8_t>& exif,
    const target_primary_observation& facts, size_t max_size = SIZE_MAX) {
    if (exif.empty()) return true;
    auto mapped = exif;
    if (map_image_exif_orientation(mapped, facts) && mapped.size() <= max_size) {
        exif.swap(mapped);
        return true;
    }
    mapped = exif;
    if (map_hdr_image_exif(context, mapped, facts) && mapped.size() <= max_size) {
        exif.swap(mapped);
        return true;
    }
    // Preserve the main TIFF (date, GPS, camera, lens, MakerNote) while omitting
    // incompatible IFD1 thumbnails and obsolete pre-rotation SubjectArea/SubjectLocation tags.
    mapped = exif;
    if (map_image_exif_orientation_best_effort(mapped, facts, max_size)) {
        exif.swap(mapped);
        return true;
    }
    return false;
}

} // namespace







lpb_result convert_image_file(lpb_context* context, const char* input_image_path, const char* output_image_path,



    lpb_image_container target_container, int32_t quality, int32_t* out_reencoded) noexcept {



    if (!context || !input_image_path || !output_image_path || paths_alias(input_image_path, output_image_path)) {



        if (context) set_error(context, "Image conversion requires distinct input and output paths.");



        return LPB_RESULT_INVALID_ARGUMENT;



    }



    if (out_reencoded) *out_reencoded = 0;



    const fs::path source_path = utf8_to_path(input_image_path);



    windows_readonly_source source_lease;



    uint8_t header[16]{};



    if (!source_lease.open(source_path) || !read_header(source_lease, header)) {



        set_error(context, "Cannot read the input image header.");



        return LPB_RESULT_INVALID_ARGUMENT;



    }



    const lpb_image_container source_container = detect_image_container(std::span<const uint8_t>(header, sizeof(header)));



    if (target_container != LPB_IMAGE_CONTAINER_JPEG && target_container != LPB_IMAGE_CONTAINER_HEIC) {



        set_error(context, "Only JPEG and HEIC targets are supported.");



        return LPB_RESULT_INVALID_ARGUMENT;



    }



    if (source_container == target_container && source_container != LPB_IMAGE_CONTAINER_UNKNOWN) {



        return fast_file_copy(context, input_image_path, output_image_path);



    }







    // GainMaps use their verified semantic converter. An unrelated auxiliary
    // image must not prevent supported conversion of the decoded primary.
    lpb_preservation_observation source_facts{};



    source_facts.struct_size = sizeof(source_facts);



    const lpb_result inspected = lpb_capture_preservation_observation(context, input_image_path,



        LPB_SOURCE_PROTOCOL_UNKNOWN, source_container, &source_facts);



    if (inspected != LPB_RESULT_OK) return inspected;



    const lpb_result early_cancel = lpb_context_check_cancelled(context);



    if (early_cancel != LPB_RESULT_OK) return early_cancel;



    if ((source_facts.flags & (LPB_POBS_HAS_GAINMAP_META |



        LPB_POBS_HAS_HEIC_GAINMAP_SEMANTIC | LPB_POBS_HEIC_AUX_AMBIGUOUS |



        LPB_POBS_CODESTREAM_ERROR)) != 0U) {



        set_error(context, "Ordinary image conversion requires a valid primary and the explicit semantic route for HDR/GainMap.");



        return LPB_RESULT_INVALID_ARGUMENT;



    }







    if (source_container == LPB_IMAGE_CONTAINER_JPEG && target_container == LPB_IMAGE_CONTAINER_HEIC) {

        std::vector<uint8_t> source_bytes;

        if (!source_lease.read_all_bounded(0, 100 * 1024 * 1024, source_bytes)) {

            set_error(context, "Cannot read source JPEG; no HEIC was created.");

            return LPB_RESULT_INVALID_ARGUMENT;

        }



        jpeg_rgb_image jpeg;

        const lpb_result decoded = decode_jpeg_rgb_bytes(context, source_bytes, jpeg);

        if (decoded != LPB_RESULT_OK) return decoded;



        if (!source_lease.verify_same_identity(source_path)) {

            set_error(context, "Input JPEG identity changed during conversion.");

            return LPB_RESULT_INVALID_ARGUMENT;

        }



        pixel_surface pixels{};

        pixels.width = jpeg.width;

        pixels.height = jpeg.height;

        pixels.channels = 3;

        pixels.signal_bit_depth = 8;

        pixels.storage_bit_depth = 8;

        pixels.stride = static_cast<uint64_t>(jpeg.width) * 3;

        pixels.color.has_icc = !jpeg.icc_profile.empty();

        pixels.color.icc_profile = std::move(jpeg.icc_profile);

        pixels.pixels = std::move(jpeg.pixels);



        target_primary_observation facts{};
        std::string obs_err;
        std::vector<uint8_t> exif;
        std::string xmp_str;
        if (observe_target_primary(source_bytes, facts, obs_err) && facts.container == LPB_IMAGE_CONTAINER_JPEG) {
            exif = facts.exif_payload;
            if (!map_best_effort_exif(context, exif, facts)) {
                set_error(context, "JPEG EXIF cannot be safely mapped to the oriented HEIC without discarding metadata; no output was created.");
                return LPB_RESULT_INVALID_ARGUMENT;
            }
            if (facts.orientation >= 1 && facts.orientation <= 8 &&
                !normalize_pixel_orientation(pixels, facts.orientation)) {
                set_error(context, "Failed to normalize image pixel orientation.");
                return LPB_RESULT_INTERNAL_ERROR;
            }
            xmp_str = facts.standard_xml;
        } else {
            memory_random_access memory{source_bytes};
            jpeg_observation jpeg_obs{};
            jpeg_observation_failure failure{};
            uint64_t bad = 0;
            if (!observe_jpeg(memory.view(), jpeg_obs, failure, bad, {true, true, true, true})) {
                set_error(context, "JPEG metadata observation failed before HEIC encoding; no output was created.");
                return LPB_RESULT_INVALID_ARGUMENT;
            }
            exif = jpeg_obs.exif_payload;
            facts.orientation = jpeg_obs.orientation;
            facts.width = jpeg_obs.width;
            facts.height = jpeg_obs.height;
            if (!map_best_effort_exif(context, exif, facts)) {
                set_error(context, "JPEG EXIF cannot be safely mapped to the oriented HEIC without discarding metadata; no output was created.");
                return LPB_RESULT_INVALID_ARGUMENT;
            }
            if (jpeg_obs.orientation >= 1 && jpeg_obs.orientation <= 8 &&
                !normalize_pixel_orientation(pixels, jpeg_obs.orientation)) {
                set_error(context, "Failed to normalize image pixel orientation.");
                return LPB_RESULT_INTERNAL_ERROR;
            }
            xmp_str = jpeg_obs.xmp;
        }

        const auto tiff = exif.size() > 6 ? std::span<const uint8_t>(exif).subspan(6) : std::span<const uint8_t>{};

        const auto xmp = std::span<const uint8_t>(reinterpret_cast<const uint8_t*>(xmp_str.data()), xmp_str.size());

        std::vector<uint8_t> encoded;

        const lpb_result status = encode_heic_primary_metadata_bytes(context, pixels, quality, tiff, xmp, encoded);

        if (status != LPB_RESULT_OK) return status;



        windows_owned_output out;

        const auto dest = utf8_to_path(output_image_path);

        if (!out.create(dest, L"lpb-heic", L".tmp", true) ||

            !out.write_all(encoded) || !out.flush() || !out.ready_to_consume() ||

            !out.publish_registered_no_replace(context, LPB_ARTIFACT_PRIMARY_IMAGE, dest)) {

            set_error(context, "Cannot publish converted HEIC image with metadata.");

            return LPB_RESULT_INTERNAL_ERROR;

        }



        if (out_reencoded) *out_reencoded = 1;

        return LPB_RESULT_OK;

    }







    if (source_container == LPB_IMAGE_CONTAINER_HEIC && target_container == LPB_IMAGE_CONTAINER_JPEG) {



        lpb_preservation_observation color_observation{};



        color_observation.struct_size = sizeof(color_observation);



        const lpb_result observation_result = lpb_media_capture_preservation_observation(



            context, input_image_path, LPB_SOURCE_PROTOCOL_UNKNOWN,



            LPB_IMAGE_CONTAINER_HEIC, &color_observation, true);



        if (observation_result != LPB_RESULT_OK) return observation_result;



        if ((color_observation.flags & LPB_POBS_ICC_PARSE_ERROR) != 0) {



            set_error(context, "HEIC primary color-property association is ambiguous or malformed.");



            return LPB_RESULT_INVALID_ARGUMENT;



        }







        pixel_surface pixels{};



        heic_image_facts facts{};



        const lpb_result decoded = decode_heic_primary_file(context, input_image_path, pixels, &facts);



        if (decoded != LPB_RESULT_OK) return decoded;



        if (!source_lease.verify_same_identity(source_path)) {



            set_error(context, "Input HEIC identity changed during conversion.");



            return LPB_RESULT_INVALID_ARGUMENT;



        }



        // A higher sample precision alone is not HDR. Do not relabel an
        // actual PQ/HLG signal as SDR without a color transform.
        constexpr uint16_t pq = 16, hlg = 18;
        if (pixels.color.has_nclx && (pixels.color.transfer == pq || pixels.color.transfer == hlg)) {
            set_error(context, "PQ/HLG HEIC requires HDR-to-SDR color conversion before ordinary JPEG encoding.");
            return LPB_RESULT_UNSUPPORTED;
        }

        const bool observed_icc = (color_observation.flags & LPB_POBS_HAS_ICC) != 0;



        const auto directly_representable_srgb = [](const pixel_color_facts& color) noexcept {
            return color.has_nclx && !color.has_icc && color.primaries == 1 && color.transfer == 13 &&
                (color.matrix == 0 || color.matrix == 1 || color.matrix == 5 || color.matrix == 6);
        };
        const bool srgb_nclx = directly_representable_srgb(facts.color) && directly_representable_srgb(pixels.color) &&
            facts.color.primaries == pixels.color.primaries && facts.color.transfer == pixels.color.transfer &&
            facts.color.matrix == pixels.color.matrix && facts.color.full_range == pixels.color.full_range;
        // Standard iOS/Android HEICs commonly carry BOTH an embedded ICC profile (e.g. Display P3)
        // AND an accompanying SDR nclx colr box; the embedded ICC profile is authoritative for JPEG.
        const bool sdr_nclx_with_icc = observed_icc &&
            !(facts.color.has_nclx && (facts.color.transfer == pq || facts.color.transfer == hlg)) &&
            !(pixels.color.has_nclx && (pixels.color.transfer == pq || pixels.color.transfer == hlg));
        if (((facts.color.has_nclx || pixels.color.has_nclx) && !srgb_nclx && !sdr_nclx_with_icc) ||



            facts.color.has_icc != observed_icc || pixels.color.has_icc != observed_icc ||



            (observed_icc && (!icc_profile_matches_observation(color_observation, facts.color.icc_profile) ||



                facts.color.icc_profile != pixels.color.icc_profile))) {



            set_error(context, "HEIC primary has unsupported NCLX or inconsistent/ambiguous ICC color facts for JPEG.");



            return LPB_RESULT_UNSUPPORTED;



        }



        std::vector<uint8_t> source_bytes;

        if (!source_lease.read_all_bounded(0, 100 * 1024 * 1024, source_bytes)) {

            set_error(context, "Cannot read the pinned HEIC metadata; no JPEG was created.");

            return LPB_RESULT_INVALID_ARGUMENT;

        }

        containers::heif_primary_properties primary_props{};

        std::string heif_err;

        if (!containers::observe_primary_item_properties(source_bytes, primary_props, heif_err)) {

            set_error(context, "Cannot resolve the HEIC primary metadata; no JPEG was created.");

            return LPB_RESULT_INVALID_ARGUMENT;

        }

        auto source_exif = std::move(primary_props.exif_payload);
        target_primary_observation observation{};
        observation.width = primary_props.width;
        observation.height = primary_props.height;
        observation.orientation = primary_props.orientation;
        if (!map_best_effort_exif(context, source_exif, observation, 65533u)) {
            set_error(context, "HEIC EXIF cannot be safely mapped to the oriented JPEG without discarding metadata; no output was created.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }

        // The primary decoder supplies tight, little-endian RGB for >8-bit
        // SDR. Quantize to JPEG precision without changing its color space.
        if (pixels.storage_bit_depth == 16) {
            const uint32_t max_sample = (1u << pixels.signal_bit_depth) - 1u;
            const size_t samples = pixels.pixels.size() / 2;
            for (size_t i = 0; i < samples; ++i) {
                const uint32_t value = uint32_t(pixels.pixels[2*i]) | (uint32_t(pixels.pixels[2*i+1]) << 8);
                pixels.pixels[i] = static_cast<uint8_t>((std::min(value, max_sample) * 255u + max_sample / 2u) / max_sample);
            }
            pixels.pixels.resize(samples);
        }

        const lpb_result encoded = encode_rgb_jpeg_file(context, output_image_path, pixels.width, pixels.height,



            pixels.pixels, quality, pixels.color.icc_profile, source_exif);



        if (encoded == LPB_RESULT_OK && out_reencoded) *out_reencoded = 1;



        return encoded;



    }







    set_error(context, "Input is not a supported JPEG or HEIC image container.");



    return LPB_RESULT_INVALID_ARGUMENT;



}



} // namespace lpb::media

