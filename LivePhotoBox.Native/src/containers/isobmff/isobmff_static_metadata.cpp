#include "containers/isobmff/isobmff_transplant_internal.h"

namespace lpb::media {

using namespace isobmff_detail;

namespace isobmff_detail {
bool children_of(std::span<const uint8_t> data, size_t begin, size_t end, static_boxes& boxes) {
    boxes.clear();
    while (begin < end) {
        isobmff_box_header box{};
        if (!try_read_box_header(data.data(), begin, end, box)) return false;
        boxes.push_back(box);
        begin += box.size;
    }
    return begin == end;
}

bool offset_free_meta(std::span<const uint8_t> data, const isobmff_box_header& meta) {
    size_t begin = meta.start + meta.header_size;
    const size_t end = meta.start + meta.size;
    if (end - begin < 8U) return false;
    // ISO FullBox versus the documented QuickTime direct-child form.
    if (read_u32(data.data() + begin) == 0U) begin += 4U;
    static_boxes children;
    if (!children_of(data, begin, end, children)) return false;
    const isobmff_box_header *handler = nullptr, *keys = nullptr, *items = nullptr;
    for (const auto& box : children) {
        if (box_type(data, box.start, "hdlr") && handler == nullptr) handler = &box;
        else if (box_type(data, box.start, "keys") && keys == nullptr) keys = &box;
        else if (box_type(data, box.start, "ilst") && items == nullptr) items = &box;
        else if((box_type(data,box.start,"free")||box_type(data,box.start,"skip"))&&
            read_u32(data.data()+box.start)!=0U&&
            std::all_of(data.begin()+box.start+box.header_size,data.begin()+box.start+box.size,
                [](uint8_t value){return value==0U;}))continue;
        else return false; // Includes iloc/iinf/external references and shadows.
    }
    if (handler == nullptr || items == nullptr || handler->size < handler->header_size + 24U) return false;
    const size_t hb = handler->start + handler->header_size;
    if (read_u32(data.data() + hb) != 0U) return false;
    const bool mdta = std::memcmp(data.data() + hb + 8U, "mdta", 4U) == 0;
    const bool mdir = std::memcmp(data.data() + hb + 8U, "mdir", 4U) == 0;
    if (!mdta && !mdir) return false;
    if (mdir) {
        const std::string_view mfr(reinterpret_cast<const char*>(data.data() + hb + 12U), 4U);
        if (mfr != "appl" && mfr != "ohav" && mfr != std::string_view("\0\0\0\0", 4U) && mfr != "    ") return false;
        if (read_u32(data.data() + hb + 4U) != 0U ||
            read_u32(data.data() + hb + 16U) != 0U ||
            read_u32(data.data() + hb + 20U) != 0U) return false;
    }
    uint32_t key_count = 0U;
    if (mdta) {
        if (keys == nullptr || keys->size < keys->header_size + 8U) return false;
        size_t kb = keys->start + keys->header_size;
        if (read_u32(data.data() + kb) != 0U) return false;
        key_count = read_u32(data.data() + kb + 4U);
        kb += 8U;
        const size_t ke = keys->start + keys->size;
        if (key_count > (ke - kb) / 9U) return false;
        std::vector<std::string_view> names;
        for (uint32_t i = 0U; i < key_count; ++i) {
            if (ke - kb < 9U) return false;
            const size_t length = read_u32(data.data() + kb);
            if (length < 9U || length > ke - kb || std::memcmp(data.data() + kb + 4U, "mdta", 4U) != 0) return false;
            const std::string_view name(reinterpret_cast<const char*>(data.data() + kb + 8U), length - 8U);
            if (std::find(names.begin(), names.end(), name) != names.end()) return false;
            names.push_back(name);
            kb += length;
        }
        if (kb != ke) return false;
    } else if (keys != nullptr) return false;
    static_boxes entries;
    if (!children_of(data, items->start + items->header_size, items->start + items->size, entries)) return false;
    std::vector<uint32_t> identifiers;
    for (const auto& entry : entries) {
        const uint32_t id = read_u32(data.data() + entry.start + 4U);
        if (std::find(identifiers.begin(), identifiers.end(), id) != identifiers.end()) return false;
        identifiers.push_back(id);
        if (mdta && (id == 0U || id > key_count)) return false;
        if (mdir && (box_type(data,entry.start,"----")||box_type(data,entry.start,"meta")||
            box_type(data,entry.start,"keys")||box_type(data,entry.start,"ilst")||box_type(data,entry.start,"hdlr"))) return false;
        static_boxes values;
        if (!children_of(data, entry.start + entry.header_size, entry.start + entry.size, values) || values.size()!=1) return false;
        for (const auto& value : values) {
            if (!box_type(data, value.start, "data") || value.size < value.header_size + 8U || data[value.start+value.header_size]!=0) return false;
        }
    }
    return true;
}

bool copy_inline_user_data(std::span<const uint8_t> data,const isobmff_box_header& box) {
    if(read_u32(data.data()+box.start)==0U)return false;
    const size_t begin=box.start+box.header_size,end=box.start+box.size;
    if(box_type(data,box.start,"SDLN"))
        return end-begin==8U&&std::memcmp(data.data()+begin,"SEQ_PLAY",8U)==0;
    if(box_type(data,box.start,"smrd"))
        return end-begin==8U&&std::memcmp(data.data()+begin,"TRUEBLUE",8U)==0;
    if(!box_type(data,box.start,"smta")||end-begin<12U||read_u32(data.data()+begin)!=0U)return false;
    static_boxes fields;
    if(!children_of(data,begin+4U,end,fields)||fields.size()!=1U)return false;
    const auto& model=fields.front();
    if(!box_type(data,model.start,"mdln")||read_u32(data.data()+model.start)==0U||
        model.size<=model.header_size||model.size-model.header_size>256U)return false;
    return std::all_of(data.begin()+model.start+model.header_size,data.begin()+model.start+model.size,
        [](uint8_t value){return value>=0x20U&&value<=0x7eU;});
}

bool offset_free_static(std::span<const uint8_t> data, const isobmff_box_header& box,bool original_copy) {
    if(box_type(data,box.start,"gnre")) {
        return original_copy&&read_u32(data.data()+box.start)!=0U&&
            copy_inline_scene_metadata(data.subspan(box.start+box.header_size,box.size-box.header_size));
    }
    if (box_type(data, box.start, "lpex")) {
        // Observed OPPO inline extension with no matrix/reference payload.
        // Only this closed grammar is mapped, byte-for-byte; richer versions,
        // duplicate fields, unknown JSON or transformation matrices fail closed.
        const std::string_view text(reinterpret_cast<const char*>(data.data() + box.start + box.header_size),
            box.size - box.header_size);
        if(original_copy&&read_u32(data.data()+box.start)!=0U&&copy_inline_transform_metadata(text))return true;
        constexpr std::string_view prefix = "LivePhotoExtension{\"coverFramePts\":";
        constexpr std::string_view suffix = ",\"desc\":\"OppoMotionVideoExt\",\"matrixCount\":0,\"version\":0,\"videoOrientation\":0}";
        if (!text.starts_with(prefix) || !text.ends_with(suffix) || text.size() <= prefix.size() + suffix.size()) return false;
        const auto number = text.substr(prefix.size(), text.size() - prefix.size() - suffix.size());
        if (number.size() > 18U || (number.size() > 1U && number[0] == '0')) return false;
        return std::all_of(number.begin(), number.end(), [](char c) { return c >= '0' && c <= '9'; });
    }
    if (box_type(data, box.start, "meta")) return offset_free_meta(data, box);
    static_boxes children;
    if (!children_of(data, box.start + box.header_size, box.start + box.size, children)) return false;
    if (box_type(data, box.start, "tapt")) {
        if (children.size() != 3U) return false;
        const char* types[] = {"clef", "prof", "enof"};
        for (size_t i = 0U; i < 3U; ++i) {
            const auto& child = children[i];
            if (!box_type(data, child.start, types[i]) || child.size != child.header_size + 12U ||
                read_u32(data.data() + child.start + child.header_size) != 0U) return false;
        }
        return true;
    }
    if (!box_type(data, box.start, "udta")) return false;
    std::vector<uint32_t> types;
    for (const auto& child : children) {
        const uint32_t type = read_u32(data.data() + child.start + 4U);
        if (std::find(types.begin(), types.end(), type) != types.end()) return false;
        types.push_back(type);
        if (box_type(data, child.start, "meta")) {
            if (!offset_free_meta(data, child)) return false;
        } else if (box_type(data, child.start, "loci")) {
            // ISO location information: inline strings and fixed-point values,
            // without item/chunk/external references. MOV muxers can derive it
            // from a source QuickTime location tag.
            size_t p = child.start + child.header_size;
            const size_t end = child.start + child.size;
            if (end - p < 7U || read_u32(data.data() + p) != 0U) return false;
            const uint16_t language = static_cast<uint16_t>((data[p + 4U] << 8U) | data[p + 5U]);
            if ((language & 0x8000U) != 0U) return false;
            for (const unsigned shift : {10U, 5U, 0U}) {
                const unsigned letter = (language >> shift) & 31U;
                if (letter < 1U || letter > 26U) return false;
            }
            p += 6U; // FullBox and packed language.
            const auto string_end = [&]() {
                while (p < end && data[p] != 0U) ++p;
                if (p == end) return false;
                ++p; return true;
            };
            if (!string_end() || end - p < 13U || data[p] > 2U) return false;
            p += 13U; // Role, longitude, latitude, altitude.
            if (!string_end() || !string_end() || p != end) return false;
        } else if (box_type(data, child.start, "Xtra")) {
            // MF emits an empty Windows Media Xtra placeholder in udta.
            // A populated Xtra graph remains unsupported; do not infer that
            // arbitrary vendor payloads are offset-free from their box type.
            if (child.size != child.header_size) return false;
        } else if ((type >> 24U) != 0xA9U&&!(original_copy&&copy_inline_user_data(data,child))) return false;
    }
    return true;
}

bool same_metadata_key(std::span<const uint8_t> a, const isobmff_box_header& x,
    std::span<const uint8_t> b, const isobmff_box_header& y) {
    if (std::memcmp(a.data() + x.start + 4U, b.data() + y.start + 4U, 4U) != 0) return false;
    if (!box_type(a, x.start, "uuid")) return true;
    return x.size >= x.header_size + 16U && y.size >= y.header_size + 16U &&
        std::memcmp(a.data() + x.start + x.header_size, b.data() + y.start + y.header_size, 16U) == 0;
}

bool static_inventory(std::span<const uint8_t> data, size_t begin, size_t end,
    bool video, static_boxes& inventory, bool top, bool movie, bool original_copy) {
    static_boxes children;
    inventory.clear();
    if (!children_of(data, begin, end, children)) return false;
    for (const auto& box : children) {
        const bool uuid = box_type(data, box.start, "uuid");
        if (top && !uuid) {
            // These are regenerated/copied container scaffolding. Reference
            // indexes such as sidx/mfra cannot be silently omitted/rebased.
            if (!box_type(data, box.start, "ftyp") && !box_type(data, box.start, "moov") &&
                !box_type(data, box.start, "mdat") && !box_type(data, box.start, "free") &&
                !box_type(data, box.start, "skip") && !box_type(data, box.start, "wide")) return false;
            continue;
        }
        if (!uuid && !(movie && (box_type(data, box.start, "lpex")||box_type(data,box.start,"gnre"))) && !box_type(data, box.start, "meta") && !box_type(data, box.start, "udta") &&
            !(video && box_type(data, box.start, "tapt"))) {
            const bool scaffold = box_type(data, box.start, "free") || box_type(data, box.start, "skip") ||
                (movie ? box_type(data, box.start, "mvhd") || box_type(data, box.start, "trak") :
                    box_type(data, box.start, "tkhd") || box_type(data, box.start, "edts") ||
                    box_type(data, box.start, "mdia"));
            // A/V tref and unknown graph-bearing children require an explicit
            // relocation contract. Do not silently ignore them as scaffolding.
            if (!scaffold) return false;
            continue;
        }
        if (uuid ? box.size < box.header_size + 16U : !offset_free_static(data, box,original_copy)) return false;
        // An implicit-to-EOF box cannot be safely relocated/appended.
        if (read_u32(data.data() + box.start) == 0U) return false;
        for (const auto& prior : inventory) {
            if (same_metadata_key(data, prior, data, box)) return false;
        }
        inventory.push_back(box);
    }
    return true;
}

const track_record* unique_video(const file_record& file) {
    const track_record* result = nullptr;
    for (const auto& track : file.tracks) {
        if (std::memcmp(track.handler, "vide", 4U) != 0) continue;
        if (result != nullptr) return nullptr;
        result = &track;
    }
    return result;
}

bool hdr_static_inventory(std::span<const uint8_t> data, const track_record& video, static_boxes& found) {
    found.clear();
    isobmff_box_header stsd{};size_t stsd_start = 0U;
    if (!unique_child(data, video.stbl_start, video.stbl_end, "stsd", stsd, stsd_start) ||
        stsd.size < stsd.header_size + 8U) return false;
    const size_t body = stsd.start + stsd.header_size;
    if (read_u32(data.data() + body + 4U) != 1U) return false;
    isobmff_box_header entry{};
    if (!try_read_box_header(data.data(), body + 8U, stsd.start + stsd.size, entry) ||
        entry.start + entry.size != stsd.start + stsd.size || entry.size < entry.header_size + 78U) return false;
    size_t p = entry.start + entry.header_size + 78U;
    const size_t end = entry.start + entry.size;
    while (p < end) {
        if (end - p == 4U && read_u32(data.data() + p) == 0U) break;
        isobmff_box_header child{};
        if (!try_read_box_header(data.data(), p, end, child)) return false;
        const bool mastering = box_type(data, p, "mdcv"), light = box_type(data, p, "clli");
        const bool vivid = box_type(data, p, "cuvv");
        const bool aperture = box_type(data, p, "clap"), aspect = box_type(data, p, "pasp"), field = box_type(data, p, "fiel");
        if (mastering || light || vivid || aperture || aspect || field) {
            const size_t payload = mastering ? 24U : light ? 4U : vivid ? 22U : aperture ? 32U : aspect ? 8U : 2U;
            if (child.size != child.header_size + payload) return false;
            const uint8_t* values = data.data() + child.start + child.header_size;
            if (vivid) {
                // Frozen Huawei configuration observed in the actual HEVC
                // sample. It contains no location references. Unknown Vivid
                // configurations are not inferred from the box type alone.
                constexpr std::array<uint8_t, 22> configuration{0, 1, 0, 4, 0, 5};
                if ((!box_type(data, entry.start, "hvc1") && !box_type(data, entry.start, "hev1")) ||
                    std::memcmp(values, configuration.data(), configuration.size()) != 0) return false;
            }
            if (aperture && (read_u32(values) == 0U || read_u32(values + 4U) == 0U ||
                read_u32(values + 8U) == 0U || read_u32(values + 12U) == 0U ||
                read_u32(values + 20U) == 0U || read_u32(values + 28U) == 0U)) return false;
            if (aspect && (read_u32(values) == 0U || read_u32(values + 4U) == 0U)) return false;
            // Current codec paths encode progressive frames. Copying an
            // interlaced declaration onto them would be a semantic lie.
            if (field && (values[0] != 1U || values[1] != 0U)) return false;
            for (const auto& prior : found)
                if (std::memcmp(data.data() + prior.start + 4U, data.data() + p + 4U, 4U) == 0) return false;
            found.push_back(child);
        }
        p += child.size;
    }
    return true;
}

bool track_rotates_90_or_270(std::span<const uint8_t> data, const track_record& track) {
    isobmff_box_header trak{}, tkhd{};
    size_t start = 0U;
    if (!try_read_box_header(data.data(), track.start, track.end, trak) ||
        !unique_child(data, track.start + trak.header_size, track.end, "tkhd", tkhd, start) ||
        tkhd.size < tkhd.header_size + 4U) return false;
    const uint8_t version = data[tkhd.start + tkhd.header_size];
    const size_t matrix_off = tkhd.header_size + (version == 1U ? 52U : 40U);
    if (tkhd.size < matrix_off + 36U) return false;
    const uint8_t* m = data.data() + tkhd.start + matrix_off;
    const int32_t a = static_cast<int32_t>(read_u32(m));
    const int32_t b = static_cast<int32_t>(read_u32(m + 4U));
    const int32_t c = static_cast<int32_t>(read_u32(m + 12U));
    const int32_t d = static_cast<int32_t>(read_u32(m + 16U));
    return a == 0 && d == 0 && b != 0 && c != 0;
}

bool track_axes_transposed(std::span<const uint8_t> source, const track_record& src_track,
    std::span<const uint8_t> target, const track_record& dst_track) {
    return track_rotates_90_or_270(source, src_track) != track_rotates_90_or_270(target, dst_track);
}

void write_canonical_pasp(std::span<const uint8_t> data, const isobmff_box_header& box,
    bool transpose, std::vector<uint8_t>& out) {
    out.assign(data.begin() + box.start, data.begin() + box.start + box.size);
    if (transpose && box.size == box.header_size + 8U) {
        std::memcpy(out.data() + box.header_size, data.data() + box.start + box.header_size + 4U, 4U);
        std::memcpy(out.data() + box.header_size + 4U, data.data() + box.start + box.header_size, 4U);
    }
}

bool same_static(std::span<const uint8_t> source, const static_boxes& a,
    std::span<const uint8_t> target, const static_boxes& b, bool transpose_pasp) {
    std::vector<uint8_t> expected_pasp;
    for (const auto& box : a) {
        const isobmff_box_header* found = nullptr;
        for (const auto& candidate : b) {
            if (same_metadata_key(source, box, target, candidate)) found = &candidate;
        }
        if (found == nullptr || found->size != box.size) return false;
        if (transpose_pasp && box_type(source, box.start, "pasp") && box.size == box.header_size + 8U) {
            write_canonical_pasp(source, box, true, expected_pasp);
            if (std::memcmp(expected_pasp.data(), target.data() + found->start, box.size) != 0) return false;
        } else if (std::memcmp(source.data() + box.start, target.data() + found->start, box.size) != 0) {
            return false;
        }
    }
    return true;
}

bool geometry_box(std::span<const uint8_t> data, size_t start) {
    return box_type(data, start, "clap") || box_type(data, start, "pasp") || box_type(data, start, "fiel") ||
        box_type(data, start, "cuvv");
}

bool hdr_only_box(std::span<const uint8_t> data, size_t start) {
    return box_type(data, start, "mdcv") || box_type(data, start, "clli") || box_type(data, start, "cuvv");
}

void filter_compatible_transcode_movie_boxes(std::span<const uint8_t> source, static_boxes& movie_boxes) {
    movie_boxes.erase(std::remove_if(movie_boxes.begin(), movie_boxes.end(), [&](const isobmff_box_header& box) {
        return !box_type(source, box.start, "uuid") && !offset_free_static(source, box, false);
    }), movie_boxes.end());
}

bool replace_child_bytes(std::span<const uint8_t> data, const isobmff_box_header& parent,
    const isobmff_box_header& child, std::span<const uint8_t> replacement, std::vector<uint8_t>& result) {
    if (child.start < parent.start + parent.header_size || child.start + child.size > parent.start + parent.size) return false;
    result.assign(data.begin() + parent.start, data.begin() + child.start);
    result.insert(result.end(), replacement.begin(), replacement.end());
    result.insert(result.end(), data.begin() + child.start + child.size, data.begin() + parent.start + parent.size);
    if (parent.header_size == 16U) write_u64(result.data() + 8U, result.size());
    else {
        if (result.size() > UINT32_MAX) return false;
        write_u32(result.data(), static_cast<uint32_t>(result.size()));
    }
    return true;
}

bool extract_validated_clap_dimensions(std::span<const uint8_t> source, const track_record& video,
    const static_boxes& hdr_boxes, uint32_t& aperture_w, uint32_t& aperture_h) {
    aperture_w = 0U; aperture_h = 0U;
    isobmff_box_header sd{}, se{};
    size_t start = 0U;
    if (!unique_child(source, video.stbl_start, video.stbl_end, "stsd", sd, start) ||
        sd.size < sd.header_size + 8U ||
        read_u32(source.data() + sd.start + sd.header_size + 4U) != 1U ||
        !try_read_box_header(source.data(), sd.start + sd.header_size + 8U, sd.start + sd.size, se) ||
        se.size < se.header_size + 78U) return false;
    const uint16_t sw = (static_cast<uint16_t>(source[se.start + se.header_size + 24U]) << 8) | source[se.start + se.header_size + 25U];
    const uint16_t sh = (static_cast<uint16_t>(source[se.start + se.header_size + 26U]) << 8) | source[se.start + se.header_size + 27U];
    for (const auto& box : hdr_boxes) {
        if (!box_type(source, box.start, "clap") || box.size != box.header_size + 32U) continue;
        const uint8_t* a = source.data() + box.start + box.header_size;
        const uint32_t wn = read_u32(a), wd = read_u32(a + 4U);
        const uint32_t hn = read_u32(a + 8U), hd = read_u32(a + 12U);
        const uint32_t xd = read_u32(a + 20U), yd = read_u32(a + 28U);
        if (wd == 0U || hd == 0U || xd == 0U || yd == 0U || wn % wd != 0U || hn % hd != 0U) return false;
        const uint32_t aw = wn / wd, ah = hn / hd;
        if (aw == 0U || ah == 0U || aw > sw || ah > sh) return false;
        const int64_t lx = static_cast<int64_t>(sw - aw) * xd +
            2 * static_cast<int64_t>(static_cast<int32_t>(read_u32(a + 16U)));
        const int64_t ty = static_cast<int64_t>(sh - ah) * yd +
            2 * static_cast<int64_t>(static_cast<int32_t>(read_u32(a + 24U)));
        const int64_t dx = 2 * static_cast<int64_t>(xd), dy = 2 * static_cast<int64_t>(yd);
        if (lx < 0 || ty < 0 || lx % dx != 0 || ty % dy != 0 ||
            lx / dx > static_cast<int64_t>(sw - aw) || ty / dy > static_cast<int64_t>(sh - ah)) return false;
        aperture_w = aw; aperture_h = ah;
        return true;
    }
    return false;
}

bool preserve_visual_geometry(std::span<const uint8_t> source, const track_record& input,
    std::span<const uint8_t> stage, const track_record& target, std::vector<uint8_t>& result,
    bool remove_aperture, bool hdr_degraded_to_sdr) {
    static_boxes metadata;
    if (!hdr_static_inventory(source, input, metadata)) return false;
    const auto visual_entry = [](std::span<const uint8_t> data, const track_record& track,
        isobmff_box_header& description, isobmff_box_header& entry) {
        size_t start = 0U;
        return unique_child(data, track.stbl_start, track.stbl_end, "stsd", description, start) &&
            description.size >= description.header_size + 8U &&
            read_u32(data.data() + description.start + description.header_size + 4U) == 1U &&
            try_read_box_header(data.data(), description.start + description.header_size + 8U,
                description.start + description.size, entry) && entry.size >= entry.header_size + 78U;
    };
    isobmff_box_header sd{}, se{}, td{}, te{};
    if (!visual_entry(source, input, sd, se) || !visual_entry(stage, target, td, te)) return false;
    // Exact coded dimensions (or transposed when rotated) are a prerequisite for copying source geometry.
    // When retiring a validated clean aperture after pixel crop, the exact integer aperture dimensions are also accepted.
    const uint16_t sw = (static_cast<uint16_t>(source[se.start + se.header_size + 24U]) << 8) | source[se.start + se.header_size + 25U];
    const uint16_t sh = (static_cast<uint16_t>(source[se.start + se.header_size + 26U]) << 8) | source[se.start + se.header_size + 27U];
    const uint16_t tw = (static_cast<uint16_t>(stage[te.start + te.header_size + 24U]) << 8) | stage[te.start + te.header_size + 25U];
    const uint16_t th = (static_cast<uint16_t>(stage[te.start + te.header_size + 26U]) << 8) | stage[te.start + te.header_size + 27U];
    bool dimensions_match = (sw == tw && sh == th) || (sw == th && sh == tw);
    if (!dimensions_match && remove_aperture) {
        uint32_t aw = 0U, ah = 0U;
        if (extract_validated_clap_dimensions(source, input, metadata, aw, ah)) {
            dimensions_match = (aw == tw && ah == th) || (aw == th && ah == tw);
        }
    }
    if (!dimensions_match) return false;
    std::vector<uint8_t> entry(stage.begin() + te.start, stage.begin() + te.start + te.header_size + 78U);
    size_t p = te.start + te.header_size + 78U;
    const size_t end = te.start + te.size;
    while (p < end) {
        if (end - p == 4U && read_u32(stage.data() + p) == 0U) break;
        isobmff_box_header child{};
        if (!try_read_box_header(stage.data(), p, end, child)) return false;
        const bool strip_box = geometry_box(stage, p) || (hdr_degraded_to_sdr && hdr_only_box(stage, p));
        if (!strip_box) entry.insert(entry.end(), stage.begin() + p, stage.begin() + p + child.size);
        p += child.size;
    }
    const bool axes_transposed = track_axes_transposed(source, input, stage, target);
    std::vector<uint8_t> pasp_buf;
    for (const auto& box : metadata) {
        if (!geometry_box(source, box.start)) continue;
        if (remove_aperture && box_type(source, box.start, "clap")) continue;
        if (hdr_degraded_to_sdr && hdr_only_box(source, box.start)) continue;
        if (axes_transposed && box_type(source, box.start, "pasp") && box.size == box.header_size + 8U) {
            // Transpose hSpacing <-> vSpacing when coded pixels were rotated 90°/270°.
            write_canonical_pasp(source, box, true, pasp_buf);
            entry.insert(entry.end(), pasp_buf.begin(), pasp_buf.end());
            continue;
        }
        entry.insert(entry.end(), source.begin() + box.start, source.begin() + box.start + box.size);
    }
    if (te.header_size == 16U) write_u64(entry.data() + 8U, entry.size());
    else { if (entry.size() > UINT32_MAX) return false; write_u32(entry.data(), static_cast<uint32_t>(entry.size())); }
    std::vector<uint8_t> child, parent;
    if (!replace_child_bytes(stage, td, te, entry, child)) return false;
    isobmff_box_header stbl{}, minf{}, mdia{}, trak{};
    size_t start = 0U;
    if (!try_read_box_header(stage.data(), target.start, target.end, trak) ||
        !unique_child(stage, target.start + trak.header_size, target.end, "mdia", mdia, start) ||
        !unique_child(stage, mdia.start + mdia.header_size, mdia.start + mdia.size, "minf", minf, start) ||
        !unique_child(stage, minf.start + minf.header_size, minf.start + minf.size, "stbl", stbl, start)) return false;
    if (!replace_child_bytes(stage, stbl, td, child, parent)) return false;
    child.swap(parent);
    if (!replace_child_bytes(stage, minf, stbl, child, parent)) return false;
    child.swap(parent);
    if (!replace_child_bytes(stage, mdia, minf, child, parent)) return false;
    child.swap(parent);
    return replace_child_bytes(stage, trak, mdia, child, result);
}

bool rewrite_static_parent(std::span<const uint8_t> source, const static_boxes& original,
    std::span<const uint8_t> target, size_t start, size_t end,
    const track_record* video, const std::vector<uint8_t>* rewritten_video,
    std::vector<uint8_t>& result, const track_record* audio,
    const std::vector<uint8_t>* rewritten_audio) {
    if (end - start < 8U || read_u32(target.data() + start) != end - start) return false;
    static_boxes children;
    if (!children_of(target, start + 8U, end, children)) return false;
    result.assign(target.begin() + start, target.begin() + start + 8U);
    std::vector<bool> used(original.size(), false);
    for (const auto& child : children) {
        if (audio != nullptr && child.start == audio->start) {
            result.insert(result.end(), rewritten_audio->begin(), rewritten_audio->end());
            continue;
        }
        if (video != nullptr && child.start == video->start) {
            result.insert(result.end(), rewritten_video->begin(), rewritten_video->end());
            continue;
        }
        size_t match = original.size();
        for (size_t i = 0U; i < original.size(); ++i) {
            if (same_metadata_key(source, original[i], target, child)) match = i;
        }
        if (match != original.size()) {
            if (used[match]) return false;
            used[match] = true;
            const auto& box = original[match];
            result.insert(result.end(), source.begin() + box.start, source.begin() + box.start + box.size);
        } else {
            const bool foreign_meta = box_type(target, child.start, "udta") ||
                box_type(target, child.start, "meta") ||
                box_type(target, child.start, "uuid") ||
                box_type(target, child.start, "lpex") ||
                box_type(target, child.start, "gnre");
            if (!foreign_meta) {
                result.insert(result.end(), target.begin() + child.start, target.begin() + child.start + child.size);
            }
        }
    }
    for (size_t i = 0U; i < original.size(); ++i) {
        if (!used[i]) {
            const auto& box = original[i];
            result.insert(result.end(), source.begin() + box.start, source.begin() + box.start + box.size);
        }
    }
    if (result.size() > UINT32_MAX) return false;
    write_u32(result.data(), static_cast<uint32_t>(result.size()));
    return true;
}
} // namespace isobmff_detail

bool capture_isobmff_static_metadata_evidence(std::span<const uint8_t> source,
    std::span<const uint8_t> output, isobmff_static_metadata_evidence& evidence,
    std::span<const isobmff_media_data_range> source_mdats,
    std::span<const isobmff_media_data_range> output_mdats, const char** rejection_reason,
    bool auxiliary_copy, bool inspect_copy_only_movie_metadata, bool aperture_retired,
    bool hdr_degraded_to_sdr, bool compatible_source_extras) noexcept {
    evidence = {};
    const auto reason = [&](const char* value) { if (rejection_reason != nullptr) *rejection_reason = value; };
    reason("container hierarchy/sample tables");
    try {
        file_record input{}, target{};
        if (!parse_file(source, input, source_mdats) || !parse_file(output, target, output_mdats)) return false;
        reason("MEBX track hierarchy/references");
        std::vector<track_record*> source_mebx, output_mebx;
        track_record *source_video = nullptr, *output_video = nullptr;
        if (!inspect_mebx_tracks(source, input, source_mebx, source_video) ||
            !inspect_mebx_tracks(output, target, output_mebx, output_video)) return false;
        const auto* a = unique_video(input); const auto* b = unique_video(target);
        if (a == nullptr || b == nullptr) return false;
        bool av = false, bv = false;
        const auto* aa = unique_audio(input, av); const auto* ba = unique_audio(target, bv);
        if (!av || !bv || (aa == nullptr) != (ba == nullptr)) return false;
        std::array<static_boxes, 4> s{}, t{};
        static_boxes sh, th;
        reason("scoped static metadata/media-tree classification");
        if (!scoped_inventory(source, input, s, auxiliary_copy, rejection_reason, inspect_copy_only_movie_metadata, compatible_source_extras) ||
            !scoped_inventory(output, target, t, auxiliary_copy, rejection_reason, inspect_copy_only_movie_metadata, false)) return false;
        if (compatible_source_extras && !auxiliary_copy) {
            filter_compatible_transcode_movie_boxes(source, s[1]);
        }
        if(auxiliary_copy) {
            std::vector<track_record*> sa,ta;
            if(!copy_additional_tracks(source,input,sa)||!copy_additional_tracks(output,target,ta)||sa.size()!=ta.size()||
                input.tracks.size()!=target.tracks.size()||!same_copy_track_graph(source,input,output,target))return false;
            for(size_t i=0;i<input.tracks.size();++i)
                if(input.tracks[i].track_id!=target.tracks[i].track_id||
                    std::memcmp(input.tracks[i].handler,target.tracks[i].handler,4U)!=0)return false;
        }
        reason("visual geometry/HDR descriptor classification");
        if (!hdr_static_inventory(source, *a, sh) || !hdr_static_inventory(output, *b, th)) return false;
        uint32_t clap_w = 0U, clap_h = 0U;
        const bool has_clap_dims = aperture_retired && extract_validated_clap_dimensions(source, *a, sh, clap_w, clap_h);
        uint32_t pasp_h = 0U, pasp_v = 0U;
        for (const auto& box : sh) {
            if (box_type(source, box.start, "pasp") && box.size == box.header_size + 8U) {
                pasp_h = read_u32(source.data() + box.start + box.header_size);
                pasp_v = read_u32(source.data() + box.start + box.header_size + 4U);
                break;
            }
        }
        if (aperture_retired) {
            if (std::any_of(th.begin(), th.end(), [&](const auto& box) { return box_type(output, box.start, "clap"); }))
                return false;
            sh.erase(std::remove_if(sh.begin(), sh.end(), [&](const auto& box) { return box_type(source, box.start, "clap"); }), sh.end());
        }
        if (hdr_degraded_to_sdr) {
            if (std::any_of(th.begin(), th.end(), [&](const auto& box) { return hdr_only_box(output, box.start); }))
                return false;
            sh.erase(std::remove_if(sh.begin(), sh.end(), [&](const auto& box) { return hdr_only_box(source, box.start); }), sh.end());
        }
        const bool axes_transposed = track_axes_transposed(source, *a, output, *b);
        if (sh.size() != th.size() || !same_static(source, sh, output, th, axes_transposed)) return false;
        reason("scoped metadata byte comparison");
        lpb::crypto::sha256_ctx source_hash, output_hash;
        std::vector<uint8_t> canonical_pasp;
        for (uint8_t scope = 0U; scope < 5U; ++scope) {
            const auto& original = scope == 4U ? sh : s[scope];
            const auto& actual = scope == 4U ? th : t[scope];
            const bool transpose_scope_pasp = (scope == 4U) && axes_transposed;
            if (!same_static(source, original, output, actual, transpose_scope_pasp)) return false;
            for (const auto& box : original) {
                const auto it = std::find_if(actual.begin(), actual.end(), [&](const auto& candidate) {
                    return same_metadata_key(source, box, output, candidate);
                });
                if (it == actual.end()) return false;
                source_hash.update(&scope, 1U); output_hash.update(&scope, 1U);
                if (transpose_scope_pasp && box_type(source, box.start, "pasp") && box.size == box.header_size + 8U) {
                    write_canonical_pasp(source, box, true, canonical_pasp);
                    source_hash.update(canonical_pasp.data(), canonical_pasp.size());
                } else {
                    source_hash.update(source.data() + box.start, box.size);
                }
                output_hash.update(output.data() + it->start, it->size);
                ++evidence.box_count;
                if (box_type(source, box.start, "uuid")) ++evidence.opaque_count;
                if (scope == 3U) ++evidence.audio_count;
            }
        }
        reason("movie/track/media header metadata comparison");
        header_projections source_headers{}, output_headers{};
        if (!capture_header_metadata(source, input, source_headers) || !capture_header_metadata(output, target, output_headers)) return false;
        for (uint8_t index = 0U; index < source_headers.size(); ++index) {
            if (source_headers[index].empty()) continue;
            if (has_clap_dims && index == 1U &&
                source_headers[1].size() == 104U && output_headers[1].size() == 104U) {
                const uint32_t out_w = read_u32(output_headers[1].data() + 96U);
                const uint32_t out_h = read_u32(output_headers[1].data() + 100U);
                const uint32_t src_w = read_u32(source_headers[1].data() + 96U);
                const uint32_t src_h = read_u32(source_headers[1].data() + 100U);
                const uint32_t aw_fp = clap_w << 16U;
                const uint32_t ah_fp = clap_h << 16U;
                const bool matches_source = (out_w == src_w && out_h == src_h);
                bool matches_clap = (out_w == aw_fp && out_h == ah_fp) || (out_w == ah_fp && out_h == aw_fp);
                if (!matches_clap && pasp_h != 0U && pasp_v != 0U) {
                    const auto pasp_match = [&](uint32_t w, uint32_t h) {
                        const uint64_t exact_fp = (static_cast<uint64_t>(w) << 16U) * pasp_h / pasp_v;
                        const uint64_t int_fp = ((static_cast<uint64_t>(w) * pasp_h) / pasp_v) << 16U;
                        return out_h == (h << 16U) && (static_cast<uint64_t>(out_w) == exact_fp || static_cast<uint64_t>(out_w) == int_fp);
                    };
                    matches_clap = pasp_match(clap_w, clap_h) || pasp_match(clap_h, clap_w);
                }
                if (!matches_source && !matches_clap) {
                    reason("video tkhd display dimensions do not match source or validated clap aperture");
                    return false;
                }
                if (matches_clap) {
                    write_u32(source_headers[1].data() + 96U, out_w);
                    write_u32(source_headers[1].data() + 100U, out_h);
                }
            }
            if (source_headers[index] != output_headers[index]) {
                reason("movie/track/media header metadata differs");
                return false;
            }
            const uint8_t scope = static_cast<uint8_t>(5U + index);
            source_hash.update(&scope, 1U); output_hash.update(&scope, 1U);
            source_hash.update(source_headers[index].data(), source_headers[index].size());
            output_hash.update(output_headers[index].data(), output_headers[index].size());
            ++evidence.box_count;
            if (index >= 5U) ++evidence.audio_count;
        }
        source_hash.finalize(evidence.source_sha256);
        output_hash.finalize(evidence.output_sha256);
        reason(nullptr);
        return std::memcmp(evidence.source_sha256, evidence.output_sha256, 32U) == 0;
    } catch (...) { evidence = {}; return false; }
}

bool validate_isobmff_static_metadata(std::span<const uint8_t> source,
    std::span<const uint8_t> output, bool aperture_retired,
    bool hdr_degraded_to_sdr, bool compatible_source_extras) noexcept {
    isobmff_static_metadata_evidence evidence{};
    return capture_isobmff_static_metadata_evidence(source, output, evidence, {}, {}, nullptr, false, false,
        aperture_retired, hdr_degraded_to_sdr, compatible_source_extras);
}

bool map_isobmff_handler_names(std::span<const uint8_t> source, std::span<const uint8_t> target,
    std::vector<uint8_t>& output, std::span<const isobmff_media_data_range> source_mdats,
    std::span<const isobmff_media_data_range> target_mdats) noexcept {
    output.clear();
    try {
        file_record before{}, after{};
        if (!parse_file(source, before, source_mdats) || !parse_file(target, after, target_mdats)) return false;
        output.assign(target.begin(), target.end());
        if (!patch_handler_names(source, before, output, after, false,true)) { output.clear(); return false; }
        return true;
    } catch (...) { output.clear(); return false; }
}

bool supports_isobmff_color_conversion_geometry(std::span<const uint8_t> source) noexcept {
    try {
        file_record input{};
        if (!parse_file(source, input)) return false;
        const auto* video = unique_video(input);
        if (!video) return false;
        isobmff_box_header track{};
        static_boxes children;
        if (!try_read_box_header(source.data(), video->start, video->end, track) ||
            !children_of(source, video->start + track.header_size, video->end, children)) return false;
        return std::none_of(children.begin(), children.end(), [&](const auto& child) {
            return box_type(source, child.start, "tapt");
        });
    } catch (...) { return false; }
}

bool remove_isobmff_clean_aperture(std::span<const uint8_t> stage, std::vector<uint8_t>& output) noexcept {
    output.clear();
    try {
        file_record target{};
        if(!parse_file(stage,target)||target.moov_header_size!=8) return false;
        const auto* video=unique_video(target);
        if(!video) return false;
        std::vector<uint8_t> track,movie;
        isobmff_box_header moov{}, video_trak{};
        if(!try_read_box_header(stage.data(),target.moov_start,target.moov_end,moov)||
            !try_read_box_header(stage.data(),video->start,video->end,video_trak)||
            !preserve_visual_geometry(stage,*video,stage,*video,track,true)||
            !replace_child_bytes(stage,moov,video_trak,track,movie)) return false;
        const int64_t delta=int64_t(movie.size())-int64_t(target.moov_end-target.moov_start);
        if(delta&&!shift_chunk_offsets(movie,0,target.moov_end,delta)) return false;
        output.insert(output.end(),stage.begin(),stage.begin()+target.moov_start);
        output.insert(output.end(),movie.begin(),movie.end());
        output.insert(output.end(),stage.begin()+target.moov_end,stage.end());
        file_record final{};static_boxes before,after;
        if(!parse_file(output,final)) return false;
        const auto* actual=unique_video(final);
        if(!actual||!hdr_static_inventory(stage,*video,before)||!hdr_static_inventory(output,*actual,after)) return false;
        before.erase(std::remove_if(before.begin(),before.end(),[&](const auto& b){return box_type(stage,b.start,"clap");}),before.end());
        return before.size()==after.size() && same_static(stage,before,output,after);
    }catch(...){output.clear();return false;}
}

bool preserve_isobmff_copy_display_geometry(std::span<const uint8_t> source,
    std::span<const uint8_t> stage, std::vector<uint8_t>& output, bool& changed) noexcept {
    output.clear();changed=false;
    try {
        file_record input{},target{};
        if(!parse_file(source,input)||!parse_file(stage,target)||target.moov_header_size!=8U)return false;
        const auto* original=unique_video(input);const auto* actual=unique_video(target);
        if(!original||!actual)return false;
        std::vector<uint8_t> track,movie;
        isobmff_box_header moov{}, video_trak{};
        if(!try_read_box_header(stage.data(),target.moov_start,target.moov_end,moov)||
            !try_read_box_header(stage.data(),actual->start,actual->end,video_trak)||
            !preserve_visual_geometry(source,*original,stage,*actual,track)||
            !replace_child_bytes(stage,moov,video_trak,track,movie))return false;
        const int64_t delta=int64_t(movie.size())-int64_t(target.moov_end-target.moov_start);
        if(delta&&!shift_chunk_offsets(movie,0U,target.moov_end,delta))return false;
        output.insert(output.end(),stage.begin(),stage.begin()+target.moov_start);
        output.insert(output.end(),movie.begin(),movie.end());
        output.insert(output.end(),stage.begin()+target.moov_end,stage.end());
        file_record final{};static_boxes before,after;
        if(!parse_file(output,final))return false;
        const auto* video=unique_video(final);
        if(!video||!hdr_static_inventory(source,*original,before)||!hdr_static_inventory(output,*video,after))return false;
        before.erase(std::remove_if(before.begin(),before.end(),[&](const auto& b){return !geometry_box(source,b.start);}),before.end());
        after.erase(std::remove_if(after.begin(),after.end(),[&](const auto& b){return !geometry_box(output,b.start);}),after.end());
        const bool axes_transposed = track_axes_transposed(source, *original, output, *video);
        if(before.size()!=after.size()||!same_static(source,before,output,after,axes_transposed))return false;
        changed=output.size()!=stage.size()||!std::equal(output.begin(),output.end(),stage.begin());return true;
    } catch(...){output.clear();changed=false;return false;}
}

bool preserve_isobmff_static_metadata(std::span<const uint8_t> source,
    std::span<const uint8_t> stage, std::vector<uint8_t>& output, bool& changed,
    const char** reason, bool remove_aperture,
    bool hdr_degraded_to_sdr, bool compatible_source_extras) noexcept {
    output.clear(); changed = false;
    const auto fail = [&](const char* msg) { if (reason) *reason = msg; return false; };
    try {
        file_record input{}, target{};
        if (!parse_file(source, input)) return fail("parse_file source");
        if (!parse_file(stage, target)) return fail("parse_file stage");
        if (target.moov_header_size != 8U) return fail("stage moov_header_size != 8");
        const auto* a = unique_video(input); const auto* b = unique_video(target);
        bool av = false, bv = false;
        const auto* aa = unique_audio(input, av); const auto* ba = unique_audio(target, bv);
        if (!av) return fail("audio input invalid");
        if (!bv) return fail("audio stage invalid");
        if (a == nullptr) return fail("video input null");
        if (b == nullptr) return fail("video stage null");
        if ((aa == nullptr) != (ba == nullptr)) return fail("audio track presence mismatch");
        std::array<static_boxes, 4> s{}, t{};
        if (!scoped_inventory(source, input, s, false, reason, false, compatible_source_extras)) return fail("scoped_inventory source");
        if (!scoped_inventory(stage, target, t, false, reason, false, false)) return fail("scoped_inventory stage");
        if (compatible_source_extras) {
            filter_compatible_transcode_movie_boxes(source, s[1]);
        }
        // Rebuild tracks first, then substitute both into one movie rewrite.
        std::vector<uint8_t> video, audio, movie, geometry_track, mapped;
        isobmff_box_header original{}, actual{};
        if (!preserve_visual_geometry(source, *a, stage, *b, geometry_track, remove_aperture, hdr_degraded_to_sdr)) return fail("preserve_visual_geometry");
        if (!try_read_box_header(source.data(), a->start, a->end, original)) return fail("try_read_box_header a");
        if (!try_read_box_header(geometry_track.data(), 0U, geometry_track.size(), actual)) return fail("try_read_box_header geometry_track");
        if (!map_header_parent(source, original, geometry_track, actual, mapped, nullptr, remove_aperture)) return fail("map_header_parent video");
        if (!rewrite_static_parent(source, s[2], mapped, 0U, mapped.size(), nullptr, nullptr, video)) return fail("rewrite_static_parent video");
        if (aa != nullptr) {
            if (!try_read_box_header(source.data(), aa->start, aa->end, original)) return fail("try_read_box_header aa");
            if (!try_read_box_header(stage.data(), ba->start, ba->end, actual)) return fail("try_read_box_header ba");
            if (!map_header_parent(source, original, stage, actual, mapped)) return fail("map_header_parent audio");
            if (!rewrite_static_parent(source, s[3], mapped, 0U, mapped.size(), nullptr, nullptr, audio)) return fail("rewrite_static_parent audio");
        }
        if (!rewrite_static_parent(source, s[1], stage, target.moov_start, target.moov_end,
                b, &video, movie, ba, ba == nullptr ? nullptr : &audio)) return fail("rewrite_static_parent moov");
        if (!try_read_box_header(source.data(), input.moov_start, input.moov_end, original)) return fail("try_read_box_header input moov");
        if (!try_read_box_header(movie.data(), 0U, movie.size(), actual)) return fail("try_read_box_header actual moov");
        const char* mhp_err = nullptr; if (!map_header_parent(source, original, movie, actual, mapped, &mhp_err)) { if (reason) *reason = mhp_err ? mhp_err : "map_header_parent movie"; return false; }
        movie.swap(mapped);
        const int64_t delta = static_cast<int64_t>(movie.size()) - static_cast<int64_t>(target.moov_end - target.moov_start);
        if (delta != 0 && !shift_chunk_offsets(movie, 0U, target.moov_end, delta)) return fail("shift_chunk_offsets");
        std::vector<uint8_t> result;
        result.insert(result.end(), stage.begin(), stage.begin() + target.moov_start);
        result.insert(result.end(), movie.begin(), movie.end());
        result.insert(result.end(), stage.begin() + target.moov_end, stage.end());
        // Top UUIDs are appended after the existing file; never before mdat.
        for (const auto& box : s[0]) {
            const auto it = std::find_if(t[0].begin(), t[0].end(), [&](const auto& candidate) {
                return same_metadata_key(source, box, stage, candidate);
            });
            if (it != t[0].end()) {
                if (it->size != box.size || std::memcmp(stage.data() + it->start, source.data() + box.start, box.size) != 0) return fail("top uuid mismatch");
            } else result.insert(result.end(), source.begin() + box.start, source.begin() + box.start + box.size);
        }
        file_record named_target{};
        if (!parse_file(result, named_target)) return fail("parse_file result");
        if (!patch_handler_names(source, input, result, named_target, false)) return fail("patch_handler_names");
        const char* val_err = nullptr;
        isobmff_static_metadata_evidence ev{};
        if (!capture_isobmff_static_metadata_evidence(source, result, ev, {}, {}, &val_err, false, false,
                remove_aperture, hdr_degraded_to_sdr, compatible_source_extras)) {
            if (reason) *reason = val_err ? val_err : "validate_static_metadata";
            return false;
        }
        changed = result.size() != stage.size() || !std::equal(result.begin(), result.end(), stage.begin());
        output.swap(result);
        return true;
    } catch (...) { output.clear(); changed = false; return fail("exception"); }
}

namespace {
constexpr std::string_view capture_key = "com.apple.quicktime.creationdate";
constexpr std::string_view gps_key = "com.apple.quicktime.location.ISO6709";
constexpr std::string_view location_key_prefix = "com.apple.quicktime.location.";
constexpr std::string_view make_key = "com.apple.quicktime.make";
constexpr std::string_view model_key = "com.apple.quicktime.model";
constexpr std::string_view software_key = "com.apple.quicktime.software";
constexpr std::string_view lens_model_key = "com.apple.quicktime.camera.lens_model";
constexpr std::string_view camera_key_prefix = "com.apple.quicktime.camera.";

bool is_location_key(std::string_view key) noexcept
{
    return key == gps_key || key.starts_with(location_key_prefix);
}

bool is_camera_identity_key(std::string_view key) noexcept
{
    return key == make_key || key == model_key || key == software_key ||
        key == lens_model_key || key.starts_with(camera_key_prefix);
}

bool try_parse_iso8601_to_quicktime_epoch(std::string_view text, uint64_t& out_qt_seconds) noexcept
{
    out_qt_seconds = 0U;
    if (text.size() < 19U) return false;
    auto parse_digits = [&](size_t pos, size_t count, int& out_val) noexcept -> bool {
        if (pos + count > text.size()) return false;
        int val = 0;
        for (size_t i = 0U; i < count; ++i) {
            const char ch = text[pos + i];
            if (ch < '0' || ch > '9') return false;
            val = val * 10 + (ch - '0');
        }
        out_val = val;
        return true;
    };

    int year = 0, month = 0, day = 0, hour = 0, minute = 0, second = 0;
    if (!parse_digits(0U, 4U, year) || text[4] != '-' ||
        !parse_digits(5U, 2U, month) || text[7] != '-' ||
        !parse_digits(8U, 2U, day) || (text[10] != 'T' && text[10] != 't' && text[10] != ' ') ||
        !parse_digits(11U, 2U, hour) || text[13] != ':' ||
        !parse_digits(14U, 2U, minute) || text[16] != ':' ||
        !parse_digits(17U, 2U, second))
        return false;

    if (year < 1904 || year > 9999 || month < 1 || month > 12 ||
        hour < 0 || hour > 23 || minute < 0 || minute > 59 || second < 0 || second > 59)
        return false;

    const bool leap = (year % 4 == 0 && (year % 100 != 0 || year % 400 == 0));
    constexpr int kDaysInMonth[12] = {31, 28, 31, 30, 31, 30, 31, 31, 30, 31, 30, 31};
    const int max_day = (month == 2 && leap) ? 29 : kDaysInMonth[month - 1];
    if (day < 1 || day > max_day) return false;

    size_t pos = 19U;
    if (pos < text.size() && text[pos] == '.') {
        ++pos;
        const size_t frac_start = pos;
        while (pos < text.size() && text[pos] >= '0' && text[pos] <= '9') ++pos;
        if (pos == frac_start) return false;
    }

    int64_t tz_offset_sec = 0;
    if (pos < text.size()) {
        const char tz = text[pos];
        if (tz == 'Z' || tz == 'z') {
            ++pos;
        } else if (tz == '+' || tz == '-') {
            const int64_t sign = (tz == '+') ? 1 : -1;
            ++pos;
            int tz_h = 0, tz_m = 0;
            if (!parse_digits(pos, 2U, tz_h)) return false;
            pos += 2U;
            if (pos < text.size() && text[pos] == ':') ++pos;
            if (!parse_digits(pos, 2U, tz_m)) return false;
            pos += 2U;
            if (tz_h > 14 || tz_m > 59 || (tz_h == 14 && tz_m > 0)) return false;
            tz_offset_sec = sign * (static_cast<int64_t>(tz_h) * 3600LL + static_cast<int64_t>(tz_m) * 60LL);
        } else {
            return false;
        }
    }
    if (pos != text.size()) return false;

    // Howard Hinnant civil-to-days since 1970-01-01
    const int64_t y_adj = static_cast<int64_t>(year) - (month <= 2 ? 1 : 0);
    const int64_t era = (y_adj >= 0 ? y_adj : y_adj - 399) / 400;
    const int64_t yoe = y_adj - era * 400;
    const int64_t doy = (153 * (static_cast<int64_t>(month) + (month > 2 ? -3 : 9)) + 2) / 5 + day - 1;
    const int64_t doe = yoe * 365 + yoe / 4 - yoe / 100 + doy;
    const int64_t unix_days = era * 146097 + doe - 719468;

    const int64_t utc_unix_sec =
        unix_days * 86400LL +
        static_cast<int64_t>(hour) * 3600LL +
        static_cast<int64_t>(minute) * 60LL +
        static_cast<int64_t>(second) -
        tz_offset_sec;
    constexpr int64_t kQuickTimeToUnixEpochSeconds = 2082844800LL; // 1904-01-01 to 1970-01-01
    const int64_t qt_sec = utc_unix_sec + kQuickTimeToUnixEpochSeconds;
    if (qt_sec < 0) return false;
    out_qt_seconds = static_cast<uint64_t>(qt_sec);
    return true;
}

std::span<const uint8_t> body_of(std::span<const uint8_t> bytes, const isobmff_box_header& box)
{
    return bytes.subspan(box.start + box.header_size, box.size - box.header_size);
}

void append_editor_box(std::vector<uint8_t>& output, uint32_t fourcc, std::span<const uint8_t> body)
{
    size_t pos = output.size();
    output.resize(pos + 8);
    write_u32(output.data() + pos, static_cast<uint32_t>(body.size() + 8));
    write_u32(output.data() + pos + 4, fourcc);
    output.insert(output.end(), body.begin(), body.end());
}

bool editor_keyed_meta(std::span<const uint8_t> video, const isobmff_box_header& meta,
    std::vector<std::string>& keys, std::vector<uint8_t>& handler, std::vector<static_boxes::value_type>& items,
    bool& keyed, bool& full_box)
{
    keyed = false;
    auto payload = body_of(video, meta);
    if (payload.size() < 8) return false;
    full_box = read_u32(payload.data()) == 0;
    static_boxes children;
    if (!children_of(video, meta.start + meta.header_size + (full_box ? 4 : 0), meta.start + meta.size, children))
        return false;
    for (const auto& box : children) {
        if (!box_type(video, box.start, "hdlr")) continue;
        auto content = body_of(video, box);
        if (content.size() >= 12 && std::memcmp(content.data() + 8, "mdta", 4) == 0) {
            keyed = true;
            handler.assign(content.begin(), content.end());
        }
    }
    if (!keyed) return true;
    if (!offset_free_meta(video, meta)) return false;
    for (const auto& box : children) {
        if (box_type(video, box.start, "keys")) {
            auto values = body_of(video, box).subspan(8);
            while (!values.empty()) {
                const auto len = read_u32(values.data());
                keys.emplace_back(reinterpret_cast<const char*>(values.data() + 8), len - 8);
                values = values.subspan(len);
            }
        } else if (box_type(video, box.start, "ilst")) {
            if (!children_of(video, box.start + box.header_size, box.start + box.size, items)) return false;
        }
    }
    return true;
}

std::vector<uint8_t> editor_keyed_box(std::span<const uint8_t> video, std::vector<std::string> keys,
    std::span<const uint8_t> handler, const static_boxes& items, bool full_box,
    const char* time, const char* location, bool strip_camera_model, bool omit_if_empty = false)
{
    std::vector<uint8_t> key_data(8, 0), item_data, children(full_box ? 4u : 0u, 0), result;
    std::vector<std::string> rebuilt_keys;
    rebuilt_keys.reserve(keys.size() + 2U);
    for (const auto& item : items) {
        const auto index = read_u32(video.data() + item.start + 4);
        const auto& key_name = keys[index - 1];
        if ((time && key_name == capture_key) ||
            (location && is_location_key(key_name)) ||
            (strip_camera_model && is_camera_identity_key(key_name)))
            continue;
        rebuilt_keys.push_back(key_name);
        const uint32_t new_index = static_cast<uint32_t>(rebuilt_keys.size());
        auto payload = body_of(video, item);
        append_editor_box(item_data, new_index, payload);
    }
    keys = std::move(rebuilt_keys);
    const auto add = [&](std::string_view name, const char* value) {
        if (!value || !*value) return;
        auto key = std::find(keys.begin(), keys.end(), name);
        size_t index = static_cast<size_t>(key - keys.begin()) + 1;
        if (key == keys.end()) keys.emplace_back(name);
        std::vector<uint8_t> payload(8, 0), wrapped;
        write_u32(payload.data(), 1);
        payload.insert(payload.end(), value, value + std::strlen(value));
        append_editor_box(wrapped, 0x64617461, payload); // data
        append_editor_box(item_data, static_cast<uint32_t>(index), wrapped);
    };
    add(capture_key, time);
    add(gps_key, location);
    if (omit_if_empty && keys.empty())
        return result;
    for (auto& key : keys)
        append_editor_box(key_data, 0x6d647461,
            {reinterpret_cast<const uint8_t*>(key.data()), key.size()}); // mdta
    write_u32(key_data.data() + 4, static_cast<uint32_t>(keys.size()));
    append_editor_box(children, 0x68646c72, handler); // hdlr
    append_editor_box(children, 0x6b657973, key_data); // keys
    append_editor_box(children, 0x696c7374, item_data); // ilst
    append_editor_box(result, 0x6d657461, children); // meta
    return result;
}

bool process_editor_track(std::span<const uint8_t> video, const isobmff_box_header& trak,
    const char* location, bool strip_camera_model, std::vector<uint8_t>& result)
{
    static_boxes children;
    if (!children_of(video, trak.start + trak.header_size, trak.start + trak.size, children))
        return false;
    const char* strip_only_location = (location && !*location) ? "" : nullptr;
    bool modified = false;
    std::vector<uint8_t> rebuilt;
    for (const auto& box : children) {
        if (box_type(video, box.start, "meta")) {
            std::vector<std::string> keys;
            std::vector<uint8_t> handler;
            static_boxes items;
            bool keyed = false, full_box = false;
            if (!editor_keyed_meta(video, box, keys, handler, items, keyed, full_box))
                return false;
            if (keyed) {
                bool has_target_key = false;
                for (const auto& item : items) {
                    const auto index = read_u32(video.data() + item.start + 4);
                    const auto& key_name = keys[index - 1];
                    if ((strip_camera_model && is_camera_identity_key(key_name)) ||
                        (strip_only_location && is_location_key(key_name))) {
                        has_target_key = true;
                        break;
                    }
                }
                if (has_target_key) {
                    modified = true;
                    auto updated = editor_keyed_box(
                        video, std::move(keys), handler, items, full_box,
                        nullptr, strip_only_location, strip_camera_model, true);
                    rebuilt.insert(rebuilt.end(), updated.begin(), updated.end());
                    continue;
                }
            }
        }
        rebuilt.insert(rebuilt.end(), video.begin() + box.start, video.begin() + box.start + box.size);
    }
    if (!modified) {
        result.insert(result.end(), video.begin() + trak.start, video.begin() + trak.start + trak.size);
        return true;
    }
    if (rebuilt.size() > UINT32_MAX - 8U)
        return false;
    append_editor_box(result, 0x7472616bU, rebuilt); // trak
    return true;
}

bool process_editor_movie(std::span<const uint8_t> video, const isobmff_box_header& parent,
    const char* time, const char* location, bool strip_camera_model, bool update_mvhd_time,
    editor_video_metadata* observed, std::vector<uint8_t>& result, size_t& keyed_count, bool movie)
{
    static_boxes children;
    if (!children_of(video, parent.start + parent.header_size, parent.start + parent.size, children)) return false;
    uint64_t mvhd_qt_seconds = 0U;
    const bool has_mvhd_qt_seconds = !observed && movie && update_mvhd_time &&
        time != nullptr && time[0] != '\0' &&
        try_parse_iso8601_to_quicktime_epoch(time, mvhd_qt_seconds);

    std::vector<uint8_t> rebuilt;
    for (const auto& box : children) {
        auto content = body_of(video, box);
        if (movie && box_type(video, box.start, "udta")) {
            if (!process_editor_movie(video, box, time, location, strip_camera_model, update_mvhd_time,
                    observed, rebuilt, keyed_count, false)) return false;
            continue;
        }
        if (!observed && movie && box_type(video, box.start, "trak") &&
            (strip_camera_model || (location && !*location))) {
            if (!process_editor_track(video, box, location, strip_camera_model, rebuilt))
                return false;
            continue;
        }
        if (box_type(video, box.start, "meta")) {
            std::vector<std::string> keys;
            std::vector<uint8_t> handler;
            static_boxes items;
            bool keyed = false, full_box = false;
            if (!editor_keyed_meta(video, box, keys, handler, items, keyed, full_box)) return false;
            if (keyed) {
                ++keyed_count;
                if (observed != nullptr) {
                    for (const auto& item : items) {
                        const auto id = read_u32(video.data() + item.start + 4);
                        const auto& key = keys[id - 1];
                        if (key != capture_key && key != gps_key) continue;
                        isobmff_box_header value{};
                        if (!try_read_box_header(video.data(), item.start + item.header_size, item.start + item.size, value))
                            return false;
                        auto data = body_of(video, value);
                        if (read_u32(data.data()) != 1 || data.size() > 256) continue;
                        auto& field = key == capture_key ? observed->capture_time : observed->location;
                        field.assign(reinterpret_cast<const char*>(data.data() + 8), data.size() - 8);
                    }
                } else {
                    auto updated = editor_keyed_box(
                        video, std::move(keys), handler, items, full_box, time, location, strip_camera_model);
                    rebuilt.insert(rebuilt.end(), updated.begin(), updated.end());
                    continue;
                }
            }
        } else if (read_u32(video.data() + box.start + 4) == 0xa978797a) { // legacy ©xyz
            if (observed != nullptr && observed->location.empty() && content.size() > 4 && content.size() <= 260) {
                auto length = static_cast<size_t>((content[0] << 8) | content[1]);
                if (length <= content.size() - 4)
                    observed->location.assign(reinterpret_cast<const char*>(content.data() + 4), length);
            } else if (location) continue;
        } else if (!observed && !movie && strip_camera_model &&
            (read_u32(video.data() + box.start + 4) == 0xa96d616bU || // ©mak
             read_u32(video.data() + box.start + 4) == 0xa96d6f64U || // ©mod
             read_u32(video.data() + box.start + 4) == 0xa9737772U)) { // ©swr
            continue;
        } else if (movie && box_type(video, box.start, "mvhd") && content.size() >= 12) {
            if (observed != nullptr) {
                if (content[0] == 0) observed->movie_creation = read_u32(content.data() + 4);
                else if (content[0] == 1) observed->movie_creation = read_u64(content.data() + 4);
            } else if (has_mvhd_qt_seconds) {
                const size_t start_pos = rebuilt.size();
                rebuilt.insert(rebuilt.end(), video.begin() + box.start, video.begin() + box.start + box.size);
                uint8_t* mvhd_body = rebuilt.data() + start_pos + box.header_size;
                if (content[0] == 0 && content.size() >= 12U && mvhd_qt_seconds <= UINT32_MAX) {
                    write_u32(mvhd_body + 4U, static_cast<uint32_t>(mvhd_qt_seconds));
                    write_u32(mvhd_body + 8U, static_cast<uint32_t>(mvhd_qt_seconds));
                } else if (content[0] == 1 && content.size() >= 20U) {
                    write_u64(mvhd_body + 4U, mvhd_qt_seconds);
                    write_u64(mvhd_body + 12U, mvhd_qt_seconds);
                }
                continue;
            }
        }
        if (!observed)
            rebuilt.insert(rebuilt.end(), video.begin() + box.start, video.begin() + box.start + box.size);
    }
    if (observed) return true;
    if (movie && !keyed_count && ((time && *time) || (location && *location))) {
        std::array<uint8_t, 24> handler{};
        std::memcpy(handler.data() + 8, "mdta", 4);
        auto added = editor_keyed_box({}, {}, handler, {}, true, time, location, strip_camera_model);
        rebuilt.insert(rebuilt.end(), added.begin(), added.end());
    }
    append_editor_box(result, movie ? 0x6d6f6f76 : 0x75647461, rebuilt); // moov or udta
    return true;
}

bool write_editor_video_metadata_impl(std::span<const uint8_t> video, const char* time, const char* location,
    bool strip_camera_model, bool update_mvhd_time, std::vector<uint8_t>& result) noexcept
try {
    file_record file{};
    if (!parse_file(video, file) || file.moov_header_size != 8) return false;
    isobmff_box_header movie{};
    if (!try_read_box_header(video.data(), file.moov_start, file.moov_end, movie)) return false;
    size_t keyed_count = 0;
    std::vector<uint8_t> updated;
    if (!process_editor_movie(video, movie, time, location, strip_camera_model, update_mvhd_time,
            nullptr, updated, keyed_count, true)) return false;
    const auto delta = static_cast<int64_t>(updated.size()) - static_cast<int64_t>(movie.size);
    if (delta && !shift_chunk_offsets(updated, 0, file.moov_end, delta)) return false;
    std::vector<uint8_t> staged(video.begin(), video.begin() + file.moov_start);
    staged.insert(staged.end(), updated.begin(), updated.end());
    staged.insert(staged.end(), video.begin() + file.moov_end, video.end());
    file_record after{};
    if (!parse_file(staged, after) || file.tracks.size() != after.tracks.size()) return false;
    for (size_t i = 0; i < file.tracks.size(); ++i)
        if (!compare_payloads(video, file.tracks[i], staged, after.tracks[i])) return false;
    result = std::move(staged);
    return true;
} catch (...) { return false; }
}

static bool count_editor_audio_tracks(std::span<const uint8_t> video,
    const isobmff_box_header& movie, editor_video_metadata& result)
{
    static_boxes boxes;
    if (!children_of(video, movie.start + movie.header_size, movie.start + movie.size, boxes))
        return false;
    for (const auto& track : boxes) {
        if (!box_type(video, track.start, "trak")) continue;
        isobmff_box_header media{}, handler{};
        size_t offset = 0;
        if (!unique_child(video, track.start + track.header_size, track.start + track.size, "mdia", media, offset) ||
            !unique_child(video, media.start + media.header_size, media.start + media.size, "hdlr", handler, offset) ||
            handler.size < handler.header_size + 12U)
            return false;
        if (!box_type(video, handler.start + handler.header_size + 4U, "soun")) continue;
        ++result.audio_track_count;

        isobmff_box_header minf{}, stbl{}, stsd{}, entry{};
        if (!unique_child(video, media.start + media.header_size, media.start + media.size, "minf", minf, offset) ||
            !unique_child(video, minf.start + minf.header_size, minf.start + minf.size, "stbl", stbl, offset) ||
            !unique_child(video, stbl.start + stbl.header_size, stbl.start + stbl.size, "stsd", stsd, offset) ||
            stsd.size < stsd.header_size + 8U ||
            read_u32(video.data() + stsd.start + stsd.header_size + 4U) != 1U ||
            !try_read_box_header(video.data(), stsd.start + stsd.header_size + 8U, stsd.start + stsd.size, entry))
            continue;
        std::string_view format;
        if (box_type(video, entry.start, "mp4a")) format = "MPEG-4 Audio";
        else if (box_type(video, entry.start, "alac")) format = "ALAC";
        else if (box_type(video, entry.start, "Opus")) format = "Opus";
        else if (box_type(video, entry.start, "ac-3")) format = "AC-3";
        else if (box_type(video, entry.start, "ec-3")) format = "E-AC-3";
        else if (box_type(video, entry.start, "lpcm")) format = "PCM";
        if (!format.empty() && result.audio_formats.find(format) == std::string::npos) {
            if (!result.audio_formats.empty()) result.audio_formats += " / ";
            result.audio_formats += format;
        }
    }
    return true;
}

bool read_editor_video_metadata(std::span<const uint8_t> video, editor_video_metadata& result) noexcept
try {
    static_boxes top;
    if (!children_of(video, 0, video.size(), top)) return false;
    const auto movie = std::find_if(top.begin(), top.end(), [&](const auto& box) {
        return box_type(video, box.start, "moov");
    });
    size_t keyed_count = 0;
    std::vector<uint8_t> unused;
    if (movie == top.end()) return false;
    result.audio_track_count = 0;
    result.audio_formats.clear();
    result.audio_tracks_known = count_editor_audio_tracks(video, *movie, result);
    return process_editor_movie(video, *movie, nullptr, nullptr, false, false, &result, unused, keyed_count, true);
} catch (...) { return false; }

bool write_editor_video_metadata(std::span<const uint8_t> video, const char* time, const char* location,
    std::vector<uint8_t>& result) noexcept
{
    return write_editor_video_metadata_impl(video, time, location, false, false, result);
}

bool write_editor_video_metadata_v2(std::span<const uint8_t> video, const char* time, const char* location,
    bool strip_camera_model, std::vector<uint8_t>& result) noexcept
{
    return write_editor_video_metadata_impl(video, time, location, strip_camera_model, true, result);
}

} // namespace lpb::media
