#pragma once
#include "containers/isobmff.h"
#include <span>
#include <string>
#include <string_view>
#include <vector>
#include <set>
#include <array>
#include <algorithm>
#include <cstring>

namespace lpb::media {
struct vivo_json_member { std::string key,value;size_t begin{},end{},value_begin{};bool string_value{}; };
struct vivo_modern_inventory {
 size_t box_begin{},box_end{},json_begin{},json_end{},album{},record{};
 std::vector<vivo_json_member> members;
 std::string pairing;
 bool binding{},compatibility{},found{};
 bool has_livephoto_key{};
 bool has_image_time{};
 uint64_t image_time{};
 bool has_new_cover_time{};
 uint64_t new_cover_time_ms{};
 bool has_best_time{};
 uint64_t best_time_ms{};
 bool has_first_frame{};
 uint64_t first_frame{};
 bool has_gallery_edit_key{};
};
namespace vivo_json_detail {
inline constexpr std::string_view compatibility_id="motionphoto00010000000000000";
inline constexpr std::array<uint8_t,15> tail{255,255,255,255,0x1b,0x2a,0x39,0x48,0x57,0x66,0x75,0x84,0x93,0xa2,0xb3};
inline constexpr size_t max_box_size=1024*1024;
inline uint32_t be32(const uint8_t* p){return (uint32_t(p[0])<<24)|(uint32_t(p[1])<<16)|(uint32_t(p[2])<<8)|p[3];}
inline void put_be32(std::vector<uint8_t>& bytes,uint32_t value) {
 for(int shift=24;shift>=0;shift-=8)bytes.push_back(static_cast<uint8_t>(value>>shift));
}
inline bool live_key(std::string_view key){
 return key=="com.android.camera.livephoto"||
        key=="com.android.camera.imageTime"||
        key=="com.android.camera.livePhoto.firstFrame"||
        key=="com.vivo.gallery.livePhoto.newCoverTime"||
        key=="com.vivo.gallery.livePhoto.bestTime";
}
inline bool gallery_edit_key(std::string_view key){
 return key.starts_with("com.vivo.gallery.");
}
struct parser {
 std::span<const uint8_t> b;size_t p{},limit{};unsigned depth{};std::vector<vivo_json_member> root;bool saw_nested_gallery_edit_key{};
 void ws(){while(p<limit&&(b[p]==' '||b[p]=='\n'||b[p]=='\r'||b[p]=='\t'))++p;}
 bool take(uint8_t c){ws();if(p==limit||b[p]!=c)return false;++p;return true;}
 static void utf8(std::string& out,uint32_t n){
  if(n<0x80)out.push_back(char(n));else if(n<0x800){out.push_back(char(0xc0|(n>>6)));out.push_back(char(0x80|(n&63)));}
  else if(n<0x10000){out.push_back(char(0xe0|(n>>12)));out.push_back(char(0x80|((n>>6)&63)));out.push_back(char(0x80|(n&63)));}
  else {out.push_back(char(0xf0|(n>>18)));out.push_back(char(0x80|((n>>12)&63)));out.push_back(char(0x80|((n>>6)&63)));out.push_back(char(0x80|(n&63)));}
 }
 bool hex(uint32_t& n){n=0;for(unsigned i=0;i<4;++i){if(p==limit)return false;const uint8_t c=b[p++];const int v=c>='0'&&c<='9'?c-'0':c>='a'&&c<='f'?c-'a'+10:c>='A'&&c<='F'?c-'A'+10:-1;if(v<0)return false;n=(n<<4)|v;}return true;}
 bool string(std::string& out){
  out.clear();if(!take('"'))return false;
  while(p<limit){const uint8_t c=b[p++];if(c=='"')return true;if(c<0x20)return false;
   if(c=='\\'){
    if(p==limit)return false;const uint8_t e=b[p++];
    if(e=='"'||e=='\\'||e=='/')out.push_back(char(e));
    else if(e=='b'||e=='f'||e=='n'||e=='r'||e=='t')out.push_back(e=='b'?'\b':e=='f'?'\f':e=='n'?'\n':e=='r'?'\r':'\t');
    else if(e=='u'){uint32_t n;if(!hex(n))return false;if(n>=0xd800&&n<=0xdbff){if(limit-p<6||b[p++]!='\\'||b[p++]!='u')return false;uint32_t low;if(!hex(low)||low<0xdc00||low>0xdfff)return false;n=0x10000+((n-0xd800)<<10)+(low-0xdc00);}else if(n>=0xdc00&&n<=0xdfff)return false;utf8(out,n);}
    else return false;
   }else if(c<0x80)out.push_back(char(c));
   else {unsigned n=c>=0xc2&&c<=0xdf?1:c>=0xe0&&c<=0xef?2:c>=0xf0&&c<=0xf4?3:0;if(!n||n>limit-p)return false;uint32_t scalar=c&((1u<<(6-n))-1);for(unsigned i=0;i<n;++i){const auto v=b[p++];if((v&0xc0)!=0x80)return false;scalar=(scalar<<6)|(v&63);}if((n==1&&scalar<0x80)||(n==2&&scalar<0x800)||(n==3&&scalar<0x10000)||scalar>0x10ffff||(scalar>=0xd800&&scalar<=0xdfff))return false;utf8(out,scalar);}
  }return false;
 }
 bool value(std::string* text=nullptr,bool* is_string=nullptr){
  ws();if(p==limit||depth>=32)return false;
  if(b[p]=='"'){std::string v;if(!string(v))return false;if(text)*text=std::move(v);if(is_string)*is_string=true;return true;}
  if(b[p]=='{')return object(false);
  if(b[p]=='['){++p;++depth;ws();if(p<limit&&b[p]==']'){++p;--depth;return true;}for(;;){if(!value())return false;ws();if(p==limit)return false;if(b[p++]==']'){--depth;return true;}if(b[p-1]!=',')return false;}}
  for(std::string_view literal:{"true","false","null"})if(limit-p>=literal.size()&&!std::memcmp(b.data()+p,literal.data(),literal.size())){p+=literal.size();return true;}
  const size_t start=p;if(b[p]=='-')++p;if(p==limit)return false;
  if(b[p]=='0')++p;else {if(b[p]<'1'||b[p]>'9')return false;while(p<limit&&b[p]>='0'&&b[p]<='9')++p;}
  if(p<limit&&b[p]=='.'){++p;const auto a=p;while(p<limit&&b[p]>='0'&&b[p]<='9')++p;if(p==a)return false;}
  if(p<limit&&(b[p]=='e'||b[p]=='E')){++p;if(p<limit&&(b[p]=='+'||b[p]=='-'))++p;const auto a=p;while(p<limit&&b[p]>='0'&&b[p]<='9')++p;if(p==a)return false;}
  return p>start;
 }
 bool object(bool capture){
  if(!take('{')||depth>=32)return false;++depth;std::set<std::string> names;ws();if(p<limit&&b[p]=='}'){++p;--depth;return true;}
  for(;;){ws();vivo_json_member member;member.begin=p;if(!string(member.key)||!names.insert(member.key).second||!take(':'))return false;
   if(!capture){
    if(live_key(member.key))return false;
    if(gallery_edit_key(member.key))saw_nested_gallery_edit_key=true;
   }
   ws();member.value_begin=p;if(!value(&member.value,&member.string_value))return false;member.end=p;if(capture)root.push_back(std::move(member));ws();if(p==limit)return false;if(b[p++]=='}'){--depth;return true;}if(b[p-1]!=',')return false;}
 }
};
}
// Observes only legal top-level UUID ownership, never arbitrary string hits.
inline bool observe_vivo_modern(std::span<const uint8_t> movie,vivo_modern_inventory& out) {
 out={};
 for(size_t p=0;p<movie.size();) {
  isobmff_box_header h{};if(!try_read_box_header(movie.data(),p,movie.size(),h)||h.extends_to_end)return false;
  if(!std::memcmp(movie.data()+p+4,"uuid",4)&&h.size>=h.header_size+16&&
     !std::memcmp(movie.data()+p+h.header_size,"vivoMediaExtInfo",16)) {
   if(out.found||h.size>vivo_json_detail::max_box_size)return false;out.found=true;out.box_begin=p;out.box_end=p+h.size;
   const size_t prefix=p+h.header_size+16;if(out.box_end-prefix<4||std::memcmp(movie.data()+prefix,"vivo",4))return false;
   out.json_begin=prefix+4;vivo_json_detail::parser json{movie,out.json_begin,out.box_end};if(!json.object(true))return false;out.json_end=json.p;out.members=std::move(json.root);out.has_gallery_edit_key=json.saw_nested_gallery_edit_key;
   const size_t count=out.json_end-out.json_begin;if(out.box_end-out.json_end<4+11+19||vivo_json_detail::be32(movie.data()+out.json_end)!=count)return false;
   out.album=out.json_end+4;if(std::memcmp(movie.data()+out.album,"cameralbum!",11))return false;out.record=out.album+11;
   const uint32_t record=vivo_json_detail::be32(movie.data()+out.record);if(record<19||record!=out.box_end-out.record)return false;
   const size_t id_size=record-19;const auto id=movie.subspan(out.record+4,id_size);
   const auto& tail=vivo_json_detail::tail;
   if(!std::equal(tail.begin(),tail.end(),movie.begin()+static_cast<ptrdiff_t>(out.box_end-tail.size())))return false;
   bool pair=false;
   for(const auto& m:out.members){
    if(vivo_json_detail::gallery_edit_key(m.key))out.has_gallery_edit_key=true;
    if(vivo_json_detail::live_key(m.key)){
    out.binding=true;
    if(m.key=="com.android.camera.livephoto"){
     if(!m.string_value||m.value.empty()||m.value.size()>127)return false;
     out.pairing=m.value;out.has_livephoto_key=true;pair=true;
    } else {
     if(m.string_value||m.value_begin==m.end)return false;uint64_t value=0;
     for(size_t i=m.value_begin;i<m.end;++i){const auto c=movie[i];if(c<'0'||c>'9'||value>(UINT64_MAX-(c-'0'))/10)return false;value=value*10+c-'0';}
     if(m.key=="com.android.camera.imageTime"){out.has_image_time=true;out.image_time=value;}
     else if(m.key=="com.vivo.gallery.livePhoto.newCoverTime"){out.has_new_cover_time=true;out.new_cover_time_ms=value;}
     else if(m.key=="com.vivo.gallery.livePhoto.bestTime"){out.has_best_time=true;out.best_time_ms=value;}
     else if(m.key=="com.android.camera.livePhoto.firstFrame"){out.has_first_frame=true;out.first_frame=value;}
    }
   }}
   if(out.binding&&(!pair||id.size()!=out.pairing.size()||!std::equal(id.begin(),id.end(),out.pairing.begin())))return false;
   // Issue #11 uses a fixed album record without a JSON pairing key.
   // It identifies the single-file envelope, never a legacy companion file.
   if(!out.binding&&id_size) {
    const auto expected=vivo_json_detail::compatibility_id;
    if(id.size()!=expected.size()||!std::equal(id.begin(),id.end(),expected.begin()))return false;
    out.compatibility=true;
   }
  }
  p+=h.size;
 }
 return true;
}
inline bool build_vivo_compatibility_box(std::span<const uint8_t> json,std::vector<uint8_t>& bytes) {
 using namespace vivo_json_detail;
 constexpr std::string_view prefix="uuidvivoMediaExtInfovivo",album="cameralbum!";
 constexpr size_t overhead=4+prefix.size()+4+album.size()+4+compatibility_id.size()+tail.size();
 if(json.size()>max_box_size-overhead)return false;
 bytes.clear();
 put_be32(bytes,static_cast<uint32_t>(overhead+json.size()));
 bytes.insert(bytes.end(),prefix.begin(),prefix.end());
 bytes.insert(bytes.end(),json.begin(),json.end());
 put_be32(bytes,static_cast<uint32_t>(json.size()));
 bytes.insert(bytes.end(),album.begin(),album.end());
 put_be32(bytes,static_cast<uint32_t>(4+compatibility_id.size()+tail.size()));
 bytes.insert(bytes.end(),compatibility_id.begin(),compatibility_id.end());
 bytes.insert(bytes.end(),tail.begin(),tail.end());
 return true;
}
inline bool build_vivo_modern_target_box(std::span<const uint8_t> ordinary_box_bytes,
 const vivo_modern_inventory* ordinary_inventory,bool cover_present,uint32_t cover_frame,std::vector<uint8_t>& bytes) {
 using namespace vivo_json_detail;
 bytes.clear();
 std::string json="{\"com.android.camera.livephoto\":\"";
 json.append(compatibility_id);
 json.push_back('"');
 if(cover_present) {
  json.append(",\"com.android.camera.imageTime\":");
  json.append(std::to_string(cover_frame));
 }
 json.append(",\"version\":2202");
 if(ordinary_inventory) {
  if(!ordinary_inventory->found||ordinary_inventory->binding||ordinary_inventory->compatibility)return false;
  for(const auto& m:ordinary_inventory->members) {
   if(m.key=="version"||live_key(m.key)||gallery_edit_key(m.key))continue;
   if(m.begin>=m.end||m.end>ordinary_box_bytes.size())return false;
   json.push_back(',');
   json.append(reinterpret_cast<const char*>(ordinary_box_bytes.data()+m.begin),m.end-m.begin);
  }
 }
 json.push_back('}');
 const std::span<const uint8_t> json_span(reinterpret_cast<const uint8_t*>(json.data()),json.size());
 if(!build_vivo_compatibility_box(json_span,bytes))return false;
 vivo_modern_inventory checked;
 if(!observe_vivo_modern(bytes,checked)||!checked.found||!checked.binding||!checked.has_livephoto_key||
    checked.pairing!=compatibility_id||checked.has_image_time!=cover_present||
    (cover_present&&checked.image_time!=cover_frame)||
    checked.has_new_cover_time||checked.has_best_time||checked.has_first_frame||checked.has_gallery_edit_key) {
  bytes.clear();
  return false;
 }
 return true;
}
inline bool rebuild_vivo_neutral_movie(std::span<const uint8_t> movie,const vivo_modern_inventory& facts,std::vector<uint8_t>& output) {
 output.clear();vivo_modern_inventory actual;
 if(!facts.found||facts.box_end!=movie.size()||!observe_vivo_modern(movie,actual)||!actual.found||
    (!actual.binding&&!actual.compatibility&&!actual.has_gallery_edit_key)||actual.box_begin!=facts.box_begin||actual.box_end!=facts.box_end)return false;
 std::vector<const vivo_json_member*> kept;
 for(const auto& m:actual.members)if(!vivo_json_detail::live_key(m.key)&&!vivo_json_detail::gallery_edit_key(m.key))kept.push_back(&m);
 const bool synthetic_only=kept.empty()||
  (kept.size()==1&&kept[0]->key=="version"&&
   (actual.compatibility||actual.pairing==vivo_json_detail::compatibility_id||actual.pairing=="motionphoto00010001000000000"));
 if(synthetic_only) {
  output.assign(movie.begin(),movie.begin()+static_cast<ptrdiff_t>(actual.box_begin));
  vivo_modern_inventory checked;
  return observe_vivo_modern(output,checked)&&!checked.found;
 }
 std::vector<uint8_t> replacement(movie.begin()+static_cast<ptrdiff_t>(facts.box_begin),movie.begin()+static_cast<ptrdiff_t>(facts.json_begin));
 if(actual.compatibility&&kept.size()==actual.members.size()) {
  replacement.insert(replacement.end(),movie.begin()+static_cast<ptrdiff_t>(actual.json_begin),movie.begin()+static_cast<ptrdiff_t>(actual.json_end));
 } else {
  replacement.push_back('{');bool first=true;
  for(const auto* m:kept){if(!first)replacement.push_back(',');first=false;replacement.insert(replacement.end(),movie.begin()+static_cast<ptrdiff_t>(m->begin),movie.begin()+static_cast<ptrdiff_t>(m->end));}
  replacement.push_back('}');
 }
 const size_t length=replacement.size()-(facts.json_begin-facts.box_begin);
 vivo_json_detail::put_be32(replacement,static_cast<uint32_t>(length));
 replacement.insert(replacement.end(),movie.begin()+static_cast<ptrdiff_t>(facts.album),movie.begin()+static_cast<ptrdiff_t>(facts.album+11));
 vivo_json_detail::put_be32(replacement,19);
 replacement.insert(replacement.end(),movie.begin()+static_cast<ptrdiff_t>(facts.box_end-vivo_json_detail::tail.size()),movie.begin()+static_cast<ptrdiff_t>(facts.box_end));
 // Source variants with an extended UUID header require a separately modelled rewrite.
 if(vivo_json_detail::be32(movie.data()+facts.box_begin)==1||replacement.size()>UINT32_MAX)return false;
 for(size_t i=0;i<4;++i)replacement[i]=uint8_t(replacement.size()>>(8*(3-i)));
 output.insert(output.end(),movie.begin(),movie.begin()+static_cast<ptrdiff_t>(facts.box_begin));
 output.insert(output.end(),replacement.begin(),replacement.end());
 output.insert(output.end(),movie.begin()+static_cast<ptrdiff_t>(facts.box_end),movie.end());
 vivo_modern_inventory checked;return observe_vivo_modern(output,checked)&&checked.found&&!checked.binding&&!checked.compatibility&&!checked.has_gallery_edit_key;
}
// Validates one complete ordinary vivo JPEG trailer between primary EOI and MP4/GainMap:
//   [optional self-partitioning EStream] + "vivo" + ordinary JSON object + BE32(json_len) + "cameralbum!"
// Rejects any live_key (root or nested) and any unexplained bytes.
inline bool observe_vivo_ordinary_jpeg_trailer(std::span<const uint8_t> gap) {
 constexpr std::string_view album="cameralbum!",streamcount="streamcount",streaminfo="streaminfo",streamdata="streamdata";
 if(gap.size()<4+2+4+album.size())return false;
 const size_t album_pos=gap.size()-album.size();
 if(std::memcmp(gap.data()+album_pos,album.data(),album.size())!=0)return false;
 const uint32_t json_len=vivo_json_detail::be32(gap.data()+album_pos-4);
 if(json_len<2||json_len>album_pos-8)return false;
 const size_t json_end=album_pos-4;
 const size_t json_begin=json_end-json_len;
 const size_t vivo_begin=json_begin-4;
 if(std::memcmp(gap.data()+vivo_begin,"vivo",4)!=0)return false;
 vivo_json_detail::parser json{gap,json_begin,json_end};
 if(!json.object(true)||json.p!=json_end)return false;
 for(const auto& m:json.root)if(vivo_json_detail::live_key(m.key))return false;
 const auto prefix=gap.subspan(0,vivo_begin);
 if(prefix.empty())return true;
 if(prefix.size()<streamcount.size()+2)return false;
 const size_t count_pos=prefix.size()-streamcount.size()-2;
 if(std::memcmp(prefix.data()+count_pos,streamcount.data(),streamcount.size())!=0)return false;
 const uint16_t count=static_cast<uint16_t>((static_cast<uint16_t>(prefix[prefix.size()-2])<<8)|prefix[prefix.size()-1]);
 if(count==0)return false;
 const size_t table_bytes=static_cast<size_t>(count)*19;
 if(count_pos<table_bytes)return false;
 const size_t table_start=count_pos-table_bytes;
 size_t cursor=0;
 for(uint16_t i=0;i<count;++i) {
  const uint8_t* entry=prefix.data()+table_start+static_cast<size_t>(i)*19;
  if(std::memcmp(entry,streaminfo.data(),streaminfo.size())!=0)return false;
  const uint32_t payload_len=vivo_json_detail::be32(entry+15);
  if(cursor>table_start||table_start-cursor<streamdata.size())return false;
  if(std::memcmp(prefix.data()+cursor,streamdata.data(),streamdata.size())!=0)return false;
  if(payload_len>table_start-cursor-streamdata.size())return false;
  cursor+=streamdata.size()+payload_len;
 }
 return cursor==table_start;
}
}
