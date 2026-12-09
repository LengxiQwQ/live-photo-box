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
inline constexpr std::array<uint16_t, 3> pointers{0, 0x8769, 0x8825};

inline bool supported(uint16_t directory, uint16_t tag)
{
    switch (directory) {
    case 0:
        switch (tag) {
        case 0x010d: case 0x010e: case 0x010f: case 0x0110: case 0x0112:
        case 0x013b: case 0x9c9b: case 0x9c9c: case 0x9c9e: return true;
        default: return false;
        }
    case 1:
        switch (tag) {
        case 0x829a: case 0x829d: case 0x8827: case 0x9003: case 0x9011:
        case 0x9204: case 0x9207: case 0x9209: case 0x920a:
        case 0xa403: case 0xa405: case 0xa433: case 0xa434: case 0xa436: case 0xa437: return true;
        default: return false;
        }
    case 2: return tag >= 1 && tag <= 6;
    default: return false;
    }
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
        if (!supported(tag.directory, tag.tag) || (tag.directory == 0 && tag.tag == 0x0112) ||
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
    std::array<uint32_t, 3> starts{
        static_cast<uint32_t>(ifds[0].absolute_pos), static_cast<uint32_t>(ifds[1].absolute_pos),
        static_cast<uint32_t>(ifds[2].absolute_pos)};
    const auto original_starts = starts;
    for (int directory = 2; directory >= 0; --directory) {
        const auto& ifd = ifds[directory];
        const auto edited = [&, directory](uint16_t tag) {
            return std::any_of(patch.begin(), patch.end(), [&](const auto& change) {
                return change.directory == directory && change.tag == tag;
            });
        };
        if (directory != 0 && std::none_of(patch.begin(), patch.end(), [&](const auto& tag) {
            return tag.directory == directory;
        })) continue;
        std::vector<std::array<uint8_t, 12>> rows;
        for (const auto& entry : ifd.entries) {
            if (edited(entry.tag)) continue;
            if (directory == 0 && ((entry.tag == pointers[1] && starts[1] != original_starts[1]) ||
                (entry.tag == pointers[2] && starts[2] != original_starts[2]))) continue;
            auto& row = rows.emplace_back();
            std::memcpy(row.data(), tiff.data() + entry.absolute_pos, row.size());
        }
        const auto append_value = [&](const tag_value& tag) {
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
                put(row, 8, 4, static_cast<uint32_t>(tiff.size()), big);
                tiff.insert(tiff.end(), data.begin(), data.end());
            }
        };
        for (const auto& tag : patch)
            if (tag.directory == directory && tag.type) append_value(tag);
        if (directory == 0) {
            for (size_t i = 1; i < starts.size(); ++i) {
                if (!starts[i] || starts[i] == original_starts[i]) continue;
                tag_value pointer{0, pointers[i], 4, 1, std::vector<uint8_t>(4)};
                put(pointer.value, 0, 4, starts[i], false);
                append_value(pointer);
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
        starts[directory] = static_cast<uint32_t>(start);
        tiff.resize(start + 6 + rows.size() * 12);
        put(tiff, start, 2, static_cast<uint32_t>(rows.size()), big);
        for (size_t i = 0; i < rows.size(); ++i)
            std::memcpy(tiff.data() + start + 2 + i * 12, rows[i].data(), 12);
        put(tiff, start + 2 + rows.size() * 12, 4, ifd.next_ifd_offset, big);
    }
    put(tiff, 4, 4, starts[0], big);
    return true;
}

} // namespace lpb::media::photo_tags
