#pragma once

#include "containers/isobmff_mebx_transplant.h"
#include "containers/isobmff_video_profile.h"
#include "containers/remux_byte_proof.h"
#include "containers/isobmff_track_graph.h"
#include "containers/inline_transform_metadata.h"
#include "containers/inline_scene_metadata.h"
#include "containers/isobmff.h"
#include "foundation/sha256_core.h"
#include <algorithm>
#include <array>
#include <cstring>
#include <limits>
#include <numeric>
#include <string_view>

namespace lpb::media::isobmff_detail {

struct track_record {
    size_t start{};
    size_t end{};
    size_t stbl_start{};
    size_t stbl_box_start{};
    size_t stbl_end{};
    size_t sample_entry_offset{};
    uint32_t track_id{};
    uint32_t time_scale{};
    uint64_t media_duration{};
    char handler[4]{};
    bool is_mebx{};
    isobmff_sample_table_layout sample_table{};
    size_t reference_id_offset{};
    size_t dependency_id_offset{};
};

struct file_record {
    size_t moov_start{};
    size_t moov_end{};
    size_t moov_header_size{};
    uint32_t movie_time_scale{};
    uint64_t movie_duration{};
    std::vector<isobmff_media_data_range> mdats;
    std::vector<track_record> tracks;
};

struct movie_duration_field {
    size_t offset{};
    size_t width{};
};

using static_boxes = std::vector<isobmff_box_header>;

using header_projections = std::array<std::vector<uint8_t>, 9>;

uint32_t read_u32(const uint8_t* p) noexcept;
uint64_t read_u64(const uint8_t* p) noexcept;
void write_u32(uint8_t* p, uint32_t value) noexcept;
void write_u64(uint8_t* p, uint64_t value) noexcept;
bool box_type(std::span<const uint8_t> data, size_t start, const char type[4]) noexcept;
bool unique_child(std::span<const uint8_t> data, size_t start, size_t end,
    const char type[4], isobmff_box_header& result, size_t& result_start,
    bool required = true) noexcept;
bool quicktime_file(std::span<const uint8_t> data, bool& quicktime);
bool quicktime_composition_file(std::span<const uint8_t> data,bool& quicktime);
bool handler_name_bytes(std::span<const uint8_t> data, const isobmff_box_header& box,
    bool source_quicktime, bool target_quicktime, std::vector<uint8_t>& result);
bool track_handlers(std::span<const uint8_t> data, const track_record& track,
    std::array<isobmff_box_header, 2>& handlers);
bool normalize_track_handler_names(std::span<const uint8_t> data, const track_record& track,
    bool actual_quicktime, bool expected_quicktime, std::vector<uint8_t>& normalized);
bool normalize_mapped_track_handler_names(std::span<const uint8_t> source,const track_record& original,
    std::vector<uint8_t>& mapped,bool source_qt,bool target_qt);
bool read_track_id(std::span<const uint8_t> data, const isobmff_box_header& tkhd,
    uint32_t& track_id) noexcept;
bool read_media_timing(std::span<const uint8_t> data, const isobmff_box_header& mdhd,
    uint32_t& time_scale, uint64_t& duration) noexcept;
bool read_movie_timing(std::span<const uint8_t> data, const isobmff_box_header& mvhd,
    uint32_t& time_scale, uint64_t& duration) noexcept;
bool collect_track_movie_duration_fields(std::span<const uint8_t> track_data,
    std::vector<movie_duration_field>& fields);
bool rescale_movie_duration(uint64_t value, uint32_t source_time_scale,
    uint32_t target_time_scale, uint64_t& result) noexcept;
bool rescale_duration_ceil(uint64_t value, uint32_t source_time_scale,
    uint32_t target_time_scale, uint64_t& result) noexcept;
bool rescale_signed_time(int64_t value, uint32_t source_time_scale,
    uint32_t target_time_scale, int64_t& result) noexcept;
bool safe_add_i64(int64_t a, int64_t b, int64_t& result) noexcept;
bool safe_sub_i64(int64_t a, int64_t b, int64_t& result) noexcept;
bool safe_add_u64(uint64_t a, uint64_t b, uint64_t& result) noexcept;
uint64_t read_movie_duration_field(const uint8_t* data, size_t width) noexcept;
bool write_movie_duration_field(uint8_t* data, size_t width, uint64_t value) noexcept;
bool rebase_track_movie_durations(std::vector<uint8_t>& track_data,
    uint32_t source_time_scale, uint32_t target_time_scale);
bool normalize_rebased_track_movie_durations(std::span<const uint8_t> source_track,
    std::span<const uint8_t> output_track, std::vector<uint8_t>& normalized_output_track,
    uint32_t source_time_scale, uint32_t output_time_scale);
bool parse_sample_descriptions(std::span<const uint8_t> data, size_t stbl_start, size_t stbl_end,
    bool& is_mebx, size_t& mebx_entry_offset, uint32_t& description_count) noexcept;
bool local_data_reference(std::span<const uint8_t> data,const isobmff_box_header& minf,bool explicit_sizes=false);
bool self_contained_reference(std::span<const uint8_t> data, const isobmff_box_header& minf,
    const isobmff_box_header& codec, bool allow_implicit_local_metadata = false);
bool parse_track(std::span<const uint8_t> data, size_t trak_start, size_t trak_end,
    std::span<const isobmff_media_data_range> mdats, track_record& output, bool repair_empty_metadata = false) noexcept;
bool parse_file(std::span<const uint8_t> data, file_record& output,
    std::span<const isobmff_media_data_range> real_mdats = {}, bool repair_empty_metadata = false) noexcept;
bool same_copy_track_graph(std::span<const uint8_t> source,const file_record& a,
    std::span<const uint8_t> output,const file_record& b);
bool patch_handler_names(std::span<const uint8_t> source, const file_record& original,
    std::vector<uint8_t>& output, const file_record& actual, bool metadata_only, bool same_track_ids=false);
bool inspect_mebx_tracks(std::span<const uint8_t> data, file_record& file,
    std::vector<track_record*>& metadata, track_record*& video_track);
bool inspect_mebx(std::span<const uint8_t> data, file_record& file,
    track_record*& mebx_track, track_record*& video_track);
isobmff_mebx_track_facts facts_for(const track_record& track, uint32_t video_id) noexcept;
bool mvhd_next_track_id(std::span<const uint8_t> data, size_t moov_start, size_t moov_end,
    isobmff_box_header& mvhd, size_t& next_id_offset, uint32_t& next_id) noexcept;
bool compare_payloads(std::span<const uint8_t> source, const track_record& source_track,
    std::span<const uint8_t> target, const track_record& target_track) noexcept;
bool children_of(std::span<const uint8_t> data, size_t begin, size_t end, static_boxes& boxes);
bool offset_free_meta(std::span<const uint8_t> data, const isobmff_box_header& meta);
bool copy_inline_user_data(std::span<const uint8_t> data,const isobmff_box_header& box);
bool offset_free_static(std::span<const uint8_t> data, const isobmff_box_header& box,bool original_copy=false);
bool same_metadata_key(std::span<const uint8_t> a, const isobmff_box_header& x,
    std::span<const uint8_t> b, const isobmff_box_header& y);
bool static_inventory(std::span<const uint8_t> data, size_t begin, size_t end,
    bool video, static_boxes& inventory, bool top = false, bool movie = false,bool original_copy=false);
const track_record* unique_video(const file_record& file);
bool hdr_static_inventory(std::span<const uint8_t> data, const track_record& video, static_boxes& found);
bool same_static(std::span<const uint8_t> source, const static_boxes& a,
    std::span<const uint8_t> target, const static_boxes& b, bool transpose_pasp = false);
bool geometry_box(std::span<const uint8_t> data, size_t start);
bool replace_child_bytes(std::span<const uint8_t> data, const isobmff_box_header& parent,
    const isobmff_box_header& child, std::span<const uint8_t> replacement, std::vector<uint8_t>& result);
bool preserve_visual_geometry(std::span<const uint8_t> source, const track_record& input,
    std::span<const uint8_t> stage, const track_record& target, std::vector<uint8_t>& result,
    bool remove_aperture = false, bool hdr_degraded_to_sdr = false);
bool rewrite_static_parent(std::span<const uint8_t> source, const static_boxes& original,
    std::span<const uint8_t> target, size_t start, size_t end,
    const track_record* video, const std::vector<uint8_t>* rewritten_video,
    std::vector<uint8_t>& result, const track_record* audio = nullptr,
    const std::vector<uint8_t>* rewritten_audio = nullptr);
const track_record* unique_audio(const file_record& file, bool& valid);
bool classified_children(std::span<const uint8_t> data, size_t begin, size_t end,
    std::initializer_list<std::string_view> allowed, bool padding = false, bool copy_groups=false);
bool explicit_copy_children(std::span<const uint8_t> data,size_t begin,size_t end,
    std::initializer_list<std::string_view> allowed);
bool classified_edit_list(std::span<const uint8_t> data, const track_record& track);
bool classified_sample_groups(std::span<const uint8_t> data, const track_record& track);
bool classified_copy_groups(std::span<const uint8_t> data,const track_record& track,uint32_t sample_count);
bool classified_media_tree(std::span<const uint8_t> data, const track_record& track, bool video,
    std::span<const isobmff_media_data_range> mdats,bool copy=false,const char** reason=nullptr);
bool timed_header(std::span<const uint8_t> data, const isobmff_box_header& box,
    std::vector<uint8_t>& result, bool projection);
bool mapped_timed_header(std::span<const uint8_t> source, const isobmff_box_header& original,
    std::span<const uint8_t> target, const isobmff_box_header& actual, std::vector<uint8_t>& result,
    bool preserve_target_dimensions = false);
bool valid_handler(std::span<const uint8_t> data, const isobmff_box_header& box);
bool map_header_parent(std::span<const uint8_t> source, const isobmff_box_header& original,
    std::span<const uint8_t> target, const isobmff_box_header& actual, std::vector<uint8_t>& result,
    const char** diag = nullptr, bool preserve_target_dimensions = false);
bool capture_header_metadata(std::span<const uint8_t> data, const file_record& file, header_projections& result);
bool copy_opaque_timed_track(std::span<const uint8_t> data,track_record& track,
    std::span<const isobmff_media_data_range> mdats);
bool scoped_inventory(std::span<const uint8_t> data, const file_record& file,
    std::array<static_boxes, 4>& scopes, bool auxiliary_copy=false,const char** reason=nullptr,
    bool inspect_copy_only_movie_metadata=false, bool compatible_source_extras=false);
bool copy_additional_tracks(std::span<const uint8_t> data,file_record& file,
    std::vector<track_record*>& tracks);

} // namespace lpb::media::isobmff_detail
