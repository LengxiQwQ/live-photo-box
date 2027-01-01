#include "platform/windows_readonly_mapping.h"
#include <objbase.h>
#include "media/target_writer.h"
#include "media/media_inspector.h"
#include "media/target_video_observation.h"
#include "media/target_primary_observation.h"
#include "media/image_exif_mapping.h"
#include "media/heic_backend.h"
#include "media/compound_primary.h"
#include "media/jpeg_gainmap_mpf.h"
#include "media/jpeg_mpf_vendor.h"
#include "media/ordinary_metadata_container.h"
#include "metadata/jpeg.h"
#include "containers/heif_internal.h"
#include "foundation/internal.h"
#include "foundation/sha256_core.h"
#include "platform/windows_filesystem.h"
#include "protocols/target_structure.h"
#include "containers/isobmff.h"
#include "containers/isobmff_video_profile.h"
#include "protocols/google_v2_writer.h"
#include "protocols/huawei_target.h"
#include "protocols/samsung_target.h"
#include "protocols/dual_file_target.h"
#include "media/video_sync_samples.h"
#include "media/neutral_timing.h"
#include "media/video_sidecar_bridge.h"
#include "media/vivo_modern_inventory.h"
#include <array>
#include <string_view>

static_assert(sizeof(lpb_target_writer_artifact_v1)==1112);
static_assert(offsetof(lpb_target_writer_artifact_v1,expected_identity)==24);
static_assert(offsetof(lpb_target_writer_artifact_v1,sha256)==56);
static_assert(offsetof(lpb_target_writer_artifact_v1,path_utf8)==88);
static_assert(sizeof(lpb_target_writer_request_v1)==1080);
static_assert(offsetof(lpb_target_writer_request_v1,artifacts)==32);
static_assert(offsetof(lpb_target_writer_request_v1,cover_timestamp_us)==40);
static_assert(offsetof(lpb_target_writer_request_v1,staging_directory_utf8)==56);
static_assert(sizeof(lpb_target_writer_output_v1)==144);
static_assert(sizeof(lpb_target_writer_status_v1)==32);
static_assert(sizeof(lpb_target_auxiliary_v2)==1568);
static_assert(offsetof(lpb_target_auxiliary_v2,materialized)==456);
static_assert(sizeof(lpb_target_writer_request_v2)==1248);
static_assert(offsetof(lpb_target_writer_request_v2,auxiliaries)==1104);

struct lpb_target_writer_session {
    lpb_context* owner{};
    uint64_t token{},generation{};
    lpb_target_writer_request_v1 request{};
    std::array<lpb_target_writer_artifact_v1,5> artifacts{};
    std::array<windows_readonly_source,5> inputs;
    std::array<lpb_file_identity,5> observed{};
    std::array<std::array<uint8_t,32>,5> hashes{};
    uint32_t input_count{2};
    bool extended{},primary_timestamp_present{};
    int64_t primary_timestamp_us{};
    std::string primary_identity;
    std::vector<lpb_target_auxiliary_v2> auxiliaries;
    bool ordinary_present{};
    lpb_target_ordinary_metadata_v1 ordinary{};
    uint32_t ordinary_input_index{UINT32_MAX};
    std::array<uint32_t,2> auxiliary_input_indices{UINT32_MAX,UINT32_MAX};
    lpb::media::target_primary_observation primary_facts;
    lpb::target::huawei_movie_plan huawei_movie;
    lpb::media::user_comment_mapping comment_mapping;
    std::vector<uint8_t> samsung_suffix;
    std::shared_ptr<lpb::media::compound_primary_proof> compound;
    std::array<uint8_t,32> fingerprint{};
    uint32_t state{},failure{};
    bool content_rejected{};
#if defined(LPB_NATIVE_TEST_HARNESS)
    bool test_reject_content{};
#endif
    bool release_requested{};
    uint32_t active_reads{};
    std::mutex stage_io;
    std::unique_ptr<windows_owned_output> stage;
    std::unique_ptr<windows_owned_output> video_stage;
    lpb_target_writer_output_v1 video_output{};
    uint32_t cover_frame{};
    uint64_t trimmed_video_length{};
    int64_t effective_cover_timestamp_us{};
    int64_t effective_primary_timestamp_us{};
    std::string pairing_id;
    lpb_target_writer_output_v1 output{};
    void* directory{};
    ~lpb_target_writer_session() noexcept { if(stage)stage->abort_and_confirm();if(video_stage)video_stage->abort_and_confirm();if(directory)CloseHandle(directory); }
};
bool lpb_abort_target_writer_stages(lpb_context* context) noexcept {
    if(!context)return false;
    bool confirmed=true;
    try {
        // Finalization is exclusive: active_operations is zero. No callbacks.
        for(const auto& session:context->target_writer_plans)
            {
                if(session->stage&&!session->stage->abort_and_confirm())confirmed=false;
                if(session->video_stage&&!session->video_stage->abort_and_confirm())confirmed=false;
            }
        context->target_writer_plans.clear();
    }catch(...){return false;}
    return confirmed;
}
namespace {
constexpr uint32_t failure_unsupported=1,failure_malformed=2,failure_identity=4,failure_io=5;
bool fixed_utf8(const char* value,size_t capacity) noexcept {
    const size_t n=static_cast<size_t>(std::find(value,value+capacity,'\0')-value);
    if(!n||n==capacity||n>static_cast<size_t>(INT_MAX))return false;
    for(size_t i=n+1;i<capacity;++i)if(value[i])return false;
    return MultiByteToWideChar(CP_UTF8,MB_ERR_INVALID_CHARS,value,static_cast<int>(n),nullptr,0)>0;
}
bool identity_equal(const lpb_file_identity& a,const lpb_file_identity& b) noexcept {
    return a.volume_serial==b.volume_serial&&a.file_index==b.file_index&&
        a.file_size==b.file_size&&a.link_count==b.link_count;
}
template<size_t N> bool fixed_text(const char (&value)[N]) noexcept {
    return std::find(value,value+N,'\0')!=value+N&&value[0]&&fixed_utf8(value,N);
}
bool zero_bytes(const void* value,size_t size) noexcept {
    const auto* bytes=static_cast<const uint8_t*>(value);
    return std::all_of(bytes,bytes+size,[](uint8_t v){return v==0;});
}
uint64_t token_of(lpb_target_writer_plan* value) noexcept {
    return static_cast<uint64_t>(reinterpret_cast<uintptr_t>(value));
}
std::shared_ptr<lpb_target_writer_session> find_locked(lpb_context* context,lpb_target_writer_plan* plan) {
    for(const auto& record:context->target_writer_plans)
        if(record->token==token_of(plan)&&record->owner==context)return record;
    return {};
}
bool destruction_requested(lpb_context* context) {
    std::scoped_lock lock(context->lifetime_mutex);
    return context->destroy_requested;
}
lpb_result check_cancel(lpb_context* context) {
    const auto result=lpb_context_check_cancelled(context);
    if(result!=LPB_RESULT_OK)return result;
    if(destruction_requested(context))return LPB_RESULT_CANCELLED;
    return LPB_RESULT_OK;
}
lpb_result hash_reader(lpb_context* context,const lpb::random_access_reader& reader,uint8_t output[32]) {
    lpb::crypto::sha256_ctx hash;
    std::vector<uint8_t> buffer(1024*1024);
    for(uint64_t p=0;p<reader.length;) {
        const auto cancel=check_cancel(context);if(cancel!=LPB_RESULT_OK)return cancel;
        const size_t count=static_cast<size_t>(std::min<uint64_t>(buffer.size(),reader.length-p));
        if(!reader.read_exact(p,std::span<uint8_t>(buffer.data(),count)))return LPB_RESULT_INTERNAL_ERROR;
        hash.update(buffer.data(),count);p+=count;
    }
    hash.finalize(output);return LPB_RESULT_OK;
}
struct prefix_reader_slice {
    lpb::random_access_reader base{};
    uint64_t prefix_length{};
    static bool read(void* user,uint64_t offset,std::span<uint8_t> out) noexcept {
        const auto* self=static_cast<const prefix_reader_slice*>(user);
        if(!self||offset>self->prefix_length||out.size()>self->prefix_length-offset)return false;
        return self->base.read_exact(offset,out);
    }
    lpb::random_access_reader view() noexcept { return {prefix_length,this,read}; }
};
// Strip recognized foreign vendor trailing top-level UUID boxes that occur
// strictly after the final moov/mdat boxes (preserving zero stco/co64 shift):
// - Non-vivo targets strip trailing `vivoMediaEStream` and `vivoMediaExtInfo`.
// - Non-Huawei/Honor targets strip trailing Honor `extend_type_matr` ("ix...").
uint64_t compute_target_video_trimmed_length(const lpb::random_access_reader& source,uint32_t target_profile) noexcept {
    const bool strip_vivo=(target_profile!=LPB_TARGET_VIVO_MODERN&&target_profile!=LPB_TARGET_VIVO_LEGACY);
    const bool strip_honor=(target_profile!=LPB_TARGET_HUAWEI);
    if(!strip_vivo&&!strip_honor)return source.length;
    try {
        const auto boxes=scan_top_level_boxes(source);
        if(boxes.empty()||boxes.back().offset+boxes.back().size!=source.length)return source.length;
        constexpr std::array<uint8_t,16> vivo_estream{
            0x76,0x69,0x76,0x6f,0x4d,0x65,0x64,0x69,0x61,0x45,0x53,0x74,0x72,0x65,0x61,0x6d};
        constexpr std::array<uint8_t,16> vivo_extinfo{
            0x76,0x69,0x76,0x6f,0x4d,0x65,0x64,0x69,0x61,0x45,0x78,0x74,0x49,0x6e,0x66,0x6f};
        constexpr std::array<uint8_t,16> honor_extend_matr{
            0x65,0x78,0x74,0x65,0x6e,0x64,0x5f,0x74,0x79,0x70,0x65,0x5f,0x6d,0x61,0x74,0x72};
        size_t keep_count=boxes.size();
        while(keep_count>0) {
            const auto& box=boxes[keep_count-1];
            if(std::memcmp(box.type,"uuid",4)!=0||box.size<box.header_size+16)break;
            std::array<uint8_t,16> user{};
            if(!source.read_exact(box.offset+box.header_size,user))return source.length;
            bool is_foreign=false;
            if(strip_vivo&&(user==vivo_estream||user==vivo_extinfo)) {
                is_foreign=true;
            } else if(strip_honor&&user==honor_extend_matr&&box.size>=box.header_size+18) {
                std::array<uint8_t,2> suffix{};
                if(!source.read_exact(box.offset+box.header_size+16,suffix))return source.length;
                if(suffix[0]=='i'&&suffix[1]=='x')is_foreign=true;
            }
            if(!is_foreign)break;
            --keep_count;
        }
        if(keep_count==boxes.size()||keep_count==0)return source.length;
        bool saw_moov=false,saw_mdat=false;
        for(size_t i=0;i<keep_count;++i) {
            if(std::memcmp(boxes[i].type,"moov",4)==0)saw_moov=true;
            else if(std::memcmp(boxes[i].type,"mdat",4)==0)saw_mdat=true;
        }
        if(!saw_moov||!saw_mdat)return source.length;
        return boxes[keep_count].offset;
    } catch(...) {
        return source.length;
    }
}
lpb_result observe_extended_primary(lpb_context* context,lpb_target_writer_session& session,
    std::span<const uint8_t> primary) {
    std::string error;
    auto& facts=session.primary_facts;
    if(!(session.compound?lpb::media::validate_compound_primary(primary,*session.compound,facts,error):
        lpb::media::observe_target_primary(primary,facts,error))) {
        set_error(context,error.c_str());return LPB_RESULT_INVALID_ARGUMENT;
    }
    if(static_cast<uint32_t>(facts.container)!=session.artifacts[0].container||
        lpb::media::target_primary_has_live_binding(facts)||facts.xmp.foreign_claim) {
        set_error(context,"Prepared primary container differs or retains source live binding.");return LPB_RESULT_UNSUPPORTED;
    }
    if(!facts.exif_payload.empty()) {
        const auto neutral=lpb::media::observe_target_neutral_exif(facts.exif_payload);
        if(neutral!=LPB_RESULT_OK)return neutral;
    }
    if(facts.container==LPB_IMAGE_CONTAINER_HEIC) {
        const auto valid=lpb::media::validate_heic_bytes(context,primary);
        if(valid!=LPB_RESULT_OK)return valid;
    }
    if(session.auxiliaries.size()>2)return LPB_RESULT_INVALID_ARGUMENT;
    if(session.request.target_profile>=LPB_TARGET_GOOGLE_V1&&session.request.target_profile<=LPB_TARGET_SAMSUNG&&
        std::any_of(facts.auxiliaries.begin(),facts.auxiliaries.end(),[](const auto& a){return a.semantic=="MpfAuxiliaryImage"||(a.semantic=="GainMap"&&a.selector_kind==4);})) {
        lpb::media::mpf_vendor_primary vendor;
        if(session.auxiliaries.size()!=1||(session.auxiliaries[0].representation!=1&&session.auxiliaries[0].representation!=3)||
            facts.container!=LPB_IMAGE_CONTAINER_JPEG||
            facts.xmp.items.size()>1||!lpb::media::observe_cross_target_mpf_primary(primary,vendor,error)) {
            set_error(context,("Cross-target MPF ownership: "+error).c_str());return LPB_RESULT_UNSUPPORTED;
        }
    }
    std::vector<uint32_t> selected;
    for(size_t i=0;i<session.auxiliaries.size();++i) {
        auto& requested=session.auxiliaries[i];
        const std::string_view semantic=requested.semantic;
        if(requested.representation==1||requested.representation==3) {
            const lpb::media::target_primary_auxiliary* match=nullptr;
            for(size_t j=0;j<facts.auxiliaries.size();++j) {
                const auto& actual=facts.auxiliaries[j];
                const bool resolve=requested.selector_kind==0&&requested.selector_id==0&&actual.semantic==semantic&&
                    actual.relationship==requested.relationship&&actual.range.offset==requested.embedded_offset&&actual.range.length==requested.byte_length;
                if(resolve||(actual.selector_kind==requested.selector_kind&&actual.selector_id==requested.selector_id)) {
                    if(match||std::find(selected.begin(),selected.end(),static_cast<uint32_t>(j))!=selected.end())return LPB_RESULT_INVALID_ARGUMENT;
                    match=&actual;selected.push_back(static_cast<uint32_t>(j));
                }
            }
            if(!match||match->semantic!=semantic||match->relationship!=requested.relationship||
                match->range.offset!=requested.embedded_offset||match->range.length!=requested.byte_length||
                match->range.offset>primary.size()||match->range.length>primary.size()-match->range.offset) {
                set_error(context,"Auxiliary request does not match the actual owner/selector/semantic graph.");return LPB_RESULT_INVALID_ARGUMENT;
            }
            requested.selector_kind=match->selector_kind;requested.selector_id=match->selector_id;
            uint8_t hash[32]{};lpb::crypto::sha256_ctx digest;
            digest.update(primary.data()+static_cast<size_t>(match->range.offset),static_cast<size_t>(match->range.length));digest.finalize(hash);
            if(std::memcmp(hash,requested.sha256,32))return LPB_RESULT_SOURCE_CHANGED;
        }else {
            for(const auto& actual:facts.auxiliaries)if(actual.semantic==semantic) {
                set_error(context,"Detached auxiliary would duplicate an embedded semantic asset.");return LPB_RESULT_INVALID_ARGUMENT;
            }
        }
        const uint32_t index=session.auxiliary_input_indices[i];
        if(index!=UINT32_MAX) {
            if(session.inputs[index].size()!=requested.byte_length||std::memcmp(session.hashes[index].data(),requested.sha256,32))return LPB_RESULT_SOURCE_CHANGED;
            // GainMap is one neutral image. Original is an immutable scoped
            // image asset whose historical metadata is not primary authority.
            std::vector<uint8_t> bytes;
            if(!session.inputs[index].read_all_bounded(4,32ULL*1024*1024,bytes))return LPB_RESULT_UNSUPPORTED;
            if(semantic=="Original") {
                if(!lpb::media::observe_original_jpeg_asset(bytes,error)) {
                    set_error(context,error.c_str());return LPB_RESULT_INVALID_ARGUMENT;
                }
                continue;
            }
            if(semantic=="GainMap") {
                if(!lpb::media::observe_gainmap_jpeg_asset(bytes,error)) {
                    set_error(context,error.c_str());return LPB_RESULT_INVALID_ARGUMENT;
                }
                continue;
            }
            lpb::media::target_primary_observation auxiliary;
            if(!lpb::media::observe_target_primary(bytes,auxiliary,error)) {
                set_error(context,("Materialized auxiliary observation: "+error).c_str());return LPB_RESULT_INVALID_ARGUMENT;
            }
            if(lpb::media::target_primary_has_live_binding(auxiliary)||auxiliary.xmp.foreign_claim||
                !auxiliary.auxiliaries.empty()) {
                set_error(context,"Materialized auxiliary retains a live binding or an unrepresented nested auxiliary graph.");return LPB_RESULT_INVALID_ARGUMENT;
            }
            if(!auxiliary.exif_payload.empty()) {
                const auto neutral=lpb::media::observe_target_neutral_exif(auxiliary.exif_payload);if(neutral!=LPB_RESULT_OK)return neutral;
            }
        }
    }
    const bool strict = (session.request.reserved0 == 0);
    if(strict && selected.size()!=facts.auxiliaries.size()) {
        set_error(context,"Prepared auxiliary graph has unrepresented assets; Strict cannot discard them.");return LPB_RESULT_UNSUPPORTED;
    }
    if(strict && facts.xmp.hdr_claim&&std::none_of(session.auxiliaries.begin(),session.auxiliaries.end(),
        [](const auto& asset){return std::string_view(asset.semantic)=="GainMap";})) {
        set_error(context,"HDR metadata has no represented GainMap semantic asset.");return LPB_RESULT_UNSUPPORTED;
    }
    return LPB_RESULT_OK;
}
lpb_result observe_inputs(lpb_context* context,lpb_target_writer_session& session) {
    windows_readonly_mapping primary_mapping;
    if(!primary_mapping.open(session.inputs[0])) {
        set_error(context,"[IO] Writer cannot map its pinned primary object.");
        return LPB_RESULT_INTERNAL_ERROR;
    }
    const auto primary = primary_mapping.bytes();
    lpb_result result;
    if(session.extended) result=observe_extended_primary(context,session,primary);
    else {
        std::vector<uint8_t> legacy;
        if(!session.inputs[0].read_all_bounded(4,32ULL*1024*1024,legacy))return LPB_RESULT_UNSUPPORTED;
        result=lpb::media::observe_target_writer_primary(context,legacy);
    }
    if(result!=LPB_RESULT_OK)return result;
    if(session.ordinary_present) {
        std::vector<uint8_t> raw;lpb::media::ordinary_metadata::observed_capsule existing;
        if(session.ordinary_input_index>=session.input_count||
            !session.inputs[session.ordinary_input_index].read_all_bounded(11,32ULL*1024*1024,raw)||
            !lpb::media::ordinary_metadata::complete_record_block(raw)) {
            set_error(context,"[Malformed] Ordinary metadata artifact is not one complete self-relative record block.");return LPB_RESULT_INVALID_ARGUMENT;
        }
        const auto presence=session.primary_facts.container==LPB_IMAGE_CONTAINER_HEIC
            ?lpb::media::ordinary_metadata::observe_heif_capsule(primary,existing)
            :lpb::media::ordinary_metadata::observe_jpeg_capsule(primary,existing);
        if(presence!=lpb::media::ordinary_metadata::observation::absent) {
            set_error(context,"[Unsupported] Ordinary metadata is already embedded or has a malformed namespace owner.");return LPB_RESULT_UNSUPPORTED;
        }
    }
    if(!session.extended&&session.artifacts[0].container!=LPB_IMAGE_CONTAINER_JPEG) {
        set_error(context,"[Malformed] Writer observed JPEG differs from requested image container.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    const uint32_t format=session.request.media_format;
    const bool huawei=session.request.target_profile==LPB_TARGET_HUAWEI;
    const bool samsung=session.request.target_profile==LPB_TARGET_SAMSUNG;
    const bool pair=session.request.target_profile==LPB_TARGET_APPLE||session.request.target_profile==LPB_TARGET_VIVO_LEGACY;
    const bool vivo_modern=session.request.target_profile==LPB_TARGET_VIVO_MODERN;
    session.cover_frame=0;
    if(huawei&&(!session.extended||(format==4&&session.artifacts[1].video_codec!=3))) {
        set_error(context,"[Unsupported] Explicit Huawei HEVC profile requires prepared HEVC/AAC.");return LPB_RESULT_UNSUPPORTED;
    }
    if(format>1&&(!session.extended||!((format==3&&(session.request.target_profile==2||session.request.target_profile==LPB_TARGET_APPLE))||(format==2&&samsung)||((format==2||format==4)&&huawei))||
        session.primary_facts.container!=LPB_IMAGE_CONTAINER_HEIC))return LPB_RESULT_UNSUPPORTED;
    const bool mp4=session.artifacts[1].container==LPB_VIDEO_CONTAINER_MP4;
    if(session.artifacts[1].container!=static_cast<uint32_t>((format==0||format==2||format==4)?LPB_VIDEO_CONTAINER_MP4:LPB_VIDEO_CONTAINER_MOV)) {
        set_error(context,"[Malformed] Requested target format and prepared video container differ.");return LPB_RESULT_INVALID_ARGUMENT;
    }
    lpb::media::target_video_observation video;
    lpb::media::target_video_diagnostic diagnostic;
    if(!lpb::media::observe_target_video(session.inputs[1].reader(),mp4,video,diagnostic)) {
        set_error(context,diagnostic.reason.c_str());
        return diagnostic.failure==lpb::media::target_video_failure::unsupported||
            diagnostic.failure==lpb::media::target_video_failure::source_binding?LPB_RESULT_UNSUPPORTED:
            diagnostic.failure==lpb::media::target_video_failure::io?LPB_RESULT_INTERNAL_ERROR:LPB_RESULT_INVALID_ARGUMENT;
    }
    if(video.media.quicktime!=(format==1||format==3)||video.media.video_codec!=session.artifacts[1].video_codec) {
        set_error(context,"[Malformed] Actual observed video container/codec differs from prepared expectation.");return LPB_RESULT_INVALID_ARGUMENT;
    }
    if(video.profile.classification!=lpb::media::video_profile_class::ordinary_sdr&&
        (!session.extended||video.profile.classification!=lpb::media::video_profile_class::preservation_critical)) {
        set_error(context,"[Unsupported] HDR video profile integration pending.");return LPB_RESULT_UNSUPPORTED;
    }
    const auto& timeline=video.media.timeline;
    if(!timeline.visible_sample_count)return LPB_RESULT_INVALID_ARGUMENT;
    session.trimmed_video_length=compute_target_video_trimmed_length(session.inputs[1].reader(),session.request.target_profile);
    session.effective_cover_timestamp_us=session.request.cover_timestamp_us;
    session.effective_primary_timestamp_us=session.primary_timestamp_us;
    const bool clamp_target_xmp_eof=
        session.request.target_profile==LPB_TARGET_GOOGLE_V1||
        session.request.target_profile==LPB_TARGET_GOOGLE_V2||
        session.request.target_profile==LPB_TARGET_OPPO||
        session.request.target_profile==LPB_TARGET_VIVO_MODERN||
        session.request.target_profile==LPB_TARGET_SAMSUNG;
    if(session.request.cover_timestamp_present) {
        const auto requested=session.request.cover_timestamp_us;
        if(requested<0||requested>INT64_MAX/10) {
            set_error(context,"[Malformed] Writer cover timestamp is outside the supported nonnegative time range.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        bool found=false;
        for(const auto& sample:timeline.presentation_order)if(sample.visible&&sample.normalized_time_100ns>=0&&sample.duration_100ns>0) {
            const int64_t stamp=requested*10;
            if(stamp>=sample.normalized_time_100ns && stamp-sample.normalized_time_100ns<sample.duration_100ns)found=true;
        }
        if(!found&&clamp_target_xmp_eof&&video.has_last_frame_pts&&requested==video.video_duration_us) {
            found=true;
        }
        if(!found) {
            set_error(context,"[Malformed] Writer cover timestamp does not select an observed visible video sample.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        if(clamp_target_xmp_eof&&video.has_last_frame_pts&&requested>video.last_frame_pts_us) {
            session.effective_cover_timestamp_us=video.last_frame_pts_us;
        }
    }
    // Sub-millisecond forward snap matching neutral_timing.cpp (500 us): absorbs
    // clock-rounding deficits just below a frame's PTS (e.g. OPPO's 12.4 us
    // shortfall below frame 40) so emitted cover_frame agrees with Neutral Timing.
    constexpr int64_t kCoverBoundaryForwardSnap100ns = 5000;
    const auto resolve_cover_frame = [&](int64_t cover_timestamp_us, uint32_t& out_frame) -> lpb_result {
        std::vector<const isobmff_video_presentation_sample*> visible_samples;
        visible_samples.reserve(timeline.presentation_order.size());
        for(const auto& sample:timeline.presentation_order)if(sample.visible) {
            if(sample.normalized_time_100ns<0||sample.duration_100ns<=0)return LPB_RESULT_UNSUPPORTED;
            visible_samples.push_back(&sample);
        }
        const int64_t stamp=cover_timestamp_us*10;
        size_t matched=0U;
        uint32_t hits=0U;
        for(size_t i=0U;i<visible_samples.size();++i) {
            const auto* sample=visible_samples[i];
            if(stamp>=sample->normalized_time_100ns&&stamp-sample->normalized_time_100ns<sample->duration_100ns) {
                matched=i;++hits;
            }
        }
        if(hits!=1U)return LPB_RESULT_INVALID_ARGUMENT;
        if(matched+1U<visible_samples.size()) {
            const int64_t next_time=visible_samples[matched+1U]->normalized_time_100ns;
            if(next_time>stamp&&(next_time-stamp)<=kCoverBoundaryForwardSnap100ns)++matched;
        }
        out_frame=static_cast<uint32_t>(matched);
        return LPB_RESULT_OK;
    };
    if(pair) {
        if(!session.extended||!session.request.cover_timestamp_present||session.primary_timestamp_present||session.ordinary_present)
            return LPB_RESULT_UNSUPPORTED;
        const auto frame_res=resolve_cover_frame(session.request.cover_timestamp_us,session.cover_frame);
        if(frame_res!=LPB_RESULT_OK)return frame_res;
    }
    if(vivo_modern&&session.request.cover_timestamp_present) {
        const auto frame_res=resolve_cover_frame(session.effective_cover_timestamp_us,session.cover_frame);
        if(frame_res!=LPB_RESULT_OK)return frame_res;
    }
    if(session.extended&&session.primary_timestamp_present) {
        if(session.primary_timestamp_us<0||session.primary_timestamp_us>INT64_MAX/10)return LPB_RESULT_INVALID_ARGUMENT;
        const auto stamp=session.primary_timestamp_us*10;
        const bool primary_found=std::any_of(timeline.presentation_order.begin(),timeline.presentation_order.end(),[&](const auto& sample){
            return sample.visible&&sample.normalized_time_100ns>=0&&sample.duration_100ns>0&&
                stamp>=sample.normalized_time_100ns&&stamp-sample.normalized_time_100ns<sample.duration_100ns;
        })||(clamp_target_xmp_eof&&video.has_last_frame_pts&&session.primary_timestamp_us==video.video_duration_us);
        if(!primary_found)return LPB_RESULT_INVALID_ARGUMENT;
        if(clamp_target_xmp_eof&&video.has_last_frame_pts&&session.primary_timestamp_us>video.last_frame_pts_us) {
            session.effective_primary_timestamp_us=video.last_frame_pts_us;
        }
    }
    if(session.request.target_profile==LPB_TARGET_OPPO&&(!session.extended||!session.primary_timestamp_present)) {
        if(session.request.cover_timestamp_present) {
            session.primary_timestamp_us = session.request.cover_timestamp_us;
            session.effective_primary_timestamp_us = session.effective_cover_timestamp_us;
            session.primary_timestamp_present = true;
        } else {
            set_error(context,"OPlus original capture timestamp is unknown; cannot invent one from current cover.");return LPB_RESULT_UNSUPPORTED;
        }
    }
    if(huawei) {
        if(video.media.aac_audio_tracks>1||video.media.other_audio_tracks!=0) {
            set_error(context,"[Unsupported] Huawei requires a validated main video and at most one AAC audio track; non-AAC audio requires preparation.");return LPB_RESULT_UNSUPPORTED;
        }
        if(!session.request.cover_timestamp_present||session.primary_timestamp_present) {
            set_error(context,"[Unsupported] Huawei requires a known current cover without source capture history.");return LPB_RESULT_UNSUPPORTED;
        }
        if(std::any_of(session.auxiliaries.begin(),session.auxiliaries.end(),[](const auto& a){return a.representation!=1&&a.representation!=3;})) {
            set_error(context,"[Unsupported] Detached Huawei image auxiliaries require explicit primary representation.");return LPB_RESULT_UNSUPPORTED;
        }
        std::string error;
        prefix_reader_slice video_slice{session.inputs[1].reader(),session.trimmed_video_length};
        if(!lpb::target::prepare_huawei_movie(video_slice.view(),session.request.cover_timestamp_us,session.huawei_movie,error)) {
            set_error(context,error.c_str());return LPB_RESULT_INVALID_ARGUMENT;
        }
    }
    if(samsung&&(!session.extended||session.primary_timestamp_present||std::any_of(session.auxiliaries.begin(),session.auxiliaries.end(),
        [](const auto& a){return a.representation!=1&&a.representation!=3;}))) {
        set_error(context,"[Unsupported] Samsung requires an explicitly bound embedded primary auxiliary graph.");return LPB_RESULT_UNSUPPORTED;
    }
    return LPB_RESULT_OK;
}
void fingerprint(lpb_target_writer_session& session) noexcept {
    lpb::crypto::sha256_ctx hash;
    const auto integer=[&](uint64_t value){uint8_t bytes[8]{};for(unsigned i=0;i<8;++i)bytes[i]=static_cast<uint8_t>(value>>(i*8));hash.update(bytes,8);};
    integer(session.request.target_profile);integer(session.request.target_version);integer(session.request.media_format);
    integer(session.request.cover_timestamp_present);integer(static_cast<uint64_t>(session.request.cover_timestamp_us));
    integer(session.extended);integer(session.primary_timestamp_present);integer(static_cast<uint64_t>(session.primary_timestamp_us));
    hash.update(reinterpret_cast<const uint8_t*>(session.primary_identity.data()),session.primary_identity.size());
    if(session.compound) {
        integer(session.compound->token);integer(session.compound->known_length);integer(session.compound->opaque_length);
        hash.update(session.compound->opaque_sha256.data(),32);
    }
    for(const auto& auxiliary:session.auxiliaries)hash.update(reinterpret_cast<const uint8_t*>(&auxiliary),sizeof(auxiliary));
    if(session.ordinary_present) {
        integer(0x4c50424d00000001ULL);integer(session.ordinary.kind);integer(session.ordinary.owner_index);
        hash.update(reinterpret_cast<const uint8_t*>(session.ordinary.stable_identity),sizeof(session.ordinary.stable_identity));
        hash.update(reinterpret_cast<const uint8_t*>(session.ordinary.owner_identity),sizeof(session.ordinary.owner_identity));
        hash.update(reinterpret_cast<const uint8_t*>(session.ordinary.semantic),sizeof(session.ordinary.semantic));
        hash.update(reinterpret_cast<const uint8_t*>(session.ordinary.relationship),sizeof(session.ordinary.relationship));
    }
    for(size_t i=0;i<session.input_count;++i) {
        integer(session.artifacts[i].role);integer(session.artifacts[i].container);integer(session.artifacts[i].video_codec);
        integer(session.observed[i].volume_serial);integer(session.observed[i].file_index);
        integer(session.observed[i].file_size);integer(session.observed[i].link_count);
        hash.update(session.hashes[i].data(),32);
    }
    hash.finalize(session.fingerprint.data());
}
lpb_result revalidate(lpb_context* context,lpb_target_writer_session& session) {
    if(session.compound&&session.compound->revoked)return LPB_RESULT_AUTHORITY_VIOLATION;
    for(size_t i=0;i<session.input_count;++i) {
        lpb_file_identity current{};
        if(!session.inputs[i].capture_identity(current)||!identity_equal(current,session.observed[i])||
            !session.inputs[i].verify_same_identity(utf8_to_path(session.artifacts[i].path_utf8)))return LPB_RESULT_SOURCE_CHANGED;
        std::array<uint8_t,32> hash{};
        const auto result=hash_reader(context,session.inputs[i].reader(),hash.data());
        if(result!=LPB_RESULT_OK)return result;
        if(hash!=session.hashes[i])return LPB_RESULT_SOURCE_CHANGED;
    }
    return observe_inputs(context,session);
}
bool expand_owned_mpf(std::vector<uint8_t>& primary,const std::vector<lpb::media::target_xmp_item>& auxiliaries,uint64_t padding) {
    using namespace lpb::media::jpeg_gainmap_mpf;
    jpeg_info before;
    if(!parse_jpeg(primary,before))return false;
    const bool need_gainmap=std::any_of(auxiliaries.begin(),auxiliaries.end(),[](const auto& a){return a.semantic=="GainMap";});
    if(before.mpf_status==status::absent&&!need_gainmap)return true;
    if(auxiliaries.empty())return true;
    const size_t count=auxiliaries.size()+1;
    if(count>max_mpf_image_count)return false;
    if(before.mpf_status==status::present&&before.mpf.image_count==count)return true;
    // Called only after observe_extended_primary bound the old graph and every
    // newly appended detached semantic member. Expand its single owned index,
    // retaining all existing entry flags/dependencies and unknown MPF fields.
    std::vector<uint8_t> payload;
    size_t marker_start=0,marker_end=0;
    if(before.mpf_status==status::present) {
        uint64_t eoi=0;lpb::memory_random_access memory{primary};
        if(!lpb::media::walk_jpeg_markers(memory.view(),eoi,[&](const lpb::media::jpeg_marker_range& marker){
            if(marker.marker==0xe2&&marker.length>=4&&std::memcmp(primary.data()+marker.payload,"MPF\0",4)==0) {
                if(!payload.empty())return false;
                marker_start=static_cast<size_t>(marker.start);marker_end=static_cast<size_t>(marker.payload+marker.length);
                payload.assign(primary.begin()+static_cast<ptrdiff_t>(marker.payload),primary.begin()+static_cast<ptrdiff_t>(marker_end));
            }return true;
        })||payload.empty()||before.mpf.image_count>count)return false;
    }else {
        // Big-endian baseline MP Index, one formal IFD and no unknown fields.
        payload={'M','P','F',0,'M','M',0,42,0,0,0,8,0,3,
            0xb0,0,0,7,0,0,0,4,'0','1','0','0',
            0xb0,1,0,4,0,0,0,1,0,0,0,1,
            0xb0,2,0,7,0,0,0,16,0,0,0,50,0,0,0,0,
            0,3,0,0,0,0,0,1,0,0,0,0,0,0,0,0};
        marker_start=marker_end=2;
    }
    const size_t old_payload_start=before.mpf_status==status::present?before.mpf.tiff_header_offset-4:0;
    const bool little=before.mpf_status==status::present&&before.mpf.little_endian;
    const size_t table=payload.size();payload.resize(table+count*16,0);
    for(size_t i=0;i<count;++i) {
        const uint32_t attributes=i==0?0x00030000U:0U;
        write_u32(payload,table+i*16,attributes,little);
        if(before.mpf_status==status::present&&i<before.mpf.image_count) {
            const size_t source=before.mpf.entries_array_offset+i*16;
            std::copy_n(primary.data()+source,16,payload.data()+table+i*16);
        }
    }
    const size_t image_count_field=before.mpf_status==status::present?before.mpf.image_count_value_field_offset-old_payload_start:34;
    const size_t byte_count_field=before.mpf_status==status::present?before.mpf.entries_byte_count_field_offset-old_payload_start:42;
    const size_t table_field=before.mpf_status==status::present?before.mpf.entries_value_field_offset-old_payload_start:46;
    write_u32(payload,image_count_field,static_cast<uint32_t>(count),little);
    write_u32(payload,byte_count_field,static_cast<uint32_t>(count*16),little);
    write_u32(payload,table_field,static_cast<uint32_t>(table-4),little);
    if(payload.size()>65533)return false;
    std::vector<uint8_t> segment{0xff,0xe2,static_cast<uint8_t>((payload.size()+2)>>8),static_cast<uint8_t>(payload.size()+2)};
    segment.insert(segment.end(),payload.begin(),payload.end());
    const uint64_t new_eoi=before.eoi_end-(marker_end-marker_start)+segment.size();
    const uint64_t tiff=marker_start+8;
    if(new_eoi>UINT32_MAX)return false;
    write_u32(segment,4+table+4,static_cast<uint32_t>(new_eoi),little);
    write_u32(segment,4+table+8,0,little);
    uint64_t offset=new_eoi+padding;
    for(size_t i=0;i<auxiliaries.size();++i) {
        const auto& asset=auxiliaries[i];
        if(asset.length>UINT32_MAX||offset<tiff||offset-tiff>UINT32_MAX)return false;
        write_u32(segment,4+table+(i+1)*16+4,static_cast<uint32_t>(asset.length),little);
        write_u32(segment,4+table+(i+1)*16+8,static_cast<uint32_t>(offset-tiff),little);
        offset+=asset.length;
    }
    if(offset!=primary.size()-(marker_end-marker_start)+segment.size())return false;
    primary.erase(primary.begin()+static_cast<ptrdiff_t>(marker_start),primary.begin()+static_cast<ptrdiff_t>(marker_end));
    primary.insert(primary.begin()+static_cast<ptrdiff_t>(marker_start),segment.begin(),segment.end());
    return true;
}
struct vivo_movie_plan {
    struct patch {
        uint64_t offset{};
        std::vector<uint8_t> bytes;
    };
    uint64_t copy_length{};
    std::vector<patch> patches;
    std::vector<uint8_t> suffix;
};

bool prepare_vivo_movie(const lpb::random_access_reader& source,bool cover_present,uint32_t cover_frame,vivo_movie_plan& plan) {
    using namespace lpb::media;
    const auto boxes=scan_top_level_boxes(source);
    if(boxes.empty()||boxes.back().offset+boxes.back().size!=source.length)return false;
    plan.copy_length=source.length;
    std::vector<uint8_t> ext_info;
    vivo_modern_inventory inventory;
    bool has_ordinary=false;
    for(const auto& box:boxes) {
        if(std::memcmp(box.type,"uuid",4)||box.size<box.header_size+16)continue;
        std::array<uint8_t,16> user{};
        if(!source.read_exact(box.offset+box.header_size,user))return false;
        if(std::memcmp(user.data(),"vivoMediaExtInfo",16))continue;
        if(!ext_info.empty()||box.size>vivo_json_detail::max_box_size)return false;
        ext_info.resize(static_cast<size_t>(box.size));
        if(!source.read_exact(box.offset,ext_info)||!observe_vivo_modern(ext_info,inventory)||
           !inventory.found||inventory.binding||inventory.compatibility||inventory.has_gallery_edit_key)return false;
        has_ordinary=true;
        if(box.offset+box.size==source.length) {
            plan.copy_length=box.offset;
        } else {
            // Reserve the old extent as padding so later media offsets stay valid.
            std::vector<uint8_t> padding;
            vivo_json_detail::put_be32(padding,static_cast<uint32_t>(box.size));
            padding.insert(padding.end(),{'f','r','e','e'});
            padding.resize(ext_info.size());
            plan.patches.push_back({box.offset,std::move(padding)});
        }
    }
    const auto& last=boxes.back();
    if(plan.copy_length==source.length) {
        std::array<uint8_t,4> size{};
        if(!source.read_exact(last.offset,size))return false;
        if(vivo_json_detail::be32(size.data())==0) {
            // A zero-sized box would absorb the new UUID. Give it its existing extent.
            if(last.size>UINT32_MAX)return false;
            std::vector<uint8_t> explicit_size;
            vivo_json_detail::put_be32(explicit_size,static_cast<uint32_t>(last.size));
            plan.patches.push_back({last.offset,std::move(explicit_size)});
        }
    }
    return build_vivo_modern_target_box(ext_info,has_ordinary?&inventory:nullptr,cover_present,cover_frame,plan.suffix)&&
        plan.copy_length<=UINT64_MAX-plan.suffix.size();
}

lpb_result serialize_extended_primary(lpb_context* context,lpb_target_writer_session& session,
    uint64_t video_length,std::vector<uint8_t>& serialized) {
    // Observe the pinned input through paged read-only storage. Allocate only
    // rewritten output bytes when a metadata/asset transformation needs them.
    windows_readonly_mapping source_mapping;
    if(!source_mapping.open(session.inputs[0])) {
        set_error(context,"[Unsupported] Prepared primary exceeds the bounded mapped image budget or cannot be mapped.");
        return LPB_RESULT_UNSUPPORTED;
    }
    std::span<const uint8_t> primary=source_mapping.bytes();
    std::vector<uint8_t> owned;
    constexpr uint64_t primary_budget=64ULL*1024*1024;
    uint64_t encoding_boundary=session.primary_facts.encoding_boundary;
    bool removed_samsung_metadata=false;
    uint64_t stripped_sef_length=0;
    const bool best_effort = (session.request.reserved0 == 1);
    if(session.primary_facts.samsung_metadata.length > 0 && session.request.target_profile != LPB_TARGET_SAMSUNG) {
        const auto range = session.primary_facts.samsung_metadata;
        if(range.offset < primary.size() && range.length <= primary.size() - range.offset) {
            lpb::media::jpeg_gainmap_mpf::jpeg_info before_info;
            const bool had_mpf = lpb::media::jpeg_gainmap_mpf::parse_jpeg(primary, before_info) &&
                before_info.mpf_status == lpb::media::jpeg_gainmap_mpf::status::present && before_info.mpf.image_count >= 2;
            std::vector<uint8_t> stripped;
            stripped.assign(primary.begin(), primary.begin() + static_cast<ptrdiff_t>(range.offset));
            stripped.insert(stripped.end(), primary.begin() + static_cast<ptrdiff_t>(range.offset + range.length), primary.end());
            if (had_mpf) {
                lpb::media::jpeg_gainmap_mpf::jpeg_info pinfo;
                if (!lpb::media::jpeg_gainmap_mpf::parse_jpeg(stripped, pinfo) ||
                    pinfo.mpf_status != lpb::media::jpeg_gainmap_mpf::status::present ||
                    pinfo.mpf.image_count != before_info.mpf.image_count ||
                    pinfo.eoi_end > UINT32_MAX) {
                    set_error(context, "[Stage] Stripping Samsung SEF invalidated MPF structure.");
                    return LPB_RESULT_INVALID_ARGUMENT;
                }
                lpb::media::jpeg_gainmap_mpf::write_u32(stripped, pinfo.mpf.entries[0].size_field_offset,
                    static_cast<uint32_t>(pinfo.eoi_end), pinfo.mpf.little_endian);
                const uint64_t range_end = range.offset + range.length;
                for (size_t i = 1; i < before_info.mpf.image_count; ++i) {
                    const uint64_t old_abs = before_info.mpf.entries[i].absolute_offset;
                    const uint64_t sz = before_info.mpf.entries[i].size;
                    uint64_t new_abs = old_abs;
                    if (old_abs >= range_end) new_abs = old_abs - range.length;
                    else if (old_abs + sz > range.offset) {
                        set_error(context, "[Stage] Samsung SEF overlaps an MPF secondary image.");
                        return LPB_RESULT_INVALID_ARGUMENT;
                    }
                    if (new_abs < pinfo.mpf.tiff_header_offset ||
                        new_abs - pinfo.mpf.tiff_header_offset > UINT32_MAX ||
                        new_abs > stripped.size() || sz > stripped.size() - new_abs) {
                        set_error(context, "[Stage] Stripping Samsung SEF MPF offset out of bounds.");
                        return LPB_RESULT_INVALID_ARGUMENT;
                    }
                    lpb::media::jpeg_gainmap_mpf::write_u32(stripped, pinfo.mpf.entries[i].offset_field_offset,
                        static_cast<uint32_t>(new_abs - pinfo.mpf.tiff_header_offset), pinfo.mpf.little_endian);
                }
            }
            owned=std::move(stripped); primary=owned;
            stripped_sef_length = range.length;
            session.primary_facts.samsung_metadata = {};
            removed_samsung_metadata=true;
            lpb::media::jpeg_gainmap_mpf::jpeg_info jinfo;
            if(lpb::media::jpeg_gainmap_mpf::parse_jpeg(primary, jinfo)) encoding_boundary = jinfo.eoi_end;
        }
    }
    if(best_effort&&session.request.target_profile==LPB_TARGET_VIVO_MODERN&&
        std::any_of(session.primary_facts.auxiliaries.begin(),session.primary_facts.auxiliaries.end(),[](const auto& a){return a.selector_kind==3;})) {
        // This target cannot carry the explicitly optional MiCamera pair.
        // Its two ranges must uniquely cover the exact suffix; the primary
        // pixels and every unrelated metadata field remain in the JPEG.
        std::vector<lpb::media::target_primary_auxiliary> assets=session.primary_facts.auxiliaries;
        std::sort(assets.begin(),assets.end(),[](const auto& a,const auto& b){return a.range.offset<b.range.offset;});
        if(assets.size()!=2||assets[0].selector_kind!=3||assets[1].selector_kind!=3||
            assets[0].range.offset!=encoding_boundary||assets[0].range.length>primary.size()-encoding_boundary||
            assets[1].range.offset!=assets[0].range.offset+assets[0].range.length||
            assets[1].range.length!=primary.size()-assets[1].range.offset||
            std::any_of(session.auxiliaries.begin(),session.auxiliaries.end(),[](const auto& a){return std::string_view(a.semantic).starts_with("MiCamera");}))
            return LPB_RESULT_INVALID_ARGUMENT;
        std::string xml,error;std::vector<uint8_t> rebuilt;
        if(!lpb::media::remove_micamera_asset_description(session.primary_facts.standard_xml,xml))return LPB_RESULT_UNSUPPORTED;
        primary=primary.first(static_cast<size_t>(encoding_boundary));
        if(lpb::metadata::replace_standard_jpeg_xmp_unchecked(primary,
            std::span<const uint8_t>(reinterpret_cast<const uint8_t*>(xml.data()),xml.size()),rebuilt,error)!=LPB_RESULT_OK)
            return LPB_RESULT_INVALID_ARGUMENT;
        owned=std::move(rebuilt); primary=owned;
        lpb::media::target_primary_observation observed;
        if(!lpb::media::observe_target_primary(primary,observed,error)||!observed.auxiliaries.empty())return LPB_RESULT_INVALID_ARGUMENT;
        session.primary_facts=std::move(observed);encoding_boundary=session.primary_facts.encoding_boundary;
    }
    // Never trim the bound compound prefix or clear its MPF/auxiliary graph.
    // A missing representation is an explicit failure, not permission to erase.
    if(session.ordinary_present) {
        std::vector<uint8_t> raw,decorated;
        if(!session.inputs[session.ordinary_input_index].read_all_bounded(11,32ULL*1024*1024,raw))return LPB_RESULT_UNSUPPORTED;
        const bool heif=session.primary_facts.container==LPB_IMAGE_CONTAINER_HEIC;
        const bool inserted=heif?lpb::media::ordinary_metadata::insert_heif_capsule(primary,raw,decorated)
            :lpb::media::ordinary_metadata::insert_jpeg_capsule(primary,raw,decorated);
        if(!inserted){set_error(context,"[Unsupported] Ordinary metadata cannot be represented without losing original container ownership.");return LPB_RESULT_UNSUPPORTED;}
        owned=std::move(decorated); primary=owned;
        if(!heif){lpb::media::jpeg_gainmap_mpf::jpeg_info jpeg;if(!lpb::media::jpeg_gainmap_mpf::parse_jpeg(primary,jpeg))return LPB_RESULT_INVALID_ARGUMENT;encoding_boundary=jpeg.eoi_end;}
    }
    lpb::target::google_xmp_request request;
    request.target=session.request.target_profile;request.format=session.request.media_format;
    request.video_length=video_length;request.cover_present=session.request.cover_timestamp_present!=0;
    request.cover_us=session.effective_cover_timestamp_us;
    request.primary_cover_present=session.primary_timestamp_present;request.primary_cover_us=session.effective_primary_timestamp_us;
    request.primary_mime=session.primary_facts.container==LPB_IMAGE_CONTAINER_HEIC?"image/heic":"image/jpeg";
    request.hdr_relationship_validated=std::any_of(session.auxiliaries.begin(),session.auxiliaries.end(),
        [](const auto& asset){return std::string_view(asset.semantic)=="GainMap";});
    request.best_effort = best_effort;
    if (removed_samsung_metadata) {
        if (stripped_sef_length > static_cast<uint64_t>(INT64_MAX)) return LPB_RESULT_INVALID_ARGUMENT;
        request.micamera_offset_adjustment = -static_cast<int64_t>(stripped_sef_length);
    }
    if(session.primary_facts.container==LPB_IMAGE_CONTAINER_HEIC) {
        std::vector<uint32_t> resolved_ids;
        resolved_ids.reserve(session.auxiliaries.size());
        for(size_t i=0;i<session.auxiliaries.size();++i) {
            const auto& asset=session.auxiliaries[i];uint32_t resolved=asset.selector_id;
            if(asset.representation==2) {
                if(std::string_view(asset.semantic)!="Original") {
                    set_error(context,"[Unsupported] Detached HEIF image conversion has no proved coded representation.");return LPB_RESULT_UNSUPPORTED;
                }
                const auto index=session.auxiliary_input_indices[i];std::vector<uint8_t> bytes,decorated;std::string error;
                if(index==UINT32_MAX||!session.inputs[index].read_all_bounded(4,32ULL*1024*1024,bytes))return LPB_RESULT_UNSUPPORTED;
                if(!lpb::media::observe_original_jpeg_asset(bytes,error)) {set_error(context,error.c_str());return LPB_RESULT_INVALID_ARGUMENT;}
                if(bytes.size()!=asset.byte_length)return LPB_RESULT_SOURCE_CHANGED;
                uint8_t hash[32]{};lpb::crypto::sha256_ctx digest;digest.update(bytes.data(),bytes.size());digest.finalize(hash);
                if(std::memcmp(hash,asset.sha256,32))return LPB_RESULT_SOURCE_CHANGED;
                if(!lpb::containers::append_original_file_resource(primary,bytes,decorated,resolved,error)) {
                    set_error(context,error.c_str());return LPB_RESULT_INVALID_ARGUMENT;
                }
                owned=std::move(decorated); primary=owned;
            }
            resolved_ids.push_back(resolved);
        }
        if(request.video_length>UINT64_MAX-16)return LPB_RESULT_INVALID_ARGUMENT;
        const uint64_t header=request.video_length<=UINT32_MAX-8ULL?8ULL:16ULL;
        request.primary_padding=header;
        std::string xml,error;
        std::string target_input=session.primary_facts.standard_xml;
        const auto& layout=session.primary_facts.xmp;
        if(layout.directory_present&&layout.items.size()==2&&layout.items[1].semantic=="GainMap"&&layout.items[1].mime=="image/heic") {
            const auto maps=std::count_if(session.primary_facts.auxiliaries.begin(),session.primary_facts.auxiliaries.end(),
                [](const auto& asset){return asset.semantic=="GainMap"&&asset.mime=="image/heic"&&asset.selector_kind==2;});
            lpb::media::xmp_observation_failure failure{};std::string reduced;
            if(maps!=1||!request.hdr_relationship_validated||!lpb::media::reduce_embedded_heif_gainmap_layout(target_input,reduced,failure)) {
                set_error(context,"[TargetXmpMapping] Existing embedded GainMap layout has unrepresented content or no unique bound image.");return LPB_RESULT_UNSUPPORTED;
            }
            target_input=std::move(reduced);
        }
        auto result=lpb::target::build_google_xmp(target_input,request,xml);
        if(result!=LPB_RESULT_OK) {
            set_error(context,"[TargetXmpMapping] Prepared HEIF XMP inventory cannot be represented by the requested target directory without changing an existing image asset description.");
            return result;
        }
        if(!lpb::containers::rewrite_primary_xmp(primary,xml,serialized,error)) {
            set_error(context,error.c_str());return LPB_RESULT_INVALID_ARGUMENT;
        }
        // Re-observe the rewritten prefix before framing. Existing encoded
        // image/auxiliary identities remain in their original item graph.
        lpb::media::target_primary_observation observed;
        if(!lpb::media::observe_target_primary(serialized,observed,error))return LPB_RESULT_INVALID_ARGUMENT;
        if(observed.auxiliaries.size()!=session.auxiliaries.size())return LPB_RESULT_INVALID_ARGUMENT;
        for(size_t i=0;i<session.auxiliaries.size();++i) {
            const auto& asset=session.auxiliaries[i];
            const auto found=std::find_if(observed.auxiliaries.begin(),observed.auxiliaries.end(),[&](const auto& actual){
                return actual.selector_kind==(asset.representation==2?2:asset.selector_kind)&&
                    actual.selector_id==resolved_ids[i]&&actual.semantic==asset.semantic&&actual.relationship==asset.relationship;
            });
            if(found==observed.auxiliaries.end()||found->range.length!=asset.byte_length||
                found->range.offset>serialized.size()||found->range.length>serialized.size()-found->range.offset)return LPB_RESULT_INVALID_ARGUMENT;
            uint8_t hash[32]{};lpb::crypto::sha256_ctx digest;
            digest.update(serialized.data()+static_cast<size_t>(found->range.offset),static_cast<size_t>(found->range.length));digest.finalize(hash);
            if(std::memcmp(hash,asset.sha256,32))return LPB_RESULT_SOURCE_CHANGED;
        }
        const uint64_t total=request.video_length+header;
        if(header==8)for(int i=3;i>=0;--i)serialized.push_back(static_cast<uint8_t>(total>>(i*8)));
        else serialized.insert(serialized.end(),{0,0,0,1});
        serialized.insert(serialized.end(),{'m','p','v','d'});
        if(header==16)for(int i=7;i>=0;--i)serialized.push_back(static_cast<uint8_t>(total>>(i*8)));
        return LPB_RESULT_OK;
    }
    if(session.primary_facts.xmp.directory_present) {
        request.primary_padding=session.primary_facts.xmp.items[0].padding;
        if(best_effort && session.auxiliaries.empty()) {
            request.primary_padding = primary.size() - encoding_boundary;
        }
    }
    const bool ordinary_mpf=std::any_of(session.primary_facts.auxiliaries.begin(),session.primary_facts.auxiliaries.end(),
        [](const auto& a){return a.semantic=="MpfAuxiliaryImage"||(a.semantic=="GainMap"&&a.selector_kind==4);});
    if(ordinary_mpf||std::any_of(session.primary_facts.auxiliaries.begin(),session.primary_facts.auxiliaries.end(),
        [](const auto& a){return a.selector_kind==3;})) {
        // MiCamera's JPEG/PNG assets and MPF-owned secondary JPEGs (including
        // XMP-less ISO 21496-1 GainMaps with VLDMAGIC trailers) retain their
        // native placement inside primary padding, never invented Google items.
        request.primary_padding=primary.size()-encoding_boundary;
    }
    // Bound ordinary MPF/MiCamera payloads remain part of the primary. Their
    // actual padding is computed above; do not resize using stale pre-reflow
    // offsets after SEF removal or an ordinary metadata capsule insertion.
    // Existing embedded assets stay exactly once in their current order. A
    // detached semantic member is appended only after its explicit identity
    // and no-embedded-duplicate proof in observe_extended_primary.
    std::array<std::string_view,2> order{"GainMap","Original"};
    for(const auto semantic:order) {
        if(ordinary_mpf&&semantic=="GainMap")continue;
        const auto found=std::find_if(session.auxiliaries.begin(),session.auxiliaries.end(),[&](const auto& asset){return std::string_view(asset.semantic)==semantic;});
        if(found==session.auxiliaries.end())continue;
        const size_t index=static_cast<size_t>(found-session.auxiliaries.begin());
        if(found->representation==2) {
            // Appending before an existing later item would reorder ownership;
            // that layout needs an explicit reflow, never a silent permutation.
            if(semantic=="GainMap"&&std::any_of(session.primary_facts.auxiliaries.begin(),session.primary_facts.auxiliaries.end(),
                [](const auto& actual){return actual.semantic=="Original";}))return LPB_RESULT_UNSUPPORTED;
            std::vector<uint8_t> bytes;
            if(!session.inputs[session.auxiliary_input_indices[index]].read_all_bounded(4,32ULL*1024*1024,bytes))return LPB_RESULT_UNSUPPORTED;
            if(bytes.size()>primary_budget || primary.size()>primary_budget-bytes.size())return LPB_RESULT_UNSUPPORTED;
            if(primary.data()!=owned.data())owned.assign(primary.begin(),primary.end());
            owned.insert(owned.end(),bytes.begin(),bytes.end()); primary=owned;
        }
        request.auxiliary_items.push_back({std::string(semantic),"image/jpeg",found->byte_length,0,true,false});
    }
    if(removed_samsung_metadata) {
        // The source directory described its former SEF area. Bind padding to
        // the current owned bytes after removing that area and appending any
        // declared detached members; auxiliary image bytes are not padding.
        if(encoding_boundary>primary.size())return LPB_RESULT_INVALID_ARGUMENT;
        uint64_t available=primary.size()-encoding_boundary;
        for(const auto& asset:request.auxiliary_items) {
            if(asset.length>available)return LPB_RESULT_INVALID_ARGUMENT;
            available-=asset.length;
        }
        request.primary_padding=available;
    }
    if(!ordinary_mpf&&!request.auxiliary_items.empty()) {
        if(primary.data()!=owned.data())owned.assign(primary.begin(),primary.end());
        if(!expand_owned_mpf(owned,request.auxiliary_items,request.primary_padding)) {
            set_error(context, "[Stage] expand_owned_mpf failed.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        // MPF now has image_count > 1; clear stale singleton_mpf so post-stage normalization doesn't fail.
        session.primary_facts.singleton_mpf = false;
        primary=owned;
    }
    return lpb::target::build_google_primary(context,primary,request,serialized,&session.comment_mapping);
}
lpb_result finish(lpb_context* context,const std::shared_ptr<lpb_target_writer_session>& session,lpb_result result) {
    // Only a fully sealed candidate rejected by an explicit content check can
    // survive. Recheck all source leases and the exact creating handles before
    // exposing it through the separate, read-only candidate capability.
    if (session->content_rejected &&
        (result == LPB_RESULT_INVALID_ARGUMENT || result == LPB_RESULT_UNSUPPORTED)) {
        std::string diagnostic;
        { std::scoped_lock error_lock(context->error_mutex); diagnostic = context->last_error; }
        auto safety = check_cancel(context);
        if (safety == LPB_RESULT_OK) safety = revalidate(context, *session);
        const auto sealed = [](windows_owned_output* file, const lpb_target_writer_output_v1& expected) {
            lpb_file_identity actual{}; uint64_t size{}; std::array<uint8_t,32> hash{};
            return file && expected.stage_id && expected.byte_length && file->capture_identity(actual) &&
                identity_equal(actual, expected.identity) && file->size(size) && size == expected.byte_length &&
                file->compute_sha256(hash.data()) && std::memcmp(hash.data(), expected.sha256, 32) == 0;
        };
        if (safety == LPB_RESULT_OK && sealed(session->stage.get(), session->output) &&
            (!session->video_stage || sealed(session->video_stage.get(), session->video_output))) {
            std::scoped_lock lock(context->plan_mutex);
            if (!session->release_requested) {
                session->state = 6U;
                session->failure = 8U;
                set_error(context, diagnostic.c_str());
                return result;
            }
            safety = LPB_RESULT_CANCELLED;
        }
        result = safety == LPB_RESULT_OK ? LPB_RESULT_SOURCE_CHANGED : safety;
    }
    std::scoped_lock lock(context->plan_mutex);
    if(session->release_requested&&result==LPB_RESULT_OK)result=LPB_RESULT_CANCELLED;
    if(result!=LPB_RESULT_OK && session->video_stage) {
        if(!session->video_stage->abort_and_confirm()) {result=LPB_RESULT_INTERNAL_ERROR;session->failure=6;}
        session->video_stage.reset();session->video_output={};
    }
    if(result!=LPB_RESULT_OK && session->stage) {
        if(!session->stage->abort_and_confirm()) {
            result=LPB_RESULT_INTERNAL_ERROR;session->failure=6;
            set_error(context,"[CleanupFailed] Writer exact-owned stage cleanup failed.");
        }
        session->stage.reset();session->output={};
    }
    session->state=result==LPB_RESULT_OK?2U:result==LPB_RESULT_CANCELLED?4U:3U;
    if(session->failure!=6)session->failure=result==LPB_RESULT_OK?0U:result==LPB_RESULT_UNSUPPORTED?failure_unsupported:
        result==LPB_RESULT_SOURCE_CHANGED?failure_identity:result==LPB_RESULT_INVALID_ARGUMENT?failure_malformed:failure_io;
    if(session->release_requested) {
        auto& plans=context->target_writer_plans;
        plans.erase(std::remove(plans.begin(),plans.end(),session),plans.end());
    }
    return result;
}

lpb_result stage_pair(lpb_context* context,lpb_target_writer_session& s) {
    if(!s.request.reserved0&&std::any_of(s.auxiliaries.begin(),s.auxiliaries.end(),[](const auto& a){return a.selector_kind==3;})) {
        set_error(context,"[Unsupported] Strict dual-file output cannot omit MiCamera private assets");return LPB_RESULT_UNSUPPORTED;
    }
    windows_readonly_mapping image_mapping;
    if(!image_mapping.open(s.inputs[0]))return LPB_RESULT_UNSUPPORTED;
    const auto image=image_mapping.bytes();
    std::vector<uint8_t> video,image_out,video_out;
    if(!s.inputs[1].read_all_bounded(8,512ULL*1024*1024,video))return LPB_RESULT_UNSUPPORTED;
    if(s.trimmed_video_length<video.size())video.resize(static_cast<size_t>(s.trimmed_video_length));
    if(s.request.target_profile==LPB_TARGET_APPLE) {
        prefix_reader_slice video_slice{s.inputs[1].reader(),s.trimmed_video_length};
        lpb::media::target_video_observation source;lpb::media::target_video_diagnostic diagnostic;
        if(!lpb::media::observe_target_video(video_slice.view(),false,source,diagnostic))return LPB_RESULT_INVALID_ARGUMENT;
        const bool all_intra=lpb::media::all_video_samples_sync(source.media.moov_bytes);
        if(!all_intra||source.media.other_audio_tracks!=0) {
            if(!s.request.reserved0) {
                set_error(context,"[Unsupported] Strict Apple output requires prepared all-intra video and compatible audio");return LPB_RESULT_UNSUPPORTED;
            }
            windows_owned_output converted;
            const auto path=utf8_to_path(s.request.staging_directory_utf8)/L"all-intra.mov";
            if(!converted.create(path,L"lpb-intra-",L".stage",true))return LPB_RESULT_INTERNAL_ERROR;
            const auto conversion=lpb::media::run_video_sidecar_transcode(context,video_slice.view(),converted,
                LPB_VIDEO_CONTAINER_MOV,all_intra?LPB_VIDEO_CODEC_COPY:static_cast<lpb_video_codec>(s.artifacts[1].video_codec),18,false,source.profile,true,!all_intra,true);
            auto outcome=conversion.native_result;
            std::string preparation_failure=conversion.reason.data();
            if(outcome==LPB_RESULT_OK) {
                lpb::media::target_video_observation actual;
                const bool valid=lpb::media::observe_target_video(converted.reader(),false,actual,diagnostic);
                if(!valid||!lpb::media::all_video_samples_sync(actual.media.moov_bytes)||
                   actual.media.timeline.visible_sample_count!=source.media.timeline.visible_sample_count||actual.media.other_audio_tracks!=0||
                   actual.media.aac_audio_tracks!=source.media.aac_audio_tracks+source.media.other_audio_tracks) {
                    outcome=LPB_RESULT_INVALID_ARGUMENT;
                    preparation_failure="observed="+std::to_string(valid)+" source_frames="+std::to_string(source.media.timeline.visible_sample_count)+
                        " output_frames="+std::to_string(actual.media.timeline.visible_sample_count)+" non_aac="+std::to_string(actual.media.other_audio_tracks)+
                        " reason="+diagnostic.reason;
                }
                uint64_t length=0;
                if(outcome==LPB_RESULT_OK&&(!converted.size(length)||length>512ULL*1024*1024))outcome=LPB_RESULT_UNSUPPORTED;
                if(outcome==LPB_RESULT_OK) {video.resize(static_cast<size_t>(length));if(!converted.reader().read_exact(0,video))outcome=LPB_RESULT_INTERNAL_ERROR;}
            }
            if(!converted.abort_and_confirm())outcome=LPB_RESULT_INTERNAL_ERROR;
            if(outcome!=LPB_RESULT_OK) {set_error(context,("Apple independently decodable frame preparation failed: "+preparation_failure).c_str());return outcome;}
        }
    }
    const auto result=lpb::target::serialize_dual_file(context,s.request.target_profile,image,video,
        s.artifacts[0].container==LPB_IMAGE_CONTAINER_HEIC,s.request.cover_timestamp_us,s.cover_frame,s.pairing_id,image_out,video_out);
    if(result!=LPB_RESULT_OK)return result;
    if(s.artifacts[0].container==LPB_IMAGE_CONTAINER_JPEG&&s.primary_facts.jpeg.exif.orientation_unspecified) {
        static_cast<void>(lpb::media::normalize_unspecified_zero_jpeg_orientation(image_out));
    }
    auto write=[&](const std::vector<uint8_t>& bytes,uint32_t role,std::unique_ptr<windows_owned_output>& stage,lpb_target_writer_output_v1& output){
        stage=std::make_unique<windows_owned_output>();
        const auto path=utf8_to_path(s.request.staging_directory_utf8)/L"target-pair.bin";
        output={sizeof(output),1,role,role,s.request.target_profile,s.request.target_version,s.generation};
        if(!stage->create(path,L"lpb-target-",L".stage",true)||!stage->write_all(bytes)||!stage->ready_to_consume()||
           !stage->capture_identity(output.identity)||!stage->size(output.byte_length)||!stage->compute_sha256(output.sha256)||
           !lpb_generate_unique_plan_token(output.stage_id))return false;
        std::memcpy(output.request_fingerprint,s.fingerprint.data(),32);return true;
    };
    if(!write(image_out,0,s.stage,s.output)||!write(video_out,1,s.video_stage,s.video_output))return LPB_RESULT_INTERNAL_ERROR;
#if defined(LPB_NATIVE_TEST_HARNESS)
    if (s.test_reject_content) {
        s.content_rejected = true;
        set_error(context,"[TargetValidation] Test-injected complete-pair content rejection");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
#endif
    // Validator observes the two complete guarded outputs, not serializer state.
    lpb_source_media_facts facts{};facts.struct_size=sizeof(facts);
    const auto image_path=s.stage->path().u8string(),video_path=s.video_stage->path().u8string();
    const auto validation=lpb::media::inspect_source(context,reinterpret_cast<const char*>(image_path.c_str()),
        reinterpret_cast<const char*>(video_path.c_str()),&facts,nullptr,true);
    if(validation!=LPB_RESULT_OK) {
        s.content_rejected = validation == LPB_RESULT_INVALID_ARGUMENT || validation == LPB_RESULT_UNSUPPORTED;
        return validation;
    }
    const auto protocol=s.request.target_profile==LPB_TARGET_APPLE?LPB_SOURCE_PROTOCOL_APPLE_LIVE_PHOTO:LPB_SOURCE_PROTOCOL_VIVO_LEGACY_DUAL;
    if(std::memcmp(facts.primary_sha256,s.output.sha256,32)||std::memcmp(facts.secondary_sha256,s.video_output.sha256,32))
        return LPB_RESULT_SOURCE_CHANGED;
    if(facts.protocol!=protocol||std::string_view(facts.pairing_identifier)!=s.pairing_id||
       static_cast<uint32_t>(facts.primary_image.container)!=s.artifacts[0].container||
       !facts.primary_image.is_present||!facts.motion_video.is_present||!facts.has_secondary_source) {
        s.content_rejected = true;
        set_error(context,"[TargetValidation] Complete pair protocol, identity or media roles differ");return LPB_RESULT_INVALID_ARGUMENT;
    }
    if(s.artifacts[0].container==LPB_IMAGE_CONTAINER_JPEG) {
        const auto length=facts.primary_image.file_range.length;
        lpb::media::target_primary_observation primary;std::string why;
        if(!length||length>image_out.size()||!lpb::media::observe_target_primary(
            std::span<const uint8_t>(image_out.data(),static_cast<size_t>(length)),primary,why)||
            (primary.singleton_mpf&&!primary.singleton_size_matches)) {
            s.content_rejected = true;
            set_error(context,("[TargetValidation] Dual JPEG auxiliary/index extent differs: "+why).c_str());return LPB_RESULT_INVALID_ARGUMENT;
        }
    }
    isobmff_reader_observation observed;isobmff_reader_diagnostic diagnostic;
    if(!inspect_isobmff_reader(s.video_stage->reader(),true,observed,diagnostic)||observed.video_codec!=s.artifacts[1].video_codec) {
        s.content_rejected = true;
        set_error(context,(std::string("[TargetValidation] Complete movie reader rejected: ")+diagnostic.detail+
            " offset="+std::to_string(diagnostic.offset)).c_str());return LPB_RESULT_INVALID_ARGUMENT;
    }
    if(s.request.target_profile==LPB_TARGET_APPLE) {
        bool present=false;int64_t cover=0;
        const bool valid_cover=inspect_isobmff_still_image_time(video_out,present,cover);
        const bool sync=lpb::media::all_video_samples_sync(observed.moov_bytes);
        if(!valid_cover||!present||cover-s.request.cover_timestamp_us < -23||cover-s.request.cover_timestamp_us > 23||!sync) {
            s.content_rejected = true;
            set_error(context,("[TargetValidation] Apple cover/sample mismatch: valid="+std::to_string(valid_cover)+
                " present="+std::to_string(present)+" cover="+std::to_string(cover)+" expected="+
                std::to_string(s.request.cover_timestamp_us)+" sync="+std::to_string(sync)).c_str());return LPB_RESULT_INVALID_ARGUMENT;
        }
    } else {
        bool has_frame=false,has_cover=false;int64_t frame=0,cover=0;
        if(!lpb::media::observe_vivo_source_positions(video_out,has_frame,frame,has_cover,cover)||
           !has_frame||has_cover||frame!=s.cover_frame) {
            s.content_rejected = true;
            set_error(context,"[TargetValidation] Legacy vivo frame differs from requested cover");return LPB_RESULT_INVALID_ARGUMENT;
        }
    }
    return check_cancel(context);
}
bool reentry(lpb_context* context) noexcept {
    if(!context||lpb_writer_callback_active(context)) {
        set_error(context,"[AuthorityViolation] Writer callback reentry is not authorized.");return true;
    }
    return false;
}
}

static lpb_result prepare_target_writer(lpb_context* context,const lpb_target_writer_request_v1* request,
    lpb_target_writer_plan** output,const lpb_target_writer_request_v2* extended,uint64_t compound_token=0,
    const lpb_target_writer_request_v4* ordinary=nullptr) {
    if(output)*output=nullptr;
    if(reentry(context))return LPB_RESULT_AUTHORITY_VIOLATION;
    lpb_context_operation operation(context);if(!operation.acquired())return LPB_RESULT_AUTHORITY_VIOLATION;
    lpb_writer_frame frame(context);
    try {
        if(!request||!output||request->struct_size!=sizeof(*request)||request->version!=1||
            request->artifact_count!=2||!request->artifacts||request->reserved0>1||request->reserved1||request->reserved2||
            request->cover_timestamp_present>1||(!request->cover_timestamp_present&&request->cover_timestamp_us!=0)||
            !fixed_utf8(request->staging_directory_utf8,sizeof(request->staging_directory_utf8)))return LPB_RESULT_INVALID_ARGUMENT;
        const bool samsung=request->target_profile==LPB_TARGET_SAMSUNG;
        if((samsung?(request->target_version!=2&&request->target_version!=3):(request->target_version!=1&&!(request->target_profile==LPB_TARGET_HUAWEI&&request->target_version==2)))||
            !lpb::target::profile_accepts(request->target_profile,request->media_format))return LPB_RESULT_UNSUPPORTED;
        auto session=std::make_shared<lpb_target_writer_session>();
        session->owner=context;session->request=*request;session->request.artifacts=nullptr;
        const bool best_effort = (request->reserved0 == 1);
        if(compound_token) {
            if(!extended || (!best_effort && (request->target_profile!=LPB_TARGET_HUAWEI || request->media_format!=0)))return LPB_RESULT_UNSUPPORTED;
            session->compound=lpb::media::find_compound_primary(compound_token);
            if(!session->compound||session->compound->revoked)return LPB_RESULT_AUTHORITY_VIOLATION;
        }
        if(extended) {
            if(extended->struct_size!=sizeof(*extended)||extended->version!=2||extended->reserved||
                extended->primary_timestamp_present>1||(!extended->primary_timestamp_present&&extended->primary_timestamp_us)||
                extended->auxiliary_count>2||(extended->auxiliary_count&&!extended->auxiliaries)||
                !fixed_text(extended->primary_identity))return LPB_RESULT_INVALID_ARGUMENT;
            session->extended=true;session->primary_timestamp_present=extended->primary_timestamp_present!=0;
            session->primary_timestamp_us=extended->primary_timestamp_us;session->primary_identity=extended->primary_identity;
            for(uint32_t i=0;i<extended->auxiliary_count;++i) {
                const auto& auxiliary=extended->auxiliaries[i];
                if(auxiliary.struct_size!=sizeof(auxiliary)||auxiliary.version!=2||auxiliary.owner_index||
                    auxiliary.representation<1||auxiliary.representation>3||!auxiliary.byte_length||
                    !fixed_text(auxiliary.stable_identity)||!fixed_text(auxiliary.owner_identity)||
                    !fixed_text(auxiliary.semantic)||!fixed_text(auxiliary.relationship)||
                    std::string_view(auxiliary.owner_identity)!=session->primary_identity||
                    (std::string_view(auxiliary.semantic)!="GainMap"&&std::string_view(auxiliary.semantic)!="Original"&&
                     std::string_view(auxiliary.semantic)!="MiCameraSubimage"&&std::string_view(auxiliary.semantic)!="MiCameraLensWatermark"&&
                     std::string_view(auxiliary.semantic)!="MpfAuxiliaryImage"))return LPB_RESULT_INVALID_ARGUMENT;
                if((std::string_view(auxiliary.semantic)=="MiCameraSubimage"||std::string_view(auxiliary.semantic)=="MiCameraLensWatermark"||std::string_view(auxiliary.semantic)=="MpfAuxiliaryImage")&&
                    auxiliary.representation!=1)return LPB_RESULT_INVALID_ARGUMENT;
                const std::string_view semantic=auxiliary.semantic;
                const bool dual_jpeg=(request->target_profile==LPB_TARGET_APPLE&&request->media_format==1)||
                    (request->target_profile==LPB_TARGET_VIVO_LEGACY&&request->media_format==0);
                if(semantic=="MpfAuxiliaryImage"&&request->target_profile!=LPB_TARGET_HUAWEI&&!dual_jpeg&&
                    !(((request->target_profile>=LPB_TARGET_GOOGLE_V1&&request->target_profile<=LPB_TARGET_SAMSUNG))&&(request->media_format==0||request->media_format==1))) {
                    set_error(context,"[Unsupported] Target cannot transport this observed embedded MPF auxiliary graph.");return LPB_RESULT_UNSUPPORTED;
                }
                const std::string_view relationship=semantic=="GainMap"?"gain-map":semantic=="Original"?"Original":
                    semantic=="MpfAuxiliaryImage"?"mpf-image":semantic=="MiCameraSubimage"?"micamera-xmpmeta-subimage":"micamera-xmpmeta-lenswatermark";
                // An embedded HEIF GainMap carries the observed auxC/auxl
                // relationship URI. It is bound below to the exact item graph,
                // selector, range and hash, independently of target selection.
                const auto* primary_artifact=std::find_if(request->artifacts,request->artifacts+request->artifact_count,
                    [](const auto& artifact){return artifact.role==0;});
                const bool observed_heif_gainmap=semantic=="GainMap"&&primary_artifact!=request->artifacts+request->artifact_count&&
                    primary_artifact->container==LPB_IMAGE_CONTAINER_HEIC&&
                    auxiliary.representation!=2&&auxiliary.selector_kind==2;
                if(std::string_view(auxiliary.relationship)!=relationship&&!observed_heif_gainmap) {
                    set_error(context,"Auxiliary semantic/relationship identity mismatch before mutation.");return LPB_RESULT_INVALID_ARGUMENT;
                }
                for(const auto& prior:session->auxiliaries)
                    if(std::string_view(prior.stable_identity)==auxiliary.stable_identity||
                       std::string_view(prior.semantic)==auxiliary.semantic)return LPB_RESULT_INVALID_ARGUMENT;
                if(auxiliary.representation==2) {
                    if(auxiliary.selector_kind||auxiliary.selector_id||auxiliary.embedded_offset)return LPB_RESULT_INVALID_ARGUMENT;
                }else if(auxiliary.selector_kind>4||(!auxiliary.selector_kind&&auxiliary.selector_id)||
                    (auxiliary.selector_kind>=2&&!auxiliary.selector_id))return LPB_RESULT_INVALID_ARGUMENT;
                if(auxiliary.representation==1) {
                    if(!zero_bytes(&auxiliary.materialized,sizeof(auxiliary.materialized)))return LPB_RESULT_INVALID_ARGUMENT;
                }else {
                    const auto& materialized=auxiliary.materialized;
                    if(materialized.struct_size!=sizeof(materialized)||materialized.version!=1||materialized.role||
                        materialized.container!=LPB_IMAGE_CONTAINER_JPEG||materialized.video_codec||materialized.reserved||
                        !fixed_utf8(materialized.path_utf8,sizeof(materialized.path_utf8)))return LPB_RESULT_INVALID_ARGUMENT;
                    const uint32_t index=session->input_count++;
                    session->artifacts[index]=materialized;session->auxiliary_input_indices[i]=index;
                }
                session->auxiliaries.push_back(auxiliary);
            }
        }
        if(ordinary) {
            static_assert(sizeof(lpb_target_ordinary_metadata_v1)==1520);
            static_assert(sizeof(lpb_target_writer_request_v4)==1304);
            // Align with lpb_target_validate_v4: OpaqueCameraRecords capsule is implemented for targets 1..3 (Google V1/V2, OPPO).
            if(!extended||compound_token||ordinary->metadata_count!=1||!ordinary->metadata||ordinary->reserved||ordinary->reserved_tail||
                request->target_profile<LPB_TARGET_GOOGLE_V1||request->target_profile>LPB_TARGET_OPPO)return LPB_RESULT_UNSUPPORTED;
            const auto& metadata=*ordinary->metadata;const auto& artifact=metadata.materialized;
            if(metadata.struct_size!=sizeof(metadata)||metadata.version!=1||metadata.kind!=1||metadata.owner_index||metadata.flags||metadata.reserved||
                !fixed_text(metadata.stable_identity)||!fixed_text(metadata.owner_identity)||!fixed_text(metadata.semantic)||!fixed_text(metadata.relationship)||
                std::string_view(metadata.owner_identity)!=session->primary_identity||std::string_view(metadata.semantic)!="OpaqueCameraRecords"||
                std::string_view(metadata.relationship)!="self-relative-record-directory-v1"||
                artifact.struct_size!=sizeof(artifact)||artifact.version!=1||artifact.role!=LPB_ARTIFACT_METADATA_CARRIER||
                artifact.container||artifact.video_codec||artifact.reserved||!fixed_utf8(artifact.path_utf8,sizeof(artifact.path_utf8))||
                !artifact.expected_identity.file_size||artifact.expected_identity.file_size>32ULL*1024*1024)return LPB_RESULT_INVALID_ARGUMENT;
            for(const auto& auxiliary:session->auxiliaries)if(std::string_view(auxiliary.stable_identity)==metadata.stable_identity)return LPB_RESULT_INVALID_ARGUMENT;
            session->ordinary_present=true;session->ordinary=metadata;session->ordinary_input_index=session->input_count++;
            session->artifacts[session->ordinary_input_index]=artifact;
        }
        bool roles[2]{};
        for(size_t i=0;i<2;++i) {
            const auto& artifact=request->artifacts[i];
            if(artifact.struct_size!=sizeof(artifact)||artifact.version!=1||artifact.role>1||roles[artifact.role]||artifact.reserved||
                !fixed_utf8(artifact.path_utf8,sizeof(artifact.path_utf8)))return LPB_RESULT_INVALID_ARGUMENT;
            if(artifact.role==0 && (artifact.container<1||artifact.container>2||artifact.video_codec))return LPB_RESULT_INVALID_ARGUMENT;
            if(artifact.role==1 && (artifact.container<1||artifact.container>2||artifact.video_codec<2||artifact.video_codec>3))return LPB_RESULT_INVALID_ARGUMENT;
            roles[artifact.role]=true;session->artifacts[artifact.role]=artifact;
        }
        const auto cancel=check_cancel(context);if(cancel!=LPB_RESULT_OK)return cancel;
        if(!lpb_platform_pin_directory(utf8_to_path(session->request.staging_directory_utf8),session->directory)) {
            set_error(context,"[IO] Writer cannot pin staging directory.");return LPB_RESULT_INTERNAL_ERROR;
        }
        for(size_t i=0;i<session->input_count;++i) {
            if(!session->inputs[i].open(utf8_to_path(session->artifacts[i].path_utf8),true)||
                !session->inputs[i].capture_identity(session->observed[i])) {
                set_error(context,"[IO] Writer cannot pin input with exclusive reader ownership.");return LPB_RESULT_INTERNAL_ERROR;
            }
            if(!identity_equal(session->observed[i],session->artifacts[i].expected_identity)||session->observed[i].link_count!=1)
                return LPB_RESULT_SOURCE_CHANGED;
            const auto result=hash_reader(context,session->inputs[i].reader(),session->hashes[i].data());
            if(result!=LPB_RESULT_OK)return result;
            if(std::memcmp(session->hashes[i].data(),session->artifacts[i].sha256,32))return LPB_RESULT_SOURCE_CHANGED;
        }
        for(size_t i=0;i<session->input_count;++i)for(size_t j=0;j<i;++j)
            if(session->observed[i].volume_serial==session->observed[j].volume_serial&&session->observed[i].file_index==session->observed[j].file_index)
                return LPB_RESULT_AUTHORITY_VIOLATION;
        const auto observed=observe_inputs(context,*session);if(observed!=LPB_RESULT_OK)return observed;
        if(session->compound) {
            if(!identity_equal(session->compound->identity,session->observed[0])||session->compound->sha256!=session->hashes[0])return LPB_RESULT_SOURCE_CHANGED;
        }
        fingerprint(*session);
        if(request->target_profile==LPB_TARGET_APPLE||request->target_profile==LPB_TARGET_VIVO_LEGACY) {
            GUID id{};if(CoCreateGuid(&id)!=S_OK)return LPB_RESULT_INTERNAL_ERROR;
            if(request->target_profile==LPB_TARGET_APPLE) {
                wchar_t canonical[39]{};
                if(StringFromGUID2(id,canonical,39)!=39)return LPB_RESULT_INTERNAL_ERROR;
                // Windows formats the mixed-endian GUID fields; omit braces.
                for(size_t i=1;i<37;++i)session->pairing_id+=static_cast<char>(canonical[i]);
            }else {
                const auto* raw=reinterpret_cast<const uint8_t*>(&id);
                static constexpr char hex[]="0123456789abcdef";
                for(size_t i=0;i<14;++i) {session->pairing_id+=hex[raw[i]>>4];session->pairing_id+=hex[raw[i]&15];}
            }
        }
        if(check_cancel(context)!=LPB_RESULT_OK)return LPB_RESULT_CANCELLED;
        if(!lpb_generate_unique_plan_token(session->token))return LPB_RESULT_INTERNAL_ERROR;
        {
            std::scoped_lock lock(context->plan_mutex);
            if(!context->next_target_writer_generation||context->next_target_writer_generation==UINT64_MAX)return LPB_RESULT_INTERNAL_ERROR;
            session->generation=context->next_target_writer_generation++;
            context->target_writer_plans.push_back(session);
        }
        *output=reinterpret_cast<lpb_target_writer_plan*>(static_cast<uintptr_t>(session->token));
        return LPB_RESULT_OK;
    } catch(...) {set_error(context,"Writer prepare failed at exception boundary.");return LPB_RESULT_INTERNAL_ERROR;}
}
lpb_result LPB_CALL lpb_target_writer_prepare_v1(lpb_context* context,const lpb_target_writer_request_v1* request,lpb_target_writer_plan** output) {
    return prepare_target_writer(context,request,output,nullptr);
}
lpb_result LPB_CALL lpb_target_writer_prepare_v2(lpb_context* context,const lpb_target_writer_request_v2* request,lpb_target_writer_plan** output) {
    return prepare_target_writer(context,request?&request->base:nullptr,output,request);
}
lpb_result LPB_CALL lpb_target_writer_prepare_v3(lpb_context* context,const lpb_target_writer_request_v3* request,lpb_target_writer_plan** output) {
    if(output)*output=nullptr;
    if(!request||request->struct_size!=sizeof(*request)||request->version!=3||request->reserved||!request->compound_primary_token)
        return LPB_RESULT_INVALID_ARGUMENT;
    return prepare_target_writer(context,&request->base.base,output,&request->base,request->compound_primary_token);
}
lpb_result LPB_CALL lpb_target_writer_prepare_v4(lpb_context* context,const lpb_target_writer_request_v4* request,lpb_target_writer_plan** output) {
    if(output)*output=nullptr;
    if(!request||request->struct_size!=sizeof(*request)||request->version!=4||request->reserved||request->reserved_tail||
        request->base.struct_size!=sizeof(request->base)||request->base.version!=3||request->base.reserved||request->base.compound_primary_token)
        return LPB_RESULT_INVALID_ARGUMENT;
    return prepare_target_writer(context,&request->base.base.base,output,&request->base.base,0,request);
}
lpb_result LPB_CALL lpb_target_writer_stage_v1(lpb_context* context,lpb_target_writer_plan* plan) {
    if(reentry(context))return LPB_RESULT_AUTHORITY_VIOLATION;
    lpb_context_operation operation(context);if(!operation.acquired())return LPB_RESULT_AUTHORITY_VIOLATION;
    lpb_writer_frame frame(context);
    std::shared_ptr<lpb_target_writer_session> session;
    try {
        {
            std::scoped_lock lock(context->plan_mutex);session=find_locked(context,plan);
            if(!session||!session->generation)return LPB_RESULT_AUTHORITY_VIOLATION;
            if(session->state!=0)return LPB_RESULT_PLAN_REPLAYED;
            session->state=1;
        }
        auto result=check_cancel(context);
        if(result==LPB_RESULT_OK)result=revalidate(context,*session);
        if(result==LPB_RESULT_OK&&(session->request.target_profile==LPB_TARGET_APPLE||session->request.target_profile==LPB_TARGET_VIVO_LEGACY))
            return finish(context,session,stage_pair(context,*session));
        if(result==LPB_RESULT_OK) {
            if((session->request.target_profile!=LPB_TARGET_GOOGLE_V2&&session->request.target_profile!=LPB_TARGET_GOOGLE_V1&&
                (!session->extended||(session->request.target_profile!=LPB_TARGET_OPPO&&session->request.target_profile!=LPB_TARGET_VIVO_MODERN&&session->request.target_profile!=LPB_TARGET_HUAWEI&&session->request.target_profile!=LPB_TARGET_SAMSUNG)))||
                (session->request.media_format>1&&(!session->extended||!((session->request.target_profile==2&&session->request.media_format==3)||
                    (session->request.target_profile==LPB_TARGET_SAMSUNG&&session->request.media_format==2)||
                    (session->request.target_profile==LPB_TARGET_HUAWEI&&(session->request.media_format==2||session->request.media_format==4)))))) {
                set_error(context,"[Unsupported] Target serializer is not implemented; Writer attempt consumed with no outputs.");
                result=LPB_RESULT_UNSUPPORTED;
            } else {
                std::vector<uint8_t> primary,serialized;
                const bool huawei=session->request.target_profile==LPB_TARGET_HUAWEI;
                const bool samsung=session->request.target_profile==LPB_TARGET_SAMSUNG;
                const bool vivo=session->request.target_profile==LPB_TARGET_VIVO_MODERN;
                vivo_movie_plan vivo_movie;
                prefix_reader_slice video_slice{session->inputs[1].reader(),session->trimmed_video_length};
                if(vivo&&!prepare_vivo_movie(video_slice.view(),session->request.cover_timestamp_present!=0,session->cover_frame,vivo_movie)) {
                    set_error(context,"[Stage] Cannot prepare the vivo single-file compatibility UUID.");
                    return finish(context,session,LPB_RESULT_UNSUPPORTED);
                }
                const uint64_t movie_length=huawei?session->huawei_movie.output_length:
                    vivo?vivo_movie.copy_length+vivo_movie.suffix.size():session->trimmed_video_length;
                const bool huawei_strip_sef = huawei && session->primary_facts.container == LPB_IMAGE_CONTAINER_JPEG &&
                    session->primary_facts.samsung_metadata.length > 0;
                const bool normalize_zero_jpeg_ori = !session->compound &&
                    (session->extended
                        ? (session->primary_facts.container == LPB_IMAGE_CONTAINER_JPEG && session->primary_facts.jpeg.exif.orientation_unspecified)
                        : session->artifacts[0].container == LPB_IMAGE_CONTAINER_JPEG);
                const bool huawei_stream_jpeg=huawei && session->primary_facts.container == LPB_IMAGE_CONTAINER_JPEG && !huawei_strip_sef && !normalize_zero_jpeg_ori;
                bool patch_streamed_mpf=false;
                size_t streamed_mpf_size_offset=0;
                std::array<uint8_t,4> streamed_mpf_size_bytes{};
                if(samsung) {
                    std::string error;
                    windows_readonly_mapping mapped;
                    if(!mapped.open(session->inputs[0]))result=LPB_RESULT_INTERNAL_ERROR;
                    else if(!lpb::target::prepare_samsung_target(context,mapped.bytes(),session->primary_facts,movie_length,session->request.target_version,
                        session->request.cover_timestamp_present!=0,session->effective_cover_timestamp_us,serialized,session->samsung_suffix,error)) {
                        set_error(context,error.c_str());result=LPB_RESULT_INVALID_ARGUMENT;
                    }
                }else if(huawei) {
                    if(huawei_strip_sef) {
                        std::vector<uint8_t> raw_hw;
                        if(!session->inputs[0].read_all_bounded(4,64ULL*1024*1024,raw_hw)) {
                            result=LPB_RESULT_INTERNAL_ERROR;
                        } else {
                            const auto range = session->primary_facts.samsung_metadata;
                            if(range.offset < raw_hw.size() && range.length <= raw_hw.size() - range.offset) {
                                lpb::media::jpeg_gainmap_mpf::jpeg_info before_info;
                                const bool had_mpf = lpb::media::jpeg_gainmap_mpf::parse_jpeg(raw_hw, before_info) &&
                                    before_info.mpf_status == lpb::media::jpeg_gainmap_mpf::status::present && before_info.mpf.image_count >= 2;
                                serialized.assign(raw_hw.begin(), raw_hw.begin() + static_cast<ptrdiff_t>(range.offset));
                                serialized.insert(serialized.end(), raw_hw.begin() + static_cast<ptrdiff_t>(range.offset + range.length), raw_hw.end());
                                const uint64_t range_end = range.offset + range.length;
                                // If XMP Container:Directory declared Primary Item:Padding covering the stripped SEF,
                                // update Primary Item:Padding so post-stage observe_target_primary stays aligned.
                                int64_t xmp_eoi_delta = 0;
                                if (session->primary_facts.xmp.directory_present &&
                                    !session->primary_facts.xmp.items.empty() &&
                                    session->primary_facts.xmp.items[0].padding >= range.length) {
                                    std::string cur_xmp, new_xmp, xmp_err;
                                    lpb::media::xmp_observation_failure xmp_why{};
                                    lpb::media::jpeg_gainmap_mpf::jpeg_info pre_xmp_info{}, post_xmp_info{};
                                    std::vector<uint8_t> xmp_patched;
                                    const uint64_t new_padding = session->primary_facts.xmp.items[0].padding - range.length;
                                    if (!lpb::media::jpeg_gainmap_mpf::parse_jpeg(serialized, pre_xmp_info) ||
                                        !lpb::metadata::extract_standard_jpeg_xmp(serialized, cur_xmp) ||
                                        !lpb::media::rewrite_target_primary_padding(cur_xmp, new_padding, new_xmp, xmp_why, true) ||
                                        lpb::metadata::replace_standard_jpeg_xmp_unchecked(
                                            serialized,
                                            std::span<const uint8_t>(reinterpret_cast<const uint8_t*>(new_xmp.data()), new_xmp.size()),
                                            xmp_patched, xmp_err) != LPB_RESULT_OK ||
                                        !lpb::media::jpeg_gainmap_mpf::parse_jpeg(xmp_patched, post_xmp_info)) {
                                        set_error(context, "[Stage] Failed to update XMP Primary Item:Padding after stripping Samsung SEF for Huawei target.");
                                        result = LPB_RESULT_INVALID_ARGUMENT;
                                    } else {
                                        xmp_eoi_delta = static_cast<int64_t>(post_xmp_info.eoi_end) - static_cast<int64_t>(pre_xmp_info.eoi_end);
                                        serialized = std::move(xmp_patched);
                                    }
                                }
                                if (result == LPB_RESULT_OK && had_mpf) {
                                    lpb::media::jpeg_gainmap_mpf::jpeg_info pinfo;
                                    if (!lpb::media::jpeg_gainmap_mpf::parse_jpeg(serialized, pinfo) ||
                                        pinfo.mpf_status != lpb::media::jpeg_gainmap_mpf::status::present ||
                                        pinfo.mpf.image_count != before_info.mpf.image_count ||
                                        pinfo.eoi_end > UINT32_MAX) {
                                        set_error(context, "[Stage] Huawei SEF strip invalidated MPF structure.");
                                        result = LPB_RESULT_INVALID_ARGUMENT;
                                    } else {
                                        lpb::media::jpeg_gainmap_mpf::write_u32(serialized, pinfo.mpf.entries[0].size_field_offset,
                                            static_cast<uint32_t>(pinfo.eoi_end), pinfo.mpf.little_endian);
                                        for (size_t i = 1; i < before_info.mpf.image_count; ++i) {
                                            const uint64_t old_abs = before_info.mpf.entries[i].absolute_offset;
                                            const uint64_t sz = before_info.mpf.entries[i].size;
                                            int64_t adjusted = static_cast<int64_t>(old_abs) + xmp_eoi_delta;
                                            if (old_abs >= range_end) adjusted -= static_cast<int64_t>(range.length);
                                            else if (old_abs + sz > range.offset) {
                                                set_error(context, "[Stage] Huawei SEF strip overlaps an MPF secondary image.");
                                                result = LPB_RESULT_INVALID_ARGUMENT;
                                                break;
                                            }
                                            if (adjusted < 0 ||
                                                static_cast<uint64_t>(adjusted) < pinfo.mpf.tiff_header_offset ||
                                                static_cast<uint64_t>(adjusted) - pinfo.mpf.tiff_header_offset > UINT32_MAX ||
                                                static_cast<uint64_t>(adjusted) > serialized.size() ||
                                                sz > serialized.size() - static_cast<uint64_t>(adjusted)) {
                                                set_error(context, "[Stage] Huawei SEF strip MPF offset out of bounds.");
                                                result = LPB_RESULT_INVALID_ARGUMENT;
                                                break;
                                            }
                                            lpb::media::jpeg_gainmap_mpf::write_u32(serialized, pinfo.mpf.entries[i].offset_field_offset,
                                                static_cast<uint32_t>(static_cast<uint64_t>(adjusted) - pinfo.mpf.tiff_header_offset),
                                                pinfo.mpf.little_endian);
                                        }
                                    }
                                }
                            } else {
                                serialized = std::move(raw_hw);
                            }
                        }
                    } else if(!huawei_stream_jpeg &&
                        !session->inputs[0].read_all_bounded(4,64ULL*1024*1024,serialized))result=LPB_RESULT_INTERNAL_ERROR;
                }
                else if(session->extended)result=serialize_extended_primary(context,*session,movie_length,serialized);
                else if(!session->inputs[0].read_all_bounded(4,32ULL*1024*1024,primary))result=LPB_RESULT_INTERNAL_ERROR;
                else result=lpb::target::build_google_v2_primary(context,primary,movie_length,
                    session->request.media_format,session->request.cover_timestamp_present!=0,session->effective_cover_timestamp_us,serialized,session->request.target_profile);
                if(result==LPB_RESULT_OK&&session->primary_facts.singleton_mpf&&!session->compound) {
                    // Reconcile the redundant self-size on every newly written
                    // JPEG target. Source bytes stay pinned and unchanged; only
                    // this derived field in the staged primary is normalized.
                    windows_readonly_mapping mapped;
                    std::span<const uint8_t> jpeg_bytes = serialized;
                    if(huawei_stream_jpeg) {
                        if(!mapped.open(session->inputs[0])) {
                            set_error(context, "[IO] Writer cannot map pinned primary for singleton MPF normalization.");
                            result=LPB_RESULT_INTERNAL_ERROR;
                        } else {
                            jpeg_bytes = mapped.bytes();
                        }
                    }
                    if(result==LPB_RESULT_OK) {
                        lpb::media::jpeg_gainmap_mpf::jpeg_info observed;
                        const bool parsed = lpb::media::jpeg_gainmap_mpf::parse_jpeg(jpeg_bytes, observed);
                        const bool singleton = parsed && lpb::media::jpeg_gainmap_mpf::singleton_primary(observed);
                        const bool in_bounds = singleton && observed.mpf.entries[0].size_field_offset <= jpeg_bytes.size() &&
                            jpeg_bytes.size() - observed.mpf.entries[0].size_field_offset >= 4;
                        if(!parsed || !singleton || !in_bounds || observed.eoi_end > UINT32_MAX) {
                            const std::string diag = "[Stage] Singleton MPF normalization failed: parsed=" + std::to_string(parsed) +
                                " singleton=" + std::to_string(singleton) +
                                " mpf_status=" + std::to_string(static_cast<int>(observed.mpf_status)) +
                                " count=" + (parsed ? std::to_string(observed.mpf.image_count) : "na") +
                                " attr=" + (parsed && observed.mpf.image_count > 0 ? std::to_string(observed.mpf.entries[0].attributes) : "na") +
                                " eoi=" + (parsed ? std::to_string(observed.eoi_end) : "na") +
                                " ser_sz=" + std::to_string(jpeg_bytes.size());
                            set_error(context, diag.c_str());
                            result=LPB_RESULT_INVALID_ARGUMENT;
                        } else if(huawei_stream_jpeg) {
                            patch_streamed_mpf = true;
                            streamed_mpf_size_offset = observed.mpf.entries[0].size_field_offset;
                            lpb::media::jpeg_gainmap_mpf::write_u32(streamed_mpf_size_bytes, 0,
                                static_cast<uint32_t>(observed.eoi_end), observed.mpf.little_endian);
                        } else {
                            lpb::media::jpeg_gainmap_mpf::write_u32(serialized, observed.mpf.entries[0].size_field_offset,
                                static_cast<uint32_t>(observed.eoi_end), observed.mpf.little_endian);
                        }
                    }
                }
                if(result==LPB_RESULT_OK&&normalize_zero_jpeg_ori) {
                    static_cast<void>(lpb::media::normalize_unspecified_zero_jpeg_orientation(serialized));
                }
                if(result==LPB_RESULT_OK) {
                    // Huawei HEIC matches real HarmonyOS device layout directly:
                    // [HEIC][MP4][60B LIVE_], with no synthetic 8-byte free box header.
                    if(huawei&&(session->request.media_format==2||session->request.media_format==4)&&
                        movie_length>UINT64_MAX-60ULL) {
                        result=LPB_RESULT_UNSUPPORTED;
                    }
                    if(result!=LPB_RESULT_OK)return finish(context,session,result);
                    session->stage=std::make_unique<windows_owned_output>();
                    const auto destination=utf8_to_path(session->request.staging_directory_utf8)/L"target-stage.bin";
                    if(!session->stage->create(destination,L"lpb-target-",L".stage",true)||!session->stage->write_all(serialized))result=LPB_RESULT_INTERNAL_ERROR;
                    std::array<uint8_t,65536> buffer{};
                    if(huawei_stream_jpeg) {
                        for(uint64_t at=0;result==LPB_RESULT_OK&&at<session->inputs[0].size();) {
                            result=check_cancel(context);if(result!=LPB_RESULT_OK)break;
                            const size_t count=static_cast<size_t>(std::min<uint64_t>(buffer.size(),session->inputs[0].size()-at));
                            if(!session->inputs[0].reader().read_exact(at,{buffer.data(),count})) {
                                result=LPB_RESULT_INTERNAL_ERROR;
                                break;
                            }
                            if(patch_streamed_mpf) {
                                for(size_t k=0;k<streamed_mpf_size_bytes.size();++k) {
                                    const uint64_t patch_at=static_cast<uint64_t>(streamed_mpf_size_offset)+k;
                                    if(patch_at>=at&&patch_at<at+count) {
                                        buffer[static_cast<size_t>(patch_at-at)]=streamed_mpf_size_bytes[k];
                                    }
                                }
                            }
                            if(!session->stage->write_all({buffer.data(),count}))result=LPB_RESULT_INTERNAL_ERROR;
                            at+=count;
                        }
                    }
                    const uint64_t copy_length=vivo?vivo_movie.copy_length:movie_length;
                    for(uint64_t at=0;result==LPB_RESULT_OK&&at<copy_length;) {
                        result=check_cancel(context);if(result!=LPB_RESULT_OK)break;
                        const size_t n=static_cast<size_t>(std::min<uint64_t>(buffer.size(),copy_length-at));
                        const bool read=huawei?session->huawei_movie.read(video_slice.view(),at,std::span<uint8_t>(buffer.data(),n)):
                            session->inputs[1].read_at(at,std::span<uint8_t>(buffer.data(),n));
                        if(!read){result=LPB_RESULT_INTERNAL_ERROR;break;}
                        for(const auto& patch:vivo_movie.patches) {
                            const uint64_t begin=std::max(at,patch.offset);
                            const uint64_t end=std::min(at+n,patch.offset+patch.bytes.size());
                            if(begin<end)std::memcpy(buffer.data()+(begin-at),patch.bytes.data()+(begin-patch.offset),
                                static_cast<size_t>(end-begin));
                        }
                        if(!session->stage->write_all(std::span<const uint8_t>(buffer.data(),n)))result=LPB_RESULT_INTERNAL_ERROR;
                        at+=n;
                    }
                    if(vivo&&result==LPB_RESULT_OK&&!session->stage->write_all(vivo_movie.suffix))result=LPB_RESULT_INTERNAL_ERROR;
                    if(samsung&&result==LPB_RESULT_OK&&!session->stage->write_all(session->samsung_suffix))result=LPB_RESULT_INTERNAL_ERROR;
                    if(huawei&&result==LPB_RESULT_OK) {
                        std::array<uint8_t,60> tail{};std::string error;
                        if(!lpb::target::make_huawei_footer(session->request.target_version,session->huawei_movie.cover_frame,session->huawei_movie.total_frames,movie_length,tail,error)) {
                            set_error(context,error.c_str());result=LPB_RESULT_INVALID_ARGUMENT;
                        }else if(!session->stage->write_all(tail))result=LPB_RESULT_INTERNAL_ERROR;
                    }
                    if(session->compound&&session->compound->revoked)result=LPB_RESULT_AUTHORITY_VIOLATION;
                    if(result==LPB_RESULT_OK)result=check_cancel(context);
                    auto& output=session->output;
                    output={sizeof(output),1,0,0,session->request.target_profile,session->request.target_version,session->generation};
                    if(result==LPB_RESULT_OK&&(!session->stage->ready_to_consume()||
                        !session->stage->capture_identity(output.identity)||!session->stage->size(output.byte_length)||
                        !session->stage->compute_sha256(output.sha256)||!lpb_generate_unique_plan_token(output.stage_id)))result=LPB_RESULT_INTERNAL_ERROR;
                    if(result==LPB_RESULT_OK)std::memcpy(output.request_fingerprint,session->fingerprint.data(),32);
                }
            }
        }
        return finish(context,session,result);
    } catch(...) {
        if(session)static_cast<void>(finish(context,session,LPB_RESULT_INTERNAL_ERROR));
        set_error(context,"Writer stage failed at exception boundary.");return LPB_RESULT_INTERNAL_ERROR;
    }
}
static lpb_result writer_get_outputs(lpb_context* context,lpb_target_writer_plan* plan,
    lpb_target_writer_output_v1* outputs,uint32_t capacity,uint32_t* count,lpb_target_writer_status_v1* status, bool candidate) {
    if(count)*count=0;
    if(reentry(context))return LPB_RESULT_AUTHORITY_VIOLATION;
    lpb_context_operation operation(context);if(!operation.acquired())return LPB_RESULT_AUTHORITY_VIOLATION;
    lpb_writer_frame frame(context);
    try {
        if(!count||!status||status->struct_size!=sizeof(*status)||status->version!=1||(capacity&&!outputs))return LPB_RESULT_INVALID_ARGUMENT;
        std::scoped_lock lock(context->plan_mutex);const auto session=find_locked(context,plan);
        if(!session)return LPB_RESULT_AUTHORITY_VIOLATION;
        const uint32_t total=session->state==(candidate?6U:2U)&&(!candidate||session->failure==8U)&&!session->release_requested&&session->stage?(session->video_stage?2U:1U):0U;
        *status={sizeof(*status),1,session->state,session->failure,session->request.target_profile,total,session->generation};
        *count=total;
        if(total&&capacity<total)return LPB_RESULT_BUFFER_TOO_SMALL;
        if(total&&capacity) {
            if(outputs[0].struct_size!=sizeof(outputs[0])||outputs[0].version!=1){*count=0;return LPB_RESULT_INVALID_ARGUMENT;}
            outputs[0]=session->output;
            if(total==2) {
                if(outputs[1].struct_size!=sizeof(outputs[1])||outputs[1].version!=1){*count=0;return LPB_RESULT_INVALID_ARGUMENT;}
                outputs[1]=session->video_output;
            }
        }
        return LPB_RESULT_OK;
    } catch(...) {return LPB_RESULT_INTERNAL_ERROR;}
}
static lpb_result writer_read_stage(lpb_context* context,lpb_target_writer_plan* plan,
    uint64_t stage,uint64_t offset,uint8_t* output,uint32_t capacity,uint32_t* count, bool candidate) {
    if(count)*count=0;
    if(reentry(context))return LPB_RESULT_AUTHORITY_VIOLATION;
    lpb_context_operation operation(context);if(!operation.acquired())return LPB_RESULT_AUTHORITY_VIOLATION;
    lpb_writer_frame frame(context);
    try {
        if(!count||(capacity&&!output))return LPB_RESULT_INVALID_ARGUMENT;
        std::shared_ptr<lpb_target_writer_session> session;
        {
            std::scoped_lock lock(context->plan_mutex);session=find_locked(context,plan);
            if(!session)return LPB_RESULT_AUTHORITY_VIOLATION;
            if(session->state!=(candidate?6U:2U)||(candidate&&session->failure!=8U)||session->release_requested||!session->stage)return LPB_RESULT_UNSUPPORTED;
            if(stage!=session->output.stage_id&&(!session->video_stage||stage!=session->video_output.stage_id))return LPB_RESULT_AUTHORITY_VIOLATION;
            const auto& member=stage==session->output.stage_id?session->output:session->video_output;
            if(offset>member.byte_length||capacity>member.byte_length-offset)return LPB_RESULT_INVALID_ARGUMENT;
            ++session->active_reads;
        }
        lpb_result result=check_cancel(context);
        {
            std::scoped_lock io(session->stage_io);
            if(result==LPB_RESULT_OK&&session->compound&&session->compound->revoked)result=LPB_RESULT_AUTHORITY_VIOLATION;
            auto* member=stage==session->output.stage_id?session->stage.get():session->video_stage.get();
            const auto& expected=stage==session->output.stage_id?session->output:session->video_output;
            lpb_file_identity actual{};
            if(result==LPB_RESULT_OK&&(!member->capture_identity(actual)||!identity_equal(actual,expected.identity)))result=LPB_RESULT_SOURCE_CHANGED;
            if(result==LPB_RESULT_OK&&capacity&&!member->reader().read_exact(offset,std::span<uint8_t>(output,capacity)))result=LPB_RESULT_INTERNAL_ERROR;
        }
        if(result==LPB_RESULT_OK)result=check_cancel(context);
        if(result==LPB_RESULT_OK&&session->compound&&session->compound->revoked)result=LPB_RESULT_AUTHORITY_VIOLATION;
        bool cleanup=false;
        {
            std::scoped_lock lock(context->plan_mutex);--session->active_reads;
            cleanup=session->active_reads==0&&session->release_requested;
            if(cleanup){auto& plans=context->target_writer_plans;plans.erase(std::remove(plans.begin(),plans.end(),session),plans.end());}
        }
        if(cleanup&&((session->stage&&!session->stage->abort_and_confirm())|(session->video_stage&&!session->video_stage->abort_and_confirm()))) {
            set_error(context,"[CleanupFailed] Released Writer read stage cleanup failed.");result=LPB_RESULT_INTERNAL_ERROR;
        }
        if(result==LPB_RESULT_OK)*count=capacity;
        return result;
    } catch(...) {return LPB_RESULT_INTERNAL_ERROR;}
}
lpb_result LPB_CALL lpb_target_writer_get_outputs_v1(lpb_context* context,lpb_target_writer_plan* plan,
    lpb_target_writer_output_v1* outputs,uint32_t capacity,uint32_t* count,lpb_target_writer_status_v1* status) {
    return writer_get_outputs(context,plan,outputs,capacity,count,status,false);
}
lpb_result LPB_CALL lpb_target_writer_get_candidates_v1(lpb_context* context,lpb_target_writer_plan* plan,
    lpb_target_writer_output_v1* outputs,uint32_t capacity,uint32_t* count,lpb_target_writer_status_v1* status) {
    return writer_get_outputs(context,plan,outputs,capacity,count,status,true);
}
lpb_result LPB_CALL lpb_target_writer_read_stage_v1(lpb_context* context,lpb_target_writer_plan* plan,
    uint64_t stage,uint64_t offset,uint8_t* output,uint32_t capacity,uint32_t* count) {
    return writer_read_stage(context,plan,stage,offset,output,capacity,count,false);
}
lpb_result LPB_CALL lpb_target_writer_read_candidate_v1(lpb_context* context,lpb_target_writer_plan* plan,
    uint64_t stage,uint64_t offset,uint8_t* output,uint32_t capacity,uint32_t* count) {
    return writer_read_stage(context,plan,stage,offset,output,capacity,count,true);
}
lpb_result LPB_CALL lpb_target_writer_release_v1(lpb_context* context,lpb_target_writer_plan* plan) {
    if(reentry(context))return LPB_RESULT_AUTHORITY_VIOLATION;
    lpb_context_operation operation(context);if(!operation.acquired())return LPB_RESULT_AUTHORITY_VIOLATION;
    lpb_writer_frame frame(context);
    try {
        std::shared_ptr<lpb_target_writer_session> session;
        {
            std::scoped_lock lock(context->plan_mutex);session=find_locked(context,plan);
            if(!session)return LPB_RESULT_AUTHORITY_VIOLATION;
            if(session->state==1||session->state==5||session->active_reads) {session->release_requested=true;session->state=5;return LPB_RESULT_OK;}
            auto& plans=context->target_writer_plans;
            plans.erase(std::remove(plans.begin(),plans.end(),session),plans.end());
        }
        if((session->stage&&!session->stage->abort_and_confirm())|(session->video_stage&&!session->video_stage->abort_and_confirm())) {
            set_error(context,"[CleanupFailed] Writer exact-owned stage cleanup failed during release.");return LPB_RESULT_INTERNAL_ERROR;
        }
        return LPB_RESULT_OK;
    } catch(...) {return LPB_RESULT_INTERNAL_ERROR;}
}

#if defined(LPB_NATIVE_TEST_HARNESS)
extern "C" LPB_API lpb_result LPB_CALL lpb_test_target_writer_reject_content(lpb_context* context, lpb_target_writer_plan* plan) {
    lpb_context_operation operation(context);
    if (!operation.acquired()) return LPB_RESULT_AUTHORITY_VIOLATION;
    std::scoped_lock lock(context->plan_mutex);
    const auto session = find_locked(context, plan);
    if (!session || session->state != 0) return LPB_RESULT_AUTHORITY_VIOLATION;
    session->test_reject_content = true;
    return LPB_RESULT_OK;
}
#endif
