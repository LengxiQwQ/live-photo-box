#include "livephotobox_native.h"
#include <cstdint>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <iostream>
#include <stdexcept>
#include <string>
#include <vector>

#define REQUIRE(cond) do { if (!(cond)) throw std::runtime_error(std::string("FAIL line ") + std::to_string(__LINE__) + ": " #cond); } while (false)

namespace {
using bytes = std::vector<uint8_t>;

void be16(bytes& b, uint16_t v) {
    b.push_back(static_cast<uint8_t>(v >> 8));
    b.push_back(static_cast<uint8_t>(v & 0xFFu));
}

void be32(bytes& b, uint32_t v) {
    b.push_back(static_cast<uint8_t>(v >> 24));
    b.push_back(static_cast<uint8_t>((v >> 16) & 0xFFu));
    b.push_back(static_cast<uint8_t>((v >> 8) & 0xFFu));
    b.push_back(static_cast<uint8_t>(v & 0xFFu));
}

void append(bytes& dst, const bytes& src) {
    dst.insert(dst.end(), src.begin(), src.end());
}

bytes make_box(const char type[4], const bytes& payload) {
    bytes out;
    be32(out, static_cast<uint32_t>(payload.size() + 8));
    out.insert(out.end(), type, type + 4);
    append(out, payload);
    return out;
}

bytes make_fullbox(const char type[4], uint8_t ver, uint32_t flags, const bytes& payload) {
    bytes body;
    body.push_back(ver);
    body.push_back(static_cast<uint8_t>((flags >> 16) & 0xFFu));
    body.push_back(static_cast<uint8_t>((flags >> 8) & 0xFFu));
    body.push_back(static_cast<uint8_t>(flags & 0xFFu));
    append(body, payload);
    return make_box(type, body);
}

void marker(bytes& b, uint8_t type, const bytes& p) {
    b.push_back(0xFF);
    b.push_back(type);
    be16(b, static_cast<uint16_t>(p.size() + 2));
    append(b, p);
}

bytes minimal_jpeg(const std::string& xmp = {}) {
    bytes b{0xFF, 0xD8};
    if (!xmp.empty()) {
        constexpr char hdr[] = "http://ns.adobe.com/xap/1.0/";
        bytes p(hdr, hdr + sizeof(hdr));
        p.insert(p.end(), xmp.begin(), xmp.end());
        marker(b, 0xE1, p);
    }
    bytes quant(65, 1); quant[0] = 0; marker(b, 0xDB, quant);
    marker(b, 0xC0, {8, 0, 1, 0, 1, 1, 1, 0x11, 0});
    bytes dht;
    for (uint8_t t : {uint8_t{0}, uint8_t{0x10}}) {
        dht.push_back(t); dht.push_back(1); dht.insert(dht.end(), 15, 0); dht.push_back(0);
    }
    marker(b, 0xC4, dht);
    marker(b, 0xDA, {1, 1, 0, 0, 63, 0});
    b.insert(b.end(), {0x3F, 0xFF, 0xD9});
    return b;
}

bytes minimal_png() {
    return {
        0x89, 'P', 'N', 'G', 0x0D, 0x0A, 0x1A, 0x0A,
        0, 0, 0, 13, 'I', 'H', 'D', 'R', 0, 0, 0, 1, 0, 0, 0, 1, 8, 6, 0, 0, 0, 0x1F, 0x15, 0xC4, 0x89,
        0, 0, 0, 11, 'I', 'D', 'A', 'T', 0x78, 0x9C, 0x63, 0x60, 0, 2, 0, 0, 5, 0, 1, 0xA5, 0xF6, 0x45, 0x40,
        0, 0, 0, 0, 'I', 'E', 'N', 'D', 0xAE, 0x42, 0x60, 0x82
    };
}

bytes minimal_mp4() {
    const bytes ftyp = make_box("ftyp", {'i', 's', 'o', 'm', 0, 0, 0, 0, 'i', 's', 'o', 'm'});
    const bytes mdat_payload{0x00, 0x00, 0x00, 0x02, 0x65, 0x88};
    const bytes mdat = make_box("mdat", mdat_payload);
    const uint32_t mdat_body_offset = static_cast<uint32_t>(ftyp.size() + 8);

    bytes mvhd(96, 0);
    mvhd[10] = 0x03; mvhd[11] = 0xE8; mvhd[15] = 100;
    mvhd[17] = 1; mvhd[20] = 1; mvhd[33] = 1; mvhd[49] = 1; mvhd[64] = 0x40; mvhd[95] = 2;
    bytes tkhd(80, 0);
    tkhd[11] = 1; tkhd[19] = 100; tkhd[37] = 1; tkhd[53] = 1; tkhd[68] = 0x40; tkhd[73] = 16; tkhd[77] = 16;
    bytes mdhd(20, 0); mdhd[10] = 0x03; mdhd[11] = 0xE8; mdhd[15] = 100;
    bytes hdlr(21, 0); std::memcpy(hdlr.data() + 4, "vide", 4);
    bytes dref_body; be32(dref_body, 1); append(dref_body, make_fullbox("url ", 0, 1, {}));
    bytes avcc{1, 0x42, 0xC0, 0x1E, 0xFF, 0xE1, 0, 4, 0x67, 0x42, 0xC0, 0x1E, 1, 0, 2, 0x68, 0xCE};
    bytes avc1(78, 0); avc1[7] = 1; avc1[25] = 16; avc1[27] = 16; avc1[29] = 0x48; avc1[33] = 0x48; avc1[41] = 1; avc1[75] = 24; avc1[76] = 0xFF; avc1[77] = 0xFF;
    append(avc1, make_box("avcC", avcc));
    bytes stsd_body; be32(stsd_body, 1); append(stsd_body, make_box("avc1", avc1));
    bytes stts_body; be32(stts_body, 1); be32(stts_body, 1); be32(stts_body, 100);
    bytes stsc_body; be32(stsc_body, 1); be32(stsc_body, 1); be32(stsc_body, 1); be32(stsc_body, 1);
    bytes stsz_body; be32(stsz_body, 0); be32(stsz_body, 1); be32(stsz_body, 6);
    bytes stco_body; be32(stco_body, 1); be32(stco_body, mdat_body_offset);
    bytes stbl;
    append(stbl, make_fullbox("stsd", 0, 0, stsd_body));
    append(stbl, make_fullbox("stts", 0, 0, stts_body));
    append(stbl, make_fullbox("stsc", 0, 0, stsc_body));
    append(stbl, make_fullbox("stsz", 0, 0, stsz_body));
    append(stbl, make_fullbox("stco", 0, 0, stco_body));
    bytes minf;
    append(minf, make_fullbox("vmhd", 0, 1, bytes(8, 0)));
    append(minf, make_box("dinf", make_fullbox("dref", 0, 0, dref_body)));
    append(minf, make_box("stbl", stbl));
    bytes mdia;
    append(mdia, make_fullbox("mdhd", 0, 0, mdhd));
    append(mdia, make_fullbox("hdlr", 0, 0, hdlr));
    append(mdia, make_box("minf", minf));
    bytes trak;
    append(trak, make_fullbox("tkhd", 0, 3, tkhd));
    append(trak, make_box("mdia", mdia));
    bytes moov;
    append(moov, make_fullbox("mvhd", 0, 0, mvhd));
    append(moov, make_box("trak", trak));
    bytes out = ftyp;
    append(out, mdat);
    append(out, make_box("moov", moov));
    return out;
}

std::string build_v2_xmp(const std::string& escaped_micamera, size_t padding, size_t video_len) {
    return
        "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\">"
        "<rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">"
        "<rdf:Description rdf:about=\"\" "
        "xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" "
        "xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" "
        "xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" "
        "xmlns:MiCamera=\"http://ns.xiaomi.com/photos/1.0/camera/\" "
        "GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\" "
        "MiCamera:XMPMeta=\"" + escaped_micamera + "\">"
        "<Container:Directory><rdf:Seq>"
        "<rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Semantic=\"Primary\" Item:Mime=\"image/jpeg\" Item:Padding=\"" + std::to_string(padding) + "\"/></rdf:li>"
        "<rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Semantic=\"MotionPhoto\" Item:Mime=\"video/mp4\" Item:Length=\"" + std::to_string(video_len) + "\"/></rdf:li>"
        "</rdf:Seq></Container:Directory>"
        "</rdf:Description></rdf:RDF></x:xmpmeta>";
}

std::filesystem::path write_temp(const std::string& name, const bytes& data) {
    auto dir = std::filesystem::temp_directory_path() / "lpb_w1a_xiaomi_tests";
    std::filesystem::create_directories(dir);
    auto p = dir / name;
    std::ofstream f(p, std::ios::binary | std::ios::trunc);
    f.write(reinterpret_cast<const char*>(data.data()), static_cast<std::streamsize>(data.size()));
    REQUIRE(bool(f));
    return p;
}
} // namespace

int main() {
    lpb_context* ctx = nullptr;
    try {
        REQUIRE(lpb_create_context(nullptr, &ctx) == LPB_RESULT_OK && ctx != nullptr);
        const bytes sub = minimal_jpeg();
        const bytes wm = minimal_png();
        const bytes vid = minimal_mp4();

        // 1. Both <subimage> and <lenswatermark> with extra Xiaomi 13 Leica/film/timestamp attributes -> OK!
        {
            const size_t pad = sub.size() + wm.size();
            const size_t sub_off = pad + vid.size();
            const size_t wm_off = wm.size() + vid.size();
            const std::string inner =
                "&lt;?xml version=&quot;1.0&quot; encoding=&quot;UTF-8&quot;?&gt;"
                "&lt;subimage offset=&quot;" + std::to_string(sub_off) + "&quot; length=&quot;" + std::to_string(sub.size()) +
                "&quot; width=&quot;1&quot; height=&quot;1&quot; is_leica=&quot;true&quot; film_type=&quot;leica_authentic&quot; /&gt;"
                "&lt;lenswatermark offset=&quot;" + std::to_string(wm_off) + "&quot; length=&quot;" + std::to_string(wm.size()) +
                "&quot; width=&quot;1&quot; height=&quot;1&quot; time=&quot;2026.01.01 12:00&quot; device=&quot;Xiaomi 13&quot; /&gt;";
            bytes file = minimal_jpeg(build_v2_xmp(inner, pad, vid.size()));
            append(file, sub);
            append(file, wm);
            append(file, vid);
            lpb_source_media_facts facts{}; facts.struct_size = sizeof(facts);
            REQUIRE(lpb_inspect_media(ctx, write_temp("xiaomi13_leica_both.jpg", file).string().c_str(), nullptr, &facts) == LPB_RESULT_OK);
            REQUIRE(facts.protocol == LPB_SOURCE_PROTOCOL_GOOGLE_MOTION_PHOTO_V2);
            REQUIRE(facts.auxiliary_count == 2);
        }

        // 2. Single-item <subimage> ONLY with benign extra Leica attribute -> OK!
        {
            const size_t pad = sub.size();
            const size_t sub_off = pad + vid.size();
            const std::string inner =
                "&lt;subimage offset=&quot;" + std::to_string(sub_off) + "&quot; length=&quot;" + std::to_string(sub.size()) +
                "&quot; width=&quot;1&quot; height=&quot;1&quot; leica_style=&quot;vibrant&quot; /&gt;";
            bytes file = minimal_jpeg(build_v2_xmp(inner, pad, vid.size()));
            append(file, sub);
            append(file, vid);
            lpb_source_media_facts facts{}; facts.struct_size = sizeof(facts);
            REQUIRE(lpb_inspect_media(ctx, write_temp("xiaomi13_subimage_only.jpg", file).string().c_str(), nullptr, &facts) == LPB_RESULT_OK);
            REQUIRE(facts.protocol == LPB_SOURCE_PROTOCOL_GOOGLE_MOTION_PHOTO_V2);
            REQUIRE(facts.auxiliary_count == 1);
            REQUIRE(std::string_view(facts.auxiliary_items[0].semantic) == "MiCameraSubimage");
        }

        // 3. Single-item <lenswatermark> ONLY with extra timestamp/watermark attributes -> OK!
        {
            const size_t pad = wm.size();
            const size_t wm_off = pad + vid.size();
            const std::string inner =
                "&lt;lenswatermark offset=&quot;" + std::to_string(wm_off) + "&quot; length=&quot;" + std::to_string(wm.size()) +
                "&quot; width=&quot;1&quot; height=&quot;1&quot; watermark_type=&quot;film&quot; timestamp=&quot;1735689600&quot; /&gt;";
            bytes file = minimal_jpeg(build_v2_xmp(inner, pad, vid.size()));
            append(file, wm);
            append(file, vid);
            lpb_source_media_facts facts{}; facts.struct_size = sizeof(facts);
            REQUIRE(lpb_inspect_media(ctx, write_temp("xiaomi13_watermark_only.jpg", file).string().c_str(), nullptr, &facts) == LPB_RESULT_OK);
            REQUIRE(facts.protocol == LPB_SOURCE_PROTOCOL_GOOGLE_MOTION_PHOTO_V2);
            REQUIRE(facts.auxiliary_count == 1);
            REQUIRE(std::string_view(facts.auxiliary_items[0].semantic) == "MiCameraLensWatermark");
        }

        // 4. Negative: single-item <subimage> with unexplained extra byte before video -> FAIL CLOSED!
        {
            const size_t pad = sub.size() + 1;
            const size_t sub_off = pad + vid.size();
            const std::string inner =
                "&lt;subimage offset=&quot;" + std::to_string(sub_off) + "&quot; length=&quot;" + std::to_string(sub.size()) + "&quot; /&gt;";
            bytes file = minimal_jpeg(build_v2_xmp(inner, pad, vid.size()));
            append(file, sub);
            file.push_back(0x99); // unexplained gap!
            append(file, vid);
            lpb_source_media_facts facts{}; facts.struct_size = sizeof(facts);
            REQUIRE(lpb_inspect_media(ctx, write_temp("xiaomi13_subimage_gap_fail.jpg", file).string().c_str(), nullptr, &facts) != LPB_RESULT_OK);
        }

        // 5. Negative: duplicate benign attribute on <lenswatermark> -> FAIL CLOSED!
        {
            const size_t pad = wm.size();
            const size_t wm_off = pad + vid.size();
            const std::string inner =
                "&lt;lenswatermark offset=&quot;" + std::to_string(wm_off) + "&quot; length=&quot;" + std::to_string(wm.size()) +
                "&quot; is_leica=&quot;1&quot; is_leica=&quot;2&quot; /&gt;";
            bytes file = minimal_jpeg(build_v2_xmp(inner, pad, vid.size()));
            append(file, wm);
            append(file, vid);
            lpb_source_media_facts facts{}; facts.struct_size = sizeof(facts);
            REQUIRE(lpb_inspect_media(ctx, write_temp("xiaomi13_dup_attr_fail.jpg", file).string().c_str(), nullptr, &facts) != LPB_RESULT_OK);
        }

        // 6. Negative: malformed integer on width -> FAIL CLOSED!
        {
            const size_t pad = wm.size();
            const size_t wm_off = pad + vid.size();
            const std::string inner =
                "&lt;lenswatermark offset=&quot;" + std::to_string(wm_off) + "&quot; length=&quot;" + std::to_string(wm.size()) +
                "&quot; width=&quot;notanint&quot; /&gt;";
            bytes file = minimal_jpeg(build_v2_xmp(inner, pad, vid.size()));
            append(file, wm);
            append(file, vid);
            lpb_source_media_facts facts{}; facts.struct_size = sizeof(facts);
            REQUIRE(lpb_inspect_media(ctx, write_temp("xiaomi13_bad_int_fail.jpg", file).string().c_str(), nullptr, &facts) != LPB_RESULT_OK);
        }

        lpb_destroy_context(ctx);
        std::cout << "google_xiaomi_micamera_tests: ALL PASS\n";
        return 0;
    } catch (const std::exception& ex) {
        if (ctx) lpb_destroy_context(ctx);
        std::cerr << "google_xiaomi_micamera_tests FAILED: " << ex.what() << "\n";
        return 1;
    }
}
