#pragma once

#include "metadata/exif.h"

#include <algorithm>
#include <array>
#include <cstring>
#include <span>
#include <vector>

namespace lpb::media::photo_tags {

// ABI records: directory, tag, TIFF type, reserved (u16), count (u32), value.
// All numeric components use little endian. Type 0 with count 0 removes a tag.
struct tag_value {
    uint16_t directory{}, tag{}, type{};
    uint32_t count{};
    std::vector<uint8_t> value;
};

inline constexpr size_t max_wire = 64 * 1024;
inline constexpr uint16_t gps_ifd_wipe_tag = 0xFFFFU;
inline constexpr std::array<uint16_t, 3> pointers{0, 0x8769, 0x8825};

inline bool supported(uint16_t directory, uint16_t tag)
{
    switch (directory) {
    case 0:
        switch (tag) {
        case 0x010d: case 0x010e: case 0x010f: case 0x0110: case 0x0112:
        case 0x0131: case 0x0132: case 0x013b: case 0x013c: case 0x9c9b: case 0x9c9c: case 0x9c9e: return true;
        default: return false;
        }
    case 1:
        switch (tag) {
        case 0x829a: case 0x829d: case 0x8827: case 0x9003: case 0x9004: case 0x9011:
        case 0x9204: case 0x9207: case 0x9209: case 0x920a:
        case 0xa403: case 0xa405: case 0xa433: case 0xa434: case 0xa436: case 0xa437: return true;
        default: return false;
        }
    case 2: return tag >= 1 && tag <= 6;
    default: return false;
    }
}

inline size_t tiff_any_value_size(uint16_t type, uint32_t count)
{
    size_t unit = 0U;
    switch (type) {
    case 1: case 2: case 6: case 7: case 129: unit = 1U; break;
    case 3: case 8: unit = 2U; break;
    case 4: case 9: case 11: unit = 4U; break;
    case 5: case 10: case 12: unit = 8U; break;
    default: return 0U;
    }
    if (count > (static_cast<size_t>(UINT32_MAX) / unit)) return 0U;
    return unit * static_cast<size_t>(count);
}

inline size_t component_size(uint16_t type)
{
    switch (type) {
    case 1: case 2: case 7: case 129: return 1;
    case 3: return 2;
    case 4: case 5: case 9: case 10: return 4;
    default: return 0;
    }
}

inline size_t value_size(uint16_t type, uint32_t count)
{
    if (count > max_wire) return 0;
    return component_size(type) * count * (type == 5 || type == 10 ? 2u : 1u);
}

inline uint32_t number(std::span<const uint8_t> in, size_t offset, size_t width, bool big)
{
    uint32_t value = 0;
    for (size_t i = 0; i < width; ++i)
        value = (value << 8) | in[offset + (big ? i : width - i - 1)];
    return value;
}

inline void put(std::span<uint8_t> out, size_t offset, size_t width, uint32_t value, bool big)
{
    for (size_t i = 0; i < width; ++i) {
        out[offset + (big ? width - i - 1 : i)] = static_cast<uint8_t>(value);
        value >>= 8;
    }
}

inline void convert_endian(std::span<uint8_t> bytes, uint16_t type, bool big)
{
    const auto width = component_size(type);
    if (big && width > 1)
        for (size_t i = 0; i < bytes.size(); i += width)
            std::reverse(bytes.begin() + i, bytes.begin() + i + width);
}

inline bool directories(std::span<const uint8_t> tiff, std::array<tiff_ifd, 3>& ifds, bool& big)
{
    if (tiff.size() < 14 || tiff[0] != tiff[1] || (tiff[0] != 'I' && tiff[0] != 'M')) return false;
    big = tiff[0] == 'M';
    if (number(tiff, 2, 2, big) != 42) return false;
    const auto root = number(tiff, 4, 4, big);
    if (root < 8 || !parse_ifd(tiff.data(), tiff.size(), 0, root, big, &ifds[0])) return false;
    for (const auto& entry : ifds[0].entries) {
        for (size_t i = 1; i < pointers.size(); ++i) {
            if (entry.tag != pointers[i]) continue;
            if (entry.type != 4 || entry.count != 1 || ifds[i].absolute_pos ||
                entry.value_offset < 8 || entry.value_offset == root ||
                !parse_ifd(tiff.data(), tiff.size(), 0, entry.value_offset, big, &ifds[i]))
                return false;
        }
    }
    return !ifds[1].absolute_pos || ifds[1].absolute_pos != ifds[2].absolute_pos;
}

inline bool snapshot(std::span<const uint8_t> tiff, std::vector<uint8_t>& wire)
{
    std::array<tiff_ifd, 3> ifds{};
    bool big{};
    if (!directories(tiff, ifds, big)) return false;
    for (uint16_t i = 0; i < ifds.size(); ++i) {
        for (const auto& entry : ifds[i].entries) {
            if (!supported(i, entry.tag)) continue;
            const auto size = value_size(entry.type, entry.count);
            const auto offset = size <= 4 ? entry.absolute_pos + 8 : entry.value_offset;
            if (!size || offset > tiff.size() || size > tiff.size() - offset ||
                wire.size() + 12 + size > max_wire) continue;
            const auto start = wire.size();
            wire.resize(start + 12 + size);
            auto record = std::span(wire).subspan(start);
            put(record, 0, 2, i, false);
            put(record, 2, 2, entry.tag, false);
            put(record, 4, 2, entry.type, false);
            put(record, 8, 4, entry.count, false);
            std::memcpy(record.data() + 12, tiff.data() + offset, size);
            convert_endian(record.subspan(12), entry.type, big);
        }
    }
    return true;
}

inline bool read_patch(std::span<const uint8_t> wire, std::vector<tag_value>& patch)
{
    if (wire.empty() || wire.size() > max_wire) return false;
    while (!wire.empty()) {
        if (wire.size() < 12) return false;
        tag_value tag{};
        tag.directory = static_cast<uint16_t>(number(wire, 0, 2, false));
        tag.tag = static_cast<uint16_t>(number(wire, 2, 2, false));
        tag.type = static_cast<uint16_t>(number(wire, 4, 2, false));
        tag.count = number(wire, 8, 4, false);
        const auto size = value_size(tag.type, tag.count);
        const bool is_gps_wipe = (tag.directory == 2 && tag.tag == gps_ifd_wipe_tag && tag.type == 0 && tag.count == 0);
        if ((!is_gps_wipe && !supported(tag.directory, tag.tag)) || (tag.directory == 0 && tag.tag == 0x0112) ||
            size > wire.size() - 12 || (!size && (tag.type || tag.count)) ||
            std::any_of(patch.begin(), patch.end(), [&](const auto& prev) {
                return prev.directory == tag.directory && prev.tag == tag.tag;
            })) return false;
        tag.value.assign(wire.begin() + 12, wire.begin() + 12 + size);
        patch.push_back(std::move(tag));
        wire = wire.subspan(12 + size);
    }
    return true;
}

inline bool rewrite(std::vector<uint8_t>& tiff, const std::vector<tag_value>& patch)
{
    if (tiff.empty()) tiff = {'I','I',42,0,8,0,0,0,0,0,0,0,0,0};
    std::array<tiff_ifd, 3> ifds{};
    bool big{};
    if (!directories(tiff, ifds, big)) return false;

    const bool wipe_gps_ifd = std::any_of(patch.begin(), patch.end(), [](const auto& change) {
        return change.directory == 2 && change.tag == gps_ifd_wipe_tag && change.type == 0 && change.count == 0;
    });
    const auto is_edited = [&](uint16_t directory, uint16_t tag) {
        if (directory == 2 && wipe_gps_ifd) return true;
        return std::any_of(patch.begin(), patch.end(), [&](const auto& change) {
            return change.directory == directory && change.tag == tag;
        });
    };

    // Compute a safe compaction boundary (pinned_end) so repeated metadata edits
    // never bloat the TIFF payload unboundedly while leaving MakerNote (0x927C),
    // InteropIFD (0xA005), IFD1 thumbnails, and all unknown/non-supported tags at
    // their exact original byte offsets.
    struct byte_span { size_t start; size_t end; };
    std::vector<byte_span> kept_spans;
    size_t pinned_end = 8U;
    bool pin_all = false;

    const auto pin_range = [&](size_t off, size_t len) {
        if (off > tiff.size() || len > tiff.size() - off) {
            pin_all = true;
            return;
        }
        pinned_end = std::max(pinned_end, off + len);
    };

    const auto pin_ifd_chain = [&](uint32_t start_off, int max_hops) {
        uint32_t cur = start_off;
        std::vector<uint32_t> visited;
        for (int hop = 0; cur != 0U && hop < max_hops; ++hop) {
            if (cur < 8U || std::find(visited.begin(), visited.end(), cur) != visited.end()) {
                pin_all = true;
                return;
            }
            visited.push_back(cur);
            tiff_ifd sub{};
            if (!parse_ifd(tiff.data(), tiff.size(), 0, cur, big, &sub)) {
                pin_all = true;
                return;
            }
            const size_t table_len = 6U + sub.entries.size() * 12U;
            pin_range(cur, table_len);
            kept_spans.push_back({cur, std::min(tiff.size(), static_cast<size_t>(cur) + table_len)});

            uint32_t thumb_off = 0U, thumb_len = 0U;
            for (const auto& e : sub.entries) {
                if (e.tag == 0x0201U && e.count == 1U && (e.type == 3U || e.type == 4U))
                    thumb_off = e.value_offset;
                else if (e.tag == 0x0202U && e.count == 1U && (e.type == 3U || e.type == 4U))
                    thumb_len = e.value_offset;
                else if (e.tag == 0x0111U || e.tag == 0x0144U || e.tag == 0x014AU)
                    pin_all = true;

                const size_t sz = tiff_any_value_size(e.type, e.count);
                if (sz == 0U && e.count > 0U) {
                    pin_all = true;
                } else if (sz > 4U) {
                    pin_range(e.value_offset, sz);
                    if (e.value_offset <= tiff.size() && sz <= tiff.size() - e.value_offset)
                        kept_spans.push_back({e.value_offset, e.value_offset + sz});
                }
            }
            if (thumb_off != 0U) {
                if (thumb_len != 0U) {
                    pin_range(thumb_off, thumb_len);
                    if (thumb_off <= tiff.size() && thumb_len <= tiff.size() - thumb_off)
                        kept_spans.push_back({thumb_off, thumb_off + thumb_len});
                } else {
                    pin_all = true;
                }
            }
            cur = sub.next_ifd_offset;
        }
        if (cur != 0U) pin_all = true;
    };

    if (ifds[0].next_ifd_offset != 0U)
        pin_ifd_chain(ifds[0].next_ifd_offset, 8);

    for (uint16_t dir = 0; dir < 3; ++dir) {
        if (!ifds[dir].absolute_pos) continue;
        for (const auto& entry : ifds[dir].entries) {
            if (dir == 0 && (entry.tag == pointers[1] || entry.tag == pointers[2])) continue;
            if (is_edited(dir, entry.tag)) continue;

            if (dir == 0 && (entry.tag == 0x014AU || entry.tag == 0x0111U || entry.tag == 0x0144U || entry.tag == 0x0201U))
                pin_all = true;
            if (dir == 1 && entry.tag == 0xA005U) {
                if (entry.type == 4U && entry.count == 1U && entry.value_offset >= 8U)
                    pin_ifd_chain(entry.value_offset, 1);
                else
                    pin_all = true;
            }

            const size_t sz = tiff_any_value_size(entry.type, entry.count);
            if (sz == 0U && entry.count > 0U) {
                pin_all = true;
            } else if (sz > 4U) {
                if (entry.value_offset < 8U || entry.value_offset > tiff.size() || sz > tiff.size() - entry.value_offset) {
                    pin_all = true;
                } else {
                    kept_spans.push_back({entry.value_offset, entry.value_offset + sz});
                    if (!supported(dir, entry.tag))
                        pin_range(entry.value_offset, sz);
                }
            }
        }
    }

    if (pin_all) pinned_end = tiff.size();

    std::array<bool, 3> rewrite_dir{true, false, false};
    for (uint16_t dir = 1; dir < 3; ++dir) {
        const bool patched = (dir == 2 && wipe_gps_ifd) ||
            std::any_of(patch.begin(), patch.end(), [&](const auto& tag) { return tag.directory == dir; });
        if (patched) {
            rewrite_dir[dir] = true;
            continue;
        }
        if (!ifds[dir].absolute_pos) continue;
        const size_t table_end = ifds[dir].absolute_pos + 6U + ifds[dir].entries.size() * 12U;
        if (table_end > pinned_end) {
            rewrite_dir[dir] = true;
            continue;
        }
        for (const auto& entry : ifds[dir].entries) {
            const size_t sz = tiff_any_value_size(entry.type, entry.count);
            if (sz > 4U && entry.value_offset + sz > pinned_end) {
                rewrite_dir[dir] = true;
                break;
            }
        }
        if (!rewrite_dir[dir]) {
            kept_spans.push_back({ifds[dir].absolute_pos, table_end});
        }
    }

    // Preserve any kept supported external values that sit past pinned_end before truncating.
    struct preserved_row {
        std::array<uint8_t, 12> raw{};
        std::vector<uint8_t> relocated_data;
    };
    std::array<std::vector<preserved_row>, 3> preserved_rows;
    for (uint16_t dir = 0; dir < 3; ++dir) {
        if (!rewrite_dir[dir] || !ifds[dir].absolute_pos) continue;
        if (dir == 2 && wipe_gps_ifd) continue;
        for (const auto& entry : ifds[dir].entries) {
            if (is_edited(dir, entry.tag)) continue;
            if (dir == 0 && (entry.tag == pointers[1] || entry.tag == pointers[2])) continue;
            preserved_row row{};
            std::memcpy(row.raw.data(), tiff.data() + entry.absolute_pos, 12U);
            const size_t sz = tiff_any_value_size(entry.type, entry.count);
            if (sz > 4U && entry.value_offset >= 8U && entry.value_offset <= tiff.size() &&
                sz <= tiff.size() - entry.value_offset && entry.value_offset + sz > pinned_end) {
                row.relocated_data.assign(
                    tiff.begin() + static_cast<ptrdiff_t>(entry.value_offset),
                    tiff.begin() + static_cast<ptrdiff_t>(entry.value_offset + sz));
            }
            preserved_rows[dir].push_back(std::move(row));
        }
    }

    // Zero removed/wiped external payloads (and old GPS IFD table on wipe) below pinned_end
    // when they do not overlap any kept span, so stripped GPS/PII leaves no residual bytes.
    const auto overlaps_kept = [&](size_t start, size_t end) noexcept {
        for (const auto& s : kept_spans) {
            if (start < s.end && s.start < end) return true;
        }
        return false;
    };
    for (uint16_t dir = 0; dir < 3; ++dir) {
        if (!ifds[dir].absolute_pos) continue;
        for (const auto& entry : ifds[dir].entries) {
            if (!is_edited(dir, entry.tag)) continue;
            const size_t sz = tiff_any_value_size(entry.type, entry.count);
            if (sz > 4U && entry.value_offset >= 8U && entry.value_offset <= pinned_end &&
                sz <= pinned_end - entry.value_offset && !overlaps_kept(entry.value_offset, entry.value_offset + sz)) {
                std::fill_n(tiff.data() + entry.value_offset, sz, uint8_t{0});
            }
        }
        if (dir == 2 && wipe_gps_ifd) {
            const size_t gps_start = ifds[2].absolute_pos;
            const size_t gps_len = 6U + ifds[2].entries.size() * 12U;
            if (gps_start >= 8U && gps_start <= pinned_end && gps_len <= pinned_end - gps_start &&
                !overlaps_kept(gps_start, gps_start + gps_len)) {
                std::fill_n(tiff.data() + gps_start, gps_len, uint8_t{0});
            }
        }
    }

    tiff.resize(pinned_end);

    std::array<uint32_t, 3> starts{
        static_cast<uint32_t>(ifds[0].absolute_pos), static_cast<uint32_t>(ifds[1].absolute_pos),
        static_cast<uint32_t>(ifds[2].absolute_pos)};

    for (int directory = 2; directory >= 0; --directory) {
        if (!rewrite_dir[directory]) continue;
        const auto& ifd = ifds[directory];
        std::vector<std::array<uint8_t, 12>> rows;
        for (auto& kept : preserved_rows[directory]) {
            if (!kept.relocated_data.empty()) {
                if (tiff.size() % 2) tiff.push_back(0);
                if (tiff.size() > UINT32_MAX - kept.relocated_data.size()) return false;
                put(kept.raw, 8, 4, static_cast<uint32_t>(tiff.size()), big);
                tiff.insert(tiff.end(), kept.relocated_data.begin(), kept.relocated_data.end());
            }
            rows.push_back(kept.raw);
        }
        const auto append_value = [&](const tag_value& tag) -> bool {
            auto data = tag.value;
            convert_endian(data, tag.type, big);
            auto& row = rows.emplace_back();
            put(row, 0, 2, tag.tag, big);
            put(row, 2, 2, tag.type, big);
            put(row, 4, 4, tag.count, big);
            if (data.size() <= 4) {
                std::memcpy(row.data() + 8, data.data(), data.size());
            } else {
                if (tiff.size() % 2) tiff.push_back(0);
                if (tiff.size() > UINT32_MAX - data.size()) return false;
                put(row, 8, 4, static_cast<uint32_t>(tiff.size()), big);
                tiff.insert(tiff.end(), data.begin(), data.end());
            }
            return true;
        };
        for (const auto& tag : patch) {
            if (tag.directory == directory && tag.type) {
                if (!append_value(tag)) return false;
            }
        }
        if (directory == 0) {
            for (size_t i = 1; i < starts.size(); ++i) {
                if (!starts[i]) continue;
                tag_value pointer{0, pointers[i], 4, 1, std::vector<uint8_t>(4)};
                put(pointer.value, 0, 4, starts[i], false);
                if (!append_value(pointer)) return false;
            }
        }
        if (rows.size() > UINT16_MAX) return false;
        if (directory != 0 && rows.empty()) {
            starts[directory] = 0;
            continue;
        }
        std::stable_sort(rows.begin(), rows.end(), [big](const auto& a, const auto& b) {
            return number(a, 0, 2, big) < number(b, 0, 2, big);
        });
        if (tiff.size() % 2) tiff.push_back(0);
        const size_t start = tiff.size();
        const size_t table_bytes = 6U + rows.size() * 12U;
        if (start > UINT32_MAX - table_bytes) return false;
        starts[directory] = static_cast<uint32_t>(start);
        tiff.resize(start + table_bytes);
        put(tiff, start, 2, static_cast<uint32_t>(rows.size()), big);
        for (size_t i = 0; i < rows.size(); ++i)
            std::memcpy(tiff.data() + start + 2 + i * 12, rows[i].data(), 12);
        put(tiff, start + 2 + rows.size() * 12, 4, ifd.next_ifd_offset, big);
    }
    put(tiff, 4, 4, starts[0], big);
    return true;
}

} // namespace lpb::media::photo_tags
