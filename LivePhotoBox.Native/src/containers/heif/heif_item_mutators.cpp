#include "containers/heif/heif_graph_internal.h"

using namespace lpb;
using lpb::containers::heif_graph_error;

using namespace lpb::containers::heif_detail;

namespace lpb::containers {
bool repair_display_item_ids(std::span<const uint8_t> input,std::vector<uint32_t>& ids,std::string& error) noexcept {
    try {
        xmp_rewrite_graph graph;if(!parse_xmp_rewrite_graph(input,graph,error))return false;
        std::set<uint32_t> selected{graph.primary};
        for(const auto& ref:graph.references)if((ref.type=="auxl"||ref.type=="thmb")&&
            std::find(ref.targets.begin(),ref.targets.end(),graph.primary)!=ref.targets.end()) {
            if(ref.targets.size()!=1){error="Samsung image is shared across owners.";return false;}selected.insert(ref.from);
        }
        ids.assign(selected.begin(),selected.end());return true;
    }catch(...){error="HEIF display owner selection failed.";return false;}
}

bool replace_repair_encoded_items(std::vector<uint8_t>& input,const std::vector<heif_repair_encoded_item>& items,std::string& error) noexcept {
    try {
        if(items.empty())return true;
        xmp_rewrite_graph graph;if(!parse_xmp_rewrite_graph(input,graph,error))return false;
        const std::vector<uint8_t> original=input;
        const auto fail=[&](const char* message){error=message;return false;};
        const locator_box* iprp=nullptr;
        for(const auto& child:graph.children)if(is_type(child,"iprp"))iprp=&child;
        if(!iprp)return fail("HEIF repair needs complete item properties.");
        std::vector<locator_box> children;if(!parse_children_strict(input.data(),iprp->body_start,iprp->start+iprp->size,children))return false;
        const locator_box *ipco=nullptr,*ipma=nullptr;
        for(const auto& child:children){if(is_type(child,"ipco"))ipco=&child;if(is_type(child,"ipma"))ipma=&child;}
        if(!ipco||!ipma)return false;
        std::vector<locator_box> properties;
        std::vector<ipma_entry> associations;
        if(!parse_children_strict(input.data(),ipco->body_start,ipco->start+ipco->size,properties)||!parse_ipma(input,*ipma,associations,error))return false;
        std::vector<uint8_t> property_payload(input.begin()+ipco->body_start,input.begin()+ipco->start+ipco->size),payload;
        std::set<uint32_t> selected;std::map<uint32_t,std::vector<uint8_t>> coded;
        size_t property_count=properties.size();
        for(const auto& replacement:items) {
            const auto* old=find_item(graph.items,replacement.id);
            if(!old||!selected.insert(replacement.id).second||graph.item_protection.at(replacement.id)||
                (old->type!=0x68766331u&&old->type!=0x67726964u))return fail("HEIF encoded replacement has an unbound image owner.");
            xmp_rewrite_graph donor;
            if(!parse_xmp_rewrite_graph(replacement.encoded,donor,error))return false;
            const auto* image=find_item(donor.items,donor.primary);
            if(!image||image->type!=0x68766331u)return fail("HEIF repair encoder must provide one complete HEVC raster.");
            for(const auto& loc:donor.locations)if(loc.id==donor.primary)for(const auto& extent:loc.extents) {
                const size_t at=static_cast<size_t>(extent.offset+(loc.method?donor.idat.body_start:0));
                coded[replacement.id].insert(coded[replacement.id].end(),replacement.encoded.begin()+at,replacement.encoded.begin()+at+static_cast<size_t>(extent.length));
            }
            if(coded[replacement.id].empty())return false;
            auto target=std::find_if(associations.begin(),associations.end(),[&](const auto& row){return row.item_id==replacement.id;});
            if(target==associations.end())return false;
            std::vector<uint16_t> kept;
            for(const auto association:target->associations){const size_t index=association&0x7fff;
                if(!index||index>properties.size())return false;const auto& property=properties[index-1];
                if(is_type(property,"clap"))return fail("Samsung HEIF repair cannot discard a clean-aperture crop.");
                if(!is_type(property,"ispe")&&!is_type(property,"hvcC")&&!is_type(property,"pixi")&&!is_type(property,"irot")&&!is_type(property,"imir"))kept.push_back(association);
            }
            const locator_box* diprp=nullptr;for(const auto& child:donor.children)if(is_type(child,"iprp"))diprp=&child;
            std::vector<locator_box> donor_children,donor_props;std::vector<ipma_entry> donor_assoc;
            if(!diprp||!parse_children_strict(replacement.encoded.data(),diprp->body_start,diprp->start+diprp->size,donor_children))return false;
            const locator_box *dco=nullptr,*dma=nullptr;for(const auto& child:donor_children){if(is_type(child,"ipco"))dco=&child;if(is_type(child,"ipma"))dma=&child;}
            if(!dco||!dma||!parse_children_strict(replacement.encoded.data(),dco->body_start,dco->start+dco->size,donor_props)||!parse_ipma(replacement.encoded,*dma,donor_assoc,error))return false;
            bool codec=false,size=false;
            for(const auto& row:donor_assoc)if(row.item_id==donor.primary)for(const auto association:row.associations){const size_t index=association&0x7fff;
                if(!index||index>donor_props.size())return false;const auto& property=donor_props[index-1];
                if(!is_type(property,"hvcC")&&!is_type(property,"ispe")&&!is_type(property,"pixi"))continue;
                if(++property_count>32767)return false;
                property_payload.insert(property_payload.end(),replacement.encoded.begin()+property.start,replacement.encoded.begin()+property.start+property.size);
                kept.push_back(static_cast<uint16_t>(property_count)|(association&0x8000));codec|=is_type(property,"hvcC");size|=is_type(property,"ispe");
            }
            if(!codec||!size)return false;target->associations=std::move(kept);
        }
        std::vector<uint8_t> new_ipco,new_ipma,new_iprp,new_iinf,new_iref,new_iloc,new_meta;
        if(!make_box("ipco",property_payload,new_ipco)||!build_ipma(associations,new_ipma)||
            !rebuild_parent(input,*iprp,iprp->body_start,{{"ipco",&new_ipco},{"ipma",&new_ipma}},new_iprp,error))return false;
        payload.assign(input.begin()+graph.iinf.body_start,input.begin()+graph.iinf.start+graph.iinf.size);
        const size_t count_width=input[graph.iinf.body_start]?4:2;std::vector<locator_box> infes;
        if(!parse_children_strict(input.data(),graph.iinf.body_start+4+count_width,graph.iinf.start+graph.iinf.size,infes))return false;
        for(const auto& infe:infes){const size_t width=input[infe.body_start]==2?2:4;const size_t at=infe.body_start+4;
            const uint32_t id=width==2?read_be16u(input.data()+at):read_be32u(input.data()+at);
            if(selected.contains(id))std::memcpy(payload.data()+at+width+2-graph.iinf.body_start,"hvc1",4);
        }
        if(!make_box("iinf",payload,new_iinf))return false;
        if(graph.has_iref){payload.assign(input.begin()+graph.iref.body_start,input.begin()+graph.iref.body_start+4);std::vector<locator_box> refs;
            if(!parse_children_strict(input.data(),graph.iref.body_start+4,graph.iref.start+graph.iref.size,refs))return false;
            for(const auto& ref:refs){const auto id=input[graph.iref.body_start]?read_be32u(input.data()+ref.body_start):read_be16u(input.data()+ref.body_start);
                if(is_type(ref,"dimg")&&selected.contains(id))continue;
                payload.insert(payload.end(),input.begin()+ref.start,input.begin()+ref.start+ref.size);}
            if(!make_box("iref",payload,new_iref))return false;
        }
        auto locations=graph.locations;
        for(auto& loc:locations)if(selected.contains(loc.id)){
            for(const auto& extent:loc.extents){const size_t at=static_cast<size_t>(extent.offset+(loc.method?graph.idat.body_start:0));
                std::fill(input.begin()+at,input.begin()+at+static_cast<size_t>(extent.length),uint8_t{});}
            loc.method=0;loc.extents={{0,coded.at(loc.id).size(),0}};
        }
        const auto build_iloc=[&](){std::vector<uint8_t> data{2,0,0,0,0x88,0x08};append_u32(data,static_cast<uint32_t>(locations.size()));
            for(const auto& loc:locations){append_u32(data,loc.id);append_u16(data,loc.method);append_u16(data,0);append_u16(data,static_cast<uint16_t>(loc.extents.size()));
                for(const auto& extent:loc.extents){append_u64_xmp(data,extent.index);append_u64_xmp(data,extent.offset);append_u64_xmp(data,extent.length);}}
            return make_box("iloc",data,new_iloc);};
        size_t idat_body{};
        const auto build_meta=[&](){std::vector<uint8_t> data(4,0);for(const auto& child:graph.children){
            const auto* change=is_type(child,"iinf")?&new_iinf:is_type(child,"iloc")?&new_iloc:is_type(child,"iprp")?&new_iprp:is_type(child,"iref")?&new_iref:nullptr;
            if(is_type(child,"idat"))idat_body=graph.meta.start+8+data.size()+child.header_size;
            if(change)data.insert(data.end(),change->begin(),change->end());else data.insert(data.end(),input.begin()+child.start,input.begin()+child.start+child.size);}
            return make_box("meta",data,new_meta);};
        if(!build_iloc()||!build_meta())return false;
        const uint64_t old_end=graph.meta.start+graph.meta.size,new_end=graph.meta.start+new_meta.size();
        size_t append_at=input.size()-graph.meta.size+new_meta.size()+8;
        for(auto& loc:locations)if(selected.contains(loc.id)){loc.extents[0].offset=append_at;append_at+=coded.at(loc.id).size();}
            else if(!loc.method)for(auto& extent:loc.extents){
                if(graph.has_idat&&extent.offset>=graph.idat.body_start&&extent.offset<graph.idat.start+graph.idat.size)extent.offset=idat_body+extent.offset-graph.idat.body_start;
                else if(extent.offset>=old_end)extent.offset=new_end+extent.offset-old_end;
            }
        if(!build_iloc()||!build_meta())return false;
        std::vector<uint8_t> output(input.begin(),input.begin()+graph.meta.start);
        output.insert(output.end(),new_meta.begin(),new_meta.end());output.insert(output.end(),input.begin()+old_end,input.end());
        std::vector<uint8_t> mdat;for(const auto& loc:locations)if(selected.contains(loc.id))mdat.insert(mdat.end(),coded.at(loc.id).begin(),coded.at(loc.id).end());
        std::vector<uint8_t> box;if(!make_box("mdat",mdat,box))return false;output.insert(output.end(),box.begin(),box.end());
        xmp_rewrite_graph checked;if(!parse_xmp_rewrite_graph(output,checked,error)||checked.items.size()!=graph.items.size())return false;
        for(const auto& loc:checked.locations)if(!selected.contains(loc.id)) {
            const auto old=std::find_if(graph.locations.begin(),graph.locations.end(),[&](const auto& row){return row.id==loc.id;});
            if(old==graph.locations.end()||old->extents.size()!=loc.extents.size())return false;
            for(size_t i=0;i<loc.extents.size();++i){const auto& a=old->extents[i];const auto& b=loc.extents[i];
                const size_t before=static_cast<size_t>(a.offset+(old->method?graph.idat.body_start:0));const size_t after=static_cast<size_t>(b.offset+(loc.method?checked.idat.body_start:0));
                if(a.length!=b.length||!std::equal(original.begin()+before,original.begin()+before+static_cast<size_t>(a.length),output.begin()+after))return fail("HEIF repair changed unrelated item bytes.");}
        }
        input=std::move(output);return true;
    }catch(...){error="HEIF physical item replacement failed.";return false;}
}

bool strip_primary_thumbnails(std::vector<uint8_t>& input, bool& changed,
    std::string& error) noexcept {
    changed = false; error.clear();
    try {
        const auto fail = [&](const char* why) { error = why; return false; };
        xmp_rewrite_graph graph;
        if (!parse_xmp_rewrite_graph(input, graph, error)) return false;
        std::set<uint32_t> removed;
        for (const auto& ref : graph.references) if (ref.type == "thmb" &&
            std::find(ref.targets.begin(), ref.targets.end(), graph.primary) != ref.targets.end()) {
            if (ref.targets.size() != 1) return fail("HEIF thumbnail is shared by multiple owners.");
            removed.insert(ref.from);
        }
        if (removed.empty()) return true;
        // Expand only explicit derived-image and exclusively owned metadata edges.
        bool expanded = true;
        while (expanded) {
            expanded = false;
            for (const auto& ref : graph.references) {
                if (ref.type == "dimg" && removed.contains(ref.from))
                    for (const auto id : ref.targets) expanded |= removed.insert(id).second;
                if (ref.type == "cdsc" && std::any_of(ref.targets.begin(), ref.targets.end(),
                        [&](uint32_t id) { return removed.contains(id); })) {
                    if (ref.targets.size() != 1) return fail("HEIF thumbnail metadata is shared.");
                    expanded |= removed.insert(ref.from).second;
                }
            }
        }
        if (removed.contains(graph.primary)) return fail("HEIF thumbnail aliases primary content.");
        for (const auto id : removed) {
            const auto* item = find_item(graph.items, id);
            if (!item || graph.item_protection.at(id)) return fail("Protected HEIF thumbnail cannot be removed.");
            if (item->type != 0x68766331u && item->type != 0x67726964u && item->type != 0x6a706567u &&
                item->type != 0x45786966u && item->type != 0x6d696d65u)
                return fail("HEIF thumbnail dependency has an unsupported role.");
            if (std::none_of(graph.locations.begin(), graph.locations.end(),
                    [&](const auto& loc) { return loc.id == id; }))
                return fail("HEIF thumbnail lacks a bounded storage location.");
        }
        for (const auto& ref : graph.references) {
            const bool from = removed.contains(ref.from);
            const bool to = std::any_of(ref.targets.begin(), ref.targets.end(),
                [&](uint32_t id) { return removed.contains(id); });
            if (!from && !to) continue;
            const bool internal = from && std::all_of(ref.targets.begin(), ref.targets.end(),
                [&](uint32_t id) { return removed.contains(id); });
            const bool owner = from && ref.type == "thmb" && ref.targets.size() == 1 && ref.targets[0] == graph.primary;
            if ((!internal || (ref.type != "dimg" && ref.type != "cdsc")) && !owner)
                return fail("HEIF thumbnail participates in a shared or auxiliary relationship.");
        }
        const std::vector<uint8_t> original = input;
        const auto copy = [&](std::vector<uint8_t>& out, size_t a, size_t b) {
            out.insert(out.end(), original.begin() + a, original.begin() + b);
        };
        std::vector<uint8_t> iinf, iloc, iref, iprp;
        // Keep original table field widths and all non-selected entry bytes.
        std::vector<uint8_t> payload;
        const size_t count_width = input[graph.iinf.body_start] == 0 ? 2 : 4;
        copy(payload, graph.iinf.body_start, graph.iinf.body_start + 4 + count_width);
        write_be_value(payload, 4, count_width, graph.items.size() - removed.size());
        std::vector<locator_box> infes;
        if (!parse_children_strict(input.data(), graph.iinf.body_start + 4 + count_width,
            graph.iinf.start + graph.iinf.size, infes)) return false;
        for (const auto& infe : infes) {
            const size_t p = infe.body_start + 4;
            const uint32_t id = input[infe.body_start] == 2 ? read_be16u(input.data() + p) : read_be32u(input.data() + p);
            if (!removed.contains(id)) copy(payload, infe.start, infe.start + infe.size);
        }
        if (!make_box("iinf", payload, iinf)) return false;
        payload.clear();
        const size_t location_count_width = input[graph.iloc.body_start] < 2 ? 2 : 4;
        copy(payload, graph.iloc.body_start, graph.iloc.body_start + 6 + location_count_width);
        write_be_value(payload, 6, location_count_width, graph.locations.size() - removed.size());
        for (const auto& loc : graph.locations) {
            if (removed.contains(loc.id)) continue;
            // method1 offsets are relative to idat and survive relocation. A
            // method0 pointer into idat needs a separate relocation mapping.
            for (const auto& extent : loc.extents) if (!loc.method && graph.has_idat &&
                extent.offset >= graph.idat.body_start && extent.offset < graph.idat.start + graph.idat.size)
                return fail("HEIF thumbnail cleanup cannot relocate absolute idat references.");
            copy(payload, loc.table_begin, loc.table_end);
        }
        if (!make_box("iloc", payload, iloc)) return false;
        payload.clear(); copy(payload, graph.iref.body_start, graph.iref.body_start + 4);
        std::vector<locator_box> refs;
        if (!parse_children_strict(input.data(), graph.iref.body_start + 4,
            graph.iref.start + graph.iref.size, refs)) return false;
        for (const auto& ref : refs) {
            const uint32_t from = input[graph.iref.body_start] == 0
                ? read_be16u(input.data() + ref.body_start) : read_be32u(input.data() + ref.body_start);
            if (!removed.contains(from)) copy(payload, ref.start, ref.start + ref.size);
        }
        if (!make_box("iref", payload, iref)) return false;
        std::map<std::string_view, const std::vector<uint8_t>*> replacements{
            {"iinf", &iinf}, {"iloc", &iloc}, {"iref", &iref}};
        for (const auto& child : graph.children) if (is_type(child, "iprp")) {
            std::vector<locator_box> tables;
            if (!parse_children_strict(input.data(), child.body_start, child.start + child.size, tables)) return false;
            const locator_box *association = nullptr, *properties = nullptr;
            for (const auto& table : tables) {
                if (is_type(table, "ipma")) { if (association) return fail("Duplicate HEIF property association."); association = &table; }
                if (is_type(table, "ipco")) properties = &table;
            }
            if (!association || !properties) return fail("HEIF thumbnail properties are incomplete.");
            std::vector<ipma_entry> associations;
            if (!parse_ipma(input, *association, associations, error)) return false;
            std::vector<locator_box> props;
            if (!parse_children_strict(input.data(), properties->body_start, properties->start + properties->size, props)) return false;
            for (const auto& row : associations) if (removed.contains(row.item_id))
                for (const auto value : row.associations) {
                    const size_t index = value & 0x7fffu;
                    if (!index || index > props.size() || is_type(props[index - 1], "auxC"))
                        return fail("HEIF thumbnail carries auxiliary-image semantics.");
                }
            payload.clear(); copy(payload, association->body_start, association->body_start + 8);
            size_t pos = association->body_start + 8; uint32_t kept = 0;
            const size_t id_width = input[association->body_start] == 0 ? 2 : 4;
            const size_t association_width = (input[association->body_start + 3] & 1) ? 2 : 1;
            for (const auto& row : associations) {
                const size_t end = pos + id_width + 1 + row.associations.size() * association_width;
                if (!removed.contains(row.item_id)) { copy(payload, pos, end); ++kept; }
                pos = end;
            }
            write_be_value(payload, 4, 4, kept);
            std::vector<uint8_t> ipma;
            if (!make_box("ipma", payload, ipma) || !rebuild_parent(original, child, child.body_start,
                    {{"ipma", &ipma}}, iprp, error)) return false;
            replacements.emplace("iprp", &iprp);
        }
        // Erase only parser-owned, globally non-overlapping thumbnail storage.
        // parse_xmp_rewrite_graph has checked every extent against every item.
        for (const auto& loc : graph.locations) if (removed.contains(loc.id))
            for (const auto& extent : loc.extents) {
                const size_t at = static_cast<size_t>(extent.offset + (loc.method ? graph.idat.body_start : 0));
                std::fill(input.begin() + at, input.begin() + at + static_cast<size_t>(extent.length), uint8_t{});
            }
        // Use the erased input when copying idat, while keeping table bytes above.
        std::vector<uint8_t> meta;
        if (!rebuild_parent(input, graph.meta, graph.meta.body_start + 4, replacements, meta, error)) return false;
        const size_t gap = graph.meta.size - meta.size();
        if (meta.size() > graph.meta.size || gap < 8) return fail("HEIF thumbnail cleanup cannot retain container offsets.");
        append_u32(meta, static_cast<uint32_t>(gap));
        meta.insert(meta.end(), {'f','r','e','e'}); meta.resize(graph.meta.size, 0);
        write_be_value(meta, 0, 4, graph.meta.size);
        std::copy(meta.begin(), meta.end(), input.begin() + graph.meta.start);
        xmp_rewrite_graph verified;
        if (!parse_xmp_rewrite_graph(input, verified, error) || verified.items.size() + removed.size() != graph.items.size())
            return fail("HEIF thumbnail cleanup failed graph verification.");
        for (const auto& loc : verified.locations) {
            if (removed.contains(loc.id)) return fail("HEIF thumbnail identity survived cleanup.");
            const auto before = std::find_if(graph.locations.begin(), graph.locations.end(),
                [&](const auto& row) { return row.id == loc.id; });
            if (before == graph.locations.end() || loc.extents.size() != before->extents.size()) return false;
            for (size_t i = 0; i < loc.extents.size(); ++i) {
                const auto& a = before->extents[i]; const auto& b = loc.extents[i];
                const size_t old_at = static_cast<size_t>(a.offset + (before->method ? graph.idat.body_start : 0));
                const size_t new_at = static_cast<size_t>(b.offset + (loc.method ? verified.idat.body_start : 0));
                if (a.length != b.length || !std::equal(original.begin() + old_at,
                        original.begin() + old_at + static_cast<size_t>(a.length), input.begin() + new_at))
                    return fail("HEIF thumbnail cleanup changed retained item bytes.");
            }
        }
        changed = true; return true;
    } catch (...) { error = "HEIF thumbnail cleanup could not safely complete."; return false; }
}
} // namespace lpb::containers

namespace lpb::containers {
bool append_original_file_resource(std::span<const uint8_t> input,std::span<const uint8_t> original,
    std::vector<uint8_t>& output,uint32_t& item_id,std::string& error) noexcept {
    output.clear();item_id=0;error.clear();
    const auto fail=[&](const char* why){output.clear();item_id=0;error=why;return false;};
    try {
        if(original.size()<4||original.size()>32u*1024u*1024u||original[0]!=0xff||original[1]!=0xd8)
            return fail("HEIF Original transport requires a bounded whole JPEG file.");
        heif_original_file_resource previous;
        if(!observe_original_file_resource(input,previous,error))return false;
        if(previous.present)return fail("HEIF Original transport cannot duplicate an existing resource.");
        xmp_rewrite_graph graph;
        if(!parse_xmp_rewrite_graph(input,graph,error))return false;
        std::set<uint32_t> ids;for(const auto& item:graph.items)ids.insert(item.id);
        uint32_t added=1;while(ids.count(added)&&added<UINT32_MAX)++added;
        if(ids.count(added)||graph.items.size()>=65535||
            (graph.has_iref&&input[graph.iref.body_start]==0&&(added>65535||graph.primary>65535)))
            return fail("HEIF Original transport has no supported free item identity.");
        std::vector<uint8_t> infe_payload{3,0,0,0};
        append_u32(infe_payload,added);append_u16(infe_payload,0);
        infe_payload.insert(infe_payload.end(),{'u','r','i',' '});
        infe_payload.insert(infe_payload.end(),original_jpeg_resource_name.begin(),original_jpeg_resource_name.end());infe_payload.push_back(0);
        infe_payload.insert(infe_payload.end(),original_jpeg_resource_uri.begin(),original_jpeg_resource_uri.end());infe_payload.push_back(0);
        std::vector<uint8_t> infe,new_iinf,new_iref;
        if(!make_box("infe",infe_payload,infe))return fail("HEIF Original infe overflow.");
        const size_t count_width=input[graph.iinf.body_start]==0?2:4;
        std::vector<uint8_t> iinf_payload{1,0,0,0};append_u32(iinf_payload,static_cast<uint32_t>(graph.items.size()+1));
        iinf_payload.insert(iinf_payload.end(),input.begin()+static_cast<ptrdiff_t>(graph.iinf.body_start+4+count_width),
            input.begin()+static_cast<ptrdiff_t>(graph.iinf.start+graph.iinf.size));
        iinf_payload.insert(iinf_payload.end(),infe.begin(),infe.end());
        if(!make_box("iinf",iinf_payload,new_iinf))return fail("HEIF Original iinf overflow.");
        const bool wide=!graph.has_iref||input[graph.iref.body_start]==1;
        std::vector<uint8_t> cdsc_payload;
        if(wide)append_u32(cdsc_payload,added);else append_u16(cdsc_payload,static_cast<uint16_t>(added));
        append_u16(cdsc_payload,1);
        if(wide)append_u32(cdsc_payload,graph.primary);else append_u16(cdsc_payload,static_cast<uint16_t>(graph.primary));
        std::vector<uint8_t> cdsc,iref_payload{static_cast<uint8_t>(wide?1:0),0,0,0};
        if(!make_box("cdsc",cdsc_payload,cdsc))return fail("HEIF Original reference overflow.");
        if(graph.has_iref)iref_payload.insert(iref_payload.end(),input.begin()+static_cast<ptrdiff_t>(graph.iref.body_start+4),
            input.begin()+static_cast<ptrdiff_t>(graph.iref.start+graph.iref.size));
        iref_payload.insert(iref_payload.end(),cdsc.begin(),cdsc.end());
        if(!make_box("iref",iref_payload,new_iref))return fail("HEIF Original iref overflow.");
        const auto old_locations=graph.locations;
        graph.locations.push_back({added,0,{{0,original.size(),0}}});
        const auto build_iloc=[&](std::vector<uint8_t>& bytes) {
            std::vector<uint8_t> payload{2,0,0,0,0x88,0x08};append_u32(payload,static_cast<uint32_t>(graph.locations.size()));
            for(const auto& location:graph.locations) {
                if(location.extents.size()>UINT16_MAX)return false;
                append_u32(payload,location.id);append_u16(payload,location.method);append_u16(payload,0);
                append_u16(payload,static_cast<uint16_t>(location.extents.size()));
                for(const auto& extent:location.extents) {
                    append_u64_xmp(payload,extent.index);append_u64_xmp(payload,extent.offset);append_u64_xmp(payload,extent.length);
                }
            }
            return make_box("iloc",payload,bytes);
        };
        std::vector<uint8_t> new_iloc,new_meta;size_t new_idat_body=0;
        const auto build_meta=[&]() {
            std::vector<uint8_t> payload(4,0);
            for(const auto& child:graph.children) {
                const auto* replacement=is_type(child,"iinf")?&new_iinf:is_type(child,"iloc")?&new_iloc:is_type(child,"iref")?&new_iref:nullptr;
                if(is_type(child,"idat"))new_idat_body=graph.meta.start+8+payload.size()+child.header_size;
                if(replacement)payload.insert(payload.end(),replacement->begin(),replacement->end());
                else payload.insert(payload.end(),input.begin()+static_cast<ptrdiff_t>(child.start),input.begin()+static_cast<ptrdiff_t>(child.start+child.size));
            }
            if(!graph.has_iref)payload.insert(payload.end(),new_iref.begin(),new_iref.end());
            return payload.size()<=64u*1024u*1024u-8u&&make_box("meta",payload,new_meta);
        };
        if(!build_iloc(new_iloc)||!build_meta())return fail("HEIF Original rebuilt metadata exceeds its structural bound.");
        const uint64_t old_end=graph.meta.start+graph.meta.size,new_end=graph.meta.start+new_meta.size();
        const auto relocate=[&](uint64_t offset)->uint64_t {
            if(graph.has_idat&&offset>=graph.idat.body_start&&offset<graph.idat.start+graph.idat.size)
                return new_idat_body+(offset-graph.idat.body_start);
            return offset>=old_end?new_end+(offset-old_end):offset;
        };
        const size_t tail_begin=!graph.top.empty()&&is_type(graph.top.back(),"sefd")?graph.top.back().start:input.size();
        if(input.size()-graph.meta.size>SIZE_MAX-new_meta.size()-8-original.size())return fail("HEIF Original output size overflow.");
        const uint64_t original_offset=tail_begin-graph.meta.size+new_meta.size()+8;
        for(auto& location:graph.locations) {
            if(location.id==added)location.extents.front().offset=original_offset;
            else if(location.method==0)for(auto& extent:location.extents)extent.offset=relocate(extent.offset);
        }
        if(!build_iloc(new_iloc)||!build_meta())return fail("HEIF Original final location assembly failed.");
        std::vector<uint8_t> result;result.reserve(input.size()-graph.meta.size+new_meta.size()+8+original.size());
        result.insert(result.end(),input.begin(),input.begin()+static_cast<ptrdiff_t>(graph.meta.start));
        result.insert(result.end(),new_meta.begin(),new_meta.end());
        result.insert(result.end(),input.begin()+static_cast<ptrdiff_t>(old_end),input.begin()+static_cast<ptrdiff_t>(tail_begin));
        append_u32(result,static_cast<uint32_t>(original.size()+8));result.insert(result.end(),{'m','d','a','t'});
        result.insert(result.end(),original.begin(),original.end());result.insert(result.end(),input.begin()+static_cast<ptrdiff_t>(tail_begin),input.end());
        heif_original_file_resource actual;xmp_rewrite_graph verified;
        if(!observe_original_file_resource(result,actual,error)||!actual.present||actual.item_id!=added||
            actual.owner_item_id!=graph.primary||actual.range.offset!=original_offset||actual.range.length!=original.size()||
            !std::equal(original.begin(),original.end(),result.begin()+static_cast<ptrdiff_t>(actual.range.offset))||
            !parse_xmp_rewrite_graph(result,verified,error)||verified.items.size()!=graph.items.size()+1||verified.primary!=graph.primary)
            return fail("HEIF Original actual resource differs from the bound file and graph.");
        for(const auto& before:old_locations) {
            const auto at=std::find_if(verified.locations.begin(),verified.locations.end(),[&](const auto& location){return location.id==before.id;});
            if(at==verified.locations.end()||at->extents.size()!=before.extents.size())return fail("HEIF Original transport lost an existing item.");
            for(size_t i=0;i<before.extents.size();++i) {
                const auto& a=before.extents[i];const auto& b=at->extents[i];
                const uint64_t a_offset=a.offset+(before.method==1?graph.idat.body_start:0);
                const uint64_t b_offset=b.offset+(at->method==1?verified.idat.body_start:0);
                if(a.length!=b.length||a.index!=b.index||!std::equal(input.begin()+static_cast<ptrdiff_t>(a_offset),
                    input.begin()+static_cast<ptrdiff_t>(a_offset+a.length),result.begin()+static_cast<ptrdiff_t>(b_offset)))
                    return fail("HEIF Original transport changed existing item payload bytes.");
            }
        }
        output=std::move(result);item_id=added;return true;
    }catch(...){return fail("HEIF Original transport could not allocate or complete.");}
}

bool rewrite_primary_xmp(std::span<const uint8_t> input, std::string_view replacement_xml,
    std::vector<uint8_t>& output, std::string& error) noexcept {
    output.clear(); error.clear();
    const auto fail = [&](const char* why) { output.clear(); error = why; return false; };
    try {
        if (replacement_xml.empty() || replacement_xml.size() > 16u * 1024u * 1024u)
            return fail("HEIF XMP rewrite: replacement must be nonempty and at most 16 MiB.");
        xmp_rewrite_graph graph;
        if (!parse_xmp_rewrite_graph(input, graph, error)) return false;
        if (graph.multiple_primary_xmp) return fail("HEIF XMP rewrite: multiple primary-owned XMP items.");
        std::vector<uint8_t> raw(input.begin(), input.end());
        std::vector<uint8_t> new_iinf(raw.begin() + static_cast<std::ptrdiff_t>(graph.iinf.start),
            raw.begin() + static_cast<std::ptrdiff_t>(graph.iinf.start + graph.iinf.size));
        std::vector<uint8_t> new_iref;
        if (graph.has_iref) new_iref.assign(raw.begin() + static_cast<std::ptrdiff_t>(graph.iref.start),
            raw.begin() + static_cast<std::ptrdiff_t>(graph.iref.start + graph.iref.size));
        const bool adding = graph.xmp == 0;
        if (adding) {
            std::set<uint32_t> ids;
            for (const auto& item : graph.items) ids.insert(item.id);
            graph.xmp = 1;
            while (ids.count(graph.xmp)) ++graph.xmp;
            if (graph.items.size() == 65535 || (graph.has_iref && raw[graph.iref.body_start] == 0 && (graph.xmp > 65535 || graph.primary > 65535)))
                return fail("HEIF XMP rewrite: no new item identity fits the supported item/reference capacity.");
            std::vector<uint8_t> infe_payload{3, 0, 0, 0};
            append_u32(infe_payload, graph.xmp); append_u16(infe_payload, 0);
            infe_payload.insert(infe_payload.end(), {'m','i','m','e',0});
            constexpr char mime[] = "application/rdf+xml";
            infe_payload.insert(infe_payload.end(), mime, mime + sizeof(mime));
            infe_payload.push_back(0); // empty content_encoding
            std::vector<uint8_t> infe;
            if (!make_box("infe", infe_payload, infe)) return fail("HEIF XMP rewrite: infe size overflow.");
            const size_t old_count_width = raw[graph.iinf.body_start] == 0 ? 2 : 4;
            std::vector<uint8_t> iinf_payload{1, 0, 0, 0};
            append_u32(iinf_payload, static_cast<uint32_t>(graph.items.size() + 1));
            iinf_payload.insert(iinf_payload.end(), raw.begin() + static_cast<std::ptrdiff_t>(graph.iinf.body_start + 4 + old_count_width),
                raw.begin() + static_cast<std::ptrdiff_t>(graph.iinf.start + graph.iinf.size));
            iinf_payload.insert(iinf_payload.end(), infe.begin(), infe.end());
            if (!make_box("iinf", iinf_payload, new_iinf)) return fail("HEIF XMP rewrite: iinf size overflow.");
            const bool wide = !graph.has_iref || raw[graph.iref.body_start] == 1;
            std::vector<uint8_t> cdsc_payload;
            if (wide) append_u32(cdsc_payload, graph.xmp); else append_u16(cdsc_payload, static_cast<uint16_t>(graph.xmp));
            append_u16(cdsc_payload, 1);
            if (wide) append_u32(cdsc_payload, graph.primary); else append_u16(cdsc_payload, static_cast<uint16_t>(graph.primary));
            std::vector<uint8_t> cdsc, iref_payload{static_cast<uint8_t>(wide ? 1 : 0), 0, 0, 0};
            if (!make_box("cdsc", cdsc_payload, cdsc)) return fail("HEIF XMP rewrite: cdsc size overflow.");
            if (graph.has_iref) iref_payload.insert(iref_payload.end(),
                raw.begin() + static_cast<std::ptrdiff_t>(graph.iref.body_start + 4),
                raw.begin() + static_cast<std::ptrdiff_t>(graph.iref.start + graph.iref.size));
            iref_payload.insert(iref_payload.end(), cdsc.begin(), cdsc.end());
            if (!make_box("iref", iref_payload, new_iref)) return fail("HEIF XMP rewrite: iref size overflow.");
            graph.locations.push_back({graph.xmp, 0, {{0, replacement_xml.size(), 0}}});
        }
        // The caller supplies the structurally merged packet.  Other item payloads
        // are never cleared, and overlap was rejected before touching these bytes.
        for (auto& location : graph.locations) if (location.id == graph.xmp) {
            if (!adding) for (const auto& extent : location.extents) {
                const uint64_t absolute = extent.offset + (location.method == 1 ? graph.idat.body_start : 0);
                std::fill(raw.begin() + static_cast<std::ptrdiff_t>(absolute),
                    raw.begin() + static_cast<std::ptrdiff_t>(absolute + extent.length), uint8_t{});
            }
            location.method = 0;
            location.extents = {{0, replacement_xml.size(), 0}};
        }
        const auto build_iloc = [&](std::vector<uint8_t>& bytes) {
            std::vector<uint8_t> payload{2, 0, 0, 0, 0x88, 0x08};
            append_u32(payload, static_cast<uint32_t>(graph.locations.size()));
            for (const auto& location : graph.locations) {
                append_u32(payload, location.id); append_u16(payload, location.method); append_u16(payload, 0);
                append_u16(payload, static_cast<uint16_t>(location.extents.size()));
                for (const auto& extent : location.extents) {
                    append_u64_xmp(payload, extent.index); append_u64_xmp(payload, extent.offset); append_u64_xmp(payload, extent.length);
                }
            }
            return make_box("iloc", payload, bytes);
        };
        std::vector<uint8_t> new_iloc, new_meta;
        if (!build_iloc(new_iloc)) return fail("HEIF XMP rewrite: iloc size overflow.");
        size_t new_idat_body = 0;
        const auto build_meta = [&]() {
            std::vector<uint8_t> payload(4, 0);
            for (const auto& child : graph.children) {
                const auto* replacement = is_type(child, "iinf") ? &new_iinf :
                    is_type(child, "iloc") ? &new_iloc : is_type(child, "iref") ? &new_iref : nullptr;
                if (is_type(child, "idat")) new_idat_body = graph.meta.start + 8 + payload.size() + child.header_size;
                if (replacement) payload.insert(payload.end(), replacement->begin(), replacement->end());
                else payload.insert(payload.end(), raw.begin() + static_cast<std::ptrdiff_t>(child.start),
                    raw.begin() + static_cast<std::ptrdiff_t>(child.start + child.size));
            }
            if (!graph.has_iref) payload.insert(payload.end(), new_iref.begin(), new_iref.end());
            return payload.size() <= 64u * 1024u * 1024u - 8u && make_box("meta", payload, new_meta);
        };
        if (!build_meta()) return fail("HEIF XMP rewrite: rebuilt meta exceeds the 64 MiB structural resource limit.");
        const uint64_t old_end = graph.meta.start + graph.meta.size;
        const uint64_t new_end = graph.meta.start + new_meta.size();
        const auto relocate = [&](uint64_t offset) -> uint64_t {
            if (graph.has_idat && offset >= graph.idat.body_start && offset < graph.idat.start + graph.idat.size)
                return new_idat_body + (offset - graph.idat.body_start);
            return offset >= old_end ? new_end + (offset - old_end) : offset;
        };
        if (input.size() - graph.meta.size > std::numeric_limits<size_t>::max() - new_meta.size() - 8 - replacement_xml.size())
            return fail("HEIF XMP rewrite: output size overflow.");
        // A legal ordinary SEF block remains the final image-prefix box. Its
        // self-relative bytes must follow newly appended XMP storage as well;
        // no HEIF item extent can own bytes inside that non-mdat tail.
        const size_t tail_begin=!graph.top.empty()&&is_type(graph.top.back(),"sefd")?graph.top.back().start:raw.size();
        const uint64_t xmp_offset = tail_begin - graph.meta.size + new_meta.size() + 8;
        for (auto& location : graph.locations) {
            if (location.id == graph.xmp) location.extents.front().offset = xmp_offset;
            else if (location.method == 0) for (auto& extent : location.extents) extent.offset = relocate(extent.offset);
        }
        if (!build_iloc(new_iloc) || !build_meta()) return fail("HEIF XMP rewrite: final table assembly failed.");
        std::vector<uint8_t> result;
        result.reserve(static_cast<size_t>(xmp_offset) + replacement_xml.size());
        result.insert(result.end(), raw.begin(), raw.begin() + static_cast<std::ptrdiff_t>(graph.meta.start));
        result.insert(result.end(), new_meta.begin(), new_meta.end());
        result.insert(result.end(), raw.begin() + static_cast<std::ptrdiff_t>(old_end),raw.begin()+static_cast<std::ptrdiff_t>(tail_begin));
        append_u32(result, static_cast<uint32_t>(replacement_xml.size() + 8));
        result.insert(result.end(), {'m','d','a','t'});
        result.insert(result.end(), replacement_xml.begin(), replacement_xml.end());
        result.insert(result.end(),raw.begin()+static_cast<std::ptrdiff_t>(tail_begin),raw.end());
        xmp_rewrite_graph verified;
        if(!parse_xmp_rewrite_graph(result,verified,error)||verified.primary!=graph.primary||verified.xmp!=graph.xmp)
            return fail("HEIF XMP rewrite: actual rewritten item graph did not retain its metadata authority.");
        output = std::move(result);
        return true;
    } catch (const std::exception& ex) { output.clear(); error = ex.what(); return false; }
    catch (...) { return fail("HEIF XMP rewrite: allocation or internal failure."); }
}
// Internal owner-specific graph mutation. The input and replacement are bound
// by the target Writer; the existing graph establishes metadata identity.
bool rewrite_primary_exif(std::span<const uint8_t> input,std::span<const uint8_t> replacement,
    std::vector<uint8_t>& output,std::string& error) noexcept {
 output.clear();error.clear();
 const auto fail=[&](const char* why){output.clear();error=why;return false;};
 try {
  if(replacement.empty()||replacement.size()>16u*1024u*1024u)return fail("HEIF Exif replacement exceeds its bound.");
  xmp_rewrite_graph graph;if(!parse_xmp_rewrite_graph(input,graph,error))return false;
  std::vector<uint8_t> existing_exif;std::string xml;
  if(!read_image_item_metadata(input,graph.primary,existing_exif,xml,error))return false;
  uint32_t exif_id=0;
  for(const auto& item:graph.items) if(item.type==0x45786966u) {
   const auto owner=graph.metadata_owners.find(item.id);
   if(owner==graph.metadata_owners.end()||owner->second.size()!=1)return fail("HEIF Exif has no unique image owner.");
   if(owner->second.front()==graph.primary){if(exif_id)return fail("Duplicate primary-owned Exif.");exif_id=item.id;}
  }
  std::vector<uint8_t> raw(input.begin(),input.end());
  std::vector<uint8_t> new_iinf(raw.begin()+graph.iinf.start,raw.begin()+graph.iinf.start+graph.iinf.size),new_iref;
  if(graph.has_iref)new_iref.assign(raw.begin()+graph.iref.start,raw.begin()+graph.iref.start+graph.iref.size);
  const bool adding=exif_id==0;
  if(adding) {
   std::set<uint32_t> ids;for(const auto& item:graph.items)ids.insert(item.id);
   exif_id=1;while(ids.count(exif_id))++exif_id;
   if(graph.items.size()==65535||(graph.has_iref&&raw[graph.iref.body_start]==0&&(exif_id>65535||graph.primary>65535)))
    return fail("HEIF Exif has no representable new item identity.");
   std::vector<uint8_t> infe_payload{3,0,0,0};append_u32(infe_payload,exif_id);append_u16(infe_payload,0);
   infe_payload.insert(infe_payload.end(),{'E','x','i','f',0});std::vector<uint8_t> infe;
   if(!make_box("infe",infe_payload,infe))return false;
   const size_t old_width=raw[graph.iinf.body_start]==0?2:4;
   std::vector<uint8_t> payload{1,0,0,0};append_u32(payload,static_cast<uint32_t>(graph.items.size()+1));
   payload.insert(payload.end(),raw.begin()+graph.iinf.body_start+4+old_width,raw.begin()+graph.iinf.start+graph.iinf.size);
   payload.insert(payload.end(),infe.begin(),infe.end());if(!make_box("iinf",payload,new_iinf))return false;
   const bool wide=!graph.has_iref||raw[graph.iref.body_start]==1;
   std::vector<uint8_t> reference;if(wide)append_u32(reference,exif_id);else append_u16(reference,static_cast<uint16_t>(exif_id));
   append_u16(reference,1);if(wide)append_u32(reference,graph.primary);else append_u16(reference,static_cast<uint16_t>(graph.primary));
   std::vector<uint8_t> cdsc,refs{static_cast<uint8_t>(wide?1:0),0,0,0};if(!make_box("cdsc",reference,cdsc))return false;
   if(graph.has_iref)refs.insert(refs.end(),raw.begin()+graph.iref.body_start+4,raw.begin()+graph.iref.start+graph.iref.size);
   refs.insert(refs.end(),cdsc.begin(),cdsc.end());if(!make_box("iref",refs,new_iref))return false;
   graph.locations.push_back({exif_id,0,{{0,replacement.size(),0}}});
  }
  bool found=false;
  for(auto& location:graph.locations)if(location.id==exif_id){
   if(found)return fail("Duplicate HEIF Exif location.");found=true;
   if(!adding)for(const auto& extent:location.extents){
    const uint64_t at=extent.offset+(location.method==1?graph.idat.body_start:0);
    std::fill(raw.begin()+static_cast<ptrdiff_t>(at),raw.begin()+static_cast<ptrdiff_t>(at+extent.length),uint8_t{});
   }
   location.method=0;location.extents={{0,replacement.size(),0}};
  }
  if(!found)return fail("Primary Exif location is missing.");
  const auto build_iloc=[&](std::vector<uint8_t>& bytes){
   std::vector<uint8_t> payload{2,0,0,0,0x88,0x08};append_u32(payload,static_cast<uint32_t>(graph.locations.size()));
   for(const auto& location:graph.locations){append_u32(payload,location.id);append_u16(payload,location.method);append_u16(payload,0);
    append_u16(payload,static_cast<uint16_t>(location.extents.size()));for(const auto& extent:location.extents){
     append_u64_xmp(payload,extent.index);append_u64_xmp(payload,extent.offset);append_u64_xmp(payload,extent.length);}}
   return make_box("iloc",payload,bytes);
  };
  std::vector<uint8_t> new_iloc,new_meta;size_t new_idat_body=0;
  if(!build_iloc(new_iloc))return false;
  const auto build_meta=[&](){
   std::vector<uint8_t> payload(4,0);
   for(const auto& child:graph.children){const auto* change=is_type(child,"iinf")?&new_iinf:is_type(child,"iloc")?&new_iloc:is_type(child,"iref")?&new_iref:nullptr;
    if(is_type(child,"idat"))new_idat_body=graph.meta.start+8+payload.size()+child.header_size;
    if(change)payload.insert(payload.end(),change->begin(),change->end());
    else payload.insert(payload.end(),raw.begin()+child.start,raw.begin()+child.start+child.size);
   }
   if(!graph.has_iref)payload.insert(payload.end(),new_iref.begin(),new_iref.end());
   return payload.size()<=64u*1024u*1024u-8u&&make_box("meta",payload,new_meta);
  };
  if(!build_meta())return false;
  const uint64_t old_end=graph.meta.start+graph.meta.size,new_end=graph.meta.start+new_meta.size();
  const auto relocate=[&](uint64_t offset){
   if(graph.has_idat&&offset>=graph.idat.body_start&&offset<graph.idat.start+graph.idat.size)
    return uint64_t(new_idat_body+(offset-graph.idat.body_start));
   return offset>=old_end?uint64_t(new_end+(offset-old_end)):offset;
  };
  const size_t tail_begin=!graph.top.empty()&&is_type(graph.top.back(),"sefd")?graph.top.back().start:raw.size();
  if(tail_begin<graph.meta.start+graph.meta.size || raw.size()-graph.meta.size>SIZE_MAX-new_meta.size()-8-replacement.size())return false;
  const uint64_t exif_offset=tail_begin-graph.meta.size+new_meta.size()+8;
  for(auto& location:graph.locations)if(location.id==exif_id)location.extents.front().offset=exif_offset;
   else if(location.method==0)for(auto& extent:location.extents)extent.offset=relocate(extent.offset);
  if(!build_iloc(new_iloc)||!build_meta())return false;
  std::vector<uint8_t> result;result.reserve(raw.size()-graph.meta.size+new_meta.size()+8+replacement.size());
  result.insert(result.end(),raw.begin(),raw.begin()+graph.meta.start);result.insert(result.end(),new_meta.begin(),new_meta.end());
  result.insert(result.end(),raw.begin()+old_end,raw.begin()+tail_begin);append_u32(result,static_cast<uint32_t>(replacement.size()+8));
  result.insert(result.end(),{'m','d','a','t'});result.insert(result.end(),replacement.begin(),replacement.end());
  result.insert(result.end(),raw.begin()+tail_begin,raw.end());
  xmp_rewrite_graph verified;if(!parse_xmp_rewrite_graph(result,verified,error)||verified.primary!=graph.primary)return false;
  std::vector<uint8_t> checked;std::string checked_xml;
  if(!read_image_item_metadata(result,graph.primary,checked,checked_xml,error)||checked.empty())return false;
  output=std::move(result);return true;
 }catch(...){return fail("HEIF primary Exif graph rewrite failed.");}
}

// A contiguous primary Exif range is still required by the existing C ABI.
// The owner-specific parser also rejects unowned/shared and same-owner shadows.
} // namespace lpb::containers
