#pragma once

#include <cstdint>
#include <span>
#include <vector>
#include <string>
#include "containers/isobmff.h"

namespace lpb::media {

bool inspect_isobmff_asset_inventory(const lpb::random_access_reader& reader, std::string& json) noexcept;

struct editor_video_metadata {
    std::string capture_time;
    std::string location;
    uint64_t movie_creation{};
    uint32_t audio_track_count{};
    bool audio_tracks_known{};
    std::string audio_formats;
};
bool read_editor_video_metadata(std::span<const uint8_t> video, editor_video_metadata& result) noexcept;
// Null means leave the field unchanged. Empty means remove it.
bool write_editor_video_metadata(std::span<const uint8_t> video, const char* time, const char* location,
    std::vector<uint8_t>& result) noexcept;
bool write_editor_video_metadata_v2(std::span<const uint8_t> video, const char* time, const char* location,
    bool strip_camera_model, std::vector<uint8_t>& result) noexcept;

struct isobmff_mebx_track_facts {
    uint32_t track_id{};
    uint32_t referenced_video_track_id{};
    uint32_t time_scale{};
    uint64_t media_duration{};
    uint32_t sample_count{};
    uint32_t chunk_count{};
    uint64_t payload_bytes{};
};

// Returns true for a well-formed file with either zero or one supported
// metadata track. A present track must use the unique `meta` handler / `mebx`
// sample-entry relationship and a single `cdsc` reference to its video track.
// Multiple, malformed, or unsupported mebx tracks fail closed.
bool inspect_isobmff_mebx_track(
    std::span<const uint8_t> data,
    bool& present,
    isobmff_mebx_track_facts& facts) noexcept;

// Add the exact source MEBX track to a newly encoded MP4 Stage A output. Sample
// payload bytes and media-time tables are copied verbatim; chunk offsets and a
// single cdsc video-track reference are relocated, and track/edit-list movie
// durations are rebased to Stage A's movie timescale. Stage B is re-read and
// its MEBX samples are compared with the source.
bool transplant_isobmff_mebx_track(
    std::span<const uint8_t> source,
    std::span<const uint8_t> stage_a,
    std::vector<uint8_t>& stage_b,
    isobmff_mebx_track_facts& facts) noexcept;

// Verify a materialized Stage B against the exact source track, including its
// track-local metadata/timing, source-to-output video reference, chunk map,
// and byte-for-byte sample payloads.
bool validate_isobmff_mebx_transplant(
    std::span<const uint8_t> source,
    std::span<const uint8_t> output,
    const isobmff_mebx_track_facts& expected) noexcept;

// Multi-track extension of the same strict graph and byte-preservation rules.
// Every mebx track must reference the unique video. IDs remain unique and
// ordered; Stage A must contain no deferred metadata track.
bool inspect_isobmff_mebx_tracks(std::span<const uint8_t> data,
    std::vector<isobmff_mebx_track_facts>& facts) noexcept;
bool transplant_isobmff_mebx_tracks(std::span<const uint8_t> source,
    std::span<const uint8_t> stage_a, std::vector<uint8_t>& stage_b,
    std::vector<isobmff_mebx_track_facts>& facts) noexcept;
bool validate_isobmff_mebx_transplants(std::span<const uint8_t> source,
    std::span<const uint8_t> output,
    std::span<const isobmff_mebx_track_facts> expected) noexcept;

// Preserve scoped UUID assets and offset-free QuickTime/ISO metadata at
// movie, video-track and unique audio-track scope.
// Unknown metadata graphs, duplicate keys/boxes and malformed aperture boxes
// fail closed. Encoded sample tables remain target-owned and are relocated.
// Compatible stream-copy only: preserve validated display geometry in the main
// video sample entry, without inheriting source metadata or auxiliary tracks.
bool remove_isobmff_clean_aperture(std::span<const uint8_t> stage, std::vector<uint8_t>& output) noexcept;
bool preserve_isobmff_copy_display_geometry(std::span<const uint8_t> source,
    std::span<const uint8_t> stage, std::vector<uint8_t>& output, bool& changed) noexcept;

// The color-managed encode does not yet map QuickTime track apertures.
bool supports_isobmff_color_conversion_geometry(std::span<const uint8_t> source) noexcept;
bool preserve_isobmff_copy_timing(std::span<const uint8_t> source,
    std::span<const uint8_t> stage, std::vector<uint8_t>& output, bool& changed, const char** failure = nullptr) noexcept;
// Internal audio-only staging and identity-bound replacement. Originals and
// unrelated sample tables/payloads remain source-owned.
bool isobmff_audio_tracks_requiring_aac(std::span<const uint8_t> source, std::vector<uint32_t>& ids) noexcept;
bool extract_isobmff_audio_track(std::span<const uint8_t> source, uint32_t id, std::vector<uint8_t>& output) noexcept;
bool replace_isobmff_audio_track(std::span<const uint8_t> source, uint32_t id,
    std::span<const uint8_t> encoded, std::vector<uint8_t>& output) noexcept;
// Repair-only replacement retains the original movie, audio and metadata
// tracks; only the unique video track/sample payload becomes newly encoded.
bool extract_isobmff_main_video(std::span<const uint8_t>,std::vector<uint8_t>&) noexcept;
bool replace_isobmff_main_video(std::span<const uint8_t> source,
    std::span<const uint8_t> encoded,std::vector<uint8_t>& output) noexcept;
bool combine_isobmff_video_audio(std::span<const uint8_t> video,
    std::span<const uint8_t> audio, std::vector<uint8_t>& output) noexcept;
bool preserve_isobmff_additional_tracks(std::span<const uint8_t> source,
    std::span<const uint8_t> stage, std::vector<uint8_t>& output, uint32_t rotation = 0U) noexcept;

struct isobmff_nominal_frame_rate {
    uint32_t num{30U};
    uint32_t den{1U};
};
// Derive a nominal encoder/VUI frame rate from observed visible samples and
// duration, rejecting bogus VFR delta-GCD rates (such as 150/1 on ~29.52fps
// QuickTime clips) while retaining accurate candidate rates when consistent.
isobmff_nominal_frame_rate compute_nominal_video_frame_rate(
    const isobmff_video_presentation_timeline& timeline,
    uint32_t candidate_num = 0U,
    uint32_t candidate_den = 0U) noexcept;
// Strip QuickTime-only scaffolding (tapt, minf/hdlr data handlers, and Apple
// live-photo/still-image-time mdta keys) from non-QuickTime MP4 containers,
// preserving ordinary device metadata (e.g. com.apple.quicktime.make/model).
bool strip_isobmff_mp4_quicktime_scaffolding(
    std::span<const uint8_t> input,
    std::vector<uint8_t>& output,
    bool& changed) noexcept;
// Normalize an MP4 video track's mdhd.timescale (default 90000), rescaling
// mdhd.duration, stts, optional ctts, and optional edts/elst media_time with
// cumulative-endpoint rounding so per-frame PTS and sample payloads stay exact.
bool normalize_isobmff_mp4_video_timescale(
    std::span<const uint8_t> input,
    std::vector<uint8_t>& output,
    bool& changed,
    uint32_t target_timescale = 90000U) noexcept;
bool preserve_isobmff_static_metadata(std::span<const uint8_t> source,
    std::span<const uint8_t> stage, std::vector<uint8_t>& output,
    bool& changed, const char** reason = nullptr, bool remove_aperture = false,
    bool hdr_degraded_to_sdr = false, bool compatible_source_extras = false) noexcept;
bool validate_isobmff_static_metadata(std::span<const uint8_t> source,
    std::span<const uint8_t> output, bool aperture_retired = false,
    bool hdr_degraded_to_sdr = false, bool compatible_source_extras = false) noexcept;
// Same-size, ftyp-directed QuickTime Pascal <-> ISO NUL handler-name mapping.
// Only owned metadata bytes are returned; no mdat is materialized or rewritten.
bool map_isobmff_handler_names(std::span<const uint8_t> source, std::span<const uint8_t> target,
    std::vector<uint8_t>& output, std::span<const isobmff_media_data_range> source_mdats = {},
    std::span<const isobmff_media_data_range> target_mdats = {}) noexcept;

struct isobmff_static_metadata_evidence {
    uint32_t box_count{};
    uint32_t opaque_count{};
    uint32_t audio_count{};
    uint8_t source_sha256[32]{};
    uint8_t output_sha256[32]{};
};
// Exact scoped source inventory versus actual staged output, including top,
// movie, unique video/audio metadata. Digests cover scope + complete box bytes.
// auxiliary_copy permits additional locally validated auxv / opaque mett tracks only for
// original Copy callers. It never extends public v1 digest scopes or counts;
// full additional track/payload transport remains a separate required publication gate.
bool capture_isobmff_static_metadata_evidence(std::span<const uint8_t> source,
    std::span<const uint8_t> output, isobmff_static_metadata_evidence& evidence,
    std::span<const isobmff_media_data_range> source_mdats = {},
    std::span<const isobmff_media_data_range> output_mdats = {},
    const char** rejection_reason = nullptr, bool auxiliary_copy = false,
    bool inspect_copy_only_movie_metadata = false, bool aperture_retired = false,
    bool hdr_degraded_to_sdr = false, bool compatible_source_extras = false) noexcept;

// Streaming Copy proof: validate actual MEBX/auxv/opaque mett tables/references against original
// file mdat ranges, normalize only relocated chunk offsets, compare complete
// tracks and referenced payload with bounded buffers before publication.
bool validate_isobmff_mebx_stream_remux(std::span<const uint8_t> source_metadata,
    std::span<const isobmff_media_data_range> source_mdats, const lpb::random_access_reader& source,
    std::span<const uint8_t> output_metadata, std::span<const isobmff_media_data_range> output_mdats,
    const lpb::random_access_reader& output, bool (*cancelled)(void*), void* state) noexcept;

} // namespace lpb::media
