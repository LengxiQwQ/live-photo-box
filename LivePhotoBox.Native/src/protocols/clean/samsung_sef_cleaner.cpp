#include "samsung_sef_cleaner.h"
#include "xmp_cleaner.h"
#include "media/media_cleaner.h"
#include "media/xmp_observation.h"
#include "media/jpeg_gainmap_mpf.h"
#include "foundation/residue_fingerprint.h"
#include "foundation/internal.h"
#include "platform/windows_filesystem.h"
#include "binary/binary_io.h"
#include "containers/isobmff.h"
#include "metadata/jpeg.h"
#include <fstream>
#include <filesystem>
#include <cstring>
#include <algorithm>
#include <limits>
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <Windows.h>

namespace lpb::protocols::clean {

struct SefEntry {
    uint16_t prefix;
    uint16_t marker;
    std::vector<uint8_t> payload;
};

static void add_fact(
    std::vector<lpb_removed_protocol_fact>& out_facts,
    const char* proto,
    const char* comp,
    const char* desc,
    const char* residue_id = "",
    lpb_media_artifact_kind role = LPB_ARTIFACT_PRIMARY_IMAGE,
    lpb_residue_structure_kind structure_kind = LPB_RESIDUE_SEF_ENTRY,
    const char* op = "Removed",
    const char* after = "Removed",
    const char* before_fp = "")
{
    lpb_removed_protocol_fact fact{};
    fact.struct_size = sizeof(lpb_removed_protocol_fact);
    strncpy_s(fact.protocol_name, proto ? proto : "", _TRUNCATE);
    strncpy_s(fact.component, comp ? comp : "", _TRUNCATE);
    strncpy_s(fact.description, desc ? desc : "", _TRUNCATE);
    strncpy_s(fact.residue_id, residue_id ? residue_id : "", _TRUNCATE);
    fact.artifact_role = role;
    fact.structure_kind = structure_kind;
    strncpy_s(fact.operation, op ? op : "Removed", _TRUNCATE);
    strncpy_s(fact.after_status, after ? after : "Removed", _TRUNCATE);
    if (before_fp) strncpy_s(fact.before_fingerprint, before_fp, _TRUNCATE);
    out_facts.push_back(fact);
}

static size_t find_jpeg_eoi(const std::vector<uint8_t>& data, size_t start_pos, size_t max_search) {
    const size_t limit = std::min(data.size(), max_search);
    if (start_pos + 4 > limit || data[start_pos] != 0xFF || data[start_pos + 1] != 0xD8) return limit;
    size_t pos = start_pos + 2;

    while (pos + 1 < limit) {
        if (data[pos] != 0xFF) return limit;
        while (pos < limit && data[pos] == 0xFF) ++pos;
        if (pos >= limit) return limit;
        const uint8_t marker = data[pos++];
        if (marker == 0x00 || marker == 0xFF || marker == 0xD8 || (marker >= 0xD0 && marker <= 0xD7)) return limit;
        if (marker == 0x01) continue; // TEM standalone marker
        if (marker == 0xD9) return pos;

        if (marker == 0xDA) { // SOS
            if (pos + 2 > limit) return limit;
            const size_t header_len = (static_cast<size_t>(data[pos]) << 8) | data[pos + 1];
            if (header_len < 2 || header_len > limit - pos) return limit;
            pos += header_len;
            bool reentered = false;
            while (pos + 1 < limit) {
                if (data[pos] == 0xFF) {
                    size_t mpos = pos + 1;
                    while (mpos < limit && data[mpos] == 0xFF) ++mpos;
                    if (mpos >= limit) return limit;
                    const uint8_t m = data[mpos];
                    if (m == 0xD9) return mpos + 1;
                    if (m == 0x00 || (m >= 0xD0 && m <= 0xD7)) {
                        pos = mpos + 1;
                        continue;
                    }
                    // Inter-scan marker (Progressive JPEG): return to outer marker parser.
                    pos = mpos - 1;
                    reentered = true;
                    break;
                }
                ++pos;
            }
            if (reentered) continue;
            return limit;
        }

        if (pos + 2 > limit) return limit;
        const size_t seg_len = (static_cast<size_t>(data[pos]) << 8) | data[pos + 1];
        if (seg_len < 2 || seg_len > limit - pos) return limit;
        pos += seg_len;
    }
    return limit;
}

static std::string extract_jpeg_xmp(const std::vector<uint8_t>& data) {
    if (data.size() < 2 || data[0] != 0xFF || data[1] != 0xD8) return {};
    constexpr char header[] = "http://ns.adobe.com/xap/1.0/\0";
    constexpr size_t header_size = sizeof(header) - 1;
    size_t p = 2;
    while (p + 2 <= data.size()) {
        if (data[p] != 0xFF) return {};
        while (p < data.size() && data[p] == 0xFF) ++p;
        if (p >= data.size()) return {};
        const uint8_t marker = data[p++];
        if (marker == 0xDA || marker == 0xD9) break;
        if (marker == 0x00 || (marker >= 0xD0 && marker <= 0xD7)) continue;
        if (p + 2 > data.size()) return {};
        const size_t length = (static_cast<size_t>(data[p]) << 8) | data[p + 1];
        if (length < 2 || length - 2 > data.size() - (p + 2)) return {};
        const size_t payload = p + 2;
        const size_t payload_size = length - 2;
        if (marker == 0xE1 && payload_size >= header_size &&
            std::memcmp(data.data() + payload, header, header_size) == 0) {
            const std::string_view xml(reinterpret_cast<const char*>(data.data() + payload + header_size), payload_size - header_size);
            const size_t start = xml.find("<x:xmpmeta");
            const size_t end_tag = start == std::string_view::npos ? start : xml.find("</x:xmpmeta>", start);
            if (start != std::string_view::npos && end_tag != std::string_view::npos) {
                return std::string(xml.substr(start, end_tag + 12 - start));
            }
        }
        p = payload + payload_size;
    }
    return {};
}

lpb_result clean_samsung_sef_jpeg(
    lpb_context* context,
    const std::vector<uint8_t>& input_bytes,
    const std::string& output_path,
    const lpb_cleanup_action* actions,
    size_t action_count,
    std::vector<lpb_removed_protocol_fact>& out_facts)
{
    if (!actions || action_count == 0) {
        set_error(context, "Destructive cleaning requires a non-empty cleanup plan.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    if (input_bytes.size() < 16) {
        set_error(context, "Input data too small for Samsung JPEG.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    std::vector<uint8_t> data = input_bytes;
    size_t input_size = data.size();
    std::vector<SefEntry> retained_entries;
    uint32_t sef_version = 107;
    size_t eoi = input_size;
    std::vector<uint8_t> embedded_gainmap;
    bool parsed_sef = false;
    bool had_motion_photo = false;
    uint64_t removed_video_offset=UINT64_MAX;

    std::string fp_0a30_matched;
    if (input_size >= 20 && std::memcmp(data.data() + input_size - 4, "SEFT", 4) == 0) {
        const size_t footer_pos = input_size - 8;
        const auto le16 = [&](size_t at) noexcept -> uint16_t {
            return static_cast<uint16_t>(data[at]) | (static_cast<uint16_t>(data[at + 1]) << 8);
        };
        const auto le32 = [&](size_t at) noexcept -> uint32_t {
            return static_cast<uint32_t>(data[at]) |
                (static_cast<uint32_t>(data[at + 1]) << 8) |
                (static_cast<uint32_t>(data[at + 2]) << 16) |
                (static_cast<uint32_t>(data[at + 3]) << 24);
        };
        const uint32_t total_size = le32(footer_pos);
        if (total_size >= 12 && static_cast<uint64_t>(total_size) <= input_size - 8) {
            const size_t actual_sefh = input_size - 8 - static_cast<size_t>(total_size);
            const uint32_t entry_count = actual_sefh <= footer_pos && footer_pos - actual_sefh >= 12 ? le32(actual_sefh + 8) : 0;
            if (actual_sefh <= footer_pos && actual_sefh + 12 <= footer_pos &&
                std::memcmp(data.data() + actual_sefh, "SEFH", 4) == 0 &&
                entry_count <= (footer_pos - (actual_sefh + 12)) / 12 &&
                actual_sefh + 12 + static_cast<size_t>(entry_count) * 12 == footer_pos) {
                parsed_sef = true;
                sef_version = le32(actual_sefh + 4);
                size_t max_payload_offset = 0;
                std::vector<std::pair<size_t, size_t>> payload_ranges;
                for (uint32_t i = 0; i < entry_count; i++) {
                    const size_t entry_pos = actual_sefh + 12 + static_cast<size_t>(i) * 12;
                    const uint16_t prefix = le16(entry_pos);
                    const uint16_t marker = le16(entry_pos + 2);
                    const uint32_t offset = le32(entry_pos + 4);
                    const uint32_t size = le32(entry_pos + 8);
                    if (size < 8 || static_cast<uint64_t>(offset) > actual_sefh || size > offset) {
                        parsed_sef = false;
                        break;
                    }
                    const size_t payload_pos = actual_sefh - static_cast<size_t>(offset);
                    if (payload_pos > actual_sefh - size || payload_pos > input_size - 8 ||
                        le16(payload_pos) != prefix || le16(payload_pos + 2) != marker) {
                        parsed_sef = false;
                        break;
                    }
                    const size_t payload_end = payload_pos + static_cast<size_t>(size);
                    for (const auto& range : payload_ranges) {
                        if (payload_pos < range.second && range.first < payload_end) {
                            parsed_sef = false;
                            break;
                        }
                    }
                    if (!parsed_sef) break;
                    payload_ranges.emplace_back(payload_pos, payload_end);
                    const uint32_t name_size = le32(payload_pos + 4);
                    if (name_size > size - 8 || name_size > input_size - (payload_pos + 8)) {
                        parsed_sef = false;
                        break;
                    }
                    if (marker == 0x0A30) {
                        if (had_motion_photo || prefix != 0 || name_size != 16 || size < 24 ||
                            std::memcmp(data.data() + payload_pos + 8, "MotionPhoto_Data", 16) != 0 ||
                            !is_valid_isobmff_media_range(data.data(), data.size(), payload_pos + 24, size - 24)) {
                            parsed_sef = false;
                            break;
                        }
                        const auto* act_0a30 = lpb::media::find_authorized_action(actions, action_count, LPB_SOURCE_PROTOCOL_SAMSUNG_JPEG, "samsung-jpeg-sef-0a30",
                            LPB_ARTIFACT_PRIMARY_IMAGE, LPB_RESIDUE_SEF_ENTRY, "0x0A30:MotionPhoto_Data", "MotionPhoto_Data", LPB_REMOVAL_REBUILD_CONTAINER);
                        if (act_0a30) {
                            std::string fp = lpb::crypto::compute_samsung_sef_entry_fingerprint(
                                0x0A30, "MotionPhoto_Data", size - 24, data.data() + payload_pos + 24, size - 24);
                            if (act_0a30->expected_fingerprint[0] == '\0' || fp != act_0a30->expected_fingerprint) {
                                set_error(context, "Residue fingerprint missing or mismatch for samsung-jpeg-sef-0a30.");
                                return LPB_RESULT_INVALID_ARGUMENT;
                            }
                            had_motion_photo = true;
                            removed_video_offset=payload_pos+24;
                            fp_0a30_matched = std::move(fp);
                        } else {
                            SefEntry retained{};
                            retained.prefix = prefix;
                            retained.marker = marker;
                            retained.payload.assign(data.data() + payload_pos, data.data() + payload_pos + size);
                            retained_entries.push_back(std::move(retained));
                        }
                    } else if (marker == 0x0A31) {
                        if (prefix != 0 || name_size != 19 || size < 31 ||
                            std::memcmp(data.data() + payload_pos + 8, "MotionPhoto_Version", 19) != 0) {
                            parsed_sef = false;
                            break;
                        }
                        const auto* act_0a31 = lpb::media::find_authorized_action(actions, action_count, LPB_SOURCE_PROTOCOL_SAMSUNG_JPEG, "samsung-jpeg-sef-0a31",
                            LPB_ARTIFACT_PRIMARY_IMAGE, LPB_RESIDUE_SEF_ENTRY, "0x0A31:MotionPhoto_Version", "MotionPhoto_Version", LPB_REMOVAL_REBUILD_CONTAINER);
                        if (act_0a31) {
                            std::string fp = lpb::crypto::compute_samsung_sef_entry_fingerprint(
                                0x0A31, "MotionPhoto_Version", size - 8 - name_size,
                                data.data() + payload_pos + 8 + name_size, size - 8 - name_size);
                            if (act_0a31->expected_fingerprint[0] == '\0' || fp != act_0a31->expected_fingerprint) {
                                set_error(context, "Residue fingerprint missing or mismatch for samsung-jpeg-sef-0a31.");
                                return LPB_RESULT_INVALID_ARGUMENT;
                            }
                            add_fact(out_facts, "Samsung", "SEF Trailer", "Removed 0x0A31 MotionPhoto_Version from SEF",
                                "samsung-jpeg-sef-0a31", LPB_ARTIFACT_PRIMARY_IMAGE, LPB_RESIDUE_SEF_ENTRY, "Removed", "Removed", fp.c_str());
                        } else {
                            SefEntry retained{};
                            retained.prefix = prefix;
                            retained.marker = marker;
                            retained.payload.assign(data.data() + payload_pos, data.data() + payload_pos + size);
                            retained_entries.push_back(std::move(retained));
                        }
                    } else if (marker == 0x0A33) {
                        const bool valid_name = (name_size == 20 && std::memcmp(data.data() + payload_pos + 8, "MotionPhoto_AutoPlay", 20) == 0) ||
                            (name_size == 21 && std::memcmp(data.data() + payload_pos + 8, "MotionPhoto_AutoPlay\0", 21) == 0);
                        if (prefix != 0 || !valid_name || size <= 8 + name_size ||
                            !is_valid_isobmff_media_range(data.data(), data.size(), payload_pos + 8 + name_size, size - 8 - name_size)) {
                            parsed_sef = false;
                            break;
                        }
                        const auto* act_0a33 = lpb::media::find_authorized_action(actions, action_count, LPB_SOURCE_PROTOCOL_SAMSUNG_JPEG, "samsung-jpeg-sef-0a33",
                            LPB_ARTIFACT_PRIMARY_IMAGE, LPB_RESIDUE_SEF_ENTRY, "0x0A33:MotionPhoto_AutoPlay", "MotionPhoto_AutoPlay", LPB_REMOVAL_REBUILD_CONTAINER);
                        if (act_0a33) {
                            std::string_view entry_name(reinterpret_cast<const char*>(data.data() + payload_pos + 8), name_size);
                            std::string fp = lpb::crypto::compute_samsung_sef_entry_fingerprint(
                                0x0A33, entry_name, size - 8 - name_size,
                                data.data() + payload_pos + 8 + name_size, size - 8 - name_size);
                            if (act_0a33->expected_fingerprint[0] == '\0' || fp != act_0a33->expected_fingerprint) {
                                set_error(context, "Residue fingerprint missing or mismatch for samsung-jpeg-sef-0a33.");
                                return LPB_RESULT_INVALID_ARGUMENT;
                            }
                            add_fact(out_facts, "Samsung", "SEF Trailer", "Removed 0x0A33 MotionPhoto_AutoPlay from SEF",
                                "samsung-jpeg-sef-0a33", LPB_ARTIFACT_PRIMARY_IMAGE, LPB_RESIDUE_SEF_ENTRY, "Removed", "Removed", fp.c_str());
                        } else {
                            SefEntry retained{};
                            retained.prefix = prefix;
                            retained.marker = marker;
                            retained.payload.assign(data.data() + payload_pos, data.data() + payload_pos + size);
                            retained_entries.push_back(std::move(retained));
                        }
                    } else {
                        SefEntry retained{};
                        retained.prefix = prefix;
                        retained.marker = marker;
                        retained.payload.assign(data.data() + payload_pos, data.data() + payload_pos + size);
                        retained_entries.push_back(std::move(retained));
                    }
                    max_payload_offset = std::max(max_payload_offset, static_cast<size_t>(offset));
                }
                if (parsed_sef) {
                    if (had_motion_photo) {
                        add_fact(out_facts, "Samsung", "SEF Trailer", "Removed 0x0A30 MotionPhoto_Data from SEF",
                            "samsung-jpeg-sef-0a30", LPB_ARTIFACT_PRIMARY_IMAGE, LPB_RESIDUE_SEF_ENTRY, "Removed", "Removed", fp_0a30_matched.c_str());
                    }
                    const size_t payload_start = actual_sefh >= max_payload_offset ? actual_sefh - max_payload_offset : actual_sefh;
                    const size_t primary_eoi = find_jpeg_eoi(data, 0, payload_start);
                    if (primary_eoi < 2 || primary_eoi > payload_start || data[primary_eoi - 2] != 0xFF || data[primary_eoi - 1] != 0xD9) {
                        set_error(context, "Samsung SEF payload is not preceded by a complete JPEG EOI.");
                        return LPB_RESULT_INVALID_ARGUMENT;
                    }
                    // Preserve any complete GainMap JPEG sitting between primary EOI and SEF start;
                    // always strip the original SEF trailer so rebuilding never duplicates SEFT.
                    if (payload_start >= primary_eoi + 4 && data[primary_eoi] == 0xFF && data[primary_eoi + 1] == 0xD8) {
                        const size_t gm_end = find_jpeg_eoi(data, primary_eoi, payload_start);
                        if (gm_end == payload_start && data[gm_end - 2] == 0xFF && data[gm_end - 1] == 0xD9) {
                            embedded_gainmap.assign(data.begin() + static_cast<ptrdiff_t>(primary_eoi),
                                data.begin() + static_cast<ptrdiff_t>(payload_start));
                        }
                    }
                    eoi = primary_eoi;
                }
            }
        }
    }

    if (!parsed_sef) {
        set_error(context, "Samsung SEF trailer is missing or malformed.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    // Truncate data to pure JPEG
    data.resize(eoi);

    // Clean XMP metadata inside the pure JPEG if present
    const std::string xmp_str = extract_jpeg_xmp(data);
    if (!xmp_str.empty()) {
        std::string cleaned_xmp;
        std::string xmp_error;
        const xmp_clean_status xmp_status = clean_xmp_metadata_with_plan_status(
            xmp_str, LPB_SOURCE_PROTOCOL_SAMSUNG_JPEG, actions, action_count, cleaned_xmp, out_facts, &xmp_error);
        if (xmp_status == xmp_clean_status::failed) {
            set_error(context, xmp_error.empty()
                ? "Samsung JPEG XMP metadata is malformed or failed cleanup validation."
                : xmp_error.c_str());
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        if (xmp_status == xmp_clean_status::modified) {
            // The directory's Primary Padding points across the live SEF
            // payload header. Once that exact bound payload is removed, it
            // must describe only the retained non-live SEF suffix.
            const bool removed_item=std::any_of(out_facts.begin(),out_facts.end(),[](const auto& fact) {
                return std::strcmp(fact.residue_id,"samsung-jpeg-container-item-motionphoto")==0;
            });
            lpb::media::target_xmp_observation before;
            lpb::media::xmp_observation_failure xmp_failure{};
            const bool observed_before = removed_item && lpb::media::observe_target_xmp(xmp_str, before, xmp_failure);
            const bool two_item_match = observed_before && removed_video_offset >= eoi &&
                before.items.size() == 2 &&
                before.items[0].semantic == "Primary" && before.items[1].semantic == "MotionPhoto" &&
                before.items[0].padding == removed_video_offset - eoi;
            const bool three_item_gainmap_match = observed_before && !embedded_gainmap.empty() &&
                before.items.size() == 3 &&
                before.items[0].semantic == "Primary" &&
                before.items[1].semantic == "GainMap" &&
                before.items[2].semantic == "MotionPhoto";
            if (two_item_match || three_item_gainmap_match) {
                uint64_t retained_padding=0;
                if(!retained_entries.empty()) {
                    retained_padding=20+12ULL*retained_entries.size();
                    for(const auto& entry:retained_entries) {
                        if(entry.payload.size()>UINT64_MAX-retained_padding) {
                            set_error(context, "Retained Samsung SEF payload size overflows primary padding.");
                            return LPB_RESULT_INVALID_ARGUMENT;
                        }
                        retained_padding+=entry.payload.size();
                    }
                }
                std::string rebased;
                if(!lpb::media::rewrite_target_primary_padding(cleaned_xmp,retained_padding,rebased,xmp_failure)) {
                    set_error(context,"Cannot rebase the removed Samsung live-header padding.");return LPB_RESULT_UNSUPPORTED;
                }
                cleaned_xmp=std::move(rebased);
            }
            std::vector<uint8_t> out_buf(data.size() + cleaned_xmp.size() + 4096);
            size_t written = 0;
            lpb_result inject_result = lpb_jpeg_inject_xmp(
                context,
                data.data(),
                data.size(),
                reinterpret_cast<const uint8_t*>(cleaned_xmp.data()),
                cleaned_xmp.size(),
                out_buf.data(),
                out_buf.size(),
                &written);
            if (inject_result == LPB_RESULT_BUFFER_TOO_SMALL && written > 0) {
                out_buf.resize(written);
                size_t retry_written = 0;
                inject_result = lpb_jpeg_inject_xmp(
                    context,
                    data.data(),
                    data.size(),
                    reinterpret_cast<const uint8_t*>(cleaned_xmp.data()),
                    cleaned_xmp.size(),
                    out_buf.data(),
                    out_buf.size(),
                    &retry_written);
                written = retry_written;
            }
            if (inject_result != LPB_RESULT_OK || written == 0 || written > out_buf.size()) {
                if (inject_result == LPB_RESULT_OK || inject_result == LPB_RESULT_BUFFER_TOO_SMALL) {
                    set_error(context, "Failed to inject cleaned XMP into Samsung JPEG.");
                }
                return inject_result != LPB_RESULT_OK ? inject_result : LPB_RESULT_INTERNAL_ERROR;
            }
            out_buf.resize(written);
            data = std::move(out_buf);
        }
    }

    // If there were non-live SEF entries to retain, rebuild and append them
    if (!retained_entries.empty()) {
        size_t total_payloads_len = 0;
        for (const auto& e : retained_entries) {
            total_payloads_len += e.payload.size();
        }

        if (retained_entries.size() > (std::numeric_limits<size_t>::max() - 12) / 12) {
            set_error(context, "Retained Samsung SEF directory is too large to rebuild.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        size_t table_len = 12 + retained_entries.size() * 12; // SEFH(4) + ver(4) + count(4) + entries(N*12)
        if (retained_entries.size() > (std::numeric_limits<size_t>::max() - 20) / 12 ||
            total_payloads_len > std::numeric_limits<size_t>::max() - table_len - 8) {
            set_error(context, "Retained Samsung SEF metadata is too large to rebuild.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        size_t new_sef_len = total_payloads_len + table_len + 8; // payloads + SEFH/table + footer
        const size_t new_sef_section_len = table_len; // total_size ends before its own field and SEFT
        if (new_sef_len > std::numeric_limits<uint32_t>::max() || new_sef_section_len > std::numeric_limits<uint32_t>::max()) {
            set_error(context, "Rebuilt Samsung SEF exceeds its 32-bit size fields.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }

        std::vector<uint8_t> new_sef(new_sef_len);
        binary_writer writer(new_sef);

        // 1. Write payloads
        uint32_t current_offset = static_cast<uint32_t>(total_payloads_len);
        std::vector<uint32_t> entry_offsets;
        for (const auto& e : retained_entries) {
            if (!writer.try_write_bytes(e.payload.data(), e.payload.size())) {
                set_error(context, "Failed to rebuild retained Samsung SEF payloads.");
                return LPB_RESULT_INTERNAL_ERROR;
            }
            entry_offsets.push_back(current_offset);
            current_offset -= static_cast<uint32_t>(e.payload.size());
        }

        // 2. Write SEFH header
        if (!writer.try_write_bytes(reinterpret_cast<const uint8_t*>("SEFH"), 4) ||
            !writer.try_write_u32_endian(sef_version, false) ||
            !writer.try_write_u32_endian(static_cast<uint32_t>(retained_entries.size()), false)) {
            set_error(context, "Failed to rebuild Samsung SEF header.");
            return LPB_RESULT_INTERNAL_ERROR;
        }

        // 3. Write SEF entries
        for (size_t i = 0; i < retained_entries.size(); i++) {
            if (!writer.try_write_u16_endian(retained_entries[i].prefix, false) ||
                !writer.try_write_u16_endian(retained_entries[i].marker, false) ||
                !writer.try_write_u32_endian(entry_offsets[i], false) ||
                !writer.try_write_u32_endian(static_cast<uint32_t>(retained_entries[i].payload.size()), false)) {
                set_error(context, "Failed to rebuild Samsung SEF directory.");
                return LPB_RESULT_INTERNAL_ERROR;
            }
        }

        // 4. Write total SEF size + SEFT
        if (!writer.try_write_u32_endian(static_cast<uint32_t>(new_sef_section_len), false) ||
            !writer.try_write_bytes(reinterpret_cast<const uint8_t*>("SEFT"), 4) ||
            writer.position() != new_sef.size()) {
            set_error(context, "Failed to finalize rebuilt Samsung SEF trailer.");
            return LPB_RESULT_INTERNAL_ERROR;
        }

        // Append rebuilt SEF directly after the clean primary JPEG
        data.insert(data.end(), new_sef.begin(), new_sef.end());
    }

    // Re-attach embedded GainMap AFTER retained SEF ([Primary][SEF][GainMap]) and reflow MPF.
    if (!embedded_gainmap.empty()) {
        const size_t gainmap_offset = data.size();
        data.insert(data.end(), embedded_gainmap.begin(), embedded_gainmap.end());
        lpb::media::jpeg_gainmap_mpf::jpeg_info mpf_info;
        if (lpb::media::jpeg_gainmap_mpf::parse_jpeg(data, mpf_info) &&
            mpf_info.mpf_status == lpb::media::jpeg_gainmap_mpf::status::present &&
            mpf_info.mpf.image_count == 2) {
            if (mpf_info.eoi_end > UINT32_MAX ||
                gainmap_offset < mpf_info.mpf.tiff_header_offset ||
                gainmap_offset - mpf_info.mpf.tiff_header_offset > UINT32_MAX) {
                set_error(context, "Samsung cleaned GainMap MPF offset overflows 32-bit range.");
                return LPB_RESULT_INVALID_ARGUMENT;
            }
            lpb::media::jpeg_gainmap_mpf::write_u32(
                data, mpf_info.mpf.entries[0].size_field_offset,
                static_cast<uint32_t>(mpf_info.eoi_end), mpf_info.mpf.little_endian);
            lpb::media::jpeg_gainmap_mpf::write_u32(
                data, mpf_info.mpf.entries[1].offset_field_offset,
                static_cast<uint32_t>(gainmap_offset - mpf_info.mpf.tiff_header_offset),
                mpf_info.mpf.little_endian);
        }
    }

    auto p_out = utf8_to_path(output_path.c_str());
    std::error_code write_ec;
    auto temp_dir = p_out.parent_path();
    if (temp_dir.empty()) temp_dir = std::filesystem::current_path(write_ec);
    if (write_ec || temp_dir.empty()) {
        set_error(context, "Failed to open output Samsung JPEG for writing.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
    // CREATE_NEW temp acquisition: the handle is the FIRST creation of the
    // object (kernel-atomic name claim), so ownership starts at the object's
    // first moment of existence and stays on this handle through write ->
    // publish -> identity capture.  Never GetTempFileNameW + OPEN_EXISTING.
    auto temp_path = std::filesystem::path{};
    HANDLE temp_handle = lpb_create_unique_temp_file(temp_dir, L"lpbj", temp_path);
    if (temp_handle == INVALID_HANDLE_VALUE) {
        set_error(context, "Failed to open clean Samsung JPEG for writing.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
    size_t written = 0;
    while (written < data.size())
    {
        DWORD chunk = 0;
        const DWORD wanted = static_cast<DWORD>(std::min<size_t>(data.size() - written, 32ull * 1024ull * 1024ull));
        if (!WriteFile(temp_handle, data.data() + written, wanted, &chunk, nullptr) || chunk == 0)
        {
            static_cast<void>(lpb_platform_dispose_owned(temp_handle));
            CloseHandle(temp_handle);
            set_error(context, "Failed to write clean Samsung JPEG.");
            return LPB_RESULT_INTERNAL_ERROR;
        }
        written += chunk;
    }
    if (!FlushFileBuffers(temp_handle)) {
        static_cast<void>(lpb_platform_dispose_owned(temp_handle));
        CloseHandle(temp_handle);
        set_error(context, "Failed to flush clean Samsung JPEG.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
    if (!lpb_publish_cleaner_output_handle(context, LPB_ARTIFACT_PRIMARY_IMAGE, temp_handle, temp_path, p_out, output_path))
    {
        static_cast<void>(lpb_platform_dispose_owned(temp_handle));
        CloseHandle(temp_handle);
        set_error(context, "Failed to publish cleaned Samsung JPEG (destination occupied or identity capture failed); refusing to overwrite.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
    CloseHandle(temp_handle);

    return LPB_RESULT_OK;
}

} // namespace lpb::protocols::clean
