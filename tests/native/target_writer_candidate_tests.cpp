// Reuse the real pinned-fixture/identity helpers; run only candidate lifecycle rows.
#define main foundation_main
#include "target_writer_foundation_tests.cpp"
#undef main
extern "C" __declspec(dllimport) lpb_result LPB_CALL lpb_test_target_writer_reject_content(lpb_context*,lpb_target_writer_plan*);
int main(int argc,char** argv) {
    try {
        REQUIRE(argc==2);
        const std::string text=argv[1];
        const fs::path directory=std::u8string(reinterpret_cast<const char8_t*>(text.data()),text.size());fixture f(directory);
        f.request.target_profile=LPB_TARGET_VIVO_LEGACY;
        f.request.cover_timestamp_present=1;f.request.cover_timestamp_us=0;f.request.reserved0=1;
        lpb_target_writer_request_v2 request{};request.struct_size=sizeof(request);request.version=2;request.base=f.request;
        std::memcpy(request.primary_identity,"primary:0",sizeof("primary:0"));
        auto* owner=context();auto* other=context();lpb_target_writer_plan* plan{};
        const auto files=[&](){std::vector<fs::path> names;for(const auto& e:fs::directory_iterator(directory))names.push_back(e.path());std::sort(names.begin(),names.end());return names;};
        const auto before=files();
        REQUIRE(lpb_target_writer_prepare_v2(owner,&request,&plan)==LPB_RESULT_OK);
        REQUIRE(lpb_test_target_writer_reject_content(owner,plan)==LPB_RESULT_OK);
        REQUIRE(lpb_target_writer_stage_v1(owner,plan)==LPB_RESULT_INVALID_ARGUMENT);
        lpb_target_writer_status_v1 status{sizeof(status),1,0,0,0,0,0};uint32_t count=99;
        REQUIRE(lpb_target_writer_get_outputs_v1(owner,plan,nullptr,0,&count,&status)==LPB_RESULT_OK&&count==0&&status.state==6);
        std::array<lpb_target_writer_output_v1,2> outputs{};
        for(auto& o:outputs){o.struct_size=sizeof(o);o.version=1;}
        REQUIRE(lpb_target_writer_get_candidates_v1(owner,plan,outputs.data(),2,&count,&status)==LPB_RESULT_OK);
        REQUIRE(count==2&&status.state==6&&status.failure_category==8&&status.output_count==2);
        REQUIRE(outputs[0].stage_id!=outputs[1].stage_id);
        REQUIRE(lpb_target_writer_get_candidates_v1(other,plan,nullptr,0,&count,&status)==LPB_RESULT_AUTHORITY_VIOLATION);
        for(const auto& output:outputs) {
            REQUIRE(output.byte_length>0&&output.byte_length<=UINT32_MAX);
            std::vector<uint8_t> bytes(static_cast<size_t>(output.byte_length));
            REQUIRE(lpb_target_writer_read_stage_v1(owner,plan,output.stage_id,0,bytes.data(),1,&count)==LPB_RESULT_UNSUPPORTED&&count==0);
            REQUIRE(lpb_target_writer_read_candidate_v1(owner,plan,output.stage_id,0,bytes.data(),static_cast<uint32_t>(bytes.size()),&count)==LPB_RESULT_OK&&count==bytes.size());
            REQUIRE(lpb_target_writer_read_candidate_v1(other,plan,output.stage_id,0,bytes.data(),1,&count)==LPB_RESULT_AUTHORITY_VIOLATION);
            REQUIRE(lpb_target_writer_read_candidate_v1(owner,plan,output.stage_id,output.byte_length,bytes.data(),1,&count)==LPB_RESULT_INVALID_ARGUMENT);
        }
        REQUIRE(lpb_target_writer_release_v1(owner,plan)==LPB_RESULT_OK);
        REQUIRE(lpb_target_writer_read_candidate_v1(owner,plan,outputs[0].stage_id,0,nullptr,0,&count)==LPB_RESULT_AUTHORITY_VIOLATION);
        REQUIRE(files()==before);
        // A successful plan cannot be acquired as a failed candidate.
        REQUIRE(lpb_target_writer_prepare_v2(owner,&request,&plan)==LPB_RESULT_OK);
        REQUIRE(lpb_target_writer_stage_v1(owner,plan)==LPB_RESULT_OK);
        REQUIRE(lpb_target_writer_get_candidates_v1(owner,plan,nullptr,0,&count,&status)==LPB_RESULT_OK&&count==0&&status.state==2);
        REQUIRE(lpb_target_writer_release_v1(owner,plan)==LPB_RESULT_OK);
        REQUIRE(files()==before);
        // Cancellation and source fingerprint failures never issue candidate authority.
        callbacks cb;auto* cancelled=context(&cb);
        REQUIRE(lpb_target_writer_prepare_v2(cancelled,&request,&plan)==LPB_RESULT_OK);cb.mode=1;
        REQUIRE(lpb_target_writer_stage_v1(cancelled,plan)==LPB_RESULT_CANCELLED);cb.mode=0;
        REQUIRE(lpb_target_writer_get_candidates_v1(cancelled,plan,nullptr,0,&count,&status)==LPB_RESULT_OK&&count==0);
        REQUIRE(lpb_target_writer_release_v1(cancelled,plan)==LPB_RESULT_OK);
        f.artifacts[0].sha256[0]^=1;
        REQUIRE(lpb_target_writer_prepare_v2(owner,&request,&plan)==LPB_RESULT_SOURCE_CHANGED&&!plan);
        REQUIRE(files()==before);
        lpb_destroy_context(cancelled);lpb_destroy_context(other);lpb_destroy_context(owner);
        std::cout<<"ABI20 candidate lifecycle: sealed content-failure/read-only/normal-path-denied/authority/range/release/success/cancel/source-mismatch PASS\n";
        return 0;
    }catch(const std::exception& error){std::cerr<<error.what()<<'\n';return 1;}
}
