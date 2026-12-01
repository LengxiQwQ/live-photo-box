#include "containers/isobmff/isobmff_transplant_internal.h"

namespace lpb::media {

using namespace isobmff_detail;

namespace isobmff_detail {
uint32_t read_u32(const uint8_t* p) noexcept {
    return (static_cast<uint32_t>(p[0]) << 24U) |
        (static_cast<uint32_t>(p[1]) << 16U) |
        (static_cast<uint32_t>(p[2]) << 8U) |
        static_cast<uint32_t>(p[3]);
}

uint64_t read_u64(const uint8_t* p) noexcept {
    return (static_cast<uint64_t>(read_u32(p)) << 32U) | read_u32(p + 4);
}

void write_u32(uint8_t* p, uint32_t value) noexcept {
    p[0] = static_cast<uint8_t>(value >> 24U);
    p[1] = static_cast<uint8_t>(value >> 16U);
    p[2] = static_cast<uint8_t>(value >> 8U);
    p[3] = static_cast<uint8_t>(value);
}

void write_u64(uint8_t* p, uint64_t value) noexcept {
    write_u32(p, static_cast<uint32_t>(value >> 32U));
    write_u32(p + 4, static_cast<uint32_t>(value));
}

bool box_type(std::span<const uint8_t> data, size_t start, const char type[4]) noexcept {
    return start <= data.size() && data.size() - start >= 8 &&
        std::memcmp(data.data() + start + 4, type, 4) == 0;
}

bool unique_child(std::span<const uint8_t> data, size_t start, size_t end,
    const char type[4], isobmff_box_header& result, size_t& result_start,
    bool required) noexcept {
    if (start > end || end > data.size()) return false;
    result = {};
    result_start = 0;
    size_t position = start;
    while (position < end) {
        isobmff_box_header child{};
        if (!try_read_box_header(data.data(), position, end, child)) return false;
        if (box_type(data, position, type)) {
            if (result.size != 0) return false;
            result = child;
            result_start = position;
        }
        position += child.size;
    }
    return position == end && (!required || result.size != 0);
}



bool quicktime_file(std::span<const uint8_t> data, bool& quicktime) {
    size_t position = 0U; bool found = false; quicktime = false;
    while (position < data.size()) {
        isobmff_box_header box{};
        if (!try_read_box_header(data.data(), position, data.size(), box)) return false;
        if (box_type(data, position, "ftyp")) {
            if (found || box.size < box.header_size + 8U || (box.size - box.header_size) % 4U != 0U) return false;
            found = true; quicktime = std::memcmp(data.data() + position + box.header_size, "qt  ", 4U) == 0;
        }
        position += box.size;
    }
    return found;
}

// Composition offsets follow the same major-or-compatible QT predicate as
// the strict timeline parser. Handler string representation remains separate.
bool quicktime_composition_file(std::span<const uint8_t> data,bool& quicktime) {
    bool major=false;if(!quicktime_file(data,major))return false;quicktime=major;
    for(size_t p=0;p<data.size();) {
        isobmff_box_header box{};if(!try_read_box_header(data.data(),p,data.size(),box))return false;
        if(box_type(data,p,"ftyp"))for(size_t at=p+box.header_size+8U;at<p+box.size;at+=4U)
            if(std::memcmp(data.data()+at,"qt  ",4U)==0)quicktime=true;
        p+=box.size;
    }
    return true;
}

// The container's authoritative ftyp chooses Pascal (QuickTime) or NUL (ISO),
// never a heuristic based on the first name byte. Only exact, same-size forms
// are supported here; no padding, embedded terminator or ambiguous length.
bool handler_name_bytes(std::span<const uint8_t> data, const isobmff_box_header& box,
    bool source_quicktime, bool target_quicktime, std::vector<uint8_t>& result) {
    if (box.size < box.header_size + 24U || read_u32(data.data() + box.start + box.header_size) != 0U) return false;
    const size_t start = box.start + box.header_size + 24U, count = box.size - box.header_size - 24U;
    size_t text_start = start, length = 0U;
    if (count != 0U) {
        if (count > 256U) return false;
        if (source_quicktime) {
            length = data[start]; text_start = start + 1U;
            if (length + 1U != count) return false;
        } else {
            if (data[start + count - 1U] != 0U) return false;
            length = count - 1U;
        }
        if (std::find(data.begin() + text_start, data.begin() + text_start + length, 0U) != data.begin() + text_start + length) return false;
    }
    result.assign(data.begin() + box.start, data.begin() + start);
    if (count != 0U) {
        if (target_quicktime) result.push_back(static_cast<uint8_t>(length));
        result.insert(result.end(), data.begin() + text_start, data.begin() + text_start + length);
        if (!target_quicktime) result.push_back(0U);
    }
    return result.size() == box.size;
}

bool track_handlers(std::span<const uint8_t> data, const track_record& track,
    std::array<isobmff_box_header, 2>& handlers) {
    isobmff_box_header mdia{}, minf{}; size_t p = 0U;
    return unique_child(data, track.start + 8U, track.end, "mdia", mdia, p) &&
        unique_child(data, mdia.start + mdia.header_size, mdia.start + mdia.size, "hdlr", handlers[0], p) &&
        unique_child(data, mdia.start + mdia.header_size, mdia.start + mdia.size, "minf", minf, p) &&
        unique_child(data, minf.start + minf.header_size, minf.start + minf.size, "hdlr", handlers[1], p, false);
}

bool normalize_track_handler_names(std::span<const uint8_t> data, const track_record& track,
    bool actual_quicktime, bool expected_quicktime, std::vector<uint8_t>& normalized) {
    std::array<isobmff_box_header, 2> handlers{};
    if (!track_handlers(data, track, handlers)) return false;
    for (const auto& handler : handlers) {
        if (handler.size == 0U) continue;
        std::vector<uint8_t> bytes;
        if (!handler_name_bytes(data, handler, actual_quicktime, expected_quicktime, bytes) ||
            handler.start < track.start || handler.start - track.start > normalized.size() ||
            bytes.size() > normalized.size() - (handler.start - track.start)) return false;
        std::memcpy(normalized.data() + handler.start - track.start, bytes.data(), bytes.size());
    }
    return true;
}

// A mapped track contains source-owned handlers and may also contain a new
// target-owned data handler. Only source-owned names need representation mapping.
bool normalize_mapped_track_handler_names(std::span<const uint8_t> source,const track_record& original,
    std::vector<uint8_t>& mapped,bool source_qt,bool target_qt) {
    std::array<isobmff_box_header,2> before{},after{};track_record local{};local.end=mapped.size();
    if(!track_handlers(source,original,before)||!track_handlers(mapped,local,after))return false;
    for(size_t i=0;i<before.size();++i) {
        if(!before[i].size)continue;
        std::vector<uint8_t> bytes;
        if(!handler_name_bytes(source,before[i],source_qt,target_qt,bytes)||bytes.size()!=after[i].size||
            after[i].start>mapped.size()||bytes.size()>mapped.size()-after[i].start)return false;
        std::memcpy(mapped.data()+after[i].start,bytes.data(),bytes.size());
    }
    return true;
}

bool read_track_id(std::span<const uint8_t> data, const isobmff_box_header& tkhd,
    uint32_t& track_id) noexcept {
    const size_t body = tkhd.start + tkhd.header_size;
    if (tkhd.size < tkhd.header_size + 20U) return false;
    const uint8_t version = data[body];
    size_t offset = 0;
    if (version == 0U) offset = body + 12U;
    else if (version == 1U) offset = body + 20U;
    else return false;
    if (offset > tkhd.start + tkhd.size || tkhd.start + tkhd.size - offset < 4U) return false;
    track_id = read_u32(data.data() + offset);
    return track_id != 0U;
}

bool read_media_timing(std::span<const uint8_t> data, const isobmff_box_header& mdhd,
    uint32_t& time_scale, uint64_t& duration) noexcept {
    const size_t body = mdhd.start + mdhd.header_size;
    if (mdhd.size < mdhd.header_size + 24U) return false;
    const uint8_t version = data[body];
    size_t scale_offset = 0;
    size_t duration_offset = 0;
    if (version == 0U) {
        scale_offset = body + 12U;
        duration_offset = body + 16U;
    } else if (version == 1U) {
        if (mdhd.size < mdhd.header_size + 32U) return false;
        scale_offset = body + 20U;
        duration_offset = body + 24U;
    } else {
        return false;
    }
    const size_t end = mdhd.start + mdhd.size;
    const size_t duration_size = version == 0U ? 4U : 8U;
    if (scale_offset > end || end - scale_offset < 4U ||
        duration_offset > end || end - duration_offset < duration_size) return false;
    time_scale = read_u32(data.data() + scale_offset);
    duration = version == 0U ? read_u32(data.data() + duration_offset) : read_u64(data.data() + duration_offset);
    return time_scale != 0U;
}

bool read_movie_timing(std::span<const uint8_t> data, const isobmff_box_header& mvhd,
    uint32_t& time_scale, uint64_t& duration) noexcept {
    const size_t body = mvhd.start + mvhd.header_size;
    if (mvhd.size < mvhd.header_size + 20U) return false;
    const uint8_t version = data[body];
    size_t scale_offset = 0;
    size_t duration_offset = 0;
    size_t duration_size = 0;
    if (version == 0U) {
        scale_offset = body + 12U;
        duration_offset = body + 16U;
        duration_size = 4U;
    } else if (version == 1U) {
        if (mvhd.size < mvhd.header_size + 32U) return false;
        scale_offset = body + 20U;
        duration_offset = body + 24U;
        duration_size = 8U;
    } else {
        return false;
    }
    const size_t end = mvhd.start + mvhd.size;
    if (scale_offset > end || end - scale_offset < 4U ||
        duration_offset > end || end - duration_offset < duration_size) return false;
    time_scale = read_u32(data.data() + scale_offset);
    duration = version == 0U
        ? read_u32(data.data() + duration_offset)
        : read_u64(data.data() + duration_offset);
    return time_scale != 0U && duration != 0U;
}


bool collect_track_movie_duration_fields(std::span<const uint8_t> track_data,
    std::vector<movie_duration_field>& fields) {
    fields.clear();
    isobmff_box_header trak{};
    if (!box_type(track_data, 0U, "trak") ||
        !try_read_box_header(track_data.data(), 0U, track_data.size(), trak) ||
        trak.size != track_data.size()) return false;

    isobmff_box_header tkhd{};
    size_t tkhd_start = 0U;
    if (!unique_child(track_data, trak.header_size, trak.size, "tkhd", tkhd, tkhd_start)) return false;
    const size_t tkhd_body = tkhd_start + tkhd.header_size;
    size_t tkhd_duration_offset = 0U;
    size_t tkhd_duration_width = 0U;
    if (tkhd.size < tkhd.header_size + 24U) return false;
    if (track_data[tkhd_body] == 0U) {
        tkhd_duration_offset = tkhd_body + 20U;
        tkhd_duration_width = 4U;
    } else if (track_data[tkhd_body] == 1U) {
        if (tkhd.size < tkhd.header_size + 32U) return false;
        tkhd_duration_offset = tkhd_body + 28U;
        tkhd_duration_width = 8U;
    } else {
        return false;
    }
    const size_t tkhd_end = tkhd_start + tkhd.size;
    if (tkhd_duration_offset > tkhd_end || tkhd_end - tkhd_duration_offset < tkhd_duration_width) return false;
    fields.push_back({tkhd_duration_offset, tkhd_duration_width});

    isobmff_box_header edts{};
    size_t edts_start = 0U;
    if (!unique_child(track_data, trak.header_size, trak.size, "edts", edts, edts_start, false)) return false;
    if (edts.size == 0U) return true;

    isobmff_box_header elst{};
    size_t elst_start = 0U;
    const size_t edts_end = edts_start + edts.size;
    if (!unique_child(track_data, edts_start + edts.header_size, edts_end, "elst", elst, elst_start)) return false;
    const size_t elst_body = elst_start + elst.header_size;
    if (elst.size < elst.header_size + 8U) return false;
    const uint8_t version = track_data[elst_body];
    const size_t entry_size = version == 0U ? 12U : version == 1U ? 20U : 0U;
    const size_t duration_width = version == 0U ? 4U : version == 1U ? 8U : 0U;
    if (entry_size == 0U) return false;
    const uint32_t entry_count = read_u32(track_data.data() + elst_body + 4U);
    const size_t entries_start = elst_body + 8U;
    const size_t elst_end = elst_start + elst.size;
    if (entries_start > elst_end) return false;
    const size_t entries_bytes = elst_end - entries_start;
    if (entry_count > entries_bytes / entry_size ||
        static_cast<size_t>(entry_count) * entry_size != entries_bytes) return false;
    fields.reserve(fields.size() + entry_count);
    for (uint32_t index = 0U; index < entry_count; ++index) {
        fields.push_back({entries_start + static_cast<size_t>(index) * entry_size, duration_width});
    }
    return true;
}

bool rescale_movie_duration(uint64_t value, uint32_t source_time_scale,
    uint32_t target_time_scale, uint64_t& result) noexcept {
    if (source_time_scale == 0U || target_time_scale == 0U) return false;
    const uint64_t divisor = std::gcd(static_cast<uint64_t>(source_time_scale),
        static_cast<uint64_t>(target_time_scale));
    const uint64_t multiplier = static_cast<uint64_t>(target_time_scale) / divisor;
    const uint64_t denominator = static_cast<uint64_t>(source_time_scale) / divisor;
    if (value > (std::numeric_limits<uint64_t>::max)() / multiplier) return false;
    const uint64_t numerator = value * multiplier;
    uint64_t scaled = numerator / denominator;
    const uint64_t remainder = numerator % denominator;
    if (remainder >= denominator / 2U + denominator % 2U) {
        if (scaled == (std::numeric_limits<uint64_t>::max)()) return false;
        ++scaled;
    }
    result = scaled;
    return true;
}

// Quotient/remainder rescaling never forms value * scale. The remainder
// product fits uint64 because both timescales are uint32.
bool rescale_duration_ceil(uint64_t value, uint32_t source_time_scale,
    uint32_t target_time_scale, uint64_t& result) noexcept {
    if (!source_time_scale || !target_time_scale) return false;
    const uint64_t quotient = value / source_time_scale;
    const uint64_t remainder = value % source_time_scale;
    if (quotient > UINT64_MAX / target_time_scale) return false;
    const uint64_t tail = remainder * target_time_scale;
    const uint64_t extra = tail / source_time_scale + (tail % source_time_scale != 0U);
    const uint64_t whole = quotient * target_time_scale;
    if (whole > UINT64_MAX - extra) return false;
    result = whole + extra;
    return true;
}

bool rescale_signed_time(int64_t value, uint32_t source_time_scale,
    uint32_t target_time_scale, int64_t& result) noexcept {
    if (!source_time_scale || !target_time_scale) return false;
    const bool negative = value < 0;
    const uint64_t magnitude = negative ? uint64_t(-(value + 1)) + 1U : uint64_t(value);
    const uint64_t quotient = magnitude / source_time_scale;
    const uint64_t remainder = magnitude % source_time_scale;
    const uint64_t limit = uint64_t(INT64_MAX) + uint64_t(negative);
    if (quotient > limit / target_time_scale) return false;
    const uint64_t whole = quotient * target_time_scale;
    const uint64_t extra = (remainder * target_time_scale) / source_time_scale;
    if (whole > limit - extra) return false;
    const uint64_t scaled = whole + extra;
    result = negative ? (scaled == uint64_t(INT64_MAX) + 1U ? INT64_MIN : -int64_t(scaled)) : int64_t(scaled);
    return true;
}

bool safe_add_i64(int64_t a, int64_t b, int64_t& result) noexcept {
    if ((b > 0 && a > (std::numeric_limits<int64_t>::max)() - b) ||
        (b < 0 && a < (std::numeric_limits<int64_t>::min)() - b)) return false;
    result = a + b;
    return true;
}

bool safe_sub_i64(int64_t a, int64_t b, int64_t& result) noexcept {
    if ((b > 0 && a < (std::numeric_limits<int64_t>::min)() + b) ||
        (b < 0 && a > (std::numeric_limits<int64_t>::max)() + b)) return false;
    result = a - b;
    return true;
}

bool safe_add_u64(uint64_t a, uint64_t b, uint64_t& result) noexcept {
    if (a > (std::numeric_limits<uint64_t>::max)() - b) return false;
    result = a + b;
    return true;
}

uint64_t read_movie_duration_field(const uint8_t* data, size_t width) noexcept {
    return width == 4U ? read_u32(data) : read_u64(data);
}

bool write_movie_duration_field(uint8_t* data, size_t width, uint64_t value) noexcept {
    if (width == 4U) {
        if (value > UINT32_MAX) return false;
        write_u32(data, static_cast<uint32_t>(value));
        return true;
    }
    if (width == 8U) {
        write_u64(data, value);
        return true;
    }
    return false;
}

bool rebase_track_movie_durations(std::vector<uint8_t>& track_data,
    uint32_t source_time_scale, uint32_t target_time_scale) {
    std::vector<movie_duration_field> fields;
    if (!collect_track_movie_duration_fields(track_data, fields)) return false;
    for (const auto& field : fields) {
        if (field.offset > track_data.size() || track_data.size() - field.offset < field.width) return false;
        const uint64_t original = read_movie_duration_field(track_data.data() + field.offset, field.width);
        uint64_t rebased = 0U;
        if (!rescale_movie_duration(original, source_time_scale, target_time_scale, rebased) ||
            !write_movie_duration_field(track_data.data() + field.offset, field.width, rebased)) return false;
    }
    return true;
}

bool normalize_rebased_track_movie_durations(std::span<const uint8_t> source_track,
    std::span<const uint8_t> output_track, std::vector<uint8_t>& normalized_output_track,
    uint32_t source_time_scale, uint32_t output_time_scale) {
    std::vector<movie_duration_field> source_fields;
    std::vector<movie_duration_field> output_fields;
    if (!collect_track_movie_duration_fields(source_track, source_fields) ||
        !collect_track_movie_duration_fields(output_track, output_fields) ||
        source_fields.size() != output_fields.size() ||
        normalized_output_track.size() != output_track.size()) return false;
    for (size_t index = 0U; index < source_fields.size(); ++index) {
        const auto& source_field = source_fields[index];
        const auto& output_field = output_fields[index];
        if (source_field.offset != output_field.offset || source_field.width != output_field.width ||
            source_field.offset > source_track.size() || source_track.size() - source_field.offset < source_field.width ||
            output_field.offset > output_track.size() || output_track.size() - output_field.offset < output_field.width) return false;
        const uint64_t source_duration = read_movie_duration_field(source_track.data() + source_field.offset, source_field.width);
        const uint64_t output_duration = read_movie_duration_field(output_track.data() + output_field.offset, output_field.width);
        uint64_t expected_duration = 0U;
        if (!rescale_movie_duration(source_duration, source_time_scale, output_time_scale, expected_duration) ||
            output_duration != expected_duration ||
            !write_movie_duration_field(normalized_output_track.data() + source_field.offset,
                source_field.width, source_duration)) return false;
    }
    return true;
}

bool parse_sample_descriptions(std::span<const uint8_t> data, size_t stbl_start, size_t stbl_end,
    bool& is_mebx, size_t& mebx_entry_offset, uint32_t& description_count) noexcept {
    isobmff_box_header stsd{};
    size_t stsd_start = 0;
    if (!unique_child(data, stbl_start, stbl_end, "stsd", stsd, stsd_start)) return false;
    const size_t body = stsd_start + stsd.header_size;
    if (stsd.size < stsd.header_size + 8U || data[body] != 0U) return false;
    description_count = read_u32(data.data() + body + 4U);
    if (description_count == 0U || description_count > 1024U) return false;
    size_t position = body + 8U;
    const size_t end = stsd_start + stsd.size;
    is_mebx = false;
    mebx_entry_offset = 0;
    for (uint32_t index = 0; index < description_count; ++index) {
        isobmff_box_header entry{};
        if (!try_read_box_header(data.data(), position, end, entry)) return false;
        if (box_type(data, position, "mebx")) {
            if (is_mebx) return false;
            is_mebx = true;
            mebx_entry_offset = position;
        }
        position += entry.size;
    }
    return position == end;
}

bool local_data_reference(std::span<const uint8_t> data,const isobmff_box_header& minf,bool explicit_sizes) {
    isobmff_box_header dinf{}, dref{};
    size_t ds = 0U, rs = 0U;
    if (!unique_child(data, minf.start + minf.header_size, minf.start + minf.size, "dinf", dinf, ds) ||
        !unique_child(data, ds + dinf.header_size, ds + dinf.size, "dref", dref, rs) ||
        dinf.size != dinf.header_size + dref.size || dref.size < dref.header_size + 8U) return false;
    if(explicit_sizes&&(read_u32(data.data()+dinf.start)==0U||read_u32(data.data()+dref.start)==0U))return false;
    const size_t body = rs + dref.header_size;
    if (read_u32(data.data() + body) != 0U || read_u32(data.data() + body + 4U) != 1U) return false;
    const size_t start = body + 8U;
    isobmff_box_header entry{};
    return try_read_box_header(data.data(), start, rs + dref.size, entry) &&
        (box_type(data, start, "url ") || box_type(data, start, "alis")) &&
        entry.size == entry.header_size + 4U && start + entry.size == rs + dref.size &&
        (!explicit_sizes||read_u32(data.data()+entry.start)!=0U)&&
        read_u32(data.data() + start + entry.header_size) == 1U;
}

bool self_contained_reference(std::span<const uint8_t> data, const isobmff_box_header& minf,
    const isobmff_box_header& codec, bool allow_implicit_local_metadata) {
    return codec.size>=codec.header_size+8U&&data[codec.start+codec.header_size+6U]==0U&&
        (data[codec.start+codec.header_size+7U]==1U||
            (allow_implicit_local_metadata&&box_type(data,codec.start,"mebx")&&data[codec.start+codec.header_size+7U]==0U))&&
        local_data_reference(data,minf);
}

bool parse_track(std::span<const uint8_t> data, size_t trak_start, size_t trak_end,
    std::span<const isobmff_media_data_range> mdats, track_record& output, bool repair_empty_metadata) noexcept {
    output = {};
    if (!box_type(data, trak_start, "trak") || trak_start > trak_end || trak_end > data.size()) return false;
    isobmff_box_header trak{};
    if (!try_read_box_header(data.data(), trak_start, trak_end, trak) || trak_start + trak.size != trak_end) return false;
    output.start = trak_start;
    output.end = trak_end;

    isobmff_box_header tkhd{}, mdia{};
    size_t tkhd_start = 0, mdia_start = 0;
    if (!unique_child(data, trak_start + trak.header_size, trak_end, "tkhd", tkhd, tkhd_start) ||
        !unique_child(data, trak_start + trak.header_size, trak_end, "mdia", mdia, mdia_start) ||
        !read_track_id(data, tkhd, output.track_id)) return false;

    const size_t mdia_end = mdia_start + mdia.size;
    isobmff_box_header hdlr{}, mdhd{}, minf{};
    size_t hdlr_start = 0, mdhd_start = 0, minf_start = 0;
    if (!unique_child(data, mdia_start + mdia.header_size, mdia_end, "hdlr", hdlr, hdlr_start) ||
        !unique_child(data, mdia_start + mdia.header_size, mdia_end, "mdhd", mdhd, mdhd_start) ||
        !unique_child(data, mdia_start + mdia.header_size, mdia_end, "minf", minf, minf_start) ||
        !read_media_timing(data, mdhd, output.time_scale, output.media_duration) ||
        hdlr.size < hdlr.header_size + 12U) return false;
    const size_t handler_offset = hdlr_start + hdlr.header_size + 8U;
    std::memcpy(output.handler, data.data() + handler_offset, 4U);
    const size_t minf_end = minf_start + minf.size;
    isobmff_box_header stbl{};
    size_t stbl_start = 0;
    if (!unique_child(data, minf_start + minf.header_size, minf_end, "stbl", stbl, stbl_start)) return false;
    output.stbl_start = stbl_start + stbl.header_size;
    output.stbl_box_start = stbl_start;
    output.stbl_end = stbl_start + stbl.size;

    if (output.stbl_start == output.stbl_end && output.media_duration == 0U &&
        std::memcmp(output.handler,"soun",4U)==0) return true;
    if (repair_empty_metadata && output.stbl_start == output.stbl_end &&
        std::memcmp(output.handler,"meta",4U)==0) return true;
    uint32_t description_count = 0;
    if (!parse_sample_descriptions(data, output.stbl_start, output.stbl_end,
            output.is_mebx, output.sample_entry_offset, description_count)) return false;
    if (!output.is_mebx) return true;
    isobmff_box_header mebx_entry{};
    if (std::memcmp(output.handler, "meta", 4U) != 0 || description_count != 1U ||
        !try_read_box_header(data.data(), output.sample_entry_offset, output.stbl_end, mebx_entry) ||
        mebx_entry.size < mebx_entry.header_size + 8U ||
        !std::all_of(data.begin() + mebx_entry.start + mebx_entry.header_size,
            data.begin() + mebx_entry.start + mebx_entry.header_size + 6U, [](uint8_t value) { return value == 0U; }) ||
        !self_contained_reference(data, minf, mebx_entry, true)) return false;
    // Huawei's observed MEBX entry uses zero as an implicit local reference.
    // This exception is metadata-only: the singleton self-contained dref above
    // and every actual local mdat chunk below are still mandatory. A/V entries
    // and any explicit nonlocal/unknown reference never use this exception.
    if (std::memcmp(output.handler, "meta", 4U) != 0 || description_count != 1U ||
        !read_media_timing(data, mdhd, output.time_scale, output.media_duration) ||
        !inspect_isobmff_sample_table(data, output.stbl_start, output.stbl_end,
            mdats, 0U, output.sample_table)) return false;

    isobmff_box_header tref{};
    size_t tref_start = 0;
    if (!unique_child(data, trak_start + trak.header_size, trak_end, "tref", tref, tref_start)) return false;
    if (tref.size == 0U) return false;
    const size_t tref_end = tref_start + tref.size;
    isobmff_box_header cdsc{};
    size_t cdsc_start = 0;
    isobmff_box_header cdep{};
    size_t cdep_start=0;
    if (!unique_child(data, tref_start + tref.header_size, tref_end, "cdsc", cdsc, cdsc_start) ||
        cdsc.size != cdsc.header_size + 4U ||
        !unique_child(data,tref_start+tref.header_size,tref_end,"cdep",cdep,cdep_start,false) ||
        tref.size != tref.header_size + cdsc.size + cdep.size) return false;
    output.reference_id_offset = cdsc_start + cdsc.header_size;
    if(cdep.size) {
        if(cdep.size!=cdep.header_size+4U||read_u32(data.data()+cdep_start+cdep.header_size)!=
            read_u32(data.data()+output.reference_id_offset))return false;
        output.dependency_id_offset=cdep_start+cdep.header_size;
    }
    return true;
}

bool parse_file(std::span<const uint8_t> data, file_record& output,
    std::span<const isobmff_media_data_range> real_mdats, bool repair_empty_metadata) noexcept {
    output = {};
    if (data.size() < 16U) return false;
    try {
        size_t position = 0;
        size_t moov_count = 0;
        while (position < data.size()) {
            isobmff_box_header box{};
            if (!try_read_box_header(data.data(), position, data.size(), box)) return false;
            if (box_type(data, position, "moov")) {
                if (++moov_count != 1U) return false;
                output.moov_start = position;
                output.moov_end = position + box.size;
                output.moov_header_size = box.header_size;
            } else if (box_type(data, position, "mdat")) {
                output.mdats.push_back({position + box.header_size, position + box.size});
            } else if (box_type(data, position, "moof")) {
                return false;
            }
            position += box.size;
        }
        if (position != data.size() || moov_count != 1U || output.mdats.empty()) return false;
        if (!real_mdats.empty()) output.mdats.assign(real_mdats.begin(), real_mdats.end());
        isobmff_box_header mvhd{};
        size_t mvhd_start = 0U;
        if (!unique_child(data, output.moov_start + output.moov_header_size,
                output.moov_end, "mvhd", mvhd, mvhd_start) ||
            !read_movie_timing(data, mvhd, output.movie_time_scale, output.movie_duration)) return false;
        size_t child = output.moov_start + output.moov_header_size;
        while (child < output.moov_end) {
            isobmff_box_header box{};
            if (!try_read_box_header(data.data(), child, output.moov_end, box)) return false;
            if (box_type(data, child, "trak")) {
                track_record track{};
                if (!parse_track(data, child, child + box.size, output.mdats, track, repair_empty_metadata)) return false;
                if (std::any_of(output.tracks.begin(), output.tracks.end(), [&](const track_record& prior) {
                        return prior.track_id == track.track_id;
                    })) return false;
                output.tracks.push_back(std::move(track));
            }
            child += box.size;
        }
        return child == output.moov_end && !output.tracks.empty();
    } catch (...) {
        output = {};
        return false;
    }
}

bool same_copy_track_graph(std::span<const uint8_t> source,const file_record& a,
    std::span<const uint8_t> output,const file_record& b) {
    isobmff_track_graph x{},y{};
    if(!inspect_isobmff_track_graph(source.subspan(a.moov_start,a.moov_end-a.moov_start),x)||
        !inspect_isobmff_track_graph(output.subspan(b.moov_start,b.moov_end-b.moov_start),y)||
        x.tracks.size()!=y.tracks.size())return false;
    for(size_t i=0;i<x.tracks.size();++i) {
        const auto& s=x.tracks[i];const auto& t=y.tracks[i];
        if(s.id!=t.id||s.handler!=t.handler||s.references.size()!=t.references.size())return false;
        for(size_t j=0;j<s.references.size();++j)
            if(s.references[j].kind!=t.references[j].kind||s.references[j].targets!=t.references[j].targets)return false;
    }
    return true;
}

bool patch_handler_names(std::span<const uint8_t> source, const file_record& original,
    std::vector<uint8_t>& output, const file_record& actual, bool metadata_only, bool same_track_ids) {
    bool source_qt = false, target_qt = false;
    if (!quicktime_file(source, source_qt) || !quicktime_file(output, target_qt)) return false;
    if(same_track_ids) {
        if(original.tracks.size()!=actual.tracks.size()||!same_copy_track_graph(source,original,output,actual))return false;
        for(size_t i=0;i<original.tracks.size();++i)
            if(original.tracks[i].track_id!=actual.tracks[i].track_id||
                std::memcmp(original.tracks[i].handler,actual.tracks[i].handler,4U)!=0)return false;
    }
    for (const auto& track : actual.tracks) {
        if (metadata_only && !track.is_mebx) continue;
        const track_record* before = nullptr;
        for (const auto& candidate : original.tracks) {
            if (std::memcmp(candidate.handler, track.handler, 4U) != 0 ||
                ((track.is_mebx||same_track_ids) && candidate.track_id != track.track_id)) continue;
            if (before != nullptr) return false;
            before = &candidate;
        }
        if (before == nullptr) return false;
        std::array<isobmff_box_header, 2> source_handlers{}, output_handlers{};
        if (!track_handlers(source, *before, source_handlers) || !track_handlers(output, track, output_handlers)) return false;
        for (size_t index = 0U; index < source_handlers.size(); ++index) {
            if (source_handlers[index].size == 0U) continue;
            std::vector<uint8_t> mapped;
            if (!handler_name_bytes(source, source_handlers[index], source_qt, target_qt, mapped) ||
                mapped.size() != output_handlers[index].size) return false;
            std::memcpy(output.data() + output_handlers[index].start, mapped.data(), mapped.size());
        }
    }
    return true;
}

bool inspect_mebx_tracks(std::span<const uint8_t> data, file_record& file,
    std::vector<track_record*>& metadata, track_record*& video_track) {
    metadata.clear();
    video_track = nullptr;
    size_t video_count = 0;
    for (auto& track : file.tracks) {
        if (track.is_mebx) {
            metadata.push_back(&track);
        }
        if (std::memcmp(track.handler, "vide", 4U) == 0) {
            video_track = &track;
            ++video_count;
        }
    }
    if (metadata.empty()) return true;
    if (video_count != 1U || video_track == nullptr) return false;
    bool quicktime = false;
    if (!quicktime_file(data, quicktime)) return false;
    for (const auto* track : metadata) {
        std::array<isobmff_box_header, 2> handlers{};
        if (!track_handlers(data, *track, handlers)) return false;
        for (const auto& handler : handlers) if (handler.size != 0U) {
            std::vector<uint8_t> canonical;
            if (!handler_name_bytes(data, handler, quicktime, false, canonical)) return false;
        }
        if (read_u32(data.data() + track->reference_id_offset) != video_track->track_id) return false;
        uint64_t payload_bytes = 0;
        for (const auto& chunk : track->sample_table.chunks) {
            if (payload_bytes > (std::numeric_limits<uint64_t>::max)() - chunk.size) return false;
            payload_bytes += chunk.size;
        }
        if (payload_bytes == 0U || track->sample_table.sample_count == 0U) return false;
    }
    return true;
}

bool inspect_mebx(std::span<const uint8_t> data, file_record& file,
    track_record*& mebx_track, track_record*& video_track) {
    std::vector<track_record*> metadata;
    mebx_track = nullptr;
    if (!inspect_mebx_tracks(data, file, metadata, video_track) || metadata.size() > 1U) return false;
    if (!metadata.empty()) mebx_track = metadata.front();
    return true;
}

isobmff_mebx_track_facts facts_for(const track_record& track, uint32_t video_id) noexcept {
    uint64_t payload_bytes = 0;
    for (const auto& chunk : track.sample_table.chunks) payload_bytes += chunk.size;
    return {track.track_id, video_id, track.time_scale, track.media_duration,
        track.sample_table.sample_count, static_cast<uint32_t>(track.sample_table.chunks.size()), payload_bytes};
}

bool mvhd_next_track_id(std::span<const uint8_t> data, size_t moov_start, size_t moov_end,
    isobmff_box_header& mvhd, size_t& next_id_offset, uint32_t& next_id) noexcept {
    size_t mvhd_start = 0;
    if (!unique_child(data, moov_start + 8U, moov_end, "mvhd", mvhd, mvhd_start) || mvhd.size < 20U) return false;
    const size_t body = mvhd_start + mvhd.header_size;
    const uint8_t version = data[body];
    if (version == 0U) next_id_offset = body + 96U;
    else if (version == 1U) next_id_offset = body + 108U;
    else return false;
    const size_t end = mvhd_start + mvhd.size;
    if (next_id_offset > end || end - next_id_offset < 4U) return false;
    next_id = read_u32(data.data() + next_id_offset);
    return next_id != 0U;
}

bool compare_payloads(std::span<const uint8_t> source, const track_record& source_track,
    std::span<const uint8_t> target, const track_record& target_track) noexcept {
    if (source_track.sample_table.chunks.size() != target_track.sample_table.chunks.size() ||
        source_track.sample_table.sample_count != target_track.sample_table.sample_count) return false;
    for (size_t index = 0; index < source_track.sample_table.chunks.size(); ++index) {
        const auto& original = source_track.sample_table.chunks[index];
        const auto& moved = target_track.sample_table.chunks[index];
        if (original.size != moved.size || original.sample_count != moved.sample_count ||
            original.first_sample != moved.first_sample || original.offset > source.size() ||
            original.size > source.size() - static_cast<size_t>(original.offset) || moved.offset > target.size() ||
            moved.size > target.size() - static_cast<size_t>(moved.offset) ||
            std::memcmp(source.data() + static_cast<size_t>(original.offset),
                target.data() + static_cast<size_t>(moved.offset), static_cast<size_t>(original.size)) != 0) return false;
    }
    return true;
}
} // namespace isobmff_detail

} // namespace lpb::media
