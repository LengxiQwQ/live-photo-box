#include "media/vivo_modern_inventory.h"
#include "media/empty_audio_placeholder.h"
#include "media/vivo_comment.h"
#include <iostream>
#include <stdexcept>

namespace {
using bytes=std::vector<uint8_t>;
void need(bool value,const char* message){if(!value)throw std::runtime_error(message);}
void put(bytes& b,uint32_t n){for(int i=3;i>=0;--i)b.push_back(uint8_t(n>>(8*i)));}
void append(bytes& b,const bytes& more){b.insert(b.end(),more.begin(),more.end());}
bytes atom(const char* type,bytes body={}){bytes out;put(out,uint32_t(body.size()+8));out.insert(out.end(),type,type+4);append(out,body);return out;}
bytes text(std::string_view value){return {value.begin(),value.end()};}
bytes mixed(std::string_view json,std::string_view id="pair"){
 bytes b=text("vivoMediaExtInfovivo");append(b,text(json));put(b,uint32_t(json.size()));append(b,text("cameralbum!"));put(b,uint32_t(19+id.size()));append(b,text(id));
 append(b,{255,255,255,255,0x1b,0x2a,0x39,0x48,0x57,0x66,0x75,0x84,0x93,0xa2,0xb3});return atom("uuid",b);
}
bytes track(uint32_t id,bool sound,bool empty=true,bool unknown=false){
 bytes tkhd(84);tkhd[3]=3;tkhd[12]=uint8_t(id>>24);tkhd[13]=uint8_t(id>>16);tkhd[14]=uint8_t(id>>8);tkhd[15]=uint8_t(id);
 bytes mdhd(24);mdhd[14]=0xbb;mdhd[15]=0x80;
 bytes handler(24);const auto name=sound?"soun":"vide";std::copy_n(name,4,handler.begin()+8);
 bytes smhd(8);bytes ref(4);put(ref,1);bytes url(4);url[3]=1;append(ref,atom("url ",url));
 bytes minf=atom("smhd",smhd);append(minf,atom("dinf",atom("dref",ref)));append(minf,atom("stbl",empty?bytes{}:atom("stsd",bytes(8))));
 bytes media=atom("mdhd",mdhd);append(media,atom("hdlr",handler));append(media,atom("minf",minf));
 bytes body=atom("tkhd",tkhd);append(body,atom("mdia",media));if(unknown)append(body,atom("trgr",bytes(4)));return atom("trak",body);
}
bool observed(const bytes& b){lpb::media::vivo_modern_inventory facts;return lpb::media::observe_vivo_modern(b,facts);}
}
int main(){try {
 using namespace lpb::media;
 const auto source=mixed(R"({"com.android.camera.imageTime":41,"com.android.camera.livePhoto.firstFrame":12345,"com.android.camera.xdr.meta":[1, 2,-3],"keep":"a\u0062","com.android.camera.livephoto":"pair"})");
 vivo_modern_inventory original;need(observe_vivo_modern(source,original)&&original.binding,"source mixed owner");
 bytes neutral;need(rebuild_vivo_neutral_movie(source,original,neutral),"field-level rebuild");vivo_modern_inventory cleaned;need(observe_vivo_modern(neutral,cleaned)&&!cleaned.binding,"no binding remains");
 need(cleaned.members.size()==2&&cleaned.members[0].key=="com.android.camera.xdr.meta"&&cleaned.members[1].value=="ab","ordinary semantics preserved");
 const auto raw=std::string(neutral.begin(),neutral.end());need(raw.find(R"("keep":"a\u0062")")!=std::string::npos&&raw.find("[1, 2,-3]")!=std::string::npos,"ordinary raw value spans retained");
 auto duplicate=source;append(duplicate,source);need(!observed(duplicate),"duplicate UUID owner");
 for(const auto json:{R"({"com.android.camera.livephoto":"pair","com.android.camera.livephoto":"pair"})",R"({"com.android.camera.livephoto":"pair","com.android.camera.imageTime":-1})",R"({"com.android.camera.livephoto":"pair","com.android.camera.imageTime":18446744073709551616})",R"({"child":{"com.android.camera.livephoto":"pair"}})",R"({"com.android.camera.livephoto":"pair","bad":"\ud800"})"})need(!observed(mixed(json)),"malformed/duplicate/shadow JSON");
 need(!observed(mixed(R"({"com.android.camera.livephoto":"pair"})","other")),"footer JSON pairing mismatch");
 for(size_t i=source.size()-15;i<source.size();++i){auto invalid=source;invalid[i]^=1;need(!observed(invalid),"binary footer identity");}
 auto bad_length=source;bad_length[original.json_end+3]^=1;need(!observed(bad_length),"JSON length rejected");
 auto suffix=source;append(suffix,atom("free"));need(observed(suffix),"read-only model sees nonfinal owner");need(!rebuild_vivo_neutral_movie(suffix,original,neutral),"nonfinal rewrite cannot move media offsets");
 bytes movie=atom("mvhd");append(movie,track(1,false,false));append(movie,track(2,true));const auto empty=atom("moov",movie);empty_audio_placeholder placeholder;need(observe_empty_audio_placeholder(empty,placeholder)&&placeholder.found&&placeholder.track_id==2,"empty audio strict proof");
 auto repaired=empty;std::memcpy(repaired.data()+placeholder.begin+4,"free",4);empty_audio_placeholder after;need(observe_empty_audio_placeholder(repaired,after)&&!after.found,"same-length free no audio role");size_t changed=0;for(size_t i=0;i<empty.size();++i)if(empty[i]!=repaired[i])++changed;need(changed==3&&empty.size()==repaired.size(),"trak-to-free has three differing type bytes");for(size_t i=0;i<empty.size();++i)if(i<placeholder.begin+4||i>=placeholder.begin+8)need(empty[i]==repaired[i],"all non-type bytes retained");
 bytes unknown_movie=atom("mvhd");append(unknown_movie,track(1,false,false,true));append(unknown_movie,track(2,true));need(!observe_empty_audio_placeholder(atom("moov",unknown_movie),after),"unknown track relationships reject repair");
 bytes nonempty_movie=atom("mvhd");append(nonempty_movie,track(2,true,false));need(observe_empty_audio_placeholder(atom("moov",nonempty_movie),after)&&!after.found,"nonempty audio not repaired");
 bytes reference;put(reference,2);bytes first=track(1,false,false);bytes body(first.begin()+8,first.end());append(body,atom("tref",atom("chap",reference)));bytes with_ref=atom("mvhd");append(with_ref,atom("trak",body));append(with_ref,track(2,true));need(!observe_empty_audio_placeholder(atom("moov",with_ref),after),"incoming reference prevents placeholder repair");
 append(body,atom("tref",atom("chap",reference)));bytes duplicate_ref=atom("mvhd");append(duplicate_ref,atom("trak",body));append(duplicate_ref,track(2,true));need(!observe_empty_audio_placeholder(atom("moov",duplicate_ref),after),"duplicate tref cannot look absent");
 auto zero_clock=empty;constexpr std::string_view mdhd_name="mdhd";auto at_clock=std::find_end(zero_clock.begin(),zero_clock.end(),mdhd_name.begin(),mdhd_name.end());need(at_clock!=zero_clock.end(),"fixture mdhd");size_t clock_pos=size_t(at_clock-zero_clock.begin());std::fill_n(zero_clock.begin()+clock_pos+16,4,uint8_t{0});need(!observe_empty_audio_placeholder(zero_clock,after),"invalid surviving clock cannot authorize repair");
 std::map<std::string,std::string> fields;const char marker[]="multi-frame: 1;\nispap:1;\nmodule: photo;";
 need(observe_raw_camera_comment({reinterpret_cast<const uint8_t*>(marker),sizeof(marker)},fields)&&fields.size()==3,"raw marker syntax");
 auto wrong=text(std::string_view(marker,sizeof(marker)));wrong.insert(wrong.begin(),{'A','S','C','I','I',0,0,0});need(!observe_raw_camera_comment(wrong,fields),"standard ASCII prefix is not raw camera comment");

 // 5 live keys parsing, nested shadowing rejection, and neutral cleaning (including newCoverTime & bestTime).
 {
  const auto edited=mixed(
   R"({"com.android.camera.imageTime":39,"com.android.camera.livePhoto.firstFrame":272893684320,"com.vivo.gallery.livePhoto.newCoverTime":2999,"com.vivo.gallery.livePhoto.bestTime":900,"com.android.camera.takenmodel":"vivo X500 Pro","version":2203,"com.android.camera.livephoto":"motionphoto00010001000000000"})",
   "motionphoto00010001000000000");
  vivo_modern_inventory inv;
  need(observe_vivo_modern(edited,inv)&&inv.found&&inv.binding,"edited vivo X500 Pro UUID");
  need(inv.has_livephoto_key&&inv.pairing=="motionphoto00010001000000000","edited livephoto pairing");
  need(inv.has_image_time&&inv.image_time==39,"edited imageTime");
  need(inv.has_first_frame&&inv.first_frame==272893684320ULL,"edited firstFrame");
  need(inv.has_new_cover_time&&inv.new_cover_time_ms==2999,"edited newCoverTime");
  need(inv.has_best_time&&inv.best_time_ms==900,"edited bestTime");
  bytes cleaned_edited;
  need(rebuild_vivo_neutral_movie(edited,inv,cleaned_edited),"clean all 5 live keys");
  vivo_modern_inventory after_edit;
  need(observe_vivo_modern(cleaned_edited,after_edit)&&after_edit.found&&!after_edit.binding&&!after_edit.compatibility,"neutral keeps ordinary box");
  need(!after_edit.has_livephoto_key&&!after_edit.has_image_time&&!after_edit.has_first_frame&&!after_edit.has_new_cover_time&&!after_edit.has_best_time,"all 5 live keys stripped");
  need(after_edit.members.size()==2,"takenmodel and version preserved");
  // Nested shadowing of newCoverTime and bestTime must be rejected, as well as negative/non-integer values.
  for(const auto bad_json:{
   R"({"child":{"com.vivo.gallery.livePhoto.newCoverTime":0},"com.android.camera.livephoto":"pair"})",
   R"({"child":{"com.vivo.gallery.livePhoto.bestTime":900},"com.android.camera.livephoto":"pair"})",
   R"({"com.vivo.gallery.livePhoto.newCoverTime":-1,"com.android.camera.livephoto":"pair"})",
   R"({"com.vivo.gallery.livePhoto.newCoverTime":"0","com.android.camera.livephoto":"pair"})",
   R"({"com.vivo.gallery.livePhoto.bestTime":1.5,"com.android.camera.livephoto":"pair"})"})
   need(!observed(mixed(bad_json)),"nested/malformed newCoverTime/bestTime rejected");
 }

 // Target box builder: cover_present=true/false, ordinary JSON preservation without duplicate version, and synthetic-only neutral cleanup.
 {
  bytes target_with_cover;
  need(build_vivo_modern_target_box({},nullptr,true,36,target_with_cover),"build target box with cover");
  vivo_modern_inventory obs;
  need(observe_vivo_modern(target_with_cover,obs)&&obs.found&&obs.binding&&obs.has_livephoto_key&&
       obs.pairing==vivo_json_detail::compatibility_id&&obs.has_image_time&&obs.image_time==36&&
       !obs.has_new_cover_time&&!obs.has_best_time&&!obs.has_first_frame,"observe target box with cover");
  bytes neutral_from_synth;
  need(rebuild_vivo_neutral_movie(target_with_cover,obs,neutral_from_synth)&&neutral_from_synth.empty(),"synthetic-only target box omitted on neutral clean");

  bytes target_no_cover;
  need(build_vivo_modern_target_box({},nullptr,false,0,target_no_cover),"build target box without cover");
  need(observe_vivo_modern(target_no_cover,obs)&&obs.found&&obs.binding&&obs.has_livephoto_key&&
       obs.pairing==vivo_json_detail::compatibility_id&&!obs.has_image_time,"observe target box without cover");

  const auto ordinary_src=mixed(R"({"com.android.camera.takenmodel":"vivo X500 Pro","version":2203,"com.android.camera.livephoto":"pair"})");
  vivo_modern_inventory orig_inv,neut_inv;
  bytes neut_box;
  need(observe_vivo_modern(ordinary_src,orig_inv)&&rebuild_vivo_neutral_movie(ordinary_src,orig_inv,neut_box),"prepare neutral box");
  need(observe_vivo_modern(neut_box,neut_inv)&&neut_inv.found&&!neut_inv.binding&&!neut_inv.compatibility,"neutral ordinary box");
  bytes target_with_ordinary;
  need(build_vivo_modern_target_box(neut_box,&neut_inv,true,74,target_with_ordinary),"build target preserving ordinary JSON");
  need(observe_vivo_modern(target_with_ordinary,obs)&&obs.found&&obs.binding&&obs.has_image_time&&obs.image_time==74,"observe target with ordinary JSON");
  const std::string target_str(target_with_ordinary.begin(),target_with_ordinary.end());
  need(target_str.find(R"("com.android.camera.takenmodel":"vivo X500 Pro")")!=std::string::npos,"ordinary takenmodel preserved");
  const size_t first_ver=target_str.find(R"("version":)");
  need(first_ver!=std::string::npos&&target_str.find(R"("version":)",first_ver+1)==std::string::npos,"no duplicate version key");
  need(target_str.find(R"("version":2202)")!=std::string::npos,"target version 2202 written");
 }

 // Ordinary vivo JPEG trailer parser (EStream + vivo JSON + cameralbum!, and JSON-only, plus negative corruption cases).
 {
  auto make_trailer=[&](const bytes& prefix,std::string_view json){
   bytes g=prefix;
   append(g,text("vivo"));append(g,text(json));
   put(g,uint32_t(json.size()));append(g,text("cameralbum!"));
   return g;
  };
  const std::string ok_json=R"({"com.android.camera.takenmodel":"vivo X500 Pro","version":2202})";
  need(observe_vivo_ordinary_jpeg_trailer(make_trailer({},ok_json)),"valid JSON-only vivo trailer");
  need(!observe_vivo_ordinary_jpeg_trailer(make_trailer({},R"({"com.android.camera.livephoto":"id"})")),"reject livephoto key in ordinary JPEG trailer");
  need(!observe_vivo_ordinary_jpeg_trailer(make_trailer({},R"({"com.vivo.gallery.livePhoto.newCoverTime":0})")),"reject newCoverTime in ordinary JPEG trailer");
  need(!observe_vivo_ordinary_jpeg_trailer(make_trailer({},R"({"child":{"com.android.camera.imageTime":1}})")),"reject nested live key in ordinary JPEG trailer");
  auto trailing_extra=make_trailer({},ok_json);trailing_extra.push_back(0);
  need(!observe_vivo_ordinary_jpeg_trailer(trailing_extra),"reject trailing bytes after cameralbum!");

  auto make_estream=[&](const std::vector<std::pair<uint8_t,bytes>>& streams){
   bytes pre,tbl;
   for(size_t i=0;i<streams.size();++i) {
    append(pre,text("streamdata"));append(pre,streams[i].second);
    append(tbl,text("streaminfo"));
    tbl.push_back(0);tbl.push_back(0x0b);tbl.push_back(0x10);tbl.push_back(uint8_t(i+1));
    tbl.push_back(streams[i].first);
    put(tbl,uint32_t(streams[i].second.size()));
   }
   append(pre,tbl);append(pre,text("streamcount"));
   pre.push_back(uint8_t(streams.size()>>8));pre.push_back(uint8_t(streams.size()&0xff));
   return pre;
  };
  const bytes valid_est=make_estream({{uint8_t{10},text("hello")},{uint8_t{1},{0xff,0xd8,0xff,0xd9}},{uint8_t{6},{1,2,3,4,5,6}}});
  need(observe_vivo_ordinary_jpeg_trailer(make_trailer(valid_est,ok_json)),"valid EStream + JSON trailer");
  bytes bad_prefix=text("X");append(bad_prefix,valid_est);
  need(!observe_vivo_ordinary_jpeg_trailer(make_trailer(bad_prefix,ok_json)),"reject unexplained leading byte before EStream");
  bytes bad_mid=valid_est;bad_mid[0]='X';
  need(!observe_vivo_ordinary_jpeg_trailer(make_trailer(bad_mid,ok_json)),"reject corrupted streamdata marker");
  bytes bad_si=valid_est;bad_si[bad_si.size()-13-19]='X';
  need(!observe_vivo_ordinary_jpeg_trailer(make_trailer(bad_si,ok_json)),"reject corrupted streaminfo marker");
  bytes bad_cnt=valid_est;bad_cnt.back()=uint8_t(bad_cnt.back()+1);
  need(!observe_vivo_ordinary_jpeg_trailer(make_trailer(bad_cnt,ok_json)),"reject wrong streamcount");
  bytes zero_cnt=text("streamcount");zero_cnt.push_back(0);zero_cnt.push_back(0);
  need(!observe_vivo_ordinary_jpeg_trailer(make_trailer(zero_cnt,ok_json)),"reject zero streamcount");

  // P0-2: real Gallery-edited X500 Pro JPEG-MP4 gap contains com.vivo.gallery.* edit/path keys
  // (without live keys) and MUST remain accepted on intake.
  const std::string gallery_gap_json=
   R"({"com.vivo.gallery.photo.original.image.path":"\/storage\/emulated\/0\/vivoMediaData\/.hide\/Gallery\/photo\/IMG_1.jpg",)"
   R"("com.vivo.gallery.editedSourceInfo":"{\"livephoto_edit\":\"livephoto_edit\/cover\"}",)"
   R"("com.vivo.gallery.photo.base.image.path":"\/storage\/emulated\/0\/vivoMediaData\/.hide\/Gallery\/photo\/IMG_2_reverse.jpg",)"
   R"("com.vivo.gallery.photo.base.video.path":"\/storage\/emulated\/0\/vivoMediaData\/.hide\/Gallery\/photo\/live_temp_1.mp4",)"
   R"("com.vivo.gallery.photo.original.orientation":0,"version":2203,)"
   R"("com.vivo.gallery.editSource":"\u56fe\u7247\u7f16\u8f91","com.vivo.gallery.editedFBtn":"livephoto_edit",)"
   R"("com.android.camera.joint.refocus":0})";
  need(observe_vivo_ordinary_jpeg_trailer(make_trailer({},gallery_gap_json)),"gallery edit/path keys accepted in JPEG-MP4 gap");
 }

 // P0-2: Strip ALL com.vivo.gallery.* edit history & private Android paths from Neutral MP4,
 // omit bare {"version":2203} synthetic-only shell, and defensively skip gallery keys in target box builder.
 {
  const std::string edited_id="motionphoto00010001000000000";
  const auto real_like=mixed(
   R"({"com.android.camera.camerafacing":"0","com.android.camera.imageTime":39,)"
   R"("com.vivo.gallery.photo.base.video.path":"\/storage\/emulated\/0\/vivoMediaData\/.hide\/Gallery\/photo\/live_temp.mp4",)"
   R"("com.android.camera.livePhoto.firstFrame":272893684320,)"
   R"("com.vivo.gallery.photo.original.orientation":0,"version":2203,)"
   R"("com.vivo.gallery.editSource":"\u56fe\u7247\u7f16\u8f91","com.vivo.gallery.editedFBtn":"livephoto_edit",)"
   R"("com.android.camera.joint.refocus":0,)"
   R"("com.vivo.gallery.photo.original.image.path":"\/storage\/emulated\/0\/vivoMediaData\/.hide\/Gallery\/photo\/IMG_orig.jpg",)"
   R"("com.android.camera.takenmodel":"vivo X500 Pro",)"
   R"("com.vivo.gallery.editedSourceInfo":"{\"livephoto_edit\":\"livephoto_edit\/cover\"}",)"
   R"("com.vivo.gallery.photo.base.image.path":"\/storage\/emulated\/0\/vivoMediaData\/.hide\/Gallery\/photo\/IMG_base.jpg",)"
   R"("com.vivo.gallery.livePhoto.bestTime":900,"com.android.camera.livephoto":"motionphoto00010001000000000",)"
   R"("com.vivo.gallery.livePhoto.newCoverTime":2999})",
   edited_id);
  vivo_modern_inventory inv;
  need(observe_vivo_modern(real_like,inv)&&inv.found&&inv.binding&&inv.has_gallery_edit_key,"observe X500 gallery edit keys");
  bytes cleaned_gallery;
  need(rebuild_vivo_neutral_movie(real_like,inv,cleaned_gallery),"rebuild strips live + gallery edit keys");
  vivo_modern_inventory after_gallery;
  need(observe_vivo_modern(cleaned_gallery,after_gallery)&&after_gallery.found&&!after_gallery.binding&&!after_gallery.compatibility&&!after_gallery.has_gallery_edit_key,"neutral has no live or gallery edit keys");
  const std::string cleaned_str(cleaned_gallery.begin(),cleaned_gallery.end());
  need(cleaned_str.find("com.vivo.gallery.")==std::string::npos,"no com.vivo.gallery.* key remains in neutral MP4");
  need(cleaned_str.find("storage") == std::string::npos,"no private Android storage path remains in neutral MP4");
  need(cleaned_str.find(R"("com.android.camera.takenmodel":"vivo X500 Pro")")!=std::string::npos,"ordinary camera keys preserved");
  need(after_gallery.members.size()==4,"camerafacing, version, joint.refocus, takenmodel preserved");

  // Bare {"version":2203} shell after stripping live + gallery keys on edited pairing ID must omit UUID box completely.
  const auto bare_edited=mixed(
   R"({"com.android.camera.imageTime":39,"com.vivo.gallery.editSource":"edit","com.vivo.gallery.photo.base.video.path":"/storage/x.mp4","version":2203,"com.android.camera.livephoto":"motionphoto00010001000000000"})",
   edited_id);
  vivo_modern_inventory bare_inv;
  need(observe_vivo_modern(bare_edited,bare_inv)&&bare_inv.found&&bare_inv.binding&&bare_inv.has_gallery_edit_key,"observe bare edited UUID");
  bytes bare_neutral;
  need(rebuild_vivo_neutral_movie(bare_edited,bare_inv,bare_neutral)&&bare_neutral.empty(),"bare version:2203 shell omitted cleanly");

  // Compatibility-only UUID with leaked gallery edit key must also strip gallery key rather than copying raw JSON.
  const auto compat_gallery=mixed(
   R"({"com.android.camera.takenmodel":"vivo X500 Pro","com.vivo.gallery.editSource":"edit"})",
   vivo_json_detail::compatibility_id);
  vivo_modern_inventory compat_inv;
  need(observe_vivo_modern(compat_gallery,compat_inv)&&compat_inv.found&&compat_inv.compatibility&&compat_inv.has_gallery_edit_key,"observe compat gallery UUID");
  bytes compat_neutral;
  need(rebuild_vivo_neutral_movie(compat_gallery,compat_inv,compat_neutral),"rebuild compat gallery UUID");
  vivo_modern_inventory compat_after;
  need(observe_vivo_modern(compat_neutral,compat_after)&&compat_after.found&&!compat_after.compatibility&&!compat_after.has_gallery_edit_key,"compat neutral stripped gallery key");
  need(compat_after.members.size()==1&&compat_after.members[0].key=="com.android.camera.takenmodel","compat neutral kept takenmodel");

  // build_vivo_modern_target_box defensively skips com.vivo.gallery.* keys even if present in ordinary_inventory.
  const auto raw_ordinary_with_gallery=mixed(
   R"({"com.android.camera.takenmodel":"vivo X500 Pro","com.vivo.gallery.editSource":"edit","com.vivo.gallery.photo.base.image.path":"/storage/a.jpg","version":2203})",
   "");
  vivo_modern_inventory dirty_inv;
  need(observe_vivo_modern(raw_ordinary_with_gallery,dirty_inv)&&dirty_inv.found&&!dirty_inv.binding&&!dirty_inv.compatibility&&dirty_inv.has_gallery_edit_key,"dirty ordinary fixture");
  bytes target_clean;
  need(build_vivo_modern_target_box(raw_ordinary_with_gallery,&dirty_inv,true,36,target_clean),"target builder defensively skips gallery keys");
  vivo_modern_inventory target_obs;
  need(observe_vivo_modern(target_clean,target_obs)&&target_obs.found&&target_obs.binding&&!target_obs.has_gallery_edit_key,"target UUID has zero gallery keys");
  const std::string target_clean_str(target_clean.begin(),target_clean.end());
  need(target_clean_str.find("com.vivo.gallery.")==std::string::npos,"no com.vivo.gallery.* in target UUID");
  need(target_clean_str.find(R"("com.android.camera.takenmodel":"vivo X500 Pro")")!=std::string::npos,"takenmodel kept in target UUID");
 }
 std::cout<<"P9R7 modern mixed-owner/placeholder/comment/trailer structural cases PASS\n";return 0;
}catch(const std::exception& e){std::cerr<<e.what()<<'\n';return 1;}}
