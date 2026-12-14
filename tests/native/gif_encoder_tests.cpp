#include "livephotobox_native.h"

#include <cstdint>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <iostream>
#include <stdexcept>
#include <string>
#include <vector>

#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>
#include <wincodec.h>

namespace fs = std::filesystem;

namespace {

void require(bool condition, const char* message)
{
    if (!condition)
        throw std::runtime_error(message);
}

std::string to_utf8(const fs::path& p)
{
    const auto u8 = p.u8string();
    return std::string(reinterpret_cast<const char*>(u8.data()), u8.size());
}

std::vector<uint8_t> read_all_bytes(const fs::path& p)
{
    std::ifstream ifs(p, std::ios::binary | std::ios::ate);
    require(ifs.is_open(), "Cannot open output GIF for verification");
    const std::streamsize sz = ifs.tellg();
    require(sz > 20, "Output GIF file is unexpectedly small");
    ifs.seekg(0, std::ios::beg);
    std::vector<uint8_t> buf(static_cast<size_t>(sz));
    require(static_cast<bool>(ifs.read(reinterpret_cast<char*>(buf.data()), sz)), "Failed reading output GIF");
    return buf;
}

std::vector<uint8_t> make_gradient_rgb24(uint32_t w, uint32_t h, uint8_t bias_r, uint8_t bias_g, uint8_t bias_b)
{
    std::vector<uint8_t> rgb(static_cast<size_t>(w) * h * 3U);
    for (uint32_t y = 0U; y < h; ++y)
    {
        for (uint32_t x = 0U; x < w; ++x)
        {
            const size_t off = (static_cast<size_t>(y) * w + x) * 3U;
            rgb[off + 0U] = static_cast<uint8_t>((x * 255U / w + bias_r) & 0xFFU);
            rgb[off + 1U] = static_cast<uint8_t>((y * 255U / h + bias_g) & 0xFFU);
            rgb[off + 2U] = static_cast<uint8_t>(((x + y) * 127U / (w + h) + bias_b) & 0xFFU);
        }
    }
    return rgb;
}

void verify_gif_with_wic(const fs::path& gif_path, uint32_t expected_frames, uint32_t expected_w, uint32_t expected_h)
{
    IWICImagingFactory* factory = nullptr;
    HRESULT hr = CoCreateInstance(CLSID_WICImagingFactory, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&factory));
    require(SUCCEEDED(hr) && factory != nullptr, "WIC factory creation failed");

    IWICBitmapDecoder* decoder = nullptr;
    hr = factory->CreateDecoderFromFilename(
        gif_path.c_str(), nullptr, GENERIC_READ, WICDecodeMetadataCacheOnLoad, &decoder);
    require(SUCCEEDED(hr) && decoder != nullptr, "WIC failed to decode encoded GIF");

    UINT frame_count = 0;
    require(SUCCEEDED(decoder->GetFrameCount(&frame_count)), "WIC GetFrameCount failed");
    require(frame_count == expected_frames, "WIC decoded GIF frame count mismatch");

    for (UINT i = 0; i < frame_count; ++i)
    {
        IWICBitmapFrameDecode* frame = nullptr;
        require(SUCCEEDED(decoder->GetFrame(i, &frame)) && frame != nullptr, "WIC GetFrame failed");
        UINT fw = 0, fh = 0;
        require(SUCCEEDED(frame->GetSize(&fw, &fh)), "WIC GetSize failed");
        require(fw == expected_w && fh == expected_h, "WIC decoded GIF frame dimensions mismatch");
        frame->Release();
    }

    decoder->Release();
    factory->Release();
}

} // namespace

int main()
{
    HRESULT com_hr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    const bool com_init = SUCCEEDED(com_hr);

    try
    {
        const fs::path temp_dir = fs::weakly_canonical(fs::temp_directory_path()) / L"lpb_frz04_gif_encoder_tests";
        std::error_code ec;
        fs::remove_all(temp_dir, ec);
        fs::create_directories(temp_dir);

        lpb_context* ctx = nullptr;
        require(lpb_create_context(nullptr, &ctx) == LPB_RESULT_OK && ctx != nullptr, "lpb_create_context failed");

        const auto f1 = make_gradient_rgb24(120U, 80U, 20U, 10U, 200U);
        const auto f2 = make_gradient_rgb24(120U, 80U, 200U, 50U, 30U);
        const auto f3 = make_gradient_rgb24(120U, 80U, 40U, 210U, 80U);

        // 1. Multi-frame infinite loop GIF with distinct per-frame durations and dithering
        {
            const fs::path out_gif = temp_dir / L"multi_loop.gif";
            lpb_encode_gif_request_v1 req{};
            req.struct_size = sizeof(req);
            req.api_version = 1U;
            req.max_dimension = 720U;
            req.fit_mode = 0U;
            req.rotation_degrees = 0;
            req.flip_horizontal = 0U;
            req.loop_count = 0U; // infinite
            req.dither = 1U;
            req.max_colors = 256U;

            lpb_gif_frame_v1 frames[3]{};
            frames[0].struct_size = sizeof(lpb_gif_frame_v1);
            frames[0].width = 120U; frames[0].height = 80U; frames[0].stride = 360U;
            frames[0].duration_us = 250000LL; // 25 cs
            frames[0].rgb24_pixels = f1.data();

            frames[1].struct_size = sizeof(lpb_gif_frame_v1);
            frames[1].width = 120U; frames[1].height = 80U; frames[1].stride = 360U;
            frames[1].duration_us = 750000LL; // 75 cs
            frames[1].rgb24_pixels = f2.data();

            frames[2].struct_size = sizeof(lpb_gif_frame_v1);
            frames[2].width = 120U; frames[2].height = 80U; frames[2].stride = 360U;
            frames[2].duration_us = 100000LL; // 10 cs
            frames[2].rgb24_pixels = f3.data();

            const lpb_result r = lpb_encode_gif_v1(ctx, to_utf8(out_gif).c_str(), &req, frames, 3U);
            if (r != LPB_RESULT_OK)
            {
                char err[512]{};
                size_t req_sz = 0U;
                lpb_get_last_error(ctx, err, sizeof(err), &req_sz);
                throw std::runtime_error(std::string("lpb_encode_gif_v1 failed (code=") + std::to_string(r) + "): " + err);
            }

            const auto bytes = read_all_bytes(out_gif);
            require(std::memcmp(bytes.data(), "GIF89a", 6) == 0, "Missing GIF89a header");
            require(bytes.back() == 0x3BU, "Missing GIF89a 0x3B trailer");

            // Check NETSCAPE2.0 block presence
            const std::string as_str(reinterpret_cast<const char*>(bytes.data()), bytes.size());
            require(as_str.find("NETSCAPE2.0") != std::string::npos, "Missing NETSCAPE2.0 loop extension");

            // Check distinct GCE delays (25cs, 75cs, 10cs)
            std::vector<uint16_t> delays;
            for (size_t i = 0U; i + 7U < bytes.size(); ++i)
            {
                if (bytes[i] == 0x21U && bytes[i + 1U] == 0xF9U && bytes[i + 2U] == 0x04U)
                {
                    const uint16_t d = static_cast<uint16_t>(bytes[i + 4U]) |
                                       (static_cast<uint16_t>(bytes[i + 5U]) << 8U);
                    delays.push_back(d);
                }
            }
            require(delays.size() == 3U, "Expected 3 GCE blocks");
            require(delays[0] == 25U && delays[1] == 75U && delays[2] == 10U, "Per-frame GIF delays mismatch");

            verify_gif_with_wic(out_gif, 3U, 120U, 80U);
        }

        // 2. Rotated 90 deg + play once (no NETSCAPE2.0) + max_dimension downscale
        {
            const fs::path out_gif = temp_dir / L"rotated_once.gif";
            lpb_encode_gif_request_v1 req{};
            req.struct_size = sizeof(req);
            req.api_version = 1U;
            req.max_dimension = 60U; // 120x80 -> 60x40, rotated 90 -> 40x60
            req.fit_mode = 1U;
            req.rotation_degrees = 90;
            req.flip_horizontal = 1U;
            req.loop_count = 1U; // play once
            req.dither = 0U;
            req.max_colors = 128U;

            lpb_gif_frame_v1 frames[2]{};
            frames[0].struct_size = sizeof(lpb_gif_frame_v1);
            frames[0].width = 120U; frames[0].height = 80U; frames[0].stride = 360U;
            frames[0].duration_us = 100000LL;
            frames[0].rgb24_pixels = f1.data();

            frames[1].struct_size = sizeof(lpb_gif_frame_v1);
            frames[1].width = 120U; frames[1].height = 80U; frames[1].stride = 360U;
            frames[1].duration_us = 100000LL;
            frames[1].rgb24_pixels = f2.data();

            const lpb_result r = lpb_encode_gif_v1(ctx, to_utf8(out_gif).c_str(), &req, frames, 2U);
            require(r == LPB_RESULT_OK, "lpb_encode_gif_v1 rotated/scaled failed");

            const auto bytes = read_all_bytes(out_gif);
            const std::string as_str(reinterpret_cast<const char*>(bytes.data()), bytes.size());
            require(as_str.find("NETSCAPE2.0") == std::string::npos, "Play-once GIF must omit NETSCAPE2.0");

            verify_gif_with_wic(out_gif, 2U, 40U, 60U);
        }

        lpb_destroy_context(ctx);
        fs::remove_all(temp_dir, ec);
        if (com_init) CoUninitialize();
        std::cout << "FRZ04_GifEncoder passed\n";
        return 0;
    }
    catch (const std::exception& ex)
    {
        if (com_init) CoUninitialize();
        std::cerr << "FRZ04_GifEncoder FAILED: " << ex.what() << "\n";
        return 1;
    }
}
