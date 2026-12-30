#pragma once
#include "media/jpeg_gainmap_mpf.h"

namespace lpb::media {
struct mpf_vendor_primary {
    uint64_t image_end{}, auxiliary_offset{}, auxiliary_length{}, metadata_offset{}, metadata_length{};
};
inline bool valid_mpf_attribute_only_segment(std::span<const uint8_t> p) noexcept {
    if(p.size()<26||std::memcmp(p.data(),"MPF\0",4))return false;
    constexpr size_t t=4;
    const bool little=p[t]=='I'&&p[t+1]=='I';if(!little&&!(p[t]=='M'&&p[t+1]=='M'))return false;
    using namespace jpeg_gainmap_mpf::detail;
    if(read_u16(p,t+2,little)!=42)return false;
    const uint32_t ifd_offset=read_u32(p,t+4,little);
    if(ifd_offset<8||ifd_offset>p.size()-t||p.size()-t-ifd_offset<2)return false;
    const size_t ifd=t+static_cast<size_t>(ifd_offset);
    const uint16_t entry_count=read_u16(p,ifd,little);
    const size_t after_count=ifd+2;
    if(entry_count==0||entry_count>32||p.size()-after_count<4||
       static_cast<size_t>(entry_count)>(p.size()-after_count-4)/12)return false;
    const size_t ifd_entries_end=after_count+static_cast<size_t>(entry_count)*12;
    if(read_u32(p,ifd_entries_end,little)!=0)return false;
    bool version=false;
    uint16_t seen_tags[32]{};
    size_t seen_count=0;
    for(uint16_t i=0;i<entry_count;++i) {
        const size_t a=after_count+static_cast<size_t>(i)*12;
        const uint16_t tag=read_u16(p,a,little);
        const uint16_t type=read_u16(p,a+2,little);
        const uint32_t count=read_u32(p,a+4,little);
        for(size_t s=0;s<seen_count;++s)if(seen_tags[s]==tag)return false;
        seen_tags[seen_count++]=tag;
        uint64_t elem_size=0;
        if(!tiff_type_size(type,elem_size)||count==0||
           static_cast<uint64_t>(count)>std::numeric_limits<uint64_t>::max()/elem_size)return false;
        const uint64_t value_bytes=static_cast<uint64_t>(count)*elem_size;
        if(value_bytes>4) {
            const uint32_t value_offset=read_u32(p,a+8,little);
            if(value_offset>p.size()-t||value_bytes>static_cast<uint64_t>(p.size()-t-value_offset))return false;
            if(t+static_cast<size_t>(value_offset)<ifd_entries_end+4)return false;
        }
        // Standard CIPA DC-007 Table 5 MP Attribute IFD tags only; never admit 0xB002 MPEntry.
        if(tag==0xb000) {
            if(type!=7||count!=4||std::memcmp(p.data()+a+8,"0100",4)!=0)return false;
            version=true;
        } else if(tag==0xb001) {
            if(type!=4||count!=1||read_u32(p,a+8,little)!=2)return false;
        } else if(tag==0xb101) {
            if(type!=4||count!=1||read_u32(p,a+8,little)==0)return false;
        } else if(tag==0xb201||tag==0xb204) {
            if(type!=4||count!=1)return false;
        } else if(tag==0xb202||tag==0xb203||tag==0xb206) {
            if(type!=5||count!=1)return false;
        } else if(tag==0xb205||(tag>=0xb207&&tag<=0xb20d)) {
            if(type!=10||count!=1)return false;
        } else {
            return false;
        }
    }
    return version;
}
inline bool valid_mpf_attribute_only_secondary(std::span<const uint8_t> image) noexcept {
    // An MPF-owned secondary camera JPEG may retain an attribute-only TIFF
    // declaring MPFVersion and NumberOfImages without MPEntry. It supplies no
    // ranges: the OUTER complete MP Index is the sole owner. Do not relax the
    // normal primary/index parser or accept this as a standalone MP Index.
    memory_random_access memory{image};uint64_t end=0;unsigned attributes=0;
    const bool valid=walk_jpeg_markers(memory.view(),end,[&](const jpeg_marker_range& marker) {
        if(marker.marker!=0xe2||marker.length<4||std::memcmp(image.data()+marker.payload,"MPF\0",4))return true;
        return ++attributes==1&&valid_mpf_attribute_only_segment(image.subspan(static_cast<size_t>(marker.payload),static_cast<size_t>(marker.length)));
    });
    return valid&&attributes==1&&end==image.size();
}
inline bool valid_mpf_owned_secondary(std::span<const uint8_t> image) noexcept {
    return jpeg_gainmap_mpf::valid_jpeg_media_range(image,0,image.size())||valid_mpf_attribute_only_secondary(image);
}
// Read-only inventory of an MPF-owned second JPEG and optional opaque camera
// metadata. No GainMap/HDR semantic is inferred from MPF or from a signature.
// VLDMAGIC is documented ordinary camera data; its bytes are retained, never
// interpreted as protocol authority or emitted from a source-path lookup.
inline bool observe_mpf_vendor_primary(std::span<const uint8_t> input,mpf_vendor_primary& out) noexcept {
    out={};jpeg_gainmap_mpf::jpeg_info primary;
    if(!jpeg_gainmap_mpf::parse_jpeg(input,primary)||primary.mpf_status!=jpeg_gainmap_mpf::status::present||primary.mpf.image_count!=2)
        return false;
    const auto& first=primary.mpf.entries[0];const auto& second=primary.mpf.entries[1];
    if(first.absolute_offset||first.size!=primary.eoi_end||first.dependent_image_1||first.dependent_image_2||
       second.absolute_offset!=primary.eoi_end||!second.size||second.absolute_offset>input.size()||
       second.size>input.size()-second.absolute_offset||second.dependent_image_1||second.dependent_image_2||
       !valid_mpf_owned_secondary(input.subspan(static_cast<size_t>(second.absolute_offset),second.size)))return false;
    const uint64_t end=second.absolute_offset+second.size;
    if(end<input.size()&&(input.size()-end<8||std::memcmp(input.data()+static_cast<size_t>(end),"VLDMAGIC",8)))return false;
    out={primary.eoi_end,second.absolute_offset,second.size,end,input.size()-end};return true;
}
}
