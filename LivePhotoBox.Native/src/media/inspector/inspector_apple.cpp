#include "media/inspector/inspector_internal.h"

namespace lpb::media {

using namespace inspector_detail;

namespace {

bool looks_like_uuid(std::string_view value) noexcept {
    if (value.size() != 36) return false;
    for (size_t i = 0; i < value.size(); ++i) {
        const bool hex = std::isxdigit(static_cast<unsigned char>(value[i])) != 0;
        if ((i == 8 || i == 13 || i == 18 || i == 23) ? value[i] != '-' : !hex) return false;
    }
    return true;
}

bool extract_apple_cid_from_makernote(const uint8_t* data, size_t start, size_t end, std::string& out, bool& out_has_conflict) {
    out_has_conflict = false;
    if (!data || start > end || end - start < 16) return false;
    const char signature[] = "Apple iOS\0";
    std::string found_cid;
    // The MakerNote owner is already resolved by the enclosing ExifIFD.  Do
    // not scan arbitrary bytes for an Apple header: a shadow signature in an
    // unrelated blob is not protocol authority.
    const size_t p = start;
    if (p + 16 > end || std::memcmp(data + p, signature, 10) != 0 || data[p + 10] != 0 ||
        data[p + 11] != 1 || data[p + 12] != 'M' || data[p + 13] != 'M') return false;
    const uint16_t count = read_be16u(data + p + 14);
    if (count == 0) {
        // A cleaned note with no entries is valid only with a complete,
        // terminated next-IFD field. It has no ContentIdentifier.
        if (end-p<20 || read_be32u(data+p+16)!=0) out_has_conflict=true;
        return false;
    }
    if (count > 512 || count > (end - p - 16) / 12) {
        // The Apple-shaped MakerNote is formally owned, but its directory is
        // malformed.  Keep this distinct from a valid non-live Apple
        // MakerNote that simply has no ContentIdentifier after cleaning.
        out_has_conflict = true;
        return false;
    }
    const size_t entries = p + 16;
    for (uint16_t i = 0; i < count; ++i) {
        const size_t entry = entries + static_cast<size_t>(i) * 12;
        const uint16_t tag = read_be16u(data + entry);
        if (tag != 0x0011 || read_be16u(data + entry + 2) != 2) continue;
        const uint32_t length = read_be32u(data + entry + 4);
        const uint32_t relative = read_be32u(data + entry + 8);
        if (length == 0 || relative > end - p || length > end - p - relative) {
            out_has_conflict = true;
            return false;
        }
        std::string_view id(reinterpret_cast<const char*>(data + p + relative), length);
        while (!id.empty() && id.back() == '\0') id.remove_suffix(1);
        if (!looks_like_uuid(id)) {
            out_has_conflict = true;
            return false;
        }
        // Duplicate 0x0011 entries are ambiguous even when their text is the
        // same.  There must be one unique, owned ContentIdentifier.
        if (!found_cid.empty()) {
            out_has_conflict = true;
            return false;
        }
        found_cid.assign(id);
    }
    if (!found_cid.empty()) {
        out = found_cid;
        return true;
    }
    return false;
}

bool is_apple_mov_structural_container(std::string_view type) noexcept {
    return type == "moov" || type == "trak" || type == "mdia" || type == "minf" ||
        type == "stbl" || type == "udta" || type == "edts" || type == "dinf" ||
        type == "meta" || type == "ilst";
}

bool apple_keys_box_contains_content_identifier(
    const uint8_t* data,
    const isobmff_box_header& keys,
    size_t keys_start,
    bool& out_contains) noexcept {
    out_contains = false;
    if (keys.size < keys.header_size + 8) return false;
    const size_t keys_end = keys_start + keys.size;
    const size_t body = keys_start + keys.header_size;
    if (read_be32u(data + body) != 0) return false;
    const uint32_t count = read_be32u(data + body + 4);
    if (count == 0 || count > 1024) return false;
    size_t p = body + 8;
    constexpr std::string_view content_key = "com.apple.quicktime.content.identifier";
    for (uint32_t index = 0; index < count; ++index) {
        if (p > keys_end || keys_end - p < 8) return false;
        const uint32_t size = read_be32u(data + p);
        if (size < 8 || size > keys_end - p) return false;
        const size_t name_size = size - 8;
        if (std::memcmp(data + p + 4, "mdta", 4) == 0 && name_size == content_key.size() &&
            std::memcmp(data + p + 8, content_key.data(), name_size) == 0) {
            out_contains = true;
        }
        p += size;
    }
    return p == keys_end;
}

bool unrelated_udta_metadata(const uint8_t* data,const isobmff_box_header& meta) noexcept {
    size_t start=meta.start+meta.header_size,end=meta.start+meta.size;
    if(end-start<8)return false;
    // ISO meta has a zero FullBox prefix; QuickTime meta is a plain container.
    if(read_be32u(data+start)==0)start+=4;
    isobmff_box_header hdlr{},keys{},ilst{};
    for(size_t p=start;p<end;) {
        isobmff_box_header box{};if(!try_read_box_header(data,p,end,box))return false;
        const std::string_view type(reinterpret_cast<const char*>(data+p+4),4);
        auto* slot=type=="hdlr"?&hdlr:type=="keys"?&keys:type=="ilst"?&ilst:nullptr;
        if(slot){if(slot->size)return false;*slot=box;}
        else if(type=="meta"||is_apple_mov_structural_container(type))return false;
        p+=box.size;
    }
    if(!hdlr.size||!ilst.size||hdlr.size<hdlr.header_size+24)return false;
    const auto* handler=data+hdlr.start+hdlr.header_size;
    if(read_be32u(handler)!=0||read_be32u(handler+4)!=0)return false;
    const bool mdta=std::memcmp(handler+8,"mdta",4)==0,mdir=std::memcmp(handler+8,"mdir",4)==0;
    if(!mdta&&!mdir)return false;
    uint32_t key_count=0;
    if(keys.size) {
        if(keys.size<keys.header_size+8)return false;
        key_count=read_be32u(data+keys.start+keys.header_size+4);
        // Cleaning the only vendor binding can leave a legal empty mdta
        // packet. It contains no key or value that could claim pairing.
        if(key_count==0) {
            if(keys.size!=keys.header_size+8||read_be32u(data+keys.start+keys.header_size)!=0||
                ilst.size!=ilst.header_size)return false;
        } else {
        bool has_identifier=false;
        if(!apple_keys_box_contains_content_identifier(data,keys,keys.start,has_identifier)||has_identifier)return false;
        }
    } else if(!mdir)return false;
    std::array<uint32_t,1024> indices{};
    size_t index_count=0,item_count=0;
    for(size_t p=ilst.start+ilst.header_size;p<ilst.start+ilst.size;) {
        isobmff_box_header item{};if(!try_read_box_header(data,p,ilst.start+ilst.size,item))return false;
        if(++item_count>4096)return false;
        const uint32_t index=read_be32u(data+p+4);
        if(key_count) {
            if(!index||index>key_count||index_count==indices.size()||
                std::find(indices.begin(),indices.begin()+index_count,index)!=indices.begin()+index_count)return false;
            indices[index_count++]=index;
        } else {
            const std::string_view type(reinterpret_cast<const char*>(data+p+4),4);
            if(type=="meta"||type=="keys"||type=="ilst"||type=="hdlr")return false;
        }
        size_t values=0;
        for(size_t q=p+item.header_size;q<p+item.size;) {
            isobmff_box_header value{};if(!try_read_box_header(data,q,p+item.size,value))return false;
            const std::string_view type(reinterpret_cast<const char*>(data+q+4),4);
            if(type!="data"&&type!="mean"&&type!="name")return false;
            if(type=="data") {if(value.size<value.header_size+8)return false;++values;}
            else {
                if(value.size<value.header_size+4||read_be32u(data+q+value.header_size)!=0)return false;
                const std::string_view text(reinterpret_cast<const char*>(data+q+value.header_size+4),value.size-value.header_size-4);
                if(text=="com.apple.quicktime.content.identifier")return false;
            }
            q+=value.size;
        }
        if(!values)return false;
        p+=item.size;
    }
    return true;
}

// Walk only boxes whose payload is a legal child-box region.  This deliberately
// does not scan opaque media/sample payloads for FourCC bytes.  The Apple CID
// authority is moov/meta/{hdlr,keys,ilst}; any second metadata hierarchy or
// metadata child found on another parsed path is a shadow, not a fallback.
bool reject_apple_mov_shadow_hierarchy(
    lpb_context* context,
    const uint8_t* data,
    size_t start,
    size_t end,
    size_t authoritative_meta_start,
    bool inside_authoritative_meta,
    bool inside_track_meta,
    bool inside_udta,
    size_t metadata_depth,
    std::string_view parent_type) noexcept {
    size_t p = start;
    while (p < end) {
        isobmff_box_header box{};
        if (!try_read_box_header(data, p, end, box)) {
            set_error(context, "Apple MOV shadow hierarchy contains a malformed box.");
            return false;
        }
        const std::string_view type(reinterpret_cast<const char*>(data + p + 4), 4);

        const bool enters_track_meta = type == "meta" && p != authoritative_meta_start && parent_type == "trak";
        if (type == "meta") {
            if (p != authoritative_meta_start && !enters_track_meta) {
                // A separately owned ordinary udta packet cannot authorize
                // pairing. Retain it only after proving it has no CID key or
                // nested competing metadata graph.
                if(parent_type=="udta"&&!inside_authoritative_meta&&!inside_track_meta&&unrelated_udta_metadata(data,box)) {
                    p+=box.size;continue;
                }
                set_error(context, "Apple MOV contains a nested or shadow metadata hierarchy.");
                return false;
            }
        }
        if (type == "keys" || type == "ilst") {
            if (inside_track_meta && metadata_depth != 1) {
                set_error(context, "Apple MOV track metadata contains a nested keys/ilst hierarchy.");
                return false;
            }
            if (!inside_authoritative_meta && !inside_track_meta) {
                set_error(context, "Apple MOV contains a shadow keys/ilst hierarchy.");
                return false;
            }
        }
        if (type == "keys" && inside_track_meta) {
            bool contains_content_identifier = false;
            if (!apple_keys_box_contains_content_identifier(data, box, p, contains_content_identifier)) {
                set_error(context, "Apple MOV track metadata keys box is malformed.");
                return false;
            }
            if (contains_content_identifier) {
                set_error(context, "Apple MOV track metadata shadows the ContentIdentifier authority.");
                return false;
            }
        }
        // `data` is also a normal payload box in several media/sample
        // hierarchies.  It is only a competing metadata declaration when it
        // is owned by an udta metadata container; do not reject a legitimate
        // data token merely because it occurs below a parsed media box.
        if (type == "data" && inside_udta && !inside_authoritative_meta && !inside_track_meta) {
            set_error(context, "Apple MOV contains a shadow metadata data box.");
            return false;
        }
        // hdlr is also legal in ordinary media tracks, so only enforce its
        // ownership when it is encountered below the authoritative meta.
        if (type == "hdlr" && (inside_authoritative_meta || inside_track_meta) && metadata_depth != 1) {
            set_error(context, "Apple MOV metadata contains a shadow hdlr hierarchy.");
            return false;
        }
        if (type == "hdlr" && (inside_authoritative_meta || inside_track_meta)) {
            const size_t hdlr_body = p + box.header_size;
            const bool mdta_layout = box.size >= box.header_size + 24 &&
                std::memcmp(data + hdlr_body + 8, "mdta", 4) == 0 &&
                read_be32u(data + hdlr_body + 12) == 0 &&
                read_be32u(data + hdlr_body + 16) == 0 &&
                read_be32u(data + hdlr_body + 20) == 0;
            const bool mdir_layout = box.size >= box.header_size + 24 &&
                std::memcmp(data + hdlr_body + 8, "mdir", 4) == 0 &&
                std::memcmp(data + hdlr_body + 12, "appl", 4) == 0 &&
                read_be32u(data + hdlr_body + 16) == 0 &&
                read_be32u(data + hdlr_body + 20) == 0;
            if (box.size < box.header_size + 24 ||
                read_be32u(data + p + box.header_size) != 0 ||
                read_be32u(data + p + box.header_size + 4) != 0 ||
                (!mdta_layout && !mdir_layout)) {
                set_error(context, "Apple MOV metadata hdlr FullBox or reserved fields are malformed.");
                return false;
            }
        }

        const bool item_child_region = parent_type == "ilst";
        const bool child_region = item_child_region || is_apple_mov_structural_container(type);
        if (child_region && type != "keys" && type != "hdlr" && type != "data") {
            const bool enters_authoritative_meta = type == "meta" && p == authoritative_meta_start;
            const size_t child_depth = (enters_authoritative_meta || enters_track_meta)
                ? 1 : metadata_depth + ((inside_authoritative_meta || inside_track_meta) ? 1 : 0);
            if (!reject_apple_mov_shadow_hierarchy(
                    context, data, p + box.header_size, p + box.size,
                    authoritative_meta_start,
                    inside_authoritative_meta || enters_authoritative_meta,
                    inside_track_meta || enters_track_meta,
                    inside_udta || type == "udta",
                    child_depth, type)) {
                return false;
            }
        }
        p += box.size;
    }
    return p == end;
}

} // namespace

namespace inspector_detail {

// Resolve the Apple MakerNote through the formal ExifIFD 0x927C owner. A
// signature search over an arbitrary Exif/HEIF item can otherwise turn an
// unrelated blob into protocol authority.
bool extract_apple_cid_from_owned_exif(const uint8_t* data, size_t start,
    size_t end, std::string& out, bool& out_has_conflict,
    uint32_t* out_makernote_count) {
    out_has_conflict = false;
    if (out_makernote_count) *out_makernote_count = 0;
    if (!data || start >= end || end - start < 8) return false;
    const bool little = data[start] == 'I' && data[start + 1] == 'I';
    const bool big = data[start] == 'M' && data[start + 1] == 'M';
    if (!little && !big) return false;
    auto u16 = [&](size_t p, uint16_t& v) noexcept {
        if (p + 2 > end) return false;
        v = little ? static_cast<uint16_t>(data[p] | (data[p + 1] << 8))
                   : static_cast<uint16_t>((data[p] << 8) | data[p + 1]);
        return true;
    };
    auto u32 = [&](size_t p, uint32_t& v) noexcept {
        if (p + 4 > end) return false;
        v = little ? (static_cast<uint32_t>(data[p]) | (static_cast<uint32_t>(data[p + 1]) << 8) |
                      (static_cast<uint32_t>(data[p + 2]) << 16) | (static_cast<uint32_t>(data[p + 3]) << 24))
                   : ((static_cast<uint32_t>(data[p]) << 24) | (static_cast<uint32_t>(data[p + 1]) << 16) |
                      (static_cast<uint32_t>(data[p + 2]) << 8) | data[p + 3]);
        return true;
    };
    uint16_t magic = 0; uint32_t ifd0 = 0;
    if (!u16(start + 2, magic) || magic != 42 || !u32(start + 4, ifd0) || ifd0 > end - start - 2) return false;

    struct pending_ifd { uint32_t offset; bool formal_exif; };
    std::vector<pending_ifd> pending{{ifd0, false}};
    std::vector<uint32_t> visited;
    bool malformed = false;
    bool formal_found = false;
    uint32_t formal_maker_count = 0;
    uint32_t total_maker_count = 0;
    std::string formal_cid;

    auto looks_like_apple_makernote = [&](size_t value_start, size_t value_length) noexcept {
        return value_length >= 14 && value_start <= end && value_length <= end - value_start &&
            std::memcmp(data + value_start, "Apple iOS\0", 10) == 0 &&
            data[value_start + 10] == 0 && data[value_start + 11] == 1 &&
            data[value_start + 12] == 'M' && data[value_start + 13] == 'M';
    };
    auto resolve_value = [&](size_t entry, uint16_t type, uint32_t count,
        size_t& value_start, size_t& value_length) noexcept {
        if (type != 7 || count == 0) return false;
        value_length = static_cast<size_t>(count);
        if (value_length <= 4) {
            value_start = entry + 8;
            return value_start <= end && value_length <= end - value_start;
        }
        uint32_t offset = 0;
        if (!u32(entry + 8, offset) || offset > end - start || value_length > end - start - offset) return false;
        value_start = start + offset;
        return value_start <= end && value_length <= end - value_start;
    };
    auto load_long_values = [&](size_t entry, uint16_t type, uint32_t count,
        std::vector<uint32_t>& values) noexcept {
        values.clear();
        if (type != 4 || count == 0 || count > 1024 || count > (std::numeric_limits<size_t>::max() / 4)) return false;
        const size_t bytes = static_cast<size_t>(count) * 4;
        size_t value_start = 0;
        if (bytes <= 4) {
            value_start = entry + 8;
        } else {
            uint32_t offset = 0;
            if (!u32(entry + 8, offset) || offset > end - start || bytes > end - start - offset) return false;
            value_start = start + offset;
        }
        if (value_start > end || bytes > end - value_start) return false;
        values.reserve(count);
        for (uint32_t i = 0; i < count; ++i) {
            uint32_t value = 0;
            if (!u32(value_start + static_cast<size_t>(i) * 4, value)) return false;
            values.push_back(value);
        }
        return true;
    };

    while (!pending.empty()) {
        const pending_ifd current = pending.back();
        pending.pop_back();
        if (std::find(visited.begin(), visited.end(), current.offset) != visited.end()) {
            malformed = true;
            continue;
        }
        visited.push_back(current.offset);
        if (current.offset > end - start - 2) { malformed = true; continue; }
        const size_t pos = start + current.offset;
        uint16_t entry_count = 0;
        if (!u16(pos, entry_count) || entry_count > 512 ||
            static_cast<size_t>(entry_count) * 12 > end - pos - 2) {
            malformed = true;
            continue;
        }
        const size_t next_pos = pos + 2 + static_cast<size_t>(entry_count) * 12;
        uint32_t next_ifd = 0;
        if (!u32(next_pos, next_ifd)) { malformed = true; continue; }
        for (uint16_t i = 0; i < entry_count; ++i) {
            const size_t entry = pos + 2 + static_cast<size_t>(i) * 12;
            uint16_t tag = 0, type = 0; uint32_t count = 0, value = 0;
            if (!u16(entry, tag) || !u16(entry + 2, type) || !u32(entry + 4, count) || !u32(entry + 8, value)) {
                malformed = true; break;
            }
            if (tag == 0x927C) {
                ++total_maker_count;
                size_t maker_start = 0, maker_length = 0;
                const bool resolved = resolve_value(entry, type, count, maker_start, maker_length);
                const bool apple_shape = resolved && looks_like_apple_makernote(maker_start, maker_length);
                if (!current.formal_exif) {
                    // A MakerNote in IFD0, IFD1, GPS/Interop/SubIFD, or any
                    // other non-formal owner is never Apple authority.  Only
                    // flag it as an Apple ambiguity when its owned bytes have
                    // Apple's protocol signature, so unrelated vendor EXIF
                    // remains eligible for its own protocol detector.
                    if (apple_shape) out_has_conflict = true;
                    continue;
                }
                if (!resolved) {
                    out_has_conflict = apple_shape;
                    malformed = true;
                    continue;
                }
                if (!apple_shape) {
                    // A formally-owned MakerNote without Apple's protocol
                    // signature is vendor metadata (Huawei/Honor and others
                    // legitimately write several 0x927C entries in ExifIFD).
                    // It only becomes an Apple ambiguity when a formal Apple
                    // CID already exists — then any extra owner is a shadow.
                    if (formal_found) out_has_conflict = true;
                    continue;
                }
                ++formal_maker_count;
                if (formal_maker_count > 1 || formal_found) {
                    out_has_conflict = true;
                    continue;
                }
                std::string candidate;
                bool candidate_conflict = false;
                if (!extract_apple_cid_from_makernote(data, maker_start,
                        maker_start + maker_length, candidate, candidate_conflict)) {
                    // A formally-owned Apple MakerNote without tag 0x0011 is
                    // valid non-live metadata (the cleaner intentionally
                    // leaves its non-live entries intact).  Only malformed
                    // or duplicate CID structure is ambiguous here.
                    if (candidate_conflict) out_has_conflict = true;
                    continue;
                }
                if (candidate_conflict) { out_has_conflict = true; continue; }
                formal_found = true;
                formal_cid = std::move(candidate);
                continue;
            }
            if (tag == 0x8769) {
                std::vector<uint32_t> values;
                if (!load_long_values(entry, type, count, values) || values.size() != 1) {
                    malformed = true;
                } else {
                    pending.push_back({values[0], current.offset == ifd0});
                }
            } else if (tag == 0x8825 || tag == 0xA005) {
                std::vector<uint32_t> values;
                if (!load_long_values(entry, type, count, values) || values.size() != 1) malformed = true;
                else pending.push_back({values[0], false});
            } else if (tag == 0x014A) {
                std::vector<uint32_t> values;
                if (!load_long_values(entry, type, count, values)) malformed = true;
                else for (uint32_t value_offset : values) pending.push_back({value_offset, false});
            }
        }
        if (next_ifd != 0) pending.push_back({next_ifd, false});
    }
    if (out_makernote_count) *out_makernote_count = total_maker_count;
    // Once a formal Apple ContentIdentifier exists, every other MakerNote
    // owner is a structural shadow regardless of its payload bytes.  Payload
    // signatures are only used to reject an Apple-shaped unowned tag when no
    // formal owner exists; they never make an extra owner benign.
    if (formal_found && total_maker_count != 1) out_has_conflict = true;
    if (malformed || out_has_conflict || !formal_found) return false;
    out = std::move(formal_cid);
    return true;
}

bool extract_apple_cid_from_image(lpb_context* context, const std::vector<uint8_t>& data,
    lpb_image_container container, std::string& out, bool& out_has_conflict) {
    out_has_conflict = false;
    if (container == LPB_IMAGE_CONTAINER_JPEG && data.size() >= 2 && data[0] == 0xFF && data[1] == 0xD8) {
        size_t p = 2;
        std::string found_cid;
        uint32_t total_makernote_count = 0;
        while (p + 2 <= data.size()) {
            if (data[p++] != 0xFF) return false;
            while (p < data.size() && data[p] == 0xFF) ++p;
            if (p >= data.size()) return false;
            const uint8_t marker = data[p++];
            if (marker == 0xDA || marker == 0xD9) break;
            if (marker == 0x00 || (marker >= 0xD0 && marker <= 0xD7)) continue;
            if (p + 2 > data.size()) return false;
            const size_t segment_length = (static_cast<size_t>(data[p]) << 8) | data[p + 1];
            if (segment_length < 2 || segment_length - 2 > data.size() - (p + 2)) return false;
            const size_t payload = p + 2;
            const size_t payload_size = segment_length - 2;
            if (marker == 0xE1 && payload_size >= 6 && std::memcmp(data.data() + payload, "Exif\0\0", 6) == 0) {
                std::string candidate;
                bool candidate_conflict = false;
                uint32_t candidate_makernote_count = 0;
                if (extract_apple_cid_from_owned_exif(data.data(), payload + 6,
                        payload + payload_size, candidate, candidate_conflict,
                        &candidate_makernote_count)) {
                    if (!found_cid.empty()) {
                        out_has_conflict = true;
                        return false;
                    }
                    found_cid = std::move(candidate);
                }
                if (candidate_makernote_count > std::numeric_limits<uint32_t>::max() - total_makernote_count) {
                    out_has_conflict = true;
                    return false;
                }
                total_makernote_count += candidate_makernote_count;
                if (candidate_conflict) out_has_conflict = true;
                if (out_has_conflict) return false;
            }
            p = payload + payload_size;
        }
        if (!found_cid.empty() && total_makernote_count != 1) {
            out_has_conflict = true;
            return false;
        }
        if (!found_cid.empty()) {
            out = std::move(found_cid);
            return true;
        }
        return false;
    }
    if (container == LPB_IMAGE_CONTAINER_HEIC) {
        uint64_t offset = 0, length = 0;
        if (lpb_heif_locate_exif_item(context, data.data(), data.size(), &offset, &length) != LPB_RESULT_OK ||
            offset > data.size() || length > data.size() - static_cast<size_t>(offset)) return false;
        size_t owned_start = static_cast<size_t>(offset);
        size_t owned_end = static_cast<size_t>(offset + length);
        // HEIF Exif owns a four-byte big-endian TIFF offset relative to the
        // bytes immediately after that field.  Offset zero (no Exif marker)
        // and offset six (Exif\0\0 prefix) are both valid representations.
        // The strict item locator has already established a unique owner; the
        // TIFF parser below still enforces its unique ExifIFD and MakerNote.
        if (owned_end-owned_start < 4) return false;
        const bool raw_tiff = (data[owned_start]=='I' && data[owned_start+1]=='I') ||
                              (data[owned_start]=='M' && data[owned_start+1]=='M');
        if (!raw_tiff && owned_end-owned_start>=6 &&
            std::memcmp(data.data()+owned_start,"Exif\0\0",6)==0) owned_start+=6;
        else if (!raw_tiff) {
            const uint32_t tiff_offset=read_be32u(data.data()+owned_start);
            if (tiff_offset>owned_end-owned_start-4 || owned_end-owned_start-4-tiff_offset<8) return false;
            owned_start+=4+static_cast<size_t>(tiff_offset);
        }
        return extract_apple_cid_from_owned_exif(data.data(), owned_start, owned_end, out, out_has_conflict);
    }
    return false;
}

bool extract_apple_cid_from_video(lpb_context* context, const std::vector<uint8_t>& data, std::string& out) {
    size_t moov_start = 0;
    isobmff_box_header moov{};
    size_t p = 0;
    while (p < data.size()) {
        isobmff_box_header box{};
        if (!try_read_box_header(data.data(), p, data.size(), box)) { set_error(context, "Apple MOV top-level box is malformed."); return false; }
        if (std::memcmp(data.data() + p + 4, "moov", 4) == 0) {
            if (moov.size != 0) { set_error(context, "Apple MOV contains duplicate moov boxes."); return false; }
            moov_start = p;
            moov = box;
        }
        p += box.size;
    }
    if (moov.size == 0) { set_error(context, "Apple MOV moov box was not found."); return false; }
    const size_t moov_end = moov_start + moov.size;

    size_t meta_start = 0;
    isobmff_box_header meta{};
    p = moov_start + moov.header_size;
    while (p < moov_end) {
        isobmff_box_header box{};
        if (!try_read_box_header(data.data(), p, moov_end, box)) { set_error(context, "Apple MOV moov child is malformed."); return false; }
        if (std::memcmp(data.data() + p + 4, "meta", 4) == 0) {
            if (meta.size != 0) { set_error(context, "Apple MOV contains duplicate metadata boxes."); return false; }
            meta_start = p;
            meta = box;
        }
        p += box.size;
    }
    if (meta.size == 0) { set_error(context, "Apple MOV metadata box was not found."); return false; }
    const size_t meta_end = meta_start + meta.size;
    // Apple's QuickTime mdta `meta` is a plain container (no full-box
    // version/flags bytes); its children begin immediately after the box
    // header.  Treating those bytes as an optional prefix would allow a
    // shadow hierarchy to be selected by first-match behavior.
    const size_t child_start = meta_start + meta.header_size;
    if (child_start > meta_end) { set_error(context, "Apple MOV metadata hierarchy is out of bounds."); return false; }

    size_t keys_start = 0, ilst_start = 0, hdlr_start = 0;
    isobmff_box_header keys{}, ilst{}, hdlr{};
    p = child_start;
    while (p < meta_end) {
        isobmff_box_header box{};
        if (!try_read_box_header(data.data(), p, meta_end, box)) { set_error(context, "Apple MOV metadata child is malformed."); return false; }
        if (std::memcmp(data.data() + p + 4, "keys", 4) == 0) {
            if (keys.size != 0) { set_error(context, "Apple MOV metadata contains duplicate keys boxes."); return false; }
            keys_start = p;
            keys = box;
        }
        if (std::memcmp(data.data() + p + 4, "ilst", 4) == 0) {
            if (ilst.size != 0) { set_error(context, "Apple MOV metadata contains duplicate ilst boxes."); return false; }
            ilst_start = p;
            ilst = box;
        }
        if (std::memcmp(data.data() + p + 4, "hdlr", 4) == 0) {
            if (hdlr.size != 0) { set_error(context, "Apple MOV metadata contains duplicate hdlr boxes."); return false; }
            hdlr_start = p;
            hdlr = box;
        }
        p += box.size;
    }
    if (keys.size == 0 || ilst.size == 0 || hdlr.size == 0 || keys.size < keys.header_size + 8) {
        set_error(context, "Apple MOV mdta hdlr/keys/ilst boxes were not found.");
        return false;
    }
    // QuickTime uses an `mdir` handler owned by Apple (`appl`) for the
    // metadata hierarchy found in MOV fixtures, while the documented ISO
    // layout uses an `mdta` handler with a zero manufacturer.  Both are
    // formal handler layouts; accepting either does not relax ownership
    // because the component/manufacturer pair is checked as one identity.
    const size_t hdlr_body = hdlr_start + hdlr.header_size;
    const bool has_valid_handler_layout = hdlr.size >= hdlr.header_size + 24 &&
        read_be32u(data.data() + hdlr_body) == 0 &&
        read_be32u(data.data() + hdlr_body + 4) == 0 &&
        ((std::memcmp(data.data() + hdlr_body + 8, "mdta", 4) == 0 &&
            read_be32u(data.data() + hdlr_body + 12) == 0) ||
         (std::memcmp(data.data() + hdlr_body + 8, "mdir", 4) == 0 &&
            std::memcmp(data.data() + hdlr_body + 12, "appl", 4) == 0)) &&
        read_be32u(data.data() + hdlr_body + 16) == 0 &&
        read_be32u(data.data() + hdlr_body + 20) == 0;
    if (!has_valid_handler_layout) {
        set_error(context, "Apple MOV metadata hdlr does not own a supported mdta hierarchy.");
        return false;
    }
    if (!reject_apple_mov_shadow_hierarchy(
            context, data.data(), moov_start + moov.header_size, moov_end,
            meta_start, false, false, false, 0, "moov")) {
        return false;
    }

    const size_t keys_body = keys_start + keys.header_size;
    if (read_be32u(data.data() + keys_body) != 0) {
        set_error(context, "Apple MOV mdta keys FullBox version or flags are malformed.");
        return false;
    }
    const uint32_t key_count = read_be32u(data.data() + keys_body + 4);
    if (key_count == 0 || key_count > 1024) return false;
    size_t key_pos = keys_body + 8;
    uint32_t content_key_index = 0;
    std::vector<std::string_view> key_names;
    for (uint32_t index = 1; index <= key_count; ++index) {
        if (key_pos > keys_start + keys.size || keys_start + keys.size - key_pos < 8) return false;
        const uint32_t key_size = read_be32u(data.data() + key_pos);
        if (key_size < 8 || key_size > keys_start + keys.size - key_pos) return false;
        if (std::memcmp(data.data() + key_pos + 4, "mdta", 4) != 0) {
            set_error(context, "Apple MOV mdta keys contains a key with an unsupported namespace.");
            return false;
        }
        const std::string_view key_name(reinterpret_cast<const char*>(data.data() + key_pos + 8), key_size - 8);
        if (std::find(key_names.begin(), key_names.end(), key_name) != key_names.end()) {
            set_error(context, "Apple MOV mdta keys contains duplicate key names.");
            return false;
        }
        key_names.push_back(key_name);
        if (std::memcmp(data.data() + key_pos + 4, "mdta", 4) == 0 &&
            key_size - 8 == std::strlen("com.apple.quicktime.content.identifier") &&
            std::memcmp(data.data() + key_pos + 8, "com.apple.quicktime.content.identifier", key_size - 8) == 0) {
            if (content_key_index != 0) {
                set_error(context, "Apple MOV mdta keys contains duplicate content identifier keys.");
                return false;
            }
            content_key_index = index;
        }
        key_pos += key_size;
    }
    if (content_key_index == 0 || key_pos != keys_start + keys.size) { set_error(context, "Apple MOV content identifier key was not found."); return false; }

    p = ilst_start + ilst.header_size;
    const size_t ilst_end = ilst_start + ilst.size;
    uint32_t item_count_seen = 0;
    std::vector<uint32_t> item_indices;
    std::string found_id;
    while (p < ilst_end) {
        isobmff_box_header item{};
        if (!try_read_box_header(data.data(), p, ilst_end, item) || item.size < item.header_size + 8) { set_error(context, "Apple MOV ilst entry is malformed."); return false; }
        // ilst item type is the 32-bit mdta key index, not a FourCC.
        const uint32_t item_index = read_be32u(data.data() + p + 4);
        if (item_index == 0 || item_index > key_count ||
            std::find(item_indices.begin(), item_indices.end(), item_index) != item_indices.end()) {
            set_error(context, "Apple MOV ilst contains a duplicate or out-of-range key index.");
            return false;
        }
        item_indices.push_back(item_index);
        ++item_count_seen;
        if (item_index == content_key_index) {
            if (!found_id.empty()) {
                set_error(context, "Apple MOV ilst contains duplicate content identifier items.");
                return false;
            }
            const size_t data_pos = p + item.header_size;
            isobmff_box_header value_box{};
            if (!try_read_box_header(data.data(), data_pos, p + item.size, value_box) ||
                std::memcmp(data.data() + data_pos + 4, "data", 4) != 0 ||
                value_box.size < value_box.header_size + 8 ||
                data_pos + value_box.size != p + item.size) {
                set_error(context, "Apple MOV content identifier data box is malformed or shadowed.");
                return false;
            }
            // QuickTime `data` stores version/flags followed by the UTF-8
            // value type (1) and locale.  A different type is not an
            // equivalent ContentIdentifier representation.
            if (read_be32u(data.data() + data_pos + value_box.header_size) != 1) {
                set_error(context, "Apple MOV content identifier data value is not UTF-8.");
                return false;
            }
            const size_t value_start = data_pos + value_box.header_size + 8;
            const size_t value_end = data_pos + value_box.size;
            std::string_view value(reinterpret_cast<const char*>(data.data() + value_start), value_end - value_start);
            while (!value.empty() && value.back() == '\0') value.remove_suffix(1);
            if (!looks_like_uuid(value)) { set_error(context, "Apple MOV content identifier value is not a UUID."); return false; }
            found_id.assign(value);
        }
        p += item.size;
    }
    if (!found_id.empty()) {
        out = found_id;
        return true;
    }
    char diagnostic[160]{};
    snprintf(diagnostic, sizeof(diagnostic), "Apple MOV content identifier ilst value was not found (key=%u, items=%u).", content_key_index, item_count_seen);
    set_error(context, diagnostic);
    return false;
}

bool apple_image_has_tag(lpb_context* context, const std::vector<uint8_t>& data,
    lpb_image_container container, uint16_t tag) {
    if (container == LPB_IMAGE_CONTAINER_JPEG && data.size() >= 2 && data[0] == 0xFF && data[1] == 0xD8) {
        size_t p = 2;
        while (p + 2 <= data.size()) {
            if (data[p++] != 0xFF) return false;
            while (p < data.size() && data[p] == 0xFF) ++p;
            if (p >= data.size()) return false;
            const uint8_t marker = data[p++];
            if (marker == 0xDA || marker == 0xD9) break;
            if (marker == 0x00 || (marker >= 0xD0 && marker <= 0xD7)) continue;
            if (p + 2 > data.size()) return false;
            const size_t segment_length = (static_cast<size_t>(data[p]) << 8) | data[p + 1];
            if (segment_length < 2 || segment_length - 2 > data.size() - (p + 2)) return false;
            const size_t payload = p + 2;
            const size_t payload_size = segment_length - 2;
            if (marker == 0xE1 && payload_size >= 6 && std::memcmp(data.data() + payload, "Exif\0\0", 6) == 0) {
                if (lpb::protocols::apple::apple_makernote_has_tag(data.data(), payload + 6, payload + payload_size, tag)) {
                    return true;
                }
            }
            p = payload + payload_size;
        }
        return false;
    }
    if (container == LPB_IMAGE_CONTAINER_HEIC) {
        uint64_t offset = 0, length = 0;
        if (lpb_heif_locate_exif_item(context, data.data(), data.size(), &offset, &length) != LPB_RESULT_OK ||
            offset > data.size() || length > data.size() - static_cast<size_t>(offset)) return false;
        return lpb::protocols::apple::apple_makernote_has_tag(data.data(), static_cast<size_t>(offset),
            static_cast<size_t>(offset + length), tag);
    }
    return false;
}

std::optional<lpb_result> try_inspect_apple_dual_file(
    lpb_context* context,
    const std::vector<uint8_t>& primary_data,
    lpb_image_container img_cont,
    const std::vector<uint8_t>& sec_data,
    uint64_t secondary_size,
    lpb_video_container sec_vid_cont,
    lpb_source_media_facts* out_facts,
    std::vector<lpb_confirmed_residue>* out_residues) noexcept
{
    // 1. Check Apple Live Photo Dual-File
    std::string image_content_id;
    std::string video_content_id;
    bool image_has_conflict = false;
    const auto read_last_error = [&](lpb_context* ctx) -> std::string {
        if (!ctx) return {};
        std::scoped_lock lock(ctx->error_mutex);
        return ctx->last_error;
    };
    const bool image_id_ok = extract_apple_cid_from_image(context, primary_data, img_cont, image_content_id, image_has_conflict);
    const std::string image_identifier_diagnostic = image_id_ok ? std::string{} : read_last_error(context);
    if (image_has_conflict) {
        set_error(context, "Apple image contains conflicting ContentIdentifiers in MakerNote.");
        set_inspection_status(context, LPB_INSPECTION_FAILURE_AMBIGUOUS, LPB_INSPECTION_STAGE_PAIRING, LPB_CAPABILITY_APPLE);
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    const bool video_id_ok = extract_apple_cid_from_video(context, sec_data, video_content_id);
    const std::string video_identifier_diagnostic = video_id_ok ? std::string{} : read_last_error(context);

    if (image_id_ok && video_id_ok) {
        if (image_content_id.size()==video_content_id.size() && std::equal(image_content_id.begin(),image_content_id.end(),video_content_id.begin(),
            [](unsigned char a,unsigned char b){return std::tolower(a)==std::tolower(b);})) {
            if (img_cont == LPB_IMAGE_CONTAINER_JPEG) {
                lpb::media::target_primary_observation observed;std::string image_error;
                if(!lpb::media::observe_target_primary(primary_data,observed,image_error) ||
                   observed.container!=LPB_IMAGE_CONTAINER_JPEG || observed.has_video ||
                   lpb::media::target_primary_has_live_binding(observed)) {
                    set_error(context, image_error.empty()?"Apple primary JPEG asset graph is invalid or carries conflicting live ownership.":image_error.c_str());
                    set_inspection_status(context, LPB_INSPECTION_FAILURE_MALFORMED, LPB_INSPECTION_STAGE_CONTAINER, LPB_CAPABILITY_APPLE);
                    return LPB_RESULT_INVALID_ARGUMENT;
                }
                for(const auto& asset:observed.auxiliaries) {
                    bool added=false;
                    if(asset.semantic=="GainMap") {
                        added=publish_gainmap_auxiliary(out_facts,primary_data,LPB_IMAGE_CONTAINER_JPEG,asset.range);
                    } else {
                        const char* identity=asset.semantic=="MpfAuxiliaryImage"?"mpf-image:2":
                            asset.semantic=="MiCameraSubimage"?"micamera:xmpmeta:subimage":
                            asset.semantic=="MiCameraLensWatermark"?"micamera:xmpmeta:lenswatermark":
                            asset.semantic=="Original"?"auxiliary:original:0":nullptr;
                        if(identity)added=publish_auxiliary_item(out_facts,primary_data,LPB_IMAGE_CONTAINER_JPEG,
                            asset.range,LPB_AUX_REPRESENTATION_EMBEDDED,LPB_AUX_OWNER_PRIMARY,asset.selector_id,
                            asset.relationship.c_str(),asset.semantic.c_str(),identity,"primary:0",
                            asset.semantic=="MiCameraLensWatermark"?LPB_AUX_CODEC_COPY:LPB_AUX_CODEC_JPEG);
                    }
                    if(!added) {
                        set_error(context,"Apple JPEG auxiliary ownership cannot be published safely.");
                        set_inspection_status(context,LPB_INSPECTION_FAILURE_MALFORMED,LPB_INSPECTION_STAGE_CONTAINER,LPB_CAPABILITY_APPLE);
                        return LPB_RESULT_INVALID_ARGUMENT;
                    }
                }
                if(std::any_of(observed.auxiliaries.begin(),observed.auxiliaries.end(),[](const auto& a){return a.semantic=="MpfAuxiliaryImage";})) {
                    mpf_vendor_primary vendor;
                    if(observe_mpf_vendor_primary(primary_data,vendor) && vendor.metadata_length &&
                       !publish_preservation_carrier(out_facts,primary_data,LPB_PRESERVATION_CARRIER_CONTAINER_METADATA,
                          {vendor.metadata_offset,vendor.metadata_length},"primary-metadata:VLDMAGIC","CameraMetadata","primary:0","opaque-camera-metadata")) {
                        set_error(context,"Apple JPEG camera metadata carrier cannot be published safely.");
                        set_inspection_status(context,LPB_INSPECTION_FAILURE_MALFORMED,LPB_INSPECTION_STAGE_CONTAINER,LPB_CAPABILITY_APPLE);
                        return LPB_RESULT_INVALID_ARGUMENT;
                    }
                }
            } else if (img_cont == LPB_IMAGE_CONTAINER_HEIC) {
                if (!is_valid_heic_container(context, primary_data.data(), primary_data.size())) {
                    set_error(context, "Apple Live Photo primary HEIC image is structurally malformed.");
                    set_inspection_status(context, LPB_INSPECTION_FAILURE_MALFORMED, LPB_INSPECTION_STAGE_CONTAINER, LPB_CAPABILITY_APPLE);
                    return LPB_RESULT_INVALID_ARGUMENT;
                }
                if (!populate_heif_auxiliary(context, primary_data, out_facts, LPB_CAPABILITY_APPLE)) {
                    return LPB_RESULT_INVALID_ARGUMENT;
                }
                if (!bind_gainmap_from_heif_auxiliary(context, out_facts)) {
                    set_inspection_status(context, LPB_INSPECTION_FAILURE_AMBIGUOUS,
                        LPB_INSPECTION_STAGE_CONTAINER, LPB_CAPABILITY_APPLE);
                    return LPB_RESULT_INVALID_ARGUMENT;
                }
            } else {
                set_error(context, "Apple Live Photo primary image container is unsupported.");
                set_inspection_status(context, LPB_INSPECTION_FAILURE_UNSUPPORTED, LPB_INSPECTION_STAGE_CONTAINER, LPB_CAPABILITY_APPLE);
                return LPB_RESULT_INVALID_ARGUMENT;
            }

            if (sec_vid_cont == LPB_VIDEO_CONTAINER_MOV) {
                if (!is_valid_mov_container(sec_data.data(), sec_data.size())) {
                    set_error(context, "Apple Live Photo secondary MOV video is structurally malformed.");
                    set_inspection_status(context, LPB_INSPECTION_FAILURE_MALFORMED, LPB_INSPECTION_STAGE_CONTAINER, LPB_CAPABILITY_APPLE);
                    return LPB_RESULT_INVALID_ARGUMENT;
                }
            } else if (sec_vid_cont == LPB_VIDEO_CONTAINER_MP4) {
                if (!is_valid_isobmff_media_range(sec_data.data(), sec_data.size(), 0, sec_data.size())) {
                    set_error(context, "Apple Live Photo secondary MP4 video is structurally malformed.");
                    set_inspection_status(context, LPB_INSPECTION_FAILURE_MALFORMED, LPB_INSPECTION_STAGE_CONTAINER, LPB_CAPABILITY_APPLE);
                    return LPB_RESULT_INVALID_ARGUMENT;
                }
            } else {
                set_error(context, "Apple Live Photo secondary video container is unsupported.");
                set_inspection_status(context, LPB_INSPECTION_FAILURE_UNSUPPORTED, LPB_INSPECTION_STAGE_CONTAINER, LPB_CAPABILITY_APPLE);
                return LPB_RESULT_INVALID_ARGUMENT;
            }

            out_facts->protocol = LPB_SOURCE_PROTOCOL_APPLE_LIVE_PHOTO;
            out_facts->motion_video.is_present = 1;
            out_facts->motion_video.container = sec_vid_cont;
            out_facts->motion_video.file_range.offset = 0;
            out_facts->motion_video.file_range.length = secondary_size;
            out_facts->motion_video.source_index = 1;
            strncpy_s(out_facts->pairing_identifier, image_content_id.c_str(), _TRUNCATE);
            bool cover_present = false;
            int64_t cover_us = -1;
            if (!inspect_isobmff_still_image_time(sec_data, cover_present, cover_us)) {
                set_error(context, "Apple still-image-time is malformed or ambiguous.");
                set_inspection_status(context, LPB_INSPECTION_FAILURE_MALFORMED, LPB_INSPECTION_STAGE_PROTOCOL, LPB_CAPABILITY_APPLE);
                return LPB_RESULT_INVALID_ARGUMENT;
            }
            out_facts->timing.cover_timestamp_us = cover_present ? cover_us : -1;


            if (out_residues) {
                std::string fp_0011, fp_0017, fp_0025, fp_002b;
                if (!lpb::protocols::apple::apple_image_get_tag_fingerprint(context, primary_data, img_cont, 0x0011, fp_0011) || fp_0011.empty()) {
                    set_error(context, "Apple MakerNote ContentIdentifier fingerprint could not be verified.");
                    set_inspection_status(context, LPB_INSPECTION_FAILURE_MALFORMED, LPB_INSPECTION_STAGE_METADATA, LPB_CAPABILITY_APPLE);
                    return LPB_RESULT_INVALID_ARGUMENT;
                }
                add_residue(out_residues, "apple-img-makernote-0011", LPB_SOURCE_PROTOCOL_APPLE_LIVE_PHOTO,
                    LPB_ARTIFACT_PRIMARY_IMAGE, LPB_RESIDUE_EXIF_MAKERNOTE_TAG, "0x0011", "ContentIdentifier", fp_0011.c_str(),
                    LPB_COORD_STRUCTURED_SELECTOR, LPB_REMOVAL_REBUILD_CONTAINER, 1);
                if (apple_image_has_tag(context, primary_data, img_cont, 0x0017)) {
                    if (!lpb::protocols::apple::apple_image_get_tag_fingerprint(context, primary_data, img_cont, 0x0017, fp_0017) || fp_0017.empty()) {
                        set_error(context, "Apple MakerNote tag 0x0017 fingerprint could not be verified.");
                        set_inspection_status(context, LPB_INSPECTION_FAILURE_MALFORMED, LPB_INSPECTION_STAGE_METADATA, LPB_CAPABILITY_APPLE);
                        return LPB_RESULT_INVALID_ARGUMENT;
                    }
                    add_residue(out_residues, "apple-img-makernote-0017", LPB_SOURCE_PROTOCOL_APPLE_LIVE_PHOTO,
                        LPB_ARTIFACT_PRIMARY_IMAGE, LPB_RESIDUE_EXIF_MAKERNOTE_TAG, "0x0017", "LivePhotoEntry17", fp_0017.c_str(),
                        LPB_COORD_STRUCTURED_SELECTOR, LPB_REMOVAL_REBUILD_CONTAINER, 1);
                }
                if (apple_image_has_tag(context, primary_data, img_cont, 0x0025)) {
                    if (!lpb::protocols::apple::apple_image_get_tag_fingerprint(context, primary_data, img_cont, 0x0025, fp_0025) || fp_0025.empty()) {
                        set_error(context, "Apple MakerNote tag 0x0025 fingerprint could not be verified.");
                        set_inspection_status(context, LPB_INSPECTION_FAILURE_MALFORMED, LPB_INSPECTION_STAGE_METADATA, LPB_CAPABILITY_APPLE);
                        return LPB_RESULT_INVALID_ARGUMENT;
                    }
                    add_residue(out_residues, "apple-img-makernote-0025", LPB_SOURCE_PROTOCOL_APPLE_LIVE_PHOTO,
                        LPB_ARTIFACT_PRIMARY_IMAGE, LPB_RESIDUE_EXIF_MAKERNOTE_TAG, "0x0025", "LivePhotoEntry25", fp_0025.c_str(),
                        LPB_COORD_STRUCTURED_SELECTOR, LPB_REMOVAL_REBUILD_CONTAINER, 1);
                }
                if (apple_image_has_tag(context, primary_data, img_cont, 0x002b)) {
                    if (!lpb::protocols::apple::apple_image_get_tag_fingerprint(context, primary_data, img_cont, 0x002b, fp_002b) || fp_002b.empty()) {
                        set_error(context, "Apple MakerNote tag 0x002b fingerprint could not be verified.");
                        set_inspection_status(context, LPB_INSPECTION_FAILURE_MALFORMED, LPB_INSPECTION_STAGE_METADATA, LPB_CAPABILITY_APPLE);
                        return LPB_RESULT_INVALID_ARGUMENT;
                    }
                    add_residue(out_residues, "apple-img-makernote-002b", LPB_SOURCE_PROTOCOL_APPLE_LIVE_PHOTO,
                        LPB_ARTIFACT_PRIMARY_IMAGE, LPB_RESIDUE_EXIF_MAKERNOTE_TAG, "0x002b", "LivePhotoEntry2B", fp_002b.c_str(),
                        LPB_COORD_STRUCTURED_SELECTOR, LPB_REMOVAL_REBUILD_CONTAINER, 1);
                }
                std::vector<isobmff_metadata_key_track> track_keys;
                inspect_isobmff_metadata_keys(sec_data,track_keys);
                std::string fp_cid, fp_lp;
                if (lpb::containers::mp4_get_mdta_key_fingerprint(sec_data, "com.apple.quicktime.content.identifier", fp_cid)) {
                    add_residue(out_residues, "apple-vid-mdta-cid", LPB_SOURCE_PROTOCOL_APPLE_LIVE_PHOTO,
                        LPB_ARTIFACT_MOTION_VIDEO, LPB_RESIDUE_QUICKTIME_MDTA_KEY, "com.apple.quicktime.content.identifier", "ContentIdentifier", fp_cid.c_str());
                }
                if (lpb::containers::mp4_get_mdta_key_fingerprint(sec_data, "com.apple.quicktime.live-photo", fp_lp)) {
                    add_residue(out_residues, "apple-vid-mdta-livephoto", LPB_SOURCE_PROTOCOL_APPLE_LIVE_PHOTO,
                        LPB_ARTIFACT_MOTION_VIDEO, LPB_RESIDUE_QUICKTIME_MDTA_KEY, "com.apple.quicktime.live-photo", "LivePhotoKey", fp_lp.c_str());
                }
                if (has_isobmff_metadata_key(track_keys,"mdta", "com.apple.quicktime.live-photo-info")) {
                    std::string fp = lpb::crypto::compute_metadata_track_fingerprint("meta", "com.apple.quicktime.live-photo-info");
                    add_residue(out_residues, "apple-vid-track-livephoto-info", LPB_SOURCE_PROTOCOL_APPLE_LIVE_PHOTO,
                        LPB_ARTIFACT_MOTION_VIDEO, LPB_RESIDUE_QUICKTIME_METADATA_TRACK, "com.apple.quicktime.live-photo-info", "LivePhotoInfoTrack", fp.c_str());
                }
                if (has_isobmff_metadata_key(track_keys,"mdta", "com.apple.quicktime.still-image-time")) {
                    std::string fp = lpb::crypto::compute_metadata_track_fingerprint("meta", "com.apple.quicktime.still-image-time");
                    add_residue(out_residues, "apple-vid-track-still-image-time", LPB_SOURCE_PROTOCOL_APPLE_LIVE_PHOTO,
                        LPB_ARTIFACT_MOTION_VIDEO, LPB_RESIDUE_QUICKTIME_METADATA_TRACK, "com.apple.quicktime.still-image-time", "StillImageTimeTrack", fp.c_str());
                }
                if (has_isobmff_metadata_key(track_keys,"mdta", "com.apple.quicktime.live-photo-still-image-transform")) {
                    std::string fp = lpb::crypto::compute_metadata_track_fingerprint("meta", "com.apple.quicktime.live-photo-still-image-transform");
                    add_residue(out_residues, "apple-vid-track-transform", LPB_SOURCE_PROTOCOL_APPLE_LIVE_PHOTO,
                        LPB_ARTIFACT_MOTION_VIDEO, LPB_RESIDUE_QUICKTIME_METADATA_TRACK, "com.apple.quicktime.live-photo-still-image-transform", "StillImageTransformTrack", fp.c_str());
                }
                if (has_isobmff_metadata_key(track_keys,"mdta", "com.apple.quicktime.live-photo-still-image-transform-reference-dimensions")) {
                    std::string fp = lpb::crypto::compute_metadata_track_fingerprint("meta", "com.apple.quicktime.live-photo-still-image-transform-reference-dimensions");
                    add_residue(out_residues, "apple-vid-track-reference-dimensions", LPB_SOURCE_PROTOCOL_APPLE_LIVE_PHOTO,
                        LPB_ARTIFACT_MOTION_VIDEO, LPB_RESIDUE_QUICKTIME_METADATA_TRACK, "com.apple.quicktime.live-photo-still-image-transform-reference-dimensions", "TransformReferenceDimensionsTrack", fp.c_str());
                }
            }
            return LPB_RESULT_OK;
        } else {
            set_error(context, "Apple Live Photo dual-file pairing identifier mismatch.");
            set_inspection_status(context, LPB_INSPECTION_FAILURE_AMBIGUOUS, LPB_INSPECTION_STAGE_PAIRING, LPB_CAPABILITY_APPLE);
            return LPB_RESULT_INVALID_ARGUMENT;
        }
    }
    if (image_id_ok && !video_id_ok) {
        set_error(context, ("Apple Live Photo dual-file pairing mismatch: missing ContentIdentifier on secondary video. "+video_identifier_diagnostic).c_str());
        set_inspection_status(context, LPB_INSPECTION_FAILURE_AMBIGUOUS, LPB_INSPECTION_STAGE_PAIRING, LPB_CAPABILITY_APPLE);
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    if (!image_id_ok && video_id_ok) {
        set_error(context, ("Apple Live Photo dual-file pairing mismatch: missing ContentIdentifier on primary image. "+image_identifier_diagnostic).c_str());
        set_inspection_status(context, LPB_INSPECTION_FAILURE_AMBIGUOUS, LPB_INSPECTION_STAGE_PAIRING, LPB_CAPABILITY_APPLE);
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    return std::nullopt;
}

} // namespace inspector_detail

} // namespace lpb::media
