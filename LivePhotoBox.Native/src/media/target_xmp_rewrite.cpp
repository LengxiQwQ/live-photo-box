#include "media/inspector/inspector_internal.h"

namespace lpb::media {

using namespace inspector_detail;

namespace {

bool rewrite_bound_image_xmp_impl(std::string_view xml,std::string_view source_mime,std::string_view target_mime,
    uint32_t orientation,uint32_t width,uint32_t height,std::string& output,xmp_observation_failure& failure,bool allow_hdr,bool allow_extended_reference=false) noexcept {
    output.clear();failure=xmp_observation_failure::malformed;
    try {
        if(orientation<1||orientation>8||!width||!height||
            (source_mime!="image/jpeg"&&source_mime!="image/heic")||
            (target_mime!="image/jpeg"&&target_mime!="image/heic"))return false;
        if(xml.empty()){failure=xmp_observation_failure::none;return true;}
        target_xmp_observation before;
        if(!observe_target_xmp(xml,before,failure)||before.live_claim||before.micro_claim||before.foreign_claim||
            (!allow_hdr&&before.hdr_claim)||(!allow_extended_reference&&before.extended_reference_present))return false;
        std::vector<xmp_node> nodes;if(!scan_xmp_tree(xml,nodes,true))return false;
        if(orientation!=1)for(const auto& node:nodes) {
            constexpr std::string_view recipe="http://ns.adobe.com/camera-raw-settings/1.0/";
            if(node.resolved_uri==recipe)return false;
            for(const auto& attr:node.attributes)if(attr.resolved_uri==recipe)return false;
        }
        size_t primary_rdf=k_no_parent;
        for(const auto& node:nodes)if(node_is(node,rdf_namespace,"RDF")&&
            (node.parent_index==k_no_parent||(node_is(nodes[node.parent_index],"adobe:ns:meta/","xmpmeta")&&
                nodes[node.parent_index].parent_index==k_no_parent))) {
            if(primary_rdf!=k_no_parent)return false;primary_rdf=node.node_index;
        }
        const auto primary_description=[&](const xmp_node& node) {
            if(!node_is(node,rdf_namespace,"Description")||node.parent_index==k_no_parent||node.parent_index!=primary_rdf)return false;
            const auto& rdf=nodes[node.parent_index];
            if(rdf.parent_index!=k_no_parent&&(!node_is(nodes[rdf.parent_index],"adobe:ns:meta/","xmpmeta")||
                nodes[rdf.parent_index].parent_index!=k_no_parent))return false;
            unsigned about_count=0;
            for(const auto& attr:node.attributes)if(attr.resolved_uri==rdf_namespace&&local_name(attr.name)=="about") {
                if(++about_count!=1||!attr.value.empty())return false;
            }
            // An explicitly empty RDF subject is the current image. Missing
            // about is an anonymous subject, not proof of primary ownership.
            std::string_view about;
            return about_count==1&&get_node_property_value_checked(nodes,node,rdf_namespace,"about",about)==node_property_result::present&&about.empty();
        };
        struct replacement{size_t start,length;std::string value;};std::vector<replacement> changes;
        const auto change=[&](std::string_view old,std::string value) {
            if(old==value)return true;
            const auto start=static_cast<size_t>(old.data()-xml.data());
            if(start>xml.size()||old.size()>xml.size()-start)return false;
            changes.push_back({start,old.size(),std::move(value)});return true;
        };
        if(before.directory_present) {
            if(before.items.size()!=1||before.items[0].semantic!="Primary"||before.items[0].mime!=source_mime||
                before.items[0].length||before.items[0].padding)return false;
            container_directory_info directory;
            if(!find_container_directory(nodes,directory)||directory.items.size()!=1)return false;
            const auto& directory_node=nodes[directory.directory_node_index];
            if(directory_node.parent_index==k_no_parent||!primary_description(nodes[directory_node.parent_index]))return false;
            const auto& primary=nodes[directory.items[0].node_index];std::string_view old;
            auto status=get_node_property_value_checked(nodes,primary,google_item_namespace,"Mime",old);
            if(status==node_property_result::absent&&primary.parent_index!=k_no_parent&&node_is(nodes[primary.parent_index],rdf_namespace,"li"))
                status=get_node_property_value_checked(nodes,nodes[primary.parent_index],google_item_namespace,"Mime",old);
            if(status!=node_property_result::present||old!=source_mime||!change(old,std::string(target_mime)))return false;
        }
        struct field{std::string_view uri,name;uint32_t source,target;};
        const uint32_t out_width=orientation>=5?height:width,out_height=orientation>=5?width:height;
        const field fields[]={{"http://ns.adobe.com/tiff/1.0/","Orientation",orientation,1},
            {"http://ns.adobe.com/tiff/1.0/","ImageWidth",width,out_width},
            {"http://ns.adobe.com/tiff/1.0/","ImageLength",height,out_height},
            {"http://ns.adobe.com/exif/1.0/","PixelXDimension",width,out_width},
            {"http://ns.adobe.com/exif/1.0/","PixelYDimension",height,out_height}};
        for(const auto& field:fields) {
            for(const auto& node:nodes) {
                if(node_is(node,field.uri,field.name)&&
                    (node.parent_index==k_no_parent||!primary_description(nodes[node.parent_index])))return false;
                for(const auto& attr:node.attributes)if(attr.resolved_uri==field.uri&&local_name(attr.name)==field.name&&
                    !primary_description(node))return false;
            }
            unsigned count=0;
            for(const auto& node:nodes)if(primary_description(node)) {
                std::string_view old;const auto status=get_node_property_value_checked(nodes,node,field.uri,field.name,old);
                if(status==node_property_result::absent)continue;
                if(status!=node_property_result::present||++count!=1||old.empty()||old.size()>10)return false;
                uint64_t value=0;for(const char c:old){if(c<'0'||c>'9')return false;value=value*10U+static_cast<unsigned>(c-'0');}
                if(value!=field.source&&!(value==0&&field.name!="Orientation"))return false;
                if(value&&!change(old,std::to_string(field.target)))return false;
            }
        }
        std::sort(changes.begin(),changes.end(),[](const auto& a,const auto& b){return a.start>b.start;});
        size_t bound=xml.size();output=xml;
        for(const auto& edit:changes) {
            if(edit.start+edit.length>bound){output.clear();return false;}
            output.replace(edit.start,edit.length,edit.value);bound=edit.start;
        }
        target_xmp_observation after;
        if(!observe_target_xmp(output,after,failure)||after.live_claim||after.micro_claim||after.foreign_claim||
            after.hdr_claim!=before.hdr_claim||
            after.directory_present!=before.directory_present||(after.directory_present&&
                (after.items.size()!=1||after.items[0].mime!=target_mime||after.items[0].length||after.items[0].padding))) {
            output.clear();return false;
        }
        failure=xmp_observation_failure::none;return true;
    }catch(...){output.clear();return false;}
}

struct resolved_attribute_prefix {
    std::string prefix;
    bool needs_xmlns{false};
};

std::string_view lookup_prefix_uri_in_scope(
    const std::vector<xmp_node>& nodes,
    size_t node_index,
    std::string_view prefix) noexcept {
    for (size_t i = node_index; i != k_no_parent; i = nodes[i].parent_index) {
        for (const auto& a : nodes[i].attributes) {
            if (a.name.size() == 6 + prefix.size() &&
                a.name.starts_with("xmlns:") &&
                a.name.substr(6) == prefix) {
                return a.value;
            }
        }
    }
    return {};
}

bool prefix_collides_on_subtree(
    const std::vector<xmp_node>& nodes,
    size_t node_index,
    std::string_view prefix) noexcept {
    const auto check_node = [&](const xmp_node& node) {
        const size_t colon = node.tag_name.find(':');
        if (colon != std::string_view::npos && node.tag_name.substr(0, colon) == prefix) return true;
        for (const auto& a : node.attributes) {
            if (a.name.size() == 6 + prefix.size() &&
                a.name.starts_with("xmlns:") &&
                a.name.substr(6) == prefix) {
                return true;
            }
            const size_t ac = a.name.find(':');
            if (ac != std::string_view::npos && a.name.substr(0, ac) == prefix) return true;
        }
        return false;
    };
    if (check_node(nodes[node_index])) return true;
    for (size_t i = 0; i < nodes.size(); ++i) {
        if (i != node_index && xmp_node_is_descendant_of(nodes, i, node_index) && check_node(nodes[i])) {
            return true;
        }
    }
    return false;
}

resolved_attribute_prefix resolve_attribute_prefix_in_scope(
    const std::vector<xmp_node>& nodes,
    size_t node_index,
    std::string_view target_uri,
    std::string_view preferred_prefix) {
    if (lookup_prefix_uri_in_scope(nodes, node_index, preferred_prefix) == target_uri) {
        return { std::string(preferred_prefix), false };
    }
    std::vector<std::string_view> shadowed;
    for (size_t i = node_index; i != k_no_parent; i = nodes[i].parent_index) {
        for (const auto& a : nodes[i].attributes) {
            if (!a.name.starts_with("xmlns:") || a.name.size() <= 6) continue;
            const std::string_view p = a.name.substr(6);
            if (std::find(shadowed.begin(), shadowed.end(), p) != shadowed.end()) continue;
            shadowed.push_back(p);
            if (a.value == target_uri) {
                return { std::string(p), false };
            }
        }
    }
    if (lookup_prefix_uri_in_scope(nodes, node_index, preferred_prefix).empty() &&
        !prefix_collides_on_subtree(nodes, node_index, preferred_prefix)) {
        return { std::string(preferred_prefix), true };
    }
    for (unsigned n = 0;; ++n) {
        std::string candidate = std::string(preferred_prefix) + std::to_string(n);
        if (lookup_prefix_uri_in_scope(nodes, node_index, candidate).empty() &&
            !prefix_collides_on_subtree(nodes, node_index, candidate)) {
            return { std::move(candidate), true };
        }
    }
}

} // namespace

bool rewrite_target_vivo_primary_shape(std::string_view xml,std::string& output,xmp_observation_failure& failure) noexcept {
    output.clear();failure=xmp_observation_failure::malformed;
    try {
        target_xmp_observation before;
        if(!observe_target_xmp(xml,before,failure)||!before.directory_present||before.items.empty()||before.live_claim||before.micro_claim||before.foreign_claim)return false;
        std::vector<xmp_node> nodes;container_directory_info directory;
        if(!scan_xmp_tree(xml,nodes,true)||!find_container_directory(nodes,directory)||directory.items.empty())return false;
        const auto& primary=nodes[directory.items[0].node_index];std::vector<std::pair<size_t,size_t>> spans;
        const auto inventory=[&](const xmp_node& node){
            for(const auto& a:node.attributes)if(a.resolved_uri==google_item_namespace&&(local_name(a.name)=="Length"||local_name(a.name)=="Padding")) {
                const size_t begin=static_cast<size_t>(a.name.data()-xml.data()),end=static_cast<size_t>(a.value.data()-xml.data())+a.value.size()+1;
                if(begin>=end||end>xml.size())return false;spans.emplace_back(begin,end);
            }
            for(const auto i:node.children)if(node_is(nodes[i],google_item_namespace,"Length")||node_is(nodes[i],google_item_namespace,"Padding")) {
                const auto& child=nodes[i];if(child.close_start==std::string::npos)return false;const size_t end=xml.find('>',child.close_start);if(end==xml.npos)return false;spans.emplace_back(child.tag_start,end+1);
            }
            return true;
        };
        if(!inventory(primary))return false;
        if(primary.parent_index!=k_no_parent&&node_is(nodes[primary.parent_index],rdf_namespace,"li")&&!inventory(nodes[primary.parent_index]))return false;
        std::sort(spans.begin(),spans.end());for(size_t i=1;i<spans.size();++i)if(spans[i-1].second>spans[i].first)return false;
        output=xml;for(auto i=spans.rbegin();i!=spans.rend();++i)output.erase(i->first,i->second-i->first);
        target_xmp_observation after;if(!observe_target_xmp(output,after,failure)||after.items.empty()||after.items[0].has_length||after.items[0].has_padding)return false;
        failure=xmp_observation_failure::none;return true;
    }catch(...){return false;}
}

bool normalize_bound_primary_subject(std::string_view xml,std::string& output,xmp_observation_failure& failure) noexcept {
    output.clear();failure=xmp_observation_failure::malformed;
    try {
        std::vector<xmp_node> nodes;if(!scan_xmp_tree(xml,nodes,true))return false;
        const xmp_node* subject=nullptr;
        for(const auto& node:nodes)if(node_is(node,rdf_namespace,"Description")&&node.parent_index!=k_no_parent&&node_is(nodes[node.parent_index],rdf_namespace,"RDF")) {
            if(subject)return false;subject=&node;
        }
        if(!subject)return false;
        std::string_view about;
        const auto status=get_node_property_value_checked(nodes,*subject,rdf_namespace,"about",about);
        if(status==node_property_result::malformed|| (status==node_property_result::present&&!about.empty()))return false;
        output=xml;
        if(status==node_property_result::absent) {
            if(!subject->content_start||subject->content_start>xml.size())return false;
            const auto binding=resolve_attribute_prefix_in_scope(nodes,subject->node_index,rdf_namespace,"rdf");
            size_t at=subject->content_start-1U;if(at&&xml[at-1U]=='/')--at;
            std::string insertion;
            if(binding.needs_xmlns)insertion+=" xmlns:"+binding.prefix+"=\""+std::string(rdf_namespace)+"\"";
            insertion+=" "+binding.prefix+":about=\"\"";
            output.insert(at,insertion);
        }
        target_xmp_observation checked;if(!observe_target_xmp(output,checked,failure))return false;
        failure=xmp_observation_failure::none;return true;
    }catch(...){output.clear();return false;}
}

bool normalize_secondary_item_padding(std::string_view xml,std::string& output,xmp_observation_failure& failure) noexcept {
    output.clear();failure=xmp_observation_failure::malformed;
    try {
        target_xmp_observation observed;
        if(!observe_target_xmp(xml,observed,failure)||!observed.directory_present||observed.items.empty())return false;
        std::vector<xmp_node> nodes;container_directory_info directory;
        if(!scan_xmp_tree(xml,nodes,true)||!find_container_directory(nodes,directory)||directory.items.size()!=observed.items.size())return false;
        std::vector<std::pair<size_t,size_t>> spans;
        const auto collect=[&](const xmp_node& node){
            for(const auto& a:node.attributes)if(a.resolved_uri==google_item_namespace&&local_name(a.name)=="Padding") {
                const size_t begin=size_t(a.name.data()-xml.data()),end=size_t(a.value.data()-xml.data())+a.value.size()+1U;
                if(begin>=end||end>xml.size())return false;
                spans.emplace_back(begin,end);
            }
            for(const auto i:node.children)if(node_is(nodes[i],google_item_namespace,"Padding")) {
                const auto& child=nodes[i];if(child.close_start==std::string::npos)return false;
                const size_t end=xml.find('>',child.close_start);if(end==xml.npos)return false;
                spans.emplace_back(child.tag_start,end+1U);
            }
            return true;
        };
        for(size_t i=1;i<directory.items.size();++i) {
            if(observed.items[i].padding!=0U)return false;
            const auto& node=nodes[directory.items[i].node_index];
            if(!collect(node))return false;
            if(node.parent_index!=k_no_parent&&node_is(nodes[node.parent_index],rdf_namespace,"li")&&!collect(nodes[node.parent_index]))return false;
        }
        std::sort(spans.begin(),spans.end());
        for(size_t i=1;i<spans.size();++i)if(spans[i-1].second>spans[i].first)return false;
        output=xml;for(auto i=spans.rbegin();i!=spans.rend();++i)output.erase(i->first,i->second-i->first);
        target_xmp_observation after;
        if(!observe_target_xmp(output,after,failure)||after.items.size()!=observed.items.size())return false;
        for(size_t i=1;i<after.items.size();++i)
            if(after.items[i].has_padding||after.items[i].semantic!=observed.items[i].semantic||
                after.items[i].mime!=observed.items[i].mime||after.items[i].length!=observed.items[i].length)return false;
        failure=xmp_observation_failure::none;return true;
    }catch(...){output.clear();return false;}
}

bool serialize_target_camera_attributes(std::string_view xml,uint32_t target,std::string& output,xmp_observation_failure& failure) noexcept {
    output.clear();failure=xmp_observation_failure::malformed;
    try {
        target_xmp_observation before;
        if(!observe_target_xmp(xml,before,failure))return false;
        failure=xmp_observation_failure::malformed;
        if(target<1||target>5||before.oppo_claim!=(target==3)||before.vivo_claim!=(target==4)||(target!=1&&!before.directory_present)||
           (target==1?(!before.micro_claim||before.live_claim||!before.micro_cover_present):(!before.live_claim||before.micro_claim||!before.cover_present)))return false;
        std::vector<xmp_node> nodes;if(!scan_xmp_tree(xml,nodes,true))return false;
        size_t owner=k_no_parent;std::vector<std::pair<size_t,size_t>> removals;
        std::map<std::pair<std::string,std::string>,std::string> values;
        for(const auto& node:nodes) {
            const auto name=local_name(node.tag_name);
            const bool camera=node.resolved_uri==google_camera_namespace&&
                (target==1?(name=="MicroVideo"||name=="MicroVideoVersion"||name=="MicroVideoOffset"||name=="MicroVideoPresentationTimestampUs"):
                 (name=="MotionPhoto"||name=="MotionPhotoVersion"||name=="MotionPhotoPresentationTimestampUs"));
            const bool oppo=target==3&&node.resolved_uri=="http://ns.oplus.com/photos/1.0/camera/"&&
                (name=="MotionPhotoOwner"||name=="OLivePhotoVersion"||name=="VideoLength"||name=="MotionPhotoPrimaryPresentationTimestampUs");
            const bool vivo=target==4&&node.resolved_uri=="http://ns.vivo.com/photos/1.0/camera/"&&name=="VMotionPhotoVersion";
            if(!camera&&!oppo&&!vivo)continue;
            if(node.parent_index==k_no_parent||!node.children.empty()||node.close_start==std::string::npos)return false;
            const auto& parent=nodes[node.parent_index];
            if(!node_is(parent,rdf_namespace,"Description")||(owner!=k_no_parent&&owner!=parent.node_index))return false;
            owner=parent.node_index;
            for(const auto& a:node.attributes)if(a.name!="xmlns"&&!a.name.starts_with("xmlns:"))return false;
            const auto end=xml.find('>',node.close_start);if(end==std::string::npos)return false;
            if(!values.emplace(std::pair{std::string(node.resolved_uri),std::string(name)},std::string(node.text_value)).second)return false;
            removals.emplace_back(node.tag_start,end+1);
        }
        if(owner==k_no_parent||values.size()!=(target==1?4U:target==3?7U:target==4?4U:3U))return false;
        const auto binding=[&](const std::string& prefix)->std::string_view {
            for(size_t i=owner;i!=k_no_parent;i=nodes[i].parent_index)
                for(const auto& a:nodes[i].attributes)if(a.name=="xmlns:"+prefix)return a.value;
            return {};
        };
        std::string attributes;std::map<std::string,std::string> prefixes;
        for(const auto& [key,value]:values) {
            const auto& [uri,name]=key;
            auto& prefix=prefixes[uri];
            if(prefix.empty()) {
                const std::string preferred=uri==google_camera_namespace?"GCamera":
                    uri=="http://ns.oplus.com/photos/1.0/camera/"?"OpCamera":"VCamera";
                prefix=preferred;
                for(unsigned i=0;!binding(prefix).empty()&&binding(prefix)!=uri;++i)
                    prefix=preferred=="GCamera"&&i==0?"Camera":"lpb"+preferred+std::to_string(i);
                if(binding(prefix).empty())attributes+=" xmlns:"+prefix+"=\""+uri+"\"";
            }
            if(name=="MotionPhotoOwner") {if(value!="oplus")return false;}
            else if(value.empty()||value.find_first_not_of("-0123456789")!=std::string::npos)return false;
            attributes+=" "+prefix+":"+name+"=\""+value+"\"";
        }
        const auto insert=nodes[owner].content_start-1;
        if(!nodes[owner].content_start||insert>=xml.size()||xml[insert]!='>')return false;
        output=xml;std::sort(removals.begin(),removals.end());
        for(auto i=removals.rbegin();i!=removals.rend();++i)output.erase(i->first,i->second-i->first);
        output.insert(insert,attributes);
        target_xmp_observation after;
        if(!observe_target_xmp(output,after,failure)){output.clear();return false;}
        failure=xmp_observation_failure::malformed;
        if(after.motion_photo!=before.motion_photo||
           after.motion_version!=before.motion_version||after.cover_us!=before.cover_us||after.items.size()!=before.items.size()||
           after.micro_video!=before.micro_video||after.micro_version!=before.micro_version||after.micro_offset!=before.micro_offset||
           after.micro_cover_us!=before.micro_cover_us||after.oppo_owner!=before.oppo_owner||after.oppo_version!=before.oppo_version||
           after.oppo_video_length!=before.oppo_video_length||after.primary_cover_us!=before.primary_cover_us||after.vivo_version!=before.vivo_version) {
            output.clear();return false;
        }
        for(size_t i=0;i<before.items.size();++i) {
            const auto& a=before.items[i];const auto& b=after.items[i];
            if(a.semantic!=b.semantic||a.mime!=b.mime||a.length!=b.length||a.padding!=b.padding||a.has_length!=b.has_length||a.has_padding!=b.has_padding) {
                output.clear();return false;
            }
        }
        failure=xmp_observation_failure::none;return true;
    }catch(...){output.clear();return false;}
}

bool serialize_google_v2_camera_attributes(std::string_view xml,std::string& output,xmp_observation_failure& failure) noexcept {
    return serialize_target_camera_attributes(xml,2,output,failure);
}

bool rewrite_target_primary_padding(std::string_view xml,uint64_t padding,std::string& output,xmp_observation_failure& failure,bool generated_target) noexcept {
    output.clear();failure=xmp_observation_failure::malformed;
    try {
        target_xmp_observation observed;
        if(!observe_target_xmp(xml,observed,failure)||!observed.directory_present||observed.items.empty()||
            observed.items[0].semantic!="Primary"||(!generated_target&&observed.live_claim)||observed.micro_claim||observed.foreign_claim)return false;
        std::vector<xmp_node> nodes;container_directory_info directory;
        if(!scan_xmp_tree(xml,nodes,true)||!find_container_directory(nodes,directory)||directory.items.empty())return false;
        const auto& primary=nodes[directory.items[0].node_index];
        std::string_view value;
        auto result=get_node_property_value_checked(nodes,primary,google_item_namespace,"Padding",value);
        if(result==node_property_result::absent&&primary.parent_index!=k_no_parent&&
            node_is(nodes[primary.parent_index],rdf_namespace,"li"))
            result=get_node_property_value_checked(nodes,nodes[primary.parent_index],google_item_namespace,"Padding",value);
        if(result==node_property_result::malformed)return false;
        output=xml;
        if(result==node_property_result::present){
            const size_t start=static_cast<size_t>(value.data()-xml.data());
            if(start>xml.size()||value.size()>xml.size()-start){output.clear();return false;}
            output.replace(start,value.size(),std::to_string(padding));
        }else{
            const auto binding=resolve_attribute_prefix_in_scope(nodes,primary.node_index,google_item_namespace,"Item");
            if(!primary.content_start||primary.content_start>xml.size())return false;
            size_t insert=primary.content_start-1;if(insert&&xml[insert-1]=='/')--insert;
            std::string insertion;
            if(binding.needs_xmlns)insertion+=" xmlns:"+binding.prefix+"=\""+std::string(google_item_namespace)+"\"";
            insertion+=" "+binding.prefix+":Padding=\""+std::to_string(padding)+"\"";
            output.insert(insert,insertion);
        }
        target_xmp_observation checked;
        if(!observe_target_xmp(output,checked,failure)||checked.items.empty()||checked.items[0].padding!=padding){output.clear();return false;}
        failure=xmp_observation_failure::none;return true;
    }catch(...){output.clear();return false;}
}

bool validate_jpeg_repair_xmp(std::string_view standard,std::string_view extension,std::string_view guid,
    uint32_t orientation,uint32_t width,uint32_t height) noexcept {
    target_xmp_observation observed;xmp_observation_failure failure{};
    if(!observe_target_xmp_packets(standard,extension,guid,observed,failure))return false;
    std::string mapped;
    if(!standard.empty()&&(!rewrite_bound_image_xmp_impl(standard,"image/jpeg","image/jpeg",
        orientation,width,height,mapped,failure,false,!extension.empty())||mapped!=standard))return false;
    if(!extension.empty()&&(!rewrite_bound_image_xmp_impl(extension,"image/jpeg","image/jpeg",
        orientation,width,height,mapped,failure,false)||mapped!=extension))return false;
    return true;
}

bool rewrite_neutral_image_xmp(std::string_view xml,std::string_view source_mime,std::string_view target_mime,
    uint32_t orientation,uint32_t width,uint32_t height,std::string& output,xmp_observation_failure& failure) noexcept {
    return rewrite_bound_image_xmp_impl(xml,source_mime,target_mime,orientation,width,height,output,failure,false);
}

bool rewrite_hdr_gainmap_owner_xmp(std::string_view xml,uint32_t orientation,uint32_t width,uint32_t height,
    std::string& output,xmp_observation_failure& failure) noexcept {
    output.clear();target_xmp_observation observed;
    if(xml.empty()||!observe_target_xmp(xml,observed,failure)||observed.directory_present)return false;
    return rewrite_bound_image_xmp_impl(xml,"image/jpeg","image/heic",orientation,width,height,output,failure,true);
}

bool rewrite_jpeg_gainmap_primary_xmp_to_heif(std::string_view xml,uint64_t source_gainmap_length,uint64_t source_primary_padding,
    uint32_t orientation,uint32_t width,uint32_t height,std::string& output,xmp_observation_failure& failure) noexcept {
    output.clear();failure=xmp_observation_failure::malformed;
    try {
        if(!source_gainmap_length)return false;
        if(xml.empty())return rewrite_bound_image_xmp_impl(xml,"image/jpeg","image/heic",orientation,width,height,output,failure,true);
        target_xmp_observation before;
        if(!observe_target_xmp(xml,before,failure)||before.live_claim||before.micro_claim||before.foreign_claim||before.extended_reference_present)return false;
        std::string reduced(xml);
        if(before.directory_present) {
            if(before.items.size()!=2||before.items[0].semantic!="Primary"||before.items[0].mime!="image/jpeg"||
                before.items[0].length||before.items[0].padding!=source_primary_padding||
                before.items[1].semantic!="GainMap"||before.items[1].mime!="image/jpeg"||
                !before.items[1].has_length||before.items[1].length!=source_gainmap_length||before.items[1].padding)return false;
            std::vector<xmp_node> nodes;container_directory_info directory;
            if(!scan_xmp_tree(xml,nodes,true)||!find_container_directory(nodes,directory)||directory.items.size()!=2)return false;
            const auto& map=nodes[directory.items[1].node_index];
            if(map.parent_index==k_no_parent)return false;const auto& li=nodes[map.parent_index];
            if(!node_is(map,google_container_namespace,"Item")||!map.children.empty()||
                !node_is(li,rdf_namespace,"li")||li.children.size()!=1||li.children[0]!=map.node_index||
                li.parent_index!=directory.seq_node_index||li.close_start==std::string_view::npos)return false;
            const auto declaration=[](const xmp_attribute& attr){return attr.name=="xmlns"||attr.name.starts_with("xmlns:");};
            for(const auto& attr:map.attributes)if(!declaration(attr)&&
                !(attr.resolved_uri==google_item_namespace&&(local_name(attr.name)=="Semantic"||local_name(attr.name)=="Mime"||
                    local_name(attr.name)=="Length"||local_name(attr.name)=="Padding")))return false;
            for(const auto& attr:li.attributes)if(!declaration(attr)&&
                !(attr.resolved_uri==rdf_namespace&&local_name(attr.name)=="parseType"&&attr.value=="Resource"))return false;
            const auto whitespace=[](std::string_view value){return std::all_of(value.begin(),value.end(),[](unsigned char c){return c==' '||c=='\t'||c=='\r'||c=='\n';});};
            if(!whitespace(map.text_value)||!whitespace(li.text_value))return false;
            const auto item_end=map.close_start==std::string_view::npos?map.content_start:xml.find('>',map.close_start)+1;
            if(li.content_start>map.tag_start||item_end>li.close_start||item_end<map.content_start||
                !whitespace(xml.substr(li.content_start,map.tag_start-li.content_start))||
                !whitespace(xml.substr(item_end,li.close_start-item_end)))return false;
            const auto end=xml.find('>',li.close_start);if(end==xml.npos||end<li.tag_start)return false;
            reduced.erase(li.tag_start,end+1-li.tag_start);
            std::string padded;
            if(!rewrite_target_primary_padding(reduced,0,padded,failure))return false;
            reduced=std::move(padded);
        }
        // Only the known JPEG layout item moved. Its GainMap pixels, metadata
        // and ownership must independently be attached to the actual HEIF auxl.
        return rewrite_bound_image_xmp_impl(reduced,"image/jpeg","image/heic",orientation,width,height,output,failure,true);
    }catch(...){output.clear();return false;}
}

bool remove_target_container_directory(std::string_view xml,std::string& output,xmp_observation_failure& failure) noexcept {
    output.clear();failure=xmp_observation_failure::malformed;
    try {
        std::vector<xmp_node> nodes;container_directory_info directory;
        if(!scan_xmp_tree(xml,nodes,true)||!find_container_directory(nodes,directory))return false;
        const auto& dir_node=nodes[directory.directory_node_index];
        const auto start=dir_node.tag_start;
        const auto close=dir_node.close_start;
        if(start==std::string_view::npos)return false;
        size_t end=std::string_view::npos;
        if(close!=std::string_view::npos) {
            end=xml.find('>',close);
            if(end!=std::string_view::npos)++end;
        }else {
            end=xml.find('>',start);
            if(end!=std::string_view::npos)++end;
        }
        if(end==std::string_view::npos||end<=start)return false;
        std::string stripped(xml);
        stripped.erase(start,end-start);
        output=std::move(stripped);
        failure=xmp_observation_failure::none;
        return true;
    }catch(...){output.clear();return false;}
}

bool reduce_embedded_heif_gainmap_layout(std::string_view xml,std::string& output,xmp_observation_failure& failure) noexcept {
    output.clear();failure=xmp_observation_failure::malformed;
    try {
        target_xmp_observation before;
        if(!observe_target_xmp(xml,before,failure)||before.live_claim||before.micro_claim||before.foreign_claim||
            before.extended_reference_present||!before.hdr_claim||!before.directory_present||before.items.size()!=2||
            before.items[0].semantic!="Primary"||before.items[0].mime!="image/heic"||before.items[0].length||
            (before.items[0].padding!=0&&before.items[0].padding!=8&&before.items[0].padding!=16)||
            before.items[1].semantic!="GainMap"||before.items[1].mime!="image/heic"||
            !before.items[1].has_length||before.items[1].length||before.items[1].padding)return false;
        std::vector<xmp_node> nodes;container_directory_info directory;
        if(!scan_xmp_tree(xml,nodes,true)||!find_container_directory(nodes,directory)||directory.items.size()!=2)return false;
        const auto& directory_node=nodes[directory.directory_node_index];
        if(directory_node.parent_index==k_no_parent)return false;
        const auto& owner=nodes[directory_node.parent_index];std::string_view about;
        if(!node_is(owner,rdf_namespace,"Description")||owner.parent_index==k_no_parent||
            !node_is(nodes[owner.parent_index],rdf_namespace,"RDF")||
            get_node_property_value_checked(nodes,owner,rdf_namespace,"about",about)!=node_property_result::present||!about.empty())return false;
        const auto& map=nodes[directory.items[1].node_index];if(map.parent_index==k_no_parent)return false;
        const auto& li=nodes[map.parent_index];
        if(!node_is(map,google_container_namespace,"Item")||!map.children.empty()||!node_is(li,rdf_namespace,"li")||
            li.children.size()!=1||li.children[0]!=map.node_index||li.parent_index!=directory.seq_node_index||li.close_start==std::string_view::npos)return false;
        const auto declaration=[](const xmp_attribute& a){return a.name=="xmlns"||a.name.starts_with("xmlns:");};
        for(const auto& a:map.attributes)if(!declaration(a)&&!(a.resolved_uri==google_item_namespace&&
            (local_name(a.name)=="Semantic"||local_name(a.name)=="Mime"||local_name(a.name)=="Length"||local_name(a.name)=="Padding")))return false;
        for(const auto& a:li.attributes)if(!declaration(a)&&!(a.resolved_uri==rdf_namespace&&local_name(a.name)=="parseType"&&a.value=="Resource"))return false;
        const auto whitespace=[](std::string_view value){return std::all_of(value.begin(),value.end(),[](unsigned char c){return c==' '||c=='\t'||c=='\r'||c=='\n';});};
        if(!whitespace(map.text_value)||!whitespace(li.text_value))return false;
        const auto item_end=map.close_start==std::string_view::npos?map.content_start:xml.find('>',map.close_start)+1;
        if(li.content_start>map.tag_start||item_end>li.close_start||item_end<map.content_start||
            !whitespace(xml.substr(li.content_start,map.tag_start-li.content_start))||!whitespace(xml.substr(item_end,li.close_start-item_end)))return false;
        const auto end=xml.find('>',li.close_start);if(end==xml.npos||end<li.tag_start)return false;
        std::string reduced(xml);reduced.erase(li.tag_start,end+1-li.tag_start);
        target_xmp_observation after;
        if(!observe_target_xmp(reduced,after,failure)||!after.hdr_claim||!after.directory_present||after.items.size()!=1||
            after.items[0].semantic!="Primary"||after.items[0].mime!="image/heic"||
            after.items[0].length!=before.items[0].length||after.items[0].padding!=before.items[0].padding)return false;
        output=std::move(reduced);failure=xmp_observation_failure::none;return true;
    }catch(...){output.clear();return false;}
}

bool rewrite_heif_gainmap_directory_to_jpeg(std::string_view xml,uint64_t gainmap_length,uint64_t primary_padding,
    std::string& output,xmp_observation_failure& failure) noexcept {
    output.clear();failure=xmp_observation_failure::malformed;
    try {
        target_xmp_observation before;
        if(!gainmap_length||!observe_target_xmp(xml,before,failure)||before.live_claim||before.micro_claim||
            before.foreign_claim||before.extended_reference_present||!before.directory_present||!before.hdr_claim||
            before.items.size()!=2||before.items[0].semantic!="Primary"||before.items[0].mime!="image/heic"||
            before.items[0].length||before.items[1].semantic!="GainMap"||before.items[1].mime!="image/heic"||
            !before.items[1].has_length||before.items[1].length||before.items[1].padding)return false;
        std::vector<xmp_node> nodes;container_directory_info directory;
        if(!scan_xmp_tree(xml,nodes,true)||!find_container_directory(nodes,directory)||directory.items.size()!=2)return false;
        constexpr std::string_view hdr="http://ns.adobe.com/hdr-gain-map/1.0/";
        size_t versions=0;
        for(const auto& node:nodes) {
            if(node.resolved_uri==hdr) {
                std::string_view value;
                if(local_name(node.tag_name)!="Version"||node.parent_index==k_no_parent||
                    !node_is(nodes[node.parent_index],rdf_namespace,"Description")||
                    get_node_property_value_checked(nodes,nodes[node.parent_index],hdr,"Version",value)!=node_property_result::present||value!="1.0")return false;
                ++versions;
            }
            for(const auto& attr:node.attributes)if(attr.resolved_uri==hdr) {
                if(!node_is(node,rdf_namespace,"Description")||local_name(attr.name)!="Version"||attr.value!="1.0")return false;
                ++versions;
            }
        }
        if(versions!=1)return false;
        struct replacement{size_t start,length;std::string value;};std::vector<replacement> changes;
        const auto replace=[&](const xmp_node& item,std::string_view name,std::string value,bool required) {
            std::string_view old;auto result=get_node_property_value_checked(nodes,item,google_item_namespace,name,old);
            if(result==node_property_result::absent&&item.parent_index!=k_no_parent&&node_is(nodes[item.parent_index],rdf_namespace,"li"))
                result=get_node_property_value_checked(nodes,nodes[item.parent_index],google_item_namespace,name,old);
            if(result==node_property_result::malformed||(required&&result!=node_property_result::present))return false;
            if(result==node_property_result::present) {
                const size_t at=static_cast<size_t>(old.data()-xml.data());if(at>xml.size()||old.size()>xml.size()-at)return false;
                changes.push_back({at,old.size(),std::move(value)});
            }
            return true;
        };
        const auto& primary=nodes[directory.items[0].node_index];const auto& gainmap=nodes[directory.items[1].node_index];
        if((primary_padding&&!before.items[0].has_padding)||!replace(primary,"Mime","image/jpeg",true)||
            !replace(primary,"Padding",std::to_string(primary_padding),false)||
            !replace(gainmap,"Mime","image/jpeg",true)||!replace(gainmap,"Length",std::to_string(gainmap_length),true))return false;
        std::sort(changes.begin(),changes.end(),[](const auto& a,const auto& b){return a.start<b.start;});
        for(size_t i=1;i<changes.size();++i)if(changes[i-1].start+changes[i-1].length>changes[i].start)return false;
        output=xml;for(auto i=changes.rbegin();i!=changes.rend();++i)output.replace(i->start,i->length,i->value);
        target_xmp_observation after;
        if(!observe_target_xmp(output,after,failure)||after.live_claim||after.micro_claim||after.foreign_claim||
            after.items.size()!=2||after.items[0].mime!="image/jpeg"||after.items[0].padding!=primary_padding||
            after.items[1].mime!="image/jpeg"||after.items[1].length!=gainmap_length){output.clear();return false;}
        failure=xmp_observation_failure::none;return true;
    }catch(...){output.clear();return false;}
}

bool rewrite_samsung_repair_xmp(std::string_view xml,uint64_t video_resource,uint64_t padding,
    uint64_t gainmap_length,uint32_t orientation,uint32_t width,uint32_t height,std::string& output,xmp_observation_failure& failure) noexcept {
    try {
        std::string padded;
        if(!rewrite_target_primary_padding(xml,padding,padded,failure,true))return false;
        target_xmp_observation observed;
        if(!observe_target_xmp(padded,observed,failure)||!observed.directory_present||observed.micro_claim||observed.foreign_claim)return false;
        std::vector<xmp_node> nodes;container_directory_info directory;
        if(!scan_xmp_tree(padded,nodes,true)||!find_container_directory(nodes,directory)||directory.items.size()!=observed.items.size())return false;
        if(orientation>1)for(const auto& node:nodes) {
            constexpr std::string_view recipe="http://ns.adobe.com/camera-raw-settings/1.0/";
            if(node.resolved_uri==recipe)return false;
            for(const auto& attr:node.attributes)if(attr.resolved_uri==recipe)return false;
        }
        struct edit {size_t at,length;std::string value;};std::vector<edit> edits;
        const auto property=[&](const xmp_node& owner,std::string_view ns,std::string_view key,uint64_t replacement,bool required) {
            std::string_view value;auto result=get_node_property_value_checked(nodes,owner,ns,key,value);
            if(result==node_property_result::absent&&owner.parent_index!=k_no_parent&&node_is(nodes[owner.parent_index],rdf_namespace,"li"))
                result=get_node_property_value_checked(nodes,nodes[owner.parent_index],ns,key,value);
            if(result==node_property_result::absent)return !required;
            if(result!=node_property_result::present)return false;
            const size_t at=static_cast<size_t>(value.data()-padded.data());if(at>padded.size()||value.size()>padded.size()-at)return false;
            edits.push_back({at,value.size(),std::to_string(replacement)});return true;
        };
        bool video=false;
        for(size_t i=0;i<observed.items.size();++i) {
            const auto& item=observed.items[i];const auto& node=nodes[directory.items[i].node_index];
            if(item.semantic=="MotionPhoto") {if(video||!property(node,google_item_namespace,"Length",video_resource,true))return false;video=true;}
            else if(item.semantic=="GainMap"&&item.mime=="image/jpeg") {
                if(!gainmap_length||!property(node,google_item_namespace,"Length",gainmap_length,true))return false;
            }
        }
        if(!video)return false;
        if(orientation>1)for(const auto& node:nodes)if(node_is(node,rdf_namespace,"Description")) {
            if(!property(node,"http://ns.adobe.com/tiff/1.0/","Orientation",1,false)||
               !property(node,"http://ns.adobe.com/tiff/1.0/","ImageWidth",orientation>=5?height:width,false)||
               !property(node,"http://ns.adobe.com/tiff/1.0/","ImageLength",orientation>=5?width:height,false)||
               !property(node,"http://ns.adobe.com/exif/1.0/","PixelXDimension",orientation>=5?height:width,false)||
               !property(node,"http://ns.adobe.com/exif/1.0/","PixelYDimension",orientation>=5?width:height,false))return false;
        }
        std::sort(edits.begin(),edits.end(),[](const auto&a,const auto&b){return a.at>b.at;});output=padded;size_t bound=output.size();
        for(const auto& edit:edits){if(edit.at+edit.length>bound)return false;output.replace(edit.at,edit.length,edit.value);bound=edit.at;}
        target_xmp_observation after;
        return observe_target_xmp(output,after,failure)&&after.items.size()==observed.items.size()&&
            after.cover_present==observed.cover_present&&after.cover_us==observed.cover_us&&after.hdr_claim==observed.hdr_claim;
    }catch(...){failure=xmp_observation_failure::malformed;return false;}
}

} // namespace lpb::media
