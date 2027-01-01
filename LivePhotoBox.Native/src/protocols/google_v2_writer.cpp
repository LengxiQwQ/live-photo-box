#include "protocols/google_v2_writer.h"
#include "media/jpeg_observation.h"
#include "media/xmp_observation.h"
#include "media/media_inspector.h"
#include "media/target_primary_observation.h"
#include "media/target_writer.h"
#include "media/jpeg_gainmap_mpf.h"
#include "media/jpeg_mpf_vendor.h"
#include "media/vivo_comment.h"
#include "metadata/jpeg.h"
#include "metadata/target_exif.h"
#include "foundation/portable_internal.h"
#include <cctype>
#include <utility>

namespace lpb::target {
namespace {
constexpr std::string_view camera="http://ns.google.com/photos/1.0/camera/";
constexpr std::string_view rdf_ns="http://www.w3.org/1999/02/22-rdf-syntax-ns#";
constexpr std::string_view container_ns="http://ns.google.com/photos/1.0/container/";
constexpr std::string_view item_ns="http://ns.google.com/photos/1.0/container/item/";

struct xmp_scope_bindings {
 bool has_rdf{};
 bool has_container{};
 bool has_item{};
};

xmp_scope_bindings observe_scope_bindings_at(std::string_view xml,size_t at) {
 struct frame {
  std::vector<std::pair<std::string_view,std::string_view>> bindings;
 };
 std::vector<frame> stack;
 std::vector<std::pair<std::string_view,std::string_view>> matched;
 bool found_exact=false;
 const auto is_name=[](char c) noexcept {
  return std::isalnum(static_cast<unsigned char>(c))!=0||c==':'||c=='_'||c=='-'||c=='.';
 };
 const auto set_binding=[](std::vector<std::pair<std::string_view,std::string_view>>& list,
  std::string_view prefix,std::string_view uri) {
  for(auto& kv:list){if(kv.first==prefix){kv.second=uri;return;}}
  list.emplace_back(prefix,uri);
 };
 size_t p=0;
 while(p<xml.size()&&(p=xml.find('<',p))!=std::string_view::npos) {
  if(p>at)break;
  if(xml.substr(p,4)=="<!--") {
   const size_t e=xml.find("-->",p+4);if(e==std::string_view::npos)break;
   p=e+3;continue;
  }
  if(xml.substr(p,9)=="<![CDATA[") {
   const size_t e=xml.find("]]>",p+9);if(e==std::string_view::npos)break;
   p=e+3;continue;
  }
  if(p+1<xml.size()&&(xml[p+1]=='?'||xml[p+1]=='!')) {
   const size_t e=xml[p+1]=='?'?xml.find("?>",p+2):xml.find('>',p+2);
   if(e==std::string_view::npos)break;
   p=e+(xml[p+1]=='?'?2:1);continue;
  }
  char quote=0;size_t tag_end=std::string_view::npos;
  for(size_t i=p+1;i<xml.size();++i) {
   if(quote){if(xml[i]==quote)quote=0;}
   else if(xml[i]=='\''||xml[i]=='"')quote=xml[i];
   else if(xml[i]=='>'){tag_end=i+1;break;}
  }
  if(tag_end==std::string_view::npos)break;
  if(p+1<xml.size()&&xml[p+1]=='/') {
   if(p==at&&!stack.empty()){matched=stack.back().bindings;found_exact=true;break;}
   if(!stack.empty())stack.pop_back();
   p=tag_end;continue;
  }
  std::vector<std::pair<std::string_view,std::string_view>> bindings=
   stack.empty()?std::vector<std::pair<std::string_view,std::string_view>>{}:stack.back().bindings;
  size_t q=p+1;
  while(q<tag_end&&is_name(xml[q]))++q;
  while(q<tag_end) {
   while(q<tag_end&&(std::isspace(static_cast<unsigned char>(xml[q]))||xml[q]=='/'))++q;
   if(q>=tag_end||xml[q]=='>')break;
   const size_t ns=q;
   while(q<tag_end&&is_name(xml[q]))++q;
   const std::string_view aname=xml.substr(ns,q-ns);
   while(q<tag_end&&std::isspace(static_cast<unsigned char>(xml[q])))++q;
   if(q>=tag_end||xml[q]!='=')break;
   ++q;
   while(q<tag_end&&std::isspace(static_cast<unsigned char>(xml[q])))++q;
   if(q>=tag_end||(xml[q]!='\''&&xml[q]!='"'))break;
   const char aq=xml[q++];
   const size_t vs=q;
   while(q<tag_end&&xml[q]!=aq)++q;
   if(q>=tag_end)break;
   const std::string_view aval=xml.substr(vs,q-vs);
   ++q;
   if(aname.size()>6&&aname.starts_with("xmlns:"))set_binding(bindings,aname.substr(6),aval);
  }
  const bool self_closing=tag_end>=2&&xml[tag_end-2]=='/';
  if(self_closing&&tag_end==at){matched=bindings;found_exact=true;break;}
  if(!self_closing)stack.push_back({std::move(bindings)});
  p=tag_end;
 }
 if(!found_exact&&!stack.empty())matched=stack.back().bindings;
 xmp_scope_bindings out{};
 for(const auto& [pfx,uri]:matched) {
  if(pfx=="rdf"&&uri==rdf_ns)out.has_rdf=true;
  else if(pfx=="Container"&&uri==container_ns)out.has_container=true;
  else if(pfx=="Item"&&uri==item_ns)out.has_item=true;
 }
 return out;
}

std::string property(std::string_view name,std::string_view value,std::string_view ns=camera) {
 return "<lpbc:"+std::string(name)+" xmlns:lpbc=\""+std::string(ns)+"\">"+
  std::string(value)+"</lpbc:"+std::string(name)+">";
}
std::string resource(std::string_view semantic,std::string_view mime,uint64_t length,uint64_t padding=0,
 bool vivo=false,bool motion_padding=false,xmp_scope_bindings scope={}) {
 std::string out="<rdf:li";
 if(!scope.has_rdf)out+=" xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"";
 out+=" rdf:parseType=\"Resource\"><Container:Item";
 if(!scope.has_container)out+=" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\"";
 if(!scope.has_item)out+=" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\"";
 out+=" Item:Mime=\""+std::string(mime)+"\" Item:Semantic=\""+std::string(semantic)+"\"";
 if(!(vivo&&semantic=="Primary"))out+=" Item:Length=\""+std::to_string(length)+"\"";
 if((semantic=="Primary"&&!vivo)||((vivo||motion_padding)&&semantic=="MotionPhoto"))out+=" Item:Padding=\""+std::to_string(padding)+"\"";
 out+="/></rdf:li>";
 return out;
}
}

lpb_result build_google_xmp(std::string_view input,const google_xmp_request& request,std::string& output,std::string* error_out) noexcept {
 output.clear();
 try {
  const bool samsung=request.target==5,vivo=request.target==4,google_v2=request.target==2;
  const auto finish=[&]() {
   std::string packet;lpb::media::xmp_observation_failure failure{};
   if(!lpb::media::serialize_target_camera_attributes(output,request.target,packet,failure)) {if(error_out)*error_out="attribute emission failed: "+std::to_string(static_cast<int>(failure));output.clear();return LPB_RESULT_INVALID_ARGUMENT;}
   output=std::move(packet);return LPB_RESULT_OK;
  };
  if((request.target<1||request.target>4)&&!samsung)return LPB_RESULT_UNSUPPORTED;
  if((request.format!=0&&request.format!=1&&request.format!=3&&!(samsung&&request.format==2))||!request.video_length)return LPB_RESULT_UNSUPPORTED;
  const bool heif=request.format==3||(samsung&&request.format==2);
  if(request.primary_mime!=(heif?"image/heic":"image/jpeg")||
     (heif&&(request.primary_padding!=8&&request.primary_padding!=16)))return LPB_RESULT_UNSUPPORTED;
  if(vivo&&request.format!=0)return LPB_RESULT_UNSUPPORTED;
  if(request.target==1&&heif)return LPB_RESULT_UNSUPPORTED;
  if(request.target==3&&!request.primary_cover_present)return LPB_RESULT_UNSUPPORTED;
  if(request.primary_cover_present&&request.primary_cover_us<0)return LPB_RESULT_INVALID_ARGUMENT;
  bool gainmap=false,original=false;
  for(const auto& item:request.auxiliary_items){
   const bool embedded_samsung_gainmap=samsung&&heif&&item.semantic=="GainMap"&&item.mime=="image/heic"&&item.has_length&&!item.length&&!item.padding;
   if(!embedded_samsung_gainmap&&(!item.has_length||!item.length||item.padding||item.mime!="image/jpeg"))return LPB_RESULT_UNSUPPORTED;
   if(item.semantic=="GainMap"){if(gainmap||original)return LPB_RESULT_UNSUPPORTED;gainmap=true;}
   else if(item.semantic=="Original"){if(original)return LPB_RESULT_UNSUPPORTED;original=true;}
   else return LPB_RESULT_UNSUPPORTED;
  }
  const bool ordinary_mpf=(request.target>=1&&request.target<=5)&&request.auxiliary_items.empty()&&request.primary_padding;
  if(vivo&&(original||(!ordinary_mpf&&request.primary_padding)))return LPB_RESULT_UNSUPPORTED;
  // V1 facts establish known nonnegative cover only; do not import V2's -1 rule.
  if(request.target==1&&!request.cover_present)return LPB_RESULT_UNSUPPORTED;
  if(request.cover_present&&request.cover_us<0)return LPB_RESULT_INVALID_ARGUMENT;
  const bool v1=request.target==1;
  std::string properties;
  if(v1) properties=property("MicroVideo","1")+property("MicroVideoVersion","1")+
   property("MicroVideoOffset",std::to_string(request.video_length))+
   property("MicroVideoPresentationTimestampUs",std::to_string(request.cover_us));
  else properties=property("MotionPhoto","1")+property("MotionPhotoVersion","1")+
   property("MotionPhotoPresentationTimestampUs",std::to_string(request.cover_present?request.cover_us:-1));
  if(request.target==3){
   constexpr std::string_view op="http://ns.oplus.com/photos/1.0/camera/";
   properties+=property("MotionPhotoOwner","oplus",op)+property("OLivePhotoVersion","2",op)+
    property("VideoLength",std::to_string(request.video_length),op)+
    property("MotionPhotoPrimaryPresentationTimestampUs",std::to_string(request.primary_cover_us),op);
  }
  if(vivo)properties+=property("VMotionPhotoVersion","1","http://ns.vivo.com/photos/1.0/camera/");
  // No camera-direct source flag or proprietary media-kit version is invented.
  const std::string_view video_mime=request.format==0||samsung?"video/mp4":"video/quicktime";
  const bool emit_directory=!(v1&&request.auxiliary_items.empty());
  const auto make_video=[&](xmp_scope_bindings scope) {
   return resource("MotionPhoto",video_mime,request.video_length,0,vivo,google_v2,scope);
  };
  const auto make_directory=[&](xmp_scope_bindings scope) -> std::string {
   if(!emit_directory)return {};
   std::string out="<Container:Directory";
   if(!scope.has_container)out+=" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\"";
   if(!scope.has_item)out+=" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\"";
   out+="><rdf:Seq";
   if(!scope.has_rdf)out+=" xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"";
   out+=">";
   const xmp_scope_bindings item_scope{true,true,true};
   out+=resource("Primary",request.primary_mime,0,request.primary_padding,vivo,false,item_scope);
   for(const auto& item:request.auxiliary_items)out+=resource(item.semantic,item.mime,item.length,0,false,false,item_scope);
   if(!v1)out+=make_video(item_scope);
   out+="</rdf:Seq></Container:Directory>";
   return out;
  };
  const auto make_description=[&](xmp_scope_bindings scope) -> std::string {
   std::string out="<rdf:Description";
   if(!scope.has_rdf)out+=" xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"";
   out+=" rdf:about=\"\"";
   xmp_scope_bindings inner=scope;
   inner.has_rdf=true;
   if(emit_directory) {
    if(!scope.has_container){out+=" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\"";inner.has_container=true;}
    if(!scope.has_item){out+=" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\"";inner.has_item=true;}
   }
   out+=">"+properties+make_directory(inner)+"</rdf:Description>";
   return out;
  };
  if(input.empty()) {
   output="<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">"+
    make_description({true,false,false})+"</rdf:RDF></x:xmpmeta>";
   return finish();
  }
  lpb::media::target_xmp_observation observed;lpb::media::xmp_observation_failure why{};
  if(!lpb::media::observe_target_xmp(input,observed,why))
   return why==lpb::media::xmp_observation_failure::unsupported?LPB_RESULT_UNSUPPORTED:LPB_RESULT_INVALID_ARGUMENT;
  const bool strict_hdr = !request.best_effort;
  if(observed.live_claim||observed.micro_claim||observed.foreign_claim||observed.oppo_claim||observed.vivo_claim||
     (strict_hdr&&observed.hdr_claim&&(!(gainmap||heif)||!request.hdr_relationship_validated))) {
   if(error_out)*error_out="claims: live=" + std::to_string(observed.live_claim) + " micro=" + std::to_string(observed.micro_claim) + " foreign=" + std::to_string(observed.foreign_claim) + " hdr=" + std::to_string(observed.hdr_claim) + " gm=" + std::to_string(gainmap) + " val=" + std::to_string(request.hdr_relationship_validated);
   return LPB_RESULT_UNSUPPORTED;
  }
  std::string normalized;
  if(observed.directory_present) {
   if(!lpb::media::normalize_secondary_item_padding(input,normalized,why)||
      !lpb::media::observe_target_xmp(normalized,observed,why))return LPB_RESULT_INVALID_ARGUMENT;
   input=normalized;
  }
  std::string vivo_adjusted;
  if(vivo&&observed.directory_present) {
   if(!lpb::media::rewrite_target_vivo_primary_shape(input,vivo_adjusted,why)||!lpb::media::observe_target_xmp(vivo_adjusted,observed,why))return LPB_RESULT_UNSUPPORTED;
   input=vivo_adjusted;
  }
  std::string adjusted;
  if(observed.directory_present&&observed.items[0].padding!=request.primary_padding){
   if(!lpb::media::rewrite_target_primary_padding(input,request.primary_padding,adjusted,why)||
      !lpb::media::observe_target_xmp(adjusted,observed,why))return LPB_RESULT_INVALID_ARGUMENT;
   input=adjusted;
  }
  if(observed.directory_present) {
   if(observed.items.size()>1+request.auxiliary_items.size()||observed.items[0].semantic!="Primary"||observed.items[0].mime!=request.primary_mime||
      observed.items[0].length||observed.items[0].padding!=request.primary_padding||observed.owner_close_offset==std::string::npos||
      observed.sequence_close_offset==std::string::npos) {
    if(error_out)*error_out="directory_present check failed: items=" + std::to_string(observed.items.size()) + " req=" + std::to_string(request.auxiliary_items.size());
    return LPB_RESULT_UNSUPPORTED;
   }
   for(size_t i=0;i+1<observed.items.size();++i){const auto& have=observed.items[i+1];const auto& want=request.auxiliary_items[i];
    if(have.semantic!=want.semantic||have.mime!=want.mime||!have.has_length||have.length!=want.length||have.has_padding) {
     if(error_out)*error_out="directory item " + std::to_string(i) + " mismatch";
     return LPB_RESULT_UNSUPPORTED;
    }
   }
   if(observed.sequence_close_offset>=observed.owner_close_offset)return LPB_RESULT_INVALID_ARGUMENT;
   const xmp_scope_bindings seq_scope=observe_scope_bindings_at(input,observed.sequence_close_offset);
   output=input;
   output.insert(observed.owner_close_offset,properties);
   std::string missing;for(size_t i=observed.items.size()-1;i<request.auxiliary_items.size();++i){const auto& item=request.auxiliary_items[i];missing+=resource(item.semantic,item.mime,item.length,0,false,false,seq_scope);}
   output.insert(observed.sequence_close_offset,missing+(v1?"":make_video(seq_scope)));
  }else if(!observed.micamera_owner_name.empty()) {
   output=input;
   if(observed.micamera_owner_close_offset!=std::string::npos) {
    const xmp_scope_bindings owner_scope=observe_scope_bindings_at(input,observed.micamera_owner_close_offset);
    output.insert(observed.micamera_owner_close_offset,properties+make_directory(owner_scope));
   } else {
    const auto end=observed.micamera_owner_content_offset;
    if(end<2||end>input.size()||input.substr(end-2,2)!="/>")return LPB_RESULT_INVALID_ARGUMENT;
    const xmp_scope_bindings owner_scope=observe_scope_bindings_at(input,end);
    output.replace(end-2,2,">"+properties+make_directory(owner_scope)+"</"+observed.micamera_owner_name+">");
   }
  }else if(observed.rdf_close_offset!=std::string::npos){
   const xmp_scope_bindings rdf_scope=observe_scope_bindings_at(input,observed.rdf_close_offset);
   output=input;output.insert(observed.rdf_close_offset,make_description(rdf_scope));
  }
  else {
   if(observed.rdf_content_offset<2||observed.rdf_content_offset>input.size()||observed.rdf_name.empty()||
      input.substr(observed.rdf_content_offset-2,2)!="/>")return LPB_RESULT_INVALID_ARGUMENT;
   const xmp_scope_bindings rdf_scope=observe_scope_bindings_at(input,observed.rdf_content_offset);
   output=input;
   output.replace(observed.rdf_content_offset-2,2,">"+make_description(rdf_scope)+"</"+observed.rdf_name+">");
  }
  return finish();
 }catch(...){output.clear();return LPB_RESULT_INTERNAL_ERROR;}
}

lpb_result build_google_primary(lpb_context* context,std::span<const uint8_t> input,
 const google_xmp_request& request,std::vector<uint8_t>& output,lpb::media::user_comment_mapping* mapping) noexcept {
 output.clear();
 if(mapping)*mapping={};
 try {
  lpb::memory_random_access memory{input};lpb::media::jpeg_observation jpeg;
  lpb::media::jpeg_observation_failure failure{};uint64_t bad=0;
  if(!lpb::media::observe_jpeg(memory.view(),jpeg,failure,bad,{true,true,true,true})) {
   set_error(context, "observe_jpeg failed on primary");
   return failure==lpb::media::jpeg_observation_failure::unsupported?LPB_RESULT_UNSUPPORTED:LPB_RESULT_INVALID_ARGUMENT;
  }
  if(request.format==3||jpeg.metadata_after_scan) {
   set_error(context, "format==3 or metadata_after_scan");
   return LPB_RESULT_UNSUPPORTED;
  }
  uint64_t expected=jpeg.eoi_end;
  if(request.primary_padding>input.size()-expected) {
   set_error(context, ("primary_padding (" + std::to_string(request.primary_padding) + ") > remaining (" + std::to_string(input.size()-expected) + ")").c_str());
   return LPB_RESULT_INVALID_ARGUMENT;
  }
  expected+=request.primary_padding;
  for(const auto& item:request.auxiliary_items){
   if(item.mime!="image/jpeg"||!item.length||item.length>input.size()-expected) {
    set_error(context, ("aux item invalid: mime=" + item.mime + " len=" + std::to_string(item.length) + " rem=" + std::to_string(input.size()-expected)).c_str());
    return LPB_RESULT_INVALID_ARGUMENT;
   }
   if(item.semantic=="Original") {
    std::string original_error;
    if(!lpb::media::observe_original_jpeg_asset(input.subspan(static_cast<size_t>(expected),static_cast<size_t>(item.length)),original_error)) {
     set_error(context,original_error.c_str());return LPB_RESULT_INVALID_ARGUMENT;
    }
    expected+=item.length;continue;
   }
   lpb::memory_random_access asset{input.subspan(static_cast<size_t>(expected),static_cast<size_t>(item.length))};
   lpb::media::jpeg_observation aux;uint64_t aux_bad{};
   if(!lpb::media::observe_jpeg(asset.view(),aux,failure,aux_bad,{true,true,true,true,true})||aux.mpf_index||aux.metadata_after_scan||
      !lpb::media::valid_mpf_owned_secondary(input.subspan(static_cast<size_t>(expected),static_cast<size_t>(item.length)))) {
    set_error(context, "aux item observe_jpeg or valid_jpeg_media_range failed");
    return LPB_RESULT_INVALID_ARGUMENT;
   }
   lpb::media::target_xmp_observation aux_xml;lpb::media::xmp_observation_failure aux_why{};
   if(!aux.xmp.empty()&&(!lpb::media::observe_target_xmp_packets(aux.xmp,aux.extended_xmp,aux.extended_guid,aux_xml,aux_why)||
       aux_xml.live_claim||aux_xml.micro_claim||aux_xml.foreign_claim||aux_xml.directory_present)) {
    set_error(context, "aux item foreign claim or directory present");
    return LPB_RESULT_UNSUPPORTED;
   }
   expected+=item.length;
  }
  if(expected!=input.size()) {
   set_error(context, ("[Stage] expected (" + std::to_string(expected) + ") != input.size (" + std::to_string(input.size()) + ")").c_str());
   return LPB_RESULT_INVALID_ARGUMENT;
  }
  lpb::media::target_xmp_observation logical;
  if(!jpeg.xmp.empty()) {
   lpb::media::xmp_observation_failure why{};
   if(!lpb::media::observe_target_xmp_packets(jpeg.xmp,jpeg.extended_xmp,jpeg.extended_guid,logical,why))
    return why==lpb::media::xmp_observation_failure::unsupported?LPB_RESULT_UNSUPPORTED:LPB_RESULT_INVALID_ARGUMENT;
  }
  lpb::media::jpeg_gainmap_mpf::jpeg_info mpf;
  bool ordinary_mpf=false;
  std::vector<uint8_t> ordinary_mpf_region;
  if(jpeg.mpf_index){
   lpb::media::mpf_vendor_primary vendor;std::string ownership_error;
   ordinary_mpf=(request.target>=1&&request.target<=5)&&request.auxiliary_items.empty()&&
    request.primary_padding==input.size()-jpeg.eoi_end&&request.primary_padding&&
    lpb::media::observe_cross_target_mpf_primary(input,vendor,ownership_error);
   if(ordinary_mpf)ordinary_mpf_region.assign(input.begin()+static_cast<ptrdiff_t>(jpeg.eoi_end),input.end());
   if(!lpb::media::jpeg_gainmap_mpf::parse_jpeg(input,mpf)||
      mpf.mpf.image_count!=(ordinary_mpf?2:request.auxiliary_items.size()+1)) {
    set_error(context, ("[Stage] mpf count mismatch: count=" + std::to_string(mpf.mpf.image_count) + " exp=" + std::to_string(ordinary_mpf?2:request.auxiliary_items.size()+1)).c_str());
    return LPB_RESULT_UNSUPPORTED;
   }
   // The approved singleton self-entry has no external image relationship.
   // Its redundant historical size may be stale (RELEASE-004); the complete
   // bounded JPEG, exact EOF and strict singleton identity authorize reflow.
   // Multi-image indexes retain strict original range/size validation.
   const bool singleton=lpb::media::jpeg_gainmap_mpf::singleton_primary(mpf)&&
    request.auxiliary_items.empty()&&!request.primary_padding&&jpeg.eoi_end==input.size();
   if(!singleton&&mpf.mpf.entries[0].size!=jpeg.eoi_end) {
    set_error(context, ("[Stage] mpf[0].size (" + std::to_string(mpf.mpf.entries[0].size) + ") != eoi_end (" + std::to_string(jpeg.eoi_end) + ")").c_str());
    return LPB_RESULT_UNSUPPORTED;
   }
   uint64_t offset=jpeg.eoi_end+request.primary_padding;
   for(size_t i=1;!ordinary_mpf&&i<mpf.mpf.image_count;++i){const auto& entry=mpf.mpf.entries[i];
    if(entry.absolute_offset!=offset||entry.size!=request.auxiliary_items[i-1].length||
       entry.dependent_image_1>mpf.mpf.image_count||entry.dependent_image_2>mpf.mpf.image_count){
     set_error(context, ("[Stage] MPF entry mismatch: abs=" + std::to_string(entry.absolute_offset) + " exp=" + std::to_string(offset) + " sz=" + std::to_string(entry.size) + " expSz=" + std::to_string(request.auxiliary_items[i-1].length)).c_str());
     return LPB_RESULT_INVALID_ARGUMENT;
    }

    offset+=entry.size;
   }
  }
  std::string xml;
  std::string rebased;
  std::string_view packet=jpeg.xmp;
  if(packet.find("XMPMeta")!=std::string_view::npos){
   const uint64_t base_append = request.video_length + (request.target == 5 ? 24ULL : 0ULL);
   if (base_append > static_cast<uint64_t>(INT64_MAX)) {
    set_error(context, "[Stage] rebase_micamera_offsets overflow");
    return LPB_RESULT_UNSUPPORTED;
   }
   const int64_t base_i64 = static_cast<int64_t>(base_append);
   if ((request.micamera_offset_adjustment > 0 && base_i64 > INT64_MAX - request.micamera_offset_adjustment) ||
       (request.micamera_offset_adjustment < 0 && base_i64 < INT64_MIN - request.micamera_offset_adjustment)) {
    set_error(context, "[Stage] rebase_micamera_offsets overflow");
    return LPB_RESULT_UNSUPPORTED;
   }
   if(!lpb::media::rebase_micamera_offsets_delta(packet, base_i64 + request.micamera_offset_adjustment, rebased)) {
    set_error(context, "[Stage] rebase_micamera_offsets failed");
    return LPB_RESULT_UNSUPPORTED;
   }
   packet=rebased;
  }
  if(request.target==4&&(!ordinary_mpf&&request.primary_padding||std::any_of(request.auxiliary_items.begin(),request.auxiliary_items.end(),[](const auto& a){return a.semantic!="GainMap";}))) {
   set_error(context,"Vivo directory cannot represent preserved primary-padding or non-GainMap assets.");return LPB_RESULT_UNSUPPORTED;
  }
  std::string xmp_err;
  const auto merged=build_google_xmp(packet,request,xml,&xmp_err);
  if(merged!=LPB_RESULT_OK) {
   set_error(context, ("[Stage] build_google_xmp failed (" + std::to_string(merged) + "): " + xmp_err).c_str());
   return merged;
  }
  std::vector<uint8_t> commented;
  lpb::media::user_comment_mapping mapped;
  std::span<const uint8_t> marker;
  constexpr char vivo_marker[]="multi-frame: 1;\nispap:1;\nmodule: photo;";
  constexpr char oppo_marker[]="ASCII\0\0\0oplus_10485792";
  bool compatible=false;
  if(request.target==4||request.target==3) {
   marker=request.target==4?std::span<const uint8_t>(reinterpret_cast<const uint8_t*>(vivo_marker),sizeof(vivo_marker)):
    std::span<const uint8_t>(reinterpret_cast<const uint8_t*>(oppo_marker),sizeof(oppo_marker)-1);
   if(jpeg.exif.has_user_comment) {
    std::map<std::string,std::string> fields;
    const bool vivo_bound=lpb::media::observe_raw_camera_comment(jpeg.exif.user_comment,fields)&&
     fields["multi-frame"]=="1"&&fields["ispap"]=="1"&&fields["module"]=="photo";
    constexpr char observed_oppo[]="ASCII\0\0\0oplus_8388640";
    constexpr char observed_edited[]="oplus_27263008\0";
    const auto equal=[&](const char* raw,size_t count){return jpeg.exif.user_comment.size()==count&&
        std::memcmp(jpeg.exif.user_comment.data(),raw,count)==0;};
    const bool oppo_bound=equal(oppo_marker,sizeof(oppo_marker)-1)||equal(observed_oppo,sizeof(observed_oppo)-1)||equal(observed_edited,sizeof(observed_edited)-1);
    compatible=request.target==4?vivo_bound:oppo_bound;
    if(!compatible) {
     if(logical.preserved_comment.present||lpb::media::observe_target_neutral_exif(jpeg.exif_payload)!=LPB_RESULT_OK) {
      set_error(context, "[Stage] logical.preserved_comment or observe_target_neutral_exif failed");
      return LPB_RESULT_UNSUPPORTED;
     }
     mapped.original=lpb::media::comment_tuple(jpeg.exif.user_comment_type,jpeg.exif.user_comment_count,jpeg.exif.user_comment);
     mapped.destination="xmp:{urn:livephotobox:preserved-exif:1}ExifUserComment";
     mapped.input_compared=true;
     const auto field=[](std::string_view key,const std::string& value){return "<p:"+std::string(key)+">"+value+"</p:"+std::string(key)+">";};
     const auto& original=mapped.original;
     const std::string record="<r:Description xmlns:r=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\" r:about=\"\"><p:ExifUserComment xmlns:p=\""+
      std::string(lpb::media::preserved_exif_namespace)+"\" r:parseType=\"Resource\">"+
      field("schemaVersion","1")+field("owner","ExifIFD")+field("tag","37510")+
      field("tiffType",std::to_string(original.tiff_type))+field("count",std::to_string(original.count))+
      field("byteLength",std::to_string(original.raw.size()))+
      field("rawSha256",lpb::media::upper_hex(original.sha256.data(),original.sha256.size()))+
      field("rawHex",lpb::media::upper_hex(original.raw.data(),original.raw.size()))+"</p:ExifUserComment></r:Description>";
     lpb::media::target_xmp_observation generated;lpb::media::xmp_observation_failure why{};
     if(!lpb::media::observe_target_xmp(xml,generated,why)||generated.rdf_close_offset==std::string::npos)return LPB_RESULT_INVALID_ARGUMENT;
     xml.insert(generated.rdf_close_offset,record);
     if(!lpb::media::observe_target_xmp_packets(xml,jpeg.extended_xmp,jpeg.extended_guid,generated,why)||generated.preserved_comment!=original)return LPB_RESULT_INVALID_ARGUMENT;
     lpb::crypto::sha256_buffer(reinterpret_cast<const uint8_t*>(xml.data()),xml.size(),mapped.destination_packet_sha256.data());
     mapped.scope=lpb::media::user_comment_mapping::verification_scope::formal_input_tuple_to_unique_output_xmp_record;
    }
   }
  }
  if(xml.size()>65535-2-sizeof("http://ns.adobe.com/xap/1.0/"))return LPB_RESULT_UNSUPPORTED;
  std::string error;
  auto result=lpb::metadata::replace_standard_jpeg_xmp_unchecked(input,
   std::span<const uint8_t>(reinterpret_cast<const uint8_t*>(xml.data()),xml.size()),output,error);
  if(result!=LPB_RESULT_OK)set_error(context,error.c_str());
  if(result==LPB_RESULT_OK&&!marker.empty()&&!compatible) {
   const bool written=mapped.input_compared?
    lpb::metadata::map_target_user_comment(output,marker,mapped.original,commented,failure):
    lpb::metadata::add_target_user_comment(output,marker,commented,failure);
   if(!written){output.clear();return failure==lpb::media::jpeg_observation_failure::unsupported?LPB_RESULT_UNSUPPORTED:LPB_RESULT_INVALID_ARGUMENT;}
   output=std::move(commented);
   lpb::memory_random_access candidate{output};lpb::media::jpeg_observation final;
   lpb::media::target_xmp_observation final_xml;lpb::media::xmp_observation_failure why{};
   if(!lpb::media::observe_jpeg(candidate.view(),final,failure,bad,{true,true,true,true})||
      final.exif.user_comment!=std::vector<uint8_t>(marker.begin(),marker.end())||
      !lpb::media::observe_target_xmp_packets(final.xmp,final.extended_xmp,final.extended_guid,final_xml,why)||
      (mapped.input_compared&&final_xml.preserved_comment!=mapped.original)) {output.clear();return LPB_RESULT_INVALID_ARGUMENT;}
   if(mapped.input_compared){
    std::array<uint8_t,32> final_packet_hash{};
    lpb::crypto::sha256_buffer(reinterpret_cast<const uint8_t*>(final.xmp.data()),final.xmp.size(),final_packet_hash.data());
    if(final_packet_hash!=mapped.destination_packet_sha256){output.clear();return LPB_RESULT_INVALID_ARGUMENT;}
    mapped.mapped=true;mapped.output_compared=true;
   }
  }
  if(result==LPB_RESULT_OK&&jpeg.mpf_index) {
   lpb::media::jpeg_gainmap_mpf::jpeg_info changed;
   if(!lpb::media::jpeg_gainmap_mpf::parse_jpeg(output,changed)||changed.mpf.image_count!=mpf.mpf.image_count||changed.eoi_end>UINT32_MAX){
    output.clear();return LPB_RESULT_INVALID_ARGUMENT;
   }
   auto& after=changed.mpf;const auto& before=mpf.mpf;
   lpb::media::jpeg_gainmap_mpf::write_u32(output,after.entries[0].size_field_offset,static_cast<uint32_t>(changed.eoi_end),after.little_endian);
   for(size_t i=0;i<before.image_count;++i){const auto& old=before.entries[i];const auto& current=after.entries[i];
    if(old.attributes!=current.attributes||old.dependent_image_1!=current.dependent_image_1||old.dependent_image_2!=current.dependent_image_2){output.clear();return LPB_RESULT_INVALID_ARGUMENT;}
    if(!i)continue;
    const uint64_t relative_to_eoi=old.absolute_offset-jpeg.eoi_end;
    const uint64_t location=changed.eoi_end+relative_to_eoi;
    if(location<after.tiff_header_offset||location-after.tiff_header_offset>UINT32_MAX||location>output.size()||old.size>output.size()-location){output.clear();return LPB_RESULT_UNSUPPORTED;}
    lpb::media::jpeg_gainmap_mpf::write_u32(output,current.offset_field_offset,static_cast<uint32_t>(location-after.tiff_header_offset),after.little_endian);
   }
   if(ordinary_mpf) {
    lpb::media::mpf_vendor_primary vendor;std::string ownership_error;
    if(!lpb::media::observe_cross_target_mpf_primary(output,vendor,ownership_error)||
       output.size()-vendor.image_end!=ordinary_mpf_region.size()||ordinary_mpf_region.size()!=request.primary_padding||
       !std::equal(ordinary_mpf_region.begin(),ordinary_mpf_region.end(),output.begin()+static_cast<ptrdiff_t>(vendor.image_end))) {
     output.clear();set_error(context,"MPF secondary image or ordinary camera suffix changed during target serialization.");return LPB_RESULT_INVALID_ARGUMENT;
    }
   }
  }
  if(result==LPB_RESULT_OK&&mapping)*mapping=std::move(mapped);
  return result;
 }catch(...){output.clear();set_error(context,"Google primary serialization failed.");return LPB_RESULT_INTERNAL_ERROR;}
}
lpb_result build_google_v2_primary(lpb_context* context,std::span<const uint8_t> input,uint64_t video_length,
 uint32_t format,bool cover_present,int64_t cover,std::vector<uint8_t>& output,uint32_t target) noexcept {
 google_xmp_request request;request.target=target;request.format=format;request.video_length=video_length;
 request.cover_present=cover_present;request.cover_us=cover;
 return build_google_primary(context,input,request,output);
}
}
