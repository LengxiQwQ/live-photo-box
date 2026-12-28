#include "media/video/video_internal.h"

namespace lpb::media {
using namespace video_detail;

namespace video_detail {
// Metadata receipt capture for streaming remux must not materialize mdat.
// Compact only authoritative movie/UUID boxes; tables are checked against the
// actual file's separate mdat ranges, never against placeholder payload bytes.
bool read_metadata_bytes(const lpb::random_access_reader& reader,
    std::vector<uint8_t>& bytes, std::vector<isobmff_media_data_range>& mdats) noexcept {
    bytes.clear(); mdats.clear();
    try {
        const auto boxes = ::scan_top_level_boxes(reader);
        uint64_t position = 0U;
        for (const auto& box : boxes) {
            if (box.offset != position || box.size < box.header_size || box.size > reader.length - position) return false;
            position += box.size;
            if (std::memcmp(box.type, "mdat", 4U) == 0) mdats.push_back({box.offset + box.header_size, position});
            if (std::memcmp(box.type, "moov", 4U) == 0 || std::memcmp(box.type, "uuid", 4U) == 0 ||
                std::memcmp(box.type, "ftyp", 4U) == 0) {
                if (box.size > (std::numeric_limits<size_t>::max)() - bytes.size()) return false;
                const size_t begin = bytes.size(); bytes.resize(begin + static_cast<size_t>(box.size));
                if (!reader.read_exact(box.offset, std::span<uint8_t>(bytes).subspan(begin))) return false;
            } else if (std::memcmp(box.type, "ftyp", 4U) != 0 && std::memcmp(box.type, "mdat", 4U) != 0 &&
                std::memcmp(box.type, "free", 4U) != 0 && std::memcmp(box.type, "skip", 4U) != 0 &&
                std::memcmp(box.type, "wide", 4U) != 0) return false;
        }
        if (position != reader.length || boxes.empty() || mdats.empty()) return false;
        constexpr uint8_t placeholder[] = {0, 0, 0, 8, 'm', 'd', 'a', 't'};
        bytes.insert(bytes.end(), std::begin(placeholder), std::end(placeholder));
        return true;
    } catch (...) { bytes.clear(); return false; }
}

bool read_moov_display_metadata_bytes(const lpb::random_access_reader& reader,
    std::vector<uint8_t>& bytes) noexcept {
    bytes.clear();
    try {
        const auto boxes = ::scan_top_level_boxes(reader);
        uint64_t position = 0U;
        bool has_moov = false;
        bool has_mdat = false;
        for (const auto& box : boxes) {
            if (box.offset != position || box.size < box.header_size || box.size > reader.length - position) return false;
            position += box.size;
            if (std::memcmp(box.type, "mdat", 4U) == 0) { has_mdat = true; continue; }
            if (std::memcmp(box.type, "moov", 4U) == 0) {
                if (has_moov) return false;
                has_moov = true;
            }
            if (std::memcmp(box.type, "moov", 4U) == 0 || std::memcmp(box.type, "ftyp", 4U) == 0) {
                if (box.size > 64ULL * 1024 * 1024 || box.size > (std::numeric_limits<size_t>::max)() - bytes.size()) return false;
                const size_t begin = bytes.size();
                bytes.resize(begin + static_cast<size_t>(box.size));
                if (!reader.read_exact(box.offset, std::span<uint8_t>(bytes).subspan(begin))) return false;
            }
        }
        if (position != reader.length || !has_moov || !has_mdat) return false;
        constexpr uint8_t placeholder[] = {0, 0, 0, 8, 'm', 'd', 'a', 't'};
        bytes.insert(bytes.end(), std::begin(placeholder), std::end(placeholder));
        return true;
    } catch (...) { bytes.clear(); return false; }
}

bool record_static_preservation(std::span<const uint8_t> source,
    std::span<const uint8_t> output, lpb_video_preservation_result_v1* result,
    std::span<const isobmff_media_data_range> source_mdats,
    std::span<const isobmff_media_data_range> output_mdats, bool auxiliary_copy,
    bool aperture_retired, bool hdr_degraded_to_sdr,
    bool compatible_source_extras) noexcept {
    isobmff_static_metadata_evidence evidence{};
    if (!capture_isobmff_static_metadata_evidence(source, output, evidence, source_mdats, output_mdats, nullptr,
            auxiliary_copy, false, aperture_retired, hdr_degraded_to_sdr, compatible_source_extras)) return false;
    if (result != nullptr) {
        result->source_box_count = evidence.box_count;
        result->verified_box_count = evidence.box_count;
        result->opaque_box_count = evidence.opaque_count;
        result->audio_box_count = evidence.audio_count;
        std::memcpy(result->source_sha256, evidence.source_sha256, 32U);
        std::memcpy(result->output_sha256, evidence.output_sha256, 32U);
        result->status = 1U;
    }
    return true;
}

lpb_result remux_video_reader(
    lpb_context* context,
    const lpb::random_access_reader& source,
    const char* output_video_path,
    lpb_video_container target_container,
    windows_owned_output* consumed_stage,
    std::span<const uint8_t> preservation_source,
    const std::vector<isobmff_mebx_track_facts>* preserved_mebx,
    const isobmff_video_presentation_timeline* expected_timeline,
    lpb_video_preservation_result_v1* out_preservation,
    lpb_video_preservation_result_v2* out_complete_proof) noexcept
{
    windows_owned_output output;
    auto fail_remux = [&](lpb_result result, const char* message) noexcept {
        return abort_owned_output_and_report(context, output, message)
            ? result : LPB_RESULT_INTERNAL_ERROR;
    };

    try {
    auto boxes = ::scan_top_level_boxes(source);
    if (boxes.empty()) {
        set_error(context, "No valid ISO-BMFF boxes found in input video.");
        return LPB_RESULT_INTERNAL_ERROR;
    }

    uint64_t scanned_size = 0;
    for (const auto& box : boxes) {
        if (box.offset != scanned_size || box.size < box.header_size || box.size > source.length - scanned_size) {
            set_error(context, "Input video contains a truncated or overlapping ISO-BMFF box.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        scanned_size += box.size;
    }
    if (scanned_size != source.length ||
        std::memcmp(boxes.front().type, "ftyp", 4) != 0 ||
        boxes.front().size < boxes.front().header_size + 8) {
        set_error(context, "Input video does not contain a complete ISO-BMFF range beginning with ftyp.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    // Structural pre-flight validation: must have moov and mdat
    bool has_moov = false;
    bool has_mdat = false;
    for (const auto& b : boxes) {
        if (std::memcmp(b.type, "moov", 4) == 0) has_moov = true;
        if (std::memcmp(b.type, "mdat", 4) == 0) has_mdat = true;
    }
    if (!has_moov || !has_mdat) {
        set_error(context, "Unsupported ISO-BMFF layout for zero-copy remux (missing moov or mdat).");
        return LPB_RESULT_INTERNAL_ERROR;
    }

    // Build target ftyp box
    std::vector<uint8_t> new_ftyp;
    if (target_container == LPB_VIDEO_CONTAINER_MOV) {
        // QuickTime: length=20, brand='qt  ', minor=0, compatible=['qt  ']
        new_ftyp = {
            0x00, 0x00, 0x00, 0x14,
            'f', 't', 'y', 'p',
            'q', 't', ' ', ' ',
            0x00, 0x00, 0x00, 0x00,
            'q', 't', ' ', ' '
        };
    } else {
        // MP4: length=24, brand='mp42', minor=0, compatible=['mp42', 'isom']
        new_ftyp = {
            0x00, 0x00, 0x00, 0x18,
            'f', 't', 'y', 'p',
            'm', 'p', '4', '2',
            0x00, 0x00, 0x00, 0x00,
            'm', 'p', '4', '2',
            'i', 's', 'o', 'm'
        };
    }

    // Determine old ftyp size and delta
    uint64_t old_ftyp_size = 0;
    if (std::memcmp(boxes[0].type, "ftyp", 4) == 0) {
        old_ftyp_size = boxes[0].size;
    }

    int64_t delta = static_cast<int64_t>(new_ftyp.size()) - static_cast<int64_t>(old_ftyp_size);
    bool source_quicktime=false;
    for(uint64_t position=boxes.front().offset+boxes.front().header_size;
        position+4<=boxes.front().offset+boxes.front().size;position+=4) {
        // ftyp minor-version is not a brand.
        if(position==boxes.front().offset+boxes.front().header_size+4)continue;
        std::array<uint8_t,4> brand{};if(!source.read_exact(position,brand))return LPB_RESULT_INVALID_ARGUMENT;
        if(std::memcmp(brand.data(),"qt  ",4)==0)source_quicktime=true;
    }
    const bool target_quicktime=target_container==LPB_VIDEO_CONTAINER_MOV;

    auto p_out = utf8_to_path(output_video_path);

    if (!output.create(p_out, L"lpb-remux", L".tmp", true)) {
        return fail_remux(LPB_RESULT_INVALID_ARGUMENT,
            "Cannot create an owned output video staging file for remux.");
    }

    // 1. Write new ftyp box
    if (!output.write_all(new_ftyp))
        return fail_remux(LPB_RESULT_INTERNAL_ERROR, "Failed to write remuxed ftyp.");

    // 2. Process and write remaining top-level boxes
    constexpr size_t chunk_buf_size = 1024 * 1024;
    std::vector<char> transfer_buf(chunk_buf_size);

    for (const auto& b : boxes) {
        if (lpb_context_check_cancelled(context) == LPB_RESULT_CANCELLED) {
            return fail_remux(LPB_RESULT_CANCELLED, "Video remux cancelled.");
        }

        if (std::memcmp(b.type, "ftyp", 4) == 0) {
            // Already replaced by new_ftyp
            continue;
        }

        if (std::memcmp(b.type, "moov", 4) == 0) {
            constexpr uint64_t kMaxRemuxMoovBytes = 64ULL * 1024ULL * 1024ULL;
            if (b.size > kMaxRemuxMoovBytes) {
                return fail_remux(LPB_RESULT_INVALID_ARGUMENT,
                    "Input video moov box exceeds maximum supported size (64 MiB) for remux.");
            }
            // Read moov, adjust chunk offsets, write moov
            std::vector<uint8_t> moov_data(static_cast<size_t>(b.size));
            if (!source.read_exact(b.offset, moov_data)) {
                return fail_remux(LPB_RESULT_INTERNAL_ERROR, "Failed to read moov during video remux.");
            }

            if (delta != 0) {
                if (!shift_chunk_offsets(moov_data, 0, old_ftyp_size, delta)) {
                    return fail_remux(LPB_RESULT_INTERNAL_ERROR, "ISO-BMFF chunk offset shift failed (underflow or corrupted table).");
                }
            }
            if(!map_remux_composition_versions(moov_data,source_quicktime,target_quicktime))
                return fail_remux(LPB_RESULT_INVALID_ARGUMENT,"Remux cannot represent composition offsets in the target container without changing time.");

            if (!output.write_all(moov_data))
                return fail_remux(LPB_RESULT_INTERNAL_ERROR, "Failed to write remuxed moov.");
        } else {
            // Stream-copy box (e.g. mdat, free, etc.)
            uint64_t remaining = b.size;
            while (remaining > 0) {
                if (lpb_context_check_cancelled(context) == LPB_RESULT_CANCELLED) {
                    return fail_remux(LPB_RESULT_CANCELLED, "Video remux cancelled.");
                }

                size_t to_read = static_cast<size_t>(std::min<uint64_t>(remaining, transfer_buf.size()));
                if (!source.read_exact(b.offset + b.size - remaining,
                        std::span<uint8_t>(reinterpret_cast<uint8_t*>(transfer_buf.data()), to_read))) {
                    return fail_remux(LPB_RESULT_INTERNAL_ERROR, "Failed to read a complete ISO-BMFF box during remux.");
                }

                if (!output.write_all(std::span<const uint8_t>(
                        reinterpret_cast<const uint8_t*>(transfer_buf.data()),
                        to_read)))
                    return fail_remux(LPB_RESULT_INTERNAL_ERROR, "Failed to write remuxed video.");
                remaining -= to_read;
            }
        }
    }

    lpb_video_item_facts remuxed_facts{};
    if (!output.ready_to_consume() ||
        probe_video_reader(context, output.reader(), &remuxed_facts) != LPB_RESULT_OK ||
        remuxed_facts.container != target_container) {
        return fail_remux(LPB_RESULT_INTERNAL_ERROR,
            "Remuxed video failed structural validation before publication.");
    }
    const lpb_result cancellation = lpb_context_check_cancelled(context);
    if (cancellation != LPB_RESULT_OK) return fail_remux(cancellation,
        "Video remux was cancelled before publication.");
    std::vector<uint8_t> metadata_source, metadata_output;
    std::vector<isobmff_media_data_range> source_mdats, output_mdats;
    std::vector<uint8_t> named_metadata;
    if (!read_metadata_bytes(source, metadata_source, source_mdats) ||
        !read_metadata_bytes(output.reader(), metadata_output, output_mdats) ||
        !map_isobmff_handler_names(metadata_source, metadata_output, named_metadata, source_mdats, output_mdats) ||
        named_metadata.size() != metadata_output.size())
        return fail_remux(LPB_RESULT_INVALID_ARGUMENT, "Unsupported: remux handler-name mapping is ambiguous.");
    // Names retain exactly their encoded byte count. Patch only the owned moov;
    // packet payloads and chunk addresses stay untouched, including large mdat.
    size_t named_position = 0U; bool patched_movie = false;
    const auto actual_boxes = ::scan_top_level_boxes(output.reader());
    while (named_position < named_metadata.size()) {
        isobmff_box_header box{};
        if (!try_read_box_header(named_metadata.data(), named_position, named_metadata.size(), box))
            return fail_remux(LPB_RESULT_INVALID_ARGUMENT, "Unsupported: mapped remux metadata is malformed.");
        if (std::memcmp(named_metadata.data() + named_position + 4U, "moov", 4U) == 0) {
            for (const auto& actual : actual_boxes) if (std::memcmp(actual.type, "moov", 4U) == 0) {
                if (patched_movie || actual.size != box.size ||
                    !output.write_at(actual.offset, std::span<const uint8_t>(named_metadata).subspan(named_position, box.size)))
                    return fail_remux(LPB_RESULT_INTERNAL_ERROR, "Remux could not map names in its exact owned movie.");
                patched_movie = true;
            }
        }
        named_position += box.size;
    }
    if (!patched_movie || !output.ready_to_consume())
        return fail_remux(LPB_RESULT_INTERNAL_ERROR, "Remux handler-name staging could not be flushed.");
    // Derive expected metadata from the pinned source independently of the
    // staged result. Only ftyp, structurally owned chunk addresses and handler
    // name representation are permitted to differ; every other byte is proved.
    try {
    std::vector<uint8_t> expected_metadata;
    size_t expected_position = 0U;
    while (expected_position < metadata_source.size()) {
        isobmff_box_header box{};
        if (!try_read_box_header(metadata_source.data(), expected_position, metadata_source.size(), box))
            return fail_remux(LPB_RESULT_INVALID_ARGUMENT, "Remux source metadata is malformed during byte proof.");
        const auto bytes = std::span<const uint8_t>(metadata_source).subspan(expected_position, box.size);
        if (std::memcmp(bytes.data()+4U,"ftyp",4U)==0)
            expected_metadata.insert(expected_metadata.end(),new_ftyp.begin(),new_ftyp.end());
        else {
            std::vector<uint8_t> changed(bytes.begin(),bytes.end());
            if (std::memcmp(bytes.data()+4U,"moov",4U)==0 && delta!=0 &&
                !shift_chunk_offsets(changed,0U,old_ftyp_size,delta))
                return fail_remux(LPB_RESULT_INVALID_ARGUMENT, "Remux expected chunk-address mapping failed.");
            if(std::memcmp(bytes.data()+4U,"moov",4U)==0&&
                !map_remux_composition_versions(changed,source_quicktime,target_quicktime))
                return fail_remux(LPB_RESULT_INVALID_ARGUMENT,"Remux expected composition-time mapping failed.");
            expected_metadata.insert(expected_metadata.end(),changed.begin(),changed.end());
        }
        expected_position+=box.size;
    }
    std::vector<uint8_t> expected_named;
    if (!map_isobmff_handler_names(metadata_source,expected_metadata,expected_named,source_mdats,output_mdats))
        return fail_remux(LPB_RESULT_INVALID_ARGUMENT, "Remux expected handler-name mapping failed.");
    std::span<const uint8_t> expected_movie;
    expected_position=0U;
    while (expected_position<expected_named.size()) {
        isobmff_box_header box{};
        if (!try_read_box_header(expected_named.data(),expected_position,expected_named.size(),box))
            return fail_remux(LPB_RESULT_INVALID_ARGUMENT, "Remux expected metadata is malformed.");
        if (std::memcmp(expected_named.data()+expected_position+4U,"moov",4U)==0)
            expected_movie=std::span<const uint8_t>(expected_named).subspan(expected_position,box.size);
        expected_position+=box.size;
    }
    if (!prove_remux_bytes(source,output.reader(),new_ftyp,expected_movie,[](void* state) {
            return lpb_context_check_cancelled(static_cast<lpb_context*>(state))!=LPB_RESULT_OK;
        },context))
        return fail_remux(lpb_context_check_cancelled(context)==LPB_RESULT_CANCELLED ? LPB_RESULT_CANCELLED : LPB_RESULT_INVALID_ARGUMENT,
            "Remux complete before/after byte proof failed; no publication.");
    } catch (...) {
        return fail_remux(LPB_RESULT_INTERNAL_ERROR,"Remux complete proof could not allocate its bounded metadata workspace.");
    }
    if (!read_metadata_bytes(source, metadata_source, source_mdats) ||
        !read_metadata_bytes(output.reader(), metadata_output, output_mdats) ||
        !record_static_preservation(preservation_source.empty() ? std::span<const uint8_t>(metadata_source) : preservation_source,
            metadata_output, out_preservation,
            preservation_source.empty() ? std::span<const isobmff_media_data_range>(source_mdats) : std::span<const isobmff_media_data_range>{},
            output_mdats,consumed_stage==nullptr) ||
        !validate_isobmff_mebx_stream_remux(metadata_source, source_mdats, source, metadata_output,
            output_mdats, output.reader(), [](void* state) {
                return lpb_context_check_cancelled(static_cast<lpb_context*>(state)) != LPB_RESULT_OK;
            }, context)) {
        const lpb_result cancelled = lpb_context_check_cancelled(context);
        return fail_remux(cancelled == LPB_RESULT_OK ? LPB_RESULT_INVALID_ARGUMENT : cancelled,
            "Unsupported: remux metadata graph/payload cannot be proven preserved before publication.");
    }
    if (consumed_stage == nullptr) {
        isobmff_video_presentation_timeline before{},after{};
        if(!inspect_isobmff_video_presentation_timeline(metadata_source,before,source_mdats)||
            !inspect_isobmff_video_presentation_timeline(metadata_output,after,output_mdats)||
            before.movie_timescale!=after.movie_timescale||before.media_timescale!=after.media_timescale||
            before.sample_count!=after.sample_count||before.visible_sample_count!=after.visible_sample_count||
            before.media_edit_start_ticks!=after.media_edit_start_ticks||
            before.leading_empty_duration_ticks!=after.leading_empty_duration_ticks||
            before.presentation_order.size()!=after.presentation_order.size())
            return fail_remux(LPB_RESULT_INVALID_ARGUMENT,"Copy remux could not prove the exact source/final presentation schedule.");
        for(size_t i=0;i<before.presentation_order.size();++i) {
            const auto& a=before.presentation_order[i];const auto& b=after.presentation_order[i];
            if(a.sample_index!=b.sample_index||a.presentation_time_ticks!=b.presentation_time_ticks||
                a.presentation_duration_ticks!=b.presentation_duration_ticks||a.visible!=b.visible||
                a.normalized_time_100ns!=b.normalized_time_100ns||a.duration_100ns!=b.duration_100ns)
                return fail_remux(LPB_RESULT_INVALID_ARGUMENT,"Copy remux changed a sample presentation time or duration.");
        }
    }
    if (consumed_stage != nullptr) {
        std::vector<uint8_t> remuxed_bytes;
        isobmff_video_presentation_timeline remuxed_timeline{};
        uint32_t failed_frame = 0U;
        if (preservation_source.empty() || expected_timeline == nullptr ||
            !read_all_bytes(output.reader(), remuxed_bytes) ||
            !validate_isobmff_static_metadata(preservation_source, remuxed_bytes) ||
            (preserved_mebx != nullptr && !preserved_mebx->empty() && !validate_isobmff_mebx_transplants(
                preservation_source, remuxed_bytes, *preserved_mebx)) ||
            !inspect_isobmff_video_presentation_timeline(remuxed_bytes, remuxed_timeline) ||
            !presentation_timing_within_source_frame_intervals(*expected_timeline, remuxed_timeline, failed_frame)) {
            return fail_remux(LPB_RESULT_INTERNAL_ERROR,
                "OutputValidation: final MOV staging did not retain exact metadata and source timing.");
        }
        // Dispose the consumed transcode staging before final MOV publication. A
        // cleanup failure must never become a reported failure after publish.
        if (!abort_owned_output_and_report(context, *consumed_stage, nullptr))
            return fail_remux(LPB_RESULT_INTERNAL_ERROR, nullptr);
        const lpb_result final_cancel = lpb_context_check_cancelled(context);
        if (final_cancel != LPB_RESULT_OK) return fail_remux(final_cancel,
            "Video remux was cancelled after staging cleanup and before publication.");
    }
    const lpb_result metadata_cancel = lpb_context_check_cancelled(context);
    if (metadata_cancel != LPB_RESULT_OK) return fail_remux(metadata_cancel,
        "Video remux was cancelled after metadata verification and before publication.");
    uint8_t source_digest[32]{},output_digest[32]{};
    if (out_complete_proof != nullptr) {
        if (consumed_stage != nullptr)
            return fail_remux(LPB_RESULT_INVALID_ARGUMENT,"A transcode staging cannot issue an original Copy proof.");
        const auto hash_reader = [&](const lpb::random_access_reader& reader,uint8_t* digest) {
            lpb::crypto::sha256_ctx hash; std::array<uint8_t,65536> buffer{};
            uint64_t position=0;
            while(position<reader.length) {
                if(lpb_context_check_cancelled(context)!=LPB_RESULT_OK)return false;
                const size_t count=static_cast<size_t>(std::min<uint64_t>(buffer.size(),reader.length-position));
                if(!reader.read_exact(position,std::span<uint8_t>(buffer).first(count)))return false;
                hash.update(buffer.data(),count);position+=count;
            }
            hash.finalize(digest);return true;
        };
        if(!hash_reader(source,source_digest)||!hash_reader(output.reader(),output_digest))
            return fail_remux(lpb_context_check_cancelled(context)==LPB_RESULT_CANCELLED?LPB_RESULT_CANCELLED:LPB_RESULT_INVALID_ARGUMENT,
                "Complete remux proof could not fingerprint its pinned source and staged output.");
    }
    const uint64_t complete_output_length=output.reader().length;
    if(lpb_context_check_cancelled(context)!=LPB_RESULT_OK)
        return fail_remux(LPB_RESULT_CANCELLED,"Video remux was cancelled after complete proof and before publication.");
    if (!output.publish_registered_no_replace(context, LPB_ARTIFACT_MOTION_VIDEO, p_out)) {
        return fail_remux(LPB_RESULT_INTERNAL_ERROR,
            "Failed to publish the owned remuxed video without replacing an existing artifact.");
    }
    if(out_complete_proof!=nullptr) {
        out_complete_proof->proof_kind=1;out_complete_proof->proof_flags=1;
        out_complete_proof->source_length=source.length;out_complete_proof->output_length=complete_output_length;
        std::memcpy(out_complete_proof->source_file_sha256,source_digest,32);
        std::memcpy(out_complete_proof->output_file_sha256,output_digest,32);
    }
    return LPB_RESULT_OK;
    } catch (...) {
        return fail_remux(LPB_RESULT_INTERNAL_ERROR,
            "Video remux failed due to an unexpected internal exception.");
    }
}
} // namespace video_detail

lpb_result remux_video_file(
    lpb_context* context,
    const char* input_video_path,
    const char* output_video_path,
    lpb_video_container target_container,
    lpb_video_preservation_result_v1* out_preservation,
    lpb_video_preservation_result_v2* out_complete_proof) noexcept
{
    if (!input_video_path || !output_video_path) {
        set_error(context, "Invalid arguments for video remux.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    if (paths_alias(input_video_path, output_video_path)) {
        set_error(context, "Video remux output must not overwrite its source file.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    auto p_in = utf8_to_path(input_video_path);
    windows_readonly_source in;
    if (!in.open(p_in)) {
        set_error(context, "Cannot open input video file for remux.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    if (in.size() < 16) {
        set_error(context, "Input video file too small.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    return remux_video_reader(context, in.reader(), output_video_path, target_container, nullptr, {}, nullptr, nullptr, out_preservation,out_complete_proof);
}

} // namespace lpb::media
