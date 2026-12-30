#include "livephotobox_native.h"
#include "containers/isobmff_mebx_transplant.h"
#include "containers/isobmff_video_profile.h"

#include <algorithm>
#include <array>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <limits>
#include <memory>
#include <span>
#include <string>
#include <string_view>
#include <vector>

namespace
{

struct cancel_state
{
    uint32_t calls{};
    uint32_t cancel_after{};
};

int32_t LPB_CALL cancel_callback(void* opaque)
{
    auto* state = static_cast<cancel_state*>(opaque);
    if (state == nullptr) return 1;
    ++state->calls;
    return state->cancel_after != 0U && state->calls >= state->cancel_after ? 1 : 0;
}

bool read_at(void* opaque, uint64_t offset, std::span<uint8_t> output) noexcept
{
    auto* input = static_cast<std::ifstream*>(opaque);
    if (input == nullptr || !input->is_open() || offset > static_cast<uint64_t>((std::numeric_limits<std::streamoff>::max)()) ||
        output.size() > static_cast<size_t>((std::numeric_limits<std::streamoff>::max)() - static_cast<std::streamoff>(offset))) return false;
    input->clear();
    input->seekg(static_cast<std::streamoff>(offset), std::ios::beg);
    if (!input->good()) return false;
    if (output.empty()) return true;
    input->read(reinterpret_cast<char*>(output.data()), static_cast<std::streamsize>(output.size()));
    return input->good() || input->gcount() == static_cast<std::streamsize>(output.size());
}

bool inspect_profile(const std::filesystem::path& path, lpb::media::isobmff_video_profile& profile)
{
    std::ifstream file(path, std::ios::binary | std::ios::ate);
    if (!file.is_open()) return false;
    const std::streamoff end = file.tellg();
    if (end <= 0) return false;
    lpb::random_access_reader source{static_cast<uint64_t>(end), &file, read_at};
    lpb::media::video_profile_failure failure{};
    return lpb::media::inspect_isobmff_video_profile(source, profile, failure);
}

std::string get_last_error(lpb_context* context)
{
    std::array<char, 2048> buffer{};
    size_t required = 0;
    if (lpb_get_last_error(context, buffer.data(), buffer.size(), &required) != LPB_RESULT_OK) return {};
    return buffer.data();
}

bool no_owned_staging_residue(const std::filesystem::path& directory)
{
    std::error_code error;
    for (std::filesystem::directory_iterator entry(directory, error), end; !error && entry != end; entry.increment(error))
    {
        const std::wstring filename = entry->path().filename().wstring();
        if (filename.rfind(L"lpb-video-sidecar-", 0U) == 0U) return false;
    }
    return !error;
}

bool profile_matches_source(const lpb::media::isobmff_video_profile& input,
    const lpb::media::isobmff_video_profile& output)
{
    return output.classification == lpb::media::video_profile_class::preservation_critical &&
        output.bit_depth_luma > 8U && output.bit_depth_chroma > 8U &&
        output.color_primaries == input.color_primaries &&
        output.transfer_characteristics == input.transfer_characteristics &&
        output.matrix_coefficients == input.matrix_coefficients &&
        output.full_range_known != 0U && input.full_range_known != 0U &&
        output.full_range == input.full_range;
}

bool matches_minimal_libav_success_identity(
    const lpb_video_backend_diagnostics& diagnostics,
    lpb_video_codec expected_codec)
{
    std::array<std::string_view, 5> fields{};
    const char* cursor = diagnostics.selected_encoder;
    for (std::size_t index = 0; index < fields.size(); ++index) {
        const char* delimiter = std::strchr(cursor, '|');
        if (index + 1U < fields.size()) {
            if (delimiter == nullptr) return false;
            fields[index] = std::string_view(cursor, static_cast<std::size_t>(delimiter - cursor));
            cursor = delimiter + 1;
        } else {
            if (delimiter != nullptr) return false;
            fields[index] = cursor;
        }
    }

    const std::string_view expected_encoder = expected_codec == LPB_VIDEO_CODEC_HEVC
        ? "libx265" : "libx264";
    const std::string_view expected_output_profile = expected_codec == LPB_VIDEO_CODEC_HEVC
        ? "oH10.10.9.18.9.F" : "oA10.10.9.18.9.F";
    return fields[0] == "s1v" && fields[1] == "9.0.1" &&
        fields[2] == expected_encoder && fields[3] == "iH10.10.9.18.9.F" &&
        fields[4] == expected_output_profile;
}

bool load_bytes(const std::filesystem::path& path, std::vector<uint8_t>& bytes)
{
    std::ifstream file(path, std::ios::binary | std::ios::ate);
    if (!file.is_open()) return false;
    const std::streamoff end = file.tellg();
    if (end <= 0 || static_cast<uint64_t>(end) > static_cast<uint64_t>((std::numeric_limits<size_t>::max)())) return false;
    bytes.resize(static_cast<size_t>(end));
    file.seekg(0, std::ios::beg);
    file.read(reinterpret_cast<char*>(bytes.data()), static_cast<std::streamsize>(bytes.size()));
    return file.gcount() == static_cast<std::streamsize>(bytes.size());
}

bool validate_success(lpb_context* context, const std::filesystem::path& input_path,
    const std::filesystem::path& output_path, lpb_video_codec expected_codec,
    const lpb_video_backend_diagnostics& diagnostics)
{
    if (!std::filesystem::is_regular_file(output_path) ||
        diagnostics.hardware_mode != LPB_VIDEO_HARDWARE_SOFTWARE_FORCED ||
        diagnostics.hardware_fallback_occurred != 0 ||
        !matches_minimal_libav_success_identity(diagnostics, expected_codec) ||
        std::strstr(diagnostics.fallback_reason, "no fallback") == nullptr) return false;

    lpb::media::isobmff_video_profile input_profile{};
    lpb::media::isobmff_video_profile output_profile{};
    if (!inspect_profile(input_path, input_profile) || !inspect_profile(output_path, output_profile) ||
        !profile_matches_source(input_profile, output_profile)) return false;

    lpb_video_item_facts facts{};
    facts.struct_size = sizeof(facts);
    if (lpb_probe_video(context, output_path.string().c_str(), &facts) != LPB_RESULT_OK ||
        facts.container != LPB_VIDEO_CONTAINER_MP4 ||
        facts.codec != expected_codec) return false;
    std::vector<uint8_t> source_bytes;
    std::vector<uint8_t> output_bytes;
    if (!load_bytes(input_path, source_bytes) || !load_bytes(output_path, output_bytes)) return false;
    bool source_has_mebx = false;
    bool output_has_mebx = false;
    lpb::media::isobmff_mebx_track_facts source_mebx{};
    lpb::media::isobmff_mebx_track_facts output_mebx{};
    if (!lpb::media::inspect_isobmff_mebx_track(source_bytes, source_has_mebx, source_mebx) ||
        !lpb::media::inspect_isobmff_mebx_track(output_bytes, output_has_mebx, output_mebx) ||
        !source_has_mebx || !output_has_mebx ||
        source_mebx.track_id != 3U || output_mebx.track_id != 3U ||
        source_mebx.sample_count != 86U || output_mebx.sample_count != 86U ||
        source_mebx.chunk_count != 4U || output_mebx.chunk_count != 4U ||
        source_mebx.payload_bytes != 2818048U || output_mebx.payload_bytes != 2818048U ||
        !lpb::media::validate_isobmff_mebx_transplant(source_bytes, output_bytes, output_mebx) ||
        std::strstr(diagnostics.fallback_reason,
            "Native MEBX preserved 86 samples/2818048 bytes; FFmpeg 9.0.1; no fallback.") == nullptr) return false;
    return no_owned_staging_residue(output_path.parent_path());
}

bool write_bytes(const std::filesystem::path& path, const std::vector<uint8_t>& bytes)
{
    std::ofstream file(path, std::ios::binary | std::ios::trunc);
    if (!file.is_open()) return false;
    file.write(reinterpret_cast<const char*>(bytes.data()), static_cast<std::streamsize>(bytes.size()));
    return file.good();
}

void put_be16(uint8_t* p, uint16_t v) { p[0] = static_cast<uint8_t>(v >> 8); p[1] = static_cast<uint8_t>(v); }
void put_be32(uint8_t* p, uint32_t v) {
    p[0] = static_cast<uint8_t>(v >> 24); p[1] = static_cast<uint8_t>(v >> 16);
    p[2] = static_cast<uint8_t>(v >> 8); p[3] = static_cast<uint8_t>(v);
}
uint32_t get_be32(const uint8_t* p) {
    return (static_cast<uint32_t>(p[0]) << 24) | (static_cast<uint32_t>(p[1]) << 16) |
           (static_cast<uint32_t>(p[2]) << 8) | static_cast<uint32_t>(p[3]);
}
std::vector<uint8_t> make_atom(const char type[4], const std::vector<uint8_t>& payload) {
    std::vector<uint8_t> b(8 + payload.size());
    put_be32(b.data(), static_cast<uint32_t>(b.size()));
    std::memcpy(b.data() + 4, type, 4);
    if (!payload.empty()) std::memcpy(b.data() + 8, payload.data(), payload.size());
    return b;
}

bool find_child_atom(const std::vector<uint8_t>& data, size_t start, size_t end, const char type[4],
    size_t& out_start, size_t& out_size, size_t& out_hdr) {
    size_t p = start;
    while (p + 8 <= end) {
        uint64_t sz = get_be32(data.data() + p);
        size_t hdr = 8;
        if (sz == 1) {
            if (p + 16 > end) return false;
            sz = 0; for (int i = 0; i < 8; ++i) sz = (sz << 8) | data[p + 8 + i];
            hdr = 16;
        } else if (sz == 0) { sz = end - p; }
        if (sz < hdr || sz > end - p) return false;
        if (std::memcmp(data.data() + p + 4, type, 4) == 0) {
            out_start = p; out_size = static_cast<size_t>(sz); out_hdr = hdr;
            return true;
        }
        p += static_cast<size_t>(sz);
    }
    return false;
}

bool locate_primary_vide_track(const std::vector<uint8_t>& data,
    size_t& moov_s, size_t& moov_sz, size_t& trak_s, size_t& trak_sz,
    size_t& mdia_s, size_t& mdia_sz, size_t& minf_s, size_t& minf_sz,
    size_t& stbl_s, size_t& stbl_sz, size_t& stsd_s, size_t& stsd_sz,
    size_t& entry_s, size_t& entry_sz, size_t& tkhd_s, size_t& tkhd_sz) {
    size_t mh{}, th{}, mdh{}, mih{}, sbh{}, sdh{}, eh{}, tkh{};
    if (!find_child_atom(data, 0, data.size(), "moov", moov_s, moov_sz, mh)) return false;
    size_t p = moov_s + mh;
    const size_t me = moov_s + moov_sz;
    while (p + 8 <= me) {
        const size_t sz = get_be32(data.data() + p);
        if (sz < 8 || sz > me - p) return false;
        if (std::memcmp(data.data() + p + 4, "trak", 4) == 0) {
            trak_s = p; trak_sz = sz; th = 8;
            if (find_child_atom(data, trak_s + th, trak_s + trak_sz, "mdia", mdia_s, mdia_sz, mdh)) {
                size_t hs{}, hsz{}, hh{};
                if (find_child_atom(data, mdia_s + mdh, mdia_s + mdia_sz, "hdlr", hs, hsz, hh) &&
                    hsz >= hh + 12 && std::memcmp(data.data() + hs + hh + 8, "vide", 4) == 0) {
                    if (!find_child_atom(data, trak_s + th, trak_s + trak_sz, "tkhd", tkhd_s, tkhd_sz, tkh) ||
                        !find_child_atom(data, mdia_s + mdh, mdia_s + mdia_sz, "minf", minf_s, minf_sz, mih) ||
                        !find_child_atom(data, minf_s + mih, minf_s + minf_sz, "stbl", stbl_s, stbl_sz, sbh) ||
                        !find_child_atom(data, stbl_s + sbh, stbl_s + stbl_sz, "stsd", stsd_s, stsd_sz, sdh))
                        return false;
                    entry_s = stsd_s + sdh + 8;
                    if (entry_s + 8 > stsd_s + stsd_sz) return false;
                    entry_sz = get_be32(data.data() + entry_s);
                    eh = 8;
                    return entry_sz >= eh + 78 && entry_s + entry_sz <= stsd_s + stsd_sz;
                }
            }
        }
        p += sz;
    }
    return false;
}

bool shift_stco_if_moov_before_mdat(std::vector<uint8_t>& data, size_t moov_end_before, int64_t delta) {
    if (delta == 0) return true;
    size_t ms{}, msz{}, mh{};
    if (!find_child_atom(data, 0, data.size(), "moov", ms, msz, mh)) return false;
    // Update every stco/co64 pointing at or after moov_end_before.
    auto walk = [&](auto&& self, size_t s, size_t e) -> bool {
        size_t p = s;
        while (p + 8 <= e) {
            const size_t sz = get_be32(data.data() + p);
            if (sz < 8 || sz > e - p) return false;
            const char* t = reinterpret_cast<const char*>(data.data() + p + 4);
            if (std::memcmp(t, "trak", 4) == 0 || std::memcmp(t, "mdia", 4) == 0 ||
                std::memcmp(t, "minf", 4) == 0 || std::memcmp(t, "stbl", 4) == 0) {
                if (!self(self, p + 8, p + sz)) return false;
            } else if (std::memcmp(t, "stco", 4) == 0 && sz >= 16) {
                const uint32_t cnt = get_be32(data.data() + p + 12);
                for (uint32_t i = 0; i < cnt && p + 16 + (i + 1) * 4 <= p + sz; ++i) {
                    const uint32_t off = get_be32(data.data() + p + 16 + i * 4);
                    if (off >= moov_end_before) put_be32(data.data() + p + 16 + i * 4, static_cast<uint32_t>(static_cast<int64_t>(off) + delta));
                }
            } else if (std::memcmp(t, "co64", 4) == 0 && sz >= 16) {
                const uint32_t cnt = get_be32(data.data() + p + 12);
                for (uint32_t i = 0; i < cnt && p + 16 + (i + 1) * 8 <= p + sz; ++i) {
                    uint64_t off = 0;
                    for (int b = 0; b < 8; ++b) off = (off << 8) | data[p + 16 + i * 8 + b];
                    if (off >= moov_end_before) {
                        const uint64_t n = static_cast<uint64_t>(static_cast<int64_t>(off) + delta);
                        for (int b = 0; b < 8; ++b) data[p + 16 + i * 8 + b] = static_cast<uint8_t>(n >> (56 - b * 8));
                    }
                }
            }
            p += sz;
        }
        return true;
    };
    return walk(walk, ms + mh, ms + msz);
}

bool append_sample_entry_box(const std::vector<uint8_t>& src, const std::vector<uint8_t>& child, std::vector<uint8_t>& out) {
    size_t ms{}, msz{}, ts{}, tsz{}, mds{}, mdsz{}, mis{}, misz{}, sbs{}, sbsz{}, sds{}, sdsz{}, es{}, esz{}, tks{}, tksz{};
    if (!locate_primary_vide_track(src, ms, msz, ts, tsz, mds, mdsz, mis, misz, sbs, sbsz, sds, sdsz, es, esz, tks, tksz))
        return false;
    const size_t moov_end_before = ms + msz;
    size_t ins = es + esz;
    if (esz >= 4 && get_be32(src.data() + ins - 4) == 0) ins -= 4;
    out = src;
    out.insert(out.begin() + static_cast<std::ptrdiff_t>(ins), child.begin(), child.end());
    for (auto [off, old_sz] : std::array<std::pair<size_t, size_t>, 7>{{
            {es, esz}, {sds, sdsz}, {sbs, sbsz}, {mis, misz}, {mds, mdsz}, {ts, tsz}, {ms, msz}}}) {
        put_be32(out.data() + off, static_cast<uint32_t>(old_sz + child.size()));
    }
    return shift_stco_if_moov_before_mdat(out, moov_end_before, static_cast<int64_t>(child.size()));
}

int run_wave1b_pipeline_suite(const std::filesystem::path& huawei_input, const std::filesystem::path& sdr_input,
    const std::filesystem::path& work_dir)
{
    std::vector<uint8_t> huawei_bytes, sdr_bytes;
    if (!load_bytes(huawei_input, huawei_bytes) || !load_bytes(sdr_input, sdr_bytes)) {
        std::fprintf(stderr, "wave1b: failed to load test inputs.\n");
        return 20;
    }

    lpb_context_options options{};
    options.struct_size = sizeof(options);
    options.abi_version = LPB_NATIVE_ABI_VERSION;
    lpb_context* context = nullptr;
    if (lpb_create_context(&options, &context) != LPB_RESULT_OK || context == nullptr) return 21;
    std::unique_ptr<lpb_context, decltype(&lpb_destroy_context)> ctx(context, &lpb_destroy_context);

    auto probe_buf = [&](const char* name, const std::vector<uint8_t>& buf,
        lpb_video_item_facts& facts, uint32_t& refl, std::string& err) -> lpb_result {
        const auto path = work_dir / name;
        if (!write_bytes(path, buf)) return LPB_RESULT_INTERNAL_ERROR;
        facts = {}; facts.struct_size = sizeof(facts); refl = 0;
        const lpb_result r = lpb_probe_video_repair(context, path.string().c_str(), &facts, &refl);
        err = get_last_error(context);
        return r;
    };

    // --- 1. Scaled tkhd matrix & sheared matrix probe tests ---
    {
        size_t ms{}, msz{}, ts{}, tsz{}, mds{}, mdsz{}, mis{}, misz{}, sbs{}, sbsz{}, sds{}, sdsz{}, es{}, esz{}, tks{}, tksz{};
        if (!locate_primary_vide_track(sdr_bytes, ms, msz, ts, tsz, mds, mdsz, mis, misz, sbs, sbsz, sds, sdsz, es, esz, tks, tksz))
            return 22;
        const size_t matrix_off = tks + 8 + (sdr_bytes[tks + 8] == 1 ? 52 : 40);

        // Scaled 0 deg (a = 1.333x, d = 1.0x) -> OK, rot=0
        auto scaled0 = sdr_bytes;
        put_be32(scaled0.data() + matrix_off + 0, 0x00015555U);
        put_be32(scaled0.data() + matrix_off + 16, 0x00010000U);
        lpb_video_item_facts facts{}; uint32_t refl = 0; std::string err;
        if (probe_buf("scaled0.mp4", scaled0, facts, refl, err) != LPB_RESULT_OK ||
            facts.rotation_degrees != 0 || refl != 0) {
            std::fprintf(stderr, "wave1b: scaled0 probe failed: %s\n", err.c_str()); return 23;
        }

        // Scaled 90 deg CW (b = 2.0x, c = -2.0x, non-zero translation) -> OK, rot=90
        auto scaled90 = sdr_bytes;
        put_be32(scaled90.data() + matrix_off + 0, 0U);
        put_be32(scaled90.data() + matrix_off + 4, 0x00020000U);
        put_be32(scaled90.data() + matrix_off + 12, 0xFFFE0000U);
        put_be32(scaled90.data() + matrix_off + 16, 0U);
        put_be32(scaled90.data() + matrix_off + 24, 0x01000000U);
        if (probe_buf("scaled90.mp4", scaled90, facts, refl, err) != LPB_RESULT_OK ||
            facts.rotation_degrees != 90 || refl != 0) {
            std::fprintf(stderr, "wave1b: scaled90 probe failed: %s\n", err.c_str()); return 24;
        }

        // Sheared matrix -> LPB_RESULT_UNSUPPORTED (not INVALID_ARGUMENT!)
        auto sheared = sdr_bytes;
        put_be32(sheared.data() + matrix_off + 4, 0x00008000U);
        if (probe_buf("sheared.mp4", sheared, facts, refl, err) != LPB_RESULT_UNSUPPORTED ||
            err.find("Unsupported:") == std::string::npos) {
            std::fprintf(stderr, "wave1b: sheared matrix did not return UNSUPPORTED: %s\n", err.c_str()); return 25;
        }

        // End-to-end BestEffort transcode of scaled0 -> H.264 succeeds!
        const auto scaled0_out = work_dir / "scaled0-out.mp4";
        lpb_video_preservation_request_v1 req{sizeof(req), 1, 1, 0};
        lpb_video_backend_diagnostics diag{}; diag.struct_size = sizeof(diag);
        lpb_video_preservation_result_v2 res{}; res.struct_size = sizeof(res); res.api_version = 2;
        if (lpb_transcode_video_v4(context, (work_dir / "scaled0.mp4").string().c_str(),
                scaled0_out.string().c_str(), LPB_VIDEO_CONTAINER_MP4, LPB_VIDEO_CODEC_H264, 23,
                &req, &diag, &res) != LPB_RESULT_OK) {
            std::fprintf(stderr, "wave1b: scaled0 transcode failed: %s\n", get_last_error(context).c_str()); return 26;
        }
    }

    // --- 2. Non-H.264/HEVC codecs (av01, vp09, mp4v), fragmented moof, multi-stsd -> LPB_RESULT_UNSUPPORTED ---
    {
        size_t ms{}, msz{}, ts{}, tsz{}, mds{}, mdsz{}, mis{}, misz{}, sbs{}, sbsz{}, sds{}, sdsz{}, es{}, esz{}, tks{}, tksz{};
        if (!locate_primary_vide_track(sdr_bytes, ms, msz, ts, tsz, mds, mdsz, mis, misz, sbs, sbsz, sds, sdsz, es, esz, tks, tksz))
            return 27;
        lpb_video_item_facts facts{}; uint32_t refl = 0; std::string err;
        for (const auto [fourcc, label] : std::array<std::pair<const char*, const char*>, 3>{{
                {"av01", "AV1"}, {"vp09", "VP9"}, {"mp4v", "MPEG-4"}}}) {
            auto alt = sdr_bytes;
            std::memcpy(alt.data() + es + 4, fourcc, 4);
            const lpb_result r = probe_buf((std::string(fourcc) + ".mp4").c_str(), alt, facts, refl, err);
            if (r != LPB_RESULT_UNSUPPORTED || err.find("Unsupported:") == std::string::npos ||
                err.find(fourcc) == std::string::npos || err.find(label) == std::string::npos) {
                std::fprintf(stderr, "wave1b: codec %s probe expected UNSUPPORTED, got %d (%s)\n", fourcc, int(r), err.c_str());
                return 28;
            }
        }
        auto fragmented = sdr_bytes;
        const auto moof = make_atom("moof", std::vector<uint8_t>(16, 0));
        fragmented.insert(fragmented.end(), moof.begin(), moof.end());
        if (probe_buf("fragmented.mp4", fragmented, facts, refl, err) != LPB_RESULT_UNSUPPORTED ||
            err.find("fragmented") == std::string::npos) {
            std::fprintf(stderr, "wave1b: fragmented probe failed: %s\n", err.c_str()); return 29;
        }
        // Duplicate stsd entry -> LPB_RESULT_UNSUPPORTED
        auto multi_stsd = sdr_bytes;
        const size_t moov_end_before = ms + msz;
        std::vector<uint8_t> entry_copy(sdr_bytes.begin() + static_cast<std::ptrdiff_t>(es),
            sdr_bytes.begin() + static_cast<std::ptrdiff_t>(es + esz));
        multi_stsd.insert(multi_stsd.begin() + static_cast<std::ptrdiff_t>(es + esz), entry_copy.begin(), entry_copy.end());
        put_be32(multi_stsd.data() + sds + 12, 2);
        for (auto [off, old_sz] : std::array<std::pair<size_t, size_t>, 6>{{
                {sds, sdsz}, {sbs, sbsz}, {mis, misz}, {mds, mdsz}, {ts, tsz}, {ms, msz}}}) {
            put_be32(multi_stsd.data() + off, static_cast<uint32_t>(old_sz + entry_copy.size()));
        }
        if (!shift_stco_if_moov_before_mdat(multi_stsd, moov_end_before, static_cast<int64_t>(entry_copy.size()))) return 30;
        if (probe_buf("multi-stsd.mp4", multi_stsd, facts, refl, err) != LPB_RESULT_UNSUPPORTED ||
            err.find("multiple sample descriptions") == std::string::npos) {
            std::fprintf(stderr, "wave1b: multi-stsd probe failed: %s\n", err.c_str()); return 31;
        }
    }

    // --- 3. HDR10 mdcv+clli on 10-bit HDR (HLG & PQ): HEVC preserves mdcv/clli, BestEffort H.264 tone-maps cleanly ---
    {
        std::vector<uint8_t> hdr_mdcv, hdr_both;
        // Exact mastering display (24B) + CLL (4B) matching huawei-motion.mp4's hvcC SEI 137/144:
        // SEI 137 payload: 1d4c 0bb8 84d0 3e80 33c2 86c4 3d13 4042 00989680 00000032
        // SEI 144 payload: 0384 0000 (MaxCLL=900, MaxFALL=0)
        const std::vector<uint8_t> mdcv_payload{
            0x1D, 0x4C, 0x0B, 0xB8, 0x84, 0xD0, 0x3E, 0x80,
            0x33, 0xC2, 0x86, 0xC4, 0x3D, 0x13, 0x40, 0x42,
            0x00, 0x98, 0x96, 0x80, 0x00, 0x00, 0x00, 0x32
        };
        const std::vector<uint8_t> clli_payload{0x03, 0x84, 0x00, 0x00};
        if (!append_sample_entry_box(huawei_bytes, make_atom("mdcv", mdcv_payload), hdr_mdcv) ||
            !append_sample_entry_box(hdr_mdcv, make_atom("clli", clli_payload), hdr_both))
            return 32;
        const auto hdr_in = work_dir / "hdr10-hlg-meta.mp4";
        if (!write_bytes(hdr_in, hdr_both)) return 33;

        // BestEffort -> H.264 SDR BT.709 (strips mdcv/clli)
        const auto hdr_h264_out = work_dir / "hdr10-hlg-to-h264.mp4";
        lpb_video_preservation_request_v1 best_req{sizeof(best_req), 1, 1, 0};
        lpb_video_backend_diagnostics diag{}; diag.struct_size = sizeof(diag);
        lpb_video_preservation_result_v2 res{}; res.struct_size = sizeof(res); res.api_version = 2;
        if (lpb_transcode_video_v4(context, hdr_in.string().c_str(), hdr_h264_out.string().c_str(),
                LPB_VIDEO_CONTAINER_MP4, LPB_VIDEO_CODEC_H264, 23, &best_req, &diag, &res) != LPB_RESULT_OK) {
            std::fprintf(stderr, "wave1b: HLG+mdcv/clli -> H.264 BestEffort failed: %s\n", get_last_error(context).c_str());
            return 34;
        }
        lpb::media::isobmff_video_profile out_prof{};
        if (!inspect_profile(hdr_h264_out, out_prof) ||
            out_prof.classification != lpb::media::video_profile_class::ordinary_sdr ||
            out_prof.bit_depth_luma != 8 || out_prof.has_hdr_static_metadata != 0 ||
            out_prof.color_primaries != 1 || out_prof.transfer_characteristics != 1 || out_prof.matrix_coefficients != 1) {
            std::fprintf(stderr, "wave1b: HLG+mdcv/clli -> H.264 output profile mismatch.\n");
            return 35;
        }

        // BestEffort -> HEVC 10-bit (preserves HDR mdcv/clli)
        const auto hdr_hevc_out = work_dir / "hdr10-hlg-to-hevc.mp4";
        diag = {}; diag.struct_size = sizeof(diag);
        res = {}; res.struct_size = sizeof(res); res.api_version = 2;
        if (lpb_transcode_video_v4(context, hdr_in.string().c_str(), hdr_hevc_out.string().c_str(),
                LPB_VIDEO_CONTAINER_MP4, LPB_VIDEO_CODEC_HEVC, 23, &best_req, &diag, &res) != LPB_RESULT_OK) {
            std::fprintf(stderr, "wave1b: HLG+mdcv/clli -> HEVC BestEffort failed: %s\n", get_last_error(context).c_str());
            return 36;
        }
        constexpr uint32_t kHvc1Fourcc = (uint32_t('h') << 24) | (uint32_t('v') << 16) | (uint32_t('c') << 8) | uint32_t('1');
        if (!inspect_profile(hdr_hevc_out, out_prof) ||
            out_prof.codec_fourcc != kHvc1Fourcc ||
            out_prof.classification != lpb::media::video_profile_class::preservation_critical ||
            out_prof.bit_depth_luma != 10 || out_prof.has_hdr_static_metadata != 1) {
            std::fprintf(stderr, "wave1b: HLG+mdcv/clli -> HEVC did not emit hvc1 with 10-bit HDR static metadata (fourcc=0x%08X).\n",
                out_prof.codec_fourcc);
            return 37;
        }

        // Genuine HDR10 PQ (transfer=16) + mdcv + clli -> BestEffort H.264 BT.709 SDR tone-mapping!
        // Patch colr transfer 18 -> 16 and hvcC SPS VUI transfer 18 -> 16 (adjacent bytes 09 12 09 -> 09 10 09 in SPS VUI).
        auto pq_bytes = hdr_both;
        size_t ms{}, msz{}, ts{}, tsz{}, mds{}, mdsz{}, mis{}, misz{}, sbs{}, sbsz{}, sds{}, sdsz{}, es{}, esz{}, tks{}, tksz{};
        size_t colr_s{}, colr_sz{}, colr_h{}, hvcc_s{}, hvcc_sz{}, hvcc_h{};
        if (!locate_primary_vide_track(pq_bytes, ms, msz, ts, tsz, mds, mdsz, mis, misz, sbs, sbsz, sds, sdsz, es, esz, tks, tksz) ||
            !find_child_atom(pq_bytes, es + 8 + 78, es + esz, "colr", colr_s, colr_sz, colr_h) ||
            !find_child_atom(pq_bytes, es + 8 + 78, es + esz, "hvcC", hvcc_s, hvcc_sz, hvcc_h))
            return 51;
        put_be16(pq_bytes.data() + colr_s + colr_h + 6, 16);
        // Locate bit-aligned or byte-aligned (primaries=9, transfer=18, matrix=9) inside hvcC SPS NAL and flip transfer 18->16.
        {
            const uint8_t* h = pq_bytes.data() + hvcc_s + hvcc_h;
            const size_t hlen = hvcc_sz - hvcc_h;
            size_t q = 23;
            bool patched_sps = false;
            for (uint8_t arr = 0; arr < h[22] && q + 3 <= hlen; ++arr) {
                const uint8_t nt = h[q] & 0x3fU;
                const uint16_t nc = static_cast<uint16_t>((h[q + 1] << 8) | h[q + 2]);
                q += 3;
                for (uint16_t k = 0; k < nc && q + 2 <= hlen; ++k) {
                    const uint16_t nl = static_cast<uint16_t>((h[q] << 8) | h[q + 1]);
                    q += 2;
                    if (nt == 33 && q + nl <= hlen) {
                        // Scan bit positions in SPS RBSP (here no 0x000003 near VUI end) for 24-bit pattern 0x091209 -> 0x091009.
                        uint8_t* nal = pq_bytes.data() + hvcc_s + hvcc_h + q;
                        const size_t total_bits = static_cast<size_t>(nl) * 8U;
                        auto read_bits = [&](size_t bp, unsigned n) -> uint32_t {
                            uint32_t v = 0;
                            for (unsigned b = 0; b < n; ++b)
                                v = (v << 1U) | ((nal[(bp + b) / 8U] >> (7U - ((bp + b) % 8U))) & 1U);
                            return v;
                        };
                        auto write_bits = [&](size_t bp, unsigned n, uint32_t val) {
                            for (unsigned b = 0; b < n; ++b) {
                                const size_t pos = bp + b;
                                const uint8_t mask = static_cast<uint8_t>(1U << (7U - (pos % 8U)));
                                if ((val >> (n - 1U - b)) & 1U) nal[pos / 8U] |= mask;
                                else nal[pos / 8U] &= static_cast<uint8_t>(~mask);
                            }
                        };
                        for (size_t bp = 16; bp + 24 <= total_bits; ++bp) {
                            if (read_bits(bp, 24) == 0x091209U) {
                                write_bits(bp + 8, 8, 16U);
                                patched_sps = true;
                                break;
                            }
                        }
                    }
                    q += nl;
                }
            }
            if (!patched_sps) return 52;
        }
        const auto pq_in = work_dir / "hdr10-pq-meta.mp4";
        if (!write_bytes(pq_in, pq_bytes)) return 53;
        lpb::media::isobmff_video_profile pq_prof{};
        if (!inspect_profile(pq_in, pq_prof) ||
            pq_prof.transfer_characteristics != 16 || pq_prof.bitstream_transfer_characteristics != 16 ||
            pq_prof.has_hdr_static_metadata != 1 ||
            pq_prof.classification != lpb::media::video_profile_class::preservation_critical) {
            std::fprintf(stderr, "wave1b: PQ fixture profile validation failed (trc=%u/%u).\n",
                pq_prof.transfer_characteristics, pq_prof.bitstream_transfer_characteristics);
            return 54;
        }
        const auto pq_h264_out = work_dir / "hdr10-pq-to-h264.mp4";
        diag = {}; diag.struct_size = sizeof(diag);
        res = {}; res.struct_size = sizeof(res); res.api_version = 2;
        if (lpb_transcode_video_v4(context, pq_in.string().c_str(), pq_h264_out.string().c_str(),
                LPB_VIDEO_CONTAINER_MP4, LPB_VIDEO_CODEC_H264, 23, &best_req, &diag, &res) != LPB_RESULT_OK) {
            std::fprintf(stderr, "wave1b: HDR10 PQ+mdcv/clli -> H.264 BestEffort failed: %s\n", get_last_error(context).c_str());
            return 55;
        }
        if (!inspect_profile(pq_h264_out, out_prof) ||
            out_prof.classification != lpb::media::video_profile_class::ordinary_sdr ||
            out_prof.bit_depth_luma != 8 || out_prof.has_hdr_static_metadata != 0 ||
            out_prof.color_primaries != 1 || out_prof.transfer_characteristics != 1 || out_prof.matrix_coefficients != 1) {
            std::fprintf(stderr, "wave1b: HDR10 PQ -> H.264 output profile mismatch.\n");
            return 56;
        }

        // Dolby Vision Profile 5 -> LPB_RESULT_UNSUPPORTED (not SourceInspection!)
        std::vector<uint8_t> dv5_payload(24, 0);
        dv5_payload[0] = 1; dv5_payload[2] = static_cast<uint8_t>(5U << 1U); dv5_payload[3] = 0x05U;
        std::vector<uint8_t> dv5_bytes;
        if (!append_sample_entry_box(huawei_bytes, make_atom("dvcC", dv5_payload), dv5_bytes)) return 38;
        const auto dv5_in = work_dir / "dv5.mp4";
        const auto dv5_out = work_dir / "dv5-out.mp4";
        if (!write_bytes(dv5_in, dv5_bytes)) return 39;
        const lpb_result dv5_res = lpb_transcode_video_v4(context, dv5_in.string().c_str(), dv5_out.string().c_str(),
            LPB_VIDEO_CONTAINER_MP4, LPB_VIDEO_CODEC_H264, 23, &best_req, &diag, &res);
        if (dv5_res != LPB_RESULT_UNSUPPORTED || get_last_error(context).find("Unsupported:") == std::string::npos ||
            std::filesystem::exists(dv5_out)) {
            std::fprintf(stderr, "wave1b: DV5 expected UNSUPPORTED, got %d (%s)\n", int(dv5_res), get_last_error(context).c_str());
            return 40;
        }

        // Dolby Vision Profile 8.4 (HLG base): Strict rejects with UNSUPPORTED; BestEffort H.264 succeeds!
        std::vector<uint8_t> dv84_payload(24, 0);
        dv84_payload[0] = 1; dv84_payload[2] = static_cast<uint8_t>(8U << 1U);
        dv84_payload[3] = 0x05U; dv84_payload[4] = static_cast<uint8_t>(4U << 4U);
        std::vector<uint8_t> dv84_bytes;
        if (!append_sample_entry_box(huawei_bytes, make_atom("dvvC", dv84_payload), dv84_bytes)) return 41;
        const auto dv84_in = work_dir / "dv84.mp4";
        if (!write_bytes(dv84_in, dv84_bytes)) return 42;
        lpb_video_preservation_request_v1 strict_req{sizeof(strict_req), 1, 0, 0};
        const auto dv84_strict_out = work_dir / "dv84-strict.mp4";
        if (lpb_transcode_video_v4(context, dv84_in.string().c_str(), dv84_strict_out.string().c_str(),
                LPB_VIDEO_CONTAINER_MP4, LPB_VIDEO_CODEC_HEVC, 23, &strict_req, &diag, &res) != LPB_RESULT_UNSUPPORTED ||
            std::filesystem::exists(dv84_strict_out)) {
            std::fprintf(stderr, "wave1b: DV8.4 Strict expected UNSUPPORTED: %s\n", get_last_error(context).c_str());
            return 43;
        }
        const auto dv84_best_out = work_dir / "dv84-best.mp4";
        if (lpb_transcode_video_v4(context, dv84_in.string().c_str(), dv84_best_out.string().c_str(),
                LPB_VIDEO_CONTAINER_MP4, LPB_VIDEO_CODEC_H264, 23, &best_req, &diag, &res) != LPB_RESULT_OK) {
            std::fprintf(stderr, "wave1b: DV8.4 BestEffort H.264 failed: %s\n", get_last_error(context).c_str());
            return 44;
        }
        if (!inspect_profile(dv84_best_out, out_prof) ||
            out_prof.classification != lpb::media::video_profile_class::ordinary_sdr ||
            out_prof.has_dolby_vision_rpu != 0) {
            std::fprintf(stderr, "wave1b: DV8.4 BestEffort H.264 output profile invalid.\n");
            return 45;
        }
    }

    // --- 4. Benign 8-bit SDR colr=(1,13,1) vs SPS VUI mismatch -> BestEffort transcodes cleanly ---
    {
        size_t ms{}, msz{}, ts{}, tsz{}, mds{}, mdsz{}, mis{}, misz{}, sbs{}, sbsz{}, sds{}, sdsz{}, es{}, esz{}, tks{}, tksz{};
        if (!locate_primary_vide_track(sdr_bytes, ms, msz, ts, tsz, mds, mdsz, mis, misz, sbs, sbsz, sds, sdsz, es, esz, tks, tksz))
            return 46;
        size_t colr_s{}, colr_sz{}, colr_h{};
        if (!find_child_atom(sdr_bytes, es + 8 + 78, es + esz, "colr", colr_s, colr_sz, colr_h)) return 47;
        auto srgb_mismatch = sdr_bytes;
        put_be16(srgb_mismatch.data() + colr_s + colr_h + 4, 1);
        put_be16(srgb_mismatch.data() + colr_s + colr_h + 6, 13);
        put_be16(srgb_mismatch.data() + colr_s + colr_h + 8, 1);
        const auto srgb_in = work_dir / "sdr-srgb-mismatch.mp4";
        const auto srgb_out = work_dir / "sdr-srgb-mismatch-out.mp4";
        if (!write_bytes(srgb_in, srgb_mismatch)) return 48;
        lpb_video_preservation_request_v1 best_req{sizeof(best_req), 1, 1, 0};
        lpb_video_backend_diagnostics diag{}; diag.struct_size = sizeof(diag);
        lpb_video_preservation_result_v2 res{}; res.struct_size = sizeof(res); res.api_version = 2;
        if (lpb_transcode_video_v4(context, srgb_in.string().c_str(), srgb_out.string().c_str(),
                LPB_VIDEO_CONTAINER_MP4, LPB_VIDEO_CODEC_H264, 23, &best_req, &diag, &res) != LPB_RESULT_OK) {
            std::fprintf(stderr, "wave1b: benign 8-bit SDR colr=(1,13,1) transcode failed: %s\n", get_last_error(context).c_str());
            return 49;
        }
        lpb::media::isobmff_video_profile out_prof{};
        if (!inspect_profile(srgb_out, out_prof) ||
            out_prof.classification != lpb::media::video_profile_class::ordinary_sdr) {
            std::fprintf(stderr, "wave1b: benign 8-bit SDR output failed strict profile validation.\n");
            return 50;
        }
    }

    std::printf("PASS: Wave 1B probe + HDR10 mdcv/clli + Dolby Vision + benign SDR colr + scaled tkhd end-to-end suite\n");
    return 0;
}

} // namespace

int main(int argc, char** argv)
{
    if (argc == 5 && std::strcmp(argv[1], "wave1b-pipeline") == 0) {
        return run_wave1b_pipeline_suite(argv[2], argv[3], argv[4]);
    }
    if (argc != 4 || (std::strcmp(argv[1], "critical-hevc") != 0 &&
            std::strcmp(argv[1], "critical-h264") != 0 &&
            std::strcmp(argv[1], "missing-sidecar") != 0 &&
            std::strcmp(argv[1], "cancel") != 0))
    {
        std::fprintf(stderr, "usage: video_sidecar_conversion_smoke <critical-hevc|critical-h264|missing-sidecar|cancel> <input> <new-output>\n");
        return 2;
    }

    const std::string mode = argv[1];
    const std::filesystem::path input_path = argv[2];
    const std::filesystem::path output_path = argv[3];
    if (!std::filesystem::is_regular_file(input_path) || std::filesystem::exists(output_path) ||
        !std::filesystem::is_directory(output_path.parent_path()) ||
        !no_owned_staging_residue(output_path.parent_path()))
    {
        std::fprintf(stderr, "Input, create-only output, or staging-directory precondition failed.\n");
        return 3;
    }

    lpb::media::isobmff_video_profile input_profile{};
    if (!inspect_profile(input_path, input_profile) ||
        input_profile.classification != lpb::media::video_profile_class::preservation_critical ||
        input_profile.bit_depth_luma <= 8U || input_profile.bit_depth_chroma <= 8U)
    {
        std::fprintf(stderr, "The canonical Huawei video is not a valid preservation-critical high-bit-depth source.\n");
        return 4;
    }

    cancel_state cancellation{};
    cancellation.cancel_after = mode == "cancel" ? 32U : 0U;
    lpb_context_options options{};
    options.struct_size = sizeof(options);
    options.abi_version = LPB_NATIVE_ABI_VERSION;
    options.cancel_callback = cancel_callback;
    options.user_data = &cancellation;
    lpb_context* context = nullptr;
    const lpb_result create_result = lpb_create_context(&options, &context);
    if (create_result != LPB_RESULT_OK || context == nullptr)
    {
        std::fprintf(stderr, "lpb_create_context failed: %d\n", static_cast<int>(create_result));
        return 5;
    }
    std::unique_ptr<lpb_context, decltype(&lpb_destroy_context)> context_owner(context, &lpb_destroy_context);

    lpb_video_backend_diagnostics diagnostics{};
    diagnostics.struct_size = sizeof(diagnostics);
    const lpb_video_codec codec = mode == "critical-h264" ? LPB_VIDEO_CODEC_H264 : LPB_VIDEO_CODEC_HEVC;
    const lpb_result result = lpb_transcode_video_v2(context, input_path.string().c_str(), output_path.string().c_str(),
        LPB_VIDEO_CONTAINER_MP4, codec, 23, &diagnostics);
    const std::string error = get_last_error(context);

    if (mode == "critical-hevc")
    {
        if (result != LPB_RESULT_OK || !validate_success(context, input_path, output_path, LPB_VIDEO_CODEC_HEVC, diagnostics))
        {
            std::fprintf(stderr, "Huawei HEVC preservation conversion failed: result=%d encoder=%s reason=%s error=%s\n",
                static_cast<int>(result), diagnostics.selected_encoder, diagnostics.fallback_reason, error.c_str());
            return 6;
        }
        std::printf("{\"route\":\"Huawei HEVC to HEVC\",\"result\":\"success\",\"encoder\":\"%s\",\"hardwareMode\":%d,\"fallback\":%d}\n",
            diagnostics.selected_encoder, static_cast<int>(diagnostics.hardware_mode), diagnostics.hardware_fallback_occurred);
        return 0;
    }

    if (mode == "critical-h264")
    {
        if (result == LPB_RESULT_OK)
        {
            if (!validate_success(context, input_path, output_path, LPB_VIDEO_CODEC_H264, diagnostics))
            {
                std::fprintf(stderr, "Huawei H.264 success did not preserve the source profile or backend truth.\n");
                return 7;
            }
            std::printf("{\"route\":\"Huawei HEVC to H.264\",\"result\":\"preserved\",\"encoder\":\"%s\"}\n",
                diagnostics.selected_encoder);
            return 0;
        }
        if (std::filesystem::exists(output_path) || !no_owned_staging_residue(output_path.parent_path()) ||
            diagnostics.hardware_fallback_occurred != 0 ||
            std::strstr(error.c_str(), "Unsupported:") == nullptr ||
            std::strstr(error.c_str(), "no Media Foundation retry") == nullptr)
        {
            std::fprintf(stderr, "Huawei H.264 negative route was not truthful/fail-closed: result=%d error=%s\n",
                static_cast<int>(result), error.c_str());
            return 8;
        }
        std::printf("{\"route\":\"Huawei HEVC to H.264\",\"result\":\"Unsupported\",\"outputExists\":false,\"mfRetry\":false,\"detail\":\"%s\"}\n",
            error.c_str());
        return 0;
    }

    if (mode == "missing-sidecar")
    {
        if (result == LPB_RESULT_OK || std::filesystem::exists(output_path) ||
            !no_owned_staging_residue(output_path.parent_path()) ||
            std::strstr(error.c_str(), "BackendUnavailable:") == nullptr ||
            std::strstr(error.c_str(), "no Media Foundation retry") == nullptr ||
            diagnostics.hardware_fallback_occurred != 0)
        {
            std::fprintf(stderr, "Missing-sidecar conversion did not fail closed: result=%d error=%s\n",
                static_cast<int>(result), error.c_str());
            return 9;
        }
        std::printf("{\"route\":\"Huawei HEVC with missing sidecar\",\"result\":\"BackendUnavailable\",\"outputExists\":false,\"mfRetry\":false}\n");
        return 0;
    }

    if (result != LPB_RESULT_CANCELLED || std::filesystem::exists(output_path) ||
        !no_owned_staging_residue(output_path.parent_path()) ||
        std::strstr(error.c_str(), "Video sidecar conversion was cancelled") == nullptr ||
        cancellation.calls < cancellation.cancel_after)
    {
        std::fprintf(stderr, "Cancelled sidecar conversion left output or reported an incorrect result: result=%d checks=%u error=%s\n",
            static_cast<int>(result), cancellation.calls, error.c_str());
        return 10;
    }
    std::printf("{\"route\":\"Huawei HEVC cancellation\",\"result\":\"cancelled\",\"outputExists\":false,\"cancelChecks\":%u}\n",
        cancellation.calls);
    return 0;
}
