#include "containers/isobmff/isobmff_transplant_internal.h"

namespace lpb::media {

using namespace isobmff_detail;

namespace isobmff_detail {
const track_record* unique_audio(const file_record& file, bool& valid) {
    const track_record* result = nullptr;
    valid = true;
    for (const auto& track : file.tracks) {
        if (std::memcmp(track.handler, "soun", 4U) != 0 ||
            (track.media_duration==0U && track.stbl_start==track.stbl_end)) continue;
        if (result != nullptr) { valid = false; return nullptr; }
        result = &track;
    }
    return result;
}

bool classified_children(std::span<const uint8_t> data, size_t begin, size_t end,
    std::initializer_list<std::string_view> allowed, bool padding, bool copy_groups) {
    static_boxes children;
    size_t position = begin;
    while (position < end) {
        if (padding && end - position == 4U && read_u32(data.data() + position) == 0U) break;
        isobmff_box_header child{};
        if (!try_read_box_header(data.data(), position, end, child)) return false;
        children.push_back(child); position += child.size;
    }
    std::vector<uint32_t> seen;
    for (const auto& box : children) {
        const std::string_view type(reinterpret_cast<const char*>(data.data() + box.start + 4U), 4U);
        if (std::find(allowed.begin(), allowed.end(), type) == allowed.end()) return false;
        const uint32_t value = read_u32(data.data() + box.start + 4U);
        if (std::find(seen.begin(), seen.end(), value) != seen.end() &&
            !(copy_groups&&(type=="sgpd"||type=="sbgp"))) return false;
        seen.push_back(value);
    }
    return true;
}

bool explicit_copy_children(std::span<const uint8_t> data,size_t begin,size_t end,
    std::initializer_list<std::string_view> allowed) {
    if(!classified_children(data,begin,end,allowed))return false;
    static_boxes children;if(!children_of(data,begin,end,children))return false;
    return std::all_of(children.begin(),children.end(),[&](const auto& box){return read_u32(data.data()+box.start)!=0U;});
}

bool classified_edit_list(std::span<const uint8_t> data, const track_record& track) {
    isobmff_box_header edts{}, elst{};
    size_t p = 0U;
    if (!unique_child(data, track.start + 8U, track.end, "edts", edts, p, false)) return false;
    if (edts.size == 0U) return true;
    if (!classified_children(data, p + edts.header_size, p + edts.size, {"elst"}) ||
        !unique_child(data, p + edts.header_size, p + edts.size, "elst", elst, p) ||
        elst.size < elst.header_size + 8U) return false;
    const size_t body = p + elst.header_size;
    const uint32_t version_flags = read_u32(data.data() + body);
    if (version_flags != 0U && version_flags != 0x01000000U) return false;
    const size_t stride = version_flags == 0U ? 12U : 20U;
    const size_t count = read_u32(data.data() + body + 4U);
    if (count == 0U || count > (elst.size - elst.header_size - 8U) / stride ||
        elst.size != elst.header_size + 8U + count * stride) return false;
    for (size_t i = 0U; i < count; ++i) {
        const size_t rate = body + 8U + i * stride + stride - 4U;
        if (read_u32(data.data() + rate) != 0x00010000U) return false;
    }
    return true;
}

// Only understood codec-owned sync/AAC recovery groups may be regenerated.
// Private grouping types are metadata/reference graphs without a mapping.
bool classified_sample_groups(std::span<const uint8_t> data, const track_record& track) {
    isobmff_box_header sgpd{}, sbgp{}, cslg{};
    size_t gs = 0U, bs = 0U, cs = 0U;
    if (!unique_child(data, track.stbl_start, track.stbl_end, "sgpd", sgpd, gs, false) ||
        !unique_child(data, track.stbl_start, track.stbl_end, "sbgp", sbgp, bs, false) ||
        !unique_child(data, track.stbl_start, track.stbl_end, "cslg", cslg, cs, false)) return false;
    if ((sgpd.size == 0U) != (sbgp.size == 0U)) return false;
    if (sgpd.size != 0U) {
        isobmff_box_header stsd{}, codec{}, sizes{};
        size_t ss = 0U, zs = 0U;
        if (!unique_child(data, track.stbl_start, track.stbl_end, "stsd", stsd, ss) ||
            stsd.size < stsd.header_size + 8U ||
            !try_read_box_header(data.data(), ss + stsd.header_size + 8U, ss + stsd.size, codec)) return false;
        if (!unique_child(data, track.stbl_start, track.stbl_end, "stsz", sizes, zs, false)) return false;
        if (sizes.size == 0U && !unique_child(data, track.stbl_start, track.stbl_end, "stz2", sizes, zs)) return false;
        if (sizes.size < sizes.header_size + 12U) return false;
        const uint32_t sample_count = read_u32(data.data() + zs + sizes.header_size + 8U);
        const size_t g = gs + sgpd.header_size, b = bs + sbgp.header_size;
        if (sgpd.size < sgpd.header_size + 16U || sbgp.size < sbgp.header_size + 12U ||
            read_u32(data.data() + g) != 0x01000000U || read_u32(data.data() + b) != 0U ||
            std::memcmp(data.data() + g + 4U, data.data() + b + 4U, 4U) != 0) return false;
        const bool sync = std::memcmp(data.data() + g + 4U, "sync", 4U) == 0;
        const bool recovery = std::memcmp(data.data() + g + 4U, "roll", 4U) == 0 ||
            std::memcmp(data.data() + g + 4U, "prol", 4U) == 0;
        const size_t width = sync ? 1U : 2U;
        if ((sync && (std::memcmp(track.handler, "vide", 4U) != 0 ||
                (!box_type(data, codec.start, "hvc1") && !box_type(data, codec.start, "hev1")))) ||
            (recovery && (std::memcmp(track.handler, "soun", 4U) != 0 || !box_type(data, codec.start, "mp4a"))) ||
            (!sync && !recovery) || read_u32(data.data() + g + 8U) != width) return false;
        const size_t descriptions = read_u32(data.data() + g + 12U), runs = read_u32(data.data() + b + 8U);
        if (descriptions == 0U || descriptions > (sgpd.size - sgpd.header_size - 16U) / width ||
            sgpd.size != sgpd.header_size + 16U + descriptions * width ||
            runs > (sbgp.size - sbgp.header_size - 12U) / 8U || sbgp.size != sbgp.header_size + 12U + runs * 8U) return false;
        for (size_t i = 0U; i < descriptions; ++i) {
            const uint8_t* entry = data.data() + g + 16U + i * width;
            if (sync && entry[0] > 63U) return false;
            if (recovery && (entry[0] & 0x80U) == 0U && (entry[0] != 0U || entry[1] != 0U)) return false;
        }
        uint64_t samples = 0U;
        for (size_t i = 0U; i < runs; ++i) {
            const uint32_t count = read_u32(data.data() + b + 12U + i * 8U);
            if (count == 0U || read_u32(data.data() + b + 16U + i * 8U) > descriptions) return false;
            samples += count;
        }
        if (samples != sample_count) return false;
    }
    if (cslg.size != 0U) {
        const size_t body = cs + cslg.header_size;
        if (cslg.size < cslg.header_size + 4U) return false;
        const uint32_t version = read_u32(data.data() + body);
        if ((version != 0U || cslg.size != cslg.header_size + 24U) &&
            (version != 0x01000000U || cslg.size != cslg.header_size + 44U)) return false;
    }
    return true;
}

// Copy carries both HEVC temporal-layer descriptions ('tscl') and sync groups
// without regenerating them. These are inline codec descriptions/sample indices,
// not file addresses. Default transcode classification below remains unchanged.
bool classified_copy_groups(std::span<const uint8_t> data,const track_record& track,uint32_t sample_count) {
    static_boxes rows;if(!children_of(data,track.stbl_start,track.stbl_end,rows))return false;
    struct group {uint32_t type{},count{};bool mapped{};};std::vector<group> groups;
    for(const auto& box:rows)if(box_type(data,box.start,"sgpd")) {
        const size_t p=box.start+box.header_size;
        if(box.size<box.header_size+16U||read_u32(data.data()+p)!=0x01000000U)return false;
        const uint32_t type=read_u32(data.data()+p+4U),width=read_u32(data.data()+p+8U),count=read_u32(data.data()+p+12U);
        const bool sync=std::memcmp(data.data()+p+4U,"sync",4U)==0;
        const bool temporal=std::memcmp(data.data()+p+4U,"tscl",4U)==0;
        const bool roll=std::memcmp(data.data()+p+4U,"roll",4U)==0||std::memcmp(data.data()+p+4U,"prol",4U)==0;
        if((!sync&&!temporal&&!roll)||!count||!width||count>(box.size-box.header_size-16U)/width||
            box.size!=box.header_size+16U+static_cast<size_t>(count)*width)return false;
        if(sync||temporal) {
            isobmff_box_header stsd{},codec{};size_t s=0;
            if((std::memcmp(track.handler,"vide",4U)!=0&&std::memcmp(track.handler,"auxv",4U)!=0)||
                !unique_child(data,track.stbl_start,track.stbl_end,"stsd",stsd,s)||
                !try_read_box_header(data.data(),s+stsd.header_size+8U,s+stsd.size,codec)||
                (!box_type(data,codec.start,"hvc1")&&!box_type(data,codec.start,"hev1"))||
                width!=(sync?1U:20U))return false;
            if(sync)for(size_t i=0;i<count;++i)if(data[p+16U+i]>63U)return false;
        } else {
            if(std::memcmp(track.handler,"soun",4U)!=0||width!=2U)return false;
            isobmff_box_header stsd{},codec{};size_t s=0;
            if(!unique_child(data,track.stbl_start,track.stbl_end,"stsd",stsd,s)||
                !try_read_box_header(data.data(),s+stsd.header_size+8U,s+stsd.size,codec)||
                !box_type(data,codec.start,"mp4a"))return false;
            for(size_t i=0;i<count;++i)if((data[p+16U+i*2U]&0x80U)==0U&&
                (data[p+16U+i*2U]!=0U||data[p+17U+i*2U]!=0U))return false;
        }
        if(std::any_of(groups.begin(),groups.end(),[&](const auto& g){return g.type==type;}))return false;
        groups.push_back({type,count,false});
    }
    for(const auto& box:rows)if(box_type(data,box.start,"sbgp")) {
        const size_t p=box.start+box.header_size;
        if(box.size<box.header_size+12U||read_u32(data.data()+p)!=0U)return false;
        const uint32_t type=read_u32(data.data()+p+4U),count=read_u32(data.data()+p+8U);
        auto found=std::find_if(groups.begin(),groups.end(),[&](const auto& g){return g.type==type;});
        if(found==groups.end()||found->mapped||count>(box.size-box.header_size-12U)/8U||
            box.size!=box.header_size+12U+static_cast<size_t>(count)*8U)return false;
        uint64_t covered=0;
        for(size_t i=0;i<count;++i) {
            const auto n=read_u32(data.data()+p+12U+i*8U),index=read_u32(data.data()+p+16U+i*8U);
            if(!n||index>found->count)return false;covered+=n;
        }
        if(covered!=sample_count)return false;found->mapped=true;
    }
    for(const auto& g:groups)if(!g.mapped&&g.type!=0x7473636cU)return false;
    isobmff_box_header cslg{};size_t p=0;
    if(!unique_child(data,track.stbl_start,track.stbl_end,"cslg",cslg,p,false))return false;
    if(cslg.size) {
        if(cslg.size<cslg.header_size+4U)return false;
        const auto version=read_u32(data.data()+p+cslg.header_size);
        if((version!=0U||cslg.size!=cslg.header_size+24U)&&
            (version!=0x01000000U||cslg.size!=cslg.header_size+44U))return false;
    }
    return true;
}

bool classified_media_tree(std::span<const uint8_t> data, const track_record& track, bool video,
    std::span<const isobmff_media_data_range> mdats,bool copy, const char** reason) {
    const auto fail=[&](const char* value){if(reason)*reason=value;return false;};
    isobmff_sample_table_layout layout{};
    if (!inspect_isobmff_sample_table(data, track.stbl_start, track.stbl_end, mdats, 0U, layout)) return fail("actual local sample table");
    if(!classified_edit_list(data,track))return fail("media edit list");
    if(!(copy?classified_copy_groups(data,track,layout.sample_count):classified_sample_groups(data,track)))return fail("codec sample group descriptions/mapping");
    isobmff_box_header mdia{}, minf{}, stsd{};
    size_t ms = 0U, ns = 0U, ss = 0U;
    if (!unique_child(data, track.start + 8U, track.end, "mdia", mdia, ms) || mdia.size == 0U ||
        !classified_children(data, ms + mdia.header_size, ms + mdia.size, {"mdhd", "hdlr", "minf"}) ||
        !unique_child(data, ms + mdia.header_size, ms + mdia.size, "minf", minf, ns) || minf.size == 0U ||
        !classified_children(data, ns + minf.header_size, ns + minf.size, video ?
            std::initializer_list<std::string_view>{"vmhd", "hdlr", "dinf", "stbl"} :
            std::initializer_list<std::string_view>{"smhd", "hdlr", "dinf", "stbl"})) return fail("media hierarchy children");
    size_t entry = 0U;
    if (!classified_children(data, track.stbl_start, track.stbl_end,
            {"stsd", "stts", "ctts", "stsc", "stsz", "stz2", "stco", "co64", "stss", "sdtp",
             "sbgp", "sgpd", "cslg"},false,copy) ||
        !unique_child(data, track.stbl_start, track.stbl_end, "stsd", stsd, ss) ||
        stsd.size < stsd.header_size + 8U) return fail("sample table child classification");
    entry = ss + stsd.header_size;
    if (read_u32(data.data() + entry) != 0U || read_u32(data.data() + entry + 4U) != 1U) return false;
    entry += 8U;
    isobmff_box_header codec{};
    if (!try_read_box_header(data.data(), entry, ss + stsd.size, codec) || entry + codec.size != ss + stsd.size) return false;
    const size_t body = entry + codec.header_size;
    if (!self_contained_reference(data, minf, codec)) return false;
    size_t prefix = 78U;
    if (!video) {
        if ((!box_type(data, entry, "mp4a") && !box_type(data, entry, "lpcm") &&
            !box_type(data, entry, "ipcm") && !box_type(data, entry, "sowt") && !box_type(data, entry, "twos")) ||
            codec.size < codec.header_size + 28U) return false;
        const uint16_t version = static_cast<uint16_t>((data[body + 8U] << 8U) | data[body + 9U]);
        prefix = version == 0U ? 28U : version == 1U ? 44U : version == 2U ? 64U : 0U;
        if (prefix == 0U) return false;
    }
    if (codec.size < codec.header_size + prefix) return false;
    const size_t end = entry + codec.size;
    if(copy&&video) {
        size_t p=body+prefix;
        while(p<end) {
            if(end-p==4U&&read_u32(data.data()+p)==0U)break;
            isobmff_box_header child{};if(!try_read_box_header(data.data(),p,end,child))return false;
            if(box_type(data,p,"logs")) {
                const std::string_view identifier(reinterpret_cast<const char*>(data.data()+p+child.header_size),
                    child.size-child.header_size);
                // Inline log transfer-function identifier, carried exactly;
                // no conversion or transfer-function interpretation is inferred.
                if(identifier!="com.apple.rec2020.apple-log"&&identifier!="com.apple.apple-wide-gamut.apple-log")return false;
            }
            p+=child.size;
        }
    }
    if (!video) {
        const uint32_t channels = prefix == 64U ? read_u32(data.data() + body + 40U) :
            static_cast<uint32_t>((data[body + 16U] << 8U) | data[body + 17U]);
        if (channels == 0U) return false;
        static_boxes extensions;
        if (!children_of(data, body + prefix, end, extensions)) return false;
        bool pcm_configuration = false;
        bool has_direct_esds = false;
        bool has_wave = false;
        for (const auto& extension : extensions) {
            if (box_type(data, extension.start, "pcmC")) {
                if (!box_type(data, entry, "ipcm") || extension.size != extension.header_size + 6U) return false;
                const uint8_t* config = data.data() + extension.start + extension.header_size;
                if (read_u32(config) != 0U || config[4] > 1U || config[5] < 8U ||
                    config[5] > 32U || config[5] % 8U != 0U) return false;
                pcm_configuration = true;
            } else if (box_type(data, extension.start, "chan")) {
                if (extension.size != extension.header_size + 16U) return false;
                const uint8_t* channel_layout = data.data() + extension.start + extension.header_size;
                const uint32_t tag = read_u32(channel_layout + 4U);
                // Only the standard implicit mono/stereo layouts can be
                // regenerated from current codec channel facts. Descriptions,
                // bitmaps and richer/private layouts need explicit mapping.
                if (read_u32(channel_layout) != 0U || read_u32(channel_layout + 8U) != 0U || read_u32(channel_layout + 12U) != 0U ||
                    !((channels == 1U && tag == 0x00640001U) || (channels == 2U && tag == 0x00650002U))) return false;
            } else if (box_type(data, extension.start, "esds")) {
                if (!box_type(data, entry, "mp4a")) return false;
                has_direct_esds = true;
            } else if (box_type(data, extension.start, "wave")) {
                if (!box_type(data, entry, "mp4a") || has_wave) return false;
                has_wave = true;
                static_boxes wave_children;
                if (!children_of(data, extension.start + extension.header_size, extension.start + extension.size, wave_children)) return false;
                bool has_frma = false, has_mp4a_stub = false, has_wave_esds = false, has_term = false;
                for (const auto& wc : wave_children) {
                    if (has_term) return false;
                    if (box_type(data, wc.start, "frma")) {
                        if (has_frma || wc.size != wc.header_size + 4U ||
                            std::memcmp(data.data() + wc.start + wc.header_size, "mp4a", 4U) != 0) return false;
                        has_frma = true;
                    } else if (box_type(data, wc.start, "mp4a")) {
                        if (has_mp4a_stub || !(wc.size == wc.header_size ||
                            (wc.size == wc.header_size + 4U && read_u32(data.data() + wc.start + wc.header_size) == 0U))) return false;
                        has_mp4a_stub = true;
                    } else if (box_type(data, wc.start, "esds")) {
                        if (has_wave_esds || wc.size < wc.header_size + 8U ||
                            read_u32(data.data() + wc.start + wc.header_size) != 0U) return false;
                        has_wave_esds = true;
                    } else if (wc.size == 8U && wc.header_size == 8U && read_u32(data.data() + wc.start + 4U) == 0U) {
                        has_term = true;
                    } else {
                        return false;
                    }
                }
                if (!has_wave_esds) return false;
            }
        }
        if (has_direct_esds && has_wave) return false;
        if (box_type(data, entry, "ipcm") != pcm_configuration) return false;
    }
    const bool codec_children=classified_children(data, body + prefix, end, video ? (copy?
        std::initializer_list<std::string_view>{"avcC", "hvcC", "colr", "clap", "pasp", "btrt", "fiel", "mdcv", "clli", "cuvv", "logs"}:
        std::initializer_list<std::string_view>{"avcC", "hvcC", "colr", "clap", "pasp", "btrt", "fiel", "mdcv", "clli", "cuvv"}) :
        std::initializer_list<std::string_view>{"esds", "wave", "btrt", "pcmC", "chan"}, video);
    return codec_children?true:fail("codec extension children");
}

// Metadata projection for timed headers. Canonical v1 layout keeps every
// source field except the explicitly target-owned IDs/timebase/duration.
// The projection zeros only those mutable fields (and mvhd next-track-ID).
bool timed_header(std::span<const uint8_t> data, const isobmff_box_header& box,
    std::vector<uint8_t>& result, bool projection) {
    const bool movie = box_type(data, box.start, "mvhd"), track = box_type(data, box.start, "tkhd");
    if (!movie && !track && !box_type(data, box.start, "mdhd")) return false;
    const size_t body = box.start + box.header_size;
    if (box.size < box.header_size + 4U || data[body] > 1U) return false;
    const bool v1 = data[body] == 1U;
    const size_t prefix = track ? (v1 ? 36U : 24U) : (v1 ? 32U : 20U);
    const size_t tail = movie ? 80U : track ? 60U : 4U;
    if (box.size != box.header_size + prefix + tail) return false;
    // QuickTime uses these six ISO pre_defined words for movie-timescale
    // preview/poster/selection/current times. They cannot be copied across a
    // changed timebase. Until a time-field mapping exists, require all zero.
    if (movie && !std::all_of(data.begin() + body + prefix + 52U,
            data.begin() + body + prefix + 76U, [](uint8_t value) { return value == 0U; })) return false;
    if (!track && (read_u32(data.data() + body) & 0x00FFFFFFU) != 0U) return false;
    const uint64_t created = v1 ? read_u64(data.data() + body + 4U) : read_u32(data.data() + body + 4U);
    const uint64_t modified = v1 ? read_u64(data.data() + body + 12U) : read_u32(data.data() + body + 8U);
    const size_t dynamic = body + (v1 ? 20U : 12U);
    const uint32_t scale_or_id = read_u32(data.data() + dynamic);
    const size_t duration = dynamic + (track ? 8U : 4U);
    const uint64_t ticks = v1 ? read_u64(data.data() + duration) : read_u32(data.data() + duration);
    const size_t new_prefix = track ? 36U : 32U;
    result.assign(8U + new_prefix + tail, 0U);
    write_u32(result.data(), static_cast<uint32_t>(result.size()));
    std::memcpy(result.data() + 4U, data.data() + box.start + 4U, 4U);
    write_u32(result.data() + 8U, read_u32(data.data() + body) | 0x01000000U);
    write_u64(result.data() + 12U, created); write_u64(result.data() + 20U, modified);
    write_u32(result.data() + 28U, projection ? 0U : scale_or_id);
    if (track) std::memcpy(result.data() + 32U, data.data() + dynamic + 4U, 4U);
    write_u64(result.data() + (track ? 36U : 32U), projection ? 0U : ticks);
    std::memcpy(result.data() + 8U + new_prefix, data.data() + body + prefix, tail);
    if (movie && projection) write_u32(result.data() + result.size() - 4U, 0U);
    if (track && projection) {
        const size_t matrix = body + prefix + 16U;
        const bool transposes_axes = read_u32(data.data() + matrix) == 0U &&
            read_u32(data.data() + matrix + 16U) == 0U &&
            read_u32(data.data() + matrix + 4U) != 0U &&
            read_u32(data.data() + matrix + 12U) != 0U;
        std::memset(result.data() + 8U + new_prefix + 16U, 0, 36U);
        if (transposes_axes) {
            const uint32_t w = read_u32(data.data() + body + prefix + 52U);
            const uint32_t h = read_u32(data.data() + body + prefix + 56U);
            write_u32(result.data() + 8U + new_prefix + 52U, std::min(w, h));
            write_u32(result.data() + 8U + new_prefix + 56U, std::max(w, h));
        }
    }
    return true;
}

bool mapped_timed_header(std::span<const uint8_t> source, const isobmff_box_header& original,
    std::span<const uint8_t> target, const isobmff_box_header& actual, std::vector<uint8_t>& result,
    bool preserve_target_dimensions) {
    std::vector<uint8_t> current;
    if (!timed_header(source, original, result, false)) return false;
    if (!timed_header(target, actual, current, false)) return false;
    if (std::memcmp(result.data() + 4U, current.data() + 4U, 4U) != 0) return false;
    const bool track = box_type(source, original.start, "tkhd");
    std::memcpy(result.data() + 28U, current.data() + 28U, 4U); // target track-ID or timescale
    const size_t duration = track ? 36U : 32U;
    std::memcpy(result.data() + duration, current.data() + duration, 8U);
    if (box_type(source, original.start, "mvhd"))
        std::memcpy(result.data() + result.size() - 4U, current.data() + current.size() - 4U, 4U);
    if (track) {
        constexpr uint8_t be_identity[36] = {
            0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x40, 0x00, 0x00, 0x00
        };
        const bool src_rotated = std::memcmp(result.data() + 8U + 36U + 16U, be_identity, sizeof(be_identity)) != 0;
        if (src_rotated) {
            std::memcpy(result.data() + 8U + 36U + 16U, current.data() + 8U + 36U + 16U, 44U);
        } else if (preserve_target_dimensions) {
            // Display-area crop retired clap on an unrotated track: retain target cropped width/height.
            std::memcpy(result.data() + 8U + 36U + 52U, current.data() + 8U + 36U + 52U, 8U);
        }
    }
    return true;
}

bool valid_handler(std::span<const uint8_t> data, const isobmff_box_header& box) {
    return box.size >= box.header_size + 24U && read_u32(data.data() + box.start + box.header_size) == 0U;
}

bool map_header_parent(std::span<const uint8_t> source, const isobmff_box_header& original,
    std::span<const uint8_t> target, const isobmff_box_header& actual, std::vector<uint8_t>& result,
    const char** diag, bool preserve_target_dimensions) {
    const auto mfail = [&](const char* m) { if (diag) *diag = m; return false; };
    static_boxes before, after;
    if (!children_of(source, original.start + original.header_size, original.start + original.size, before) ||
        !children_of(target, actual.start + actual.header_size, actual.start + actual.size, after)) return mfail("children_of failed");
    result.assign(target.begin() + actual.start, target.begin() + actual.start + actual.header_size);
    bool copied_handler = false;
    for (const auto& child : after) {
        const bool timed = box_type(target, child.start, "mvhd") || box_type(target, child.start, "tkhd") || box_type(target, child.start, "mdhd");
        const bool handler = box_type(target, child.start, "hdlr");
        const bool ordinary = box_type(target,child.start,"elng") || box_type(target,child.start,"meta") || box_type(target,child.start,"udta") || box_type(target,child.start,"uuid");
        const bool container = box_type(target, child.start, "mdia") || box_type(target, child.start, "minf");
        if (!timed && !handler && !container && !ordinary) {
            result.insert(result.end(), target.begin() + child.start, target.begin() + child.start + child.size); continue;
        }
        const auto match = std::find_if(before.begin(), before.end(), [&](const auto& candidate) {
            return same_metadata_key(source, candidate, target, child);
        });
        if (match == before.end()) {
            if (ordinary) continue;
            if (!handler) {
                static char nomatch_msg[64]{};
                std::snprintf(nomatch_msg, sizeof(nomatch_msg), "no match in before for %.4s",
                    reinterpret_cast<const char*>(target.data() + child.start + 4U));
                return mfail(nomatch_msg);
            }
            result.insert(result.end(), target.begin() + child.start, target.begin() + child.start + child.size); continue;
        }
        std::vector<uint8_t> mapped;
        if (timed) { if (!mapped_timed_header(source, *match, target, child, mapped, preserve_target_dimensions)) return mfail("mapped_timed_header failed"); }
        else if (handler) {
            if (!valid_handler(source, *match) || !valid_handler(target, child)) return mfail("valid_handler failed");
            mapped.assign(source.begin() + match->start, source.begin() + match->start + match->size); copied_handler = true;
        } else if(ordinary) {
            if(box_type(source,match->start,"elng")) {
                if(match->size<match->header_size+5U||read_u32(source.data()+match->start+match->header_size)!=0U||source[match->start+match->size-1U]!=0U)return false;
            } else if(!box_type(source,match->start,"uuid")&&!offset_free_static(source,*match,true))return false;
            mapped.assign(source.begin()+match->start,source.begin()+match->start+match->size);
        } else if (!map_header_parent(source, *match, target, child, mapped, diag, preserve_target_dimensions)) return mfail("recursive map_header_parent");
        result.insert(result.end(), mapped.begin(), mapped.end());
    }
    // QuickTime minf may carry its own data-handler; ISO muxers omit it.
    if (!copied_handler) for (const auto& child : before) if (box_type(source, child.start, "hdlr")) {
        if (!valid_handler(source, child)) return mfail("valid_handler copied failed");
        result.insert(result.end(), source.begin() + child.start, source.begin() + child.start + child.size);
    }
    for(const auto& child:before) {
        const bool existed=std::any_of(after.begin(),after.end(),[&](const auto& c){return same_metadata_key(source,child,target,c);});
        if(existed||box_type(source,child.start,"hdlr"))continue;
        const bool language=box_type(source,child.start,"elng");
        const bool ordinary=language||box_type(source,child.start,"meta")||box_type(source,child.start,"udta")||box_type(source,child.start,"uuid");
        if(ordinary) {
            if(language) {
                if(child.size<child.header_size+5U||read_u32(source.data()+child.start+child.header_size)!=0U||source[child.start+child.size-1U]!=0U)return false;
            } else if(box_type(source,child.start,"uuid")?child.size<child.header_size+16U:!offset_free_static(source,child,true))return false;
            result.insert(result.end(),source.begin()+child.start,source.begin()+child.start+child.size);
        } else if(box_type(source,original.start,"mdia")||box_type(source,original.start,"minf")) {
            // Unknown source-only active structure cannot silently disappear.
            // Sample tables and mandatory media scaffolding must exist in both.
            if(!box_type(source,child.start,"free")&&!box_type(source,child.start,"skip"))return mfail("unknown source-only active structure");
        }
    }
    if (actual.header_size == 16U) write_u64(result.data() + 8U, result.size());
    else { if (result.size() > UINT32_MAX) return false; write_u32(result.data(), static_cast<uint32_t>(result.size())); }
    return true;
}

bool capture_header_metadata(std::span<const uint8_t> data, const file_record& file, header_projections& result) {
    isobmff_box_header box{}; size_t position = 0U;
    bool quicktime = false;
    if (!quicktime_file(data, quicktime)) return false;
    if (!unique_child(data, file.moov_start + file.moov_header_size, file.moov_end, "mvhd", box, position) ||
        !timed_header(data, box, result[0], true)) return false;
    bool valid = false; const auto* audio = unique_audio(file, valid); const auto* video = unique_video(file);
    if (!valid || video == nullptr) return false;
    size_t index = 1U;
    for (const auto* track : {video, audio}) {
        if (track == nullptr) { index += 4U; continue; }
        isobmff_box_header mdia{}, minf{}, header{}; size_t p = 0U;
        if (!unique_child(data, track->start + 8U, track->end, "tkhd", header, p) || !timed_header(data, header, result[index], true) ||
            !unique_child(data, track->start + 8U, track->end, "mdia", mdia, p) ||
            !unique_child(data, mdia.start + mdia.header_size, mdia.start + mdia.size, "mdhd", header, p) ||
            !timed_header(data, header, result[index + 1U], true) ||
            !unique_child(data, mdia.start + mdia.header_size, mdia.start + mdia.size, "hdlr", header, p) || !valid_handler(data, header)) return false;
        if (!handler_name_bytes(data, header, quicktime, false, result[index + 2U])) return false;
        if (!unique_child(data, mdia.start + mdia.header_size, mdia.start + mdia.size, "minf", minf, p) ||
            !unique_child(data, minf.start + minf.header_size, minf.start + minf.size, "hdlr", header, p, false)) return false;
        if (header.size != 0U) {
            if (!valid_handler(data, header)) return false;
            if (!handler_name_bytes(data, header, quicktime, false, result[index + 3U])) return false;
        }
        index += 4U;
    }
    return true;
}

// Already recognized opaque timed syntax. Its bytes grant no target binding or
// cover authority. Only original Copy may carry it, with full stream proof.
bool copy_opaque_timed_track(std::span<const uint8_t> data,track_record& track,
    std::span<const isobmff_media_data_range> mdats) {
    if(track.is_mebx||std::memcmp(track.handler,"meta",4U)!=0||read_u32(data.data()+track.start)==0U||
        !explicit_copy_children(data,track.start+8U,track.end,{"tkhd","edts","mdia"})||
        !classified_edit_list(data,track))return false;
    isobmff_box_header edits{};size_t edit_at=0;
    if(!unique_child(data,track.start+8U,track.end,"edts",edits,edit_at,false)||
        (edits.size&&!explicit_copy_children(data,edit_at+edits.header_size,edit_at+edits.size,{"elst"})))return false;
    isobmff_box_header tkhd{},mdia{},mdhd{},handler{},minf{},nmhd{},stsd{};size_t k=0,m=0,d=0,h=0,n=0,u=0,s=0;
    if(!unique_child(data,track.start+8U,track.end,"tkhd",tkhd,k)||
        !unique_child(data,track.start+8U,track.end,"mdia",mdia,m)||
        !explicit_copy_children(data,m+mdia.header_size,m+mdia.size,{"mdhd","hdlr","minf"})||
        !unique_child(data,m+mdia.header_size,m+mdia.size,"mdhd",mdhd,d)||
        !unique_child(data,m+mdia.header_size,m+mdia.size,"hdlr",handler,h)||!valid_handler(data,handler)||
        !unique_child(data,m+mdia.header_size,m+mdia.size,"minf",minf,n)||
        !explicit_copy_children(data,n+minf.header_size,n+minf.size,{"nmhd","dinf","stbl"})||
        !unique_child(data,n+minf.header_size,n+minf.size,"nmhd",nmhd,u)||
        nmhd.size!=nmhd.header_size+4U||read_u32(data.data()+u+nmhd.header_size)||
        !local_data_reference(data,minf,true)||
        !explicit_copy_children(data,track.stbl_start,track.stbl_end,{"stsd","stts","ctts","stsc","stsz","stz2","stco","co64","stss","sdtp"})||
        !unique_child(data,track.stbl_start,track.stbl_end,"stsd",stsd,s)||stsd.size<stsd.header_size+8U)return false;
    const size_t sb=s+stsd.header_size,entry=sb+8U;
    isobmff_box_header mett{};constexpr char mime[]="application/livePhoto-meta";
    if(read_u32(data.data()+sb)||read_u32(data.data()+sb+4U)!=1U||
        !try_read_box_header(data.data(),entry,s+stsd.size,mett)||read_u32(data.data()+entry)==0U||
        !box_type(data,entry,"mett")||entry+mett.size!=s+stsd.size||mett.size-mett.header_size!=2U*sizeof(mime)||
        std::memcmp(data.data()+entry+mett.header_size,mime,sizeof(mime))||
        std::memcmp(data.data()+entry+mett.header_size+sizeof(mime),mime,sizeof(mime)))return false;
    if(tkhd.size<tkhd.header_size+4U||mdhd.size<mdhd.header_size+4U)return false;
    const size_t kb=k+tkhd.header_size,db=d+mdhd.header_size;
    const auto version=data[kb],media_version=data[db];
    if(version>1U||(read_u32(data.data()+kb)&0x00FFFFF0U)||tkhd.size-tkhd.header_size!=(version?96U:84U)||
        media_version>1U||(read_u32(data.data()+db)&0x00FFFFFFU)||mdhd.size-mdhd.header_size!=(media_version?36U:24U)||
        !read_media_timing(data,mdhd,track.time_scale,track.media_duration)||track.media_duration==0U)return false;
    const size_t matrix=kb+(version?52U:40U);
    constexpr uint32_t identity[]={0x00010000U,0,0,0,0x00010000U,0,0,0,0x40000000U,0,0};
    for(size_t i=0;i<std::size(identity);++i)if(read_u32(data.data()+matrix+i*4U)!=identity[i])return false;
    uint64_t bad=0;
    return inspect_isobmff_strict_sample_table(data,track.stbl_box_start,track.stbl_end,mdats,0U,track.sample_table,bad)&&
        track.sample_table.sample_count>0U;
}

bool scoped_inventory(std::span<const uint8_t> data, const file_record& file,
    std::array<static_boxes, 4>& scopes, bool auxiliary_copy, const char** reason,
    bool inspect_copy_only_movie_metadata, bool compatible_source_extras) {
    const auto* video = unique_video(file);
    bool valid = false;
    const auto* audio = unique_audio(file, valid);
    if (!valid || video == nullptr) return false;
    const bool allow_extra_tracks = auxiliary_copy || compatible_source_extras;
    for (const auto& track : file.tracks) {
        if(allow_extra_tracks&&!track.is_mebx&&std::memcmp(track.handler,"meta",4U)==0) {
            if(read_u32(data.data()+file.moov_start)==0U)return false;
            auto observed=track;if(!copy_opaque_timed_track(data,observed,file.mdats))return false;
            continue;
        }
        if (std::memcmp(track.handler, "vide", 4U) != 0 && std::memcmp(track.handler, "soun", 4U) != 0 &&
            !(track.is_mebx && std::memcmp(track.handler, "meta", 4U) == 0) &&
            !(allow_extra_tracks && std::memcmp(track.handler,"auxv",4U)==0)) return false;
    }
    if (!classified_media_tree(data, *video, true, file.mdats, allow_extra_tracks, reason) ||
        (audio != nullptr && !classified_media_tree(data, *audio, false, file.mdats, allow_extra_tracks, reason))) return false;
    const auto check=[&](bool ok,const char* value){if(!ok&&reason)*reason=value;return ok;};
    return check(static_inventory(data, 0U, data.size(), false, scopes[0], true),"top static metadata") &&
        check(static_inventory(data, file.moov_start + file.moov_header_size, file.moov_end, false, scopes[1], false, true,
            allow_extra_tracks || inspect_copy_only_movie_metadata),"movie static metadata") &&
        check(static_inventory(data, video->start + 8U, video->end, true, scopes[2]),"primary track static metadata") &&
        (audio == nullptr || check(static_inventory(data, audio->start + 8U, audio->end, false, scopes[3]),"audio static metadata"));
}

// Copy-only structural gate. Auxiliary bytes are NOT inserted into the public
// v1 digest scopes (0..13). Complete track/payload comparison below and the v2
// whole-file transport proof bind the additional media domain independently.
bool copy_additional_tracks(std::span<const uint8_t> data,file_record& file,
    std::vector<track_record*>& tracks) {
    tracks.clear();
    const auto* video=unique_video(file);if(!video)return false;
    for(auto& track:file.tracks) {
        if(!track.is_mebx&&std::memcmp(track.handler,"meta",4U)==0) {
            if(read_u32(data.data()+file.moov_start)==0U)return false;
            if(!copy_opaque_timed_track(data,track,file.mdats))return false;
            tracks.push_back(&track);continue;
        }
        if(std::memcmp(track.handler,"auxv",4U)!=0)continue;
        static_boxes geometry;
        if(!classified_media_tree(data,track,true,file.mdats,true)||!hdr_static_inventory(data,track,geometry))return false;
        isobmff_box_header tref{},vmap{},stsd{};size_t p=0,q=0,s=0;
        if(!unique_child(data,track.start+8U,track.end,"tref",tref,p)||
            !unique_child(data,p+tref.header_size,p+tref.size,"vmap",vmap,q)||
            vmap.size!=vmap.header_size+4U||tref.size!=tref.header_size+vmap.size||
            read_u32(data.data()+q+vmap.header_size)!=video->track_id||
            !unique_child(data,track.stbl_start,track.stbl_end,"stsd",stsd,s))return false;
        const size_t entry=s+stsd.header_size+8U;
        if(!box_type(data,entry,"hvc1")&&!box_type(data,entry,"hev1")&&
            !box_type(data,entry,"avc1")&&!box_type(data,entry,"avc3"))return false;
        isobmff_box_header visual{};
        if(!try_read_box_header(data.data(),entry,s+stsd.size,visual))return false;
        isobmff_video_profile codec;
        if(!inspect_isobmff_visual_codec_configuration(data.subspan(entry,visual.size),codec))return false;
        const size_t eb=entry+visual.header_size;
        const uint32_t width=(uint32_t(data[eb+24])<<8)|data[eb+25],height=(uint32_t(data[eb+26])<<8)|data[eb+27];
        if(!width||!height)return false;
        isobmff_box_header tkhd{},mdia{},mdhd{};size_t k=0,m=0,d=0;
        if(!unique_child(data,track.start+8U,track.end,"tkhd",tkhd,k)||tkhd.size<tkhd.header_size+4U||
            !unique_child(data,track.start+8U,track.end,"mdia",mdia,m)||
            !unique_child(data,m+mdia.header_size,m+mdia.size,"mdhd",mdhd,d)||mdhd.size<mdhd.header_size+4U)return false;
        const size_t kb=k+tkhd.header_size,db=d+mdhd.header_size;
        const auto version=data[kb];const auto media_version=data[db];
        if(version>1U||(read_u32(data.data()+kb)&0x00FFFFF0U)||
            tkhd.size-tkhd.header_size!=(version?96U:84U)||media_version>1U||
            (read_u32(data.data()+db)&0x00FFFFFFU)||mdhd.size-mdhd.header_size!=(media_version?36U:24U)||
            !read_media_timing(data,mdhd,track.time_scale,track.media_duration))return false;
        const size_t matrix=kb+(version?52U:40U);
        if(read_u32(data.data()+matrix+8U)||read_u32(data.data()+matrix+20U)||
            read_u32(data.data()+matrix+32U)!=0x40000000U||
            read_u32(data.data()+matrix+36U)!=(width<<16)||read_u32(data.data()+matrix+40U)!=(height<<16))return false;
        constexpr int32_t transforms[8][4]={{1,0,0,1},{-1,0,0,1},{-1,0,0,-1},{1,0,0,-1},{0,1,1,0},{0,1,-1,0},{0,-1,-1,0},{0,-1,1,0}};
        bool orientation=false;
        for(const auto& transform:transforms)
            if(read_u32(data.data()+matrix)==static_cast<uint32_t>(int64_t(transform[0])*65536)&&
                read_u32(data.data()+matrix+4U)==static_cast<uint32_t>(int64_t(transform[1])*65536)&&
                read_u32(data.data()+matrix+12U)==static_cast<uint32_t>(int64_t(transform[2])*65536)&&
                read_u32(data.data()+matrix+16U)==static_cast<uint32_t>(int64_t(transform[3])*65536))orientation=true;
        if(!orientation)return false;
        uint64_t bad=0;
        if(!inspect_isobmff_strict_sample_table(data,track.stbl_box_start,track.stbl_end,file.mdats,0U,track.sample_table,bad))return false;
        tracks.push_back(&track);
    }
    return true;
}
} // namespace isobmff_detail

bool preserve_isobmff_copy_timing(std::span<const uint8_t> source,
    std::span<const uint8_t> stage, std::vector<uint8_t>& output, bool& changed, const char** failure) noexcept {
    if(failure)*failure="container structure";
    output.clear(); changed = false;
    try {
        file_record input{}, target{};
        if (!parse_file(source, input) || !parse_file(stage, target) || target.moov_header_size != 8U) return false;
        const auto* original = unique_video(input);
        const auto* actual = unique_video(target);
        if (!original || !actual) return false;
        std::vector<uint8_t> track, movie;
        track.assign(stage.begin()+actual->start,stage.begin()+actual->end);
        isobmff_box_header src_edts{}, src_elst{};
        size_t src_edts_start = 0U, src_elst_start = 0U;
        if (!unique_child(source, original->start + 8U, original->end, "edts", src_edts, src_edts_start, false)) return false;
        const bool source_has_edts = src_edts.size > 0U;
        if (source_has_edts) {
            if (!unique_child(source, src_edts_start + src_edts.header_size, src_edts_start + src_edts.size, "elst", src_elst, src_elst_start, true) ||
                src_elst.size < src_elst.header_size + 8U) return false;
        }
        isobmff_box_header tgt_edts{};
        size_t tgt_edts_start = 0U;
        if (!unique_child(stage, actual->start + 8U, actual->end, "edts", tgt_edts, tgt_edts_start, false)) return false;
        const bool target_has_edts = tgt_edts.size > 0U;
        uint64_t edts_total_dur = 0U;
        bool edts_added = false;
        if (source_has_edts && !target_has_edts) {
            const size_t elst_body = src_elst_start + src_elst.header_size;
            const uint8_t src_ver = source[elst_body];
            if (src_ver > 1U) return false;
            if (source[elst_body + 1U] != 0U || source[elst_body + 2U] != 0U || source[elst_body + 3U] != 0U) return false;
            const size_t src_entry_size = src_ver == 0U ? 12U : 20U;
            const uint32_t count = read_u32(source.data() + elst_body + 4U);
            if (count != 1U && count != 2U) return false;
            if (src_elst.size != src_elst.header_size + 8U + static_cast<size_t>(count) * src_entry_size) return false;

            if (input.movie_time_scale == 0U || target.movie_time_scale == 0U ||
                original->time_scale == 0U || actual->time_scale == 0U) return false;

            if(failure)*failure="source/target raw presentation timelines";
            isobmff_video_presentation_timeline src_tl{}, tgt_tl{};
            if (!inspect_isobmff_video_presentation_timeline(source, src_tl) ||
                !inspect_isobmff_video_presentation_timeline(stage, tgt_tl) ||
                src_tl.presentation_order.empty() || tgt_tl.presentation_order.empty() ||
                src_tl.sample_count != tgt_tl.sample_count ||
                src_tl.presentation_order.size() != tgt_tl.presentation_order.size()) {
                return false;
            }

            const int64_t src_first_pts = src_tl.presentation_order.front().presentation_time_ticks;
            const int64_t tgt_first_pts = tgt_tl.presentation_order.front().presentation_time_ticks;
            int64_t src_first_pts_scaled = 0;
            if (!rescale_signed_time(src_first_pts, original->time_scale, actual->time_scale, src_first_pts_scaled)) return false;
            int64_t pts_shift = 0;
            if (!safe_sub_i64(tgt_first_pts, src_first_pts_scaled, pts_shift)) return false;

            if(failure)*failure="per-sample PTS correspondence";
            for (size_t s_idx = 0; s_idx < src_tl.presentation_order.size(); ++s_idx) {
                int64_t sample_pts_scaled = 0;
                if (!rescale_signed_time(src_tl.presentation_order[s_idx].presentation_time_ticks,
                        original->time_scale, actual->time_scale, sample_pts_scaled)) return false;
                int64_t expected_tgt_pts = 0;
                if (!safe_add_i64(sample_pts_scaled, pts_shift, expected_tgt_pts)) return false;
                const int64_t actual_tgt_pts = tgt_tl.presentation_order[s_idx].presentation_time_ticks;
                int64_t difference = 0;
                if (!safe_sub_i64(actual_tgt_pts, expected_tgt_pts, difference) || difference < -1 || difference > 1) return false;
                if (src_tl.presentation_order[s_idx].sample_index != tgt_tl.presentation_order[s_idx].sample_index) return false;
            }

            if(failure)*failure="edit duration/media-time translation";
            struct translated_edit {
                uint64_t dur{};
                int64_t media_time{};
                uint32_t media_rate{};
            };
            std::vector<translated_edit> entries(count);
            bool needs_v1 = (src_ver == 1U);

            for (uint32_t i = 0U; i < count; ++i) {
                const size_t entry_offset = elst_body + 8U + i * src_entry_size;
                uint64_t src_dur = 0U;
                int64_t src_media_time = 0;
                uint32_t media_rate = 0x00010000U;
                if (src_ver == 0U) {
                    src_dur = read_u32(source.data() + entry_offset);
                    src_media_time = static_cast<int32_t>(read_u32(source.data() + entry_offset + 4U));
                    media_rate = read_u32(source.data() + entry_offset + 8U);
                } else {
                    src_dur = read_u64(source.data() + entry_offset);
                    src_media_time = static_cast<int64_t>(read_u64(source.data() + entry_offset + 8U));
                    media_rate = read_u32(source.data() + entry_offset + 16U);
                }
                if (src_dur == 0U || src_media_time < -1) return false;
                if (media_rate != 0x00010000U) return false;

                if (count == 1U) {
                    if (src_media_time < 0) return false;
                } else {
                    if (i == 0U && src_media_time != -1) return false;
                    if (i == 1U && src_media_time < 0) return false;
                }

                uint64_t tgt_dur = 0U;
                if (!rescale_duration_ceil(src_dur, input.movie_time_scale, target.movie_time_scale, tgt_dur)) return false;

                int64_t tgt_media_time = -1;
                if (src_media_time >= 0) {
                    int64_t src_media_time_scaled = 0;
                    if (!rescale_signed_time(src_media_time, original->time_scale, actual->time_scale, src_media_time_scaled)) return false;
                    if (!safe_add_i64(src_media_time_scaled, pts_shift, tgt_media_time)) return false;
                    if (tgt_media_time < 0) return false;
                }

                if (tgt_dur > (std::numeric_limits<uint32_t>::max)() ||
                    tgt_media_time > (std::numeric_limits<int32_t>::max)() ||
                    tgt_media_time < (std::numeric_limits<int32_t>::min)()) {
                    needs_v1 = true;
                }

                if (!safe_add_u64(edts_total_dur, tgt_dur, edts_total_dur)) return false;

                entries[i] = {tgt_dur, tgt_media_time, media_rate};
            }

            const uint8_t tgt_ver = needs_v1 ? 1U : 0U;
            const size_t tgt_entry_size = tgt_ver == 0U ? 12U : 20U;
            std::vector<uint8_t> elst_bytes(8U + 4U + 4U + count * tgt_entry_size, 0U);
            write_u32(elst_bytes.data(), static_cast<uint32_t>(elst_bytes.size()));
            std::memcpy(elst_bytes.data() + 4U, "elst", 4U);
            elst_bytes[8U] = tgt_ver;
            write_u32(elst_bytes.data() + 12U, count);
            for (uint32_t i = 0U; i < count; ++i) {
                const size_t out_offset = 16U + i * tgt_entry_size;
                if (tgt_ver == 0U) {
                    write_u32(elst_bytes.data() + out_offset, static_cast<uint32_t>(entries[i].dur));
                    write_u32(elst_bytes.data() + out_offset + 4U, static_cast<uint32_t>(entries[i].media_time));
                    write_u32(elst_bytes.data() + out_offset + 8U, entries[i].media_rate);
                } else {
                    write_u64(elst_bytes.data() + out_offset, entries[i].dur);
                    write_u64(elst_bytes.data() + out_offset + 8U, static_cast<uint64_t>(entries[i].media_time));
                    write_u32(elst_bytes.data() + out_offset + 16U, entries[i].media_rate);
                }
            }
            std::vector<uint8_t> edts_bytes(8U + elst_bytes.size(), 0U);
            write_u32(edts_bytes.data(), static_cast<uint32_t>(edts_bytes.size()));
            std::memcpy(edts_bytes.data() + 4U, "edts", 4U);
            std::memcpy(edts_bytes.data() + 8U, elst_bytes.data(), elst_bytes.size());
            isobmff_box_header t_tkhd{};
            size_t t_tkhd_start = 0U;
            if (!unique_child(track, 8U, track.size(), "tkhd", t_tkhd, t_tkhd_start) ||
                t_tkhd.size < t_tkhd.header_size + 4U) return false;
            const size_t insert_pos = t_tkhd_start + t_tkhd.size;
            track.insert(track.begin() + insert_pos, edts_bytes.begin(), edts_bytes.end());
            write_u32(track.data(), static_cast<uint32_t>(track.size()));
            const uint8_t tkhd_ver = track[t_tkhd_start + t_tkhd.header_size];
            if (tkhd_ver > 1U) return false;
            const size_t dur_offset = t_tkhd_start + t_tkhd.header_size + (tkhd_ver == 0U ? 20U : 28U);
            if (dur_offset > t_tkhd_start + t_tkhd.size ||
                t_tkhd_start + t_tkhd.size - dur_offset < (tkhd_ver == 0U ? 4U : 8U)) return false;
            if (tkhd_ver == 0U) {
                if (edts_total_dur > (std::numeric_limits<uint32_t>::max)()) return false;
                write_u32(track.data() + dur_offset, static_cast<uint32_t>(edts_total_dur));
            } else {
                write_u64(track.data() + dur_offset, edts_total_dur);
            }
            edts_added = true;
        }
        if (!rewrite_static_parent(stage, {}, stage, target.moov_start, target.moov_end,
                actual, &track, movie)) return false;
        if (edts_added && edts_total_dur > 0U) {
            isobmff_box_header m_mvhd{};
            size_t m_mvhd_start = 0U;
            if (!unique_child(movie, 8U, movie.size(), "mvhd", m_mvhd, m_mvhd_start)) return false;
            const uint8_t mvhd_ver = movie[m_mvhd_start + m_mvhd.header_size];
            if (mvhd_ver > 1U) return false;

            uint64_t max_movie_dur = edts_total_dur;
            size_t child_pos = 8U;
            while (child_pos < movie.size()) {
                isobmff_box_header child_box{};
                if (!try_read_box_header(movie.data(), child_pos, movie.size(), child_box)) return false;
                if (box_type(movie, child_pos, "trak")) {
                    isobmff_box_header c_tkhd{};
                    size_t c_tkhd_start = 0U;
                    if (unique_child(movie, child_pos + child_box.header_size, child_pos + child_box.size, "tkhd", c_tkhd, c_tkhd_start)) {
                        const uint8_t c_tkhd_ver = movie[c_tkhd_start + c_tkhd.header_size];
                        if (c_tkhd_ver <= 1U) {
                            const size_t c_dur_offset = c_tkhd_start + c_tkhd.header_size + (c_tkhd_ver == 0U ? 20U : 28U);
                            const size_t req_size = c_tkhd.header_size + (c_tkhd_ver == 0U ? 24U : 36U);
                            if (c_tkhd.size >= req_size) {
                                const uint64_t trak_dur = (c_tkhd_ver == 0U)
                                    ? static_cast<uint64_t>(read_u32(movie.data() + c_dur_offset))
                                    : read_u64(movie.data() + c_dur_offset);
                                if (trak_dur > max_movie_dur) {
                                    max_movie_dur = trak_dur;
                                }
                            }
                        }
                    }
                }
                child_pos += child_box.size;
            }

            const size_t mvhd_dur_offset = m_mvhd_start + m_mvhd.header_size + (mvhd_ver == 0U ? 16U : 24U);
            if (mvhd_ver == 0U) {
                if (max_movie_dur > (std::numeric_limits<uint32_t>::max)()) return false;
                write_u32(movie.data() + mvhd_dur_offset, static_cast<uint32_t>(max_movie_dur));
            } else {
                write_u64(movie.data() + mvhd_dur_offset, max_movie_dur);
            }
        }
        const int64_t delta = static_cast<int64_t>(movie.size()) -
            static_cast<int64_t>(target.moov_end - target.moov_start);
        if (delta != 0 && !shift_chunk_offsets(movie, 0U, target.moov_end, delta)) return false;
        std::vector<uint8_t> result;
        result.insert(result.end(), stage.begin(), stage.begin() + target.moov_start);
        result.insert(result.end(), movie.begin(), movie.end());
        result.insert(result.end(), stage.begin() + target.moov_end, stage.end());
        file_record rebuilt{};
        if (!parse_file(result, rebuilt)) return false;
        const auto* final_video = unique_video(rebuilt);
        if(failure)*failure="final visible presentation timelines";
        isobmff_video_presentation_timeline before{}, after{};
        if (!final_video || !inspect_isobmff_video_presentation_timeline(source,before) ||
            !inspect_isobmff_video_presentation_timeline(result,after) ||
            before.visible_sample_count!=after.visible_sample_count ||
            before.presentation_order.size()!=after.presentation_order.size()) return false;
        if(failure)*failure="final per-frame visible interval equivalence";
        const int64_t tick_100ns = (10000000LL + after.media_timescale - 1U) / after.media_timescale;
        for(size_t i=0;i<before.presentation_order.size();++i) {
            const auto& a=before.presentation_order[i];const auto& b=after.presentation_order[i];
            if(a.sample_index!=b.sample_index||a.visible!=b.visible)return false;
            if(a.visible) {
                int64_t frame_delta=0;
                int64_t source_end=0,target_end=0;
                // Quantization applies independently to both endpoints. Check
                // those endpoints, not a duration difference that combines two
                // independent rounding errors.
                if(!safe_sub_i64(a.normalized_time_100ns,b.normalized_time_100ns,frame_delta) ||
                    frame_delta < -tick_100ns || frame_delta > tick_100ns ||
                    !safe_add_i64(a.normalized_time_100ns,a.duration_100ns,source_end) ||
                    !safe_add_i64(b.normalized_time_100ns,b.duration_100ns,target_end) ||
                    !safe_sub_i64(source_end,target_end,frame_delta) ||
                    frame_delta < -tick_100ns || frame_delta > tick_100ns)return false;
            }
        }
        changed = result.size() != stage.size() || !std::equal(result.begin(), result.end(), stage.begin());
        output.swap(result);
        return true;
    } catch (...) { output.clear(); changed = false; return false; }
}

// Read-only observation. Hash actual sample bytes in track/sample order;
// offsets, chunk grouping and timescales are never used as byte identity.
bool inspect_isobmff_asset_inventory(const lpb::random_access_reader& reader, std::string& json) noexcept {
    json.clear();
    try {
        std::vector<uint8_t> metadata; std::vector<isobmff_media_data_range> mdats;
        bool found=false,quicktime=false,found_ftyp=false; uint64_t end=0;
        const auto top=scan_top_level_boxes(reader);
        for(const auto& b:top) {
            if(b.offset!=end || b.size>reader.length-end)return false;
            end+=b.size;
            if(!std::memcmp(b.type,"ftyp",4U)) {
                if(found_ftyp||b.size>1024U*1024U)return false;
                std::vector<uint8_t> ftyp(size_t(b.size));
                if(!reader.read_exact(b.offset,ftyp)||!quicktime_file(ftyp,quicktime))return false;
                found_ftyp=true;
            }
            if(!std::memcmp(b.type,"moov",4U)) {
                if(found || b.size>64ULL*1024*1024)return false;
                found=true;metadata.resize(size_t(b.size));
                if(!reader.read_exact(b.offset,metadata))return false;
            } else if(!std::memcmp(b.type,"mdat",4U))mdats.push_back({b.offset+b.header_size,b.offset+b.size});
        }
        if(!found || end!=reader.length || mdats.empty())return false;
        // A bounded metadata-only container. All sample coordinates are pinned
        // to the real reader's mdat ranges, never to these synthetic offsets.
        const size_t moov_size=metadata.size();
        metadata.insert(metadata.end(),{0,0,0,8,'m','d','a','t'});
        file_record f{};
        if(!parse_file(metadata,f,mdats))return false;
        const auto hex=[](const uint8_t* bytes,size_t n){std::string r;r.reserve(n*2);for(size_t i=0;i<n;++i){r+="0123456789ABCDEF"[bytes[i]>>4];r+="0123456789ABCDEF"[bytes[i]&15];}return r;};
        const auto hash=[](std::span<const uint8_t> bytes){uint8_t h[32]{};lpb::crypto::sha256_buffer(bytes.data(),bytes.size(),h);std::string r;for(auto c:h){r+="0123456789ABCDEF"[c>>4];r+="0123456789ABCDEF"[c&15];}return r;};
        const auto quoted=[](std::string_view v){std::string r="\"";for(unsigned char c:v){if(c=='\"'||c=='\\'){r+='\\';r+=char(c);}else if(c>=32 && c<127)r+=char(c);else{r+="\\u00";r+="0123456789ABCDEF"[c>>4];r+="0123456789ABCDEF"[c&15];}}return r+"\"";};
        json="{\"schemaVersion\":1,\"assets\":[";bool comma=false;
        const auto add=[&](std::string item){if(comma)json+=",";comma=true;json+=item;};
        const auto header_asset=[&](const isobmff_box_header& b,const std::string& scope)->bool {
            std::vector<uint8_t> projection;
            if(box_type(metadata,b.start,"hdlr")) {
                if(!found_ftyp||!handler_name_bytes(metadata,b,quicktime,false,projection))return false;
            } else if(!timed_header(metadata,b,projection,true))return false;
            if(box_type(metadata,b.start,"tkhd")) {
                // Matrix and raster dimensions are observed by the separate
                // geometry/profile gate; ordinary header metadata is invariant.
                std::fill(projection.end()-44U,projection.end(),uint8_t{0});
            }
            add("{\"id\":"+quoted(scope+":header:"+hex(metadata.data()+b.start+4U,4U))+",\"kind\":\"Metadata\",\"byteLength\":"+std::to_string(projection.size())+",\"sha256\":\""+hash(projection)+"\"}");
            return true;
        };
        std::array<uint8_t,65536> buffer{};
        for(const auto& t:f.tracks) {
            if(t.stbl_start==t.stbl_end && t.media_duration==0U && std::memcmp(t.handler,"soun",4U)==0) {
                add("{\"id\":\"track:"+std::to_string(t.track_id)+"\",\"kind\":\"Track\",\"handler\":\"soun\",\"codec\":\"\",\"sampleCount\":0,\"byteLength\":0,\"sha256\":\""+hash({})+"\",\"descriptionSha256\":\"\"}");
            } else {
            isobmff_sample_table_layout table{};uint64_t bad=0;
            if(!inspect_isobmff_strict_sample_table(metadata,t.stbl_box_start,t.stbl_end,mdats,0U,table,bad))return false;
            lpb::crypto::sha256_ctx payload;uint64_t bytes=0;
            for(const auto& c:table.chunks) {
                if(!safe_add_u64(bytes,c.size,bytes))return false;
                for(uint64_t at=0;at<c.size;) {
                    const size_t n=size_t(std::min<uint64_t>(buffer.size(),c.size-at));
                    if(!reader.read_exact(c.offset+at,std::span<uint8_t>(buffer).first(n)))return false;
                    payload.update(buffer.data(),n);at+=n;
                }
            }
            uint8_t digest[32]{};payload.finalize(digest);
            isobmff_box_header sd{},entry{};size_t at=0;
            if(!unique_child(metadata,t.stbl_start,t.stbl_end,"stsd",sd,at)||
                !try_read_box_header(metadata.data(),at+sd.header_size+8U,at+sd.size,entry))return false;
            add("{\"id\":\"track:"+std::to_string(t.track_id)+"\",\"kind\":\"Track\",\"handler\":"+quoted(std::string_view(t.handler,4U))+
                ",\"codec\":"+quoted(std::string_view(reinterpret_cast<const char*>(metadata.data()+entry.start+4U),4U))+
                ",\"sampleCount\":"+std::to_string(table.sample_count)+",\"byteLength\":"+std::to_string(bytes)+
                ",\"sha256\":\""+hex(digest,32)+"\",\"descriptionSha256\":\""+hash(std::span<const uint8_t>(metadata).subspan(entry.start,entry.size))+"\"}");
            }
            const auto inventory=[&](auto&& self,size_t begin,size_t finish,const std::string& scope,unsigned depth)->bool {
                // Only the bounded track/mdia/minf ownership hierarchy is
                // observed. Hostile nested container chains must not exhaust
                // the process stack before normal format validation rejects them.
                if(depth>8U)return false;
                size_t p=begin;while(p<finish){isobmff_box_header b{};if(!try_read_box_header(metadata.data(),p,finish,b))return false;
                    if(box_type(metadata,p,"uuid")&&b.size<b.header_size+16U)return false;
                    if((box_type(metadata,p,"tkhd")||box_type(metadata,p,"mdhd")||box_type(metadata,p,"hdlr"))&&!header_asset(b,scope))return false;
                    if(box_type(metadata,p,"udta")||box_type(metadata,p,"meta")||box_type(metadata,p,"uuid")||box_type(metadata,p,"tapt")||box_type(metadata,p,"elng"))
                        add("{\"id\":"+quoted(scope+":"+hex(metadata.data()+p+4U,4U)+(box_type(metadata,p,"uuid")?":"+hex(metadata.data()+p+b.header_size,16U):""))+",\"kind\":"+quoted(box_type(metadata,p,"tapt")?"Geometry":"Metadata")+",\"byteLength\":"+std::to_string(b.size)+",\"sha256\":\""+hash(std::span<const uint8_t>(metadata).subspan(p,b.size))+"\"}");
                    if((box_type(metadata,p,"mdia")||box_type(metadata,p,"minf"))&&
                        !self(self,p+b.header_size,p+b.size,scope+":"+hex(metadata.data()+p+4U,4U),depth+1U))return false;
                    p+=b.size;}return true;};
            if(!inventory(inventory,t.start+8U,t.end,"track:"+std::to_string(t.track_id),0U))return false;
        }
        size_t p=f.moov_header_size;
        while(p<moov_size){isobmff_box_header b{};if(!try_read_box_header(metadata.data(),p,moov_size,b))return false;
            if(box_type(metadata,p,"uuid")&&b.size<b.header_size+16U)return false;
            if(box_type(metadata,p,"mvhd")&&!header_asset(b,"movie"))return false;
            if(box_type(metadata,p,"meta")||box_type(metadata,p,"udta")||box_type(metadata,p,"uuid"))
                add("{\"id\":\"movie:"+hex(metadata.data()+p+4U,4U)+(box_type(metadata,p,"uuid")?":"+hex(metadata.data()+p+b.header_size,16U):"")+"\",\"kind\":\"Metadata\",\"byteLength\":"+std::to_string(b.size)+",\"sha256\":\""+hash(std::span<const uint8_t>(metadata).subspan(p,b.size))+"\"}");
            p+=b.size;}
        for(const auto& top_box:top) {
            const bool uuid=std::memcmp(top_box.type,"uuid",4U)==0;
            if(!uuid&&std::memcmp(top_box.type,"meta",4U)&&std::memcmp(top_box.type,"udta",4U))continue;
            if(top_box.size>64ULL*1024*1024 || (uuid&&top_box.size<top_box.header_size+16U))return false;
            std::vector<uint8_t> bytes(size_t(top_box.size));if(!reader.read_exact(top_box.offset,bytes))return false;
            const std::string id=std::string("top:")+hex(reinterpret_cast<const uint8_t*>(top_box.type),4U)+(uuid?":"+hex(bytes.data()+top_box.header_size,16U):"");
            add("{\"id\":"+quoted(id)+",\"kind\":\"Metadata\",\"byteLength\":"+std::to_string(bytes.size())+",\"sha256\":\""+hash(bytes)+"\"}");
        }
        json+="]}";return true;
    } catch(...){json.clear();return false;}
}

} // namespace lpb::media
