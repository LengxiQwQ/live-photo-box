#include "media/preservation/preservation_internal.h"

using namespace lpb::media::preservation_detail;

namespace lpb::media::preservation_detail {
void sha256_to_hex_upper(const uint8_t hash[32], char out_hex[LPB_POBS_SHA256_LEN]) {
    static const char hex_chars[] = "0123456789ABCDEF";
    for (int i = 0; i < 32; ++i) {
        out_hex[i * 2] = hex_chars[(hash[i] >> 4) & 0x0F];
        out_hex[i * 2 + 1] = hex_chars[hash[i] & 0x0F];
    }
    out_hex[64] = '\0';
}

// The file must close even if a vector allocation or parser operation throws.

bool read_file_binary(const char* path, std::vector<uint8_t>& out_data,
    bool share_existing_writer) {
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
        case 129: return 1; // Exif UTF-8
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
        if (count > 512 || p + 20 + static_cast<size_t>(count) * 12 > bytes.size() ||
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
                if (val32 >= 1 && val32 <= 8) out->orientation = static_cast<uint16_t>(val32);
                else out->orientation = 0;
            } else if (entry.type == 3 && val_bytes.size() >= 2) {
                const uint16_t val16 = is_big_endian
                    ? static_cast<uint16_t>((val_bytes[0] << 8) | val_bytes[1])
                    : static_cast<uint16_t>(val_bytes[0] | (val_bytes[1] << 8));
                if (val16 >= 1 && val16 <= 8) out->orientation = val16;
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
} // namespace lpb::media::preservation_detail
