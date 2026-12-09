#include "media/video/video_internal.h"

namespace lpb::media {
using namespace video_detail;

namespace video_detail {
void set_backend_diagnostics(
    lpb_video_backend_diagnostics* diagnostics,
    lpb_video_backend_kind backend,
    lpb_video_hardware_mode hardware_mode,
    bool fallback_occurred,
    const char* selected_encoder,
    const char* fallback_reason) noexcept
{
    if (!diagnostics) return;
    const uint32_t declared_size = diagnostics->struct_size == sizeof(lpb_video_backend_diagnostics_v2)
        ? sizeof(lpb_video_backend_diagnostics_v2) : sizeof(lpb_video_backend_diagnostics);
    std::memset(diagnostics, 0, sizeof(*diagnostics));
    diagnostics->struct_size = declared_size;
    diagnostics->backend = backend;
    diagnostics->hardware_mode = hardware_mode;
    diagnostics->hardware_fallback_occurred = fallback_occurred ? 1 : 0;
    strncpy_s(diagnostics->selected_encoder, selected_encoder ? selected_encoder : "", _TRUNCATE);
    strncpy_s(diagnostics->fallback_reason, fallback_reason ? fallback_reason : "", _TRUNCATE);
}

uint32_t diagnostic_fourcc(char a, char b, char c, char d) noexcept {
    return (static_cast<uint32_t>(static_cast<uint8_t>(a)) << 24U) |
        (static_cast<uint32_t>(static_cast<uint8_t>(b)) << 16U) |
        (static_cast<uint32_t>(static_cast<uint8_t>(c)) << 8U) |
        static_cast<uint32_t>(static_cast<uint8_t>(d));
}

// The frozen Native diagnostics POD already has a 64-byte selected_encoder
// field. These versioned, bounded tokens carry Native parser facts through
// that existing ABI without changing its layout or asking managed code to
// infer media profile from codec/encoder names.
bool video_profile_token(
    const isobmff_video_profile& profile,
    char* destination,
    size_t capacity) noexcept
{
    if (destination == nullptr || capacity == 0U) return false;
    char codec = '?';
    if (profile.codec_fourcc == diagnostic_fourcc('a', 'v', 'c', '1') ||
        profile.codec_fourcc == diagnostic_fourcc('a', 'v', 'c', '3')) {
        codec = 'A';
    } else if (profile.codec_fourcc == diagnostic_fourcc('h', 'v', 'c', '1') ||
        profile.codec_fourcc == diagnostic_fourcc('h', 'e', 'v', '1')) {
        codec = 'H';
    }
    if (codec == '?' || profile.classification == video_profile_class::unknown) return false;
    const char range = profile.full_range_known == 0U ? '?' : profile.full_range != 0U ? 'F' : 'L';
    const int written = std::snprintf(destination, capacity, "%c%u.%u.%u.%u.%u.%c",
        codec,
        static_cast<unsigned>(profile.bit_depth_luma),
        static_cast<unsigned>(profile.bit_depth_chroma),
        static_cast<unsigned>(profile.color_primaries),
        static_cast<unsigned>(profile.transfer_characteristics),
        static_cast<unsigned>(profile.matrix_coefficients),
        range);
    return written > 0 && static_cast<size_t>(written) < capacity;
}

bool profile_only_identity(
    const isobmff_video_profile& input,
    char* destination,
    size_t capacity) noexcept
{
    char input_token[24]{};
    if (!video_profile_token(input, input_token, sizeof(input_token))) return false;
    const int written = std::snprintf(destination, capacity, "p1|i%s|o?", input_token);
    return written > 0 && static_cast<size_t>(written) < capacity;
}

bool remux_identity(
    const isobmff_video_profile& input,
    const isobmff_video_profile& output,
    char* destination,
    size_t capacity) noexcept
{
    char input_token[24]{};
    char output_token[24]{};
    if (!video_profile_token(input, input_token, sizeof(input_token)) ||
        !video_profile_token(output, output_token, sizeof(output_token))) return false;
    const int written = std::snprintf(destination, capacity, "r1|i%s|o%s", input_token, output_token);
    return written > 0 && static_cast<size_t>(written) < capacity;
}

bool media_foundation_identity(
    const isobmff_video_profile& input,
    const isobmff_video_profile* output,
    lpb_video_codec encoder_codec,
    char* destination,
    size_t capacity) noexcept
{
    char input_token[24]{};
    char output_token[24] = "?";
    if (!video_profile_token(input, input_token, sizeof(input_token)) ||
        (output != nullptr && !video_profile_token(*output, output_token, sizeof(output_token)))) return false;
    const char* encoder = encoder_codec == LPB_VIDEO_CODEC_H264 ? "h264" :
        encoder_codec == LPB_VIDEO_CODEC_HEVC ? "hevc" : nullptr;
    if (encoder == nullptr) return false;
    const int written = std::snprintf(destination, capacity, "m1|i%s|o%s|%s",
        input_token, output_token, encoder);
    return written > 0 && static_cast<size_t>(written) < capacity;
}

bool sidecar_identity(
    char phase,
    const char* runtime_version,
    const char* encoder,
    const isobmff_video_profile& input,
    const isobmff_video_profile* output,
    char* destination,
    size_t capacity) noexcept
{
    char input_token[24]{};
    char output_token[24] = "?";
    if (!video_profile_token(input, input_token, sizeof(input_token))) return false;
    if (output != nullptr && !video_profile_token(*output, output_token, sizeof(output_token))) return false;
    const char phase_token = phase == 's' || phase == 'c' || phase == 'v' ? phase : '?';
    if (phase_token == '?') return false;
    const int written = std::snprintf(destination, capacity, "s1%c|%s|%s|i%s|o%s",
        phase_token,
        runtime_version == nullptr ? "?" : runtime_version,
        encoder == nullptr ? "?" : encoder,
        input_token,
        output_token);
    return written > 0 && static_cast<size_t>(written) < capacity;
}

bool map_profile_color_to_media_foundation(
    const isobmff_video_profile& profile,
    UINT32& primaries,
    UINT32& transfer,
    UINT32& matrix,
    UINT32& nominal_range) noexcept
{
    switch (profile.color_primaries) {
    case 1: primaries = MFVideoPrimaries_BT709; break;
    case 4: primaries = MFVideoPrimaries_BT470_2_SysM; break;
    case 5: primaries = MFVideoPrimaries_BT470_2_SysBG; break;
    case 6: primaries = MFVideoPrimaries_SMPTE170M; break;
    case 7: primaries = MFVideoPrimaries_SMPTE240M; break;
    case 9: primaries = MFVideoPrimaries_BT2020; break;
    case 10: primaries = MFVideoPrimaries_XYZ; break;
    case 11: primaries = MFVideoPrimaries_DCI_P3; break;
    case 12: primaries = MFVideoPrimaries_Display_P3; break;
    case 22: primaries = MFVideoPrimaries_EBU3213; break;
    default: return false;
    }

    switch (profile.transfer_characteristics) {
    case 1: case 6: transfer = MFVideoTransFunc_709; break;
    case 4: transfer = MFVideoTransFunc_22; break;
    case 5: transfer = MFVideoTransFunc_28; break;
    case 7: transfer = MFVideoTransFunc_240M; break;
    case 8: transfer = MFVideoTransFunc_10; break;
    case 9: transfer = MFVideoTransFunc_Log_100; break;
    case 10: transfer = MFVideoTransFunc_Log_316; break;
    case 11: transfer = MFVideoTransFunc_709_sym; break;
    case 12: transfer = MFVideoTransFunc_BT1361_ECG; break;
    case 13: transfer = MFVideoTransFunc_sRGB; break;
    case 14: transfer = MFVideoTransFunc_2020; break;
    case 15: transfer = MFVideoTransFunc_2084; break;
    case 16: transfer = MFVideoTransFunc_SMPTE428; break;
    case 17: transfer = MFVideoTransFunc_10_rel; break;
    case 18: transfer = MFVideoTransFunc_HLG; break;
    default: return false;
    }

    switch (profile.matrix_coefficients) {
    case 0: matrix = MFVideoTransferMatrix_Identity; break;
    case 1: matrix = MFVideoTransferMatrix_BT709; break;
    case 4: matrix = MFVideoTransferMatrix_FCC47; break;
    case 5: case 6: matrix = MFVideoTransferMatrix_BT601; break;
    case 7: matrix = MFVideoTransferMatrix_SMPTE240M; break;
    case 8: matrix = MFVideoTransferMatrix_YCgCo; break;
    case 9: matrix = MFVideoTransferMatrix_BT2020_10; break;
    case 10: matrix = MFVideoTransferMatrix_BT2020_12; break;
    case 11: matrix = MFVideoTransferMatrix_SMPTE2085; break;
    case 12: matrix = MFVideoTransferMatrix_Chroma; break;
    case 13: matrix = MFVideoTransferMatrix_Chroma_const; break;
    case 14: matrix = MFVideoTransferMatrix_ICtCp; break;
    default: return false;
    }

    if (profile.full_range_known == 0U) return false;
    nominal_range = profile.full_range != 0U ? MFNominalRange_0_255 : MFNominalRange_16_235;
    return true;
}
bool read_all_bytes(const lpb::random_access_reader& source,
    std::vector<uint8_t>& output) noexcept {
    output.clear();
    if (source.read_at == nullptr || source.length == 0U ||
        source.length > static_cast<uint64_t>((std::numeric_limits<size_t>::max)())) return false;
    try {
        output.resize(static_cast<size_t>(source.length));
        constexpr size_t chunk_size = 1024U * 1024U;
        size_t offset = 0U;
        while (offset < output.size()) {
            const size_t count = std::min(chunk_size, output.size() - offset);
            if (!source.read_exact(offset, std::span<uint8_t>(output.data() + offset, count))) {
                output.clear();
                return false;
            }
            offset += count;
        }
        return true;
    } catch (...) {
        output.clear();
        return false;
    }
}
} // namespace video_detail

} // namespace lpb::media
