#pragma once
#include "media/target_primary_observation.h"
#include "media/jpeg_marker.h"
#include <algorithm>
#include <cstdint>
#include <cstring>

#include <limits>

#include <set>

#include <span>

#include <vector>

namespace lpb::media {
// Normalizes a unique, explicit IFD0 Orientation=0 (SHORT or LONG, count=1) in-place
// to standard upright SHORT 1 without shifting TIFF offsets, then re-verifies strictly.
// Any out-of-range orientation (>8), malformed TIFF, or thumbnail Orientation=0 fails closed.
inline bool normalize_unspecified_zero_exif_orientation(std::vector<uint8_t>& payload) {
    if (payload.empty()) return false;
    uint32_t orientation = 1;
    exif_observation exif{};
    jpeg_observation_failure failure{};
    if (!observe_exif(payload, orientation, exif, failure, true, true) || !exif.orientation_unspecified || orientation != 1)
        return false;
    std::vector<uint8_t> patched = payload;
    auto tiff = std::span<uint8_t>(patched).subspan(6);
    const bool be = exif.big_endian;
    const auto read = [&](size_t at, size_t size) -> uint32_t {
        uint32_t value{};
        for (size_t i = 0; i < size; ++i) value |= uint32_t(tiff[at + i]) << ((be ? size - i - 1 : i) * 8);
        return value;
    };
    const auto store = [&](size_t at, size_t size, uint32_t value) {
        for (size_t i = 0; i < size; ++i) tiff[at + i] = static_cast<uint8_t>(value >> ((be ? size - i - 1 : i) * 8));
    };
    if (exif.ifd0_offset > tiff.size() || tiff.size() - exif.ifd0_offset < 6) return false;
    const auto count = read(exif.ifd0_offset, 2);
    if (count > (tiff.size() - exif.ifd0_offset - 6) / 12) return false;
    size_t selected = SIZE_MAX;
    for (size_t i = 0; i < count; ++i) {
        const size_t at = exif.ifd0_offset + 2 + i * 12;
        if (read(at, 2) != 0x112) continue;
        const auto type = read(at + 2, 2);
        if (selected != SIZE_MAX || (type != 3 && type != 4) || read(at + 4, 4) != 1 ||
            read(at + 8, type == 3 ? 2U : 4U) != 0)
            return false;
        selected = at;
    }
    if (selected == SIZE_MAX) return false;
    store(selected + 2, 2, 3);
    store(selected + 8, 4, be ? 0x00010000u : 1u);
    uint32_t normalized = 0;
    exif_observation after{};
    if (!observe_exif(patched, normalized, after, failure, true, false) ||
        normalized != 1 || after.orientation_unspecified)
        return false;
    payload = std::move(patched);
    return true;
}

// Patches a unique, explicit IFD0 Orientation=0 to upright SHORT 1 in-place inside
// a JPEG's primary APP1 Exif segment without changing file length or any offsets.
inline bool normalize_unspecified_zero_jpeg_orientation(std::vector<uint8_t>& jpeg) {
    if (jpeg.size() < 4 || jpeg[0] != 0xFF || jpeg[1] != 0xD8) return false;
    lpb::memory_random_access reader{jpeg};
    uint64_t eoi_end = 0;
    size_t exif_offset = 0;
    size_t exif_length = 0;
    bool found = false;
    const bool walked = walk_jpeg_markers(reader.view(), eoi_end, [&](const jpeg_marker_range& marker) {
        if (marker.after_scan) return true;
        if (!found && marker.marker == 0xE1 && marker.length >= 14 &&
            marker.payload <= jpeg.size() && marker.length <= jpeg.size() - marker.payload &&
            std::memcmp(jpeg.data() + static_cast<size_t>(marker.payload), "Exif\0\0", 6) == 0) {
            exif_offset = static_cast<size_t>(marker.payload);
            exif_length = static_cast<size_t>(marker.length);
            found = true;
        }
        return true;
    });
    if (!walked || !found) return false;
    std::vector<uint8_t> exif_copy(
        jpeg.begin() + static_cast<ptrdiff_t>(exif_offset),
        jpeg.begin() + static_cast<ptrdiff_t>(exif_offset + exif_length));
    if (!normalize_unspecified_zero_exif_orientation(exif_copy) || exif_copy.size() != exif_length)
        return false;
    std::copy(exif_copy.begin(), exif_copy.end(), jpeg.begin() + static_cast<ptrdiff_t>(exif_offset));
    return true;
}

// Private typed TIFF/thumbnail mapper shared by bound image proof producers.
inline bool map_image_exif_orientation(std::vector<uint8_t>& payload,const target_primary_observation& facts,
    bool omit_thumbnail = false) {
    if(payload.empty())return facts.orientation==1;
    uint32_t orientation=1;exif_observation exif;jpeg_observation_failure failure{};
    if(!observe_exif(payload,orientation,exif,failure,true)) {
        if(!facts.jpeg.exif.orientation_unspecified||facts.orientation!=1)return false;
        std::vector<uint8_t> normalized=payload;
        if(!normalize_unspecified_zero_exif_orientation(normalized)||
           !observe_exif(normalized,orientation,exif,failure,true)||orientation!=1)
            return false;
        payload=std::move(normalized);
    }
    if(orientation!=facts.orientation)return false;
    auto tiff=std::span<uint8_t>(payload).subspan(6);const bool be=exif.big_endian;
    const auto read=[&](size_t at,size_t size)->uint32_t {
        uint32_t value{};for(size_t i=0;i<size;++i)value|=uint32_t(tiff[at+i])<<((be?size-i-1:i)*8);return value;
    };
    const auto store=[&](size_t at,size_t size,uint32_t value) {
        for(size_t i=0;i<size;++i)tiff[at+i]=static_cast<uint8_t>(value>>((be?size-i-1:i)*8));
    };
    // A thumbnail with an active inherited transform needs its own verified
    // physical mapping. Retaining its old orientation is not normalization.
    if(exif.ifd0_offset>tiff.size()||tiff.size()-exif.ifd0_offset<6)return false;
    const auto count=read(exif.ifd0_offset,2);
    if(count>(tiff.size()-exif.ifd0_offset-6)/12)return false;
    const auto thumbnail_link=exif.ifd0_offset+2+count*12;
    uint32_t thumbnail=read(thumbnail_link,4);
    if(omit_thumbnail&&thumbnail) { store(thumbnail_link,4,0); thumbnail=0; }
    if(orientation!=1&&thumbnail)return false;
    for(unsigned depth=0;thumbnail;++depth) {
        if(depth>=31||thumbnail>tiff.size()||tiff.size()-thumbnail<6)return false;
        const auto n=read(thumbnail,2);if(n>(tiff.size()-thumbnail-6)/12)return false;
        uint32_t jpeg_offset{},jpeg_length{};
        for(size_t i=0;i<n;++i) {
            const size_t at=thumbnail+2+i*12;const auto tag=read(at,2);
            if(tag!=0x112&&tag!=0x201&&tag!=0x202)continue;
            const auto type=read(at+2,2);
            if(read(at+4,4)!=1||(tag==0x112?type!=3:type!=4))return false;
            const auto value=read(at+8,type==3?2:4);
            if(tag==0x112&&value!=1)return false;
            if(tag==0x201)jpeg_offset=value;if(tag==0x202)jpeg_length=value;
        }
        if(bool(jpeg_offset)!=bool(jpeg_length))return false;
        if(jpeg_length) {
            if(jpeg_offset>tiff.size()||jpeg_length>tiff.size()-jpeg_offset)return false;
            const auto data=std::span<const uint8_t>(tiff).subspan(jpeg_offset,jpeg_length);
            lpb::memory_random_access memory{data};jpeg_observation thumb;jpeg_observation_failure why{};uint64_t bad{};
            if(!observe_jpeg(memory.view(),thumb,why,bad,{true,false,false,false})||thumb.orientation!=1||
                !thumb.exif_payload.empty()||thumb.metadata_after_scan||thumb.eoi_end>data.size()||
                !std::all_of(data.begin()+static_cast<size_t>(thumb.eoi_end),data.end(),[](uint8_t value){return value==0;}))return false;
            std::string normalized;xmp_observation_failure xml_failure{};
            if(!rewrite_neutral_image_xmp(thumb.xmp,"image/jpeg","image/jpeg",1,thumb.width,thumb.height,normalized,xml_failure)||normalized!=thumb.xmp)return false;
        }
        thumbnail=read(thumbnail+2+n*12,4);
    }
    if(orientation==1)return true;
    const uint32_t out_width=orientation>=5?facts.height:facts.width,out_height=orientation>=5?facts.width:facts.height;
    bool found_orientation=false;
    const auto map_ifd=[&](uint32_t offset,bool root) {
        if(!offset||offset>tiff.size()||tiff.size()-offset<6)return false;
        const auto n=read(offset,2);if(n>(tiff.size()-offset-6)/12)return false;
        std::set<uint32_t> tags;
        for(size_t i=0;i<n;++i) {
            const size_t at=offset+2+i*12;const auto tag=read(at,2);
            if(!tags.insert(tag).second)return false;
            // SubjectArea/SubjectLocation are coordinates, not passive strings.
            // Do not retain stale active coordinates after rotating the raster.
            if(!root&&(tag==0x9214||tag==0xa214))return false;
            const bool orient=root&&tag==0x112;
            const bool horizontal=root?tag==0x100:tag==0xa002,vertical=root?tag==0x101:tag==0xa003;
            if(!orient&&!horizontal&&!vertical)continue;
            const auto type=read(at+2,2),elements=read(at+4,4);
            if(elements!=1||(type!=3&&type!=4)||(orient&&type!=3))return false;
            const size_t size=type==3?2U:4U;const auto old=read(at+8,size);
            const uint32_t expected=orient?orientation:horizontal?facts.width:facts.height;
            const uint32_t value=orient?1:horizontal?out_width:out_height;
            if(old!=expected&&!(old==0&&!orient))return false;
            if(old)store(at+8,size,value);if(orient)found_orientation=true;
        }
        return true;
    };
    if(!map_ifd(exif.ifd0_offset,true)||!found_orientation)return false;
    if(exif.exif_ifd_offset) {
        const auto offset=exif.exif_ifd_offset;
        if(offset<tiff.size()&&tiff.size()-offset>=6) {
            const auto n=read(offset,2);
            if(n>(tiff.size()-offset-6)/12)return false;
            const uint64_t root_end=uint64_t(exif.ifd0_offset)+6+uint64_t(count)*12,other_end=uint64_t(offset)+6+uint64_t(n)*12;
            if(offset<root_end&&exif.ifd0_offset<other_end)return false;
        }
        if(!map_ifd(offset,false))return false;
    }
    uint32_t normalized = 1; exif_observation after;
    return observe_exif(payload,normalized,after,failure,true)&&normalized==1;
}

// Best-effort orientation mapper used after exact and thumbnail-preserving
// mapping fail. Preserves all non-geometry EXIF (DateTimeOriginal, GPS,
// camera, lens, exposure, MakerNote) by omitting incompatible IFD1 thumbnails,
// removing only stale pre-rotation SubjectArea/SubjectLocation (0x9214/0xA214)
// entries in-place without shifting TIFF offsets, normalizing orientation=0 or
// rotated dimensions, and trimming unreachable trailing IFD1 bytes if needed
// for JPEG APP1 size limits. Fails closed rather than wiping EXIF if invalid.
inline bool map_image_exif_orientation_best_effort(std::vector<uint8_t>& payload,
    const target_primary_observation& facts, size_t max_size = SIZE_MAX,
    bool allow_divergent_orientation = false) {
    if (payload.empty()) return true;
    uint32_t orientation = 1;
    exif_observation exif{};
    jpeg_observation_failure failure{};
    if (!observe_exif(payload, orientation, exif, failure, true, true)) return false;
    if (!allow_divergent_orientation && !exif.orientation_unspecified &&
        facts.orientation >= 1 && facts.orientation <= 8 &&
        orientation != facts.orientation) return false;
    const uint32_t effective_orientation = (allow_divergent_orientation && facts.orientation >= 1 && facts.orientation <= 8)
        ? facts.orientation
        : (exif.orientation_unspecified ? 1U : orientation);
    const bool needs_exif_update = effective_orientation != 1 || orientation != 1 || exif.orientation_unspecified;
    auto tiff = std::span<uint8_t>(payload).subspan(6);
    const bool be = exif.big_endian;
    const auto read = [&](size_t at, size_t size) -> uint32_t {
        uint32_t value{};
        for (size_t i = 0; i < size; ++i)
            value |= uint32_t(tiff[at + i]) << ((be ? size - i - 1 : i) * 8);
        return value;
    };
    const auto store = [&](size_t at, size_t size, uint32_t value) {
        for (size_t i = 0; i < size; ++i)
            tiff[at + i] = static_cast<uint8_t>(value >> ((be ? size - i - 1 : i) * 8));
    };
    if (exif.ifd0_offset > tiff.size() || tiff.size() - exif.ifd0_offset < 6) return false;
    const auto ifd0_count = read(exif.ifd0_offset, 2);
    if (ifd0_count > (tiff.size() - exif.ifd0_offset - 6) / 12) return false;
    const size_t thumbnail_link = exif.ifd0_offset + 2 + size_t(ifd0_count) * 12;
    const bool had_thumbnail = read(thumbnail_link, 4) != 0;
    if (had_thumbnail) {
        // Best-effort fallback runs only after strict IFD1 validation failed;
        // unconditionally unlink IFD1 so rotated or corrupt thumbnails can
        // never be carried verbatim into the published output.
        store(thumbnail_link, 4, 0);
    }

    const uint32_t out_width = effective_orientation >= 5 ? facts.height : facts.width;
    const uint32_t out_height = effective_orientation >= 5 ? facts.width : facts.height;

    if (needs_exif_update) {
        for (size_t i = 0; i < ifd0_count; ++i) {
            const size_t at = exif.ifd0_offset + 2 + i * 12;
            const auto tag = read(at, 2);
            const auto type = read(at + 2, 2);
            const auto elements = read(at + 4, 4);
            if (tag == 0x112) {
                if (elements != 1 || (type != 3 && type != 4)) return false;
                store(at + 8, type == 3 ? 2U : 4U, 1);
            } else if ((effective_orientation != 1 || allow_divergent_orientation) && (tag == 0x100 || tag == 0x101) &&
                elements == 1 && (type == 3 || type == 4)) {
                const uint32_t target_dim = (tag == 0x100) ? out_width : out_height;
                if (target_dim > 0) {
                    const size_t sz = type == 3 ? 2U : 4U;
                    if (sz == 2U && target_dim > 0xFFFFU) return false;
                    store(at + 8, sz, target_dim);
                }
            }
        }
    }

    if ((effective_orientation != 1 || (allow_divergent_orientation && orientation != 1)) && exif.exif_ifd_offset != 0) {
        const size_t offset = exif.exif_ifd_offset;
        if (offset > tiff.size() || tiff.size() - offset < 6) return false;
        const auto n = read(offset, 2);
        if (n > (tiff.size() - offset - 6) / 12) return false;
        const uint64_t root_end = uint64_t(exif.ifd0_offset) + 6 + uint64_t(ifd0_count) * 12;
        const uint64_t other_end = uint64_t(offset) + 6 + uint64_t(n) * 12;
        if (offset < root_end && exif.ifd0_offset < other_end) return false;

        std::vector<uint8_t> kept_entries;
        kept_entries.reserve(size_t(n) * 12);
        uint32_t kept_count = 0;
        for (size_t i = 0; i < n; ++i) {
            const size_t at = offset + 2 + i * 12;
            const auto tag = read(at, 2);
            if (tag == 0x9214 || tag == 0xA214) {
                continue; // Drop obsolete pre-rotation SubjectArea / SubjectLocation coordinates only.
            }
            const auto type = read(at + 2, 2);
            const auto elements = read(at + 4, 4);
            if ((tag == 0xA002 || tag == 0xA003) && elements == 1 && (type == 3 || type == 4)) {
                const uint32_t target_dim = (tag == 0xA002) ? out_width : out_height;
                if (target_dim > 0) {
                    const size_t sz = type == 3 ? 2U : 4U;
                    if (sz == 2U && target_dim > 0xFFFFU) return false;
                    store(at + 8, sz, target_dim);
                }
            }
            kept_entries.insert(kept_entries.end(), tiff.begin() + at, tiff.begin() + at + 12);
            ++kept_count;
        }
        if (kept_count != n) {
            const uint32_t next_exif_ifd = read(offset + 2 + size_t(n) * 12, 4);
            store(offset, 2, kept_count);
            if (!kept_entries.empty()) {
                std::copy(kept_entries.begin(), kept_entries.end(), tiff.begin() + offset + 2);
            }
            const size_t new_next_pos = offset + 2 + size_t(kept_count) * 12;
            store(new_next_pos, 4, next_exif_ifd);
            const size_t old_end = offset + 6 + size_t(n) * 12;
            std::fill(tiff.begin() + new_next_pos + 4, tiff.begin() + old_end, uint8_t{0});
        }
    }

    if (had_thumbnail || payload.size() > max_size) {
        uint32_t check_ori = 1;
        exif_observation no_thumb{};
        if (observe_exif(payload, check_ori, no_thumb, failure, true)) {
            uint64_t max_end = 8;
            for (const auto& range : no_thumb.occupied_tiff_ranges) {
                if (range.second > max_end) max_end = range.second;
            }
            const uint64_t trimmed = 6 + max_end;
            if (trimmed < payload.size() && trimmed <= max_size) {
                payload.resize(static_cast<size_t>(trimmed));
            }
        }
    }

    uint32_t normalized = 1;
    exif_observation after{};
    return payload.size() <= max_size &&
        observe_exif(payload, normalized, after, failure, true) &&
        normalized == 1;
}

inline bool standalone_jpeg_codestream(std::span<const uint8_t> bytes) noexcept {
    if (bytes.size() < 4 || bytes[0] != 0xFF || bytes[1] != 0xD8) return false;
    size_t cursor = 2;
    bool saw_scan = false;
    while (cursor < bytes.size()) {
        if (bytes[cursor] != 0xFF) return false;
        while (cursor < bytes.size() && bytes[cursor] == 0xFF) ++cursor;
        if (cursor >= bytes.size()) return false;
        const uint8_t marker = bytes[cursor++];
        if (marker == 0xD9) return !saw_scan && cursor == bytes.size();
        if (marker == 0x00 || marker == 0xD8 || (marker >= 0xD0 && marker <= 0xD7) || marker == 0x01)
            return false;
        if (cursor + 2 > bytes.size()) return false;
        const size_t segment_length = (static_cast<size_t>(bytes[cursor]) << 8) | bytes[cursor + 1];
        if (segment_length < 2 || segment_length > bytes.size() - cursor) return false;
        cursor += segment_length;
        if (marker != 0xDA) continue;
        if (saw_scan) return false;
        saw_scan = true;
        while (cursor + 1 < bytes.size()) {
            if (bytes[cursor] != 0xFF) { ++cursor; continue; }
            size_t marker_start = cursor++;
            while (cursor < bytes.size() && bytes[cursor] == 0xFF) ++cursor;
            if (cursor >= bytes.size()) return false;
            const uint8_t scan_marker = bytes[cursor++];
            if (scan_marker == 0x00 || (scan_marker >= 0xD0 && scan_marker <= 0xD7)) continue;
            if (scan_marker == 0xD9) return cursor == bytes.size();
            static_cast<void>(marker_start);
            return false;
        }
        return false;
    }
    return false;
}

inline bool insert_exact_exif(std::span<const uint8_t> jpeg, std::span<const uint8_t> payload,
    std::vector<uint8_t>& output, uint32_t expected_orientation = 1) {
    if (payload.empty()) { output.assign(jpeg.begin(), jpeg.end()); return true; }
    if (!standalone_jpeg_codestream(jpeg) || payload.size() > 65533U) return false;
    uint32_t orientation = 1;
    exif_observation observed;
    jpeg_observation_failure failure{};
    if (!observe_exif(payload, orientation, observed, failure, true) || orientation != expected_orientation) return false;
    output.assign(jpeg.begin(), jpeg.begin() + 2);
    const auto length = static_cast<uint16_t>(payload.size() + 2U);
    output.insert(output.end(), { 0xff, 0xe1, static_cast<uint8_t>(length >> 8), static_cast<uint8_t>(length) });
    output.insert(output.end(), payload.begin(), payload.end());
    output.insert(output.end(), jpeg.begin() + 2, jpeg.end());
    return standalone_jpeg_codestream(output);
}
}
