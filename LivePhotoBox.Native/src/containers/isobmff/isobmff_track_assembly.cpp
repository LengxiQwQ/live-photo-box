#include "containers/isobmff/isobmff_transplant_internal.h"

namespace lpb::media {

using namespace isobmff_detail;

namespace {
// Locate where trailing top-level metadata boxes (uuid/meta/udta) begin after
// moov_end, with no mdat/media boxes following them. Newly appended mdat
// payloads are inserted before this split so trailing top-level UUIDs (such as
// vivoMediaExtInfo) remain at EOF after all mdats.
size_t trailing_top_metadata_split(std::span<const uint8_t> data, size_t moov_end) noexcept {
    if (moov_end >= data.size()) return data.size();
    static_boxes tail_boxes;
    if (!children_of(data, moov_end, data.size(), tail_boxes)) return data.size();
    size_t split = data.size();
    for (size_t i = tail_boxes.size(); i > 0U; --i) {
        const auto& b = tail_boxes[i - 1U];
        if (box_type(data, b.start, "uuid") || box_type(data, b.start, "meta") || box_type(data, b.start, "udta")) {
            split = b.start;
        } else {
            break;
        }
    }
    return split;
}
} // namespace

bool isobmff_audio_tracks_requiring_aac(std::span<const uint8_t> source, std::vector<uint32_t>& ids) noexcept {
    ids.clear();
    try {
        file_record file{};if(!parse_file(source,file))return false;
        for(const auto& t:file.tracks)if(std::memcmp(t.handler,"soun",4U)==0) {
            if(t.stbl_start==t.stbl_end&&t.media_duration==0U)continue;
            isobmff_sample_table_layout table{};uint64_t bad=0;
            if(!inspect_isobmff_strict_sample_table(source,t.stbl_box_start,t.stbl_end,file.mdats,0U,table,bad))return false;
            if(!table.sample_count)continue;
            isobmff_box_header stsd{},entry{};size_t at=0;
            if(!unique_child(source,t.stbl_start,t.stbl_end,"stsd",stsd,at)||stsd.size<stsd.header_size+8U||
                read_u32(source.data()+at+stsd.header_size+4U)!=1U||
                !try_read_box_header(source.data(),at+stsd.header_size+8U,at+stsd.size,entry)||
                entry.start+entry.size!=at+stsd.size)return false;
            if(!box_type(source,entry.start,"mp4a"))ids.push_back(t.track_id);
        }
        return true;
    }catch(...){ids.clear();return false;}
}

bool extract_isobmff_audio_track(std::span<const uint8_t> source,uint32_t id,std::vector<uint8_t>& output) noexcept {
    output.clear();
    try {
        file_record file{};if(!parse_file(source,file)||file.moov_header_size!=8U)return false;
        const auto it=std::find_if(file.tracks.begin(),file.tracks.end(),[&](const auto& t){return id?t.track_id==id:std::memcmp(t.handler,"soun",4U)==0&&t.media_duration>0U;});
        if(it==file.tracks.end()||std::memcmp(it->handler,"soun",4U))return false;
        isobmff_box_header mv{};size_t m=0;
        if(!unique_child(source,file.moov_start+8U,file.moov_end,"mvhd",mv,m))return false;
        std::vector<uint8_t> movie(8U);std::memcpy(movie.data()+4U,"moov",4U);
        movie.insert(movie.end(),source.begin()+m,source.begin()+m+mv.size);
        movie.insert(movie.end(),source.begin()+it->start,source.begin()+it->end);
        if(movie.size()>UINT32_MAX)return false;write_u32(movie.data(),uint32_t(movie.size()));
        const int64_t growth=int64_t(movie.size())-int64_t(file.moov_end-file.moov_start);
        if(growth&&!shift_chunk_offsets(movie,0U,file.moov_end,growth))return false;
        output.insert(output.end(),source.begin(),source.begin()+file.moov_start);
        output.insert(output.end(),movie.begin(),movie.end());
        output.insert(output.end(),source.begin()+file.moov_end,source.end());
        file_record actual{};return parse_file(output,actual)&&actual.tracks.size()==1U&&actual.tracks[0].track_id==it->track_id;
    }catch(...){output.clear();return false;}
}

bool extract_isobmff_main_video(std::span<const uint8_t> source,std::vector<uint8_t>& output) noexcept {
    output.clear();
    try {
        file_record file{};if(!parse_file(source,file,{},true)||file.moov_header_size!=8U)return false;
        const auto* it=unique_video(file);
        if(!it)return false;
        // Every retained source track must have bounded, disjoint sample ranges
        // before a video-only decoder view may be used.
        std::vector<std::pair<uint64_t,uint64_t>> ranges;
        for(const auto& track:file.tracks) {
            if(track.stbl_start==track.stbl_end&&std::memcmp(track.handler,"meta",4U)==0)continue;
            isobmff_sample_table_layout table;uint64_t bad{};
            if(!inspect_isobmff_strict_sample_table(source,track.stbl_box_start,track.stbl_end,file.mdats,0U,table,bad))return false;
            for(const auto& chunk:table.chunks)ranges.emplace_back(chunk.offset,chunk.offset+chunk.size);
        }
        std::sort(ranges.begin(),ranges.end());for(size_t i=1;i<ranges.size();++i)if(ranges[i].first<ranges[i-1].second)return false;
        isobmff_box_header mv{};size_t m=0;
        if(!unique_child(source,file.moov_start+8U,file.moov_end,"mvhd",mv,m))return false;
        std::vector<uint8_t> movie(8U);std::memcpy(movie.data()+4U,"moov",4U);
        movie.insert(movie.end(),source.begin()+m,source.begin()+m+mv.size);
        movie.insert(movie.end(),source.begin()+it->start,source.begin()+it->end);
        if(movie.size()>UINT32_MAX)return false;write_u32(movie.data(),uint32_t(movie.size()));
        const int64_t growth=int64_t(movie.size())-int64_t(file.moov_end-file.moov_start);
        if(growth&&!shift_chunk_offsets(movie,0U,file.moov_end,growth))return false;
        output.insert(output.end(),source.begin(),source.begin()+file.moov_start);
        output.insert(output.end(),movie.begin(),movie.end());
        output.insert(output.end(),source.begin()+file.moov_end,source.end());
        file_record actual{};return parse_file(output,actual)&&actual.tracks.size()==1U&&actual.tracks[0].track_id==it->track_id;
    }catch(...){output.clear();return false;}
}

bool replace_isobmff_audio_track(std::span<const uint8_t> source,uint32_t id,
    std::span<const uint8_t> encoded,std::vector<uint8_t>& output) noexcept {
    output.clear();
    try {
        file_record sf{},ef{};
        if(!parse_file(source,sf)||!parse_file(encoded,ef)||sf.moov_header_size!=8U||ef.tracks.size()!=1U||
            std::memcmp(ef.tracks[0].handler,"soun",4U))return false;
        const auto original=std::find_if(sf.tracks.begin(),sf.tracks.end(),[&](const auto& t){return t.track_id==id;});
        if(original==sf.tracks.end()||std::memcmp(original->handler,"soun",4U))return false;
        const auto& audio=ef.tracks[0];
        isobmff_sample_table_layout table{};uint64_t bad=0;
        if(!inspect_isobmff_strict_sample_table(encoded,audio.stbl_box_start,audio.stbl_end,ef.mdats,0U,table,bad)||!table.sample_count)return false;
        std::vector<uint8_t> track(encoded.begin()+audio.start,encoded.begin()+audio.end);
        if(!rebase_track_movie_durations(track,ef.movie_time_scale,sf.movie_time_scale))return false;
        isobmff_box_header source_header{},current_header{};
        if(!try_read_box_header(source.data(),original->start,original->end,source_header)||
            !try_read_box_header(track.data(),0,track.size(),current_header))return false;
        std::vector<uint8_t> mapped;
        if(!map_header_parent(source,source_header,track,current_header,mapped))return false;
        bool source_qt=false,target_qt=false;
        if(!quicktime_file(source,source_qt)||!quicktime_file(encoded,target_qt))return false;
        if(!normalize_mapped_track_handler_names(source,*original,mapped,source_qt,target_qt))return false;
        track.swap(mapped);
        static_boxes source_children,ordinary;
        if(!children_of(source,original->start+8U,original->end,source_children))return false;
        for(const auto& child:source_children)if(box_type(source,child.start,"tref")||box_type(source,child.start,"udta")||box_type(source,child.start,"meta")||box_type(source,child.start,"uuid")) {
            if(!box_type(source,child.start,"tref")&&(box_type(source,child.start,"uuid")?child.size<child.header_size+16U:!offset_free_static(source,child,true)))return false;
            ordinary.push_back(child);
        }
        std::vector<uint8_t> with_metadata;
        if(!rewrite_static_parent(source,ordinary,track,0U,track.size(),nullptr,nullptr,with_metadata))return false;
        track.swap(with_metadata);
        isobmff_box_header tk{};size_t k=0;
        if(!unique_child(track,8U,track.size(),"tkhd",tk,k))return false;
        const size_t body=k+tk.header_size;
        write_u32(track.data()+body+(track[body]?20U:12U),id);
        std::vector<uint8_t> movie(source.begin()+sf.moov_start,source.begin()+sf.moov_end);
        isobmff_box_header old{original->start-sf.moov_start,original->end-original->start,8U};
        const int64_t growth=int64_t(track.size())-int64_t(old.size);
        // Relocate the unrelated source tables before inserting the replacement.
        // Encoded audio addresses are rewritten against its own appended mdat.
        if(growth&&!shift_chunk_offsets(movie,0U,sf.moov_end,growth))return false;
        std::vector<uint8_t> replaced;
        if(!replace_child_bytes(movie,isobmff_box_header{0U,movie.size(),8U},old,track,replaced))return false;
        movie.swap(replaced);
        // Locate by stable identity after header-size changes, without granting
        // temporary addresses authority over sample bytes.
        static_boxes children;if(!children_of(movie,8U,movie.size(),children))return false;
        size_t start=0,end=0;
        uint64_t duration=0;
        for(const auto& child:children)if(box_type(movie,child.start,"trak")) {
            isobmff_box_header h{};size_t at=0;uint32_t tid=0;
            if(!unique_child(movie,child.start+child.header_size,child.start+child.size,"tkhd",h,at)||!read_track_id(movie,h,tid))return false;
            const size_t b=at+h.header_size;const auto v=movie[b];const size_t d=b+(v?28U:20U);
            if(v>1U||d+(v?8U:4U)>at+h.size)return false;
            duration=std::max(duration,v?read_u64(movie.data()+d):uint64_t(read_u32(movie.data()+d)));
            if(tid==id){start=child.start;end=child.start+child.size;}
        }
        if(!end)return false;
        isobmff_box_header md{},mi{},st{},co{};size_t at=0;
        if(!unique_child(movie,start+8U,end,"mdia",md,at)||!unique_child(movie,md.start+md.header_size,md.start+md.size,"minf",mi,at)||
            !unique_child(movie,mi.start+mi.header_size,mi.start+mi.size,"stbl",st,at)||
            !unique_child(movie,st.start+st.header_size,st.start+st.size,"stco",co,at,false))return false;
        if(!co.size&&!unique_child(movie,st.start+st.header_size,st.start+st.size,"co64",co,at))return false;
        const size_t width=box_type(movie,co.start,"stco")?4U:8U;
        if(co.size!=co.header_size+8U+table.chunks.size()*width)return false;
        uint64_t payload_size=0;
        for(const auto& c:table.chunks)if(!safe_add_u64(payload_size,c.size,payload_size))return false;
        const uint64_t header=payload_size<=UINT32_MAX-8U?8U:16U;
        const size_t tail_split=trailing_top_metadata_split(source,sf.moov_end);
        uint64_t payload_at=0;
        uint64_t total_without_audio=0;
        if(sf.moov_end-sf.moov_start>tail_split||
            !safe_add_u64(tail_split-(sf.moov_end-sf.moov_start),movie.size(),total_without_audio)||
            !safe_add_u64(total_without_audio,header,payload_at))return false;
        std::vector<uint8_t> payload;
        for(size_t i=0;i<table.chunks.size();++i) {
            const auto& c=table.chunks[i];const size_t field=at+co.header_size+8U+i*width;
            if(width==4U){if(payload_at>UINT32_MAX)return false;write_u32(movie.data()+field,uint32_t(payload_at));}
            else write_u64(movie.data()+field,payload_at);
            if(c.offset>encoded.size()||c.size>encoded.size()-c.offset||!safe_add_u64(payload_at,c.size,payload_at))return false;
            payload.insert(payload.end(),encoded.begin()+size_t(c.offset),encoded.begin()+size_t(c.offset+c.size));
        }
        isobmff_box_header mv{};size_t m=0;
        if(!unique_child(movie,8U,movie.size(),"mvhd",mv,m))return false;
        const size_t mb=m+mv.header_size;const auto version=movie[mb];
        if(version>1U||!write_movie_duration_field(movie.data()+mb+(version?24U:16U),version?8U:4U,duration))return false;
        output.insert(output.end(),source.begin(),source.begin()+sf.moov_start);
        output.insert(output.end(),movie.begin(),movie.end());output.insert(output.end(),source.begin()+sf.moov_end,source.begin()+tail_split);
        const size_t tail=output.size();output.resize(tail+size_t(header));
        write_u32(output.data()+tail,header==8U?uint32_t(payload_size+8U):1U);std::memcpy(output.data()+tail+4U,"mdat",4U);
        if(header==16U)write_u64(output.data()+tail+8U,payload_size+16U);
        output.insert(output.end(),payload.begin(),payload.end());
        output.insert(output.end(),source.begin()+tail_split,source.end());
        file_record final{};if(!parse_file(output,final)||final.tracks.size()!=sf.tracks.size())return false;
        isobmff_track_graph graph{};
        if(!inspect_isobmff_track_graph(std::span<const uint8_t>(output).subspan(final.moov_start,final.moov_end-final.moov_start),graph))return false;
        const auto replacement=std::find_if(final.tracks.begin(),final.tracks.end(),[&](const auto& t){return t.track_id==id;});
        if(replacement==final.tracks.end())return false;
        auto encoded_record=audio,actual_record=*replacement;encoded_record.sample_table=table;
        if(!inspect_isobmff_strict_sample_table(output,replacement->stbl_box_start,replacement->stbl_end,final.mdats,0U,actual_record.sample_table,bad)||
            !compare_payloads(encoded,encoded_record,output,actual_record))return false;
        for(const auto& t:sf.tracks)if(t.track_id!=id) {
            const auto f=std::find_if(final.tracks.begin(),final.tracks.end(),[&](const auto& x){return x.track_id==t.track_id;});
            if(f==final.tracks.end())return false;auto a=t,b=*f;
            if(!inspect_isobmff_strict_sample_table(source,t.stbl_box_start,t.stbl_end,sf.mdats,0U,a.sample_table,bad)||
                !inspect_isobmff_strict_sample_table(output,f->stbl_box_start,f->stbl_end,final.mdats,0U,b.sample_table,bad)||!compare_payloads(source,a,output,b))return false;
        }
        return true;
    }catch(...){output.clear();return false;}
}

// Samsung repair preserves every other source track and replaces only video.
bool replace_isobmff_main_video(std::span<const uint8_t> source,
    std::span<const uint8_t> encoded,std::vector<uint8_t>& output) noexcept {
    output.clear();
    try {
        file_record sf{},ef{};
        if(!parse_file(source,sf,{},true)||!parse_file(encoded,ef)||sf.moov_header_size!=8U)return false;
        const auto* original=unique_video(sf);const auto* transformed=unique_video(ef);
        if(!original||!transformed)return false;
        const uint32_t id=original->track_id;
        const auto& audio=*transformed;
        isobmff_sample_table_layout table{};uint64_t bad=0;
        if(!inspect_isobmff_strict_sample_table(encoded,audio.stbl_box_start,audio.stbl_end,ef.mdats,0U,table,bad)||!table.sample_count)return false;
        std::vector<uint8_t> track(encoded.begin()+audio.start,encoded.begin()+audio.end);
        // Replacement video uses the source movie clock. Round the terminal
        // coverage up: nearest rounding can cut off the fractional last frame
        // when a high-resolution encoder clock is mapped to milliseconds.
        std::vector<movie_duration_field> duration_fields;
        if(!collect_track_movie_duration_fields(track,duration_fields))return false;
        for(const auto& field:duration_fields) {
            uint64_t scaled{};
            if(!rescale_duration_ceil(read_movie_duration_field(track.data()+field.offset,field.width),ef.movie_time_scale,sf.movie_time_scale,scaled)||
               !write_movie_duration_field(track.data()+field.offset,field.width,scaled))return false;
        }
        isobmff_box_header source_header{},current_header{};
        if(!try_read_box_header(source.data(),original->start,original->end,source_header)||
            !try_read_box_header(track.data(),0,track.size(),current_header))return false;
        std::vector<uint8_t> mapped;
        if(!map_header_parent(source,source_header,track,current_header,mapped))return false;
        isobmff_box_header old_tk{},new_tk{};size_t old_at{},new_at{};
        if(!unique_child(track,8U,track.size(),"tkhd",old_tk,old_at)||!unique_child(mapped,8U,mapped.size(),"tkhd",new_tk,new_at)||old_tk.size<44U||new_tk.size<44U)return false;
        std::memcpy(mapped.data()+new_at+new_tk.size-44U,track.data()+old_at+old_tk.size-44U,44U);
        bool source_qt=false,target_qt=false;
        if(!quicktime_file(source,source_qt)||!quicktime_file(encoded,target_qt))return false;
        if(!normalize_mapped_track_handler_names(source,*original,mapped,source_qt,target_qt))return false;
        track.swap(mapped);
        static_boxes source_children,ordinary;
        if(!children_of(source,original->start+8U,original->end,source_children))return false;
        for(const auto& child:source_children)if(box_type(source,child.start,"tref")||box_type(source,child.start,"udta")||box_type(source,child.start,"meta")||box_type(source,child.start,"uuid")) {
            if(!box_type(source,child.start,"tref")&&(box_type(source,child.start,"uuid")?child.size<child.header_size+16U:!offset_free_static(source,child,true)))return false;
            ordinary.push_back(child);
        }
        std::vector<uint8_t> with_metadata;
        if(!rewrite_static_parent(source,ordinary,track,0U,track.size(),nullptr,nullptr,with_metadata))return false;
        track.swap(with_metadata);
        isobmff_box_header tk{};size_t k=0;
        if(!unique_child(track,8U,track.size(),"tkhd",tk,k))return false;
        const size_t body=k+tk.header_size;
        write_u32(track.data()+body+(track[body]?20U:12U),id);
        std::vector<uint8_t> movie(source.begin()+sf.moov_start,source.begin()+sf.moov_end);
        isobmff_box_header old{original->start-sf.moov_start,original->end-original->start,8U};
        const int64_t growth=int64_t(track.size())-int64_t(old.size);
        // Relocate the unrelated source tables before inserting the replacement.
        // Encoded audio addresses are rewritten against its own appended mdat.
        if(growth&&!shift_chunk_offsets(movie,0U,sf.moov_end,growth))return false;
        std::vector<uint8_t> replaced;
        if(!replace_child_bytes(movie,isobmff_box_header{0U,movie.size(),8U},old,track,replaced))return false;
        movie.swap(replaced);
        // Locate by stable identity after header-size changes, without granting
        // temporary addresses authority over sample bytes.
        static_boxes children;if(!children_of(movie,8U,movie.size(),children))return false;
        size_t start=0,end=0;
        uint64_t duration=0;
        for(const auto& child:children)if(box_type(movie,child.start,"trak")) {
            isobmff_box_header h{};size_t at=0;uint32_t tid=0;
            if(!unique_child(movie,child.start+child.header_size,child.start+child.size,"tkhd",h,at)||!read_track_id(movie,h,tid))return false;
            const size_t b=at+h.header_size;const auto v=movie[b];const size_t d=b+(v?28U:20U);
            if(v>1U||d+(v?8U:4U)>at+h.size)return false;
            duration=std::max(duration,v?read_u64(movie.data()+d):uint64_t(read_u32(movie.data()+d)));
            if(tid==id){start=child.start;end=child.start+child.size;}
        }
        if(!end)return false;
        isobmff_box_header md{},mi{},st{},co{};size_t at=0;
        if(!unique_child(movie,start+8U,end,"mdia",md,at)||!unique_child(movie,md.start+md.header_size,md.start+md.size,"minf",mi,at)||
            !unique_child(movie,mi.start+mi.header_size,mi.start+mi.size,"stbl",st,at)||
            !unique_child(movie,st.start+st.header_size,st.start+st.size,"stco",co,at,false))return false;
        if(!co.size&&!unique_child(movie,st.start+st.header_size,st.start+st.size,"co64",co,at))return false;
        const size_t width=box_type(movie,co.start,"stco")?4U:8U;
        if(co.size!=co.header_size+8U+table.chunks.size()*width)return false;
        uint64_t payload_size=0;
        for(const auto& c:table.chunks)if(!safe_add_u64(payload_size,c.size,payload_size))return false;
        const uint64_t header=payload_size<=UINT32_MAX-8U?8U:16U;
        const size_t tail_split=trailing_top_metadata_split(source,sf.moov_end);
        uint64_t payload_at=0;
        uint64_t total_without_audio=0;
        if(sf.moov_end-sf.moov_start>tail_split||
            !safe_add_u64(tail_split-(sf.moov_end-sf.moov_start),movie.size(),total_without_audio)||
            !safe_add_u64(total_without_audio,header,payload_at))return false;
        std::vector<uint8_t> payload;
        for(size_t i=0;i<table.chunks.size();++i) {
            const auto& c=table.chunks[i];const size_t field=at+co.header_size+8U+i*width;
            if(width==4U){if(payload_at>UINT32_MAX)return false;write_u32(movie.data()+field,uint32_t(payload_at));}
            else write_u64(movie.data()+field,payload_at);
            if(c.offset>encoded.size()||c.size>encoded.size()-c.offset||!safe_add_u64(payload_at,c.size,payload_at))return false;
            payload.insert(payload.end(),encoded.begin()+size_t(c.offset),encoded.begin()+size_t(c.offset+c.size));
        }
        isobmff_box_header mv{};size_t m=0;
        if(!unique_child(movie,8U,movie.size(),"mvhd",mv,m))return false;
        const size_t mb=m+mv.header_size;const auto version=movie[mb];
        if(version>1U||!write_movie_duration_field(movie.data()+mb+(version?24U:16U),version?8U:4U,duration))return false;
        output.insert(output.end(),source.begin(),source.begin()+sf.moov_start);
        output.insert(output.end(),movie.begin(),movie.end());output.insert(output.end(),source.begin()+sf.moov_end,source.begin()+tail_split);
        const size_t tail=output.size();output.resize(tail+size_t(header));
        write_u32(output.data()+tail,header==8U?uint32_t(payload_size+8U):1U);std::memcpy(output.data()+tail+4U,"mdat",4U);
        if(header==16U)write_u64(output.data()+tail+8U,payload_size+16U);
        output.insert(output.end(),payload.begin(),payload.end());
        output.insert(output.end(),source.begin()+tail_split,source.end());
        file_record final{};if(!parse_file(output,final,{},true)||final.tracks.size()!=sf.tracks.size())return false;
        isobmff_track_graph graph{};
        if(!inspect_isobmff_track_graph(std::span<const uint8_t>(output).subspan(final.moov_start,final.moov_end-final.moov_start),graph))return false;
        const auto replacement=std::find_if(final.tracks.begin(),final.tracks.end(),[&](const auto& t){return t.track_id==id;});
        if(replacement==final.tracks.end())return false;
        auto encoded_record=audio,actual_record=*replacement;encoded_record.sample_table=table;
        if(!inspect_isobmff_strict_sample_table(output,replacement->stbl_box_start,replacement->stbl_end,final.mdats,0U,actual_record.sample_table,bad)||
            !compare_payloads(encoded,encoded_record,output,actual_record))return false;
        for(const auto& t:sf.tracks)if(t.track_id!=id) {
            const auto f=std::find_if(final.tracks.begin(),final.tracks.end(),[&](const auto& x){return x.track_id==t.track_id;});
            if(f==final.tracks.end())return false;auto a=t,b=*f;
            if(t.stbl_start==t.stbl_end&&std::memcmp(t.handler,"meta",4U)==0) {
                if(f->end-f->start!=t.end-t.start||!std::equal(source.begin()+t.start,source.begin()+t.end,output.begin()+f->start))return false;
                continue;
            }
            if(!inspect_isobmff_strict_sample_table(source,t.stbl_box_start,t.stbl_end,sf.mdats,0U,a.sample_table,bad)||
                !inspect_isobmff_strict_sample_table(output,f->stbl_box_start,f->stbl_end,final.mdats,0U,b.sample_table,bad)||!compare_payloads(source,a,output,b))return false;
        }
        return true;
    }catch(...){output.clear();return false;}
}

// MF encodes only the audio. The existing video sample/timing tables are
// grafted onto that AAC movie without passing video through an MF reader/mux.
bool combine_isobmff_video_audio(std::span<const uint8_t> video,
    std::span<const uint8_t> audio, std::vector<uint8_t>& output) noexcept {
    output.clear();
    try {
        file_record vf{},af{};
        if(!parse_file(video,vf)||!parse_file(audio,af)||af.moov_header_size!=8U)return false;
        const auto* v=unique_video(vf);
        if(!v||unique_video(af)||af.tracks.size()!=1U||
            std::memcmp(af.tracks[0].handler,"soun",4U)!=0||af.tracks[0].track_id==UINT32_MAX)return false;
        auto copied=*v;uint64_t bad=0;
        if(!inspect_isobmff_strict_sample_table(video,v->stbl_box_start,v->stbl_end,vf.mdats,0U,copied.sample_table,bad))return false;
        std::vector<uint8_t> track(video.begin()+v->start,video.begin()+v->end);
        if(!rebase_track_movie_durations(track,vf.movie_time_scale,af.movie_time_scale))return false;
        isobmff_box_header tk{};size_t k=0;uint32_t ignored=0;
        if(!unique_child(track,8U,track.size(),"tkhd",tk,k)||!read_track_id(track,tk,ignored))return false;
        const size_t tb=k+tk.header_size;
        write_u32(track.data()+tb+(track[tb]?20U:12U),af.tracks[0].track_id+1U);
        bool source_qt=false,target_qt=false;
        if(!quicktime_file(video,source_qt)||!quicktime_file(audio,target_qt))return false;
        track_record local{};local.end=track.size();auto normalized=track;
        if(!normalize_track_handler_names(track,local,source_qt,target_qt,normalized))return false;
        track.swap(normalized);
        std::vector<uint8_t> movie(audio.begin()+af.moov_start,audio.begin()+af.moov_end);
        if(movie.size()>UINT32_MAX-track.size()||track.size()>INT64_MAX)return false;
        if(!shift_chunk_offsets(movie,0U,af.moov_end,int64_t(track.size())))return false;
        uint64_t payload_size=0;
        for(const auto& c:copied.sample_table.chunks)if(!safe_add_u64(payload_size,c.size,payload_size))return false;
        const uint64_t header=payload_size<=UINT32_MAX-8U?8U:16U;
        uint64_t payload_at=0;
        if(!safe_add_u64(audio.size(),track.size(),payload_at)||!safe_add_u64(payload_at,header,payload_at))return false;
        std::vector<uint8_t> payload;
        for(size_t i=0;i<copied.sample_table.chunks.size();++i) {
            const auto& c=copied.sample_table.chunks[i];
            const size_t field=copied.sample_table.chunk_offsets_entries_start+i*copied.sample_table.chunk_offset_width-v->start;
            if(field>track.size()||track.size()-field<copied.sample_table.chunk_offset_width||c.offset>video.size()||c.size>video.size()-c.offset)return false;
            if(copied.sample_table.chunk_offset_width==4U){if(payload_at>UINT32_MAX)return false;write_u32(track.data()+field,uint32_t(payload_at));}
            else write_u64(track.data()+field,payload_at);
            if(!safe_add_u64(payload_at,c.size,payload_at))return false;
            payload.insert(payload.end(),video.begin()+size_t(c.offset),video.begin()+size_t(c.offset+c.size));
        }
        const auto tk_version=track[tb];const size_t td=tb+(tk_version?28U:20U);
        if(tk_version>1U||td+(tk_version?8U:4U)>k+tk.size)return false;
        const uint64_t video_duration=tk_version?read_u64(track.data()+td):uint64_t(read_u32(track.data()+td));
        movie.insert(movie.end(),track.begin(),track.end());write_u32(movie.data(),uint32_t(movie.size()));
        if(!map_remux_composition_versions(movie,source_qt,target_qt))return false;
        isobmff_box_header mv{};size_t m=0;
        if(!unique_child(movie,8U,movie.size(),"mvhd",mv,m)||mv.size<mv.header_size+4U)return false;
        const size_t mb=m+mv.header_size;const auto version=movie[mb];
        const size_t dur=mb+(version?24U:16U),next=mb+(version?108U:96U);
        if(version>1U||next+4U>m+mv.size)return false;
        const auto duration=std::max(video_duration,af.movie_duration);
        if(!write_movie_duration_field(movie.data()+dur,version?8U:4U,duration)||af.tracks[0].track_id>=UINT32_MAX-1U)return false;
        write_u32(movie.data()+next,af.tracks[0].track_id+2U);
        output.insert(output.end(),audio.begin(),audio.begin()+af.moov_start);
        output.insert(output.end(),movie.begin(),movie.end());
        output.insert(output.end(),audio.begin()+af.moov_end,audio.end());
        const size_t at=output.size();output.resize(at+size_t(header));
        write_u32(output.data()+at,header==8U?uint32_t(payload_size+8U):1U);std::memcpy(output.data()+at+4U,"mdat",4U);
        if(header==16U)write_u64(output.data()+at+8U,payload_size+16U);
        output.insert(output.end(),payload.begin(),payload.end());
        file_record final{};
        if(!parse_file(output,final))return false;
        const auto* result=unique_video(final);if(!result)return false;
        auto observed=*result;
        if(!inspect_isobmff_strict_sample_table(output,result->stbl_box_start,result->stbl_end,final.mdats,0U,observed.sample_table,bad)||
            !compare_payloads(video,copied,output,observed))return false;
        return true;
    }catch(...){output.clear();return false;}
}

// Restore untouched sibling tracks after a main-video/audio transform. Source
// is the cleaned Neutral movie, never the original protocol-bearing movie.
bool preserve_isobmff_additional_tracks(std::span<const uint8_t> source,
    std::span<const uint8_t> stage, std::vector<uint8_t>& output, uint32_t rotation) noexcept {
    output.clear();
    try {
        file_record input{}, target{};
        if (!parse_file(source, input) || !parse_file(stage, target) || target.moov_header_size != 8U) return false;
        const auto* sv = unique_video(input); const auto* tv = unique_video(target);
        if (!sv || !tv || (rotation!=0U&&rotation!=90U&&rotation!=180U&&rotation!=270U)) return false;
        bool source_qt=false,target_qt=false;
        if(!quicktime_file(source,source_qt)||!quicktime_file(stage,target_qt))return false;
        enum class audio_track_kind { not_audio, non_empty, valid_empty_shell, malformed };
        const auto classify_audio_track = [](std::span<const uint8_t> data, const file_record& file, const track_record& t) -> audio_track_kind {
            if (std::memcmp(t.handler, "soun", 4U) != 0) return audio_track_kind::not_audio;
            if (t.stbl_start == t.stbl_end)
                return t.media_duration == 0U ? audio_track_kind::valid_empty_shell : audio_track_kind::malformed;
            isobmff_sample_table_layout table{};
            uint64_t bad = 0U;
            if (inspect_isobmff_strict_sample_table(data, t.stbl_box_start, t.stbl_end, file.mdats, 0U, table, bad)) {
                if (table.sample_count > 0U) return audio_track_kind::non_empty;
                return t.media_duration == 0U ? audio_track_kind::valid_empty_shell : audio_track_kind::malformed;
            }
            if (t.media_duration != 0U) return audio_track_kind::malformed;
            static_boxes stbl_children;
            if (!children_of(data, t.stbl_start, t.stbl_end, stbl_children)) return audio_track_kind::malformed;
            size_t stsd_count = 0U, stts_count = 0U, stsc_count = 0U, stsz_count = 0U, chunk_table_count = 0U;
            for (const auto& box : stbl_children) {
                const size_t body = box.start + box.header_size;
                const size_t body_len = box.size - box.header_size;
                if (box_type(data, box.start, "stsd")) {
                    ++stsd_count;
                } else if (box_type(data, box.start, "stts")) {
                    if (body_len != 8U || read_u32(data.data() + body) != 0U || read_u32(data.data() + body + 4U) != 0U)
                        return audio_track_kind::malformed;
                    ++stts_count;
                } else if (box_type(data, box.start, "stsc")) {
                    if (body_len != 8U || read_u32(data.data() + body) != 0U || read_u32(data.data() + body + 4U) != 0U)
                        return audio_track_kind::malformed;
                    ++stsc_count;
                } else if (box_type(data, box.start, "stsz")) {
                    if (body_len != 12U || read_u32(data.data() + body) != 0U || read_u32(data.data() + body + 8U) != 0U)
                        return audio_track_kind::malformed;
                    ++stsz_count;
                } else if (box_type(data, box.start, "stco") || box_type(data, box.start, "co64")) {
                    if (body_len != 8U || read_u32(data.data() + body) != 0U || read_u32(data.data() + body + 4U) != 0U)
                        return audio_track_kind::malformed;
                    ++chunk_table_count;
                } else {
                    return audio_track_kind::malformed;
                }
            }
            return (stsd_count == 1U && stts_count == 1U && stsc_count == 1U && stsz_count == 1U && chunk_table_count == 1U)
                ? audio_track_kind::valid_empty_shell
                : audio_track_kind::malformed;
        };
        const track_record *sa = nullptr, *ta = nullptr;
        for (const auto& t : input.tracks) {
            const auto kind = classify_audio_track(source, input, t);
            if (kind == audio_track_kind::malformed) return false;
            if (kind == audio_track_kind::non_empty && !sa) sa = &t;
        }
        for (const auto& t : target.tracks) {
            const auto kind = classify_audio_track(stage, target, t);
            if (kind == audio_track_kind::malformed) return false;
            if (kind == audio_track_kind::non_empty && !ta) ta = &t;
        }
        if ((sa == nullptr) != (ta == nullptr)) return false;
        // Existing target must contain only the transformed main pair (ignoring verified empty 0-sample audio shells).
        // Malformed soun tracks fail closed above; do not infer how an unrelated target graph should be merged.
        size_t non_empty_target_tracks = 0U;
        for (const auto& t : target.tracks) {
            if (&t == tv || &t == ta) { ++non_empty_target_tracks; continue; }
            if (classify_audio_track(stage, target, t) == audio_track_kind::valid_empty_shell) continue;
            return false;
        }
        if (non_empty_target_tracks != (ta ? 2U : 1U)) return false;
        // Build movie from stage's moov while stripping any empty 0-sample soun
        // shell tracks so they cannot collide on track_id or break final track
        // count verification.
        std::vector<uint8_t> movie;
        movie.reserve(target.moov_end - target.moov_start);
        movie.insert(movie.end(), stage.begin() + target.moov_start,
            stage.begin() + target.moov_start + target.moov_header_size);
        static_boxes target_moov_children;
        if (!children_of(stage, target.moov_start + target.moov_header_size, target.moov_end, target_moov_children))
            return false;
        const auto is_dropped_empty_target_audio = [&](size_t child_start, size_t child_end) noexcept {
            for (const auto& t : target.tracks) {
                if (&t == tv || &t == ta) continue;
                if (t.start == child_start && t.end == child_end) return true;
            }
            return false;
        };
        size_t tv_movie_start = 0U, tv_movie_size = 0U;
        size_t ta_movie_start = 0U, ta_movie_size = 0U;
        bool found_tv_in_movie = false, found_ta_in_movie = false;
        for (const auto& c : target_moov_children) {
            if (box_type(stage, c.start, "trak") && is_dropped_empty_target_audio(c.start, c.start + c.size))
                continue;
            const size_t dest_start = movie.size();
            if (c.start == tv->start && c.start + c.size == tv->end) {
                tv_movie_start = dest_start;
                tv_movie_size = c.size;
                found_tv_in_movie = true;
            }
            if (ta && c.start == ta->start && c.start + c.size == ta->end) {
                ta_movie_start = dest_start;
                ta_movie_size = c.size;
                found_ta_in_movie = true;
            }
            movie.insert(movie.end(), stage.begin() + c.start, stage.begin() + c.start + c.size);
        }
        if (!found_tv_in_movie || (ta && !found_ta_in_movie) || movie.size() > UINT32_MAX) return false;
        write_u32(movie.data(), uint32_t(movie.size()));
        const auto assign_id = [&](size_t trak_start, size_t trak_size, uint32_t id) {
            isobmff_box_header trak_h{}, h{}; size_t at = 0;
            if (!try_read_box_header(movie.data(), trak_start, trak_start + trak_size, trak_h) ||
                !unique_child(movie, trak_start + trak_h.header_size, trak_start + trak_size, "tkhd", h, at)) return false;
            const size_t body = at + h.header_size;
            const size_t field = body + (movie[body] == 0U ? 12U : 20U);
            if (movie[body] > 1U || field + 4U > at + h.size) return false;
            write_u32(movie.data() + field, id); return true;
        };
        if (!assign_id(tv_movie_start, tv_movie_size, sv->track_id) ||
            (ta && !assign_id(ta_movie_start, ta_movie_size, sa->track_id))) return false;
        // Carry movie-level offset-free ordinary metadata. Its eligibility is
        // checked structurally; arbitrary unknown graphs are not relocated.
        static_boxes metadata;
        if (!static_inventory(source,input.moov_start+input.moov_header_size,input.moov_end,
                false,metadata,false,true,true)) return false;
        std::vector<uint8_t> mapped_movie;
        if (!rewrite_static_parent(source,metadata,movie,0U,movie.size(),nullptr,nullptr,mapped_movie)) return false;
        movie.swap(mapped_movie);
        isobmff_box_header source_mvhd{},target_mvhd{};size_t source_m=0,target_m=0;
        std::vector<uint8_t> mapped_mvhd,movie_with_header;
        if(!unique_child(source,input.moov_start+input.moov_header_size,input.moov_end,"mvhd",source_mvhd,source_m)||
            !unique_child(movie,8U,movie.size(),"mvhd",target_mvhd,target_m)||
            !mapped_timed_header(source,source_mvhd,movie,target_mvhd,mapped_mvhd)||
            !replace_child_bytes(movie,isobmff_box_header{0U,movie.size(),8U},target_mvhd,mapped_mvhd,movie_with_header))return false;
        movie.swap(movie_with_header);
        std::vector<const track_record*> selected_additional;
        std::vector<uint32_t> kept_track_ids{sv->track_id};
        if (sa) kept_track_ids.push_back(sa->track_id);
        for (const auto& t : input.tracks) {
            if (&t == sv || &t == sa) continue;
            if (std::memcmp(t.handler, "vide", 4U) == 0) return false;
            if (std::memcmp(t.handler, "soun", 4U) == 0) {
                const auto kind = classify_audio_track(source, input, t);
                if (kind == audio_track_kind::malformed) return false;
                if (kind == audio_track_kind::valid_empty_shell) continue;
            } else if (t.is_mebx || std::memcmp(t.handler, "mdir", 4U) == 0) {
                continue;
            } else if (std::memcmp(t.handler, "meta", 4U) == 0) {
                auto observed = t;
                if (!copy_opaque_timed_track(source, observed, input.mdats)) continue;
            } else if (std::memcmp(t.handler, "auxv", 4U) != 0) {
                // Non-AV track handlers (e.g., QuickTime tmcd/text/sbtl/hint) are
                // outside the Neutral video handler allowlist (vide/soun/meta/auxv)
                // and would otherwise be rejected by observe_target_video.
                continue;
            }
            selected_additional.push_back(&t);
            kept_track_ids.push_back(t.track_id);
        }
        const auto is_kept_track_id = [&](uint32_t id) noexcept {
            return std::find(kept_track_ids.begin(), kept_track_ids.end(), id) != kept_track_ids.end();
        };
        const auto build_filtered_tref = [&](std::span<const uint8_t> container, const isobmff_box_header& tref_box, std::vector<uint8_t>& out_tref) -> bool {
            out_tref.clear();
            static_boxes ref_children;
            if (!children_of(container, tref_box.start + tref_box.header_size, tref_box.start + tref_box.size, ref_children))
                return false;
            std::vector<uint8_t> kept_children;
            for (const auto& r : ref_children) {
                const size_t body_len = r.size - r.header_size;
                if (body_len == 0U || (body_len % 4U) != 0U) return false;
                bool all_kept = true;
                for (size_t pos = r.start + r.header_size; pos < r.start + r.size; pos += 4U) {
                    if (!is_kept_track_id(read_u32(container.data() + pos))) { all_kept = false; break; }
                }
                if (all_kept)
                    kept_children.insert(kept_children.end(), container.begin() + r.start, container.begin() + r.start + r.size);
            }
            if (kept_children.empty()) return true;
            const uint64_t total = 8U + kept_children.size();
            if (total > UINT32_MAX) return false;
            out_tref.resize(8U);
            write_u32(out_tref.data(), uint32_t(total));
            std::memcpy(out_tref.data() + 4U, "tref", 4U);
            out_tref.insert(out_tref.end(), kept_children.begin(), kept_children.end());
            return true;
        };
        for (const auto* original : {sv,sa}) {
            if(!original)continue;
            static_boxes source_children,ordinary;
            std::vector<uint8_t> filtered_tref;
            bool seen_tref = false;
            if(!children_of(source,original->start+8U,original->end,source_children))return false;
            for(const auto& c:source_children) {
                if(box_type(source,c.start,"tref")) {
                    if(seen_tref||!build_filtered_tref(source,c,filtered_tref))return false;
                    seen_tref = true;
                }
                else if(box_type(source,c.start,"udta")||box_type(source,c.start,"meta")||box_type(source,c.start,"uuid")||box_type(source,c.start,"tapt")) {
                    if(!box_type(source,c.start,"uuid")&&!offset_free_static(source,c,true))return false;
                    ordinary.push_back(c);
                }
            }
            static_boxes movie_children;if(!children_of(movie,8U,movie.size(),movie_children))return false;
            bool located=false;
            for(const auto& c:movie_children)if(box_type(movie,c.start,"trak")) {
                isobmff_box_header h{};size_t at=0;uint32_t id=0;
                if(!unique_child(movie,c.start+c.header_size,c.start+c.size,"tkhd",h,at)||!read_track_id(movie,h,id))return false;
                if(id!=original->track_id)continue;
                std::vector<uint8_t> merged_track,merged_movie,mapped_headers,current_tkhd;
                isobmff_box_header original_header{};
                if(!try_read_box_header(source.data(),original->start,original->end,original_header)||
                    !map_header_parent(source,original_header,movie,c,mapped_headers)||
                    !timed_header(movie,h,current_tkhd,false))return false;
                isobmff_box_header mapped_tkhd{};size_t mapped_at=0;
                if(!unique_child(mapped_headers,8U,mapped_headers.size(),"tkhd",mapped_tkhd,mapped_at)||mapped_tkhd.size<44U||current_tkhd.size()<44U)return false;
                // Keep target display matrix/dimensions after physical rotation;
                // creation dates, language, layer, alternate group and volume
                // remain source-owned ordinary header information.
                std::memcpy(mapped_headers.data()+mapped_at+mapped_tkhd.size-44U,current_tkhd.data()+current_tkhd.size()-44U,44U);
                if(!normalize_mapped_track_handler_names(source,*original,mapped_headers,source_qt,target_qt)||
                    !rewrite_static_parent(source,ordinary,mapped_headers,0U,mapped_headers.size(),nullptr,nullptr,merged_track))return false;
                // Strip any pre-existing tref from stage before conditionally appending
                // source's filtered_tref so stage cannot leave stale or duplicate tref boxes.
                static_boxes merged_children;
                if (!children_of(merged_track, 8U, merged_track.size(), merged_children)) return false;
                if (std::any_of(merged_children.begin(), merged_children.end(),
                        [&](const isobmff_box_header& mc) { return box_type(merged_track, mc.start, "tref"); })) {
                    std::vector<uint8_t> without_tref(merged_track.begin(), merged_track.begin() + 8U);
                    for (const auto& mc : merged_children) {
                        if (!box_type(merged_track, mc.start, "tref"))
                            without_tref.insert(without_tref.end(), merged_track.begin() + mc.start,
                                merged_track.begin() + mc.start + mc.size);
                    }
                    if (without_tref.size() > UINT32_MAX) return false;
                    write_u32(without_tref.data(), uint32_t(without_tref.size()));
                    merged_track.swap(without_tref);
                }
                if(!filtered_tref.empty()) {
                    if(merged_track.size()<8U||merged_track.size()>UINT32_MAX-filtered_tref.size())return false;
                    merged_track.insert(merged_track.end(),filtered_tref.begin(),filtered_tref.end());
                    write_u32(merged_track.data(),uint32_t(merged_track.size()));
                }
                if(original==sv&&(rotation==90U||rotation==270U)) {
                    isobmff_box_header aperture{};size_t ap=0;
                    if(!unique_child(merged_track,8U,merged_track.size(),"tapt",aperture,ap,false))return false;
                    if(aperture.size) {
                        static_boxes sizes;if(!children_of(merged_track,ap+aperture.header_size,ap+aperture.size,sizes))return false;
                        for(const auto& size:sizes) {
                            if(size.size!=size.header_size+12U)return false;
                            const size_t width=size.start+size.header_size+4U;
                            const auto w=read_u32(merged_track.data()+width),height=read_u32(merged_track.data()+width+4U);
                            write_u32(merged_track.data()+width,height);write_u32(merged_track.data()+width+4U,w);
                        }
                    }
                }
                if(!replace_child_bytes(movie,isobmff_box_header{0U,movie.size(),8U},c,merged_track,merged_movie))return false;
                movie.swap(merged_movie);located=true;break;
            }
            if(!located)return false;
        }
        std::vector<std::pair<const track_record*,std::vector<uint8_t>>> copied;
        uint64_t payload_size=0;
        uint32_t max_id=std::max(sv->track_id,sa?sa->track_id:0U);
        for (const auto* tp : selected_additional) {
            const auto& t = *tp;
            auto record=t; uint64_t bad=0;
            if (!inspect_isobmff_strict_sample_table(source,t.stbl_box_start,t.stbl_end,input.mdats,0U,record.sample_table,bad)) return false;
            std::vector<uint8_t> bytes(source.begin()+t.start,source.begin()+t.end);
            if (!rebase_track_movie_durations(bytes,input.movie_time_scale,target.movie_time_scale)) return false;
            track_record local{};local.end=bytes.size();auto normalized=bytes;
            if(!normalize_track_handler_names(bytes,local,source_qt,target_qt,normalized))return false;
            bytes.swap(normalized);
            // Filter any tref inside a kept additional track so it cannot dangle onto a dropped track.
            isobmff_box_header trak_hdr{};
            if (!try_read_box_header(bytes.data(), 0U, bytes.size(), trak_hdr) || trak_hdr.size != bytes.size()) return false;
            static_boxes trak_children;
            if (!children_of(bytes, trak_hdr.header_size, bytes.size(), trak_children)) return false;
            bool additional_seen_tref = false;
            bool rebuilt_additional = false;
            std::vector<uint8_t> rebuilt_bytes;
            for (const auto& tc : trak_children) {
                if (!box_type(bytes, tc.start, "tref")) continue;
                if (additional_seen_tref) return false;
                additional_seen_tref = true;
                std::vector<uint8_t> kept_tref;
                if (!build_filtered_tref(bytes, tc, kept_tref)) return false;
                if (kept_tref.size() != tc.size ||
                    !std::equal(kept_tref.begin(), kept_tref.end(), bytes.begin() + tc.start)) {
                    const uint64_t new_size = uint64_t(bytes.size()) - tc.size + kept_tref.size();
                    if (trak_hdr.header_size != 8U || new_size > UINT32_MAX) return false;
                    rebuilt_bytes.reserve(size_t(new_size));
                    rebuilt_bytes.insert(rebuilt_bytes.end(), bytes.begin(), bytes.begin() + tc.start);
                    rebuilt_bytes.insert(rebuilt_bytes.end(), kept_tref.begin(), kept_tref.end());
                    rebuilt_bytes.insert(rebuilt_bytes.end(), bytes.begin() + tc.start + tc.size, bytes.end());
                    write_u32(rebuilt_bytes.data(), uint32_t(new_size));
                    rebuilt_additional = true;
                }
            }
            if (rebuilt_additional) bytes.swap(rebuilt_bytes);
            for (const auto& c:record.sample_table.chunks)
                if (!safe_add_u64(payload_size,c.size,payload_size)) return false;
            max_id=std::max(max_id,t.track_id);
            copied.emplace_back(&t,std::move(bytes));
        }
        uint64_t expanded_size=movie.size();
        for(const auto& item:copied) if(!safe_add_u64(expanded_size,item.second.size(),expanded_size))return false;
        if (expanded_size>UINT32_MAX || max_id==UINT32_MAX) return false;
        const int64_t growth=int64_t(expanded_size)-int64_t(target.moov_end-target.moov_start);
        if (growth && !shift_chunk_offsets(movie,0U,target.moov_end,growth)) return false;
        const size_t tail_split=trailing_top_metadata_split(stage,target.moov_end);
        uint64_t payload_at=0;
        const uint64_t header=payload_size<=UINT32_MAX-8U?8U:16U;
        if (growth < 0 && uint64_t(-growth)>tail_split) return false;
        if(growth<0)payload_at=tail_split-uint64_t(-growth);
        else if(!safe_add_u64(tail_split,uint64_t(growth),payload_at))return false;
        if(!safe_add_u64(payload_at,header,payload_at))return false;
        std::vector<uint8_t> payload;
        if(payload_size>SIZE_MAX || payload_size>payload.max_size())return false;
        payload.reserve(size_t(payload_size));
        for(auto& [t,bytes]:copied) {
            isobmff_box_header trak_h{},mdia_h{},minf_h{},stbl_h{};
            size_t mdia_at=0,minf_at=0,stbl_at=0;
            if(!try_read_box_header(bytes.data(),0U,bytes.size(),trak_h)||trak_h.size!=bytes.size()||
                !unique_child(bytes,trak_h.header_size,bytes.size(),"mdia",mdia_h,mdia_at)||
                !unique_child(bytes,mdia_at+mdia_h.header_size,mdia_at+mdia_h.size,"minf",minf_h,minf_at)||
                !unique_child(bytes,minf_at+minf_h.header_size,minf_at+minf_h.size,"stbl",stbl_h,stbl_at))return false;
            isobmff_sample_table_layout table{}; uint64_t bad=0;
            if(!inspect_isobmff_strict_sample_table(bytes,stbl_at,stbl_at+stbl_h.size,input.mdats,0U,table,bad))return false;
            for(size_t i=0;i<table.chunks.size();++i) {
                const auto& c=table.chunks[i];
                const size_t field=table.chunk_offsets_entries_start+i*table.chunk_offset_width;
                if(field>bytes.size()||bytes.size()-field<table.chunk_offset_width)return false;
                if(table.chunk_offset_width==4U){if(payload_at>UINT32_MAX)return false;write_u32(bytes.data()+field,uint32_t(payload_at));}
                else write_u64(bytes.data()+field,payload_at);
                if(c.offset>source.size()||c.size>source.size()-c.offset||!safe_add_u64(payload_at,c.size,payload_at))return false;
                payload.insert(payload.end(),source.begin()+size_t(c.offset),source.begin()+size_t(c.offset+c.size));
            }
            movie.insert(movie.end(),bytes.begin(),bytes.end());
        }
        if(movie.size()>UINT32_MAX)return false;
        write_u32(movie.data(),uint32_t(movie.size()));
        isobmff_box_header mv{}; size_t m=0;
        if(!unique_child(movie,8U,movie.size(),"mvhd",mv,m)||mv.size<mv.header_size+4U)return false;
        const auto version=movie[m+mv.header_size];
        const size_t next=m+mv.header_size+(version==0U?96U:108U);
        if(version>1U||next+4U>m+mv.size)return false;
        write_u32(movie.data()+next,max_id+1U);
        // Movie duration is the maximum edited duration of every final track.
        uint64_t duration=0;
        static_boxes children;
        if(!children_of(movie,8U,movie.size(),children))return false;
        for(const auto& c:children)if(box_type(movie,c.start,"trak")) {
            isobmff_box_header h{};size_t k=0;
            if(!unique_child(movie,c.start+c.header_size,c.start+c.size,"tkhd",h,k)||h.size<h.header_size+4U)return false;
            const auto v=movie[k+h.header_size];const size_t f=k+h.header_size+(v?28U:20U);
            if(v>1U||f+(v?8U:4U)>k+h.size)return false;
            duration=std::max(duration,v?read_u64(movie.data()+f):uint64_t(read_u32(movie.data()+f)));
        }
        const size_t dur=m+mv.header_size+(version?24U:16U);
        if(!write_movie_duration_field(movie.data()+dur,version?8U:4U,duration))return false;
        output.insert(output.end(),stage.begin(),stage.begin()+target.moov_start);
        output.insert(output.end(),movie.begin(),movie.end());
        output.insert(output.end(),stage.begin()+target.moov_end,stage.begin()+tail_split);
        if(!payload.empty()) {
            const size_t at=output.size();output.resize(at+size_t(header));
            write_u32(output.data()+at,header==8U?uint32_t(payload.size()+8U):1U);
            std::memcpy(output.data()+at+4U,"mdat",4U);
            if(header==16U)write_u64(output.data()+at+8U,payload.size()+16U);
            output.insert(output.end(),payload.begin(),payload.end());
        }
        output.insert(output.end(),stage.begin()+tail_split,stage.end());
        // Carry already-cleaned top-level ordinary owners. No payload is
        // interpreted as a path or as further mutation authority.
        static_boxes top_source,top_target;
        if(!children_of(source,0U,source.size(),top_source)||!children_of(output,0U,output.size(),top_target))return false;
        for(const auto& owner:top_source) {
            if(!box_type(source,owner.start,"uuid")&&!box_type(source,owner.start,"meta")&&!box_type(source,owner.start,"udta"))continue;
            if((box_type(source,owner.start,"uuid")?owner.size<owner.header_size+16U:!offset_free_static(source,owner,true))||read_u32(source.data()+owner.start)==0U)return false;
            bool exists=false;
            for(const auto& current:top_target)if(same_metadata_key(source,owner,output,current)) {
                if(owner.size!=current.size||!std::equal(source.begin()+owner.start,source.begin()+owner.start+owner.size,output.begin()+current.start))return false;
                exists=true;
            }
            if(!exists)output.insert(output.end(),source.begin()+owner.start,source.begin()+owner.start+owner.size);
        }
        file_record final{};
        if(!parse_file(output,final)||final.tracks.size()!=kept_track_ids.size())return false;
        isobmff_track_graph graph{};
        if(!inspect_isobmff_track_graph(std::span<const uint8_t>(output).subspan(final.moov_start,final.moov_end-final.moov_start),graph))return false;
        for(const auto* tp:selected_additional) {
            const auto& t=*tp;
            const auto found=std::find_if(final.tracks.begin(),final.tracks.end(),[&](const auto& f){return f.track_id==t.track_id;});
            if(found==final.tracks.end())return false;
            auto before=t,after=*found;uint64_t bad=0;
            if(!inspect_isobmff_strict_sample_table(source,t.stbl_box_start,t.stbl_end,input.mdats,0U,before.sample_table,bad)||
                !inspect_isobmff_strict_sample_table(output,found->stbl_box_start,found->stbl_end,final.mdats,0U,after.sample_table,bad)||
                !compare_payloads(source,before,output,after))return false;
        }
        return true;
    } catch (...) {output.clear();return false;}
}

} // namespace lpb::media
