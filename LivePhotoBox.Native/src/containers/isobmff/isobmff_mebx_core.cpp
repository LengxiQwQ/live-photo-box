#include "containers/isobmff/isobmff_transplant_internal.h"

namespace lpb::media {

using namespace isobmff_detail;

bool inspect_isobmff_mebx_track(std::span<const uint8_t> data, bool& present,
    isobmff_mebx_track_facts& facts) noexcept {
    present = false;
    facts = {};
    try {
    file_record file{};
    if (!parse_file(data, file)) return false;
    track_record* mebx = nullptr;
    track_record* video = nullptr;
    if (!inspect_mebx(data, file, mebx, video)) return false;
    if (mebx == nullptr) return true;
    present = true;
    facts = facts_for(*mebx, video->track_id);
    return true;
    } catch (...) { present = false; facts = {}; return false; }
}

static bool validate_mebx_selected(std::span<const uint8_t> source,
    std::span<const uint8_t> output, const isobmff_mebx_track_facts& expected) noexcept;

static bool transplant_mebx_selected(std::span<const uint8_t> source,
    std::span<const uint8_t> stage_a, std::vector<uint8_t>& stage_b,
    uint32_t track_id, isobmff_mebx_track_facts& facts) noexcept {
    stage_b.clear();
    facts = {};
    try {
        file_record source_file{}, target_file{};
        if (!parse_file(source, source_file) || !parse_file(stage_a, target_file)) return false;
        const auto opaque=[](const auto& track){return !track.is_mebx&&std::memcmp(track.handler,"meta",4U)==0;};
        if(std::any_of(source_file.tracks.begin(),source_file.tracks.end(),opaque)||
            std::any_of(target_file.tracks.begin(),target_file.tracks.end(),opaque))return false;
        track_record* source_mebx = nullptr;
        track_record* source_video = nullptr;
        track_record* target_video = nullptr;
        std::vector<track_record*> source_tracks, target_tracks;
        if (!inspect_mebx_tracks(source, source_file, source_tracks, source_video) ||
            !inspect_mebx_tracks(stage_a, target_file, target_tracks, target_video) ||
            source_video == nullptr || target_video == nullptr) return false;
        for (auto* track : source_tracks) if (track->track_id == track_id) source_mebx = track;
        // A codec-transformed target does not inherit a source dependency by
        // copying its numeric ID. Only same-identity Copy remux supports cdep.
        if (source_mebx == nullptr || source_mebx->dependency_id_offset != 0U) return false;

        const uint32_t inserted_track_id = source_mebx->track_id;
        uint32_t maximum_track_id = 0U;
        for (const auto& track : target_file.tracks) {
            if (track.track_id == inserted_track_id || track.track_id > maximum_track_id) {
                if (track.track_id == inserted_track_id) return false;
                maximum_track_id = track.track_id;
            }
        }
        if (inserted_track_id == (std::numeric_limits<uint32_t>::max)()) return false;

        const size_t moov_size = target_file.moov_end - target_file.moov_start;
        const size_t track_size = source_mebx->end - source_mebx->start;
        if (source_mebx->start < source_file.moov_start || source_mebx->end > source_file.moov_end ||
            track_size > (std::numeric_limits<uint32_t>::max)() - 8U ||
            moov_size > (std::numeric_limits<uint32_t>::max)() - track_size ||
            target_file.moov_header_size != 8U || target_file.moov_end - target_file.moov_start > UINT32_MAX ||
            stage_a.size() > (std::numeric_limits<size_t>::max)() - track_size) return false;
        const size_t growth = track_size;
        const size_t expanded_moov_size = moov_size + growth;
        if (expanded_moov_size > UINT32_MAX || stage_a.size() > (std::numeric_limits<uint64_t>::max)() - growth) return false;

        isobmff_box_header mvhd{};
        size_t next_id_offset = 0;
        uint32_t current_next_id = 0;
        if (!mvhd_next_track_id(stage_a, target_file.moov_start, target_file.moov_end,
                mvhd, next_id_offset, current_next_id)) return false;
        const uint64_t required_next64 = std::max<uint64_t>(
            std::max<uint64_t>(static_cast<uint64_t>(maximum_track_id) + 1U,
                static_cast<uint64_t>(inserted_track_id) + 1U), current_next_id);
        if (required_next64 > UINT32_MAX) return false;

        std::vector<uint8_t> expanded_moov(
            stage_a.begin() + static_cast<ptrdiff_t>(target_file.moov_start),
            stage_a.begin() + static_cast<ptrdiff_t>(target_file.moov_end));
        if (expanded_moov.size() < 8U || read_u32(expanded_moov.data()) != expanded_moov.size()) return false;
        if (growth != 0U && !shift_chunk_offsets(expanded_moov, 0U,
                target_file.moov_end, static_cast<int64_t>(growth))) return false;
        write_u32(expanded_moov.data(), static_cast<uint32_t>(expanded_moov_size));
        const size_t target_mvhd_offset = next_id_offset - target_file.moov_start;
        if (target_mvhd_offset > expanded_moov.size() || expanded_moov.size() - target_mvhd_offset < 4U) return false;
        write_u32(expanded_moov.data() + target_mvhd_offset, static_cast<uint32_t>(required_next64));

        std::vector<uint8_t> copied_track(
            source.begin() + static_cast<ptrdiff_t>(source_mebx->start),
            source.begin() + static_cast<ptrdiff_t>(source_mebx->end));
        const size_t reference_offset = source_mebx->reference_id_offset - source_mebx->start;
        if (reference_offset > copied_track.size() || copied_track.size() - reference_offset < 4U ||
            !rebase_track_movie_durations(copied_track,
                source_file.movie_time_scale, target_file.movie_time_scale)) return false;
        write_u32(copied_track.data() + reference_offset, target_video->track_id);

        uint64_t payload_bytes = 0;
        for (const auto& chunk : source_mebx->sample_table.chunks) {
            if (payload_bytes > (std::numeric_limits<uint64_t>::max)() - chunk.size) return false;
            payload_bytes += chunk.size;
        }
        const uint64_t base_size = static_cast<uint64_t>(stage_a.size()) + growth;
        const uint64_t mdat_header_size = payload_bytes <= UINT32_MAX - 8U ? 8U : 16U;
        if (base_size > (std::numeric_limits<uint64_t>::max)() - mdat_header_size) return false;
        const uint64_t mdat_payload_start = base_size + mdat_header_size;
        uint64_t next_payload_offset = mdat_payload_start;
        for (size_t index = 0; index < source_mebx->sample_table.chunks.size(); ++index) {
            const auto& chunk = source_mebx->sample_table.chunks[index];
            const size_t field_absolute = source_mebx->sample_table.chunk_offsets_entries_start +
                index * source_mebx->sample_table.chunk_offset_width;
            if (field_absolute < source_mebx->start || field_absolute - source_mebx->start > copied_track.size() ||
                copied_track.size() - (field_absolute - source_mebx->start) < source_mebx->sample_table.chunk_offset_width) return false;
            const size_t field = field_absolute - source_mebx->start;
            if (source_mebx->sample_table.chunk_offset_width == 4U) {
                if (next_payload_offset > UINT32_MAX) return false;
                write_u32(copied_track.data() + field, static_cast<uint32_t>(next_payload_offset));
            } else if (source_mebx->sample_table.chunk_offset_width == 8U) {
                write_u64(copied_track.data() + field, next_payload_offset);
            } else {
                return false;
            }
            if (next_payload_offset > (std::numeric_limits<uint64_t>::max)() - chunk.size) return false;
            next_payload_offset += chunk.size;
        }
        if (next_payload_offset - mdat_payload_start != payload_bytes ||
            expanded_moov.size() > (std::numeric_limits<size_t>::max)() - copied_track.size()) return false;
        const size_t copied_track_start_in_moov = expanded_moov.size();
        expanded_moov.insert(expanded_moov.end(), copied_track.begin(), copied_track.end());

        const size_t shifted_mvhd_offset = target_mvhd_offset;
        if (shifted_mvhd_offset > expanded_moov.size() || expanded_moov.size() - shifted_mvhd_offset < 4U ||
            read_u32(expanded_moov.data() + shifted_mvhd_offset) != required_next64) return false;

        if (copied_track_start_in_moov != moov_size) return false;
        for (size_t index = 0; index < source_mebx->sample_table.chunks.size(); ++index) {
            const size_t field_absolute = source_mebx->sample_table.chunk_offsets_entries_start +
                index * source_mebx->sample_table.chunk_offset_width;
            const size_t field = copied_track_start_in_moov + (field_absolute - source_mebx->start);
            if (field > expanded_moov.size() || expanded_moov.size() - field < source_mebx->sample_table.chunk_offset_width) return false;
        }
        std::vector<uint8_t> payload;
        if (payload_bytes > (std::numeric_limits<size_t>::max)()) return false;
        payload.reserve(static_cast<size_t>(payload_bytes));
        for (const auto& chunk : source_mebx->sample_table.chunks) {
            if (chunk.offset > source.size() || chunk.size > source.size() - static_cast<size_t>(chunk.offset)) return false;
            payload.insert(payload.end(), source.begin() + static_cast<ptrdiff_t>(chunk.offset),
                source.begin() + static_cast<ptrdiff_t>(chunk.offset + chunk.size));
        }
        if (payload.size() != payload_bytes) return false;
        const uint64_t mdat_size = mdat_header_size + payload_bytes;
        std::vector<uint8_t> mdat;
        if (mdat_header_size == 8U) {
            mdat.resize(8U);
            write_u32(mdat.data(), static_cast<uint32_t>(mdat_size));
            std::memcpy(mdat.data() + 4U, "mdat", 4U);
        } else {
            mdat.resize(16U);
            write_u32(mdat.data(), 1U);
            std::memcpy(mdat.data() + 4U, "mdat", 4U);
            write_u64(mdat.data() + 8U, mdat_size);
        }
        if (payload.size() > (std::numeric_limits<size_t>::max)() - mdat.size()) return false;
        mdat.insert(mdat.end(), payload.begin(), payload.end());

        if (stage_a.size() > (std::numeric_limits<size_t>::max)() - growth ||
            stage_a.size() + growth > (std::numeric_limits<size_t>::max)() - mdat.size()) return false;
        stage_b.reserve(stage_a.size() + growth + mdat.size());
        size_t position = 0U;
        while (position < stage_a.size()) {
            isobmff_box_header box{};
            if (!try_read_box_header(stage_a.data(), position, stage_a.size(), box)) return false;
            if (position == target_file.moov_start) {
                stage_b.insert(stage_b.end(), expanded_moov.begin(), expanded_moov.end());
            } else {
                stage_b.insert(stage_b.end(), stage_a.begin() + static_cast<ptrdiff_t>(position),
                    stage_a.begin() + static_cast<ptrdiff_t>(position + box.size));
            }
            position += box.size;
        }
        stage_b.insert(stage_b.end(), mdat.begin(), mdat.end());
        file_record named_target{};
        if (!parse_file(stage_b, named_target) || !patch_handler_names(source, source_file, stage_b, named_target, true)) return false;
        const isobmff_mebx_track_facts expected_facts = facts_for(*source_mebx, target_video->track_id);
        if (!validate_mebx_selected(source, stage_b, expected_facts)) return false;
        file_record verified_target{};
        if (!parse_file(stage_b, verified_target)) return false;
        track_record* verified_target_mebx = nullptr;
        track_record* verified_target_video = nullptr;
        std::vector<track_record*> verified_tracks;
        if (!inspect_mebx_tracks(stage_b, verified_target, verified_tracks, verified_target_video)) return false;
        for (auto* track : verified_tracks) if (track->track_id == track_id) verified_target_mebx = track;
        if (
            verified_target_mebx == nullptr || verified_target_video == nullptr ||
            verified_target_mebx->start - verified_target.moov_start != copied_track_start_in_moov ||
            verified_target_mebx->end - verified_target_mebx->start != copied_track.size()) return false;
        facts = facts_for(*verified_target_mebx, verified_target_video->track_id);
        return true;
    } catch (...) {
        stage_b.clear();
        facts = {};
        return false;
    }
}

static bool validate_mebx_selected(std::span<const uint8_t> source,
    std::span<const uint8_t> output, const isobmff_mebx_track_facts& expected) noexcept {
    try {
        file_record source_file{}, output_file{};
        if (!parse_file(source, source_file) || !parse_file(output, output_file)) return false;
        const auto opaque=[](const auto& track){return !track.is_mebx&&std::memcmp(track.handler,"meta",4U)==0;};
        if(std::any_of(source_file.tracks.begin(),source_file.tracks.end(),opaque)||
            std::any_of(output_file.tracks.begin(),output_file.tracks.end(),opaque))return false;
        track_record* source_mebx = nullptr;
        track_record* source_video = nullptr;
        track_record* output_mebx = nullptr;
        track_record* output_video = nullptr;
        std::vector<track_record*> source_tracks, output_tracks;
        if (!inspect_mebx_tracks(source, source_file, source_tracks, source_video) ||
            !inspect_mebx_tracks(output, output_file, output_tracks, output_video)) return false;
        for (auto* track : source_tracks) if (track->track_id == expected.track_id) source_mebx = track;
        for (auto* track : output_tracks) if (track->track_id == expected.track_id) output_mebx = track;
        if (
            source_mebx == nullptr || output_mebx == nullptr || source_video == nullptr || output_video == nullptr ||
            source_mebx->dependency_id_offset != 0U || output_mebx->dependency_id_offset != 0U ||
            source_mebx->track_id != output_mebx->track_id ||
            source_mebx->time_scale != output_mebx->time_scale ||
            source_mebx->media_duration != output_mebx->media_duration ||
            source_mebx->sample_table.sample_count != output_mebx->sample_table.sample_count ||
            source_mebx->sample_table.chunk_offset_width != output_mebx->sample_table.chunk_offset_width ||
            source_mebx->sample_table.chunks.size() != output_mebx->sample_table.chunks.size() ||
            read_u32(output.data() + output_mebx->reference_id_offset) != output_video->track_id ||
            !compare_payloads(source, *source_mebx, output, *output_mebx)) return false;

        const auto actual = facts_for(*output_mebx, output_video->track_id);
        if (actual.track_id != expected.track_id ||
            actual.referenced_video_track_id != expected.referenced_video_track_id ||
            actual.time_scale != expected.time_scale || actual.media_duration != expected.media_duration ||
            actual.sample_count != expected.sample_count || actual.chunk_count != expected.chunk_count ||
            actual.payload_bytes != expected.payload_bytes) return false;

        std::vector<uint8_t> normalized_output_track(
            output.begin() + static_cast<ptrdiff_t>(output_mebx->start),
            output.begin() + static_cast<ptrdiff_t>(output_mebx->end));
        const size_t output_reference = output_mebx->reference_id_offset - output_mebx->start;
        const size_t source_reference = source_mebx->reference_id_offset - source_mebx->start;
        if (output_reference > normalized_output_track.size() ||
            normalized_output_track.size() - output_reference < 4U || source_reference != output_reference) return false;
        write_u32(normalized_output_track.data() + output_reference, source_video->track_id);
        for (size_t index = 0; index < source_mebx->sample_table.chunks.size(); ++index) {
            const size_t source_field = source_mebx->sample_table.chunk_offsets_entries_start +
                index * source_mebx->sample_table.chunk_offset_width;
            const size_t output_field = output_mebx->sample_table.chunk_offsets_entries_start +
                index * output_mebx->sample_table.chunk_offset_width;
            if (source_field < source_mebx->start || output_field < output_mebx->start ||
                source_field - source_mebx->start != output_field - output_mebx->start) return false;
            const size_t relative_field = output_field - output_mebx->start;
            const size_t width = output_mebx->sample_table.chunk_offset_width;
            if (relative_field > normalized_output_track.size() ||
                normalized_output_track.size() - relative_field < width) return false;
            std::memcpy(normalized_output_track.data() + relative_field,
                source.data() + source_field, width);
        }
        const size_t source_track_size = source_mebx->end - source_mebx->start;
        const size_t output_track_size = output_mebx->end - output_mebx->start;
        if (source_track_size != output_track_size ||
            !normalize_rebased_track_movie_durations(
                source.subspan(source_mebx->start, source_track_size),
                output.subspan(output_mebx->start, output_track_size),
                normalized_output_track, source_file.movie_time_scale, output_file.movie_time_scale)) return false;
        bool source_qt = false, output_qt = false;
        if (!quicktime_file(source, source_qt) || !quicktime_file(output, output_qt) ||
            !normalize_track_handler_names(output, *output_mebx, output_qt, source_qt, normalized_output_track)) return false;
        return normalized_output_track.size() == source_track_size &&
            std::memcmp(normalized_output_track.data(), source.data() + source_mebx->start,
                source_track_size) == 0;
    } catch (...) {
        return false;
    }
}

bool inspect_isobmff_mebx_tracks(std::span<const uint8_t> data,
    std::vector<isobmff_mebx_track_facts>& facts) noexcept {
    facts.clear();
    try {
        file_record file{};
        std::vector<track_record*> tracks;
        track_record* video = nullptr;
        if (!parse_file(data, file) || !inspect_mebx_tracks(data, file, tracks, video)) return false;
        for (const auto* track : tracks) facts.push_back(facts_for(*track, video->track_id));
        return true;
    } catch (...) { facts.clear(); return false; }
}

bool transplant_isobmff_mebx_track(std::span<const uint8_t> source,
    std::span<const uint8_t> stage_a, std::vector<uint8_t>& stage_b,
    isobmff_mebx_track_facts& facts) noexcept {
    stage_b.clear(); facts = {};
    bool source_present = false, target_present = false;
    isobmff_mebx_track_facts input{}, target{};
    if (!inspect_isobmff_mebx_track(source, source_present, input) || !source_present ||
        !inspect_isobmff_mebx_track(stage_a, target_present, target) || target_present) return false;
    return transplant_mebx_selected(source, stage_a, stage_b, input.track_id, facts);
}

bool validate_isobmff_mebx_transplant(std::span<const uint8_t> source,
    std::span<const uint8_t> output, const isobmff_mebx_track_facts& expected) noexcept {
    bool source_present = false, output_present = false;
    isobmff_mebx_track_facts input{}, actual{};
    return inspect_isobmff_mebx_track(source, source_present, input) && source_present &&
        inspect_isobmff_mebx_track(output, output_present, actual) && output_present &&
        validate_mebx_selected(source, output, expected);
}

bool validate_isobmff_mebx_transplants(std::span<const uint8_t> source,
    std::span<const uint8_t> output, std::span<const isobmff_mebx_track_facts> expected) noexcept {
    std::vector<isobmff_mebx_track_facts> original, actual;
    if (!inspect_isobmff_mebx_tracks(source, original) || !inspect_isobmff_mebx_tracks(output, actual) ||
        original.empty() || original.size() != actual.size() || original.size() != expected.size()) return false;
    for (size_t index = 0U; index < original.size(); ++index) {
        // Preserve ordered track identity as well as each complete track and payload.
        if (original[index].track_id != actual[index].track_id ||
            original[index].track_id != expected[index].track_id ||
            !validate_mebx_selected(source, output, expected[index])) return false;
    }
    return true;
}

bool transplant_isobmff_mebx_tracks(std::span<const uint8_t> source,
    std::span<const uint8_t> stage_a, std::vector<uint8_t>& stage_b,
    std::vector<isobmff_mebx_track_facts>& facts) noexcept {
    stage_b.clear(); facts.clear();
    try {
        std::vector<isobmff_mebx_track_facts> original, target;
        if (!inspect_isobmff_mebx_tracks(source, original) || original.empty() ||
            !inspect_isobmff_mebx_tracks(stage_a, target) || !target.empty()) return false;
        std::vector<uint8_t> current(stage_a.begin(), stage_a.end()), next;
        std::vector<isobmff_mebx_track_facts> moved_tracks;
        for (const auto& track : original) {
            isobmff_mebx_track_facts moved{};
            if (!transplant_mebx_selected(source, current, next, track.track_id, moved)) return false;
            moved_tracks.push_back(moved);
            current.swap(next);
        }
        if (!validate_isobmff_mebx_transplants(source, current, moved_tracks)) return false;
        facts.swap(moved_tracks);
        stage_b.swap(current);
        return true;
    } catch (...) { stage_b.clear(); facts.clear(); return false; }
}

bool validate_isobmff_mebx_stream_remux(std::span<const uint8_t> source_metadata,
    std::span<const isobmff_media_data_range> source_mdats, const lpb::random_access_reader& source,
    std::span<const uint8_t> output_metadata, std::span<const isobmff_media_data_range> output_mdats,
    const lpb::random_access_reader& output, bool (*cancelled)(void*), void* state) noexcept {
    try {
        isobmff_reader_observation strict_source{},strict_output{};
        isobmff_reader_diagnostic strict_error{};
        if((cancelled&&cancelled(state))||!inspect_isobmff_reader(source,true,strict_source,strict_error)||
            !inspect_isobmff_reader(output,true,strict_output,strict_error)||(cancelled&&cancelled(state)))return false;
        file_record a{}, b{};
        std::vector<track_record*> original, actual;
        track_record *av = nullptr, *bv = nullptr;
        if (!parse_file(source_metadata, a, source_mdats) || !parse_file(output_metadata, b, output_mdats) ||
            !inspect_mebx_tracks(source_metadata, a, original, av) ||
            !inspect_mebx_tracks(output_metadata, b, actual, bv) || original.size() != actual.size() ||
            a.movie_time_scale != b.movie_time_scale || a.movie_duration != b.movie_duration) return false;
        if(a.tracks.size()!=b.tracks.size()||!same_copy_track_graph(source_metadata,a,output_metadata,b))return false;
        for(size_t i=0;i<a.tracks.size();++i)
            if(a.tracks[i].track_id!=b.tracks[i].track_id||std::memcmp(a.tracks[i].handler,b.tracks[i].handler,4U)!=0)return false;
        std::vector<track_record*> source_aux,output_aux;
        if(!copy_additional_tracks(source_metadata,a,source_aux)||!copy_additional_tracks(output_metadata,b,output_aux)||
            source_aux.size()!=output_aux.size())return false;
        original.insert(original.end(),source_aux.begin(),source_aux.end());
        actual.insert(actual.end(),output_aux.begin(),output_aux.end());
        if (original.empty()) return true;
        const auto* primary_a=unique_video(a);const auto* primary_b=unique_video(b);
        if(primary_a==nullptr||primary_b==nullptr||primary_a->track_id!=primary_b->track_id)return false;
        bool source_qt = false, output_qt = false;
        if (!quicktime_file(source_metadata, source_qt) || !quicktime_file(output_metadata, output_qt)) return false;
        bool source_composition_qt=false,output_composition_qt=false;
        if(!quicktime_composition_file(source_metadata,source_composition_qt)||
            !quicktime_composition_file(output_metadata,output_composition_qt))return false;
        std::array<uint8_t, 64U * 1024U> x{}, y{};
        for (size_t i = 0U; i < original.size(); ++i) {
            const auto& s = *original[i]; const auto& t = *actual[i];
            if (s.track_id != t.track_id || s.end - s.start != t.end - t.start ||
                s.sample_table.chunk_offset_width != t.sample_table.chunk_offset_width ||
                s.sample_table.chunks.size() != t.sample_table.chunks.size()) return false;
            std::vector<uint8_t> normalized(output_metadata.begin() + t.start, output_metadata.begin() + t.end);
            std::vector<uint8_t> expected(source_metadata.begin()+s.start,source_metadata.begin()+s.end);
            for (size_t j = 0U; j < s.sample_table.chunks.size(); ++j) {
                const size_t sf = s.sample_table.chunk_offsets_entries_start + j * s.sample_table.chunk_offset_width;
                const size_t tf = t.sample_table.chunk_offsets_entries_start + j * t.sample_table.chunk_offset_width;
                const size_t width = t.sample_table.chunk_offset_width;
                if (sf < s.start || tf < t.start || sf - s.start != tf - t.start ||
                    tf - t.start > normalized.size() || width > normalized.size() - (tf - t.start)) return false;
                const auto& sc = s.sample_table.chunks[j]; const auto& tc = t.sample_table.chunks[j];
                if (sc.size != tc.size || sc.first_sample != tc.first_sample || sc.sample_count != tc.sample_count) return false;
                // Never erase an address merely because it falls in some mdat.
                // Both chunks must denote the same ordered mdat and exact
                // payload-relative offset before the address is normalized.
                const auto locate=[](const auto& ranges,const auto& chunk,size_t& owner,uint64_t& relative) {
                    size_t count=0;
                    for(size_t k=0;k<ranges.size();++k)if(chunk.offset>=ranges[k].start&&chunk.offset<ranges[k].end&&
                        chunk.size<=ranges[k].end-chunk.offset) {
                        ++count;owner=k;relative=chunk.offset-ranges[k].start;
                    }
                    return count==1;
                };
                size_t so=0,to=0;uint64_t sr=0,tr=0;
                if(!locate(a.mdats,sc,so,sr)||!locate(b.mdats,tc,to,tr)||so!=to||sr!=tr)return false;
                std::memcpy(normalized.data() + tf - t.start, source_metadata.data() + sf, width);
                uint64_t offset = 0U;
                while (offset < sc.size) {
                    if (cancelled != nullptr && cancelled(state)) return false;
                    const size_t count = static_cast<size_t>(std::min<uint64_t>(x.size(), sc.size - offset));
                    if (!source.read_exact(sc.offset + offset, std::span<uint8_t>(x).first(count)) ||
                        !output.read_exact(tc.offset + offset, std::span<uint8_t>(y).first(count)) ||
                        std::memcmp(x.data(), y.data(), count) != 0) return false;
                    offset += count;
                }
            }
            if (!normalize_track_handler_names(output_metadata, t, output_qt, source_qt, normalized) ||
                !map_remux_composition_versions(expected,source_composition_qt,false)||
                !map_remux_composition_versions(normalized,output_composition_qt,false)||normalized!=expected) return false;
        }
        return true;
    } catch (...) { return false; }
}

} // namespace lpb::media
