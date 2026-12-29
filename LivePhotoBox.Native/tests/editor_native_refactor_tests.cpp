#include "livephotobox_native.h"
#include "containers/isobmff_mebx_transplant.h"
#include "metadata/edit_photo_tags.h"

#include <algorithm>
#include <array>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <iostream>
#include <span>
#include <stdexcept>
#include <string>
#include <vector>

#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>
#include <wincodec.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mfreadwrite.h>

#pragma comment(lib, "windowscodecs.lib")
#pragma comment(lib, "ole32.lib")
#pragma comment(lib, "mfplat.lib")
#pragma comment(lib, "mfreadwrite.lib")
#pragma comment(lib, "mfuuid.lib")

namespace fs = std::filesystem;

extern "C" {
LPB_API lpb_result LPB_CALL lpb_read_photo_tags_v1(
    lpb_context* context, const char* path, uint8_t* data, uint32_t capacity, uint32_t* written);
LPB_API lpb_result LPB_CALL lpb_write_photo_tags_v1(
    lpb_context* context, const char* source_path, const char* output_path,
    const uint8_t* patch_data, uint32_t patch_size);
LPB_API lpb_result LPB_CALL lpb_read_editor_movie_v2(
    lpb_context* context, const char* path, uint64_t offset, uint64_t length, char* data, uint32_t capacity);
}

namespace {

void require(bool cond, const std::string& msg)
{
    if (!cond) throw std::runtime_error(msg);
}

std::string to_utf8(const fs::path& p)
{
    const auto u8 = p.u8string();
    return std::string(reinterpret_cast<const char*>(u8.data()), u8.size());
}

std::string last_error(lpb_context* ctx)
{
    char buf[512]{};
    size_t req = 0U;
    lpb_get_last_error(ctx, buf, sizeof(buf), &req);
    return std::string(buf);
}

std::vector<uint8_t> read_file(const fs::path& p)
{
    std::ifstream ifs(p, std::ios::binary | std::ios::ate);
    require(ifs.is_open(), "Cannot open file for reading: " + to_utf8(p));
    const auto sz = static_cast<size_t>(ifs.tellg());
    ifs.seekg(0, std::ios::beg);
    std::vector<uint8_t> data(sz);
    if (sz > 0U)
        require(static_cast<bool>(ifs.read(reinterpret_cast<char*>(data.data()), static_cast<std::streamsize>(sz))),
            "Failed reading file: " + to_utf8(p));
    return data;
}

void write_file(const fs::path& p, std::span<const uint8_t> bytes)
{
    std::ofstream ofs(p, std::ios::binary | std::ios::trunc);
    require(ofs.is_open(), "Cannot open file for writing: " + to_utf8(p));
    if (!bytes.empty())
        ofs.write(reinterpret_cast<const char*>(bytes.data()), static_cast<std::streamsize>(bytes.size()));
    require(ofs.good(), "Failed writing file: " + to_utf8(p));
}

void put_u16_le(std::vector<uint8_t>& b, uint16_t v)
{
    b.push_back(static_cast<uint8_t>(v & 0xFFU));
    b.push_back(static_cast<uint8_t>((v >> 8U) & 0xFFU));
}

void put_u32_le(std::vector<uint8_t>& b, uint32_t v)
{
    b.push_back(static_cast<uint8_t>(v & 0xFFU));
    b.push_back(static_cast<uint8_t>((v >> 8U) & 0xFFU));
    b.push_back(static_cast<uint8_t>((v >> 16U) & 0xFFU));
    b.push_back(static_cast<uint8_t>((v >> 24U) & 0xFFU));
}

void put_u16_be(std::vector<uint8_t>& b, uint16_t v)
{
    b.push_back(static_cast<uint8_t>((v >> 8U) & 0xFFU));
    b.push_back(static_cast<uint8_t>(v & 0xFFU));
}

void put_u32_be(std::vector<uint8_t>& b, uint32_t v)
{
    b.push_back(static_cast<uint8_t>((v >> 24U) & 0xFFU));
    b.push_back(static_cast<uint8_t>((v >> 16U) & 0xFFU));
    b.push_back(static_cast<uint8_t>((v >> 8U) & 0xFFU));
    b.push_back(static_cast<uint8_t>(v & 0xFFU));
}

uint16_t get_u16_le(const uint8_t* p)
{
    return static_cast<uint16_t>(p[0] | (static_cast<uint16_t>(p[1]) << 8U));
}

uint32_t get_u32_le(const uint8_t* p)
{
    return static_cast<uint32_t>(p[0]) | (static_cast<uint32_t>(p[1]) << 8U) |
           (static_cast<uint32_t>(p[2]) << 16U) | (static_cast<uint32_t>(p[3]) << 24U);
}

uint32_t get_u32_be(const uint8_t* p)
{
    return (static_cast<uint32_t>(p[0]) << 24U) | (static_cast<uint32_t>(p[1]) << 16U) |
           (static_cast<uint32_t>(p[2]) << 8U) | static_cast<uint32_t>(p[3]);
}

void write_solid_bmp24(const fs::path& path, uint32_t w, uint32_t h, uint8_t r, uint8_t g, uint8_t b)
{
    const uint32_t row_bytes = (w * 3U + 3U) & ~3U;
    const uint32_t img_size = row_bytes * h;
    const uint32_t file_size = 54U + img_size;
    std::vector<uint8_t> bmp;
    bmp.reserve(file_size);
    bmp.push_back('B'); bmp.push_back('M');
    put_u32_le(bmp, file_size);
    put_u32_le(bmp, 0U);
    put_u32_le(bmp, 54U);
    put_u32_le(bmp, 40U);
    put_u32_le(bmp, w);
    put_u32_le(bmp, h);
    put_u16_le(bmp, 1U);
    put_u16_le(bmp, 24U);
    put_u32_le(bmp, 0U);
    put_u32_le(bmp, img_size);
    put_u32_le(bmp, 2835U);
    put_u32_le(bmp, 2835U);
    put_u32_le(bmp, 0U);
    put_u32_le(bmp, 0U);
    std::vector<uint8_t> row(row_bytes, 0U);
    for (uint32_t x = 0U; x < w; ++x)
    {
        row[x * 3U + 0U] = b;
        row[x * 3U + 1U] = g;
        row[x * 3U + 2U] = r;
    }
    for (uint32_t y = 0U; y < h; ++y)
        bmp.insert(bmp.end(), row.begin(), row.end());
    write_file(path, bmp);
}

void decode_image_rgb24_wic(const fs::path& path, std::vector<uint8_t>& out_rgb, uint32_t& out_w, uint32_t& out_h)
{
    IWICImagingFactory* factory = nullptr;
    require(SUCCEEDED(CoCreateInstance(CLSID_WICImagingFactory, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&factory))) && factory,
        "WIC factory creation failed");
    IWICBitmapDecoder* decoder = nullptr;
    require(SUCCEEDED(factory->CreateDecoderFromFilename(path.c_str(), nullptr, GENERIC_READ, WICDecodeMetadataCacheOnLoad, &decoder)) && decoder,
        "WIC decode failed: " + to_utf8(path));
    IWICBitmapFrameDecode* frame = nullptr;
    require(SUCCEEDED(decoder->GetFrame(0, &frame)) && frame, "WIC GetFrame failed");
    IWICFormatConverter* conv = nullptr;
    require(SUCCEEDED(factory->CreateFormatConverter(&conv)) && conv, "WIC CreateFormatConverter failed");
    require(SUCCEEDED(conv->Initialize(frame, GUID_WICPixelFormat24bppRGB, WICBitmapDitherTypeNone, nullptr, 0.0, WICBitmapPaletteTypeCustom)),
        "WIC converter init failed");
    UINT w = 0, h = 0;
    require(SUCCEEDED(conv->GetSize(&w, &h)) && w > 0U && h > 0U, "WIC GetSize failed");
    out_w = w;
    out_h = h;
    out_rgb.resize(static_cast<size_t>(w) * h * 3U);
    require(SUCCEEDED(conv->CopyPixels(nullptr, w * 3U, static_cast<UINT>(out_rgb.size()), out_rgb.data())), "WIC CopyPixels failed");
    conv->Release();
    frame->Release();
    decoder->Release();
    factory->Release();
}

void verify_gif_wic(const fs::path& path, uint32_t expected_w, uint32_t expected_h, uint32_t expected_frames)
{
    IWICImagingFactory* factory = nullptr;
    require(SUCCEEDED(CoCreateInstance(CLSID_WICImagingFactory, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&factory))) && factory,
        "WIC factory failed");
    IWICBitmapDecoder* decoder = nullptr;
    require(SUCCEEDED(factory->CreateDecoderFromFilename(path.c_str(), nullptr, GENERIC_READ, WICDecodeMetadataCacheOnLoad, &decoder)) && decoder,
        "WIC GIF decode failed");
    UINT fc = 0;
    require(SUCCEEDED(decoder->GetFrameCount(&fc)) && fc == expected_frames, "WIC GIF frame count mismatch");
    IWICBitmapFrameDecode* frame = nullptr;
    require(SUCCEEDED(decoder->GetFrame(0, &frame)) && frame, "WIC GIF GetFrame failed");
    UINT fw = 0, fh = 0;
    require(SUCCEEDED(frame->GetSize(&fw, &fh)), "WIC GIF GetSize failed");
    frame->Release();
    decoder->Release();
    factory->Release();
    require(fw == expected_w && fh == expected_h,
        "WIC GIF size mismatch: got " + std::to_string(fw) + "x" + std::to_string(fh) +
        ", expected " + std::to_string(expected_w) + "x" + std::to_string(expected_h));
}

std::vector<uint8_t> make_box(const char type[4], std::span<const uint8_t> body)
{
    std::vector<uint8_t> b;
    b.reserve(8U + body.size());
    put_u32_be(b, static_cast<uint32_t>(8U + body.size()));
    b.insert(b.end(), type, type + 4);
    b.insert(b.end(), body.begin(), body.end());
    return b;
}

// Build a minimal valid QuickTime MOV containing a single 48kHz 16-bit PCM (sowt) audio track with arbitrary channel count.
std::vector<uint8_t> build_pcm_audio_mov(uint32_t sample_rate, uint16_t channels, const std::vector<int16_t>& interleaved_samples)
{
    const uint32_t frame_count = static_cast<uint32_t>(interleaved_samples.size() / channels);
    const uint32_t bytes_per_frame = static_cast<uint32_t>(channels) * 2U;
    std::vector<uint8_t> pcm_data(interleaved_samples.size() * 2U);
    if (!pcm_data.empty())
        std::memcpy(pcm_data.data(), interleaved_samples.data(), pcm_data.size());

    std::vector<uint8_t> ftyp_body;
    ftyp_body.insert(ftyp_body.end(), {'q', 't', ' ', ' '});
    put_u32_be(ftyp_body, 0x20050300U);
    ftyp_body.insert(ftyp_body.end(), {'q', 't', ' ', ' '});
    const auto ftyp = make_box("ftyp", ftyp_body);

    const auto mdat = make_box("mdat", pcm_data);
    const uint32_t chunk_offset = static_cast<uint32_t>(ftyp.size() + 8U);

    // mvhd (v0, 100 bytes body)
    std::vector<uint8_t> mvhd_body(100U, 0U);
    auto set_be32 = [](std::vector<uint8_t>& v, size_t off, uint32_t val) {
        v[off + 0] = static_cast<uint8_t>((val >> 24U) & 0xFFU);
        v[off + 1] = static_cast<uint8_t>((val >> 16U) & 0xFFU);
        v[off + 2] = static_cast<uint8_t>((val >> 8U) & 0xFFU);
        v[off + 3] = static_cast<uint8_t>(val & 0xFFU);
    };
    set_be32(mvhd_body, 12U, sample_rate);
    set_be32(mvhd_body, 16U, frame_count);
    set_be32(mvhd_body, 20U, 0x00010000U); // rate 1.0
    mvhd_body[24] = 0x01U; // volume 1.0
    set_be32(mvhd_body, 36U, 0x00010000U);
    set_be32(mvhd_body, 52U, 0x00010000U);
    set_be32(mvhd_body, 68U, 0x40000000U);
    set_be32(mvhd_body, 96U, 2U); // next_track_id
    const auto mvhd = make_box("mvhd", mvhd_body);

    // tkhd (v0, 84 bytes body)
    std::vector<uint8_t> tkhd_body(84U, 0U);
    tkhd_body[3] = 0x03U; // enabled + in_movie
    set_be32(tkhd_body, 12U, 1U); // track_id
    set_be32(tkhd_body, 20U, frame_count);
    tkhd_body[36] = 0x01U; // volume 1.0
    set_be32(tkhd_body, 40U, 0x00010000U);
    set_be32(tkhd_body, 56U, 0x00010000U);
    set_be32(tkhd_body, 72U, 0x40000000U);
    const auto tkhd = make_box("tkhd", tkhd_body);

    // mdhd (v0, 24 bytes body)
    std::vector<uint8_t> mdhd_body(24U, 0U);
    set_be32(mdhd_body, 12U, sample_rate);
    set_be32(mdhd_body, 16U, frame_count);
    const auto mdhd = make_box("mdhd", mdhd_body);

    // hdlr (soun)
    std::vector<uint8_t> hdlr_body(25U, 0U);
    std::memcpy(hdlr_body.data() + 8U, "soun", 4U);
    const auto hdlr = make_box("hdlr", hdlr_body);

    // smhd
    std::vector<uint8_t> smhd_body(8U, 0U);
    const auto smhd = make_box("smhd", smhd_body);

    // dinf -> dref -> url
    std::vector<uint8_t> url_body(4U, 0U);
    url_body[3] = 1U;
    const auto url = make_box("url ", url_body);
    std::vector<uint8_t> dref_body(8U, 0U);
    set_be32(dref_body, 4U, 1U);
    dref_body.insert(dref_body.end(), url.begin(), url.end());
    const auto dref = make_box("dref", dref_body);
    const auto dinf = make_box("dinf", dref);

    // stsd -> sowt (version 0 sound sample entry: 28 bytes body)
    std::vector<uint8_t> sowt_body(28U, 0U);
    sowt_body[7] = 1U; // data_ref_index = 1
    sowt_body[16] = static_cast<uint8_t>((channels >> 8U) & 0xFFU);
    sowt_body[17] = static_cast<uint8_t>(channels & 0xFFU);
    sowt_body[19] = 16U; // sample_size = 16 bits
    set_be32(sowt_body, 24U, sample_rate << 16U); // 16.16 fixed point sample rate
    const auto sowt = make_box("sowt", sowt_body);
    std::vector<uint8_t> stsd_body(8U, 0U);
    set_be32(stsd_body, 4U, 1U);
    stsd_body.insert(stsd_body.end(), sowt.begin(), sowt.end());
    const auto stsd = make_box("stsd", stsd_body);

    // stts: 1 entry (frame_count, delta=1)
    std::vector<uint8_t> stts_body(16U, 0U);
    set_be32(stts_body, 4U, 1U);
    set_be32(stts_body, 8U, frame_count);
    set_be32(stts_body, 12U, 1U);
    const auto stts = make_box("stts", stts_body);

    // stsc: 1 entry (first_chunk=1, samples_per_chunk=frame_count, desc=1)
    std::vector<uint8_t> stsc_body(20U, 0U);
    set_be32(stsc_body, 4U, 1U);
    set_be32(stsc_body, 8U, 1U);
    set_be32(stsc_body, 12U, frame_count);
    set_be32(stsc_body, 16U, 1U);
    const auto stsc = make_box("stsc", stsc_body);

    // stsz: constant sample_size=bytes_per_frame, frame_count
    std::vector<uint8_t> stsz_body(12U, 0U);
    set_be32(stsz_body, 4U, bytes_per_frame);
    set_be32(stsz_body, 8U, frame_count);
    const auto stsz = make_box("stsz", stsz_body);

    // stco: 1 entry (chunk_offset)
    std::vector<uint8_t> stco_body(12U, 0U);
    set_be32(stco_body, 4U, 1U);
    set_be32(stco_body, 8U, chunk_offset);
    const auto stco = make_box("stco", stco_body);

    std::vector<uint8_t> stbl_body;
    for (const auto* b : {&stsd, &stts, &stsc, &stsz, &stco})
        stbl_body.insert(stbl_body.end(), b->begin(), b->end());
    const auto stbl = make_box("stbl", stbl_body);

    std::vector<uint8_t> minf_body;
    for (const auto* b : {&smhd, &dinf, &stbl})
        minf_body.insert(minf_body.end(), b->begin(), b->end());
    const auto minf = make_box("minf", minf_body);

    std::vector<uint8_t> mdia_body;
    for (const auto* b : {&mdhd, &hdlr, &minf})
        mdia_body.insert(mdia_body.end(), b->begin(), b->end());
    const auto mdia = make_box("mdia", mdia_body);

    std::vector<uint8_t> trak_body;
    trak_body.insert(trak_body.end(), tkhd.begin(), tkhd.end());
    trak_body.insert(trak_body.end(), mdia.begin(), mdia.end());
    const auto trak = make_box("trak", trak_body);

    std::vector<uint8_t> moov_body;
    moov_body.insert(moov_body.end(), mvhd.begin(), mvhd.end());
    moov_body.insert(moov_body.end(), trak.begin(), trak.end());
    const auto moov = make_box("moov", moov_body);

    std::vector<uint8_t> mov;
    mov.insert(mov.end(), ftyp.begin(), ftyp.end());
    mov.insert(mov.end(), mdat.begin(), mdat.end());
    mov.insert(mov.end(), moov.begin(), moov.end());
    return mov;
}

float measure_audio_peak_mf(const fs::path& video_path, uint32_t& out_channels)
{
    out_channels = 0U;
    IMFSourceReader* reader = nullptr;
    require(SUCCEEDED(MFCreateSourceReaderFromURL(video_path.c_str(), nullptr, &reader)) && reader,
        "MFCreateSourceReaderFromURL failed for audio verification");
    require(SUCCEEDED(reader->SetStreamSelection(static_cast<DWORD>(MF_SOURCE_READER_ALL_STREAMS), FALSE)), "Deselect all failed");
    require(SUCCEEDED(reader->SetStreamSelection(static_cast<DWORD>(MF_SOURCE_READER_FIRST_AUDIO_STREAM), TRUE)), "Select audio failed");

    IMFMediaType* float_type = nullptr;
    require(SUCCEEDED(MFCreateMediaType(&float_type)) && float_type, "MFCreateMediaType failed");
    require(SUCCEEDED(float_type->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Audio)), "Set major audio failed");
    require(SUCCEEDED(float_type->SetGUID(MF_MT_SUBTYPE, MFAudioFormat_Float)), "Set subtype float failed");
    require(SUCCEEDED(reader->SetCurrentMediaType(static_cast<DWORD>(MF_SOURCE_READER_FIRST_AUDIO_STREAM), nullptr, float_type)),
        "SetCurrentMediaType float failed");
    float_type->Release();

    IMFMediaType* actual_type = nullptr;
    if (SUCCEEDED(reader->GetCurrentMediaType(static_cast<DWORD>(MF_SOURCE_READER_FIRST_AUDIO_STREAM), &actual_type)) && actual_type)
    {
        UINT32 ch = 0U;
        if (SUCCEEDED(actual_type->GetUINT32(MF_MT_AUDIO_NUM_CHANNELS, &ch)))
            out_channels = ch;
        actual_type->Release();
    }

    float max_abs = 0.0f;
    for (int iter = 0; iter < 5000; ++iter)
    {
        DWORD idx = 0U, flags = 0U;
        LONGLONG ts = 0;
        IMFSample* sample = nullptr;
        const HRESULT hr = reader->ReadSample(static_cast<DWORD>(MF_SOURCE_READER_FIRST_AUDIO_STREAM), 0U, &idx, &flags, &ts, &sample);
        if (FAILED(hr) || (flags & MF_SOURCE_READERF_ENDOFSTREAM) != 0U)
        {
            if (sample) sample->Release();
            break;
        }
        if (!sample) continue;
        IMFMediaBuffer* buf = nullptr;
        if (SUCCEEDED(sample->ConvertToContiguousBuffer(&buf)) && buf)
        {
            BYTE* ptr = nullptr;
            DWORD len = 0U;
            if (SUCCEEDED(buf->Lock(&ptr, nullptr, &len)) && ptr)
            {
                const size_t n = len / sizeof(float);
                const auto* flt = reinterpret_cast<const float*>(ptr);
                for (size_t i = 0U; i < n; ++i)
                {
                    if (std::isfinite(flt[i]))
                        max_abs = std::max(max_abs, std::fabs(flt[i]));
                }
                buf->Unlock();
            }
            buf->Release();
        }
        sample->Release();
    }
    reader->Release();
    return max_abs;
}

std::vector<uint8_t> extract_jpeg_exif(std::span<const uint8_t> bytes)
{
    size_t pos = 2U;
    while (pos + 2U <= bytes.size())
    {
        if (bytes[pos] != 0xFFU) break;
        while (pos < bytes.size() && bytes[pos] == 0xFFU) ++pos;
        if (pos >= bytes.size()) break;
        const uint8_t marker = bytes[pos++];
        if (marker == 0xDAU || marker == 0xD9U) break;
        if (marker == 0x00U || (marker >= 0xD0U && marker <= 0xD7U)) continue;
        if (pos + 2U > bytes.size()) break;
        const uint16_t len = static_cast<uint16_t>((static_cast<uint16_t>(bytes[pos]) << 8U) | bytes[pos + 1U]);
        if (len < 2U || pos + len > bytes.size()) break;
        if (marker == 0xE1U && len >= 8U && std::memcmp(bytes.data() + pos + 2U, "Exif\0\0", 6U) == 0)
            return std::vector<uint8_t>(bytes.begin() + static_cast<ptrdiff_t>(pos + 2U), bytes.begin() + static_cast<ptrdiff_t>(pos + len));
        pos += len;
    }
    return {};
}

// Build a rich little-endian EXIF APP1 payload containing IFD0 (Make, Model, Software, DateTime, ExifIFD, GPSIFD),
// ExifIFD (DateTimeOriginal, DateTimeDigitized, MakerNote sentinel), and GPSIFD (Lat/Lon + GPSTimeStamp + GPSDateStamp + GPSImgDirection).
std::vector<uint8_t> build_rich_test_exif(uint32_t& out_makernote_offset, std::vector<uint8_t>& out_makernote_payload)
{
    out_makernote_payload.resize(64U);
    for (size_t i = 0U; i < out_makernote_payload.size(); ++i)
        out_makernote_payload[i] = static_cast<uint8_t>(0xA0U ^ static_cast<uint8_t>(i));
    std::memcpy(out_makernote_payload.data(), "Apple iOS\0\0\1MM", 14U);

    std::vector<uint8_t> tiff;
    // TIFF LE header: II, 42, IFD0=8
    tiff.insert(tiff.end(), {'I', 'I', 42, 0, 8, 0, 0, 0});

    // Reserve IFD0: 7 entries (0x010F, 0x0110, 0x0131, 0x0132, 0x013C, 0x8769, 0x8825) => 2 + 7*12 + 4 = 90 bytes at [8..98)
    const size_t ifd0_off = 8U;
    tiff.resize(ifd0_off + 90U, 0U);

    auto append_aligned = [&](std::span<const uint8_t> d) -> uint32_t {
        if (tiff.size() % 2U) tiff.push_back(0U);
        const auto off = static_cast<uint32_t>(tiff.size());
        tiff.insert(tiff.end(), d.begin(), d.end());
        return off;
    };
    auto append_str = [&](const char* s) -> uint32_t {
        return append_aligned({reinterpret_cast<const uint8_t*>(s), std::strlen(s) + 1U});
    };

    const uint32_t make_off = append_str("TestMake");
    const uint32_t model_off = append_str("TestModel 99");
    const uint32_t sw_off = append_str("OldSoftware 1.0");
    const uint32_t host_off = append_str("iPhone 13 Pro");
    const uint32_t dt0_off = append_str("2020:01:02 03:04:05");
    const uint32_t dt_orig_off = append_str("2020:01:02 03:04:05");
    const uint32_t dt_dig_off = append_str("2020:01:02 03:04:05");
    out_makernote_offset = append_aligned(out_makernote_payload);

    // ExifIFD: 3 entries (0x9003, 0x9004, 0x927C)
    if (tiff.size() % 2U) tiff.push_back(0U);
    const uint32_t exif_ifd_off = static_cast<uint32_t>(tiff.size());
    put_u16_le(tiff, 3U);
    auto push_entry = [&](std::vector<uint8_t>& buf, uint16_t tag, uint16_t type, uint32_t cnt, uint32_t val) {
        put_u16_le(buf, tag);
        put_u16_le(buf, type);
        put_u32_le(buf, cnt);
        put_u32_le(buf, val);
    };
    push_entry(tiff, 0x9003U, 2U, 20U, dt_orig_off);
    push_entry(tiff, 0x9004U, 2U, 20U, dt_dig_off);
    push_entry(tiff, 0x927CU, 7U, static_cast<uint32_t>(out_makernote_payload.size()), out_makernote_offset);
    put_u32_le(tiff, 0U);

    // GPS values (including extra tags 0x0007 GPSTimeStamp, 0x0011 GPSImgDirection, 0x001D GPSDateStamp)
    std::vector<uint8_t> dms(24U, 0U);
    dms[0] = 35U; dms[4] = 1U; dms[8] = 40U; dms[12] = 1U; dms[20] = 1U;
    const uint32_t lat_off = append_aligned(dms);
    const uint32_t lon_off = append_aligned(dms);
    const uint32_t gps_ts_off = append_aligned(dms);
    std::vector<uint8_t> dir_rat(8U, 0U);
    dir_rat[0] = 180U; dir_rat[4] = 1U;
    const uint32_t gps_dir_off = append_aligned(dir_rat);
    const uint32_t gps_date_off = append_str("2020:01:02");

    if (tiff.size() % 2U) tiff.push_back(0U);
    const uint32_t gps_ifd_off = static_cast<uint32_t>(tiff.size());
    put_u16_le(tiff, 7U);
    push_entry(tiff, 0x0001U, 2U, 2U, static_cast<uint32_t>('N'));
    push_entry(tiff, 0x0002U, 5U, 3U, lat_off);
    push_entry(tiff, 0x0003U, 2U, 2U, static_cast<uint32_t>('E'));
    push_entry(tiff, 0x0004U, 5U, 3U, lon_off);
    push_entry(tiff, 0x0007U, 5U, 3U, gps_ts_off);
    push_entry(tiff, 0x0011U, 5U, 1U, gps_dir_off);
    push_entry(tiff, 0x001DU, 2U, 11U, gps_date_off);
    put_u32_le(tiff, 0U);

    // Fill IFD0 table at offset 8
    std::vector<uint8_t> ifd0;
    put_u16_le(ifd0, 7U);
    push_entry(ifd0, 0x010FU, 2U, 9U, make_off);
    push_entry(ifd0, 0x0110U, 2U, 13U, model_off);
    push_entry(ifd0, 0x0131U, 2U, 16U, sw_off);
    push_entry(ifd0, 0x0132U, 2U, 20U, dt0_off);
    push_entry(ifd0, 0x013CU, 2U, 14U, host_off);
    push_entry(ifd0, 0x8769U, 4U, 1U, exif_ifd_off);
    push_entry(ifd0, 0x8825U, 4U, 1U, gps_ifd_off);
    put_u32_le(ifd0, 0U);
    std::memcpy(tiff.data() + ifd0_off, ifd0.data(), ifd0.size());

    std::vector<uint8_t> app1{'E', 'x', 'i', 'f', 0, 0};
    app1.insert(app1.end(), tiff.begin(), tiff.end());
    return app1;
}

void inject_app1_into_jpeg(const fs::path& src_jpg, const fs::path& dst_jpg, std::span<const uint8_t> app1_payload)
{
    const auto orig = read_file(src_jpg);
    require(orig.size() >= 4U && orig[0] == 0xFFU && orig[1] == 0xD8U, "Invalid JPEG input");
    std::vector<uint8_t> out;
    out.push_back(0xFFU);
    out.push_back(0xD8U);
    out.push_back(0xFFU);
    out.push_back(0xE1U);
    const uint16_t len = static_cast<uint16_t>(app1_payload.size() + 2U);
    put_u16_be(out, len);
    out.insert(out.end(), app1_payload.begin(), app1_payload.end());
    // Strip any existing Exif APP1 while copying rest
    size_t pos = 2U;
    while (pos + 2U <= orig.size() && orig[pos] == 0xFFU)
    {
        const uint8_t marker = orig[pos + 1U];
        if (marker == 0xDAU || marker == 0xD9U) break;
        if (pos + 4U > orig.size()) break;
        const uint16_t slen = static_cast<uint16_t>((static_cast<uint16_t>(orig[pos + 2U]) << 8U) | orig[pos + 3U]);
        if (slen < 2U || pos + 2U + slen > orig.size()) break;
        if (marker == 0xE1U && slen >= 8U && std::memcmp(orig.data() + pos + 4U, "Exif\0\0", 6U) == 0)
        {
            pos += 2U + slen;
            continue;
        }
        out.insert(out.end(), orig.begin() + static_cast<ptrdiff_t>(pos), orig.begin() + static_cast<ptrdiff_t>(pos + 2U + slen));
        pos += 2U + slen;
    }
    out.insert(out.end(), orig.begin() + static_cast<ptrdiff_t>(pos), orig.end());
    write_file(dst_jpg, out);
}

void append_patch_record(std::vector<uint8_t>& wire, uint16_t dir, uint16_t tag, uint16_t type,
    uint32_t count, std::span<const uint8_t> payload)
{
    put_u16_le(wire, dir);
    put_u16_le(wire, tag);
    put_u16_le(wire, type);
    put_u16_le(wire, 0U);
    put_u32_le(wire, count);
    wire.insert(wire.end(), payload.begin(), payload.end());
}

std::string find_wire_ascii_tag(std::span<const uint8_t> wire, uint16_t target_dir, uint16_t target_tag, bool& found)
{
    found = false;
    size_t pos = 0U;
    while (pos + 12U <= wire.size())
    {
        const uint16_t dir = get_u16_le(wire.data() + pos);
        const uint16_t tag = get_u16_le(wire.data() + pos + 2U);
        const uint16_t type = get_u16_le(wire.data() + pos + 4U);
        const uint32_t count = get_u32_le(wire.data() + pos + 8U);
        const size_t sz = lpb::media::photo_tags::value_size(type, count);
        require(pos + 12U + sz <= wire.size(), "Corrupt photo_tags wire");
        if (dir == target_dir && tag == target_tag)
        {
            found = true;
            std::string s(reinterpret_cast<const char*>(wire.data() + pos + 12U), sz);
            while (!s.empty() && s.back() == '\0') s.pop_back();
            return s;
        }
        pos += 12U + sz;
    }
    return {};
}

// Helper to inject a QuickTime mdta meta box (with make/model/software/creationdate/location/custom) + udta/©xyz into an MP4/MOV
std::vector<uint8_t> inject_quicktime_camera_meta_into_mp4(std::span<const uint8_t> mp4)
{
    // First use write_editor_video_metadata to ensure moov/meta exists, then augment keys/ilst + udta/©xyz cleanly.
    std::vector<uint8_t> with_meta;
    require(lpb::media::write_editor_video_metadata(mp4, "2020-01-01T00:00:00Z", "+35.6895+139.6917/", with_meta),
        "Failed priming meta box");

    // Locate moov in with_meta
    size_t pos = 0U;
    size_t moov_start = 0U, moov_end = 0U;
    while (pos + 8U <= with_meta.size())
    {
        const uint32_t sz = get_u32_be(with_meta.data() + pos);
        require(sz >= 8U && pos + sz <= with_meta.size(), "Malformed MP4 box");
        if (std::memcmp(with_meta.data() + pos + 4U, "moov", 4U) == 0)
        {
            moov_start = pos;
            moov_end = pos + sz;
            break;
        }
        pos += sz;
    }
    require(moov_end > moov_start, "Missing moov");

    // Rebuild moov replacing existing meta with rich keys/ilst + udta/©xyz and adding track-level meta to first trak
    std::vector<uint8_t> moov_children;
    bool injected_trak_meta = false;
    size_t cpos = moov_start + 8U;
    while (cpos + 8U <= moov_end)
    {
        const uint32_t sz = get_u32_be(with_meta.data() + cpos);
        require(sz >= 8U && cpos + sz <= moov_end, "Malformed moov child");
        if (std::memcmp(with_meta.data() + cpos + 4U, "trak", 4U) == 0 && !injected_trak_meta)
        {
            injected_trak_meta = true;
            std::vector<uint8_t> trak_body(
                with_meta.begin() + static_cast<ptrdiff_t>(cpos + 8U),
                with_meta.begin() + static_cast<ptrdiff_t>(cpos + sz));

            std::vector<uint8_t> thdlr_body(24U, 0U);
            std::memcpy(thdlr_body.data() + 8U, "mdta", 4U);
            const auto thdlr = make_box("hdlr", thdlr_body);

            const std::vector<std::pair<std::string, std::string>> tkv = {
                {"com.apple.quicktime.camera.lens_model", "iPhone 13 Pro back camera 5.7mm f/1.5"},
                {"com.apple.quicktime.camera.focal_length.35mm_equivalent", "26"}
            };
            std::vector<uint8_t> tkeys_body(8U, 0U);
            tkeys_body[7] = static_cast<uint8_t>(tkv.size());
            std::vector<uint8_t> tilst_body;
            for (size_t i = 0U; i < tkv.size(); ++i)
            {
                const auto& [k, v] = tkv[i];
                const auto kbox = make_box("mdta", {reinterpret_cast<const uint8_t*>(k.data()), k.size()});
                tkeys_body.insert(tkeys_body.end(), kbox.begin(), kbox.end());
                std::vector<uint8_t> dbody(8U, 0U);
                dbody[3] = 1U;
                dbody.insert(dbody.end(), v.begin(), v.end());
                const auto dbox = make_box("data", dbody);
                std::vector<uint8_t> item;
                put_u32_be(item, static_cast<uint32_t>(8U + dbox.size()));
                put_u32_be(item, static_cast<uint32_t>(i + 1U));
                item.insert(item.end(), dbox.begin(), dbox.end());
                tilst_body.insert(tilst_body.end(), item.begin(), item.end());
            }
            const auto tkeys = make_box("keys", tkeys_body);
            const auto tilst = make_box("ilst", tilst_body);
            std::vector<uint8_t> tmeta_body; // QuickTime direct-child meta (non-FullBox, matching real iPhone MOV)
            tmeta_body.insert(tmeta_body.end(), thdlr.begin(), thdlr.end());
            tmeta_body.insert(tmeta_body.end(), tkeys.begin(), tkeys.end());
            tmeta_body.insert(tmeta_body.end(), tilst.begin(), tilst.end());
            const auto tmeta = make_box("meta", tmeta_body);
            trak_body.insert(trak_body.end(), tmeta.begin(), tmeta.end());
            const auto new_trak = make_box("trak", trak_body);
            moov_children.insert(moov_children.end(), new_trak.begin(), new_trak.end());
        }
        else if (std::memcmp(with_meta.data() + cpos + 4U, "meta", 4U) != 0 &&
            std::memcmp(with_meta.data() + cpos + 4U, "udta", 4U) != 0)
        {
            moov_children.insert(moov_children.end(),
                with_meta.begin() + static_cast<ptrdiff_t>(cpos),
                with_meta.begin() + static_cast<ptrdiff_t>(cpos + sz));
        }
        cpos += sz;
    }

    // Build moov/meta (FullBox: version/flags = 0, hdlr=mdta, keys, ilst)
    std::vector<uint8_t> hdlr_body(24U, 0U);
    std::memcpy(hdlr_body.data() + 8U, "mdta", 4U);
    const auto hdlr = make_box("hdlr", hdlr_body);

    const std::vector<std::pair<std::string, std::string>> kv = {
        {"com.apple.quicktime.make", "Apple"},
        {"com.apple.quicktime.model", "iPhone 16 Pro"},
        {"com.apple.quicktime.software", "18.2"},
        {"com.apple.quicktime.creationdate", "2020-01-01T00:00:00Z"},
        {"com.apple.quicktime.location.ISO6709", "+35.6895+139.6917/"},
        {"com.apple.quicktime.location.accuracy.horizontal", "3.595617"},
        {"com.example.keepme", "preserved-value"}
    };

    std::vector<uint8_t> keys_body(8U, 0U);
    keys_body[7] = static_cast<uint8_t>(kv.size());
    std::vector<uint8_t> ilst_body;
    for (size_t i = 0U; i < kv.size(); ++i)
    {
        const auto& [k, v] = kv[i];
        const auto kbox = make_box("mdta", {reinterpret_cast<const uint8_t*>(k.data()), k.size()});
        keys_body.insert(keys_body.end(), kbox.begin(), kbox.end());

        std::vector<uint8_t> data_body(8U, 0U);
        data_body[3] = 1U; // UTF-8
        data_body.insert(data_body.end(), v.begin(), v.end());
        const auto dbox = make_box("data", data_body);

        std::vector<uint8_t> item;
        put_u32_be(item, static_cast<uint32_t>(8U + dbox.size()));
        put_u32_be(item, static_cast<uint32_t>(i + 1U));
        item.insert(item.end(), dbox.begin(), dbox.end());
        ilst_body.insert(ilst_body.end(), item.begin(), item.end());
    }
    const auto keys = make_box("keys", keys_body);
    const auto ilst = make_box("ilst", ilst_body);

    std::vector<uint8_t> meta_body(4U, 0U);
    meta_body.insert(meta_body.end(), hdlr.begin(), hdlr.end());
    meta_body.insert(meta_body.end(), keys.begin(), keys.end());
    meta_body.insert(meta_body.end(), ilst.begin(), ilst.end());
    const auto meta = make_box("meta", meta_body);
    moov_children.insert(moov_children.end(), meta.begin(), meta.end());

    // Add udta/©xyz
    const std::string xyz_val = "+35.6895+139.6917/";
    std::vector<uint8_t> xyz_body;
    put_u16_be(xyz_body, static_cast<uint16_t>(xyz_val.size()));
    put_u16_be(xyz_body, 0x15C7U);
    xyz_body.insert(xyz_body.end(), xyz_val.begin(), xyz_val.end());
    const char xyz_type[4] = {static_cast<char>(0xA9), 'x', 'y', 'z'};
    const auto xyz = make_box(xyz_type, xyz_body);
    const auto udta = make_box("udta", xyz);
    moov_children.insert(moov_children.end(), udta.begin(), udta.end());

    const auto new_moov = make_box("moov", moov_children);

    // Note: in our ffmpeg-muxed mp4, mdat is BEFORE moov (or check if moov is before mdat and shift stco).
    // If moov precedes mdat, shift stco offsets; simpler: verify mdat is before moov or adjust via stco scan.
    const int64_t delta = static_cast<int64_t>(new_moov.size()) - static_cast<int64_t>(moov_end - moov_start);
    std::vector<uint8_t> patched_moov = new_moov;
    if (moov_end < with_meta.size() && delta != 0)
    {
        // Shift any stco/co64 entries pointing >= moov_end
        for (size_t i = 8U; i + 16U <= patched_moov.size(); ++i)
        {
            if (std::memcmp(patched_moov.data() + i + 4U, "stco", 4U) == 0)
            {
                const uint32_t bsz = get_u32_be(patched_moov.data() + i);
                if (bsz >= 16U && i + bsz <= patched_moov.size())
                {
                    const uint32_t cnt = get_u32_be(patched_moov.data() + i + 12U);
                    if (16U + static_cast<size_t>(cnt) * 4U == bsz)
                    {
                        for (uint32_t k = 0U; k < cnt; ++k)
                        {
                            const size_t off_pos = i + 16U + k * 4U;
                            const uint32_t old_off = get_u32_be(patched_moov.data() + off_pos);
                            if (old_off >= moov_end)
                            {
                                const uint32_t shifted = static_cast<uint32_t>(static_cast<int64_t>(old_off) + delta);
                                patched_moov[off_pos + 0] = static_cast<uint8_t>((shifted >> 24U) & 0xFFU);
                                patched_moov[off_pos + 1] = static_cast<uint8_t>((shifted >> 16U) & 0xFFU);
                                patched_moov[off_pos + 2] = static_cast<uint8_t>((shifted >> 8U) & 0xFFU);
                                patched_moov[off_pos + 3] = static_cast<uint8_t>(shifted & 0xFFU);
                            }
                        }
                    }
                }
            }
        }
    }

    std::vector<uint8_t> out;
    out.insert(out.end(), with_meta.begin(), with_meta.begin() + static_cast<ptrdiff_t>(moov_start));
    out.insert(out.end(), patched_moov.begin(), patched_moov.end());
    out.insert(out.end(), with_meta.begin() + static_cast<ptrdiff_t>(moov_end), with_meta.end());
    return out;
}

bool contains_ascii(std::span<const uint8_t> haystack, std::string_view needle)
{
    if (needle.empty() || haystack.size() < needle.size()) return false;
    const auto* begin = reinterpret_cast<const char*>(haystack.data());
    const auto* end = begin + haystack.size();
    return std::search(begin, end, needle.begin(), needle.end()) != end;
}

} // namespace

int main()
{
    const HRESULT co_hr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    const bool co_init = SUCCEEDED(co_hr);
    const HRESULT mf_hr = MFStartup(MF_VERSION, MFSTARTUP_FULL);
    const bool mf_init = SUCCEEDED(mf_hr);

    try
    {
        static_assert(sizeof(lpb_edit_video_request_v1) == 56U);
        static_assert(sizeof(lpb_edit_video_request_v2) == 64U);
        static_assert(offsetof(lpb_edit_video_request_v2, fit_mode) == 56U);

        const fs::path temp_dir = fs::weakly_canonical(fs::temp_directory_path()) / L"lpb_wave1a_native_refactor_tests";
        std::error_code ec;
        fs::remove_all(temp_dir, ec);
        fs::create_directories(temp_dir);

        lpb_context* ctx = nullptr;
        require(lpb_create_context(nullptr, &ctx) == LPB_RESULT_OK && ctx != nullptr, "lpb_create_context failed");

        // Prepare shared base assets: 64x64 gray BMP, 128x32 wide red BMP, and a 64x64 base MP4
        const fs::path base_bmp = temp_dir / L"base_64x64.bmp";
        const fs::path wide_red_bmp = temp_dir / L"wide_red_128x32.bmp";
        write_solid_bmp24(base_bmp, 64U, 64U, 80U, 80U, 80U);
        write_solid_bmp24(wide_red_bmp, 128U, 32U, 220U, 20U, 20U);

        const fs::path base_mp4 = temp_dir / L"base_64x64.mp4";
        {
            lpb_encode_image_sequence_request_v1 sreq{};
            sreq.struct_size = sizeof(sreq);
            sreq.api_version = 1U;
            sreq.target_container = LPB_VIDEO_CONTAINER_MP4;
            sreq.target_codec = LPB_VIDEO_CODEC_H264;
            sreq.crf = 18;
            sreq.output_width = 64U;
            sreq.output_height = 64U;
            sreq.prefer_hardware = 0U;

            const std::string base_bmp_u8 = to_utf8(base_bmp);
            lpb_image_sequence_item_v1 item{};
            item.struct_size = sizeof(item);
            item.duration_us = 500000LL;
            item.image_path_utf8 = base_bmp_u8.c_str();

            lpb_edit_video_result_v1 sres{};
            sres.struct_size = sizeof(sres);
            sres.api_version = 1U;
            require(lpb_encode_image_sequence_v1(ctx, to_utf8(base_mp4).c_str(), &sreq, &item, 1U, &sres) == LPB_RESULT_OK,
                "Base MP4 encode failed: " + last_error(ctx));
        }

        // =========================================================================
        // TEST 1: lpb_edit_video_request_v2 CoverCrop vs ContainLetterbox on
        //         TIMELINE_IMAGE_CLIP and TIMELINE_EXTERNAL_VIDEO_CLIP
        // =========================================================================
        {
            const std::string wide_red_u8 = to_utf8(wide_red_bmp);
            auto run_fit_case = [&](uint32_t fit_mode, const fs::path& out_mp4, uint32_t op_kind, const std::string& media_u8,
                uint8_t& top_r, uint8_t& top_g, uint8_t& top_b, uint8_t& mid_r) {
                lpb_edit_video_request_v2 req{};
                req.base.struct_size = sizeof(lpb_edit_video_request_v2);
                req.base.api_version = 1U;
                req.base.target_container = LPB_VIDEO_CONTAINER_MP4;
                req.base.target_codec = LPB_VIDEO_CODEC_H264;
                req.base.crf = 16;
                req.base.remove_audio = 1U;
                req.base.volume_percent = 100U;
                req.base.prefer_hardware = 0U;
                req.fit_mode = fit_mode;
                req.reserved = 0U;

                lpb_edit_video_frame_op_v1 op{};
                op.struct_size = sizeof(op);
                op.kind = op_kind;
                op.frame_index = 0;
                op.duration_us = 300000LL;
                op.image_path_utf8 = media_u8.c_str();

                lpb_edit_video_result_v1 res{};
                res.struct_size = sizeof(res);
                res.api_version = 1U;

                const lpb_result er = lpb_edit_video_frames_v1(
                    ctx, to_utf8(base_mp4).c_str(), to_utf8(out_mp4).c_str(), &req.base, &op, 1U, &res);
                require(er == LPB_RESULT_OK, "lpb_edit_video_frames_v1 fit_mode failed: " + last_error(ctx));
                require(res.width == 64U && res.height == 64U, "Unexpected edited video dimensions");

                const fs::path frame_jpg = out_mp4.parent_path() / (out_mp4.stem().wstring() + L"_f0.jpg");
                lpb_extract_video_frame_request_v1 freq{};
                freq.struct_size = sizeof(freq);
                freq.api_version = 1U;
                freq.target_container = LPB_IMAGE_CONTAINER_JPEG;
                freq.quality = 98;
                freq.target_frame_index = 0;
                lpb_extracted_frame_info_v1 finfo{};
                finfo.struct_size = sizeof(finfo);
                finfo.api_version = 1U;
                require(lpb_extract_video_frame_v1(ctx, to_utf8(out_mp4).c_str(), to_utf8(frame_jpg).c_str(), nullptr, &freq, &finfo) == LPB_RESULT_OK,
                    "Extract frame 0 failed: " + last_error(ctx));

                std::vector<uint8_t> rgb;
                uint32_t w = 0U, h = 0U;
                decode_image_rgb24_wic(frame_jpg, rgb, w, h);
                require(w == 64U && h == 64U, "Decoded frame size mismatch");
                const size_t top_off = (4U * w + 32U) * 3U;
                const size_t mid_off = (32U * w + 32U) * 3U;
                top_r = rgb[top_off + 0U];
                top_g = rgb[top_off + 1U];
                top_b = rgb[top_off + 2U];
                mid_r = rgb[mid_off + 0U];
            };

            uint8_t c_top_r = 0, c_top_g = 0, c_top_b = 0, c_mid_r = 0;
            uint8_t k_top_r = 0, k_top_g = 0, k_top_b = 0, k_mid_r = 0;
            run_fit_case(0U, temp_dir / L"img_contain.mp4", 8U /* TIMELINE_IMAGE_CLIP */, wide_red_u8, c_top_r, c_top_g, c_top_b, c_mid_r);
            run_fit_case(1U, temp_dir / L"img_cover.mp4",   8U /* TIMELINE_IMAGE_CLIP */, wide_red_u8, k_top_r, k_top_g, k_top_b, k_mid_r);

            require(c_mid_r > 160U && k_mid_r > 160U, "Expected bright red center in both Contain and Cover image clips");
            require(c_top_r < 30U && c_top_g < 30U && c_top_b < 30U,
                "ContainLetterbox top bar must be black, got R=" + std::to_string(c_top_r));
            require(k_top_r > 160U && k_top_g < 60U && k_top_b < 60U,
                "CoverCrop top bar must be bright red (no letterbox), got R=" + std::to_string(k_top_r));

            // Also verify CoverCrop vs ContainLetterbox on TIMELINE_EXTERNAL_VIDEO_CLIP
            const fs::path ext_wide_mp4 = temp_dir / L"ext_wide_128x32.mp4";
            {
                lpb_encode_image_sequence_request_v1 sreq{};
                sreq.struct_size = sizeof(sreq);
                sreq.api_version = 1U;
                sreq.target_container = LPB_VIDEO_CONTAINER_MP4;
                sreq.target_codec = LPB_VIDEO_CODEC_H264;
                sreq.crf = 16;
                sreq.output_width = 128U;
                sreq.output_height = 32U;
                lpb_image_sequence_item_v1 item{};
                item.struct_size = sizeof(item);
                item.duration_us = 400000LL;
                item.image_path_utf8 = wide_red_u8.c_str();
                lpb_edit_video_result_v1 sres{};
                sres.struct_size = sizeof(sres);
                sres.api_version = 1U;
                require(lpb_encode_image_sequence_v1(ctx, to_utf8(ext_wide_mp4).c_str(), &sreq, &item, 1U, &sres) == LPB_RESULT_OK,
                    "External wide MP4 encode failed");
            }
            run_fit_case(0U, temp_dir / L"ext_contain.mp4", 10U /* TIMELINE_EXTERNAL_VIDEO_CLIP */, to_utf8(ext_wide_mp4), c_top_r, c_top_g, c_top_b, c_mid_r);
            run_fit_case(1U, temp_dir / L"ext_cover.mp4",   10U /* TIMELINE_EXTERNAL_VIDEO_CLIP */, to_utf8(ext_wide_mp4), k_top_r, k_top_g, k_top_b, k_mid_r);
            require(c_top_r < 30U && k_top_r > 160U, "External video CoverCrop vs ContainLetterbox pixel check failed");

            // Invalid fit_mode = 2 must fail closed
            lpb_edit_video_request_v2 bad_req{};
            bad_req.base.struct_size = sizeof(lpb_edit_video_request_v2);
            bad_req.base.api_version = 1U;
            bad_req.base.target_container = LPB_VIDEO_CONTAINER_MP4;
            bad_req.base.target_codec = LPB_VIDEO_CODEC_H264;
            bad_req.fit_mode = 2U;
            lpb_edit_video_result_v1 bad_res{};
            bad_res.struct_size = sizeof(bad_res);
            bad_res.api_version = 1U;
            require(lpb_edit_video_v1(ctx, to_utf8(base_mp4).c_str(), to_utf8(temp_dir / L"bad_fit.mp4").c_str(), &bad_req.base, &bad_res) == LPB_RESULT_INVALID_ARGUMENT,
                "Invalid fit_mode=2 must return LPB_RESULT_INVALID_ARGUMENT");

            std::cout << "[PASS] Test 1: lpb_edit_video_request_v2 CoverCrop vs ContainLetterbox\n";
        }

        // =========================================================================
        // TEST 2: Stereo -> Mono downmix (L+R)/2 preserves right-only signal at ~0.5x
        // =========================================================================
        {
            // Combine base video + mono 48kHz PCM track into a mono-audio MOV
            constexpr uint32_t kSr = 48000U;
            constexpr uint32_t kSamples = 24000U; // 0.5s
            const auto base_mp4_bytes = read_file(base_mp4);
            const std::vector<int16_t> silent_mono(kSamples, 0);
            const auto mono_audio_mov = build_pcm_audio_mov(kSr, 1U, silent_mono);
            std::vector<uint8_t> combined_mono_mov;
            require(lpb::media::combine_isobmff_video_audio(base_mp4_bytes, mono_audio_mov, combined_mono_mov),
                "combine_isobmff_video_audio failed for mono base video");
            const fs::path mono_base_mov_path = temp_dir / L"mono_base.mov";
            write_file(mono_base_mov_path, combined_mono_mov);

            // Create stereo 48kHz MOV (sowt PCM) with Left=0.0 (silent) and Right=0.8*sin(440Hz)
            std::vector<int16_t> stereo_pcm(kSamples * 2U, 0);
            for (uint32_t i = 0U; i < kSamples; ++i)
            {
                const double t = static_cast<double>(i) / static_cast<double>(kSr);
                const double s = 0.8 * std::sin(2.0 * 3.14159265358979323846 * 440.0 * t);
                stereo_pcm[i * 2U + 0U] = 0; // Left channel SILENT
                stereo_pcm[i * 2U + 1U] = static_cast<int16_t>(std::lround(s * 32767.0)); // Right channel 0.8 peak
            }
            const fs::path right_only_mov = temp_dir / L"right_only_stereo.mov";
            write_file(right_only_mov, build_pcm_audio_mov(kSr, 2U, stereo_pcm));

            const fs::path downmix_out = temp_dir / L"mono_downmix_out.mp4";
            lpb_edit_video_request_v1 req{};
            req.struct_size = sizeof(req);
            req.api_version = 1U;
            req.target_container = LPB_VIDEO_CONTAINER_MP4;
            req.target_codec = LPB_VIDEO_CODEC_H264;
            req.crf = 20;
            req.remove_audio = 0U;
            req.volume_percent = 100U;
            req.prefer_hardware = 0U;

            const std::string ext_audio_u8 = to_utf8(right_only_mov);
            lpb_edit_video_frame_op_v1 ops[2]{};
            // Video segment 0..500ms
            ops[0].struct_size = sizeof(lpb_edit_video_frame_op_v1);
            ops[0].kind = 6U; // LPB_VIDEO_FRAME_OP_TIMELINE_VIDEO_SEGMENT
            ops[0].frame_index = 0;
            ops[0].reserved = 0U;
            ops[0].duration_us = 500000LL;
            // Audio segment 0..500ms from right_only_stereo.mov at 100% volume
            ops[1].struct_size = sizeof(lpb_edit_video_frame_op_v1);
            ops[1].kind = 9U; // LPB_VIDEO_FRAME_OP_TIMELINE_AUDIO_SEGMENT
            ops[1].frame_index = 0;
            ops[1].reserved = (100U << 16U); // vol=100, flags=0
            ops[1].duration_us = 500000LL;
            ops[1].image_path_utf8 = ext_audio_u8.c_str();

            lpb_edit_video_result_v1 res{};
            res.struct_size = sizeof(res);
            res.api_version = 1U;
            const lpb_result dm_res = lpb_edit_video_frames_v1(ctx, to_utf8(mono_base_mov_path).c_str(), to_utf8(downmix_out).c_str(),
                &req, ops, 2U, &res);
            require(dm_res == LPB_RESULT_OK,
                "Stereo->Mono downmix edit failed (code=" + std::to_string(dm_res) + "): " + last_error(ctx));
            require(res.has_audio == 1U, "Expected audio stream in downmix output");

            uint32_t out_ch = 0U;
            const float peak = measure_audio_peak_mf(downmix_out, out_ch);
            require(out_ch == 1U, "Expected 1-channel mono output, got " + std::to_string(out_ch));
            // 0.8 right-only averaged with 0.0 left -> ~0.40 peak (must NOT be 0.0 silent!)
            require(peak >= 0.25f && peak <= 0.55f,
                "Expected Stereo->Mono (L+R)/2 peak near 0.40, got " + std::to_string(peak));

            std::cout << "[PASS] Test 2: Stereo->Mono downmix (L+R)/2 preserved right-only signal (ch=" << out_ch
                      << ", peak=" << peak << ")\n";
        }

        // =========================================================================
        // TEST 3: lpb_write_photo_tags_v1 (0x0132 + 0x9003 + 0x9004, strip 0x0131,
        //         lossless GPS IFD wipe dir=2/tag=0xFFFF on JPEG & HEIC, compaction + MakerNote)
        //         + lpb_edit_image_v1 stale exif_ptr_entry_at regression
        // =========================================================================
        {
            // Produce clean baseline JPEG and HEIC from base_mp4
            const fs::path raw_jpg = temp_dir / L"raw.jpg";
            lpb_extract_video_frame_request_v1 freq{};
            freq.struct_size = sizeof(freq);
            freq.api_version = 1U;
            freq.target_container = LPB_IMAGE_CONTAINER_JPEG;
            freq.quality = 95;
            freq.target_frame_index = 0;
            lpb_extracted_frame_info_v1 finfo{};
            finfo.struct_size = sizeof(finfo);
            finfo.api_version = 1U;
            require(lpb_extract_video_frame_v1(ctx, to_utf8(base_mp4).c_str(), to_utf8(raw_jpg).c_str(), nullptr, &freq, &finfo) == LPB_RESULT_OK,
                "Extract raw JPEG failed");

            uint32_t expected_mn_off = 0U;
            std::vector<uint8_t> expected_mn_bytes;
            const auto rich_exif = build_rich_test_exif(expected_mn_off, expected_mn_bytes);
            const fs::path rich_jpg = temp_dir / L"rich.jpg";
            inject_app1_into_jpeg(raw_jpg, rich_jpg, rich_exif);

            // Also build a HEIC carrying the exact same rich EXIF
            const fs::path rich_heic = temp_dir / L"rich.heic";
            freq.target_container = LPB_IMAGE_CONTAINER_HEIC;
            require(lpb_extract_video_frame_v1(ctx, to_utf8(base_mp4).c_str(), to_utf8(rich_heic).c_str(),
                to_utf8(rich_jpg).c_str(), &freq, &finfo) == LPB_RESULT_OK,
                "Extract rich HEIC failed: " + last_error(ctx));

            // Build patch: DateTime(0x0132) + DateTimeOriginal(0x9003) + DateTimeDigitized(0x9004) + strip Software(0x0131) + strip HostComputer(0x013C) + full GPS wipe(dir=2,0xFFFF)
            const std::string new_dt = "2026:07:15 10:20:30";
            std::vector<uint8_t> dt_bytes(new_dt.begin(), new_dt.end());
            dt_bytes.push_back(0U);
            std::vector<uint8_t> patch;
            append_patch_record(patch, 0U, 0x0132U, 2U, 20U, dt_bytes);
            append_patch_record(patch, 1U, 0x9003U, 2U, 20U, dt_bytes);
            append_patch_record(patch, 1U, 0x9004U, 2U, 20U, dt_bytes);
            append_patch_record(patch, 0U, 0x0131U, 0U, 0U, {});
            append_patch_record(patch, 0U, 0x013CU, 0U, 0U, {});
            append_patch_record(patch, 2U, 0xFFFFU, 0U, 0U, {});

            const auto verify_photo_result = [&](const fs::path& edited_path, bool is_jpeg_file) {
                std::vector<uint8_t> wire(64U * 1024U);
                uint32_t written = 0U;
                require(lpb_read_photo_tags_v1(ctx, to_utf8(edited_path).c_str(), wire.data(), static_cast<uint32_t>(wire.size()), &written) == LPB_RESULT_OK,
                    "lpb_read_photo_tags_v1 failed on " + to_utf8(edited_path));
                const std::span<const uint8_t> ws(wire.data(), written);

                bool found = false;
                require(find_wire_ascii_tag(ws, 0U, 0x0132U, found) == new_dt && found, "DateTime (0x0132) mismatch");
                require(find_wire_ascii_tag(ws, 1U, 0x9003U, found) == new_dt && found, "DateTimeOriginal (0x9003) mismatch");
                require(find_wire_ascii_tag(ws, 1U, 0x9004U, found) == new_dt && found, "DateTimeDigitized (0x9004) mismatch");
                (void)find_wire_ascii_tag(ws, 0U, 0x0131U, found);
                require(!found, "Software (0x0131) should have been stripped");
                (void)find_wire_ascii_tag(ws, 0U, 0x013CU, found);
                require(!found, "HostComputer (0x013C) should have been stripped");
                for (uint16_t gtag = 1U; gtag <= 6U; ++gtag)
                {
                    (void)find_wire_ascii_tag(ws, 2U, gtag, found);
                    require(!found, "GPS tag should have been wiped");
                }

                if (is_jpeg_file)
                {
                    const auto jpg_bytes = read_file(edited_path);
                    const auto out_exif = extract_jpeg_exif(jpg_bytes);
                    require(out_exif.size() > 14U, "Output JPEG EXIF missing");
                    const std::span<const uint8_t> tiff(out_exif.data() + 6U, out_exif.size() - 6U);
                    std::array<tiff_ifd, 3> ifds{};
                    bool big = false;
                    require(lpb::media::photo_tags::directories(tiff, ifds, big), "Failed parsing edited JPEG TIFF");
                    require(ifds[2].absolute_pos == 0U, "GPS IFD pointer (0x8825) must be completely stripped from IFD0");
                    require(!contains_ascii(tiff, "2020:01:02"), "Wiped GPSDateStamp residual bytes must be cleared");
                    require(!contains_ascii(tiff, "iPhone 13 Pro"), "Stripped HostComputer residual bytes must be cleared");
                    // Verify MakerNote remained at exact original byte offset
                    bool mn_ok = false;
                    for (const auto& e : ifds[1].entries)
                    {
                        if (e.tag == 0x927CU)
                        {
                            require(e.value_offset == expected_mn_off && e.count == expected_mn_bytes.size(),
                                "MakerNote offset or length shifted during TIFF rewrite");
                            require(std::memcmp(tiff.data() + e.value_offset, expected_mn_bytes.data(), expected_mn_bytes.size()) == 0,
                                "MakerNote payload corrupted during TIFF rewrite");
                            mn_ok = true;
                        }
                    }
                    require(mn_ok, "MakerNote entry missing after TIFF rewrite");
                }
            };

            const fs::path edited_jpg = temp_dir / L"edited_tags.jpg";
            require(lpb_write_photo_tags_v1(ctx, to_utf8(rich_jpg).c_str(), to_utf8(edited_jpg).c_str(),
                patch.data(), static_cast<uint32_t>(patch.size())) == LPB_RESULT_OK,
                "lpb_write_photo_tags_v1 JPEG failed: " + last_error(ctx));
            verify_photo_result(edited_jpg, true);

            const fs::path edited_heic = temp_dir / L"edited_tags.heic";
            require(lpb_write_photo_tags_v1(ctx, to_utf8(rich_heic).c_str(), to_utf8(edited_heic).c_str(),
                patch.data(), static_cast<uint32_t>(patch.size())) == LPB_RESULT_OK,
                "lpb_write_photo_tags_v1 HEIC failed: " + last_error(ctx));
            verify_photo_result(edited_heic, false);

            // Verify GoogleMotionPhotoV2 HEIC with appended top-level mpvd box reads EXIF tags cleanly
            {
                auto gv2_heic_bytes = read_file(edited_heic);
                const auto mpvd = make_box("mpvd", read_file(base_mp4));
                gv2_heic_bytes.insert(gv2_heic_bytes.end(), mpvd.begin(), mpvd.end());
                const fs::path gv2_heic = temp_dir / L"edited_tags_gv2_mpvd.heic";
                write_file(gv2_heic, gv2_heic_bytes);
                verify_photo_result(gv2_heic, false);
            }

            // Repeated-edit TIFF compaction check (15 sequential edits must NOT grow unboundedly)
            fs::path cur_jpg = edited_jpg;
            size_t size_after_2 = 0U;
            size_t size_after_15 = 0U;
            for (int iter = 1; iter <= 15; ++iter)
            {
                const fs::path next_jpg = temp_dir / (L"iter_" + std::to_wstring(iter) + L".jpg");
                char author_buf[32]{};
                std::snprintf(author_buf, sizeof(author_buf), "Author_%02d", iter);
                std::vector<uint8_t> iter_patch;
                append_patch_record(iter_patch, 0U, 0x013BU, 2U, static_cast<uint32_t>(std::strlen(author_buf) + 1U),
                    {reinterpret_cast<const uint8_t*>(author_buf), std::strlen(author_buf) + 1U});
                require(lpb_write_photo_tags_v1(ctx, to_utf8(cur_jpg).c_str(), to_utf8(next_jpg).c_str(),
                    iter_patch.data(), static_cast<uint32_t>(iter_patch.size())) == LPB_RESULT_OK,
                    "Repeated lpb_write_photo_tags_v1 failed at iter " + std::to_string(iter));
                const size_t exif_len = extract_jpeg_exif(read_file(next_jpg)).size();
                if (iter == 2) size_after_2 = exif_len;
                if (iter == 15) size_after_15 = exif_len;
                cur_jpg = next_jpg;
            }
            require(size_after_15 == size_after_2,
                "Repeated EXIF edits bloated TIFF! iter2=" + std::to_string(size_after_2) +
                " iter15=" + std::to_string(size_after_15));

            // Also verify lpb_edit_image_v1 stale exif_ptr_entry_at fix (strip_camera_model + strip_gps + set datetime on JPEG)
            const fs::path edit_img_out = temp_dir / L"edit_img_fixed.jpg";
            lpb_edit_image_request_v1 ireq{};
            ireq.struct_size = sizeof(ireq);
            ireq.api_version = 1U;
            ireq.strip_gps = 1U;
            ireq.strip_camera_model = 1U;
            ireq.quality = 95;
            std::memcpy(ireq.capture_datetime_exif, "2026:08:09 11:22:33", 20U);
            require(lpb_edit_image_v1(ctx, to_utf8(rich_jpg).c_str(), to_utf8(edit_img_out).c_str(), &ireq) == LPB_RESULT_OK,
                "lpb_edit_image_v1 failed: " + last_error(ctx));
            std::vector<uint8_t> edit_wire(64U * 1024U);
            uint32_t edit_written = 0U;
            require(lpb_read_photo_tags_v1(ctx, to_utf8(edit_img_out).c_str(), edit_wire.data(),
                static_cast<uint32_t>(edit_wire.size()), &edit_written) == LPB_RESULT_OK,
                "Reading EXIF after lpb_edit_image_v1 failed");
            bool f = false;
            require(find_wire_ascii_tag({edit_wire.data(), edit_written}, 1U, 0x9003U, f) == "2026:08:09 11:22:33" && f,
                "lpb_edit_image_v1 failed to preserve/update ExifIFD DateTimeOriginal after stripping Make/Model");
            (void)find_wire_ascii_tag({edit_wire.data(), edit_written}, 0U, 0x013CU, f);
            require(!f, "lpb_edit_image_v1 failed to strip HostComputer (0x013C)");

            std::cout << "[PASS] Test 3: Lossless EXIF tags, full GPS IFD wipe (JPEG+HEIC), compaction (size="
                      << size_after_15 << "B), MakerNote preserved\n";
        }

        // =========================================================================
        // TEST 4: lpb_write_editor_movie_v2 strips QuickTime Make/Model/Software
        //         and updates mvhd creation_time & modification_time
        // =========================================================================
        {
            const auto rich_mov_bytes = inject_quicktime_camera_meta_into_mp4(read_file(base_mp4));
            const fs::path rich_mov = temp_dir / L"rich_movie.mp4";
            write_file(rich_mov, rich_mov_bytes);

            const fs::path out_mov = temp_dir / L"edited_movie_v2.mp4";
            // 2026-07-15T10:20:30+08:00 == 2026-07-15T02:20:30Z == Unix 1784082030 == QT 1904 epoch 3866926830
            constexpr uint64_t kExpectedQtEpoch = 3866926830ULL;
            require(lpb_write_editor_movie_v2(ctx, to_utf8(rich_mov).c_str(), to_utf8(out_mov).c_str(),
                "2026-07-15T10:20:30+08:00", "", 1U) == LPB_RESULT_OK,
                "lpb_write_editor_movie_v2 failed: " + last_error(ctx));

            char meta_buf[1024]{};
            require(lpb_read_editor_movie_v2(ctx, to_utf8(out_mov).c_str(), 0U, 0U, meta_buf, sizeof(meta_buf)) == LPB_RESULT_OK,
                "lpb_read_editor_movie_v2 failed");
            std::string meta_str(meta_buf);
            // Format: capture_time\nlocation\nmovie_creation\n...
            const size_t nl1 = meta_str.find('\n');
            const size_t nl2 = meta_str.find('\n', nl1 + 1U);
            const size_t nl3 = meta_str.find('\n', nl2 + 1U);
            require(nl1 != std::string::npos && nl2 != std::string::npos && nl3 != std::string::npos, "Unexpected movie metadata format");
            const std::string obs_time = meta_str.substr(0U, nl1);
            const std::string obs_loc = meta_str.substr(nl1 + 1U, nl2 - nl1 - 1U);
            const uint64_t obs_mvhd = std::stoull(meta_str.substr(nl2 + 1U, nl3 - nl2 - 1U));
            require(obs_time == "2026-07-15T10:20:30+08:00", "Movie capture time mismatch: " + obs_time);
            require(obs_loc.empty(), "Movie location should be cleared, got: " + obs_loc);
            require(obs_mvhd == kExpectedQtEpoch,
                "Movie mvhd creation_time mismatch: got " + std::to_string(obs_mvhd) + ", expected " + std::to_string(kExpectedQtEpoch));

            const auto edited_bytes = read_file(out_mov);
            require(!contains_ascii(edited_bytes, "com.apple.quicktime.make"), "make key should be stripped");
            require(!contains_ascii(edited_bytes, "com.apple.quicktime.model"), "model key should be stripped");
            require(!contains_ascii(edited_bytes, "com.apple.quicktime.software"), "software key should be stripped");
            require(!contains_ascii(edited_bytes, "com.apple.quicktime.location.ISO6709"), "location.ISO6709 key should be stripped");
            require(!contains_ascii(edited_bytes, "com.apple.quicktime.location.accuracy.horizontal"), "location.accuracy.horizontal key should be stripped");
            require(!contains_ascii(edited_bytes, "3.595617"), "location accuracy value should be stripped");
            require(!contains_ascii(edited_bytes, "com.apple.quicktime.camera.lens_model"), "trak/meta lens_model key should be stripped");
            require(!contains_ascii(edited_bytes, "com.apple.quicktime.camera.focal_length.35mm_equivalent"), "trak/meta focal_length key should be stripped");
            require(!contains_ascii(edited_bytes, "back camera 5.7mm"), "trak/meta lens_model value should be stripped");
            require(!contains_ascii(edited_bytes, "iPhone 16 Pro"), "model value should be stripped");
            require(contains_ascii(edited_bytes, "com.example.keepme"), "unrelated custom key should be retained");
            require(contains_ascii(edited_bytes, "preserved-value"), "unrelated custom value should be retained");

            // Verify strip-camera-model-only call (time=nullptr, location=nullptr, strip=1) preserves time & location while stripping trak/meta lens_model
            const fs::path strip_only_mov = temp_dir / L"edited_movie_v2_strip_only.mp4";
            require(lpb_write_editor_movie_v2(ctx, to_utf8(rich_mov).c_str(), to_utf8(strip_only_mov).c_str(),
                nullptr, nullptr, 1U) == LPB_RESULT_OK,
                "lpb_write_editor_movie_v2 strip-only failed: " + last_error(ctx));
            require(lpb_read_editor_movie_v2(ctx, to_utf8(strip_only_mov).c_str(), 0U, 0U, meta_buf, sizeof(meta_buf)) == LPB_RESULT_OK,
                "lpb_read_editor_movie_v2 strip-only failed");
            meta_str = meta_buf;
            require(meta_str.starts_with("2020-01-01T00:00:00Z\n+35.6895+139.6917/\n"),
                "Strip-only v2 altered existing time/location: " + meta_str);
            const auto strip_only_bytes = read_file(strip_only_mov);
            require(!contains_ascii(strip_only_bytes, "com.apple.quicktime.model"), "Strip-only did not remove model");
            require(!contains_ascii(strip_only_bytes, "com.apple.quicktime.camera.lens_model"), "Strip-only did not remove trak/meta lens_model");
            require(contains_ascii(strip_only_bytes, "com.apple.quicktime.location.accuracy.horizontal"), "Strip-only should retain location accuracy when location=nullptr");

            std::cout << "[PASS] Test 4: lpb_write_editor_movie_v2 stripped make/model/software and updated mvhd=" << obs_mvhd << "\n";
        }

        // =========================================================================
        // TEST 5: gif_encoder partial output_width / output_height + trimmed LCT
        // =========================================================================
        {
            std::vector<uint8_t> grad(120U * 80U * 3U);
            for (uint32_t y = 0U; y < 80U; ++y)
            {
                for (uint32_t x = 0U; x < 120U; ++x)
                {
                    const size_t off = (y * 120U + x) * 3U;
                    grad[off + 0U] = static_cast<uint8_t>(x * 2U);
                    grad[off + 1U] = static_cast<uint8_t>(y * 3U);
                    grad[off + 2U] = static_cast<uint8_t>((x + y) & 0xFFU);
                }
            }

            lpb_gif_frame_v1 gframe{};
            gframe.struct_size = sizeof(gframe);
            gframe.width = 120U;
            gframe.height = 80U;
            gframe.stride = 360U;
            gframe.duration_us = 100000LL;
            gframe.rgb24_pixels = grad.data();

            // 5A: output_width=60, output_height=0, max_colors=64 -> 60x40, LCT packed=0x85 (64 entries = 192B), min_code_size=6
            const fs::path gif_w_only = temp_dir / L"partial_w60.gif";
            {
                lpb_encode_gif_request_v1 greq{};
                greq.struct_size = sizeof(greq);
                greq.api_version = 1U;
                greq.output_width = 60U;
                greq.output_height = 0U;
                greq.max_dimension = 720U;
                greq.loop_count = 1U;
                greq.dither = 1U;
                greq.max_colors = 64U;
                require(lpb_encode_gif_v1(ctx, to_utf8(gif_w_only).c_str(), &greq, &gframe, 1U) == LPB_RESULT_OK,
                    "GIF partial output_width failed: " + last_error(ctx));
                verify_gif_wic(gif_w_only, 60U, 40U, 1U);
                const auto gb = read_file(gif_w_only);
                // Header(6) + LSD(7) + GCE(8) = offset 21 is Image Descriptor (0x2C)
                require(gb.size() > 21U + 10U + 192U && gb[21] == 0x2CU, "Unexpected GIF Image Descriptor offset");
                require(gb[30] == 0x85U, "Expected trimmed LCT packed byte 0x85 for 64 colors, got " + std::to_string(gb[30]));
                require(gb[31 + 192] == 6U, "Expected LZW min_code_size=6 after 192B LCT, got " + std::to_string(gb[31 + 192]));
            }

            // 5B: output_width=0, output_height=40, max_colors=32 -> 60x40, LCT packed=0x84 (32 entries = 96B), min_code_size=5
            const fs::path gif_h_only = temp_dir / L"partial_h40.gif";
            {
                lpb_encode_gif_request_v1 greq{};
                greq.struct_size = sizeof(greq);
                greq.api_version = 1U;
                greq.output_width = 0U;
                greq.output_height = 40U;
                greq.max_dimension = 720U;
                greq.loop_count = 1U;
                greq.dither = 0U;
                greq.max_colors = 32U;
                require(lpb_encode_gif_v1(ctx, to_utf8(gif_h_only).c_str(), &greq, &gframe, 1U) == LPB_RESULT_OK,
                    "GIF partial output_height failed: " + last_error(ctx));
                verify_gif_wic(gif_h_only, 60U, 40U, 1U);
                const auto gb = read_file(gif_h_only);
                require(gb.size() > 21U + 10U + 96U && gb[21] == 0x2CU, "Unexpected GIF Image Descriptor offset (h-only)");
                require(gb[30] == 0x84U, "Expected trimmed LCT packed byte 0x84 for 32 colors, got " + std::to_string(gb[30]));
                require(gb[31 + 96] == 5U, "Expected LZW min_code_size=5 after 96B LCT, got " + std::to_string(gb[31 + 96]));
            }

            std::cout << "[PASS] Test 5: gif_encoder partial output_width/output_height (60x40) & trimmed LCT (64/32 colors)\n";
        }

        lpb_destroy_context(ctx);
        fs::remove_all(temp_dir, ec);
        if (mf_init) MFShutdown();
        if (co_init) CoUninitialize();
        std::cout << "ALL 5 WAVE 1A NATIVE REFACTOR TESTS PASSED!\n";
        return 0;
    }
    catch (const std::exception& ex)
    {
        if (mf_init) MFShutdown();
        if (co_init) CoUninitialize();
        std::cerr << "WAVE 1A NATIVE REFACTOR TESTS FAILED: " << ex.what() << "\n";
        return 1;
    }
}
