#include "media/inspector/inspector_internal.h"

namespace lpb::media {

using namespace inspector_detail;

namespace {

bool target_xml_lexical(std::string_view xml) {
    // Bounded nonexpanding XML subset: ordinary predefined entities retained;
    // declarations/entities outside it are reported Unsupported by caller.
    for(size_t p=0;p<xml.size();) {
        const unsigned char c=static_cast<unsigned char>(xml[p++]);if(c<0x80)continue;
        unsigned count=0;uint32_t value=0,minimum=0;
        if(c>=0xc2&&c<=0xdf){count=1;value=c&31;minimum=0x80;}
        else if(c>=0xe0&&c<=0xef){count=2;value=c&15;minimum=0x800;}
        else if(c>=0xf0&&c<=0xf4){count=3;value=c&7;minimum=0x10000;}
        else return false;
        if(count>xml.size()-p)return false;
        for(unsigned i=0;i<count;++i){const unsigned char next=static_cast<unsigned char>(xml[p++]);if((next&0xc0)!=0x80)return false;value=(value<<6)|(next&63);}
        if(value<minimum||value>0x10ffff||(value>=0xd800&&value<=0xdfff)||value==0xfffe||value==0xffff)return false;
    }
    for (unsigned char c : xml) if (c < 0x20 && c != 9 && c != 10 && c != 13) return false;
    for(size_t p=0;p<xml.size();++p) {
        if (xml.substr(p, 4) == "<!--") {
            const auto end = xml.find("-->", p + 4);
            if (end == xml.npos || xml.substr(p + 4, end - p - 4).find("--") != xml.npos) return false;
            p = end + 2; continue;
        }
        if (xml.substr(p, 9) == "<![CDATA[") {
            const auto end = xml.find("]]>", p + 9);
            if (end == xml.npos) return false;
            p = end + 2; continue;
        }
        const unsigned char c=static_cast<unsigned char>(xml[p]);
        if(c<0x20&&c!=9&&c!=10&&c!=13)return false;
        if(c=='<'&&xml.substr(p,2)=="<?") {
            const size_t end=xml.find("?>",p+2);if(end==std::string_view::npos)return false;
            p=end+1;continue;
        }
        if(c=='&') {
            const size_t end=xml.find(';',p+1);if(end==std::string_view::npos)return false;
            const auto e=xml.substr(p,end-p+1);
            bool valid_entity = (e=="&amp;"||e=="&lt;"||e=="&gt;"||e=="&quot;"||e=="&apos;");
            if (!valid_entity && e.size() >= 4 && e[1] == '#') {
                // Accept well-formed XML 1.0 §4.1 [66] numeric character references (&#10;, &#xA;, &#39;, etc.).
                uint32_t cp = 0;
                bool ok = true;
                if (e[2] == 'x') {
                    if (e.size() < 5) ok = false;
                    for (size_t k = 3; ok && k + 1 < e.size(); ++k) {
                        const char ch = e[k];
                        uint32_t digit = 0;
                        if (ch >= '0' && ch <= '9') digit = static_cast<uint32_t>(ch - '0');
                        else if (ch >= 'a' && ch <= 'f') digit = static_cast<uint32_t>(10 + ch - 'a');
                        else if (ch >= 'A' && ch <= 'F') digit = static_cast<uint32_t>(10 + ch - 'A');
                        else { ok = false; break; }
                        if (cp > (0x10FFFFU - digit) / 16U) { ok = false; break; }
                        cp = (cp << 4) | digit;
                    }
                } else {
                    for (size_t k = 2; ok && k + 1 < e.size(); ++k) {
                        const char ch = e[k];
                        if (ch < '0' || ch > '9') { ok = false; break; }
                        const uint32_t digit = static_cast<uint32_t>(ch - '0');
                        if (cp > (0x10FFFFU - digit) / 10U) { ok = false; break; }
                        cp = cp * 10U + digit;
                    }
                }
                valid_entity = ok && (cp == 0x9U || cp == 0xAU || cp == 0xDU ||
                    (cp >= 0x20U && cp <= 0xD7FFU) || (cp >= 0xE000U && cp <= 0xFFFDU) ||
                    (cp >= 0x10000U && cp <= 0x10FFFFU));
            }
            if(!valid_entity)return false;
            p=end;
        }
    }
    size_t text_start=0;
    for(size_t p=0;(p=xml.find('<',p))!=std::string_view::npos;) {
        if(xml.substr(text_start,p-text_start).find("]]>")!=std::string_view::npos)return false;
        if (xml.substr(p, 4) == "<!--" || xml.substr(p, 9) == "<![CDATA[") {
            const bool comment = xml.substr(p, 4) == "<!--";
            const auto end = xml.find(comment ? "-->" : "]]>", p + (comment ? 4 : 9));
            if (end == xml.npos) return false;
            p = end + 3; text_start = p; continue;
        }
        if(xml.substr(p,2)=="<?") {
            const size_t e=xml.find("?>",p+2);if(e==std::string_view::npos)return false;
            size_t at=p+2;const size_t first=at;
            if(at>=e||!(std::isalpha(static_cast<unsigned char>(xml[at]))||xml[at]=='_'))return false;
            while(at<e&&is_xml_name_char(xml[at]))++at;
            const auto target=xml.substr(first,at-first);
            if(at<e&&!std::isspace(static_cast<unsigned char>(xml[at])))return false;
            const bool reserved=target.size()==3&&std::tolower(static_cast<unsigned char>(target[0]))=='x'&&
                std::tolower(static_cast<unsigned char>(target[1]))=='m'&&std::tolower(static_cast<unsigned char>(target[2]))=='l';
            if(reserved) {
                if(target!="xml"||p!=0)return false;
                unsigned order=0;bool version=false;
                while(at<e) {
                    if(!std::isspace(static_cast<unsigned char>(xml[at])))return false;
                    while(at<e&&std::isspace(static_cast<unsigned char>(xml[at])))++at;
                    if(at==e)break;
                    const size_t key_start=at;while(at<e&&is_xml_name_char(xml[at]))++at;
                    const auto key=xml.substr(key_start,at-key_start);
                    while(at<e&&std::isspace(static_cast<unsigned char>(xml[at])))++at;
                    if(at>=e||xml[at++]!='=')return false;
                    while(at<e&&std::isspace(static_cast<unsigned char>(xml[at])))++at;
                    if(at>=e||(xml[at]!='\''&&xml[at]!='"'))return false;
                    const char quote=xml[at++];const size_t value_start=at;while(at<e&&xml[at]!=quote)++at;if(at>=e)return false;
                    const auto value=xml.substr(value_start,at-value_start);++at;
                    if(key=="version"&&order==0&&value=="1.0"){version=true;order=1;}
                    else if(key=="encoding"&&order==1&&(value=="UTF-8"||value=="utf-8")){order=2;}
                    else if(key=="standalone"&&(order==1||order==2)&&(value=="yes"||value=="no")){order=3;}
                    else return false;
                }
                if(!version)return false;
            }
            p=e+2;text_start=p;continue;
        }
        size_t end=0;if(!find_tag_end(xml,p,end))return false;
        size_t at=p+1;const bool closing=at<end&&xml[at]=='/';if(closing)++at;
        const size_t name=at;while(at<end&&is_xml_name_char(xml[at]))++at;if(at==name)return false;
        if(closing){while(at<end&&std::isspace(static_cast<unsigned char>(xml[at])))++at;if(at+1!=end||xml[at]!='>')return false;p=end;text_start=p;continue;}
        while(at<end) {
            if(xml[at]=='>'){if(at+1!=end)return false;break;}
            if(xml[at]=='/'){if(at+2!=end||xml[at+1]!='>')return false;break;}
            if(!std::isspace(static_cast<unsigned char>(xml[at])))return false;
            while(at<end&&std::isspace(static_cast<unsigned char>(xml[at])))++at;
            if(at>=end)return false;if(xml[at]=='>'||xml[at]=='/')continue;
            const size_t attr=at;while(at<end&&is_xml_name_char(xml[at]))++at;if(at==attr)return false;
            while(at<end&&std::isspace(static_cast<unsigned char>(xml[at])))++at;
            if(at>=end||xml[at++]!='=')return false;
            while(at<end&&std::isspace(static_cast<unsigned char>(xml[at])))++at;
            if(at>=end||(xml[at]!='\''&&xml[at]!='"'))return false;
            const char quote=xml[at++];while(at<end&&xml[at]!=quote)++at;if(at>=end)return false;++at;
        }
        p=end;text_start=p;
    }
    return xml.substr(text_start).find("]]>")==std::string_view::npos;
}

bool preserved_comment_record(std::string_view xml,const std::vector<xmp_node>& nodes,size_t rdf_index,preserved_user_comment& out) {
 const xmp_node* record=nullptr;size_t owned_nodes=0;
 for(const auto& node:nodes) {
  if(node.resolved_uri.starts_with("urn:livephotobox:preserved-exif:")&&node.resolved_uri!=preserved_exif_namespace)return false;
  for(const auto& a:node.attributes)if(a.resolved_uri==preserved_exif_namespace)return false;
  for(const auto& a:node.attributes)if(a.resolved_uri.starts_with("urn:livephotobox:preserved-exif:")&&a.resolved_uri!=preserved_exif_namespace)return false;
  if(node.resolved_uri!=preserved_exif_namespace)continue;
  ++owned_nodes;
  if(local_name(node.tag_name)=="ExifUserComment"){if(record)return false;record=&node;}
 }
 if(!owned_nodes)return true;
 if(!record||owned_nodes!=9||record->children.size()!=8||record->parent_index==k_no_parent)return false;
 const auto& owner=nodes[record->parent_index];
 if(!node_is(owner,rdf_namespace,"Description")||owner.parent_index!=rdf_index)return false;
 size_t about=0;
 for(const auto& a:owner.attributes)if(a.resolved_uri==rdf_namespace) {
  if(local_name(a.name)!="about"||!a.value.empty())return false;++about;
 }
 if(about!=1)return false;
 size_t parse_type=0;
 for(const auto& a:record->attributes) {
  if(a.name=="xmlns"||a.name.starts_with("xmlns:"))continue;
  if(a.resolved_uri!=rdf_namespace||local_name(a.name)!="parseType"||a.value!="Resource")return false;
  ++parse_type;
 }
 if(parse_type!=1||!record->text_value.empty())return false;
 std::map<std::string,std::string_view> fields;
 size_t position=record->content_start;
 for(size_t index:record->children) {
  const auto& node=nodes[index];
  if(node.resolved_uri!=preserved_exif_namespace||!node.children.empty())return false;
  if(node.close_start==std::string_view::npos||node.tag_start<position||node.close_start<node.content_start)return false;
  const auto gap=xml.substr(position,node.tag_start-position);
  if(std::any_of(gap.begin(),gap.end(),[](unsigned char c){return !std::isspace(c);}))return false;
  if(xml.substr(node.content_start,node.close_start-node.content_start)!=node.text_value)return false;
  position=xml.find('>',node.close_start);if(position==std::string_view::npos)return false;++position;
  for(const auto& a:node.attributes)if(a.name!="xmlns"&&!a.name.starts_with("xmlns:"))return false;
  if(!fields.emplace(std::string(local_name(node.tag_name)),node.text_value).second)return false;
 }
 if(record->close_start==std::string_view::npos||record->close_start<position)return false;
 const auto tail=xml.substr(position,record->close_start-position);
 if(std::any_of(tail.begin(),tail.end(),[](unsigned char c){return !std::isspace(c);}))return false;
 if(fields.size()!=8||fields["schemaVersion"]!="1"||fields["owner"]!="ExifIFD"||fields["tag"]!="37510")return false;
 const auto number=[&](const char* key,uint32_t& result) {
  const auto s=fields[key];if(s.empty()||(s.size()>1&&s[0]=='0'))return false;
  const auto parsed=std::from_chars(s.data(),s.data()+s.size(),result);
  return parsed.ec==std::errc{}&&parsed.ptr==s.data()+s.size();
 };
 uint32_t type{},count{},length{};
 if(!number("tiffType",type)||(type!=2&&type!=7)||!number("count",count)||!count||
    !number("byteLength",length)||length!=count||length>65533)return false;
 const auto hex=fields["rawHex"],hash=fields["rawSha256"];
 if(hex.size()!=static_cast<size_t>(length)*2||hash.size()!=64)return false;
 const auto digit=[](char c)->int {return c>='0'&&c<='9'?c-'0':c>='A'&&c<='F'?c-'A'+10:-1;};
 std::vector<uint8_t> raw(length);
 for(size_t i=0;i<length;++i){const int a=digit(hex[i*2]),b=digit(hex[i*2+1]);if(a<0||b<0)return false;raw[i]=static_cast<uint8_t>((a<<4)|b);}
 out=comment_tuple(static_cast<uint16_t>(type),count,raw);
 return upper_hex(out.sha256.data(),out.sha256.size())==hash;
}

} // namespace

lpb_result observe_target_neutral_exif(std::span<const uint8_t> payload) noexcept {
    try {
        if(payload.size()<6||std::memcmp(payload.data(),"Exif\0\0",6))return LPB_RESULT_INVALID_ARGUMENT;
        std::string identifier;bool conflict=false;
        const bool binding=extract_apple_cid_from_owned_exif(payload.data(),6,payload.size(),identifier,conflict);
        if(conflict)return LPB_RESULT_INVALID_ARGUMENT;
        return binding?LPB_RESULT_UNSUPPORTED:LPB_RESULT_OK;
    }catch(...){return LPB_RESULT_INTERNAL_ERROR;}
}

lpb_result observe_target_writer_primary(lpb_context* context,const std::vector<uint8_t>& bytes) noexcept {
    try {
        if(detect_image_container(bytes)!=LPB_IMAGE_CONTAINER_JPEG) {
            set_error(context,"[Unsupported] Writer v1 accepts whole-file non-auxiliary JPEG only; HEIF target integration is pending.");
            return LPB_RESULT_UNSUPPORTED;
        }
        jpeg_gainmap_mpf::jpeg_info jpeg{};
        if(!jpeg_gainmap_mpf::parse_jpeg(bytes,jpeg) ||
            !is_valid_jpeg_media_range(bytes.data(),bytes.size(),0,bytes.size())) {
            set_error(context,"[Malformed] Writer primary JPEG marker/scan structure is invalid.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        if(jpeg.eoi_end!=bytes.size() || (jpeg.mpf_status!=jpeg_gainmap_mpf::status::absent&&
            !jpeg_gainmap_mpf::singleton_primary(jpeg))) {
            set_error(context,"[Unsupported] Writer v1 cannot accept JPEG tail, MPF or auxiliary assets.");
            return LPB_RESULT_UNSUPPORTED;
        }
        bool post_scan_app1=false;uint64_t observed_eoi=0;
        lpb::memory_random_access primary_reader{bytes};
        if(!walk_jpeg_markers(primary_reader.view(),observed_eoi,[&](const jpeg_marker_range& marker){
            post_scan_app1=post_scan_app1||(marker.marker==0xe1&&marker.after_scan);return true;
        }))return LPB_RESULT_INVALID_ARGUMENT;
        if(post_scan_app1){set_error(context,"Writer cannot authorize APP1 metadata after a scan begins.");return LPB_RESULT_UNSUPPORTED;}
        jpeg_observation metadata;jpeg_observation_failure metadata_failure{};uint64_t metadata_bad=0;
        if(!observe_jpeg(primary_reader.view(),metadata,metadata_failure,metadata_bad,{true,true,true}))
            return metadata_failure==jpeg_observation_failure::unsupported?LPB_RESULT_UNSUPPORTED:LPB_RESULT_INVALID_ARGUMENT;
        if(!metadata.exif_payload.empty()) {
            const auto neutral=observe_target_neutral_exif(metadata.exif_payload);
            if(neutral!=LPB_RESULT_OK){set_error(context,"Writer Exif retains an Apple pairing binding or ambiguous owner.");return neutral;}
        }
        std::vector<std::string> packets;
        if(jpeg_xmp_structure_invalid(bytes,&packets)) {
            set_error(context,"[Malformed] Writer primary has duplicate or malformed XMP.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        if(!metadata.xmp.empty()) {
            const auto& packet=metadata.xmp;
            // Namespace entity expansion remains outside the authority subset.
            // Classify it before lexical numeric/property checks, retaining the
            // explicit Unsupported contract rather than guessing a namespace.
            std::vector<xmp_node> namespace_nodes;
            if(scan_xmp_tree(packet,namespace_nodes,true))for(const auto& node:namespace_nodes)
                for(const auto& attribute:node.attributes)
                    if((attribute.name=="xmlns"||attribute.name.starts_with("xmlns:"))&&
                        attribute.value.find('&')!=std::string_view::npos)return LPB_RESULT_UNSUPPORTED;
            target_xmp_observation observed;
            xmp_observation_failure why{};
            if(!observe_target_xmp_packets(packet,metadata.extended_xmp,metadata.extended_guid,observed,why)) {
                set_error(context,"Writer primary XMP is malformed, ambiguous or outside the supported XML subset.");
                return (why==xmp_observation_failure::unsupported||observed.live_claim||observed.micro_claim)?
                    LPB_RESULT_UNSUPPORTED:LPB_RESULT_INVALID_ARGUMENT;
            }
            if(observed.live_claim||observed.micro_claim||observed.foreign_claim||observed.hdr_claim) {
                set_error(context,"Writer primary retains live binding or an inactive HDR/foreign property.");
                return LPB_RESULT_UNSUPPORTED;
            }
            // A harmless namespace declaration or a single Primary inventory
            // does not establish a source live binding (RELEASE-004).
            if(observed.directory_present && (observed.items.size()!=1||
                observed.items[0].semantic!="Primary"||observed.items[0].mime!="image/jpeg"||
                observed.items[0].length||observed.items[0].padding)) {
                set_error(context,"Writer primary inventory requires auxiliary graph integration.");
                return LPB_RESULT_UNSUPPORTED;
            }
        }
        // The general XMP observer above covers only metadata before the first
        // SOS. Walk the complete marker stream here: legal APP1 may also occur
        // between scans or before EOI. V1 conservatively rejects every such APP1
        // rather than issuing authority with unobserved XMP/Exif ownership.
        // The existing TIFF parser handles pre-scan Exif. Opaque MakerNote,
        // UserComment and TIFF auxiliary graphs remain outside this subset.
        unsigned exif_count=0;
        bool saw_scan=false,inside_scan=false;
        for(size_t p=2;p+1<bytes.size();) {
            if(inside_scan) {
                bool found_marker=false;
                while(p<bytes.size()) {
                    if(bytes[p]!=0xff){++p;continue;}
                    const size_t start=p;
                    size_t code=p+1;
                    while(code<bytes.size()&&bytes[code]==0xff)++code;
                    if(code==bytes.size())return LPB_RESULT_INVALID_ARGUMENT;
                    if(bytes[code]==0x00 || (bytes[code]>=0xd0&&bytes[code]<=0xd7)) {
                        p=code+1;continue;
                    }
                    p=start;found_marker=true;break;
                }
                if(!found_marker)return LPB_RESULT_INVALID_ARGUMENT;
                inside_scan=false;
            }
            if(bytes[p++]!=0xff)return LPB_RESULT_INVALID_ARGUMENT;
            while(p<bytes.size()&&bytes[p]==0xff)++p;
            if(p==bytes.size())return LPB_RESULT_INVALID_ARGUMENT;
            const uint8_t marker=bytes[p++];
            if(marker==0xd9)break;
            if(marker==0x00 || marker==0xd8 || (marker>=0xd0&&marker<=0xd7))return LPB_RESULT_INVALID_ARGUMENT;
            if(marker==0x01)continue;
            if(p+2>bytes.size())return LPB_RESULT_INVALID_ARGUMENT;
            const size_t length=(static_cast<size_t>(bytes[p])<<8)|bytes[p+1];
            if(length<2||length>bytes.size()-p)return LPB_RESULT_INVALID_ARGUMENT;
            const size_t payload=p+2,end=p+length;
            if(marker==0xe1 && saw_scan) {
                set_error(context,"[Unsupported] Writer v1 cannot authorize JPEG APP1 metadata after a scan begins.");
                return LPB_RESULT_UNSUPPORTED;
            }
            constexpr char extension_header[]="http://ns.adobe.com/xmp/extension/";
            if(marker==0xe1 && end-payload>=sizeof(extension_header) &&
                std::memcmp(bytes.data()+payload,extension_header,sizeof(extension_header))==0 &&
                end-payload<sizeof(extension_header)+32+8)return LPB_RESULT_INVALID_ARGUMENT;
            constexpr char standard_header[]="http://ns.adobe.com/xap/1.0/";
            if(marker==0xe1 && end-payload>=sizeof(standard_header) &&
                std::memcmp(bytes.data()+payload,standard_header,sizeof(standard_header))==0) {
                // extract_xml_fragment deliberately extracts a first supported
                // wrapper for general inspection. Authority must also reject
                // roots/declarations outside that fragment in the raw packet.
                const std::string raw(reinterpret_cast<const char*>(bytes.data()+payload+sizeof(standard_header)),
                    end-payload-sizeof(standard_header));
                if(raw.find("<!")!=std::string::npos)return LPB_RESULT_UNSUPPORTED;
                std::vector<xmp_node> raw_nodes;
                if(!scan_xmp_tree(raw,raw_nodes) ||
                    std::count_if(raw_nodes.begin(),raw_nodes.end(),[](const auto& node){return node.parent_index==k_no_parent;})!=1)
                    return LPB_RESULT_INVALID_ARGUMENT;
            }
            if(marker==0xe1 && end-payload>=6 && std::memcmp(bytes.data()+payload,"Exif\0\0",6)==0) {
                if(++exif_count!=1)return LPB_RESULT_INVALID_ARGUMENT;
                uint32_t orientation=1;jpeg_observation_failure exif_failure{};exif_observation exif_facts;
                if(!observe_exif(std::span<const uint8_t>(bytes.data()+payload,end-payload),orientation,exif_facts,exif_failure,true))
                    return exif_failure==jpeg_observation_failure::unsupported?LPB_RESULT_UNSUPPORTED:LPB_RESULT_INVALID_ARGUMENT;

            }
            p=end;
            if(marker==0xda){saw_scan=true;inside_scan=true;}
        }
        return LPB_RESULT_OK;
    } catch(...) {set_error(context,"Writer primary observation failed.");return LPB_RESULT_INTERNAL_ERROR;}
}

bool observe_target_xmp(std::string_view xml,target_xmp_observation& output,
    xmp_observation_failure& failure) noexcept {
    output={};failure=xmp_observation_failure::malformed;
    try {
        // A terminal NUL belongs to APP1 transport, not the XML document.
        while (!xml.empty() && xml.back() == '\0') xml.remove_suffix(1);
        for (size_t p = 0; (p = xml.find("<!", p)) != xml.npos;) {
            const bool comment = xml.substr(p, 4) == "<!--";
            const bool cdata = xml.substr(p, 9) == "<![CDATA[";
            if (!comment && !cdata) { failure=xmp_observation_failure::unsupported; return false; }
            const auto end = xml.find(comment ? "-->" : "]]>", p + (comment ? 4 : 9));
            if (end == xml.npos) return false;
            p = end + 3;
        }
        if(!target_xml_lexical(xml))return false;
        std::vector<xmp_node> nodes;if(!scan_xmp_tree(xml,nodes,true)||nodes.empty())return false;
        size_t root=k_no_parent,root_count=0,rdf_count=0,rdf_index=k_no_parent;
        for(const auto& node:nodes) {
            if(node.parent_index==k_no_parent){root=node.node_index;++root_count;}
            const auto name_valid=[](std::string_view n){
                if(n.empty()||!(std::isalpha(static_cast<unsigned char>(n[0]))||n[0]=='_'))return false;
                const size_t c=n.find(':');return c==std::string_view::npos||
                    (c>0&&c+1<n.size()&&n.find(':',c+1)==std::string_view::npos&&
                     (std::isalpha(static_cast<unsigned char>(n[c+1]))||n[c+1]=='_'));
            };
            if(!name_valid(node.tag_name)||
                (node.tag_name.find(':')!=std::string_view::npos&&node.resolved_uri.empty()))return false;
            for(size_t i=0;i<node.attributes.size();++i) {
                const auto& a=node.attributes[i];
                if(!name_valid(a.name)||a.value.find('<')!=std::string_view::npos)return false;
                const bool decl=a.name=="xmlns"||a.name.starts_with("xmlns:");
                if(decl&&a.value.find('&')!=std::string_view::npos){failure=xmp_observation_failure::unsupported;return false;}
                if(a.name=="xmlns:xmlns"||(a.name.starts_with("xmlns:")&&a.value.empty())||
                    (a.name=="xmlns:xml"&&a.value!="http://www.w3.org/XML/1998/namespace"))return false;
                if(decl&&(a.value=="http://www.w3.org/2000/xmlns/"||
                    (a.value=="http://www.w3.org/XML/1998/namespace"&&a.name!="xmlns:xml")))return false;
                if(!decl&&a.name.find(':')!=std::string_view::npos&&a.resolved_uri.empty()&&!a.name.starts_with("xml:"))return false;
                for(size_t j=0;j<i;++j)if(!decl&&node.attributes[j].resolved_uri==a.resolved_uri&&local_name(node.attributes[j].name)==local_name(a.name)){
                    failure=xmp_observation_failure::ambiguous;return false;
                }
            }
            if(node_is(node,rdf_namespace,"RDF")){++rdf_count;rdf_index=node.node_index;output.rdf_close_offset=node.close_start;output.rdf_content_offset=node.content_start;output.rdf_name=node.tag_name;}
            const auto classify=[&](std::string_view uri,std::string_view name){
                if(uri=="http://ns.adobe.com/hdr-gain-map/1.0/"||uri=="http://ns.apple.com/HDRGainMap/1.0/")output.hdr_claim=true;
                if(uri==oppo_camera_namespace&&xmp_name_is_protocol_marker(uri,name))output.oppo_claim=true;
                if(uri==vivo_camera_namespace&&xmp_name_is_protocol_marker(uri,name))output.vivo_claim=true;
            };
            classify(node.resolved_uri,local_name(node.tag_name));
            for(const auto& a:node.attributes)classify(a.resolved_uri,local_name(a.name));
            output.foreign_claim=output.oppo_claim||output.vivo_claim;
        }
        if(root_count!=1||rdf_count!=1)return false;
        if(!preserved_comment_record(xml,nodes,rdf_index,output.preserved_comment))return false;
        const auto& root_node=nodes[root];
        if(root!=rdf_index&&!(node_is(root_node,"adobe:ns:meta/","xmpmeta")&&
            nodes[rdf_index].parent_index==root&&root_node.children.size()==1))return false;
        const size_t begin=root_node.tag_start;
        const size_t finish=root_node.close_start==std::string_view::npos?root_node.content_start:
            xml.find('>',root_node.close_start)+1;
        if(finish==0||finish>xml.size())return false;
        const auto outside_ok=[](std::string_view text){
            size_t p=0;while(p<text.size()) {
                if(std::isspace(static_cast<unsigned char>(text[p]))){++p;continue;}
                if(text.substr(p,4)=="<!--") {const size_t e=text.find("-->",p+4);if(e==text.npos||text.substr(p+4,e-p-4).find("--")!=text.npos)return false;p=e+3;continue;}
                if(text.substr(p,2)=="<?") {const size_t e=text.find("?>",p+2);if(e==std::string_view::npos)return false;p=e+2;continue;}
                return false;
            }return true;
        };
        if(!outside_ok(xml.substr(0,begin))||!outside_ok(xml.substr(finish)))return false;
        // Inventory top-level RDF properties (direct children of rdf:RDF) by expanded name and subject.
        // Nested blank-node <rdf:Description> items inside sequences (xmpMM:History, mwg-rs:Regions, etc.)
        // legally repeat properties such as stEvt:action across distinct sequence entries.
        for(const auto& description:nodes)if(node_is(description,rdf_namespace,"Description") &&
            description.parent_index == rdf_index) {
            std::string_view subject;
            for(const auto& a:description.attributes)if(a.resolved_uri==rdf_namespace&&local_name(a.name)=="about")subject=a.value;
            const auto remember=[&](std::string_view uri,std::string_view name) {
                if(uri.empty()||uri==rdf_namespace)return true;
                const std::string key=std::to_string(subject.size())+":"+std::string(subject)+
                    std::to_string(uri.size())+":"+std::string(uri)+std::string(name);
                if(std::find(output.property_inventory.begin(),output.property_inventory.end(),key)!=output.property_inventory.end())return false;
                output.property_inventory.push_back(key);return true;
            };
            for(const auto& a:description.attributes) {
                if(a.name=="xmlns"||a.name.starts_with("xmlns:")||a.name.starts_with("xml:"))continue;
                if(!remember(a.resolved_uri,local_name(a.name))){failure=xmp_observation_failure::ambiguous;return false;}
                if(a.resolved_uri==micamera_namespace&&local_name(a.name)=="XMPMeta") {
                    if(!output.micamera_owner_name.empty()){failure=xmp_observation_failure::ambiguous;return false;}
                    output.micamera_owner_name=description.tag_name;
                    output.micamera_owner_content_offset=description.content_start;
                    output.micamera_owner_close_offset=description.close_start;
                }
            }
            for(size_t child:description.children)if(!remember(nodes[child].resolved_uri,local_name(nodes[child].tag_name))){
                failure=xmp_observation_failure::ambiguous;return false;
            }
        }
        std::string_view extension_reference;
        const int reference=get_global_attribute_string(nodes,"http://ns.adobe.com/xmp/note/","HasExtendedXMP",extension_reference);
        if(reference<0){failure=xmp_observation_failure::ambiguous;return false;}
        if(reference==1) {
            if(extension_reference.size()!=32)return false;
            for(char value:extension_reference)if(!std::isxdigit(static_cast<unsigned char>(value)))return false;
            output.extended_reference_present=true;output.extended_reference=extension_reference;
            std::transform(output.extended_reference.begin(),output.extended_reference.end(),output.extended_reference.begin(),
                [](unsigned char value){return static_cast<char>(std::toupper(value));});
        }
        // Target protocol ownership is factual; independent rules below decide conformance.
        size_t owner=k_no_parent;
        if(!validate_xmp_protocol_ownership(nodes,owner)){failure=xmp_observation_failure::ambiguous;return false;}
        output.live_claim=has_attribute_name_in_nodes(nodes,google_camera_namespace,"MotionPhoto")||
            has_attribute_name_in_nodes(nodes,google_camera_namespace,"MotionPhotoVersion")||
            has_attribute_name_in_nodes(nodes,google_camera_namespace,"MotionPhotoPresentationTimestampUs");
        output.micro_claim=has_attribute_name_in_nodes(nodes,google_camera_namespace,"MicroVideo")||
            has_attribute_name_in_nodes(nodes,google_camera_namespace,"MicroVideoVersion")||
            has_attribute_name_in_nodes(nodes,google_camera_namespace,"MicroVideoOffset")||
            has_attribute_name_in_nodes(nodes,google_camera_namespace,"MicroVideoPresentationTimestampUs");
        output.directory_present=has_attribute_name_in_nodes(nodes,google_container_namespace,"Directory");
        if(!output.live_claim&&!output.micro_claim&&!output.directory_present){failure=xmp_observation_failure::none;return true;}
        if(owner==k_no_parent||nodes[owner].parent_index!=rdf_index)return false;
        output.owner_close_offset=nodes[owner].close_start;
        if(output.vivo_claim) {
            const int version=get_global_attribute_u64(nodes,vivo_camera_namespace,"VMotionPhotoVersion",output.vivo_version);
            const int source=get_global_attribute_u64(nodes,vivo_camera_namespace,"VMotionPhotoSource",output.vivo_source);
            std::string_view kit;
            const int media=get_global_attribute_string(nodes,vivo_camera_namespace,"VMediaKitVersion",kit);
            std::string_view flags;
            const int flag=get_global_attribute_string(nodes,vivo_camera_namespace,"VMotionPhotoFlags",flags);
            if(version<0||source<0||media<0||flag<0){failure=xmp_observation_failure::ambiguous;return false;}
            output.vivo_version_present=version==1;output.vivo_source_present=source==1;
            output.vivo_mediakit_present=media==1;output.vivo_flags_present=flag==1;
            if(media==1)output.vivo_mediakit=kit;
        }
        if(output.oppo_claim) {
            std::string_view value;
            const int owner_value=get_global_attribute_string(nodes,oppo_camera_namespace,"MotionPhotoOwner",value);
            if(owner_value<0){failure=xmp_observation_failure::ambiguous;return false;}
            if(owner_value==1)output.oppo_owner=value;
            const int version=get_global_attribute_u64(nodes,oppo_camera_namespace,"OLivePhotoVersion",output.oppo_version);
            const int length=get_global_attribute_u64(nodes,oppo_camera_namespace,"VideoLength",output.oppo_video_length);
            const int primary=get_global_attribute_i64(nodes,oppo_camera_namespace,"MotionPhotoPrimaryPresentationTimestampUs",output.primary_cover_us);
            const int edit=get_global_attribute_string(nodes,oppo_camera_namespace,"MotionPhotoEnable",value);
            if(version<0||length<0||primary<0||edit<0){failure=xmp_observation_failure::ambiguous;return false;}
            output.oppo_version_present=version==1;output.oppo_length_present=length==1;output.primary_cover_present=primary==1;
            output.edit_flag_present=edit==1;if(edit==1)output.edit_flag=value;
        }
        if(output.live_claim) {
            const int motion=get_global_attribute_u64(nodes,google_camera_namespace,"MotionPhoto",output.motion_photo);
            const int version=get_global_attribute_u64(nodes,google_camera_namespace,"MotionPhotoVersion",output.motion_version);
            const int cover=get_global_attribute_i64(nodes,google_camera_namespace,"MotionPhotoPresentationTimestampUs",output.cover_us);
            if(motion!=1||version!=1||cover<0){failure=xmp_observation_failure::ambiguous;return false;}
            output.cover_present=cover==1;
        }
        // V2 ignores obsolete V1 fields, including a deliberately stale offset.
        if(output.micro_claim&&!output.live_claim) {
            const int flag=get_global_attribute_u64(nodes,google_camera_namespace,"MicroVideo",output.micro_video);
            const int version=get_global_attribute_u64(nodes,google_camera_namespace,"MicroVideoVersion",output.micro_version);
            const int offset=get_global_attribute_u64(nodes,google_camera_namespace,"MicroVideoOffset",output.micro_offset);
            const int cover=get_global_attribute_i64(nodes,google_camera_namespace,"MicroVideoPresentationTimestampUs",output.micro_cover_us);
            if(flag!=1||version!=1||offset!=1||cover<0){failure=xmp_observation_failure::ambiguous;return false;}
            output.micro_cover_present=cover==1;
        }
        if(output.directory_present) {
            container_directory_info directory;
            if(!find_container_directory(nodes,directory,owner))return false;
            output.sequence_close_offset=nodes[directory.seq_node_index].close_start;
            for(const auto& item:directory.items){
                if(item.malformed_length||item.malformed_padding)return false;
                output.items.push_back({std::string(item.semantic),std::string(item.mime),item.length,item.padding,item.has_length,item.has_padding});
            }
        }
        failure=xmp_observation_failure::none;return true;
    }catch(...){return false;}
}

bool validate_stored_pixel_xmp_direction(std::string_view xml) noexcept {
    if(xml.empty())return true;
    try {
        std::vector<xmp_node> nodes;if(!scan_xmp_tree(xml,nodes,true))return false;
        constexpr std::string_view tiff="http://ns.adobe.com/tiff/1.0/";
        size_t rdf=k_no_parent;unsigned fields=0;
        for(const auto& node:nodes)if(node_is(node,rdf_namespace,"RDF")) {
            if(rdf!=k_no_parent||!(node.parent_index==k_no_parent||(node_is(nodes[node.parent_index],"adobe:ns:meta/","xmpmeta")&&nodes[node.parent_index].parent_index==k_no_parent)))return false;
            rdf=node.node_index;
        }
        if(rdf==k_no_parent)return false;
        const auto primary=[&](const xmp_node& owner) {
            std::string_view about;
            return node_is(owner,rdf_namespace,"Description")&&owner.parent_index==rdf&&
                get_node_property_value_checked(nodes,owner,rdf_namespace,"about",about)==node_property_result::present&&about.empty();
        };
        for(const auto& node:nodes) {
            if(node_is(node,tiff,"Orientation")) {
                if(node.parent_index==k_no_parent||!primary(nodes[node.parent_index]))return false;
                std::string_view value;if(++fields!=1||get_node_property_value_checked(nodes,nodes[node.parent_index],tiff,"Orientation",value)!=node_property_result::present||value!="1")return false;
            }
            for(const auto& attr:node.attributes)if(attr.resolved_uri==tiff&&local_name(attr.name)=="Orientation") {
                std::string_view value;if(!primary(node)||++fields!=1||get_node_property_value_checked(nodes,node,tiff,"Orientation",value)!=node_property_result::present||value!="1")return false;
            }
        }
        return true;
    }catch(...){return false;}
}

bool observe_target_xmp_packets(std::string_view standard,std::string_view extension,std::string_view guid,
    target_xmp_observation& output,xmp_observation_failure& failure) noexcept {
    if(!observe_target_xmp(standard,output,failure))return false;
    if(extension.empty()) {
        if(output.extended_reference_present){failure=xmp_observation_failure::malformed;return false;}
        return true;
    }
    try {
        if(!output.extended_reference_present||output.extended_reference!=guid){failure=xmp_observation_failure::malformed;return false;}
        target_xmp_observation extended;
        if(!observe_target_xmp(extension,extended,failure))return false;
        if(extended.preserved_comment.present) {
            if(output.preserved_comment.present){failure=xmp_observation_failure::ambiguous;return false;}
            output.preserved_comment=extended.preserved_comment;
        }
        if(extended.extended_reference_present){failure=xmp_observation_failure::ambiguous;return false;}
        for(const auto& key:extended.property_inventory)
            if(std::find(output.property_inventory.begin(),output.property_inventory.end(),key)!=output.property_inventory.end()){
                failure=xmp_observation_failure::ambiguous;return false;
            }
        // Target structure is deliberately kept in the unique standard packet.
        // Ordinary Extended metadata is preserved byte-for-byte; split target
        // ownership is never combined by first-match observation.
        if(extended.live_claim||extended.micro_claim||extended.directory_present||extended.foreign_claim||extended.hdr_claim){
            failure=xmp_observation_failure::unsupported;return false;
        }
        output.property_inventory.insert(output.property_inventory.end(),extended.property_inventory.begin(),extended.property_inventory.end());
        failure=xmp_observation_failure::none;return true;
    }catch(...){failure=xmp_observation_failure::malformed;return false;}
}

} // namespace lpb::media
