#include "livephotobox_native.h"
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <array>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <iostream>
#include <stdexcept>
#include <string>
#include <string_view>
#include <vector>

namespace {
using bytes = std::vector<uint8_t>;
void require(bool value, const char* message) { if (!value) throw std::runtime_error(message); }
int32_t LPB_CALL cancelled(void* state) { return *static_cast<bool*>(state) ? 1 : 0; }
void put32(uint8_t* p, uint32_t value) { for (unsigned i=0;i<4;++i) p[i]=static_cast<uint8_t>(value>>(24-i*8)); }
void push32(bytes& b, uint32_t v) { for (int i=3;i>=0;--i) b.push_back(static_cast<uint8_t>(v>>(8*i))); }
void append(bytes& dst, const bytes& src) { dst.insert(dst.end(), src.begin(), src.end()); }
bytes txt(std::string_view s) { return bytes(s.begin(), s.end()); }
bytes atom(const char* type, const bytes& body = {}) {
    bytes out; push32(out, static_cast<uint32_t>(body.size() + 8));
    out.insert(out.end(), type, type + 4); append(out, body); return out;
}
bytes make_vivo_tail(std::string_view json, std::string_view id) {
    bytes b = txt("vivo"); append(b, txt(json)); push32(b, static_cast<uint32_t>(json.size()));
    append(b, txt("cameralbum!")); push32(b, static_cast<uint32_t>(19 + id.size())); append(b, txt(id));
    append(b, {255,255,255,255,0x1b,0x2a,0x39,0x48,0x57,0x66,0x75,0x84,0x93,0xa2,0xb3});
    return b;
}
bytes make_vivo_uuid(std::string_view json, std::string_view id) {
    bytes body = txt("vivoMediaExtInfo");
    append(body, make_vivo_tail(json, id));
    return atom("uuid", body);
}
// Minimal valid 3-frame MP4 at 90000 Hz (3000 ticks/frame => 0us, 33334us, 66667us; duration = 100000us = 100ms).
bytes make_minimal_3frame_mp4(std::string_view vivo_json, std::string_view vivo_id) {
    bytes ftyp = atom("ftyp", {'i','s','o','m',0,0,2,0,'i','s','o','m','m','p','4','1'});
    bytes mvhd(100, 0);
    // timescale = 90000 at offset 12, duration = 9000 at offset 16, rate=0x00010000, vol=0x0100, matrix unity, next_track_id=2
    put32(mvhd.data() + 12, 90000); put32(mvhd.data() + 16, 9000);
    mvhd[21] = 1; mvhd[24] = 1; mvhd[37] = 1; mvhd[53] = 1; mvhd[68] = 0x40;
    put32(mvhd.data() + 96, 2);

    bytes tkhd(84, 0); tkhd[3] = 3; put32(tkhd.data() + 12, 1); put32(tkhd.data() + 20, 9000);
    tkhd[41] = 1; tkhd[57] = 1; tkhd[72] = 0x40;
    put32(tkhd.data() + 76, 16u << 16); put32(tkhd.data() + 80, 16u << 16);

    bytes mdhd(24, 0); put32(mdhd.data() + 12, 90000); put32(mdhd.data() + 16, 9000);
    bytes hdlr(25, 0); std::memcpy(hdlr.data() + 8, "vide", 4);
    bytes vmhd(12, 0); vmhd[3] = 1;
    bytes url(4, 0); url[3] = 1;
    bytes dref(8, 0); put32(dref.data() + 4, 1); append(dref, atom("url ", url));
    bytes dinf = atom("dinf", atom("dref", dref));
    bytes avc1(78, 0); avc1[7] = 1; avc1[25] = 16; avc1[27] = 16; avc1[29] = 72; avc1[33] = 72; avc1[41] = 1; avc1[75] = 24; avc1[76] = 0xff; avc1[77] = 0xff;
    bytes stsd(8, 0); put32(stsd.data() + 4, 1); append(stsd, atom("avc1", avc1));
    bytes stts(8, 0); put32(stts.data() + 4, 1); push32(stts, 3); push32(stts, 3000);
    bytes stsc(8, 0); put32(stsc.data() + 4, 1); push32(stsc, 1); push32(stsc, 3); push32(stsc, 1);
    bytes stsz(12, 0); put32(stsz.data() + 4, 4); put32(stsz.data() + 8, 3);
    bytes stco(8, 0); put32(stco.data() + 4, 1); push32(stco, 0); // patched below
    bytes stbl = atom("stsd", stsd);
    append(stbl, atom("stts", stts)); append(stbl, atom("stsc", stsc));
    append(stbl, atom("stsz", stsz)); append(stbl, atom("stco", stco));
    bytes minf = atom("vmhd", vmhd); append(minf, dinf); append(minf, atom("stbl", stbl));
    bytes mdia = atom("mdhd", mdhd); append(mdia, atom("hdlr", hdlr)); append(mdia, atom("minf", minf));
    bytes trak = atom("tkhd", tkhd); append(trak, atom("mdia", mdia));
    bytes moov = atom("mvhd", mvhd); append(moov, atom("trak", trak));
    moov = atom("moov", moov);
    const uint32_t mdat_payload_off = static_cast<uint32_t>(ftyp.size() + moov.size() + 8);
    // Patch stco single chunk offset (last 4 bytes of moov).
    put32(moov.data() + moov.size() - 4, mdat_payload_off);
    bytes mp4 = ftyp; append(mp4, moov); append(mp4, atom("mdat", bytes(12, 0)));
    if (!vivo_json.empty()) append(mp4, make_vivo_uuid(vivo_json, vivo_id));
    return mp4;
}
bytes make_minimal_jpeg(const std::string& xmp_xml = {}) {
    bytes b{0xff, 0xd8};
    if (!xmp_xml.empty()) {
        constexpr char hdr[] = "http://ns.adobe.com/xap/1.0/";
        bytes p(hdr, hdr + sizeof(hdr));
        p.insert(p.end(), xmp_xml.begin(), xmp_xml.end());
        const size_t n = p.size() + 2;
        b.insert(b.end(), {0xff, 0xe1, static_cast<uint8_t>(n >> 8), static_cast<uint8_t>(n)});
        append(b, p);
    }
    bytes q(65, 1); q[0] = 0;
    auto seg = [&](uint8_t m, const bytes& p) {
        const size_t n = p.size() + 2;
        b.insert(b.end(), {0xff, m, static_cast<uint8_t>(n >> 8), static_cast<uint8_t>(n)});
        append(b, p);
    };
    seg(0xdb, q);
    bytes h(18, 0); h[1] = 1; seg(0xc4, h); h[0] = 0x10; seg(0xc4, h);
    seg(0xc0, {8,0,1,0,1,1,1,0x11,0});
    seg(0xda, {1,1,0,0,63,0});
    b.insert(b.end(), {0x11, 0xff, 0xd9});
    return b;
}
bytes make_vivo_x300_single_file(const bytes& mp4, const std::string& xmp_pts_attr) {
    const std::string xml =
        "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\">"
        "<rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">"
        "<rdf:Description rdf:about=\"\" "
        "xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" "
        "xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" "
        "xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" "
        "xmlns:VCamera=\"http://ns.vivo.com/photos/1.0/camera/\" "
        "GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\" "
        + xmp_pts_attr +
        "VCamera:VMotionPhotoVersion=\"1\">"
        "<Container:Directory><rdf:Seq>"
        "<rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Semantic=\"Primary\" Item:Mime=\"image/jpeg\"/></rdf:li>"
        "<rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Semantic=\"MotionPhoto\" Item:Mime=\"video/mp4\" Item:Length=\""
        + std::to_string(mp4.size()) + "\" Item:Padding=\"0\"/></rdf:li>"
        "</rdf:Seq></Container:Directory>"
        "</rdf:Description></rdf:RDF></x:xmpmeta>";
    bytes out = make_minimal_jpeg(xml);
    append(out, mp4);
    return out;
}
}
int main() {
    std::vector<std::filesystem::path> temps;
    auto make_temp = [&](const bytes& data) {
        wchar_t temp[MAX_PATH]{};
        require(GetTempFileNameW(L".", L"lpc", 0, temp) != 0, "create temp fixture");
        std::filesystem::path p = temp;
        temps.push_back(p);
        std::ofstream output(p, std::ios::binary | std::ios::trunc);
        output.write(reinterpret_cast<const char*>(data.data()), static_cast<std::streamsize>(data.size()));
        require(output.good(), "write temp fixture");
        return p;
    };
    lpb_context* context = nullptr;
    try {
        wchar_t temp[MAX_PATH]{};
        require(GetTempFileNameW(L".", L"lpc", 0, temp) != 0, "create owned fixture");
        std::filesystem::path owned = temp;
        temps.push_back(owned);
        constexpr uint32_t file_size = 32 * 1024 * 1024;
        std::array<uint8_t,24> header{0,0,0,16,'f','t','y','p','i','s','o','m',0,0,0,0,0,0,0,0,'m','d','a','t'};
        put32(header.data()+16,file_size-16);
        {
            std::ofstream output(owned, std::ios::binary | std::ios::trunc);
            output.write(reinterpret_cast<const char*>(header.data()),header.size());
            // This fake binding is media payload, never metadata ownership.
            output << "uuidvivoMediaExtInfovivo{\"com.android.camera.livephoto\":\"fake\"}";
            output.seekp(file_size-1); output.put('\0');
            require(output.good(), "write large payload fixture");
        }
        bool stop = false;
        lpb_context_options options{sizeof(options), LPB_NATIVE_ABI_VERSION, nullptr, cancelled, &stop};
        require(lpb_create_context(&options,&context)==LPB_RESULT_OK,"ABI18 context");
        const auto utf8 = std::filesystem::absolute(owned).u8string();
        const auto* path = reinterpret_cast<const char*>(utf8.c_str());
        lpb_media_candidate_v1 result{}; result.struct_size=sizeof(result); result.api_version=1;
        require(lpb_discover_media_candidate_v1(context,path,&result)==LPB_RESULT_OK,"bounded candidate discovery");
        require(result.file_size==file_size && result.bytes_read<1024*1024,"mdat must be skipped");
        require(result.flags==1 && result.identifier[0]==0 && result.protocol==0,"payload string is not pairing proof");
        result.struct_size=sizeof(result);result.api_version=2;
        require(lpb_discover_media_candidate_v2(context,path,1,&result)==LPB_RESULT_OK,"v2 selected Apple discovery");
        require(result.flags==1 && result.bytes_read<=64 && result.reserved<=4,"v2 reads box headers and skips mdat");
        require(result.identifier[0]==0,"v2 media payload cannot provide an ID");
        result.struct_size=sizeof(result);result.api_version=2;
        require(lpb_discover_media_candidate_v2(context,path,3,&result)==LPB_RESULT_INVALID_ARGUMENT,"v2 rejects eager combined capabilities");
        stop=true; result.struct_size=sizeof(result); result.api_version=1;
        require(lpb_discover_media_candidate_v1(context,path,&result)==LPB_RESULT_CANCELLED,"read cancellation");
        stop=false; result.struct_size=sizeof(result)-1; result.api_version=1;
        require(lpb_discover_media_candidate_v1(context,path,&result)==LPB_RESULT_INVALID_ARGUMENT,"reject mismatched POD size");

        // P0-3: discover_media_candidate_v2(capability=2) must NOT misclassify single-file vivo X300+/X500 as VIVO_LEGACY_DUAL,
        // while still discovering real legacy dual-file JPEG (which has FF D9 immediately before "vivo{").
        {
            const std::string cid = "motionphoto00010000000000000";
            const bytes mp4 = make_minimal_3frame_mp4(
                R"({"com.android.camera.livephoto":"motionphoto00010000000000000","com.android.camera.imageTime":1,"version":2202})", cid);
            const auto x300_path = make_temp(make_vivo_x300_single_file(mp4, "GCamera:MotionPhotoPresentationTimestampUs=\"66667\" "));
            const auto x300_u8 = std::filesystem::absolute(x300_path).u8string();
            const auto* x300_c = reinterpret_cast<const char*>(x300_u8.c_str());

            lpb_media_candidate_v1 cand{}; cand.struct_size = sizeof(cand); cand.api_version = 2;
            require(lpb_discover_media_candidate_v2(context, x300_c, 2, &cand) == LPB_RESULT_OK, "v2 VivoId on single-file vivo X300+");
            require((cand.flags & 2u) == 0 && (cand.flags & 8u) == 0 && cand.identifier[0] == 0,
                "single-file vivo X300+ must NOT be misclassified as VIVO_LEGACY_DUAL or incomplete");

            cand = {}; cand.struct_size = sizeof(cand); cand.api_version = 2;
            require(lpb_discover_media_candidate_v2(context, x300_c, 4, &cand) == LPB_RESULT_OK, "v2 Embedded on single-file vivo X300+");
            require((cand.flags & 4u) != 0 && cand.protocol == LPB_SOURCE_PROTOCOL_VIVO_X300,
                "single-file vivo X300+ still discovers VIVO_X300 under capability 4");

            bytes legacy_jpeg = make_minimal_jpeg();
            append(legacy_jpeg, make_vivo_tail(R"({"com.android.camera.livephoto":"legacy_pair_id_42","version":2104})", "legacy_pair_id_42"));
            const auto legacy_path = make_temp(legacy_jpeg);
            const auto legacy_u8 = std::filesystem::absolute(legacy_path).u8string();
            const auto* legacy_c = reinterpret_cast<const char*>(legacy_u8.c_str());

            cand = {}; cand.struct_size = sizeof(cand); cand.api_version = 2;
            require(lpb_discover_media_candidate_v2(context, legacy_c, 2, &cand) == LPB_RESULT_OK, "v2 VivoId on legacy dual-file JPEG");
            require((cand.flags & 2u) != 0 && (cand.flags & 8u) == 0 &&
                    cand.protocol == LPB_SOURCE_PROTOCOL_VIVO_LEGACY_DUAL &&
                    std::string_view(cand.identifier) == "legacy_pair_id_42",
                "legacy dual-file JPEG with FF D9 before vivo{ discovers VIVO_LEGACY_DUAL");
        }

        // P1-3: Inspector (inspect_vivo_x300) edge-case alignment with neutral_timing.cpp.
        {
            const std::string cid = "motionphoto00010000000000000";
            // 1) Out-of-bounds imageTime (frame 99 on 3-frame video) MUST fail closed (never fall through to XMP).
            const bytes oob_it_mp4 = make_minimal_3frame_mp4(
                R"({"com.android.camera.livephoto":"motionphoto00010000000000000","com.android.camera.imageTime":99,"version":2202})", cid);
            const auto oob_it_path = make_temp(make_vivo_x300_single_file(oob_it_mp4, "GCamera:MotionPhotoPresentationTimestampUs=\"33334\" "));
            const auto oob_it_u8 = std::filesystem::absolute(oob_it_path).u8string();
            lpb_source_media_facts facts{}; facts.struct_size = sizeof(facts);
            require(lpb_inspect_media(context, reinterpret_cast<const char*>(oob_it_u8.c_str()), nullptr, &facts) == LPB_RESULT_INVALID_ARGUMENT,
                "out-of-bounds imageTime fails closed");

            // 2) Out-of-bounds newCoverTime (9999 ms beyond 100 ms video) leaves cover unknown (-1 / -1) and primary unset.
            const bytes oob_nc_mp4 = make_minimal_3frame_mp4(
                R"({"com.android.camera.livephoto":"motionphoto00010000000000000","com.android.camera.imageTime":1,"com.vivo.gallery.livePhoto.newCoverTime":9999,"version":2203})", cid);
            const auto oob_nc_path = make_temp(make_vivo_x300_single_file(oob_nc_mp4, "GCamera:MotionPhotoPresentationTimestampUs=\"33334\" "));
            const auto oob_nc_u8 = std::filesystem::absolute(oob_nc_path).u8string();
            facts = {}; facts.struct_size = sizeof(facts);
            require(lpb_inspect_media(context, reinterpret_cast<const char*>(oob_nc_u8.c_str()), nullptr, &facts) == LPB_RESULT_OK,
                "out-of-bounds newCoverTime succeeds with unknown cover");
            require(facts.timing.cover_timestamp_us == -1 && facts.timing.cover_frame_index == -1 && facts.timing.primary_timestamp_present == 0,
                "out-of-bounds newCoverTime does not store bogus cover or primary");

            // 3) End-sentinel newCoverTime == floor(duration_ms) == 100 selects last frame (2) and retains imageTime (1) as primary.
            const bytes end_nc_mp4 = make_minimal_3frame_mp4(
                R"({"com.android.camera.livephoto":"motionphoto00010000000000000","com.android.camera.imageTime":1,"com.vivo.gallery.livePhoto.newCoverTime":100,"version":2203})", cid);
            const auto end_nc_path = make_temp(make_vivo_x300_single_file(end_nc_mp4, "GCamera:MotionPhotoPresentationTimestampUs=\"0\" "));
            const auto end_nc_u8 = std::filesystem::absolute(end_nc_path).u8string();
            facts = {}; facts.struct_size = sizeof(facts);
            require(lpb_inspect_media(context, reinterpret_cast<const char*>(end_nc_u8.c_str()), nullptr, &facts) == LPB_RESULT_OK,
                "end-sentinel newCoverTime succeeds");
            require(facts.timing.cover_frame_index == 2 && facts.timing.cover_timestamp_us == 66667 &&
                    facts.timing.primary_timestamp_present == 1 && facts.timing.primary_timestamp_us == 33334,
                "end-sentinel newCoverTime maps to last frame and retains primary");

            // 4) XMP fallback with -1 or absent timestamp computes midpoint visible frame (frame 1 -> 33334 us).
            const bytes compat_mp4 = make_minimal_3frame_mp4("{}", cid);
            for (const std::string& attr : {std::string("GCamera:MotionPhotoPresentationTimestampUs=\"-1\" "), std::string("")}) {
                const auto mid_path = make_temp(make_vivo_x300_single_file(compat_mp4, attr));
                const auto mid_u8 = std::filesystem::absolute(mid_path).u8string();
                facts = {}; facts.struct_size = sizeof(facts);
                require(lpb_inspect_media(context, reinterpret_cast<const char*>(mid_u8.c_str()), nullptr, &facts) == LPB_RESULT_OK,
                    "XMP -1/absent midpoint fallback succeeds");
                require(facts.timing.cover_frame_index == 1 && facts.timing.cover_timestamp_us == 33334,
                    "XMP -1/absent resolves midpoint visible frame instead of -1");
            }
        }

        lpb_destroy_context(context); context=nullptr;
        for (const auto& p : temps) { std::error_code ignored; std::filesystem::remove(p, ignored); }
        std::cout << "candidate bounds, payload ownership, vivo X300 discovery/timing, cancellation and ABI checks passed\n";
        return 0;
    } catch (const std::exception& error) {
        if (context) lpb_destroy_context(context);
        for (const auto& p : temps) { std::error_code ignored; std::filesystem::remove(p, ignored); }
        std::cerr << error.what() << '\n'; return 1;
    }
}
