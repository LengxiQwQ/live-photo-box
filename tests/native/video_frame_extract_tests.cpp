#include "livephotobox_native.h"

#include <algorithm>
#include <array>
#include <cstdint>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <iostream>
#include <span>
#include <stdexcept>
#include <string>
#include <vector>

namespace fs = std::filesystem;

namespace
{

void require(bool condition, const char* message)
{
    if (!condition)
        throw std::runtime_error(message);
}

std::string to_utf8(const fs::path& path)
{
    const auto u8 = path.u8string();
    return std::string(reinterpret_cast<const char*>(u8.data()), u8.size());
}

std::vector<uint8_t> read_file_bytes(const fs::path& path)
{
    std::ifstream in(path, std::ios::binary | std::ios::ate);
    require(in.is_open(), "Failed to open file for reading.");
    const auto size = static_cast<size_t>(in.tellg());
    in.seekg(0, std::ios::beg);
    std::vector<uint8_t> bytes(size);
    if (size > 0)
    {
        in.read(reinterpret_cast<char*>(bytes.data()), static_cast<std::streamsize>(size));
        require(in.good(), "Failed to read all file bytes.");
    }
    return bytes;
}

void write_be16(std::vector<uint8_t>& buf, uint16_t v)
{
    buf.push_back(static_cast<uint8_t>((v >> 8) & 0xFF));
    buf.push_back(static_cast<uint8_t>(v & 0xFF));
}

void write_be32(std::vector<uint8_t>& buf, uint32_t v)
{
    buf.push_back(static_cast<uint8_t>((v >> 24) & 0xFF));
    buf.push_back(static_cast<uint8_t>((v >> 16) & 0xFF));
    buf.push_back(static_cast<uint8_t>((v >> 8) & 0xFF));
    buf.push_back(static_cast<uint8_t>(v & 0xFF));
}

uint32_t read_be32(const uint8_t* p)
{
    return (static_cast<uint32_t>(p[0]) << 24) |
        (static_cast<uint32_t>(p[1]) << 16) |
        (static_cast<uint32_t>(p[2]) << 8) |
        static_cast<uint32_t>(p[3]);
}

std::vector<uint8_t> extract_jpeg_exif(std::span<const uint8_t> bytes)
{
    size_t pos = 2;
    while (pos + 2 <= bytes.size())
    {
        if (bytes[pos] != 0xFF) break;
        while (pos < bytes.size() && bytes[pos] == 0xFF) ++pos;
        if (pos >= bytes.size()) break;
        const uint8_t marker = bytes[pos++];
        if (marker == 0xDA || marker == 0xD9) break;
        if (marker == 0x00 || (marker >= 0xD0 && marker <= 0xD7)) continue;
        if (pos + 2 > bytes.size()) break;
        const uint16_t len = static_cast<uint16_t>((static_cast<uint16_t>(bytes[pos]) << 8) | bytes[pos + 1]);
        if (len < 2 || pos + len > bytes.size()) break;
        if (marker == 0xE1 && len >= 8 && std::memcmp(bytes.data() + pos + 2, "Exif\0\0", 6) == 0)
        {
            return std::vector<uint8_t>(bytes.begin() + static_cast<ptrdiff_t>(pos + 2),
                bytes.begin() + static_cast<ptrdiff_t>(pos + len));
        }
        pos += len;
    }
    return {};
}

// Build a valid minimal Exif APP1 payload (MM big-endian) with IFD0 (Make + Orientation=6 + ExifIFDPointer)
// + ExifIFD (PixelXDimension=100, PixelYDimension=200) + non-zero IFD1 next offset + dummy thumbnail IFD1.
std::vector<uint8_t> build_test_exif_with_orientation6_and_ifd1()
{
    std::vector<uint8_t> tiff;
    // TIFF header: MM + 42 + IFD0 offset 8
    tiff.insert(tiff.end(), {'M', 'M', 0x00, 0x2A, 0x00, 0x00, 0x00, 0x08});

    // IFD0 at offset 8: 3 entries => 2 + 3*12 + 4 = 42 bytes -> ends at offset 50
    const uint32_t ifd0_offset = 8;
    const uint32_t make_offset = 50; // "LPBCam\0\0" (8 bytes) -> ends at 58
    const uint32_t exif_ifd_offset = 58; // 2 entries => 2 + 2*12 + 4 = 30 bytes -> ends at 88
    const uint32_t ifd1_offset = 88; // 1 entry => 2 + 12 + 4 = 18 bytes -> ends at 106
    (void)ifd0_offset;

    write_be16(tiff, 3);
    // 0x010F Make (ASCII, count=7, offset=50)
    write_be16(tiff, 0x010F); write_be16(tiff, 2); write_be32(tiff, 7); write_be32(tiff, make_offset);
    // 0x0112 Orientation = 6 (SHORT, count=1, value=6 inline)
    write_be16(tiff, 0x0112); write_be16(tiff, 3); write_be32(tiff, 1); write_be16(tiff, 6); write_be16(tiff, 0);
    // 0x8769 ExifIFDPointer (LONG, count=1, value=exif_ifd_offset)
    write_be16(tiff, 0x8769); write_be16(tiff, 4); write_be32(tiff, 1); write_be32(tiff, exif_ifd_offset);
    // IFD0 next offset -> non-zero IFD1
    write_be32(tiff, ifd1_offset);

    // Make string at offset 50
    tiff.insert(tiff.end(), {'L', 'P', 'B', 'C', 'a', 'm', '\0', '\0'});

    // ExifIFD at offset 58
    write_be16(tiff, 2);
    // 0xA002 PixelXDimension = 100
    write_be16(tiff, 0xA002); write_be16(tiff, 4); write_be32(tiff, 1); write_be32(tiff, 100);
    // 0xA003 PixelYDimension = 200
    write_be16(tiff, 0xA003); write_be16(tiff, 4); write_be32(tiff, 1); write_be32(tiff, 200);
    write_be32(tiff, 0);

    // Dummy IFD1 at offset 88
    write_be16(tiff, 1);
    write_be16(tiff, 0x0103); write_be16(tiff, 3); write_be32(tiff, 1); write_be16(tiff, 6); write_be16(tiff, 0);
    write_be32(tiff, 0);

    std::vector<uint8_t> app1;
    app1.insert(app1.end(), {'E', 'x', 'i', 'f', 0x00, 0x00});
    app1.insert(app1.end(), tiff.begin(), tiff.end());
    return app1;
}

fs::path create_jpeg_with_exif(const fs::path& base_jpg, const fs::path& out_jpg, std::span<const uint8_t> app1_exif)
{
    const auto orig = read_file_bytes(base_jpg);
    require(orig.size() >= 4 && orig[0] == 0xFF && orig[1] == 0xD8, "Invalid base neutral.jpg");
    std::vector<uint8_t> out;
    out.reserve(orig.size() + app1_exif.size() + 8);
    out.push_back(0xFF);
    out.push_back(0xD8);
    out.push_back(0xFF);
    out.push_back(0xE1);
    const uint16_t seg_len = static_cast<uint16_t>(app1_exif.size() + 2);
    out.push_back(static_cast<uint8_t>((seg_len >> 8) & 0xFF));
    out.push_back(static_cast<uint8_t>(seg_len & 0xFF));
    out.insert(out.end(), app1_exif.begin(), app1_exif.end());
    out.insert(out.end(), orig.begin() + 2, orig.end());

    std::ofstream f(out_jpg, std::ios::binary | std::ios::trunc);
    require(f.is_open(), "Failed to create exif source JPEG");
    f.write(reinterpret_cast<const char*>(out.data()), static_cast<std::streamsize>(out.size()));
    require(f.good(), "Failed to write exif source JPEG");
    return out_jpg;
}

} // namespace

int main(int argc, char** argv)
{
    try
    {
        require(argc >= 2, "Usage: lpb_video_frame_extract_tests <fixture-dir>");
        const fs::path fixture_dir(argv[1]);
        const fs::path input_video = fixture_dir / L"neutral-audio.mp4";
        const fs::path base_jpg = fixture_dir / L"neutral.jpg";
        require(fs::is_regular_file(input_video), "Missing neutral-audio.mp4 fixture");
        require(fs::is_regular_file(base_jpg), "Missing neutral.jpg fixture");

        const fs::path temp_dir = fixture_dir / L"frz03-frame-extract-out";
        std::error_code ec;
        fs::remove_all(temp_dir, ec);
        fs::create_directories(temp_dir);

        const auto test_exif = build_test_exif_with_orientation6_and_ifd1();
        const fs::path metadata_jpg = create_jpeg_with_exif(base_jpg, temp_dir / L"meta_src.jpg", test_exif);

        lpb_context_options options{sizeof(options), LPB_NATIVE_ABI_VERSION, nullptr, nullptr, nullptr};
        lpb_context* ctx = nullptr;
        require(lpb_create_context(&options, &ctx) == LPB_RESULT_OK && ctx != nullptr, "Failed to create lpb_context");

        // 1. Extract frame to JPEG with metadata source -> verify EXIF normalized to Orientation=1 and IFD1 stripped.
        {
            const fs::path out_jpg = temp_dir / L"cover.jpg";
            lpb_extract_video_frame_request_v1 req{};
            req.struct_size = sizeof(req);
            req.api_version = 1U;
            req.target_container = LPB_IMAGE_CONTAINER_JPEG;
            req.quality = 95;
            req.target_pts_us = 200000;
            req.target_frame_index = -1;
            req.max_dimension = 0;

            lpb_extracted_frame_info_v1 info{};
            info.struct_size = sizeof(info);
            info.api_version = 1U;

            const lpb_result r = lpb_extract_video_frame_v1(
                ctx,
                to_utf8(input_video).c_str(),
                to_utf8(out_jpg).c_str(),
                to_utf8(metadata_jpg).c_str(),
                &req,
                &info);
            require(r == LPB_RESULT_OK, "lpb_extract_video_frame_v1 JPEG failed");
            require(fs::is_regular_file(out_jpg), "Output JPEG missing");
            require(info.width > 0 && info.height > 0, "Extracted JPEG width/height invalid");
            require(info.total_frames > 0, "Expected total_frames > 0");
            require(info.metadata_copied == 1U, "Expected normalized EXIF metadata_copied == 1");

            lpb_image_orientation_observation_v1 orient_obs{};
            orient_obs.struct_size = sizeof(orient_obs);
            orient_obs.api_version = 1U;
            require(lpb_observe_image_orientation_v1(ctx, to_utf8(out_jpg).c_str(), LPB_IMAGE_CONTAINER_JPEG, &orient_obs) == LPB_RESULT_OK,
                "lpb_observe_image_orientation_v1 on output JPEG failed");
            require(orient_obs.clockwise_rotation_degrees == 0 && orient_obs.reflection == 0U,
                "Expected normalized upright orientation on output JPEG");

            const auto jpg_bytes = read_file_bytes(out_jpg);
            const auto out_exif = extract_jpeg_exif(jpg_bytes);
            require(out_exif.size() > 14, "Output JPEG EXIF missing");
            // Check IFD0 next_ifd_offset is zeroed (strip stale IFD1 thumbnail)
            const uint8_t* tiff = out_exif.data() + 6;
            const size_t tiff_len = out_exif.size() - 6;
            const uint32_t ifd0_offset = read_be32(tiff + 4);
            require(ifd0_offset + 2 <= tiff_len, "IFD0 offset out of bounds");
            const uint16_t entry_count = static_cast<uint16_t>((static_cast<uint16_t>(tiff[ifd0_offset]) << 8) | tiff[ifd0_offset + 1]);
            const size_t next_ifd_pos = ifd0_offset + 2 + static_cast<size_t>(entry_count) * 12;
            require(next_ifd_pos + 4 <= tiff_len, "IFD0 next offset out of bounds");
            require(read_be32(tiff + next_ifd_pos) == 0U, "Expected IFD0 next_ifd_offset == 0 (IFD1 thumbnail stripped)");
        }

        // 2. Extract frame by exact 0-based frame index to HEIC -> verify valid HEIC item info.
        {
            const fs::path out_heic = temp_dir / L"cover.heic";
            lpb_extract_video_frame_request_v1 req{};
            req.struct_size = sizeof(req);
            req.api_version = 1U;
            req.target_container = LPB_IMAGE_CONTAINER_HEIC;
            req.quality = 90;
            req.target_pts_us = 0;
            req.target_frame_index = 2;
            req.max_dimension = 0;

            lpb_extracted_frame_info_v1 info{};
            info.struct_size = sizeof(info);
            info.api_version = 1U;

            const lpb_result r = lpb_extract_video_frame_v1(
                ctx,
                to_utf8(input_video).c_str(),
                to_utf8(out_heic).c_str(),
                to_utf8(metadata_jpg).c_str(),
                &req,
                &info);
            require(r == LPB_RESULT_OK, "lpb_extract_video_frame_v1 HEIC failed");
            require(fs::is_regular_file(out_heic), "Output HEIC missing");
            require(info.selected_frame_index == 2, "Expected selected_frame_index == 2");
            require(info.metadata_copied == 1U, "Expected HEIC metadata_copied == 1");

            lpb_heic_image_info heic_info{};
            heic_info.struct_size = sizeof(heic_info);
            require(lpb_inspect_heic_image(ctx, to_utf8(out_heic).c_str(), &heic_info) == LPB_RESULT_OK, "lpb_inspect_heic_image failed");
            require(heic_info.width == info.width && heic_info.height == info.height, "HEIC dimensions mismatch");
        }

        // 3. Out-of-range frame index fails closed cleanly without leaving partial output.
        {
            const fs::path bad_jpg = temp_dir / L"must_not_exist.jpg";
            lpb_extract_video_frame_request_v1 req{};
            req.struct_size = sizeof(req);
            req.api_version = 1U;
            req.target_container = LPB_IMAGE_CONTAINER_JPEG;
            req.quality = 95;
            req.target_pts_us = 0;
            req.target_frame_index = 999999;

            lpb_extracted_frame_info_v1 info{};
            info.struct_size = sizeof(info);
            info.api_version = 1U;

            const lpb_result r = lpb_extract_video_frame_v1(
                ctx,
                to_utf8(input_video).c_str(),
                to_utf8(bad_jpg).c_str(),
                nullptr,
                &req,
                &info);
            require(r != LPB_RESULT_OK, "Out-of-range target_frame_index must fail");
            require(!fs::exists(bad_jpg), "Failed extraction must not leave partial output file");
        }

        // 4. Extract timeline frames -> verify sequential JPEG files and monotonic PTS.
        {
            const fs::path timeline_dir = temp_dir / L"timeline";
            std::array<lpb_timeline_frame_entry_v1, 64> entries{};
            uint32_t count = 0;
            const lpb_result r = lpb_extract_video_timeline_frames_v1(
                ctx,
                to_utf8(input_video).c_str(),
                to_utf8(timeline_dir).c_str(),
                640,
                64,
                85,
                entries.data(),
                static_cast<uint32_t>(entries.size()),
                &count);
            require(r == LPB_RESULT_OK, "lpb_extract_video_timeline_frames_v1 failed");
            require(count > 1, "Expected multiple timeline frames extracted");

            int64_t prev_pts = -1;
            for (uint32_t i = 0; i < count; ++i)
            {
                require(entries[i].pts_us >= prev_pts, "Timeline PTS must be monotonically non-decreasing");
                prev_pts = entries[i].pts_us;

                wchar_t name[32]{};
                std::swprintf(name, std::size(name), L"frame_%06u.jpg", static_cast<unsigned>(i + 1U));
                require(fs::is_regular_file(timeline_dir / name), "Expected timeline JPEG file missing");
            }

            // 5. Encode image sequence with non-uniform durations (both ContainLetterbox and CoverCrop).
            require(count >= 2U, "Need at least 2 extracted frames for image sequence encode test");
            const std::string img1 = to_utf8(timeline_dir / L"frame_000001.jpg");
            const std::string img2 = to_utf8(timeline_dir / L"frame_000002.jpg");
            for (uint32_t fit_mode = 0U; fit_mode <= 1U; ++fit_mode)
            {
                const fs::path seq_out = temp_dir / (fit_mode == 0U ? L"seq_contain.mp4" : L"seq_cover.mp4");
                lpb_encode_image_sequence_request_v1 seq_req{};
                seq_req.struct_size = sizeof(seq_req);
                seq_req.api_version = 1U;
                seq_req.target_container = LPB_VIDEO_CONTAINER_MP4;
                seq_req.target_codec = LPB_VIDEO_CODEC_H264;
                seq_req.crf = 22;
                seq_req.output_width = 0U;
                seq_req.output_height = 0U;
                seq_req.fit_mode = fit_mode;
                seq_req.rotation_degrees = 0;
                seq_req.flip_horizontal = 0U;
                seq_req.prefer_hardware = 0U;

                lpb_image_sequence_item_v1 seq_items[2]{};
                seq_items[0].struct_size = sizeof(lpb_image_sequence_item_v1);
                seq_items[0].duration_us = 300000LL;
                seq_items[0].image_path_utf8 = img1.c_str();
                seq_items[1].struct_size = sizeof(lpb_image_sequence_item_v1);
                seq_items[1].duration_us = 700000LL;
                seq_items[1].image_path_utf8 = img2.c_str();

                lpb_edit_video_result_v1 seq_res{};
                seq_res.struct_size = sizeof(seq_res);
                seq_res.api_version = 1U;

                const lpb_result er = lpb_encode_image_sequence_v1(
                    ctx, to_utf8(seq_out).c_str(), &seq_req, seq_items, 2U, &seq_res);
                require(er == LPB_RESULT_OK, "lpb_encode_image_sequence_v1 failed");
                require(fs::is_regular_file(seq_out), "Encoded sequence MP4 missing");
                require(seq_res.width > 0U && seq_res.height > 0U, "Encoded sequence dimensions invalid");
                require(seq_res.duration_us >= 800000ULL, "Encoded sequence duration shorter than expected");

                lpb_video_item_facts probed{};
                probed.struct_size = sizeof(probed);
                require(lpb_probe_video(ctx, to_utf8(seq_out).c_str(), &probed) == LPB_RESULT_OK,
                    "lpb_probe_video failed on encoded image sequence");
                require(probed.width == seq_res.width && probed.height == seq_res.height,
                    "Probed image sequence video dimensions mismatch");
            }
        }

        lpb_destroy_context(ctx);
        fs::remove_all(temp_dir, ec);
        std::cout << "FRZ03_VideoFrameExtract passed\n";
        return 0;
    }
    catch (const std::exception& ex)
    {
        std::cerr << "FRZ03_VideoFrameExtract FAILED: " << ex.what() << "\n";
        return 1;
    }
}
