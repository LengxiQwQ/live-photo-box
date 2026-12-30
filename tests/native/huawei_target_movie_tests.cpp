#include "protocols/huawei_target.h"
#include "media/huawei_conformance.h"
#include <filesystem>
#include <fstream>
#include <iostream>
#include <stdexcept>
#include <algorithm>
#include <cstring>
namespace {
void require(bool value,const char* why){if(!value)throw std::runtime_error(why);}
std::vector<uint8_t> load(const std::filesystem::path& p){std::ifstream f(p,std::ios::binary);require(bool(f),"fixture missing");return {std::istreambuf_iterator<char>(f),{}};}
struct planned {
 const lpb::random_access_reader& source;const lpb::target::huawei_movie_plan& plan;
 static bool read(void* p,uint64_t at,std::span<uint8_t> bytes) noexcept {const auto& s=*static_cast<planned*>(p);return s.plan.read(s.source,at,bytes);}
 lpb::random_access_reader view(){return {plan.output_length,this,read};}
};
void envelope_cases() {
 const std::vector<uint8_t> prefix{0,0,0,20,'f','t','y','p','h','e','i','c',0,0,0,0,'m','i','f','1',
     0,0,0,12,'m','d','a','t',1,2,3,4};
 const std::vector<uint8_t> movie{0,0,0,16,'f','t','y','p','m','p','4','2',0,0,0,0};
 auto valid=prefix;const uint32_t size=static_cast<uint32_t>(movie.size()+68);
 valid.insert(valid.end(),{static_cast<uint8_t>(size>>24),static_cast<uint8_t>(size>>16),static_cast<uint8_t>(size>>8),static_cast<uint8_t>(size),'f','r','e','e'});
 valid.insert(valid.end(),movie.begin(),movie.end());valid.insert(valid.end(),60,' ');
 const auto observe=[&](const std::vector<uint8_t>& input,uint64_t offset,uint64_t length,uint64_t& primary) {
  lpb::memory_random_access memory{input};return lpb::media::observe_huawei_heif_motion_envelope(memory.view(),offset,length,primary);
 };
 uint64_t primary=999;const uint64_t offset=prefix.size()+8;
 require(observe(valid,offset,movie.size(),primary)&&primary==prefix.size(),"explicit HEIF wrapper independently bounds static prefix and movie+footer");
 for(unsigned i=0;i<7;++i) {
  auto broken=valid;auto at=offset;auto length=static_cast<uint64_t>(movie.size());
  if(i==0)std::fill_n(broken.begin()+static_cast<ptrdiff_t>(prefix.size()),4,uint8_t{0});
  if(i==1)--broken[prefix.size()+3];
  if(i==2)broken[prefix.size()+4]='m';
  if(i==3)++at;
  if(i==4)++length;
  if(i==5)broken.push_back(0);
  if(i==6){std::fill_n(broken.begin()+static_cast<ptrdiff_t>(prefix.size()),4,uint8_t{0});broken[prefix.size()+3]=1;}
  primary=999;require(!observe(broken,at,length,primary)&&primary==0,"bad/implicit/nonfree wrapper cannot authorize an image boundary");
 }
 auto legacy=prefix;legacy.insert(legacy.end(),movie.begin(),movie.end());legacy.insert(legacy.end(),60,' ');
 require(!observe(legacy,prefix.size(),movie.size(),primary),"legacy raw append supplies no new wrapper authority");
 const auto observe_direct=[&](const std::vector<uint8_t>& input,uint64_t off,uint64_t length,uint64_t& prim) {
  lpb::memory_random_access memory{input};return lpb::media::observe_huawei_heif_direct_motion_layout(memory.view(),off,length,prim);
 };
 primary=999;
 require(observe_direct(legacy,prefix.size(),movie.size(),primary)&&primary==prefix.size(),"direct [HEIC][MP4][60B] Huawei layout validates cleanly");
 primary=999;
 require(!observe_direct(valid,offset,movie.size(),primary)&&primary==0,"synthetic free envelope is rejected by direct Huawei HEIC layout validator");
 auto implicit_box=legacy;
 std::fill_n(implicit_box.begin()+20,4,uint8_t{0});
 primary=999;
 require(!observe_direct(implicit_box,prefix.size(),movie.size(),primary)&&primary==0,"implicit size-0 HEIF box is rejected by direct Huawei HEIC layout validator");
}
// Independently rearrange the fixture and patch its original table entries.
// No Writer output or relocation helper constructs these input layouts.
std::vector<uint8_t> layout(const std::vector<uint8_t>& input,bool front,bool split) {
 lpb::memory_random_access memory{input};lpb::media::target_video_observation facts;lpb::media::target_video_diagnostic why;
 require(lpb::media::observe_target_video(memory.view(),true,facts,why),"layout fixture observation");
 auto movie=std::find_if(facts.media.top_level_boxes.begin(),facts.media.top_level_boxes.end(),[](const auto& b){return !std::memcmp(b.type,"moov",4);});
 require(movie!=facts.media.top_level_boxes.end(),"fixture moov");
 auto moov=facts.media.moov_bytes;std::vector<uint8_t> output;size_t moov_at=0;
 struct mapping {uint64_t first,last,new_first;};std::vector<mapping> mappings;
 const auto raw=[&](uint64_t first,uint64_t last){output.insert(output.end(),input.begin()+static_cast<ptrdiff_t>(first),input.begin()+static_cast<ptrdiff_t>(last));};
 const auto number=[&](uint32_t v){for(unsigned i=0;i<4;++i)output.push_back(static_cast<uint8_t>(v>>((3-i)*8)));};
 const auto put_movie=[&](){moov_at=output.size();output.insert(output.end(),moov.begin(),moov.end());};
 for(const auto& b:facts.media.top_level_boxes) {
  if(!std::memcmp(b.type,"moov",4))continue;
  if(!std::memcmp(b.type,"mdat",4)&&split) {
   const uint64_t first=b.offset+b.header_size,last=b.offset+b.size;uint64_t cut=0;
   for(const auto& table:facts.media.sample_tables)for(const auto& chunk:table.chunks) {
    const uint64_t possible=chunk.offset+chunk.size;if(possible<=first||possible>=last)continue;
    bool crossed=false;for(const auto& t:facts.media.sample_tables)for(const auto& c:t.chunks)
     if(c.offset<possible&&c.offset+c.size>possible)crossed=true;
    if(!crossed&&!cut)cut=possible;
   }
   require(cut>first&&cut<last,"independent multi-mdat cut");
   for(const auto range:{std::pair{first,cut},std::pair{cut,last}}) {
    number(static_cast<uint32_t>(range.second-range.first+8));output.insert(output.end(),{'m','d','a','t'});
    mappings.push_back({range.first,range.second,output.size()});raw(range.first,range.second);
   }
  }else {
   if(!std::memcmp(b.type,"mdat",4))mappings.push_back({b.offset+b.header_size,b.offset+b.size,output.size()+b.header_size});
   raw(b.offset,b.offset+b.size);
  }
  if(front&&!std::memcmp(b.type,"ftyp",4))put_movie();
 }
 if(!front)put_movie();
 // A complete, ordinary trailing UUID must remain inside the copied movie.
 number(27);output.insert(output.end(),{'u','u','i','d'});output.insert(output.end(),16,0);output.insert(output.end(),{1,2,3});
 for(const auto& table:facts.media.sample_tables)for(size_t i=0;i<table.chunks.size();++i) {
  const auto& chunk=table.chunks[i];const mapping* owner=nullptr;
  for(const auto& m:mappings)if(chunk.offset>=m.first&&chunk.offset+chunk.size<=m.last) {require(!owner,"layout unique owner");owner=&m;}
  require(owner!=nullptr,"layout chunk mapping");const uint64_t value=owner->new_first+chunk.offset-owner->first;
  const auto at=moov_at+table.chunk_offsets_entries_start+i*table.chunk_offset_width;
  for(size_t j=0;j<table.chunk_offset_width;++j)output[at+j]=static_cast<uint8_t>(value>>((table.chunk_offset_width-1-j)*8));
 }
 return output;
}
std::vector<uint8_t> wrap_box(const char type[4], const std::vector<uint8_t>& body) {
 std::vector<uint8_t> out(8);
 const uint32_t sz = static_cast<uint32_t>(body.size() + 8);
 for (unsigned i = 0; i < 4; ++i) out[i] = static_cast<uint8_t>(sz >> ((3 - i) * 8));
 std::memcpy(out.data() + 4, type, 4);
 out.insert(out.end(), body.begin(), body.end());
 return out;
}
std::vector<uint8_t> make_qt_nonfullbox_itunes_meta() {
 std::vector<uint8_t> hdlr(25, 0);
 std::memcpy(hdlr.data() + 8, "mdirappl", 8);
 std::vector<uint8_t> data_body(8, 0);
 data_body[3] = 1; // UTF-8
 data_body.insert(data_body.end(), { 't', 'e', 's', 't' });
 std::vector<uint8_t> item = wrap_box("\xA9too", wrap_box("data", data_body));
 std::vector<uint8_t> body = wrap_box("hdlr", hdlr);
 auto ilst = wrap_box("ilst", item);
 body.insert(body.end(), ilst.begin(), ilst.end());
 // QuickTime non-FullBox meta omits the 4-byte version/flags header.
 return wrap_box("meta", body);
}
std::vector<uint8_t> make_extensible_mdta_meta() {
 std::vector<uint8_t> hdlr(25, 0);
 std::memcpy(hdlr.data() + 8, "mdta", 4);
 const std::string key_name = "com.example.note";
 std::vector<uint8_t> key_entry(8, 0);
 const uint32_t key_sz = static_cast<uint32_t>(8 + key_name.size());
 for (unsigned i = 0; i < 4; ++i) key_entry[i] = static_cast<uint8_t>(key_sz >> ((3 - i) * 8));
 std::memcpy(key_entry.data() + 4, "mdta", 4);
 key_entry.insert(key_entry.end(), key_name.begin(), key_name.end());
 std::vector<uint8_t> keys_body(8, 0);
 keys_body[7] = 1;
 keys_body.insert(keys_body.end(), key_entry.begin(), key_entry.end());
 std::vector<uint8_t> data_body(8, 0);
 data_body[3] = 1;
 data_body.insert(data_body.end(), { 'o', 'k' });
 std::vector<uint8_t> data_box = wrap_box("data", data_body);
 std::vector<uint8_t> ilst_item(8, 0);
 const uint32_t item_sz = static_cast<uint32_t>(8 + data_box.size());
 for (unsigned i = 0; i < 4; ++i) ilst_item[i] = static_cast<uint8_t>(item_sz >> ((3 - i) * 8));
 ilst_item[7] = 1;
 ilst_item.insert(ilst_item.end(), data_box.begin(), data_box.end());
 std::vector<uint8_t> body(4, 0);
 auto h = wrap_box("hdlr", hdlr);
 auto k = wrap_box("keys", keys_body);
 auto il = wrap_box("ilst", ilst_item);
 body.insert(body.end(), h.begin(), h.end());
 body.insert(body.end(), k.begin(), k.end());
 body.insert(body.end(), il.begin(), il.end());
 return wrap_box("meta", body);
}
std::vector<uint8_t> inject_moov_children_front(const std::vector<uint8_t>& original, const std::vector<std::vector<uint8_t>>& extra_boxes) {
 auto front = layout(original, true, false);
 lpb::memory_random_access mem{front};
 lpb::media::target_video_observation facts; lpb::media::target_video_diagnostic why;
 require(lpb::media::observe_target_video(mem.view(), true, facts, why), "inject fixture observe");
 auto movie = std::find_if(facts.media.top_level_boxes.begin(), facts.media.top_level_boxes.end(),
     [](const auto& b){ return !std::memcmp(b.type, "moov", 4); });
 require(movie != facts.media.top_level_boxes.end(), "inject moov");
 std::vector<uint8_t> moov_body;
 size_t p = static_cast<size_t>(movie->header_size);
 while (p < facts.media.moov_bytes.size()) {
  isobmff_box_header h{};
  require(try_read_box_header(facts.media.moov_bytes.data(), p, facts.media.moov_bytes.size(), h) && !h.extends_to_end, "inject child");
  if (std::memcmp(facts.media.moov_bytes.data() + p + 4, "udta", 4) != 0 &&
      std::memcmp(facts.media.moov_bytes.data() + p + 4, "meta", 4) != 0) {
   moov_body.insert(moov_body.end(), facts.media.moov_bytes.begin() + static_cast<ptrdiff_t>(p),
       facts.media.moov_bytes.begin() + static_cast<ptrdiff_t>(p + h.size));
  }
  p += h.size;
 }
 for (const auto& extra : extra_boxes) moov_body.insert(moov_body.end(), extra.begin(), extra.end());
 auto new_moov = wrap_box("moov", moov_body);
 const int64_t delta = static_cast<int64_t>(new_moov.size()) - static_cast<int64_t>(movie->size);
 std::vector<uint8_t> out;
 out.insert(out.end(), front.begin(), front.begin() + static_cast<ptrdiff_t>(movie->offset));
 const size_t new_moov_at = out.size();
 out.insert(out.end(), new_moov.begin(), new_moov.end());
 out.insert(out.end(), front.begin() + static_cast<ptrdiff_t>(movie->offset + movie->size), front.end());
 // Re-parse chunk offsets inside out's moov and shift by delta for mdats after moov.
 lpb::memory_random_access patched_mem{out};
 // Find chunk offsets directly from original facts by scanning trak positions in new_moov:
 // Since we stripped only udta/meta which are trailing in neutral-audio.mp4, verify stco/co64 via raw scan:
 lpb::media::target_video_observation check;
 // Patch chunk offsets at identical relative positions inside retained traks:
 for (const auto& table : facts.media.sample_tables) {
  for (size_t i = 0; i < table.chunks.size(); ++i) {
   const uint64_t shifted = static_cast<uint64_t>(static_cast<int64_t>(table.chunks[i].offset) + delta);
   const size_t at = new_moov_at + table.chunk_offsets_entries_start + i * table.chunk_offset_width;
   for (size_t j = 0; j < table.chunk_offset_width; ++j)
    out[at + j] = static_cast<uint8_t>(shifted >> ((table.chunk_offset_width - 1 - j) * 8));
  }
 }
 require(lpb::media::observe_target_video(patched_mem.view(), true, check, why), why.reason.c_str());
 return out;
}
void assert_all_moov_metas_fullbox(const std::vector<uint8_t>& moov, bool expect_direct_meta, bool expect_udta_meta) {
 isobmff_box_header mh{};
 require(try_read_box_header(moov.data(), 0, moov.size(), mh) && mh.size == moov.size(), "moov header");
 bool saw_direct = false, saw_udta = false;
 for (size_t p = mh.header_size; p < moov.size(); ) {
  isobmff_box_header ch{};
  require(try_read_box_header(moov.data(), p, moov.size(), ch) && !ch.extends_to_end, "moov child");
  if (!std::memcmp(moov.data() + p + 4, "meta", 4)) {
   saw_direct = true;
   require(ch.size >= ch.header_size + 4 &&
       moov[p + ch.header_size] == 0 && moov[p + ch.header_size + 1] == 0 &&
       moov[p + ch.header_size + 2] == 0 && moov[p + ch.header_size + 3] == 0,
       "direct moov/meta must be normalized to ISO FullBox");
  } else if (!std::memcmp(moov.data() + p + 4, "udta", 4)) {
   for (size_t q = p + ch.header_size; q < p + ch.size; ) {
    isobmff_box_header uh{};
    require(try_read_box_header(moov.data(), q, p + ch.size, uh) && !uh.extends_to_end, "udta child");
    if (!std::memcmp(moov.data() + q + 4, "meta", 4)) {
     saw_udta = true;
     require(uh.size >= uh.header_size + 4 &&
         moov[q + uh.header_size] == 0 && moov[q + uh.header_size + 1] == 0 &&
         moov[q + uh.header_size + 2] == 0 && moov[q + uh.header_size + 3] == 0,
         "moov/udta/meta must be normalized to ISO FullBox");
    }
    q += uh.size;
   }
  }
  p += ch.size;
 }
 require(saw_direct == expect_direct_meta && saw_udta == expect_udta_meta, "expected moov/meta and moov/udta/meta presence");
}
void sibling_meta_fullbox_cases(const std::vector<uint8_t>& original) {
 // Case 1: !use_direct with sibling QuickTime non-FullBox moov/meta (before mdat -> tests delta +4 relocation).
 const auto case1 = inject_moov_children_front(original, { make_qt_nonfullbox_itunes_meta() });
 // Case 2: use_direct with extensible moov/meta AND sibling QuickTime non-FullBox moov/udta/meta (before mdat).
 const auto case2 = inject_moov_children_front(original, { make_extensible_mdta_meta(), wrap_box("udta", make_qt_nonfullbox_itunes_meta()) });
 const std::pair<std::vector<uint8_t>, std::string> cases[] = {
  { case1, "moov/udta" },
  { case2, "moov" }
 };
 for (const auto& [input, expected_owner] : cases) {
  lpb::memory_random_access mem{input}; auto reader = mem.view();
  lpb::target::huawei_movie_plan plan; std::string error;
  require(lpb::target::prepare_huawei_movie(reader, 100000LL, plan, error), error.c_str());
  assert_all_moov_metas_fullbox(plan.moov, true, true);
  planned p{reader, plan}; const auto rewritten = p.view();
  lpb::media::target_video_observation before, after; lpb::media::target_video_diagnostic why; lpb::media::target_covertime_observation cover;
  require(lpb::media::observe_target_video(reader, true, before, why), "sibling input observe");
  require(lpb::media::observe_target_video(rewritten, true, after, why, &cover), why.reason.c_str());
  require(cover.properties.size() == 1 && cover.properties[0].owner == expected_owner, "sibling covertime owner");
  int64_t observed_us = -1;
  require(lpb::media::observe_huawei_covertime(cover, observed_us) && observed_us == 100000LL, "sibling covertime value");
  require(before.media.sample_tables.size() == after.media.sample_tables.size(), "sibling track count");
  for (size_t t = 0; t < before.media.sample_tables.size(); ++t) {
   const auto& a = before.media.sample_tables[t]; const auto& b = after.media.sample_tables[t];
   require(a.chunks.size() == b.chunks.size(), "sibling chunk count");
   for (size_t i = 0; i < a.chunks.size(); ++i) {
    require(a.chunks[i].size == b.chunks[i].size, "sibling chunk size");
    std::vector<uint8_t> x(static_cast<size_t>(a.chunks[i].size)), y(x.size());
    require(reader.read_exact(a.chunks[i].offset, x) && rewritten.read_exact(b.chunks[i].offset, y) && x == y,
        "sibling audio/video chunk byte equality after FullBox delta relocation");
   }
  }
 }
}
}
int main(int argc,char** argv) {
 try {
  envelope_cases();
  require(argc==2,"qualified input directory required");
  auto original=load(std::filesystem::path(argv[1])/"neutral-audio.mp4");
  sibling_meta_fullbox_cases(original);
  for(const auto& input:{original,layout(original,true,false),layout(original,false,false),layout(original,true,true),layout(original,false,true)}) {
  lpb::memory_random_access memory{input};auto reader=memory.view();
  for(const int64_t us:{0LL,100000LL,599999LL}) {
   lpb::target::huawei_movie_plan plan;std::string error;
   require(lpb::target::prepare_huawei_movie(reader,us,plan,error),error.c_str());
   planned p{reader,plan};const auto rewritten=p.view();
   lpb::media::target_video_observation before,after;lpb::media::target_video_diagnostic why;lpb::media::target_covertime_observation cover;
   require(lpb::media::observe_target_video(reader,true,before,why),"input independent observation");
   require(!lpb::media::observe_target_video(rewritten,true,after,why),"Neutral observer must reject generated live property");
   require(lpb::media::observe_target_video(rewritten,true,after,why,&cover),why.reason.c_str());
   require(cover.properties.size()==1&&cover.properties[0].owner=="moov/udta"&&cover.properties[0].type==1,"unique typed owned covertime");
   int64_t observed_us=-1;
   require(lpb::media::observe_huawei_covertime(cover,observed_us)&&observed_us==us,"independent exact millisecond scalar rule");
   auto shadow=cover;shadow.properties.push_back(shadow.properties.front());
   require(!lpb::media::observe_huawei_covertime(shadow,observed_us),"duplicate scalar owner rejected");
   shadow=cover;shadow.properties[0].owner="top/udta";
   require(!lpb::media::observe_huawei_covertime(shadow,observed_us),"wrong owner rejected");
   shadow=cover;shadow.properties[0].type=21;
   require(!lpb::media::observe_huawei_covertime(shadow,observed_us),"wrong timestamp type rejected");
   require(before.media.sample_tables.size()==after.media.sample_tables.size(),"track count preserved");
   for(size_t t=0;t<before.media.sample_tables.size();++t) {
    const auto& a=before.media.sample_tables[t];const auto& b=after.media.sample_tables[t];
    require(a.chunks.size()==b.chunks.size(),"chunk count preserved");
    for(size_t i=0;i<a.chunks.size();++i) {
     require(a.chunks[i].size==b.chunks[i].size,"chunk size preserved");
     std::vector<uint8_t> x(static_cast<size_t>(a.chunks[i].size)),y(x.size());
     require(reader.read_exact(a.chunks[i].offset,x)&&rewritten.read_exact(b.chunks[i].offset,y)&&x==y,"complete audio/video chunk byte equality");
    }
   }
   for(uint32_t variant:{1U,2U}) {
    std::array<uint8_t,60> footer{};
    require(lpb::target::make_huawei_footer(variant,plan.cover_frame,plan.total_frames,plan.output_length,footer,error),error.c_str());
    const std::string value(reinterpret_cast<const char*>(footer.data()+40),20);
    require(value.starts_with("LIVE_"+std::to_string(plan.output_length+20)),"actual rewritten movie LIVE length");
   }
  }
  lpb::target::huawei_movie_plan rejected;std::string error;
  require(!lpb::target::prepare_huawei_movie(reader,-1,rejected,error),"negative cover rejected");
  std::array<uint8_t,60> footer{};
  require(!lpb::target::make_huawei_footer(1,0,1,UINT64_MAX,footer,error),"footer overflow rejected");
  }
  lpb::media::target_covertime_observation floating;
  floating.properties.push_back({"moov/udta",0x17,0,{0x44,0xa2,0x8b,0x44}});
  int64_t observed_us=0;
  require(lpb::media::observe_huawei_covertime(floating,observed_us)&&observed_us==1300352,"float32 milliseconds decoded from observed bytes");
  floating.properties[0].value={0x7f,0xc0,0,0};
  require(!lpb::media::observe_huawei_covertime(floating,observed_us),"NaN timestamp rejected");
  isobmff_video_presentation_timeline fractional;
  fractional.presentation_order={{0,0,0,true,0,333667},{1,0,0,true,333667,333667},{2,0,0,true,1000000,333667}};
  uint32_t count=0,frame=0;
  require(lpb::media::project_huawei_legacy_cover(fractional,1,observed_us,count)&&observed_us==33367&&count==3,
      "fractional legacy boundary rounds into selected frame");
  require(lpb::media::select_huawei_frame(fractional,observed_us,frame,count)&&frame==1,"projected frame identity agrees");
  require(!lpb::media::select_huawei_frame(fractional,80000,frame,count),"modern timestamp in VFR gap rejected");
  require(!lpb::media::project_huawei_legacy_cover(fractional,3,observed_us,count),"legacy index out of range rejected");
  std::cout<<"Huawei movie rewrite, independent property ownership and complete audio/video byte checks PASS\n";return 0;
 }catch(const std::exception& e){std::cerr<<e.what()<<'\n';return 1;}
}
