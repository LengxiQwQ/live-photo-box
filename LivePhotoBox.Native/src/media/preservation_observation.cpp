#include <span>
#include "livephotobox_native.h"
#include "media/icc_profile_validation.h"
#include "foundation/internal.h"
#include "foundation/sha256.h"
#include "metadata/exif.h"
#include "containers/isobmff.h"
#include "binary/binary_io.h"
#include "binary/endian.h"

#include <algorithm>
#include <cctype>
#include <cstring>
#include <fstream>
#include <limits>
#include <optional>
#include <set>
#include <string>
#include <string_view>
#include <vector>

namespace {

inline uint32_t read_le32u(const uint8_t* data) noexcept {
    return static_cast<uint32_t>(data[0])
        | (static_cast<uint32_t>(data[1]) << 8)
        | (static_cast<uint32_t>(data[2]) << 16)
        | (static_cast<uint32_t>(data[3]) << 24);
}

inline uint64_t read_be64u(const uint8_t* data) noexcept {
    return (static_cast<uint64_t>(read_be32u(data)) << 32)
        | static_cast<uint64_t>(read_be32u(data + 4));
}

void sha256_to_hex_upper(const uint8_t hash[32], char out_hex[LPB_POBS_SHA256_LEN]) {
    static const char hex_chars[] = "0123456789ABCDEF";
    for (int i = 0; i < 32; ++i) {
        out_hex[i * 2] = hex_chars[(hash[i] >> 4) & 0x0F];
        out_hex[i * 2 + 1] = hex_chars[hash[i] & 0x0F];
    }
    out_hex[64] = '\0';
}

// The file must close even if a vector allocation or parser operation throws.
class scoped_read_handle final {
public:
    explicit scoped_read_handle(HANDLE value) noexcept : value_(value) {}
    ~scoped_read_handle() noexcept { if (value_ != INVALID_HANDLE_VALUE) CloseHandle(value_); }
    scoped_read_handle(const scoped_read_handle&) = delete;
    scoped_read_handle& operator=(const scoped_read_handle&) = delete;
    HANDLE get() const noexcept { return value_; }
private:
    HANDLE value_;
};

bool read_file_binary(const char* path, std::vector<uint8_t>& out_data,
    bool share_existing_writer = false) {
    if (!path) return false;
    auto p = utf8_to_path(path);
    // P3 retains an exact DELETE-capable handle for every staged output while
    // preservation runs.  This observer is read-only, so its open must share
    // DELETE; otherwise the CRT's default share mode rejects a perfectly valid
    // staged object and pressures the transaction to weaken its authority.
    scoped_read_handle handle(CreateFileW(
        p.c_str(),
        GENERIC_READ,
        FILE_SHARE_READ | FILE_SHARE_DELETE | (share_existing_writer ? FILE_SHARE_WRITE : 0),
        nullptr,
        OPEN_EXISTING,
        FILE_ATTRIBUTE_NORMAL,
        nullptr));
    if (handle.get() == INVALID_HANDLE_VALUE) return false;

    LARGE_INTEGER file_size{};
    if (!GetFileSizeEx(handle.get(), &file_size) || file_size.QuadPart < 0 ||
        static_cast<uint64_t>(file_size.QuadPart) > 1024ULL * 1024ULL * 1024ULL) {
        return false;
    }

    const size_t size = static_cast<size_t>(file_size.QuadPart);
    out_data.resize(size);
    size_t offset = 0;
    while (offset < size) {
        const DWORD request = static_cast<DWORD>(std::min<size_t>(size - offset, 1024 * 1024));
        DWORD read = 0;
        if (!ReadFile(handle.get(), out_data.data() + offset, request, &read, nullptr) || read == 0) {
            out_data.clear();
            return false;
        }
        offset += read;
    }

    return true;
}

size_t get_tiff_type_size(uint16_t type) {
    switch (type) {
        case 1: return 1; // BYTE
        case 2: return 1; // ASCII
        case 3: return 2; // SHORT
        case 4: return 4; // LONG
        case 5: return 8; // RATIONAL
        case 6: return 1; // SBYTE
        case 7: return 1; // UNDEFINED
        case 8: return 2; // SSHORT
        case 9: return 4; // SLONG
        case 10: return 8; // SRATIONAL
        case 11: return 4; // FLOAT
        case 12: return 8; // DOUBLE
        case 13: return 4; // IFD
        case 16: return 8; // LONG8
        default: return 1;
    }
}

struct canonical_entry {
    uint16_t tag;
    uint16_t type;
    uint32_t count;
    std::vector<uint8_t> value_bytes;
};

void hash_canonical_entries(const std::vector<canonical_entry>& entries, char out_hex[LPB_POBS_SHA256_LEN]) {
    lpb::crypto::sha256_ctx sha;
    for (const auto& entry : entries) {
        uint8_t hdr[8];
        hdr[0] = static_cast<uint8_t>(entry.tag >> 8);
        hdr[1] = static_cast<uint8_t>(entry.tag);
        hdr[2] = static_cast<uint8_t>(entry.type >> 8);
        hdr[3] = static_cast<uint8_t>(entry.type);
        hdr[4] = static_cast<uint8_t>(entry.count >> 24);
        hdr[5] = static_cast<uint8_t>(entry.count >> 16);
        hdr[6] = static_cast<uint8_t>(entry.count >> 8);
        hdr[7] = static_cast<uint8_t>(entry.count);
        sha.update(hdr, 8);
        if (!entry.value_bytes.empty()) {
            sha.update(entry.value_bytes.data(), entry.value_bytes.size());
        }
    }
    uint8_t hash[32];
    sha.finalize(hash);
    sha256_to_hex_upper(hash, out_hex);
}

void observe_video_mdat(lpb_context* context, const char* media_path, lpb_preservation_observation* out) {
    std::vector<uint8_t> data;
    if (!read_file_binary(media_path, data) || data.empty()) return;

    lpb::crypto::sha256_ctx sha;
    bool found_mdat = false;
    size_t offset = 0;

    while (offset + 8 <= data.size()) {
        if (lpb_context_check_cancelled(context) != LPB_RESULT_OK) return;
        const uint8_t* hdr = data.data() + offset;
        uint32_t size32 = read_be32u(hdr);
        uint64_t box_size = size32;
        size_t hdr_size = 8;
        if (size32 == 1) {
            if (offset + 16 > data.size()) return;
            box_size = read_be64u(hdr + 8);
            hdr_size = 16;
        } else if (size32 == 0) {
            box_size = data.size() - offset;
        }

        if (box_size < hdr_size || box_size > data.size() - offset) {
            return;
        }

        bool is_mdat = (hdr[4] == 'm' && hdr[5] == 'd' && hdr[6] == 'a' && hdr[7] == 't');
        if (is_mdat) {
            found_mdat = true;
            sha.update(hdr + hdr_size, static_cast<size_t>(box_size - hdr_size));
        }
        offset += static_cast<size_t>(box_size);
    }

    if (found_mdat) {
        uint8_t hash[32];
        sha.finalize(hash);
        sha256_to_hex_upper(hash, out->video_mdat_sha256);
        out->flags |= LPB_POBS_HAS_VIDEO_MDAT;
    }
}

void observe_jpeg_codestream(std::span<const uint8_t> data, lpb_preservation_observation* out) {
    if (data.size() < 4 || data[0] != 0xFF || data[1] != 0xD8) {
        out->flags |= LPB_POBS_CODESTREAM_ERROR;
        return;
    }

    size_t p = 2;
    while (p + 4 <= data.size()) {
        if (data[p] != 0xFF) break;
        while (p < data.size() && data[p] == 0xFF) ++p;
        if (p >= data.size()) break;
        uint8_t marker = data[p++];
        if (marker == 0xDA) { // SOS
            if (p + 2 > data.size()) {
                out->flags |= LPB_POBS_CODESTREAM_ERROR;
                return;
            }
            uint16_t sos_len = read_be16u(data.data() + p);
            size_t scan_start = p + sos_len;
            if (scan_start > data.size()) {
                out->flags |= LPB_POBS_CODESTREAM_ERROR;
                return;
            }

            size_t scan_end = 0;
            for (size_t i = scan_start; i + 1 < data.size(); ++i) {
                if (data[i] == 0xFF) {
                    uint8_t next = data[i + 1];
                    if (next == 0x00 || (next >= 0xD0 && next <= 0xD7)) {
                        ++i;
                        continue;
                    }
                    if (next == 0xD9) { // EOI
                        scan_end = i;
                        break;
                    }
                }
            }

            if (scan_end <= scan_start) {
                out->flags |= LPB_POBS_CODESTREAM_ERROR;
                return;
            }

            uint8_t hash[32];
            lpb::crypto::sha256_buffer(data.data() + scan_start, scan_end - scan_start, hash);
            sha256_to_hex_upper(hash, out->image_codestream_sha256);
            return;
        }
        if (marker == 0xD9) break;
        if (marker == 0x00 || (marker >= 0xD0 && marker <= 0xD7)) continue;
        if (p + 2 > data.size()) break;
        uint16_t len = read_be16u(data.data() + p);
        if (len < 2 || p + len > data.size()) break;
        p += len;
    }

    out->flags |= LPB_POBS_CODESTREAM_ERROR;
}

void observe_makernote(const std::vector<uint8_t>& bytes, lpb_source_protocol protocol_hint, lpb_preservation_observation* out) {
    if (bytes.empty()) return;

    if (protocol_hint == LPB_SOURCE_PROTOCOL_APPLE_LIVE_PHOTO) {
        const char sig[] = "Apple iOS\0";
        size_t p = 0;
        bool found = false;
        for (; p + 16 <= bytes.size(); ++p) {
            if (std::memcmp(bytes.data() + p, sig, 10) == 0 &&
                bytes[p + 10] == 0 && bytes[p + 11] == 1 &&
                bytes[p + 12] == 'M' && bytes[p + 13] == 'M') {
                found = true;
                break;
            }
        }

        if (!found) {
            out->flags |= LPB_POBS_MAKERNOTE_MALFORMED;
            return;
        }

        uint16_t count = read_be16u(bytes.data() + p + 14);
        // A minimum target MakerNote can contain only the authorized CID.
        // After removing it, an empty, terminated IFD is a valid container;
        // its canonical non-live inventory is still exactly the empty set.
        if (count > 64 || p + 20 + static_cast<size_t>(count) * 12 > bytes.size() ||
            (count == 0 && read_be32u(bytes.data() + p + 16) != 0)) {
            out->flags |= LPB_POBS_MAKERNOTE_MALFORMED;
            return;
        }

        size_t entries_start = p + 16;
        std::vector<canonical_entry> apple_entries;

        for (uint16_t i = 0; i < count; ++i) {
            size_t e = entries_start + static_cast<size_t>(i) * 12;
            uint16_t tag = read_be16u(bytes.data() + e);
            uint16_t type = read_be16u(bytes.data() + e + 2);
            uint32_t entry_count = read_be32u(bytes.data() + e + 4);
            uint32_t val_or_offset = read_be32u(bytes.data() + e + 8);

            // Exclude Apple live photo tags: 0x0011, 0x0017, 0x0025, 0x002b
            if (tag == 0x0011 || tag == 0x0017 || tag == 0x0025 || tag == 0x002b) {
                continue;
            }

            size_t type_size = get_tiff_type_size(type);
            uint64_t total_bytes = static_cast<uint64_t>(entry_count) * type_size;
            std::vector<uint8_t> val_bytes;

            if (total_bytes <= 4 && total_bytes > 0) {
                val_bytes.assign(bytes.data() + e + 8, bytes.data() + e + 8 + total_bytes);
            } else if (total_bytes > 4) {
                if (p + val_or_offset + total_bytes <= bytes.size()) {
                    val_bytes.assign(bytes.data() + p + val_or_offset, bytes.data() + p + val_or_offset + total_bytes);
                } else {
                    out->flags |= LPB_POBS_MAKERNOTE_MALFORMED;
                    return;
                }
            }

            apple_entries.push_back({ tag, type, entry_count, std::move(val_bytes) });
        }

        std::sort(apple_entries.begin(), apple_entries.end(), [](const auto& a, const auto& b) { return a.tag < b.tag; });
        hash_canonical_entries(apple_entries, out->makernote_nonlive_sha256);
        out->flags |= LPB_POBS_HAS_MAKERNOTE;
    } else {
        uint8_t hash[32];
        lpb::crypto::sha256_buffer(bytes.data(), bytes.size(), hash);
        sha256_to_hex_upper(hash, out->makernote_nonlive_sha256);
        out->flags |= LPB_POBS_HAS_MAKERNOTE;
    }
}

void observe_tiff_common(const uint8_t* tiff_data, size_t tiff_len, lpb_source_protocol protocol_hint, lpb_preservation_observation* out) {
    if (!tiff_data || tiff_len < 8) {
        out->flags |= LPB_POBS_EXIF_PARSE_ERROR;
        return;
    }

    bool is_big_endian = false;
    if (tiff_data[0] == 0x49 && tiff_data[1] == 0x49 && tiff_data[2] == 0x2A && tiff_data[3] == 0x00) {
        is_big_endian = false;
    } else if (tiff_data[0] == 0x4D && tiff_data[1] == 0x4D && tiff_data[2] == 0x00 && tiff_data[3] == 0x2A) {
        is_big_endian = true;
    } else {
        out->flags |= LPB_POBS_EXIF_PARSE_ERROR;
        return;
    }

    uint32_t ifd0_offset = is_big_endian ? read_be32u(tiff_data + 4) : read_le32u(tiff_data + 4);
    if (ifd0_offset < 8 || ifd0_offset >= tiff_len) {
        out->flags |= LPB_POBS_EXIF_PARSE_ERROR;
        return;
    }

    tiff_ifd ifd0{};
    if (!parse_ifd(tiff_data, tiff_len, 0, ifd0_offset, is_big_endian, &ifd0)) {
        out->flags |= LPB_POBS_EXIF_PARSE_ERROR;
        return;
    }

    uint32_t exif_ifd_offset = 0;
    uint32_t gps_ifd_offset = 0;
    std::vector<canonical_entry> ifd0_entries;

    for (const auto& entry : ifd0.entries) {
        if (entry.tag == 0x8769) {
            exif_ifd_offset = entry.value_offset;
            continue;
        }
        if (entry.tag == 0x8825) {
            gps_ifd_offset = entry.value_offset;
            continue;
        }

        size_t type_size = get_tiff_type_size(entry.type);
        uint64_t total_bytes = static_cast<uint64_t>(entry.count) * type_size;
        std::vector<uint8_t> val_bytes;

        if (total_bytes <= 4 && total_bytes > 0) {
            if (entry.absolute_pos + 8 + total_bytes <= tiff_len) {
                val_bytes.assign(tiff_data + entry.absolute_pos + 8, tiff_data + entry.absolute_pos + 8 + total_bytes);
            }
        } else if (total_bytes > 4) {
            if (static_cast<uint64_t>(entry.value_offset) + total_bytes <= tiff_len) {
                val_bytes.assign(tiff_data + entry.value_offset, tiff_data + entry.value_offset + total_bytes);
            }
        }

        if (entry.tag == 0x0112 && entry.count == 1) {
            if (entry.type == 4 && val_bytes.size() >= 4) {
                const uint32_t val32 = is_big_endian
                    ? ((static_cast<uint32_t>(val_bytes[0]) << 24) | (static_cast<uint32_t>(val_bytes[1]) << 16) | (static_cast<uint32_t>(val_bytes[2]) << 8) | static_cast<uint32_t>(val_bytes[3]))
                    : (static_cast<uint32_t>(val_bytes[0]) | (static_cast<uint32_t>(val_bytes[1]) << 8) | (static_cast<uint32_t>(val_bytes[2]) << 16) | (static_cast<uint32_t>(val_bytes[3]) << 24));
                if (val32 == 0) out->orientation = 1;
                else if (val32 <= 8) out->orientation = static_cast<uint16_t>(val32);
                else out->orientation = 0;
            } else if (entry.type == 3 && val_bytes.size() >= 2) {
                const uint16_t val16 = is_big_endian
                    ? static_cast<uint16_t>((val_bytes[0] << 8) | val_bytes[1])
                    : static_cast<uint16_t>(val_bytes[0] | (val_bytes[1] << 8));
                if (val16 == 0) out->orientation = 1;
                else if (val16 <= 8) out->orientation = val16;
                else out->orientation = 0;
            }
        }

        ifd0_entries.push_back({ entry.tag, entry.type, entry.count, std::move(val_bytes) });
    }

    std::sort(ifd0_entries.begin(), ifd0_entries.end(), [](const auto& a, const auto& b) { return a.tag < b.tag; });
    hash_canonical_entries(ifd0_entries, out->exif_ifd0_nonptr_sha256);
    out->flags |= LPB_POBS_HAS_EXIF;

    if (exif_ifd_offset > 0 && exif_ifd_offset < tiff_len) {
        tiff_ifd exif_ifd{};
        if (parse_ifd(tiff_data, tiff_len, 0, exif_ifd_offset, is_big_endian, &exif_ifd)) {
            std::vector<canonical_entry> exif_entries;
            std::vector<uint8_t> makernote_bytes;
            bool has_makernote = false;

            for (const auto& entry : exif_ifd.entries) {
                size_t type_size = get_tiff_type_size(entry.type);
                uint64_t total_bytes = static_cast<uint64_t>(entry.count) * type_size;
                std::vector<uint8_t> val_bytes;

                if (total_bytes <= 4 && total_bytes > 0) {
                    if (entry.absolute_pos + 8 + total_bytes <= tiff_len) {
                        val_bytes.assign(tiff_data + entry.absolute_pos + 8, tiff_data + entry.absolute_pos + 8 + total_bytes);
                    }
                } else if (total_bytes > 4) {
                    if (static_cast<uint64_t>(entry.value_offset) + total_bytes <= tiff_len) {
                        val_bytes.assign(tiff_data + entry.value_offset, tiff_data + entry.value_offset + total_bytes);
                    }
                }

                if (entry.tag == 0x9003 && !val_bytes.empty()) {
                    size_t copy_len = std::min<size_t>(val_bytes.size(), sizeof(out->datetime_original) - 1);
                    std::memcpy(out->datetime_original, val_bytes.data(), copy_len);
                    out->datetime_original[copy_len] = '\0';
                    while (copy_len > 0 && (out->datetime_original[copy_len - 1] == '\0' || out->datetime_original[copy_len - 1] == ' ')) {
                        out->datetime_original[--copy_len] = '\0';
                    }
                }

                if (entry.tag == 0x927C) {
                    makernote_bytes = val_bytes;
                    has_makernote = true;
                    continue;
                }

                exif_entries.push_back({ entry.tag, entry.type, entry.count, std::move(val_bytes) });
            }

            std::sort(exif_entries.begin(), exif_entries.end(), [](const auto& a, const auto& b) { return a.tag < b.tag; });
            hash_canonical_entries(exif_entries, out->exif_exif_ifd_sha256);

            if (has_makernote && !makernote_bytes.empty()) {
                observe_makernote(makernote_bytes, protocol_hint, out);
            }
        } else {
            out->flags |= LPB_POBS_EXIF_PARSE_ERROR;
        }
    }

    if (gps_ifd_offset > 0 && gps_ifd_offset < tiff_len) {
        tiff_ifd gps_ifd{};
        if (parse_ifd(tiff_data, tiff_len, 0, gps_ifd_offset, is_big_endian, &gps_ifd)) {
            std::vector<canonical_entry> gps_entries;
            for (const auto& entry : gps_ifd.entries) {
                size_t type_size = get_tiff_type_size(entry.type);
                uint64_t total_bytes = static_cast<uint64_t>(entry.count) * type_size;
                std::vector<uint8_t> val_bytes;
                if (total_bytes <= 4 && total_bytes > 0) {
                    if (entry.absolute_pos + 8 + total_bytes <= tiff_len) {
                        val_bytes.assign(tiff_data + entry.absolute_pos + 8, tiff_data + entry.absolute_pos + 8 + total_bytes);
                    }
                } else if (total_bytes > 4) {
                    if (static_cast<uint64_t>(entry.value_offset) + total_bytes <= tiff_len) {
                        val_bytes.assign(tiff_data + entry.value_offset, tiff_data + entry.value_offset + total_bytes);
                    }
                }
                gps_entries.push_back({ entry.tag, entry.type, entry.count, std::move(val_bytes) });
            }

            if (!gps_entries.empty()) {
                std::sort(gps_entries.begin(), gps_entries.end(), [](const auto& a, const auto& b) { return a.tag < b.tag; });
                hash_canonical_entries(gps_entries, out->gps_sha256);
                out->flags |= LPB_POBS_HAS_GPS;
            }
        }
    }
}

void observe_jpeg_exif(std::span<const uint8_t> data, lpb_source_protocol protocol_hint, lpb_preservation_observation* out) {
    if (data.size() < 4 || data[0] != 0xFF || data[1] != 0xD8) return;

    size_t p = 2;
    const uint8_t exif_header[] = { 'E', 'x', 'i', 'f', 0, 0 };
    while (p + 4 <= data.size()) {
        if (data[p] != 0xFF) break;
        while (p < data.size() && data[p] == 0xFF) ++p;
        if (p >= data.size()) break;
        uint8_t marker = data[p++];
        if (marker == 0xDA || marker == 0xD9) break;
        if (marker == 0x00 || (marker >= 0xD0 && marker <= 0xD7)) continue;
        if (p + 2 > data.size()) break;
        uint16_t len = read_be16u(data.data() + p);
        if (len < 2 || p + len > data.size()) break;

        if (marker == 0xE1 && len >= 8) { // APP1
            if (std::memcmp(data.data() + p + 2, exif_header, 6) == 0) {
                const uint8_t* tiff_ptr = data.data() + p + 8;
                size_t tiff_len = len - 8;
                observe_tiff_common(tiff_ptr, tiff_len, protocol_hint, out);
                return;
            }
        }
        p += len;
    }
}

void observe_jpeg_icc(std::span<const uint8_t> data, lpb_preservation_observation* out) {
    if (data.size() < 4 || data[0] != 0xFF || data[1] != 0xD8) return;

    size_t p = 2;
    std::vector<std::vector<uint8_t>> chunks;
    std::vector<bool> seen_chunks;
    uint8_t declared_chunk_count = 0;
    const char icc_header[] = "ICC_PROFILE\0";

    while (p + 4 <= data.size()) {
        if (data[p] != 0xFF) break;
        while (p < data.size() && data[p] == 0xFF) ++p;
        if (p >= data.size()) break;
        uint8_t marker = data[p++];
        if (marker == 0xDA || marker == 0xD9) break;
        if (marker == 0x00 || (marker >= 0xD0 && marker <= 0xD7)) continue;
        if (p + 2 > data.size()) break;
        uint16_t len = read_be16u(data.data() + p);
        if (len < 2 || p + len > data.size()) break;

        if (marker == 0xE2) { // APP2
            if (len >= 14 && p + 14 <= data.size() &&
                std::memcmp(data.data() + p + 2, icc_header, 12) == 0) {
                if (len < 16 || p + 16 > data.size()) {
                    out->flags |= LPB_POBS_ICC_PARSE_ERROR;
                    return;
                }
                const uint8_t sequence = data[p + 14];
                const uint8_t total = data[p + 15];
                if (sequence == 0 || total == 0 || sequence > total ||
                    (declared_chunk_count != 0 && declared_chunk_count != total)) {
                    out->flags |= LPB_POBS_ICC_PARSE_ERROR;
                    return;
                }
                if (declared_chunk_count == 0) {
                    declared_chunk_count = total;
                    chunks.resize(total);
                    seen_chunks.resize(total, false);
                }
                const size_t index = static_cast<size_t>(sequence - 1);
                if (seen_chunks[index]) {
                    out->flags |= LPB_POBS_ICC_PARSE_ERROR;
                    return;
                }
                seen_chunks[index] = true;
                const size_t payload_len = len - 16;
                chunks[index].assign(data.begin() + p + 16, data.begin() + p + 16 + payload_len);
            }
        }
        p += len;
    }

    if (!chunks.empty()) {
        if (std::find(seen_chunks.begin(), seen_chunks.end(), false) != seen_chunks.end()) {
            out->flags |= LPB_POBS_ICC_PARSE_ERROR;
            return;
        }
        size_t total = 0;
        for (const auto& chunk : chunks) {
            if (chunk.size() > std::numeric_limits<size_t>::max() - total) {
                out->flags |= LPB_POBS_ICC_PARSE_ERROR;
                return;
            }
            total += chunk.size();
        }
        std::vector<uint8_t> profile;
        profile.reserve(total);
        for (const auto& chunk : chunks) profile.insert(profile.end(), chunk.begin(), chunk.end());
        size_t declared_profile_size = 0;
        if (!lpb::media::detail::get_declared_icc_profile_size(profile, declared_profile_size)) {
            out->flags |= LPB_POBS_ICC_PARSE_ERROR;
            return;
        }
        lpb::crypto::sha256_ctx sha;
        sha.update(profile.data(), declared_profile_size);
        uint8_t hash[32];
        sha.finalize(hash);
        sha256_to_hex_upper(hash, out->icc_sha256);
        out->flags |= LPB_POBS_HAS_ICC;
    }
}

void observe_jpeg_extended_xmp(std::span<const uint8_t> data, lpb_preservation_observation* out) {
    if (data.size() < 35) return;
    const char ext_xmp_header[] = "http://ns.adobe.com/xmp/extension/\0";
    const size_t header_len = 35;

    size_t p = 2;
    std::vector<uint8_t> combined;
    bool found_any = false;

    while (p + 4 <= data.size()) {
        if (data[p] != 0xFF) break;
        while (p < data.size() && data[p] == 0xFF) ++p;
        if (p >= data.size()) break;
        uint8_t marker = data[p++];
        if (marker == 0xDA || marker == 0xD9) break;
        if (marker == 0x00 || (marker >= 0xD0 && marker <= 0xD7)) continue;
        if (p + 2 > data.size()) break;
        uint16_t len = read_be16u(data.data() + p);
        if (len < 2 || p + len > data.size()) break;

        if (marker == 0xE1 && len >= header_len + 2) {
            if (std::memcmp(data.data() + p + 2, ext_xmp_header, header_len) == 0) {
                found_any = true;
                size_t payload_start = p + 2 + header_len;
                size_t payload_len = len - 2 - header_len;
                combined.insert(combined.end(), data.begin() + payload_start, data.begin() + payload_start + payload_len);
            }
        }
        p += len;
    }

    if (found_any && !combined.empty()) {
        uint8_t hash[32];
        lpb::crypto::sha256_buffer(combined.data(), combined.size(), hash);
        sha256_to_hex_upper(hash, out->extended_xmp_sha256);
        out->flags |= LPB_POBS_HAS_EXTENDED_XMP;
    }
}

static bool is_rdf_or_toolkit_syntax(std::string_view name, std::string_view uri, std::string_view prefix) {
    auto equals_icase = [](std::string_view a, std::string_view b) {
        if (a.size() != b.size()) return false;
        for (size_t i = 0; i < a.size(); ++i) {
            if (std::tolower(static_cast<unsigned char>(a[i])) !=
                std::tolower(static_cast<unsigned char>(b[i]))) return false;
        }
        return true;
    };
    auto contains_icase = [](std::string_view str, std::string_view sub) {
        if (sub.empty() || str.size() < sub.size()) return false;
        for (size_t i = 0; i <= str.size() - sub.size(); ++i) {
            bool match = true;
            for (size_t j = 0; j < sub.size(); ++j) {
                if (std::tolower(static_cast<unsigned char>(str[i + j])) !=
                    std::tolower(static_cast<unsigned char>(sub[j]))) {
                    match = false;
                    break;
                }
            }
            if (match) return true;
        }
        return false;
    };

    if (contains_icase(uri, "1999/02/22-rdf-syntax-ns") || equals_icase(prefix, "rdf")) {
        return true;
    }
    if (contains_icase(uri, "adobe:ns:meta") || equals_icase(prefix, "x")) {
        return true;
    }
    if (equals_icase(name, "RDF") ||
        equals_icase(name, "Description") ||
        equals_icase(name, "Seq") ||
        equals_icase(name, "Bag") ||
        equals_icase(name, "Alt") ||
        equals_icase(name, "li") ||
        equals_icase(name, "xmpmeta") ||
        equals_icase(name, "xmptk") ||
        equals_icase(name, "about") ||
        equals_icase(name, "parseType") ||
        equals_icase(name, "resource") ||
        equals_icase(name, "nodeID") ||
        equals_icase(name, "ID") ||
        equals_icase(name, "datatype")) {
        return true;
    }
    return false;
}

static bool is_live_protocol_property(std::string_view name, std::string_view uri) {
    auto equals_icase = [](std::string_view a, std::string_view b) {
        if (a.size() != b.size()) return false;
        for (size_t i = 0; i < a.size(); ++i) {
            if (std::tolower(static_cast<unsigned char>(a[i])) !=
                std::tolower(static_cast<unsigned char>(b[i]))) return false;
        }
        return true;
    };
    auto contains_icase = [](std::string_view str, std::string_view sub) {
        if (sub.empty() || str.size() < sub.size()) return false;
        for (size_t i = 0; i <= str.size() - sub.size(); ++i) {
            bool match = true;
            for (size_t j = 0; j < sub.size(); ++j) {
                if (std::tolower(static_cast<unsigned char>(str[i + j])) !=
                    std::tolower(static_cast<unsigned char>(sub[j]))) {
                    match = false;
                    break;
                }
            }
            if (match) return true;
        }
        return false;
    };

    if (contains_icase(uri, "google.com/photos/1.0/container") ||
        contains_icase(uri, "google.com/photos/1.0/creations") ||
        contains_icase(uri, "google.com/photos/cr/1.0") ||
        contains_icase(uri, "google.com/photos/1.0/motion") ||
        contains_icase(uri, "oplus.com") ||
        contains_icase(uri, "oppo.com") ||
        contains_icase(uri, "vivo.com") ||
        contains_icase(uri, "vivoinc.com") ||
        contains_icase(uri, "xiaomi") ||
        contains_icase(uri, "com.samsung.android.photo") ||
        contains_icase(uri, "samsung.com/photo") ||
        contains_icase(uri, "apple.com/livephoto") ||
        contains_icase(uri, "ns.apple.com/livephoto") ||
        contains_icase(uri, "livephotobox")) {
        return true;
    }

    if (equals_icase(name, "Directory") ||
        equals_icase(name, "Item") ||
        equals_icase(name, "Mime") ||
        equals_icase(name, "Semantic") ||
        equals_icase(name, "Length") ||
        equals_icase(name, "Padding")) {
        return true;
    }

    if (equals_icase(name, "MotionPhoto") ||
        equals_icase(name, "MotionPhotoVersion") ||
        equals_icase(name, "MotionPhotoPresentationTimestampUs") ||
        equals_icase(name, "MicroVideo") ||
        equals_icase(name, "MicroVideoVersion") ||
        equals_icase(name, "MicroVideoOffset") ||
        equals_icase(name, "MicroVideoPresentationTimestampUs") ||
        equals_icase(name, "SpecialTypeID") ||
        equals_icase(name, "MovingPhoto") ||
        equals_icase(name, "LivePhoto") ||
        equals_icase(name, "LivePhotoBox") ||
        equals_icase(name, "OLivePhotoVersion") ||
        equals_icase(name, "MotionPhotoOwner") ||
        equals_icase(name, "VideoLength") ||
        equals_icase(name, "VMotionPhotoVersion") ||
        equals_icase(name, "VMotionPhotoSource") ||
        equals_icase(name, "VMediaKitVersion") ||
        equals_icase(name, "MediaGroupUUID") ||
        equals_icase(name, "QuickTimeTrackID")) {
        return true;
    }

    if (contains_icase(name, "MotionPhoto") ||
        contains_icase(name, "MicroVideo") ||
        contains_icase(name, "OLivePhoto") ||
        contains_icase(name, "VMotionPhoto") ||
        contains_icase(name, "VMediaKit") ||
        contains_icase(name, "LivePhotoBox")) {
        return true;
    }

    return false;
}

static bool is_gainmap_meta(
    std::string_view name,
    std::string_view uri,
    std::string_view value = {}) {
    auto equals_icase = [](std::string_view a, std::string_view b) {
        if (a.size() != b.size()) return false;
        for (size_t i = 0; i < a.size(); ++i) {
            if (std::tolower(static_cast<unsigned char>(a[i])) !=
                std::tolower(static_cast<unsigned char>(b[i]))) return false;
        }
        return true;
    };

    // Only protocol namespaces with a known GainMap property are positive
    // semantic evidence.  A vendor-private name/value containing "GainMap"
    // is deliberately not sufficient.
    if (equals_icase(uri, "http://ns.adobe.com/hdr-gain-map/1.0/")) {
        return equals_icase(name, "Version") ||
               equals_icase(name, "GainMapMin") ||
               equals_icase(name, "GainMapMax") ||
               equals_icase(name, "Gamma") ||
               equals_icase(name, "OffsetSDR") ||
               equals_icase(name, "OffsetHDR") ||
               equals_icase(name, "HDRCapacityMin") ||
               equals_icase(name, "HDRCapacityMax") ||
               equals_icase(name, "BaseRenditionIsHDR");
    }
    return equals_icase(uri, "http://ns.google.com/photos/1.0/container/item/") &&
           equals_icase(name, "Semantic") && equals_icase(value, "GainMap");
}

bool last_error_is_confirmed_absent(lpb_context* context) {
    if (!context) return false;
    std::scoped_lock lock(context->error_mutex);
    return context->last_error.rfind("Confirmed absent:", 0) == 0;
}

void observe_xmp_common(std::string_view xml_text, lpb_preservation_observation* out) {
    if (xml_text.empty()) return;

    size_t xmp_start = xml_text.find("<x:xmpmeta");
    if (xmp_start == std::string_view::npos) xmp_start = xml_text.find("<rdf:RDF");
    if (xmp_start == std::string_view::npos) {
        return;
    }

    size_t xmp_end = xml_text.find("</x:xmpmeta>", xmp_start);
    if (xmp_end == std::string_view::npos) xmp_end = xml_text.find("</rdf:RDF>", xmp_start);
    if (xmp_end == std::string_view::npos) {
        out->flags |= LPB_POBS_XMP_MALFORMED;
        return;
    }

    out->flags |= LPB_POBS_HAS_XMP;

    std::vector<std::pair<std::string, std::string>> ns_bindings;
    size_t pos = xmp_start;
    while ((pos = xml_text.find("xmlns:", pos)) != std::string_view::npos && pos < xmp_end) {
        pos += 6;
        size_t eq = xml_text.find('=', pos);
        if (eq == std::string_view::npos || eq >= xmp_end) break;
        std::string prefix(xml_text.substr(pos, eq - pos));
        size_t q1 = xml_text.find_first_of("\"'", eq);
        if (q1 == std::string_view::npos || q1 >= xmp_end) break;
        char quote = xml_text[q1];
        size_t q2 = xml_text.find(quote, q1 + 1);
        if (q2 == std::string_view::npos || q2 >= xmp_end) break;
        std::string uri(xml_text.substr(q1 + 1, q2 - q1 - 1));
        ns_bindings.push_back({ prefix, uri });
        pos = q2 + 1;
    }

    auto resolve_prefix = [&](std::string_view prefix) -> std::string_view {
        for (const auto& b : ns_bindings) {
            if (b.first == prefix) return b.second;
        }
        return {};
    };

    std::vector<std::string> canonical_props;
    pos = xmp_start;

    while (pos < xmp_end) {
        size_t tag_open = xml_text.find('<', pos);
        if (tag_open == std::string_view::npos || tag_open >= xmp_end) break;
        if (tag_open + 1 < xmp_end && (xml_text[tag_open + 1] == '/' || xml_text[tag_open + 1] == '?' || xml_text[tag_open + 1] == '!')) {
            pos = tag_open + 1;
            continue;
        }

        size_t tag_close = xml_text.find('>', tag_open);
        if (tag_close == std::string_view::npos || tag_close >= xmp_end) break;

        std::string_view tag_content = xml_text.substr(tag_open + 1, tag_close - tag_open - 1);
        bool is_self_closing = (!tag_content.empty() && tag_content.back() == '/');
        if (is_self_closing) tag_content = tag_content.substr(0, tag_content.size() - 1);

        size_t space_pos = tag_content.find_first_of(" \t\r\n");
        std::string_view elem_name = (space_pos == std::string_view::npos) ? tag_content : tag_content.substr(0, space_pos);

        size_t attr_p = (space_pos == std::string_view::npos) ? tag_content.size() : space_pos;
        while (attr_p < tag_content.size()) {
            while (attr_p < tag_content.size() && std::isspace(static_cast<unsigned char>(tag_content[attr_p]))) ++attr_p;
            if (attr_p >= tag_content.size()) break;
            size_t eq_pos = tag_content.find('=', attr_p);
            if (eq_pos == std::string_view::npos) break;
            std::string_view attr_name = tag_content.substr(attr_p, eq_pos - attr_p);
            while (!attr_name.empty() && std::isspace(static_cast<unsigned char>(attr_name.back()))) attr_name.remove_suffix(1);
            size_t q_start = tag_content.find_first_of("\"'", eq_pos);
            if (q_start == std::string_view::npos) break;
            char q = tag_content[q_start];
            size_t q_end = tag_content.find(q, q_start + 1);
            if (q_end == std::string_view::npos) break;
            std::string_view attr_val = tag_content.substr(q_start + 1, q_end - q_start - 1);
            attr_p = q_end + 1;

            if (attr_name.rfind("xmlns", 0) == 0) continue;

            size_t colon = attr_name.find(':');
            std::string_view prefix = (colon == std::string_view::npos) ? "" : attr_name.substr(0, colon);
            std::string_view local = (colon == std::string_view::npos) ? attr_name : attr_name.substr(colon + 1);
            std::string_view uri = resolve_prefix(prefix);

            if (is_gainmap_meta(local, uri, attr_val)) {
                out->flags |= LPB_POBS_HAS_GAINMAP_META;
            }

            if (is_rdf_or_toolkit_syntax(local, uri, prefix) ||
                is_live_protocol_property(local, uri) ||
                is_live_protocol_property(attr_name, uri)) {
                continue;
            }

            std::string prop(uri);
            prop.push_back(':');
            prop.append(local);
            prop.push_back('=');
            prop.append(attr_val);
            canonical_props.push_back(std::move(prop));
        }

        if (!is_self_closing) {
            std::string close_tag = "</" + std::string(elem_name) + ">";
            size_t close_pos = xml_text.find(close_tag, tag_close + 1);
            if (close_pos != std::string_view::npos && close_pos < xmp_end) {
                std::string_view inner = xml_text.substr(tag_close + 1, close_pos - tag_close - 1);
                if (inner.find('<') == std::string_view::npos) {
                    while (!inner.empty() && std::isspace(static_cast<unsigned char>(inner.front()))) inner.remove_prefix(1);
                    while (!inner.empty() && std::isspace(static_cast<unsigned char>(inner.back()))) inner.remove_suffix(1);
                    if (!inner.empty()) {
                        size_t colon = elem_name.find(':');
                        std::string_view prefix = (colon == std::string_view::npos) ? "" : elem_name.substr(0, colon);
                        std::string_view local = (colon == std::string_view::npos) ? elem_name : elem_name.substr(colon + 1);
                        std::string_view uri = resolve_prefix(prefix);

                        if (is_gainmap_meta(local, uri, inner)) {
                            out->flags |= LPB_POBS_HAS_GAINMAP_META;
                        }

                        if (!is_rdf_or_toolkit_syntax(local, uri, prefix) &&
                            !is_live_protocol_property(local, uri) &&
                            !is_live_protocol_property(elem_name, uri)) {
                            std::string prop(uri);
                            prop.push_back(':');
                            prop.append(local);
                            prop.push_back('=');
                            prop.append(inner);
                            canonical_props.push_back(std::move(prop));
                        }
                    }
                }
            }
        }

        pos = tag_close + 1;
    }

    if (canonical_props.empty()) {
        out->xmp_nonprotocol_sha256[0] = '\0';
        return;
    }

    std::sort(canonical_props.begin(), canonical_props.end());
    canonical_props.erase(std::unique(canonical_props.begin(), canonical_props.end()), canonical_props.end());

    lpb::crypto::sha256_ctx sha;
    for (const auto& p : canonical_props) {
        sha.update(reinterpret_cast<const uint8_t*>(p.data()), p.size());
        sha.update(reinterpret_cast<const uint8_t*>("\n"), 1);
    }
    uint8_t hash[32];
    sha.finalize(hash);
    sha256_to_hex_upper(hash, out->xmp_nonprotocol_sha256);
}

void observe_jpeg_xmp(std::span<const uint8_t> data, lpb_preservation_observation* out) {
    if (data.size() < 4 || data[0] != 0xFF || data[1] != 0xD8) return;

    size_t p = 2;
    const char xmp_header[] = "http://ns.adobe.com/xap/1.0/\0";
    const size_t header_len = 29;

    while (p + 4 <= data.size()) {
        if (data[p] != 0xFF) break;
        while (p < data.size() && data[p] == 0xFF) ++p;
        if (p >= data.size()) break;
        uint8_t marker = data[p++];
        if (marker == 0xDA || marker == 0xD9) break;
        if (marker == 0x00 || (marker >= 0xD0 && marker <= 0xD7)) continue;
        if (p + 2 > data.size()) break;
        uint16_t len = read_be16u(data.data() + p);
        if (len < 2 || p + len > data.size()) break;

        if (marker == 0xE1 && len >= header_len + 2) {
            if (std::memcmp(data.data() + p + 2, xmp_header, header_len) == 0) {
                size_t payload_start = p + 2 + header_len;
                size_t payload_len = len - 2 - header_len;
                std::string_view xml_text(reinterpret_cast<const char*>(data.data() + payload_start), payload_len);
                observe_xmp_common(xml_text, out);
                return;
            }
        }
        p += len;
    }
}

// HEIC ISOBMFF helpers
struct isobmff_box {
    std::string type;
    size_t start{};
    size_t size{};
    size_t header_size{};
    size_t body_start{};
    size_t body_size{};
};

uint32_t extract_heic_primary_item_id(
    const uint8_t* data,
    const std::vector<isobmff_box>& meta_children,
    lpb_preservation_observation* out);

std::vector<isobmff_box> parse_boxes(const uint8_t* data, size_t start, size_t end) {
    std::vector<isobmff_box> boxes;
    size_t p = start;
    while (p + 8 <= end) {
        isobmff_box_header hdr{};
        if (!try_read_box_header(data, p, end, hdr)) break;
        if (hdr.size < 8 || p + hdr.size > end) break;
        char type_str[5]{};
        std::memcpy(type_str, data + p + 4, 4);
        isobmff_box box;
        box.type = type_str;
        box.start = p;
        box.size = hdr.size;
        box.header_size = hdr.header_size;
        box.body_start = p + hdr.header_size;
        box.body_size = hdr.size - hdr.header_size;
        boxes.push_back(std::move(box));
        p += hdr.size;
    }
    return boxes;
}

bool parse_boxes_strict(
    const uint8_t* data,
    size_t start,
    size_t end,
    std::vector<isobmff_box>& boxes) {
    boxes.clear();
    if (!data || start > end) return false;
    size_t p = start;
    while (p < end) {
        if (end - p < 8) return false;
        isobmff_box_header hdr{};
        if (!try_read_box_header(data, p, end, hdr) || hdr.size < 8 || hdr.size > end - p) return false;
        char type_str[5]{};
        std::memcpy(type_str, data + p + 4, 4);
        isobmff_box box;
        box.type = type_str;
        box.start = p;
        box.size = hdr.size;
        box.header_size = hdr.header_size;
        box.body_start = p + hdr.header_size;
        box.body_size = hdr.size - hdr.header_size;
        boxes.push_back(std::move(box));
        p += hdr.size;
    }
    return p == end;
}

struct ipma_association {
    uint32_t item_id{};
    uint32_t property_index{};
};

bool parse_ipma_box(
    std::span<const uint8_t> data,
    const isobmff_box& ipma,
    size_t property_count,
    std::vector<ipma_association>& out_associations)
{
    if (ipma.body_size < 8 || ipma.start > data.size() || ipma.size > data.size() - ipma.start) return false;
    size_t p = ipma.body_start;
    const size_t end = ipma.start + ipma.size;
    if (p + 4 > end) return false;

    const uint8_t version = data[p++];
    if (version > 1) return false;
    const uint32_t flags = (static_cast<uint32_t>(data[p]) << 16) |
                           (static_cast<uint32_t>(data[p + 1]) << 8) |
                           static_cast<uint32_t>(data[p + 2]);
    p += 3;
    // Only the large_property_index bit is supported; all reserved flags fail closed.
    if ((flags & ~1u) != 0) return false;
    const bool large_index = (flags & 1u) != 0;

    if (p + 4 > end) return false;
    const uint32_t entry_count = read_be32u(data.data() + p);
    p += 4;
    // An entry consumes an item id and an association count even when it has no
    // properties. Validate this byte budget before trusting the count for reserve.
    // This also bounds allocations to actual container bytes, not a declared count.
    const size_t id_size = version == 0 ? 2 : 4;
    if (entry_count > (end - p) / (id_size + 1)) return false;
    // Observation is a bounded capability, not an unbounded item-graph loader.
    // Retain the full v0 item-id domain for v1 too, with up to 16 associations
    // per budgeted item on average. Larger graphs yield Unknown/parse-error;
    // no partial association proof is consumed by any caller.
    constexpr size_t max_observed_items = 65536;
    constexpr size_t max_observed_associations = 1048576;
    if (entry_count > max_observed_items) return false;
    // Ordered sets give deterministic O(log n) duplicate checks even for
    // attacker-chosen ids; a hash table can still have adversarial collisions.
    std::set<uint32_t> seen_items;
    std::set<uint64_t> seen_associations;

    for (uint32_t i = 0; i < entry_count; ++i) {
        if (p > end || id_size + 1 > end - p) return false;
        const uint32_t item_id = version == 0 ? read_be16u(data.data() + p) : read_be32u(data.data() + p);
        p += id_size;
        if (!seen_items.insert(item_id).second) return false;

        const uint8_t association_count = data[p++];
        if (association_count > max_observed_associations - seen_associations.size()) return false;
        for (uint8_t a = 0; a < association_count; ++a) {
            const size_t association_size = large_index ? 2 : 1;
            if (association_size > end - p) return false;
            const uint32_t raw = large_index ? read_be16u(data.data() + p) : data[p];
            p += association_size;
            const uint32_t property_index = large_index ? (raw & 0x7FFFu) : (raw & 0x7Fu);
            if (property_index == 0 || property_index > property_count) return false;
            const uint64_t association = (static_cast<uint64_t>(item_id) << 32) | property_index;
            if (!seen_associations.insert(association).second) return false;
            out_associations.push_back({ item_id, property_index });
        }
    }

    return p == end;
}

struct neutral_image_orientation {
    int32_t clockwise_rotation_degrees{};
    uint32_t reflection{ LPB_IMAGE_ORIENTATION_REFLECTION_NONE };
};

struct orientation_matrix_2x2 {
    int xx{};
    int xy{};
    int yx{};
    int yy{};
};

orientation_matrix_2x2 multiply_orientation_matrices(
    const orientation_matrix_2x2& left,
    const orientation_matrix_2x2& right) noexcept {
    return {
        left.xx * right.xx + left.xy * right.yx,
        left.xx * right.xy + left.xy * right.yy,
        left.yx * right.xx + left.yy * right.yx,
        left.yx * right.xy + left.yy * right.yy
    };
}

bool canonicalize_orientation_matrix(
    const orientation_matrix_2x2& matrix,
    neutral_image_orientation& out) noexcept {
    // Canonical convention: rotate clockwise first, then optionally reflect
    // horizontally in display coordinates. This uniquely represents all
    // eight right-angle/reflection transforms.
    constexpr orientation_matrix_2x2 clockwise_rotations[] = {
        { 1, 0, 0, 1 },
        { 0, -1, 1, 0 },
        { -1, 0, 0, -1 },
        { 0, 1, -1, 0 }
    };
    constexpr orientation_matrix_2x2 horizontal_reflection{ -1, 0, 0, 1 };
    constexpr int32_t clockwise_degrees[] = { 0, 90, 180, 270 };

    for (size_t rotation_index = 0; rotation_index < 4; ++rotation_index) {
        if (matrix.xx == clockwise_rotations[rotation_index].xx &&
            matrix.xy == clockwise_rotations[rotation_index].xy &&
            matrix.yx == clockwise_rotations[rotation_index].yx &&
            matrix.yy == clockwise_rotations[rotation_index].yy) {
            out.clockwise_rotation_degrees = clockwise_degrees[rotation_index];
            out.reflection = LPB_IMAGE_ORIENTATION_REFLECTION_NONE;
            return true;
        }

        const orientation_matrix_2x2 reflected = multiply_orientation_matrices(
            horizontal_reflection, clockwise_rotations[rotation_index]);
        if (matrix.xx == reflected.xx && matrix.xy == reflected.xy &&
            matrix.yx == reflected.yx && matrix.yy == reflected.yy) {
            out.clockwise_rotation_degrees = clockwise_degrees[rotation_index];
            out.reflection = LPB_IMAGE_ORIENTATION_REFLECTION_HORIZONTAL;
            return true;
        }
    }
    return false;
}

bool normalize_exif_orientation(uint16_t value, neutral_image_orientation& out) noexcept {
    switch (value) {
        case 0:
        case 1: out = { 0, LPB_IMAGE_ORIENTATION_REFLECTION_NONE }; return true;
        case 2: out = { 0, LPB_IMAGE_ORIENTATION_REFLECTION_HORIZONTAL }; return true;
        case 3: out = { 180, LPB_IMAGE_ORIENTATION_REFLECTION_NONE }; return true;
        case 4: out = { 180, LPB_IMAGE_ORIENTATION_REFLECTION_HORIZONTAL }; return true;
        case 5: out = { 90, LPB_IMAGE_ORIENTATION_REFLECTION_HORIZONTAL }; return true;
        case 6: out = { 90, LPB_IMAGE_ORIENTATION_REFLECTION_NONE }; return true;
        case 7: out = { 270, LPB_IMAGE_ORIENTATION_REFLECTION_HORIZONTAL }; return true;
        case 8: out = { 270, LPB_IMAGE_ORIENTATION_REFLECTION_NONE }; return true;
        default: return false;
    }
}

bool parse_exif_orientation_value(
    const uint8_t* tiff_data,
    size_t tiff_size,
    std::optional<uint16_t>& out_orientation) {
    out_orientation.reset();
    if (!tiff_data || tiff_size < 8) return false;

    bool is_big_endian = false;
    if (tiff_data[0] == 0x49 && tiff_data[1] == 0x49 &&
        tiff_data[2] == 0x2A && tiff_data[3] == 0x00) {
        is_big_endian = false;
    } else if (tiff_data[0] == 0x4D && tiff_data[1] == 0x4D &&
        tiff_data[2] == 0x00 && tiff_data[3] == 0x2A) {
        is_big_endian = true;
    } else {
        return false;
    }

    const uint32_t ifd0_offset = is_big_endian
        ? read_be32u(tiff_data + 4)
        : read_le32u(tiff_data + 4);
    if (ifd0_offset < 8 || ifd0_offset >= tiff_size) return false;

    tiff_ifd ifd0{};
    if (!parse_ifd(tiff_data, tiff_size, 0, ifd0_offset, is_big_endian, &ifd0)) return false;

    const tiff_entry* orientation_entry = nullptr;
    for (const auto& entry : ifd0.entries) {
        if (entry.tag != 0x0112) continue;
        if (orientation_entry) return false;
        orientation_entry = &entry;
    }

    if (!orientation_entry) return true;
    if ((orientation_entry->type != 3 && orientation_entry->type != 4) || orientation_entry->count != 1 ||
        orientation_entry->absolute_pos > tiff_size ||
        tiff_size - orientation_entry->absolute_pos < 12) {
        return false;
    }

    if (orientation_entry->count != 1) return false;
    const uint8_t* value = tiff_data + orientation_entry->absolute_pos + 8;
    if (orientation_entry->type == 3) {
        uint16_t val16 = is_big_endian
            ? read_be16u(value)
            : static_cast<uint16_t>(value[0] | (static_cast<uint16_t>(value[1]) << 8));
        out_orientation = (val16 == 0) ? 1 : val16;
    } else if (orientation_entry->type == 4) {
        const uint32_t val32 = is_big_endian ? read_be32u(value) : read_le32u(value);
        if (val32 == 0) out_orientation = 1;
        else if (val32 <= 8) out_orientation = static_cast<uint16_t>(val32);
        else return false;
    } else {
        return false;
    }
    return true;
}

bool parse_jpeg_orientation(
    std::span<const uint8_t> data,
    neutral_image_orientation& out) {
    out = { 0, LPB_IMAGE_ORIENTATION_REFLECTION_NONE };
    if (data.size() < 4 || data[0] != 0xFF || data[1] != 0xD8) return false;

    bool found_exif = false;
    std::optional<uint16_t> exif_orientation;
    size_t p = 2;
    while (p < data.size()) {
        if (data[p] != 0xFF) return false;
        while (p < data.size() && data[p] == 0xFF) ++p;
        if (p >= data.size()) return false;
        const uint8_t marker = data[p++];

        if (marker == 0xDA) { // SOS: all APP metadata must precede image data.
            if (p + 2 > data.size()) return false;
            const uint16_t length = read_be16u(data.data() + p);
            if (length < 2 || length > data.size() - p) return false;
            if (!exif_orientation) return true; // No tag means identity.
            return normalize_exif_orientation(*exif_orientation, out);
        }
        if (marker == 0xD9 || marker == 0x00) return false;
        if (marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7)) continue;
        if (p + 2 > data.size()) return false;

        const uint16_t length = read_be16u(data.data() + p);
        if (length < 2 || length > data.size() - p) return false;
        const size_t payload_start = p + 2;
        const size_t payload_size = length - 2;
        if (marker == 0xE1 && payload_size >= 6 &&
            std::memcmp(data.data() + payload_start, "Exif\0\0", 6) == 0) {
            if (found_exif) return false;
            found_exif = true;
            if (!parse_exif_orientation_value(
                    data.data() + payload_start + 6,
                    payload_size - 6,
                    exif_orientation)) {
                return false;
            }
            if (exif_orientation && *exif_orientation > 8) return false;
        }
        p += length;
    }
    return false;
}

bool is_supported_heif_brand(const uint8_t* brand) noexcept {
    return std::memcmp(brand, "heic", 4) == 0 ||
        std::memcmp(brand, "heix", 4) == 0 ||
        std::memcmp(brand, "heim", 4) == 0 ||
        std::memcmp(brand, "heis", 4) == 0 ||
        std::memcmp(brand, "mif1", 4) == 0 ||
        std::memcmp(brand, "msf1", 4) == 0;
}

bool parse_heif_orientation(
    std::span<const uint8_t> data,
    neutral_image_orientation& out) {
    out = { 0, LPB_IMAGE_ORIENTATION_REFLECTION_NONE };
    std::vector<isobmff_box> top_boxes;
    if (!parse_boxes_strict(data.data(), 0, data.size(), top_boxes) || top_boxes.empty() ||
        top_boxes.front().type != "ftyp") return false;

    const isobmff_box* ftyp = nullptr;
    const isobmff_box* meta = nullptr;
    for (const auto& box : top_boxes) {
        if (box.type == "ftyp") {
            if (ftyp) return false;
            ftyp = &box;
        } else if (box.type == "meta") {
            if (meta) return false;
            meta = &box;
        }
    }
    if (!ftyp || ftyp->body_size < 8 || (ftyp->body_size - 8) % 4 != 0 ||
        !is_supported_heif_brand(data.data() + ftyp->body_start) ||
        !meta || meta->body_size < 4) return false;

    if (data[meta->body_start] != 0 || data[meta->body_start + 1] != 0 ||
        data[meta->body_start + 2] != 0 || data[meta->body_start + 3] != 0) return false;

    std::vector<isobmff_box> meta_children;
    if (!parse_boxes_strict(data.data(), meta->body_start + 4,
            meta->start + meta->size, meta_children)) return false;
    lpb_preservation_observation primary_observation{};
    primary_observation.struct_size = sizeof(primary_observation);
    const uint32_t primary_id = extract_heic_primary_item_id(
        data.data(), meta_children, &primary_observation);
    if (primary_id == 0 || (primary_observation.flags & LPB_POBS_CODESTREAM_ERROR) != 0) return false;

    const isobmff_box* iprp = nullptr;
    for (const auto& child : meta_children) {
        if (child.type != "iprp") continue;
        if (iprp) return false;
        iprp = &child;
    }
    if (!iprp) return true;

    std::vector<isobmff_box> iprp_children;
    if (!parse_boxes_strict(data.data(), iprp->body_start,
            iprp->start + iprp->size, iprp_children)) return false;
    const isobmff_box* ipco = nullptr;
    const isobmff_box* ipma = nullptr;
    for (const auto& child : iprp_children) {
        if (child.type == "ipco") {
            if (ipco) return false;
            ipco = &child;
        } else if (child.type == "ipma") {
            if (ipma) return false;
            ipma = &child;
        }
    }
    if (!ipma) return true; // No item-property associations means no primary transform.
    if (!ipco) return false;

    std::vector<isobmff_box> properties;
    if (!parse_boxes_strict(data.data(), ipco->body_start,
            ipco->start + ipco->size, properties)) return false;
    std::vector<ipma_association> associations;
    if (!parse_ipma_box(data, *ipma, properties.size(), associations)) return false;

    std::vector<const isobmff_box*> primary_transforms;
    for (const auto& association : associations) {
        if (association.item_id != primary_id) continue;
        const isobmff_box& property = properties[association.property_index - 1];
        if (property.type == "irot" || property.type == "imir") {
            primary_transforms.push_back(&property);
        }
    }

    bool saw_irot = false;
    bool saw_imir = false;
    orientation_matrix_2x2 accumulated{ 1, 0, 0, 1 };
    for (const isobmff_box* property : primary_transforms) {
        if (!property || property->body_size != 1) return false;
        const uint8_t raw = data[property->body_start];
        orientation_matrix_2x2 transform{};
        if (property->type == "irot") {
            if (saw_irot || (raw & 0xFCu) != 0) return false;
            saw_irot = true;
            // ISO/IEC 23008-12 encodes counter-clockwise quarter-turns.
            switch (raw & 0x03u) {
                case 0: transform = { 1, 0, 0, 1 }; break;
                case 1: transform = { 0, 1, -1, 0 }; break;
                case 2: transform = { -1, 0, 0, -1 }; break;
                case 3: transform = { 0, -1, 1, 0 }; break;
                default: return false;
            }
        } else {
            if (saw_imir || (raw & 0xFEu) != 0) return false;
            saw_imir = true;
            // axis=1 mirrors horizontally; axis=0 mirrors vertically.
            transform = (raw & 0x01u) != 0
                ? orientation_matrix_2x2{ -1, 0, 0, 1 }
                : orientation_matrix_2x2{ 1, 0, 0, -1 };
        }
        // HEIF applies primary-associated property transforms in association
        // order. With column vectors, each later property left-multiplies the
        // transform accumulated from earlier properties.
        accumulated = multiply_orientation_matrices(transform, accumulated);
    }

    return canonicalize_orientation_matrix(accumulated, out);
}

bool extract_heic_item_payload(
    const uint8_t* data,
    size_t data_size,
    size_t iloc_body,
    size_t iloc_size,
    const isobmff_box* idat,
    uint32_t target_item_id,
    std::vector<uint8_t>& out_payload) {
    if (!data || iloc_body > data_size || iloc_size > data_size - iloc_body || iloc_size < 8) return false;
    size_t p = iloc_body;
    const size_t end = iloc_body + iloc_size;

    const uint8_t ver = data[p++];
    if (ver > 2 || p + 3 > end) return false;
    // iloc is a FullBox, and this implementation does not support reserved flags.
    if (data[p] != 0 || data[p + 1] != 0 || data[p + 2] != 0) return false;
    p += 3;

    if (p + 2 > end) return false;
    const uint8_t b1 = data[p++];
    const uint8_t b2 = data[p++];
    const uint8_t offset_size = (b1 >> 4) & 0x0F;
    const uint8_t length_size = b1 & 0x0F;
    const uint8_t base_offset_size = (b2 >> 4) & 0x0F;
    const uint8_t index_size = (ver == 1 || ver == 2) ? (b2 & 0x0F) : 0;
    if (ver == 0 && (b2 & 0x0F) != 0) return false;

    const auto valid_sz = [](uint8_t s) noexcept { return s == 0 || s == 4 || s == 8; };
    if (!valid_sz(offset_size) || !valid_sz(length_size) ||
        !valid_sz(base_offset_size) || !valid_sz(index_size)) return false;

    uint32_t item_count = 0;
    if (ver < 2) {
        if (p + 2 > end) return false;
        item_count = read_be16u(data + p);
        p += 2;
    } else {
        if (p + 4 > end) return false;
        item_count = read_be32u(data + p);
        p += 4;
    }

    bool found_target = false;
    uint64_t target_offset = 0;
    uint64_t target_length = 0;
    const auto read_uint_sz = [&](uint8_t sz, uint64_t& value) noexcept {
        if (sz > 8 || p > end || sz > end - p) return false;
        value = 0;
        for (uint8_t i = 0; i < sz; ++i) {
            if (value > (std::numeric_limits<uint64_t>::max() >> 8)) return false;
            value = (value << 8) | data[p++];
        }
        return true;
    };

    for (uint32_t i = 0; i < item_count; ++i) {
        if (p > end || (ver < 2 ? 2u : 4u) > end - p) return false;
        const uint32_t item_id = ver < 2 ? read_be16u(data + p) : read_be32u(data + p);
        p += ver < 2 ? 2 : 4;

        uint16_t construction_method = 0;
        if (ver == 1 || ver == 2) {
            if (p + 2 > end) return false;
            construction_method = read_be16u(data + p);
            p += 2;
            if ((construction_method & 0xFFF0u) != 0 || construction_method > 1) return false;
        }

        if (p + 2 > end) return false;
        const uint16_t data_reference_index = read_be16u(data + p);
        p += 2;
        if (data_reference_index != 0) return false;

        uint64_t base_offset = 0;
        if (!read_uint_sz(base_offset_size, base_offset)) return false;
        if (p + 2 > end) return false;
        const uint16_t extent_count = read_be16u(data + p);
        p += 2;
        if (item_id == target_item_id && (found_target || extent_count != 1)) return false;

        for (uint16_t e = 0; e < extent_count; ++e) {
            if ((ver == 1 || ver == 2) && index_size > 0) {
                uint64_t ignored_index = 0;
                if (!read_uint_sz(index_size, ignored_index)) return false;
            }
            uint64_t extent_offset = 0;
            uint64_t extent_length = 0;
            if (!read_uint_sz(offset_size, extent_offset) || !read_uint_sz(length_size, extent_length)) return false;
            const uint64_t owner_start = construction_method == 1 ? (idat ? idat->body_start : 0) : 0;
            const uint64_t owner_size = construction_method == 1 ? (idat ? idat->body_size : 0) : data_size;
            if (construction_method == 1 && !idat) return false;
            if (base_offset > owner_size || extent_offset > owner_size - base_offset ||
                extent_length > owner_size - base_offset - extent_offset) return false;
            if (item_id == target_item_id) {
                if (extent_length == 0) return false;
                target_offset = owner_start + base_offset + extent_offset;
                target_length = extent_length;
                found_target = true;
            }
        }
    }

    if (!found_target || p != end || target_offset > data_size || target_length > data_size - target_offset) return false;
    out_payload.assign(data + target_offset, data + target_offset + target_length);
    return !out_payload.empty();
}

uint32_t extract_heic_primary_item_id(const uint8_t* data, const std::vector<isobmff_box>& meta_children, lpb_preservation_observation* out) {
    const isobmff_box* pitm = nullptr;
    for (const auto& b : meta_children) {
        if (b.type == "pitm") {
            if (pitm) {
                out->flags |= LPB_POBS_CODESTREAM_ERROR; // Duplicate pitm rejected
                return 0;
            }
            pitm = &b;
        }
    }
    if (!pitm) {
        out->flags |= LPB_POBS_CODESTREAM_ERROR; // Missing pitm rejected
        return 0;
    }
    if (pitm->body_size < 4) {
        out->flags |= LPB_POBS_CODESTREAM_ERROR; // Malformed pitm
        return 0;
    }
    uint8_t ver = data[pitm->body_start];
    if (data[pitm->body_start + 1] != 0 || data[pitm->body_start + 2] != 0 || data[pitm->body_start + 3] != 0) {
        out->flags |= LPB_POBS_CODESTREAM_ERROR;
        return 0;
    }
    if (ver == 0 && pitm->body_size == 6) {
        uint32_t id = read_be16u(data + pitm->body_start + 4);
        if (id == 0) {
            out->flags |= LPB_POBS_CODESTREAM_ERROR;
            return 0;
        }
        return id;
    } else if (ver == 1 && pitm->body_size == 8) {
        uint32_t id = read_be32u(data + pitm->body_start + 4);
        if (id == 0) {
            out->flags |= LPB_POBS_CODESTREAM_ERROR;
            return 0;
        }
        return id;
    }
    out->flags |= LPB_POBS_CODESTREAM_ERROR;
    return 0;
}

void observe_heic_codestream(std::span<const uint8_t> data, const std::vector<isobmff_box>& meta_children, uint32_t primary_id, lpb_preservation_observation* out) {
    if (primary_id == 0) {
        out->flags |= LPB_POBS_CODESTREAM_ERROR;
        return;
    }

    const isobmff_box* iloc = nullptr;
    for (const auto& b : meta_children) {
        if (b.type == "iloc") {
            if (iloc) {
                out->flags |= LPB_POBS_CODESTREAM_ERROR;
                return;
            }
            iloc = &b;
        }
    }
    if (!iloc) {
        out->flags |= LPB_POBS_CODESTREAM_ERROR;
        return;
    }

    const isobmff_box* idat = nullptr;
    for (const auto& b : meta_children) {
        if (b.type == "idat") {
            if (idat) {
                out->flags |= LPB_POBS_CODESTREAM_ERROR;
                return;
            }
            idat = &b;
        }
    }

    std::vector<uint8_t> payload;
    if (extract_heic_item_payload(data.data(), data.size(), iloc->body_start, iloc->body_size, idat, primary_id, payload)) {
        uint8_t hash[32];
        lpb::crypto::sha256_buffer(payload.data(), payload.size(), hash);
        sha256_to_hex_upper(hash, out->image_codestream_sha256);
    } else {
        out->flags |= LPB_POBS_CODESTREAM_ERROR;
    }
}

void observe_heic_icc(std::span<const uint8_t> data, const std::vector<isobmff_box>& meta_children, uint32_t primary_id, lpb_preservation_observation* out) {
    const isobmff_box* iprp = nullptr;
    for (const auto& b : meta_children) {
        if (b.type == "iprp") {
            if (iprp) {
                out->flags |= LPB_POBS_ICC_PARSE_ERROR; // Duplicate iprp rejected
                return;
            }
            iprp = &b;
        }
    }
    if (!iprp) {
        for (const auto& b : meta_children) {
            if (b.type == "ipma") {
                out->flags |= LPB_POBS_ICC_PARSE_ERROR;
                return;
            }
        }
        return;
    }
    if (iprp->body_size < 8) {
        out->flags |= LPB_POBS_ICC_PARSE_ERROR;
        return;
    }

    std::vector<isobmff_box> iprp_children;
    if (!parse_boxes_strict(data.data(), iprp->body_start, iprp->start + iprp->size, iprp_children)) {
        out->flags |= LPB_POBS_ICC_PARSE_ERROR;
        return;
    }
    const isobmff_box* ipco = nullptr;
    const isobmff_box* ipma = nullptr;
    for (const auto& b : iprp_children) {
        if (b.type == "ipco") {
            if (ipco) {
                out->flags |= LPB_POBS_ICC_PARSE_ERROR; // Duplicate ipco rejected
                return;
            }
            ipco = &b;
        } else if (b.type == "ipma") {
            if (ipma) {
                out->flags |= LPB_POBS_ICC_PARSE_ERROR; // Duplicate ipma rejected
                return;
            }
            ipma = &b;
        }
    }
    for (const auto& b : meta_children) {
        if (b.type == "ipma") {
            if (ipma) {
                out->flags |= LPB_POBS_ICC_PARSE_ERROR; // Duplicate ipma across iprp and meta, or multiple in meta
                return;
            }
            ipma = &b;
        }
    }

    if (!ipco) {
        if (ipma) out->flags |= LPB_POBS_ICC_PARSE_ERROR;
        return;
    }
    if (ipco->body_size == 0) {
        if (ipma) out->flags |= LPB_POBS_ICC_PARSE_ERROR;
        return;
    }

    std::vector<isobmff_box> prop_boxes;
    if (!parse_boxes_strict(data.data(), ipco->body_start, ipco->start + ipco->size, prop_boxes)) {
        out->flags |= LPB_POBS_ICC_PARSE_ERROR;
        return;
    }
    std::vector<std::pair<size_t, const isobmff_box*>> colr_props;
    for (size_t i = 0; i < prop_boxes.size(); ++i) {
        if (prop_boxes[i].type == "colr") {
            colr_props.push_back({ i + 1, &prop_boxes[i] });
        }
    }

    std::vector<ipma_association> associations;
    if (ipma && !parse_ipma_box(data, *ipma, prop_boxes.size(), associations)) {
        out->flags |= LPB_POBS_ICC_PARSE_ERROR;
        return;
    }

    if (colr_props.empty()) return;

    // Colr properties exist, so we MUST verify ownership for primary_id via ipma
    if (primary_id == 0 || !ipma || ipma->body_size < 8) {
        out->flags |= LPB_POBS_ICC_PARSE_ERROR;
        return;
    }

    std::vector<const isobmff_box*> matching_colrs;
    for (const auto& cp : colr_props) {
        size_t matches = 0;
        for (const auto& association : associations) {
            if (association.item_id == primary_id && association.property_index == cp.first) ++matches;
        }
        if (matches > 1) {
            // Duplicate association to the same colr property
            out->flags |= LPB_POBS_ICC_PARSE_ERROR;
            return;
        }
        if (matches == 1) {
            matching_colrs.push_back(cp.second);
        }
    }

    if (matching_colrs.size() != 1) {
        out->flags |= LPB_POBS_ICC_PARSE_ERROR;
        return;
    }

    const isobmff_box* target_colr = matching_colrs[0];
    if (target_colr->body_size < 4 ||
        target_colr->body_start > data.size() ||
        target_colr->body_size > data.size() - target_colr->body_start) {
        out->flags |= LPB_POBS_ICC_PARSE_ERROR;
        return;
    }

    const uint8_t* color_type = data.data() + target_colr->body_start;
    const size_t profile_offset = target_colr->body_start + 4;
    const size_t profile_size = target_colr->body_size - 4;
    const bool has_icc_profile =
        std::memcmp(color_type, "prof", 4) == 0 ||
        std::memcmp(color_type, "rICC", 4) == 0;
    if (!has_icc_profile) {
        if (std::memcmp(color_type, "nclx", 4) != 0) {
            out->flags |= LPB_POBS_ICC_PARSE_ERROR;
        }
        return;
    }
    if (profile_size == 0) {
        out->flags |= LPB_POBS_ICC_PARSE_ERROR;
        return;
    }

    // JPEG observes the concatenated ICC_PROFILE payload, not APP2 framing.
    // Hash the HEIF prof/rICC payload only as well, so a byte-preserved profile
    // has the same project-owned fingerprint across JPEG <-> HEIC containers.
    uint8_t hash[32];
    lpb::crypto::sha256_buffer(data.data() + profile_offset, profile_size, hash);
    sha256_to_hex_upper(hash, out->icc_sha256);
    out->flags |= LPB_POBS_HAS_ICC;
}

std::string extract_heic_item_aux_type(
    std::span<const uint8_t> data,
    const std::vector<isobmff_box>& meta_children,
    uint32_t aux_item_id,
    bool* out_auxc_ipma_proof,
    bool* out_ipma_valid)
{
    if (out_auxc_ipma_proof) *out_auxc_ipma_proof = false;
    if (out_ipma_valid) *out_ipma_valid = true;
    // GainMap classification is authoritative only through iprp -> ipco(auxC)
    // plus a complete ipma association.  iinf names/content types are not a
    // semantic proof and must never be used as a fallback.
    const isobmff_box* iprp = nullptr;
    for (const auto& b : meta_children) {
        if (b.type == "iprp") {
            if (iprp) {
                if (out_ipma_valid) *out_ipma_valid = false;
                return "";
            }
            iprp = &b;
        }
    }
    if (!iprp) return "";
    if (iprp->body_size == 0) return "";

    isobmff_box ipco{};
    bool has_ipco = false;
    std::vector<isobmff_box> ipma_boxes;
    std::vector<isobmff_box> iprp_children;
    if (!parse_boxes_strict(data.data(), iprp->body_start, iprp->start + iprp->size, iprp_children)) {
        if (out_ipma_valid) *out_ipma_valid = false;
        return "";
    }
    for (const auto& b : iprp_children) {
        if (b.type == "ipco") {
            if (has_ipco) {
                if (out_ipma_valid) *out_ipma_valid = false;
                return "";
            }
            ipco = b;
            has_ipco = true;
        } else if (b.type == "ipma") {
            ipma_boxes.push_back(b);
        }
    }
    for (const auto& b : meta_children) {
        if (b.type == "ipma") {
            ipma_boxes.push_back(b);
        }
    }

    if (!has_ipco) return "";
    std::vector<isobmff_box> prop_boxes;
    if (!parse_boxes_strict(data.data(), ipco.body_start, ipco.start + ipco.size, prop_boxes)) {
        if (out_ipma_valid) *out_ipma_valid = false;
        return "";
    }
    std::vector<std::pair<size_t, std::string>> auxc_props;
    for (size_t i = 0; i < prop_boxes.size(); ++i) {
        const auto& prop = prop_boxes[i];
        if (prop.type != "auxC") continue;
        if (prop.body_size < 5) {
            if (out_ipma_valid) *out_ipma_valid = false;
            return "";
        }
        const size_t body = prop.body_start;
        const size_t end = prop.start + prop.size;
        if (data[body] != 0 || data[body + 1] != 0 || data[body + 2] != 0 || data[body + 3] != 0) {
            if (out_ipma_valid) *out_ipma_valid = false;
            return "";
        }
        size_t p = body + 4;
        const size_t text_start = p;
        while (p < end && data[p] != 0) ++p;
        if (p == end || p == text_start) {
            if (out_ipma_valid) *out_ipma_valid = false;
            return "";
        }
        // Some producer writers leave zero padding after the required
        // terminator when replacing a longer auxiliary_type in-place.  It is
        // safe to accept only zero padding; any non-zero trailing bytes are a
        // malformed auxC proof.
        for (size_t trailing = p + 1; trailing < end; ++trailing) {
            if (data[trailing] != 0) {
                if (out_ipma_valid) *out_ipma_valid = false;
                return "";
            }
        }
        auxc_props.push_back({ i + 1, std::string(reinterpret_cast<const char*>(data.data() + text_start), p - text_start) });
    }

    if (auxc_props.empty()) return "";
    if (ipma_boxes.size() > 1) {
        if (out_ipma_valid) *out_ipma_valid = false;
        return "";
    }
    if (ipma_boxes.empty()) return auxc_props.size() == 1 ? auxc_props.front().second : "";

    std::vector<ipma_association> associations;
    if (!parse_ipma_box(data, ipma_boxes.front(), prop_boxes.size(), associations)) {
        if (out_ipma_valid) *out_ipma_valid = false;
        return "";
    }
    std::string resolved_type;
    size_t matched = 0;
    for (const auto& association : associations) {
        if (association.item_id != aux_item_id) continue;
        for (const auto& ap : auxc_props) {
            if (ap.first == association.property_index) {
                resolved_type = ap.second;
                ++matched;
            }
        }
    }
    if (matched != 1) {
        // This is diagnostic type text only.  It is deliberately not marked as
        // an ipma proof, so it can never classify a GainMap on its own.
        return auxc_props.size() == 1 ? auxc_props.front().second : "";
    }
    if (out_auxc_ipma_proof) *out_auxc_ipma_proof = true;
    return resolved_type;
}

void observe_heic_aux(std::span<const uint8_t> data, const std::vector<isobmff_box>& meta_children, uint32_t primary_id, lpb_preservation_observation* out) {
    if (primary_id == 0) return;

    const isobmff_box* iref = nullptr;
    for (const auto& b : meta_children) {
        if (b.type == "iref") {
            if (iref) {
                out->flags |= (LPB_POBS_HAS_HEIC_AUX | LPB_POBS_HEIC_AUX_AMBIGUOUS);
                return;
            }
            iref = &b;
        }
    }
    if (!iref) return;
    if (iref->body_size < 4) {
        out->flags |= (LPB_POBS_HAS_HEIC_AUX | LPB_POBS_HEIC_AUX_AMBIGUOUS);
        return;
    }

    uint8_t iref_ver = data[iref->body_start];
    if (iref_ver > 1 || data[iref->body_start + 1] != 0 ||
        data[iref->body_start + 2] != 0 || data[iref->body_start + 3] != 0) {
        out->flags |= (LPB_POBS_HAS_HEIC_AUX | LPB_POBS_HEIC_AUX_AMBIGUOUS);
        return;
    }

    std::vector<isobmff_box> iref_children;
    if (!parse_boxes_strict(data.data(), iref->body_start + 4, iref->start + iref->size, iref_children)) {
        out->flags |= (LPB_POBS_HAS_HEIC_AUX | LPB_POBS_HEIC_AUX_AMBIGUOUS);
        return;
    }
    struct aux_rel {
        uint32_t from_id;
        uint32_t to_id;
        uint32_t aux_id;
    };
    std::vector<aux_rel> candidate_relations;
    std::vector<std::pair<uint32_t, uint32_t>> seen_pairs;
    bool duplicate_found = false;
    bool invalid_rel = false;

    for (const auto& ref_box : iref_children) {
        if (ref_box.type == "auxl") {
            size_t p = ref_box.body_start;
            size_t end = ref_box.start + ref_box.size;

            if (iref_ver == 0) {
                if (p + 4 > end) {
                    out->flags |= (LPB_POBS_HAS_HEIC_AUX | LPB_POBS_HEIC_AUX_AMBIGUOUS);
                    return;
                }
                uint32_t from_id = read_be16u(data.data() + p);
                uint16_t ref_count = read_be16u(data.data() + p + 2);
                p += 4;
                if (p + static_cast<size_t>(ref_count) * 2 > end) {
                    out->flags |= (LPB_POBS_HAS_HEIC_AUX | LPB_POBS_HEIC_AUX_AMBIGUOUS);
                    return;
                }
                for (uint16_t r = 0; r < ref_count; ++r) {
                    uint32_t to_id = read_be16u(data.data() + p);
                    p += 2;
                    if (from_id == 0 || to_id == 0 || from_id == to_id) {
                        invalid_rel = true;
                    }
                    if (from_id == primary_id || to_id == primary_id) {
                        auto pair = std::make_pair(from_id, to_id);
                        if (std::find(seen_pairs.begin(), seen_pairs.end(), pair) != seen_pairs.end()) {
                            duplicate_found = true;
                        }
                        seen_pairs.push_back(pair);
                        uint32_t aux_id = (from_id == primary_id) ? to_id : from_id;
                        candidate_relations.push_back({ from_id, to_id, aux_id });
                    }
                    if (from_id != primary_id && to_id == primary_id && ref_count > 1) {
                        invalid_rel = true;
                    }
                }
                if (p != end) invalid_rel = true;
            } else if (iref_ver == 1) {
                if (p + 6 > end) {
                    out->flags |= (LPB_POBS_HAS_HEIC_AUX | LPB_POBS_HEIC_AUX_AMBIGUOUS);
                    return;
                }
                uint32_t from_id = read_be32u(data.data() + p);
                uint16_t ref_count = read_be16u(data.data() + p + 4);
                p += 6;
                if (p + static_cast<size_t>(ref_count) * 4 > end) {
                    out->flags |= (LPB_POBS_HAS_HEIC_AUX | LPB_POBS_HEIC_AUX_AMBIGUOUS);
                    return;
                }
                for (uint16_t r = 0; r < ref_count; ++r) {
                    uint32_t to_id = read_be32u(data.data() + p);
                    p += 4;
                    if (from_id == 0 || to_id == 0 || from_id == to_id) {
                        invalid_rel = true;
                    }
                    if (from_id == primary_id || to_id == primary_id) {
                        auto pair = std::make_pair(from_id, to_id);
                        if (std::find(seen_pairs.begin(), seen_pairs.end(), pair) != seen_pairs.end()) {
                            duplicate_found = true;
                        }
                        seen_pairs.push_back(pair);
                        uint32_t aux_id = (from_id == primary_id) ? to_id : from_id;
                        candidate_relations.push_back({ from_id, to_id, aux_id });
                    }
                    if (from_id != primary_id && to_id == primary_id && ref_count > 1) {
                        invalid_rel = true;
                    }
                }
                if (p != end) invalid_rel = true;
            }
        }
    }

    if (duplicate_found || invalid_rel) {
        out->flags |= (LPB_POBS_HAS_HEIC_AUX | LPB_POBS_HEIC_AUX_AMBIGUOUS);
        return;
    }

    if (candidate_relations.empty()) {
        return;
    }

    std::vector<uint32_t> seen_aux_ids;
    for (const auto& rel : candidate_relations) {
        if (std::find(seen_aux_ids.begin(), seen_aux_ids.end(), rel.aux_id) != seen_aux_ids.end()) {
            out->flags |= (LPB_POBS_HAS_HEIC_AUX | LPB_POBS_HEIC_AUX_AMBIGUOUS);
            return;
        }
        seen_aux_ids.push_back(rel.aux_id);
    }

    struct resolved_candidate {
        aux_rel rel;
        std::string aux_type;
        bool is_gainmap;
    };
    std::vector<resolved_candidate> resolved;
    std::vector<resolved_candidate> gainmap_candidates;

    for (const auto& rel : candidate_relations) {
        bool auxc_ipma_proof = false;
        bool ipma_valid = true;
        std::string aux_type = extract_heic_item_aux_type(
            data, meta_children, rel.aux_id, &auxc_ipma_proof, &ipma_valid);
        if (!ipma_valid) {
            out->flags |= (LPB_POBS_HAS_HEIC_AUX | LPB_POBS_HEIC_AUX_AMBIGUOUS);
            return;
        }
        const bool is_gainmap = auxc_ipma_proof &&
            aux_type == "urn:com:apple:photo:2020:aux:hdrgainmap";
        resolved_candidate rc{ rel, std::move(aux_type), is_gainmap };
        if (is_gainmap) {
            gainmap_candidates.push_back(rc);
        }
        resolved.push_back(std::move(rc));
    }

    if (gainmap_candidates.size() > 1) {
        out->flags |= (LPB_POBS_HAS_HEIC_AUX | LPB_POBS_HEIC_AUX_AMBIGUOUS);
        return;
    }

    const resolved_candidate* selected = nullptr;
    if (gainmap_candidates.size() == 1) {
        selected = &gainmap_candidates[0];
    } else if (resolved.size() == 1) {
        selected = &resolved[0];
    } else {
        return;
    }

    const auto& rel = selected->rel;
    out->heic_primary_item_id = primary_id;
    out->heic_aux_item_id = rel.aux_id;
    out->heic_aux_from_item_id = rel.from_id;
    out->heic_aux_to_item_id = rel.to_id;

    const isobmff_box* iloc = nullptr;
    for (const auto& b : meta_children) {
        if (b.type == "iloc") {
            iloc = &b;
            break;
        }
    }

    if (!iloc) {
        out->flags |= (LPB_POBS_HAS_HEIC_AUX | LPB_POBS_HEIC_AUX_AMBIGUOUS);
        return;
    }

    const isobmff_box* idat = nullptr;
    for (const auto& b : meta_children) {
        if (b.type == "idat") {
            if (idat) {
                out->flags |= (LPB_POBS_HAS_HEIC_AUX | LPB_POBS_HEIC_AUX_AMBIGUOUS);
                return;
            }
            idat = &b;
        }
    }

    std::vector<uint8_t> aux_payload;
    if (!extract_heic_item_payload(data.data(), data.size(), iloc->body_start, iloc->body_size, idat, rel.aux_id, aux_payload)) {
        out->flags |= (LPB_POBS_HAS_HEIC_AUX | LPB_POBS_HEIC_AUX_AMBIGUOUS);
        return;
    }

    uint8_t hash[32];
    lpb::crypto::sha256_buffer(aux_payload.data(), aux_payload.size(), hash);
    sha256_to_hex_upper(hash, out->heic_aux_item_sha256);

    if (!selected->aux_type.empty()) {
        size_t copy_len = std::min(selected->aux_type.size(), sizeof(out->heic_aux_type) - 1);
        std::memcpy(out->heic_aux_type, selected->aux_type.c_str(), copy_len);
        out->heic_aux_type[copy_len] = '\0';
    }

    out->flags |= LPB_POBS_HAS_HEIC_AUX;
    if (selected->is_gainmap) out->flags |= LPB_POBS_HAS_HEIC_GAINMAP_SEMANTIC;
}

void observe_jpeg(lpb_context* context, std::span<const uint8_t> data, lpb_source_protocol protocol_hint, lpb_preservation_observation* out) {
    observe_jpeg_codestream(data, out);
    if (lpb_context_check_cancelled(context) != LPB_RESULT_OK) return;

    observe_jpeg_exif(data, protocol_hint, out);
    if (lpb_context_check_cancelled(context) != LPB_RESULT_OK) return;

    observe_jpeg_icc(data, out);
    if (lpb_context_check_cancelled(context) != LPB_RESULT_OK) return;

    observe_jpeg_xmp(data, out);
    if (lpb_context_check_cancelled(context) != LPB_RESULT_OK) return;

    observe_jpeg_extended_xmp(data, out);
}

void observe_heic(lpb_context* context, std::span<const uint8_t> data, lpb_source_protocol protocol_hint, lpb_preservation_observation* out) {
    std::vector<isobmff_box> top_boxes;
    if (!parse_boxes_strict(data.data(), 0, data.size(), top_boxes)) {
        out->flags |= LPB_POBS_CODESTREAM_ERROR;
        return;
    }
    const isobmff_box* meta = nullptr;
    for (const auto& b : top_boxes) {
        if (b.type == "meta") {
            if (meta) {
                out->flags |= LPB_POBS_CODESTREAM_ERROR;
                return;
            }
            meta = &b;
        }
    }

    if (!meta || meta->body_size < 4) {
        out->flags |= LPB_POBS_CODESTREAM_ERROR;
        return;
    }
    if (data[meta->body_start] != 0 || data[meta->body_start + 1] != 0 ||
        data[meta->body_start + 2] != 0 || data[meta->body_start + 3] != 0) {
        out->flags |= LPB_POBS_CODESTREAM_ERROR;
        return;
    }

    std::vector<isobmff_box> meta_children;
    if (!parse_boxes_strict(data.data(), meta->body_start + 4, meta->start + meta->size, meta_children)) {
        out->flags |= LPB_POBS_CODESTREAM_ERROR;
        // The region is not authoritative and no facts are consumed.  Keep a
        // conservative ambiguity marker when a structurally recognizable iref
        // prefix was present, so callers do not mistake the failure for a
        // clean "no auxiliary" result.
        const auto partial_children = parse_boxes(data.data(), meta->body_start + 4, meta->start + meta->size);
        for (const auto& child : partial_children) {
            if (child.type == "iref") {
                out->flags |= (LPB_POBS_HAS_HEIC_AUX | LPB_POBS_HEIC_AUX_AMBIGUOUS);
                break;
            }
        }
        return;
    }
    uint32_t primary_id = extract_heic_primary_item_id(data.data(), meta_children, out);
    out->heic_primary_item_id = primary_id;

    observe_heic_codestream(data, meta_children, primary_id, out);
    if (lpb_context_check_cancelled(context) != LPB_RESULT_OK) return;

    // Exif item
    uint64_t exif_offset = 0;
    uint64_t exif_len = 0;
    const lpb_result exif_result = lpb_heif_locate_exif_item(context, data.data(), data.size(), &exif_offset, &exif_len);
    if (exif_result == LPB_RESULT_OK) {
        if (exif_offset < data.size() && exif_len > 4 && exif_offset + exif_len <= data.size()) {
            size_t item_start = static_cast<size_t>(exif_offset);
            size_t item_len = static_cast<size_t>(exif_len);
            uint32_t tiff_hdr_off = read_be32u(data.data() + item_start);

            size_t candidate_starts[] = {
                item_start + 4 + tiff_hdr_off,
                item_start + 10,
                item_start + 4,
                item_start
            };

            for (size_t tiff_start : candidate_starts) {
                if (tiff_start + 4 <= item_start + item_len) {
                    bool is_tiff = (data[tiff_start] == 0x49 && data[tiff_start + 1] == 0x49 && data[tiff_start + 2] == 0x2A && data[tiff_start + 3] == 0x00) ||
                                  (data[tiff_start] == 0x4D && data[tiff_start + 1] == 0x4D && data[tiff_start + 2] == 0x00 && data[tiff_start + 3] == 0x2A);
                    if (is_tiff) {
                        observe_tiff_common(data.data() + tiff_start, (item_start + item_len) - tiff_start, protocol_hint, out);
                        break;
                    }
                }
            }
        }
    } else if (!last_error_is_confirmed_absent(context)) {
        out->flags |= LPB_POBS_EXIF_PARSE_ERROR;
    }
    if (lpb_context_check_cancelled(context) != LPB_RESULT_OK) return;

    observe_heic_icc(data, meta_children, primary_id, out);
    if (lpb_context_check_cancelled(context) != LPB_RESULT_OK) return;

    // XMP item
    uint64_t xmp_offset = 0;
    uint64_t xmp_len = 0;
    const lpb_result xmp_result = lpb_heif_locate_xmp_item(context, data.data(), data.size(), &xmp_offset, &xmp_len);
    if (xmp_result == LPB_RESULT_OK) {
        if (xmp_offset < data.size() && xmp_len > 0 && xmp_offset + xmp_len <= data.size()) {
            std::string_view xml_text(reinterpret_cast<const char*>(data.data() + xmp_offset), static_cast<size_t>(xmp_len));
            observe_xmp_common(xml_text, out);
        }
    } else if (!last_error_is_confirmed_absent(context)) {
        out->flags |= LPB_POBS_XMP_MALFORMED;
    }
    if (lpb_context_check_cancelled(context) != LPB_RESULT_OK) return;

    observe_heic_aux(data, meta_children, primary_id, out);
}

} // namespace

lpb_result lpb_media_capture_preservation_observation(
    lpb_context* context,
    const char* media_path,
    lpb_source_protocol protocol_hint,
    lpb_image_container container_hint,
    lpb_preservation_observation* out_observation,
    bool share_existing_writer) noexcept
try {
    if (!context || !media_path || !out_observation) return LPB_RESULT_INVALID_ARGUMENT;
    if (out_observation->struct_size < sizeof(lpb_preservation_observation)) return LPB_RESULT_INVALID_ARGUMENT;

    if (lpb_context_check_cancelled(context) != LPB_RESULT_OK) return LPB_RESULT_CANCELLED;

    uint32_t saved_size = out_observation->struct_size;
    std::memset(out_observation, 0, sizeof(lpb_preservation_observation));
    out_observation->struct_size = saved_size;

    bool is_video = (container_hint == LPB_IMAGE_CONTAINER_UNKNOWN);
    if (is_video) {
        observe_video_mdat(context, media_path, out_observation);
        return LPB_RESULT_OK;
    }

    std::vector<uint8_t> data;
    if (!read_file_binary(media_path, data, share_existing_writer)) {
        set_error(context, "Failed to read media file for preservation observation");
        return LPB_RESULT_INTERNAL_ERROR;
    }

    bool is_jpeg = (container_hint == LPB_IMAGE_CONTAINER_JPEG) ||
                   (data.size() >= 2 && data[0] == 0xFF && data[1] == 0xD8);
    bool is_heic = !is_jpeg && ((container_hint == LPB_IMAGE_CONTAINER_HEIC) ||
                   (data.size() >= 12 && data[4] == 'f' && data[5] == 't' && data[6] == 'y' && data[7] == 'p'));

    if (is_jpeg) {
        observe_jpeg(context, data, protocol_hint, out_observation);
    } else if (is_heic) {
        observe_heic(context, data, protocol_hint, out_observation);
    }

    return LPB_RESULT_OK;
}
catch (...) {
    if (out_observation && out_observation->struct_size >= sizeof(lpb_preservation_observation)) {
        const uint32_t saved_size = out_observation->struct_size;
        std::memset(out_observation, 0, sizeof(*out_observation));
        out_observation->struct_size = saved_size;
    }
    set_error(context, "Preservation observation failed inside the native exception boundary");
    return LPB_RESULT_INTERNAL_ERROR;
}

lpb_result lpb_media_capture_preservation_observation_bytes(
    lpb_context* context,
    std::span<const uint8_t> media_bytes,
    lpb_source_protocol protocol_hint,
    lpb_image_container container_hint,
    lpb_preservation_observation* out_observation) noexcept
try {
    if (!context || media_bytes.empty() || !out_observation ||
        (container_hint != LPB_IMAGE_CONTAINER_JPEG && container_hint != LPB_IMAGE_CONTAINER_HEIC))
        return LPB_RESULT_INVALID_ARGUMENT;
    if (out_observation->struct_size < sizeof(lpb_preservation_observation)) return LPB_RESULT_INVALID_ARGUMENT;
    if (lpb_context_check_cancelled(context) != LPB_RESULT_OK) return LPB_RESULT_CANCELLED;

    const uint32_t saved_size = out_observation->struct_size;
    std::memset(out_observation, 0, sizeof(lpb_preservation_observation));
    out_observation->struct_size = saved_size;

    if (container_hint == LPB_IMAGE_CONTAINER_JPEG) {
        observe_jpeg(context, media_bytes, protocol_hint, out_observation);
    } else {
        observe_heic(context, media_bytes, protocol_hint, out_observation);
    }
    return LPB_RESULT_OK;
}
catch (...) {
    if (out_observation && out_observation->struct_size >= sizeof(lpb_preservation_observation)) {
        const uint32_t saved_size = out_observation->struct_size;
        std::memset(out_observation, 0, sizeof(*out_observation));
        out_observation->struct_size = saved_size;
    }
    set_error(context, "Preservation observation failed inside the native exception boundary");
    return LPB_RESULT_INTERNAL_ERROR;
}

extern "C" {

LPB_API lpb_result LPB_CALL lpb_capture_preservation_observation(
    lpb_context* context,
    const char* media_path,
    lpb_source_protocol protocol_hint,
    lpb_image_container container_hint,
    lpb_preservation_observation* out_observation)
{
    return lpb_media_capture_preservation_observation(context, media_path,
        protocol_hint, container_hint, out_observation, false);
}

LPB_API lpb_result LPB_CALL lpb_observe_image_orientation_v1(
    lpb_context* context,
    const char* image_path,
    lpb_image_container container_hint,
    lpb_image_orientation_observation_v1* out_observation)
try {
    if (!context || !image_path || image_path[0] == '\0' || !out_observation ||
        out_observation->struct_size < sizeof(lpb_image_orientation_observation_v1) ||
        out_observation->api_version != LPB_IMAGE_ORIENTATION_API_V1 ||
        (container_hint != LPB_IMAGE_CONTAINER_JPEG && container_hint != LPB_IMAGE_CONTAINER_HEIC)) {
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    const uint32_t saved_size = out_observation->struct_size;
    std::memset(out_observation, 0, sizeof(*out_observation));
    out_observation->struct_size = saved_size;
    out_observation->api_version = LPB_IMAGE_ORIENTATION_API_V1;
    out_observation->status = LPB_IMAGE_ORIENTATION_STATUS_UNKNOWN;
    out_observation->reflection = LPB_IMAGE_ORIENTATION_REFLECTION_NONE;

    if (lpb_context_check_cancelled(context) != LPB_RESULT_OK) return LPB_RESULT_CANCELLED;

    std::vector<uint8_t> data;
    if (!read_file_binary(image_path, data)) {
        set_error(context, "Failed to read image for orientation observation");
        return LPB_RESULT_INTERNAL_ERROR;
    }

    neutral_image_orientation orientation{};
    const bool verified = container_hint == LPB_IMAGE_CONTAINER_JPEG
        ? parse_jpeg_orientation(data, orientation)
        : parse_heif_orientation(data, orientation);
    if (lpb_context_check_cancelled(context) != LPB_RESULT_OK) return LPB_RESULT_CANCELLED;
    if (!verified) return LPB_RESULT_OK;

    out_observation->status = LPB_IMAGE_ORIENTATION_STATUS_VERIFIED;
    out_observation->clockwise_rotation_degrees = orientation.clockwise_rotation_degrees;
    out_observation->reflection = orientation.reflection;
    out_observation->rotation_evidence = LPB_IMAGE_ORIENTATION_EVIDENCE_VERIFIED;
    out_observation->reflection_evidence = LPB_IMAGE_ORIENTATION_EVIDENCE_VERIFIED;
    return LPB_RESULT_OK;
}
catch (...) {
    if (out_observation && out_observation->struct_size >= sizeof(*out_observation)) {
        const uint32_t saved_size = out_observation->struct_size;
        std::memset(out_observation, 0, sizeof(*out_observation));
        out_observation->struct_size = saved_size;
        out_observation->api_version = LPB_IMAGE_ORIENTATION_API_V1;
        out_observation->status = LPB_IMAGE_ORIENTATION_STATUS_UNKNOWN;
    }
    set_error(context, "Image orientation observation failed inside the native exception boundary");
    return LPB_RESULT_INTERNAL_ERROR;
}

static bool shas_equal_ignore_case(const char* a, const char* b) {
    if (!a || !b || a[0] == '\0' || b[0] == '\0') return false;
    while (*a && *b) {
        if (std::tolower(static_cast<unsigned char>(*a)) !=
            std::tolower(static_cast<unsigned char>(*b))) {
            return false;
        }
        ++a;
        ++b;
    }
    return *a == '\0' && *b == '\0';
}

LPB_API lpb_result LPB_CALL lpb_verify_preservation(
    lpb_context* context,
    const lpb_preservation_observation* pre,
    const lpb_preservation_observation* post,
    lpb_source_protocol protocol,
    uint32_t detached_gainmap_state,
    lpb_preservation_verdict* out_verdicts,
    size_t max_verdicts,
    size_t* out_count,
    uint8_t* out_overall_passed)
{
    if (!context || !pre || !post || !out_verdicts || !out_count || !out_overall_passed) {
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    if (lpb_context_check_cancelled(context) != LPB_RESULT_OK) {
        return LPB_RESULT_CANCELLED;
    }

    *out_overall_passed = 1;
    size_t count = 0;
    if (detached_gainmap_state > LPB_DETACHED_GAINMAP_EXPECTED_MISSING_OR_CHANGED) {
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    const bool detached_expected =
        detached_gainmap_state == LPB_DETACHED_GAINMAP_EXPECTED_AND_VERIFIED ||
        detached_gainmap_state == LPB_DETACHED_GAINMAP_EXPECTED_MISSING_OR_CHANGED;
    const bool detached_verified =
        detached_gainmap_state == LPB_DETACHED_GAINMAP_EXPECTED_AND_VERIFIED;
    const bool detached_failed =
        detached_gainmap_state == LPB_DETACHED_GAINMAP_EXPECTED_MISSING_OR_CHANGED;

    // 1. Media Payload (Image)
    {
        lpb_preservation_verdict v;
        std::memset(&v, 0, sizeof(v));
        v.category = LPB_PCHECK_MEDIA_PAYLOAD;

        if (pre->image_codestream_sha256[0] == '\0' || (pre->flags & LPB_POBS_CODESTREAM_ERROR)) {
            v.status = LPB_PRESERVATION_STATUS_UNABLE_TO_VERIFY;
            snprintf(v.details, sizeof(v.details), "%s",
                "Could not extract image codestream for bitwise verification (unrecognized container or corrupt codestream).");
            *out_overall_passed = 0;
        } else if (post->flags & LPB_POBS_CODESTREAM_ERROR) {
            v.status = LPB_PRESERVATION_STATUS_FAILED;
            snprintf(v.details, sizeof(v.details), "%s",
                "Image payload codestream extraction failed on cleaned artifact.");
            *out_overall_passed = 0;
        } else if (shas_equal_ignore_case(pre->image_codestream_sha256, post->image_codestream_sha256)) {
            v.status = LPB_PRESERVATION_STATUS_VERIFIED_PRESERVED;
            snprintf(v.details, sizeof(v.details),
                "Image payload codestream bitwise verified identical (SHA-256: %s).", pre->image_codestream_sha256);
        } else {
            v.status = LPB_PRESERVATION_STATUS_FAILED;
            snprintf(v.details, sizeof(v.details),
                "Image payload codestream SHA-256 mismatch (pre: %s, post: %s).",
                pre->image_codestream_sha256, post->image_codestream_sha256);
            *out_overall_passed = 0;
        }
        if (count < max_verdicts) out_verdicts[count++] = v;
    }

    // 2. Exif / TIFF
    {
        lpb_preservation_verdict v;
        std::memset(&v, 0, sizeof(v));
        v.category = LPB_PCHECK_EXIF;

        if ((pre->flags & LPB_POBS_EXIF_PARSE_ERROR) || (post->flags & LPB_POBS_EXIF_PARSE_ERROR)) {
            v.status = LPB_PRESERVATION_STATUS_UNABLE_TO_VERIFY;
            snprintf(v.details, sizeof(v.details), "%s", "Exif metadata parse error encountered.");
            *out_overall_passed = 0;
        } else if (!(pre->flags & LPB_POBS_HAS_EXIF)) {
            v.status = LPB_PRESERVATION_STATUS_NOT_APPLICABLE;
            snprintf(v.details, sizeof(v.details), "%s", "No Exif segment in source artifact.");
        } else if (!(post->flags & LPB_POBS_HAS_EXIF)) {
            v.status = LPB_PRESERVATION_STATUS_FAILED;
            snprintf(v.details, sizeof(v.details), "%s", "TIFF / Exif metadata was present in source but missing in cleaned artifact.");
            *out_overall_passed = 0;
        } else if (!shas_equal_ignore_case(pre->exif_ifd0_nonptr_sha256, post->exif_ifd0_nonptr_sha256) ||
                   !shas_equal_ignore_case(pre->exif_exif_ifd_sha256, post->exif_exif_ifd_sha256)) {
            v.status = LPB_PRESERVATION_STATUS_FAILED;
            snprintf(v.details, sizeof(v.details), "%s", "Non-protocol Exif tags altered or dropped.");
            *out_overall_passed = 0;
        } else {
            v.status = LPB_PRESERVATION_STATUS_VERIFIED_PRESERVED;
            snprintf(v.details, sizeof(v.details), "%s", "All non-protocol TIFF/Exif tags bitwise verified preserved.");
        }
        if (count < max_verdicts) out_verdicts[count++] = v;
    }

    // 3. Orientation
    {
        lpb_preservation_verdict v;
        std::memset(&v, 0, sizeof(v));
        v.category = LPB_PCHECK_ORIENTATION;

        if ((pre->flags & LPB_POBS_EXIF_PARSE_ERROR) || (post->flags & LPB_POBS_EXIF_PARSE_ERROR)) {
            v.status = LPB_PRESERVATION_STATUS_UNABLE_TO_VERIFY;
            snprintf(v.details, sizeof(v.details), "%s", "Exif metadata parse error prevents Orientation verification.");
            *out_overall_passed = 0;
        } else if (pre->orientation == 0) {
            v.status = LPB_PRESERVATION_STATUS_NOT_APPLICABLE;
            snprintf(v.details, sizeof(v.details), "%s", "No Exif Orientation tag in input.");
        } else if (post->orientation == 0) {
            v.status = LPB_PRESERVATION_STATUS_FAILED;
            snprintf(v.details, sizeof(v.details), "%s", "Exif Orientation tag was lost.");
            *out_overall_passed = 0;
        } else if (pre->orientation != post->orientation) {
            v.status = LPB_PRESERVATION_STATUS_FAILED;
            snprintf(v.details, sizeof(v.details), "Exif Orientation changed from %u to %u.",
                     static_cast<unsigned>(pre->orientation), static_cast<unsigned>(post->orientation));
            *out_overall_passed = 0;
        } else {
            v.status = LPB_PRESERVATION_STATUS_VERIFIED_PRESERVED;
            snprintf(v.details, sizeof(v.details), "Orientation tag (%u) verified preserved.",
                     static_cast<unsigned>(pre->orientation));
        }
        if (count < max_verdicts) out_verdicts[count++] = v;
    }

    // 4. GPS
    {
        lpb_preservation_verdict v;
        std::memset(&v, 0, sizeof(v));
        v.category = LPB_PCHECK_GPS;

        if ((pre->flags & LPB_POBS_EXIF_PARSE_ERROR) || (post->flags & LPB_POBS_EXIF_PARSE_ERROR)) {
            v.status = LPB_PRESERVATION_STATUS_UNABLE_TO_VERIFY;
            snprintf(v.details, sizeof(v.details), "%s", "Exif/TIFF parse error prevents GPS verification.");
            *out_overall_passed = 0;
        } else if (!(pre->flags & LPB_POBS_HAS_GPS)) {
            v.status = LPB_PRESERVATION_STATUS_NOT_APPLICABLE;
            snprintf(v.details, sizeof(v.details), "%s", "No GPS metadata in input artifact.");
        } else if (!(post->flags & LPB_POBS_HAS_GPS)) {
            v.status = LPB_PRESERVATION_STATUS_FAILED;
            snprintf(v.details, sizeof(v.details), "%s", "GPS metadata was present in source but completely lost.");
            *out_overall_passed = 0;
        } else if (!shas_equal_ignore_case(pre->gps_sha256, post->gps_sha256)) {
            v.status = LPB_PRESERVATION_STATUS_FAILED;
            snprintf(v.details, sizeof(v.details), "%s", "GPS metadata tags altered or partially dropped.");
            *out_overall_passed = 0;
        } else {
            v.status = LPB_PRESERVATION_STATUS_VERIFIED_PRESERVED;
            snprintf(v.details, sizeof(v.details), "%s", "All GPS tags verified preserved.");
        }
        if (count < max_verdicts) out_verdicts[count++] = v;
    }

    // 5. ICC Profile
    {
        lpb_preservation_verdict v;
        std::memset(&v, 0, sizeof(v));
        v.category = LPB_PCHECK_ICC;

        if ((pre->flags & LPB_POBS_ICC_PARSE_ERROR) || (post->flags & LPB_POBS_ICC_PARSE_ERROR)) {
            v.status = LPB_PRESERVATION_STATUS_UNABLE_TO_VERIFY;
            snprintf(v.details, sizeof(v.details), "%s", "ICC color profile parsing error encountered.");
            *out_overall_passed = 0;
        } else if (!(pre->flags & LPB_POBS_HAS_ICC)) {
            v.status = LPB_PRESERVATION_STATUS_NOT_APPLICABLE;
            snprintf(v.details, sizeof(v.details), "%s", "No ICC profile in input artifact.");
        } else if (!(post->flags & LPB_POBS_HAS_ICC)) {
            v.status = LPB_PRESERVATION_STATUS_FAILED;
            snprintf(v.details, sizeof(v.details), "%s", "ICC color profile was present in input artifact but lost after cleaning.");
            *out_overall_passed = 0;
        } else if (!shas_equal_ignore_case(pre->icc_sha256, post->icc_sha256)) {
            v.status = LPB_PRESERVATION_STATUS_FAILED;
            snprintf(v.details, sizeof(v.details), "%s", "ICC color profile binary payload was modified after cleaning.");
            *out_overall_passed = 0;
        } else {
            v.status = LPB_PRESERVATION_STATUS_VERIFIED_PRESERVED;
            snprintf(v.details, sizeof(v.details), "%s", "ICC color profile binary exact match.");
        }
        if (count < max_verdicts) out_verdicts[count++] = v;
    }

    // 6. MakerNote
    {
        lpb_preservation_verdict v;
        std::memset(&v, 0, sizeof(v));
        v.category = LPB_PCHECK_MAKERNOTE;

        bool is_apple = (protocol == LPB_SOURCE_PROTOCOL_APPLE_LIVE_PHOTO);

        if ((pre->flags & LPB_POBS_MAKERNOTE_MALFORMED) || (post->flags & LPB_POBS_MAKERNOTE_MALFORMED)) {
            v.status = LPB_PRESERVATION_STATUS_UNABLE_TO_VERIFY;
            snprintf(v.details, sizeof(v.details), "%s", "Camera MakerNote malformed or unparseable.");
            *out_overall_passed = 0;
        } else if (!(pre->flags & LPB_POBS_HAS_MAKERNOTE)) {
            v.status = LPB_PRESERVATION_STATUS_NOT_APPLICABLE;
            snprintf(v.details, sizeof(v.details), "%s",
                is_apple ? "No Apple MakerNote in source."
                         : "No applicable camera MakerNote requiring preservation.");
        } else if (!(post->flags & LPB_POBS_HAS_MAKERNOTE)) {
            v.status = LPB_PRESERVATION_STATUS_FAILED;
            snprintf(v.details, sizeof(v.details), "%s",
                is_apple ? "Apple MakerNote container was lost completely."
                         : "Camera MakerNote was lost on non-Apple source.");
            *out_overall_passed = 0;
        } else if (!shas_equal_ignore_case(pre->makernote_nonlive_sha256, post->makernote_nonlive_sha256)) {
            v.status = LPB_PRESERVATION_STATUS_FAILED;
            snprintf(v.details, sizeof(v.details), "%s",
                is_apple ? "Non-live Apple MakerNote data was modified or dropped."
                         : "Camera MakerNote altered on non-Apple source.");
            *out_overall_passed = 0;
        } else {
            v.status = LPB_PRESERVATION_STATUS_VERIFIED_PRESERVED;
            snprintf(v.details, sizeof(v.details), "%s",
                is_apple ? "Apple MakerNote verified intact: non-live tags preserved, live tags stripped."
                         : "Camera MakerNote preserved.");
        }
        if (count < max_verdicts) out_verdicts[count++] = v;
    }

    // 7. XMP Non-Target Namespaces
    {
        lpb_preservation_verdict v;
        std::memset(&v, 0, sizeof(v));
        v.category = LPB_PCHECK_XMP_NON_TARGET;

        if ((pre->flags & LPB_POBS_XMP_MALFORMED) || (post->flags & LPB_POBS_XMP_MALFORMED)) {
            v.status = LPB_PRESERVATION_STATUS_UNABLE_TO_VERIFY;
            snprintf(v.details, sizeof(v.details), "%s", "XMP payload malformed or unparseable.");
            *out_overall_passed = 0;
        } else if (!(pre->flags & LPB_POBS_HAS_XMP) || pre->xmp_nonprotocol_sha256[0] == '\0') {
            v.status = LPB_PRESERVATION_STATUS_NOT_APPLICABLE;
            snprintf(v.details, sizeof(v.details), "%s", "No non-protocol XMP properties present in input.");
        } else if (!(post->flags & LPB_POBS_HAS_XMP)) {
            v.status = LPB_PRESERVATION_STATUS_FAILED;
            snprintf(v.details, sizeof(v.details), "%s", "XMP metadata was present in source but missing in cleaned artifact.");
            *out_overall_passed = 0;
        } else if (!shas_equal_ignore_case(pre->xmp_nonprotocol_sha256, post->xmp_nonprotocol_sha256)) {
            v.status = LPB_PRESERVATION_STATUS_FAILED;
            snprintf(v.details, sizeof(v.details),
                "Non-target XMP properties modified or dropped (pre: '%s', post: '%s').",
                pre->xmp_nonprotocol_sha256, post->xmp_nonprotocol_sha256);
            *out_overall_passed = 0;
        } else {
            v.status = LPB_PRESERVATION_STATUS_VERIFIED_PRESERVED;
            snprintf(v.details, sizeof(v.details), "%s", "All non-protocol XMP properties verified preserved.");
        }
        if (count < max_verdicts) out_verdicts[count++] = v;
    }

    // 8. Extended XMP Preservation
    {
        lpb_preservation_verdict v;
        std::memset(&v, 0, sizeof(v));
        v.category = LPB_PCHECK_EXTENDED_XMP;

        if ((pre->flags & LPB_POBS_XMP_MALFORMED) || (post->flags & LPB_POBS_XMP_MALFORMED)) {
            v.status = LPB_PRESERVATION_STATUS_UNABLE_TO_VERIFY;
            snprintf(v.details, sizeof(v.details), "%s", "XMP parse error prevents Extended XMP verification.");
            *out_overall_passed = 0;
        } else if (!(pre->flags & LPB_POBS_HAS_EXTENDED_XMP)) {
            v.status = LPB_PRESERVATION_STATUS_NOT_APPLICABLE;
            snprintf(v.details, sizeof(v.details), "%s", "No Extended XMP present in source.");
        } else if (!(post->flags & LPB_POBS_HAS_EXTENDED_XMP) ||
                   !shas_equal_ignore_case(pre->extended_xmp_sha256, post->extended_xmp_sha256)) {
            v.status = LPB_PRESERVATION_STATUS_FAILED;
            snprintf(v.details, sizeof(v.details),
                "Extended XMP segments altered or dropped (pre: %s, post: %s).",
                pre->extended_xmp_sha256, post->extended_xmp_sha256);
            *out_overall_passed = 0;
        } else {
            v.status = LPB_PRESERVATION_STATUS_VERIFIED_PRESERVED;
            snprintf(v.details, sizeof(v.details),
                "Extended XMP segments bitwise verified preserved (SHA-256: %s).",
                pre->extended_xmp_sha256);
        }
        if (count < max_verdicts) out_verdicts[count++] = v;
    }

    // 9. HDR & GainMap
    {
        lpb_preservation_verdict v;
        std::memset(&v, 0, sizeof(v));
        v.category = LPB_PCHECK_HDR_GAINMAP;

        bool has_hdr_indicator = false;
        bool hdr_failed = false;
        char hdr_fail_reason[256] = {0};
        const bool positive_xmp_gainmap = (pre->flags & LPB_POBS_HAS_GAINMAP_META) != 0;
        const bool hdr_observation_error =
            (pre->flags & LPB_POBS_XMP_MALFORMED) != 0 ||
            (post->flags & LPB_POBS_XMP_MALFORMED) != 0;

        if (detached_failed) {
            has_hdr_indicator = true;
            hdr_failed = true;
            snprintf(hdr_fail_reason, sizeof(hdr_fail_reason), "%s",
                "Expected detached GainMap artifact is missing or its identity changed.");
        }

        if ((pre->flags & LPB_POBS_HEIC_AUX_AMBIGUOUS) || (post->flags & LPB_POBS_HEIC_AUX_AMBIGUOUS)) {
            has_hdr_indicator = true;
            hdr_failed = true;
            snprintf(hdr_fail_reason, sizeof(hdr_fail_reason), "%s",
                "Ambiguous or duplicate HEIC auxiliary relationship detected (fail closed).");
        } else if (pre->flags & LPB_POBS_HAS_HEIC_AUX) {
            const bool pre_is_gainmap = (pre->flags & LPB_POBS_HAS_HEIC_GAINMAP_SEMANTIC) != 0;

            if (pre_is_gainmap) {
                has_hdr_indicator = true;
                if (!(post->flags & LPB_POBS_HAS_HEIC_AUX) ||
                    !(post->flags & LPB_POBS_HAS_HEIC_GAINMAP_SEMANTIC)) {
                    hdr_failed = true;
                    snprintf(hdr_fail_reason, sizeof(hdr_fail_reason), "%s",
                        "HEIC GainMap auxl relationship or auxiliary item was dropped after cleaning.");
                } else if (pre->heic_primary_item_id != post->heic_primary_item_id) {
                    hdr_failed = true;
                    snprintf(hdr_fail_reason, sizeof(hdr_fail_reason),
                        "HEIC GainMap primary item ID mismatch (pre: %u, post: %u).",
                        pre->heic_primary_item_id, post->heic_primary_item_id);
                } else if (pre->heic_aux_item_id != post->heic_aux_item_id) {
                    hdr_failed = true;
                    snprintf(hdr_fail_reason, sizeof(hdr_fail_reason),
                        "HEIC GainMap auxiliary item ID mismatch (pre: %u, post: %u).",
                        pre->heic_aux_item_id, post->heic_aux_item_id);
                } else if (pre->heic_aux_from_item_id != post->heic_aux_from_item_id ||
                           pre->heic_aux_to_item_id != post->heic_aux_to_item_id) {
                    hdr_failed = true;
                    snprintf(hdr_fail_reason, sizeof(hdr_fail_reason),
                        "HEIC GainMap auxl association direction/IDs tampered (pre: %u->%u, post: %u->%u).",
                        pre->heic_aux_from_item_id, pre->heic_aux_to_item_id,
                        post->heic_aux_from_item_id, post->heic_aux_to_item_id);
                } else if (std::strcmp(pre->heic_aux_type, post->heic_aux_type) != 0) {
                    hdr_failed = true;
                    snprintf(hdr_fail_reason, sizeof(hdr_fail_reason),
                        "HEIC GainMap auxl type mismatch (pre: %s, post: %s).",
                        pre->heic_aux_type, post->heic_aux_type);
                } else if (!shas_equal_ignore_case(pre->heic_aux_item_sha256, post->heic_aux_item_sha256)) {
                    hdr_failed = true;
                    snprintf(hdr_fail_reason, sizeof(hdr_fail_reason),
                        "HEIC GainMap auxl payload altered (pre: %s, post: %s).",
                        pre->heic_aux_item_sha256, post->heic_aux_item_sha256);
                }
            }
        }

        // A generic HEIC auxiliary is not itself GainMap evidence.  When a
        // supported XMP GainMap semantic is present, however, preserve the
        // separately observable auxl relationship and fail closed if that
        // relationship disappears or is rewritten.
        if (!hdr_failed && positive_xmp_gainmap &&
            (pre->flags & LPB_POBS_HAS_HEIC_AUX) &&
            !(pre->flags & LPB_POBS_HAS_HEIC_GAINMAP_SEMANTIC)) {
            if (!(post->flags & LPB_POBS_HAS_HEIC_AUX) ||
                pre->heic_primary_item_id != post->heic_primary_item_id ||
                pre->heic_aux_item_id != post->heic_aux_item_id ||
                pre->heic_aux_from_item_id != post->heic_aux_from_item_id ||
                pre->heic_aux_to_item_id != post->heic_aux_to_item_id ||
                std::strcmp(pre->heic_aux_type, post->heic_aux_type) != 0 ||
                !shas_equal_ignore_case(pre->heic_aux_item_sha256, post->heic_aux_item_sha256)) {
                hdr_failed = true;
                has_hdr_indicator = true;
                snprintf(hdr_fail_reason, sizeof(hdr_fail_reason), "%s",
                    "HEIC auxiliary relationship changed while supported XMP GainMap metadata was present.");
            }
        }

        if (positive_xmp_gainmap) {
            has_hdr_indicator = true;
            if (!hdr_failed && !(post->flags & LPB_POBS_HAS_GAINMAP_META)) {
                hdr_failed = true;
                snprintf(hdr_fail_reason, sizeof(hdr_fail_reason), "%s",
                    "GainMap / HDR metadata was present in source but dropped after cleaning.");
            }
        }

        if (hdr_observation_error) {
            v.status = LPB_PRESERVATION_STATUS_UNABLE_TO_VERIFY;
            snprintf(v.details, sizeof(v.details), "%s", "Malformed or unsupported image observation prevents HDR/GainMap verification.");
            *out_overall_passed = 0;
        } else if (hdr_failed) {
            v.status = LPB_PRESERVATION_STATUS_FAILED;
            snprintf(v.details, sizeof(v.details), "%s", hdr_fail_reason);
            *out_overall_passed = 0;
        } else if (has_hdr_indicator) {
            v.status = LPB_PRESERVATION_STATUS_VERIFIED_PRESERVED;
            snprintf(v.details, sizeof(v.details), "%s", "GainMap / HDR payloads and metadata verified preserved.");
        } else if (detached_verified) {
            v.status = LPB_PRESERVATION_STATUS_SEMANTICALLY_PRESERVED;
            snprintf(v.details, sizeof(v.details), "%s",
                "Primary image contains no embedded HDR metadata; GainMap is tracked as detached artifact.");
        } else {
            v.status = LPB_PRESERVATION_STATUS_NOT_APPLICABLE;
            snprintf(v.details, sizeof(v.details), "%s", "No HDR / GainMap metadata present in source.");
        }
        if (count < max_verdicts) out_verdicts[count++] = v;
    }

    // 10. Detached GainMap
    {
        lpb_preservation_verdict v;
        std::memset(&v, 0, sizeof(v));
        v.category = LPB_PCHECK_GAINMAP;

        if (detached_failed) {
            v.status = LPB_PRESERVATION_STATUS_FAILED;
            snprintf(v.details, sizeof(v.details), "%s",
                "Expected detached GainMap artifact is missing or its identity changed.");
            *out_overall_passed = 0;
        } else if (detached_verified) {
            v.status = LPB_PRESERVATION_STATUS_SEMANTICALLY_PRESERVED;
            snprintf(v.details, sizeof(v.details), "%s",
                "Detached GainMap is not processed as destructive target; tracked as detached artifact.");
        } else if (!detached_expected) {
            v.status = LPB_PRESERVATION_STATUS_NOT_APPLICABLE;
            snprintf(v.details, sizeof(v.details), "%s", "No detached GainMap artifact present.");
        } else {
            v.status = LPB_PRESERVATION_STATUS_UNABLE_TO_VERIFY;
            snprintf(v.details, sizeof(v.details), "%s", "Detached GainMap state is invalid.");
            *out_overall_passed = 0;
        }
        if (count < max_verdicts) out_verdicts[count++] = v;
    }

    // 11 & 12. VideoStreams & AudioStreams
    {
        lpb_preservation_verdict v_vid;
        std::memset(&v_vid, 0, sizeof(v_vid));
        v_vid.category = LPB_PCHECK_VIDEO_STREAMS;

        lpb_preservation_verdict v_aud;
        std::memset(&v_aud, 0, sizeof(v_aud));
        v_aud.category = LPB_PCHECK_AUDIO_STREAMS;

        if ((pre->flags & LPB_POBS_CODESTREAM_ERROR) || (post->flags & LPB_POBS_CODESTREAM_ERROR)) {
            v_vid.status = LPB_PRESERVATION_STATUS_UNABLE_TO_VERIFY;
            snprintf(v_vid.details, sizeof(v_vid.details), "%s", "Video container observation parse error prevents stream verification.");
            v_aud.status = LPB_PRESERVATION_STATUS_UNABLE_TO_VERIFY;
            snprintf(v_aud.details, sizeof(v_aud.details), "%s", "Video container observation parse error prevents audio verification.");
            *out_overall_passed = 0;
        } else if (!(pre->flags & LPB_POBS_HAS_VIDEO_MDAT)) {
            v_vid.status = LPB_PRESERVATION_STATUS_NOT_APPLICABLE;
            snprintf(v_vid.details, sizeof(v_vid.details), "%s", "No motion video artifact in bundle.");
            v_aud.status = LPB_PRESERVATION_STATUS_NOT_APPLICABLE;
            snprintf(v_aud.details, sizeof(v_aud.details), "%s", "No motion video artifact in bundle.");
        } else if (!(post->flags & LPB_POBS_HAS_VIDEO_MDAT)) {
            v_vid.status = LPB_PRESERVATION_STATUS_FAILED;
            snprintf(v_vid.details, sizeof(v_vid.details), "%s", "Cleaned video artifact is missing or empty.");
            v_aud.status = LPB_PRESERVATION_STATUS_FAILED;
            snprintf(v_aud.details, sizeof(v_aud.details), "%s", "Cleaned video artifact is missing or empty.");
            *out_overall_passed = 0;
        } else if (pre->video_mdat_sha256[0] == '\0' || post->video_mdat_sha256[0] == '\0') {
            v_vid.status = LPB_PRESERVATION_STATUS_UNABLE_TO_VERIFY;
            snprintf(v_vid.details, sizeof(v_vid.details), "%s", "Video stream mdat payload fingerprint could not be established.");
            v_aud.status = LPB_PRESERVATION_STATUS_UNABLE_TO_VERIFY;
            snprintf(v_aud.details, sizeof(v_aud.details), "%s", "Audio stream mdat payload fingerprint could not be established.");
            *out_overall_passed = 0;
        } else if (!shas_equal_ignore_case(pre->video_mdat_sha256, post->video_mdat_sha256)) {
            v_vid.status = LPB_PRESERVATION_STATUS_FAILED;
            snprintf(v_vid.details, sizeof(v_vid.details),
                "Video mdat sample payload SHA-256 mismatch (pre: %s, post: %s).",
                pre->video_mdat_sha256, post->video_mdat_sha256);
            v_aud.status = LPB_PRESERVATION_STATUS_FAILED;
            snprintf(v_aud.details, sizeof(v_aud.details),
                "Audio mdat sample payload SHA-256 mismatch (pre: %s, post: %s).",
                pre->video_mdat_sha256, post->video_mdat_sha256);
            *out_overall_passed = 0;
        } else {
            v_vid.status = LPB_PRESERVATION_STATUS_VERIFIED_PRESERVED;
            snprintf(v_vid.details, sizeof(v_vid.details),
                "Video sample payload bitwise verified identical (mdat SHA-256: %s).", pre->video_mdat_sha256);
            v_aud.status = LPB_PRESERVATION_STATUS_VERIFIED_PRESERVED;
            snprintf(v_aud.details, sizeof(v_aud.details),
                "Audio sample payload bitwise verified identical (mdat SHA-256: %s).", pre->video_mdat_sha256);
        }

        if (count < max_verdicts) out_verdicts[count++] = v_vid;
        if (count < max_verdicts) out_verdicts[count++] = v_aud;
    }

    // 13. Timing
    {
        lpb_preservation_verdict v;
        std::memset(&v, 0, sizeof(v));
        v.category = LPB_PCHECK_TIMING;

        if ((pre->flags & LPB_POBS_EXIF_PARSE_ERROR) || (post->flags & LPB_POBS_EXIF_PARSE_ERROR)) {
            v.status = LPB_PRESERVATION_STATUS_UNABLE_TO_VERIFY;
            snprintf(v.details, sizeof(v.details), "%s", "Exif metadata parse error prevents capture timestamp verification.");
            *out_overall_passed = 0;
        } else if (pre->datetime_original[0] != '\0') {
            if (post->datetime_original[0] == '\0' ||
                std::strcmp(pre->datetime_original, post->datetime_original) != 0) {
                v.status = LPB_PRESERVATION_STATUS_FAILED;
                snprintf(v.details, sizeof(v.details),
                    "Capture timestamp altered from '%s' to '%s'.",
                    pre->datetime_original, post->datetime_original);
                *out_overall_passed = 0;
            } else {
                v.status = LPB_PRESERVATION_STATUS_VERIFIED_PRESERVED;
                snprintf(v.details, sizeof(v.details),
                    "Capture timestamp (%s) verified preserved.", pre->datetime_original);
            }
        } else {
            v.status = LPB_PRESERVATION_STATUS_NOT_APPLICABLE;
            snprintf(v.details, sizeof(v.details), "%s", "No capture timestamp present in source media.");
        }
        if (count < max_verdicts) out_verdicts[count++] = v;
    }

    *out_count = count;
    return LPB_RESULT_OK;
}

} // extern "C"
