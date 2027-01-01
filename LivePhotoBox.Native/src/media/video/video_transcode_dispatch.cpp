#include "media/video/video_internal.h"
#include "media/target_video_observation.h"

namespace lpb::media {
using namespace video_detail;

lpb_result transcode_video_file(
    lpb_context* context,
    const char* input_video_path,
    const char* output_video_path,
    lpb_video_container target_container,
    lpb_video_codec target_codec,
    int32_t crf,
    char* out_encoder_used,
    size_t encoder_buf_len,
    lpb_video_backend_diagnostics* out_diagnostics,
    lpb_video_preservation_result_v1* out_preservation,
    lpb_video_preservation_result_v2* out_complete_proof, bool repair_orientation,
    bool display_area_policy, bool keep_stabilization_edges, bool all_intra,
    bool prefer_hardware) noexcept
{
    set_backend_diagnostics(out_diagnostics, LPB_VIDEO_BACKEND_UNKNOWN, LPB_VIDEO_HARDWARE_UNKNOWN,
        false, "", "No backend selected.");
    if (!input_video_path || !output_video_path) {
        set_error(context, "Invalid arguments for video transcode.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    if (paths_alias(input_video_path, output_video_path)) {
        set_error(context, "Video transcode output must not overwrite its source file.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    const auto p_in = utf8_to_path(input_video_path);
    const auto p_out = utf8_to_path(output_video_path);
    windows_readonly_source source_lease;
    if (!source_lease.open(p_in)) {
        set_error(context, "SourceInspection: video source could not be pinned read-only against concurrent write/replacement; no output was created.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    if (source_lease.size() < 16) {
        set_error(context, "Video file too small.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    // Probe input facts directly from the handle pinned above.
    lpb::random_access_reader semantic_reader = source_lease.reader();
    lpb_video_item_facts src_facts = {0};
    src_facts.struct_size = sizeof(lpb_video_item_facts);
    uint32_t reflection{};
    lpb_result probe_res = probe_video_reader(context, semantic_reader, &src_facts,
        &reflection);
    if (probe_res != LPB_RESULT_OK) {
        return probe_res;
    }

    const bool compatible_profile = repair_orientation || (out_preservation != nullptr && out_preservation->policy >= 1);
    isobmff_video_profile semantic_profile{};
    video_profile_failure profile_failure{};
    video_profile_diagnostic profile_diagnostic{};
    bool reconciled_source_profile = false;
    if (!inspect_isobmff_video_profile(semantic_reader, semantic_profile, profile_failure, &profile_diagnostic, false)) {
        if (compatible_profile && !repair_orientation &&
            profile_failure == video_profile_failure::ambiguous &&
            inspect_isobmff_video_profile(semantic_reader, semantic_profile, profile_failure, &profile_diagnostic, true)) {
            reconciled_source_profile = true;
        } else {
            const bool is_unsupported = (profile_failure == video_profile_failure::unsupported);
            const std::string reason = (is_unsupported
                ? "Unsupported: source video codec, color/HDR metadata, or container layout is not supported. Category="
                : "Video conversion failed closed: source codec, bit depth, CICP, or sample-entry facts are malformed, ambiguous, or unsupported. Category=") +
                std::to_string(static_cast<unsigned>(profile_failure)) + "; stage=" +
                std::to_string(static_cast<unsigned>(profile_diagnostic)) + ".";
            set_error(context, reason.c_str());
            return is_unsupported ? LPB_RESULT_UNSUPPORTED : LPB_RESULT_INVALID_ARGUMENT;
        }
    }
    if (semantic_profile.has_dolby_vision_rpu != 0 && !compatible_profile) {
        set_error(context, "Unsupported: Strict mode cannot preserve Dolby Vision dynamic RPU metadata; use BestEffort mode to convert the backwards-compatible base layer.");
        return LPB_RESULT_UNSUPPORTED;
    }

    const auto make_fourcc = [](char a, char b, char c, char d) noexcept {
        return (static_cast<uint32_t>(static_cast<uint8_t>(a)) << 24) |
            (static_cast<uint32_t>(static_cast<uint8_t>(b)) << 16) |
            (static_cast<uint32_t>(static_cast<uint8_t>(c)) << 8) |
            static_cast<uint32_t>(static_cast<uint8_t>(d));
    };
    lpb_video_codec strict_source_codec = LPB_VIDEO_CODEC_UNKNOWN;
    if (semantic_profile.codec_fourcc == make_fourcc('a', 'v', 'c', '1') ||
        semantic_profile.codec_fourcc == make_fourcc('a', 'v', 'c', '3')) {
        strict_source_codec = LPB_VIDEO_CODEC_H264;
    } else if (semantic_profile.codec_fourcc == make_fourcc('h', 'v', 'c', '1') ||
        semantic_profile.codec_fourcc == make_fourcc('h', 'e', 'v', '1')) {
        strict_source_codec = LPB_VIDEO_CODEC_HEVC;
    }
    if (strict_source_codec == LPB_VIDEO_CODEC_UNKNOWN || strict_source_codec != src_facts.codec) {
        set_error(context, "Video conversion failed closed: strict sample-entry identity disagrees with the Native video probe.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    char source_profile_identity[64]{};
    if (!profile_only_identity(semantic_profile, source_profile_identity, sizeof(source_profile_identity))) {
        set_error(context, "Video conversion failed closed: Native could not encode its bounded strict source-profile diagnostic.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    set_backend_diagnostics(out_diagnostics, LPB_VIDEO_BACKEND_UNKNOWN, LPB_VIDEO_HARDWARE_UNKNOWN,
        false, source_profile_identity, "Native strict source profile parsed; conversion owner not selected.");

    video_display_geometry display_geometry;
    if(display_area_policy) {
        std::vector<uint8_t> metadata;std::vector<isobmff_media_data_range> ranges;
        const bool have_metadata = read_metadata_bytes(semantic_reader,metadata,ranges) ||
            (compatible_profile && read_moov_display_metadata_bytes(semantic_reader,metadata));
        if(!have_metadata||!inspect_video_display_geometry(metadata,display_geometry)) {
            set_error(context,"DisplayGeometry: cannot safely interpret the declared video aperture.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        if(display_geometry.has_aperture && target_codec==LPB_VIDEO_CODEC_COPY) {
            set_error(context,"DisplayGeometry: explicit aperture processing requires pixel conversion.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }
    }
    lpb_source_media_facts repair_source{};
    if (repair_orientation) {
        repair_source.struct_size = sizeof(repair_source);
        if (lpb_inspect_media(context, input_video_path, nullptr, &repair_source) != LPB_RESULT_OK)
            return LPB_RESULT_INVALID_ARGUMENT;
        isobmff_reader_observation inspected;
        isobmff_reader_diagnostic diagnostic;
        if (!inspect_isobmff_reader(semantic_reader, true, inspected, diagnostic)) {
            set_error(context, diagnostic.detail);
            return LPB_RESULT_INVALID_ARGUMENT;
        }
    }
    std::vector<uint8_t> preflight_metadata;
    std::vector<isobmff_media_data_range> preflight_mdats;
    isobmff_static_metadata_evidence preflight_evidence{};
    const char* rejection_reason = "metadata read";
    bool force_sidecar_transcode = reconciled_source_profile || (semantic_profile.has_dolby_vision_rpu != 0 && compatible_profile);
    if (repair_orientation) {
        // The structural reader binds the media selected for repair. Opaque
        // private tracks are not an exact-preservation obligation.
    } else if (read_metadata_bytes(semantic_reader, preflight_metadata, preflight_mdats)) {
        const bool static_valid = capture_isobmff_static_metadata_evidence(
            preflight_metadata, preflight_metadata, preflight_evidence, preflight_mdats, preflight_mdats, &rejection_reason,
            target_codec == LPB_VIDEO_CODEC_COPY, compatible_profile && target_codec != LPB_VIDEO_CODEC_COPY);
        if (!static_valid) {
            const bool is_corrupt_structure = (rejection_reason != nullptr &&
                (std::strcmp(rejection_reason, "top static metadata") == 0 ||
                 std::strcmp(rejection_reason, "media hierarchy children") == 0 ||
                 std::strcmp(rejection_reason, "container hierarchy/sample tables") == 0 ||
                 std::strcmp(rejection_reason, "MEBX track hierarchy/references") == 0));
            if (!compatible_profile) {
                char message[256]{};
                std::snprintf(message, sizeof(message), "Unsupported: source metadata/track graph has no safe preservation mapping (%s); no output was created.",
                    rejection_reason != nullptr ? rejection_reason : "metadata validation");
                set_error(context, message);
                return LPB_RESULT_INVALID_ARGUMENT;
            }
            // 宽进严出（BestEffort 兼容模式）：源视频包含非常规静态盒或无法零拷贝保留元数据时，
            // 不直接拒收用户视频，而是自动切换至转码器重建规范 MP4/MOV 容器。
            if (target_codec == LPB_VIDEO_CODEC_COPY || is_corrupt_structure) {
                force_sidecar_transcode = true;
            }
        }
    } else {
        if (!compatible_profile) {
            set_error(context, "Unsupported: source metadata/track graph has no safe preservation mapping (metadata read); no output was created.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        // 源视频顶层存在额外非标盒（如顶层 meta/udta/pdin）时，兼容模式下交由转码器重建规范容器。
        force_sidecar_transcode = true;
    }

    requested_video_codec requested = requested_video_codec::unknown;
    if (target_codec == LPB_VIDEO_CODEC_COPY) requested = requested_video_codec::copy;
    else if (target_codec == LPB_VIDEO_CODEC_H264) requested = requested_video_codec::h264;
    else if (target_codec == LPB_VIDEO_CODEC_HEVC) requested = requested_video_codec::hevc;
    const video_conversion_owner original_owner = select_video_conversion_owner(semantic_profile, requested);
    if (repair_orientation && ((src_facts.rotation_degrees == 0 && !reflection) || target_codec != strict_source_codec ||
        target_container != src_facts.container)) {
        set_error(context, "Orientation repair requires a detected rotation and the original codec and container.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    // Media Foundation software never physically rotates pixels and writes identity tkhd matrix;
    // route ALL rotated sources (Strict or BestEffort) to minimal_libav_sidecar unconditionally.
    video_conversion_owner owner = (all_intra || repair_orientation || reflection != 0 ||
        src_facts.rotation_degrees != 0 || (display_area_policy && display_geometry.has_aperture)) && original_owner == video_conversion_owner::media_foundation_software
        ? video_conversion_owner::minimal_libav_sidecar : original_owner;
    if (force_sidecar_transcode && compatible_profile) {
        owner = video_conversion_owner::minimal_libav_sidecar;
        if (target_codec == LPB_VIDEO_CODEC_COPY) {
            target_codec = strict_source_codec;
        }
    }
    if(all_intra) {
        isobmff_reader_observation sync_obs{};
        isobmff_reader_diagnostic sync_diag{};
        if (!inspect_isobmff_reader(semantic_reader, true, sync_obs, sync_diag) || !lpb::media::all_video_samples_sync(sync_obs.moov_bytes)) {
            owner = video_conversion_owner::minimal_libav_sidecar;
            if (target_codec == LPB_VIDEO_CODEC_COPY) {
                target_codec = src_facts.codec;
            }
        }
    }
    // Compatible export normalizes non-AAC MP4 audio and non-allowlisted tracks
    // or non-compliant container metadata (e.g., QuickTime tmcd tracks, unclassified
    // mdir handlers, malformed/ambiguous iTunes atoms) through stream-copying
    // sidecar assembly instead of blind project remux.
    if (compatible_profile && owner == video_conversion_owner::project_remux) {
        if (target_container == LPB_VIDEO_CONTAINER_MP4) {
            isobmff_reader_observation audio_inventory{};
            isobmff_reader_diagnostic audio_diag{};
            if (!inspect_isobmff_reader(semantic_reader, true, audio_inventory, audio_diag) ||
                audio_inventory.other_audio_tracks ||
                !audio_inventory.auxiliary_video_tracks.empty() ||
                audio_inventory.quicktime) {
                owner = video_conversion_owner::minimal_libav_sidecar;
            }
        }
        if (owner == video_conversion_owner::project_remux) {
            target_video_observation target_obs{};
            target_video_diagnostic target_diag{};
            const bool target_compatible = observe_target_video(
                semantic_reader, target_container == LPB_VIDEO_CONTAINER_MP4, target_obs, target_diag);
            if (!target_compatible && target_diag.failure != target_video_failure::source_binding) {
                owner = video_conversion_owner::minimal_libav_sidecar;
            }
        }
    }
    bool mf_fallback = false;
    bool remux_fallback = false;
    bool hw_fallback_occurred = false;
    bool active_hardware_used = false;
    std::array<char, 128> last_hardware_failure{};
    const video_encoder_attempts encoder_attempts(context, prefer_hardware);
    mf_deployment_probe deployment{};
    isobmff_video_presentation_timeline fallback_source_timeline{};
    if (prefer_hardware && owner == video_conversion_owner::media_foundation_software &&
        target_codec == LPB_VIDEO_CODEC_H264) {
        uint32_t compiled_hw = 0U;
        uint32_t available_hw = 0U;
        if (encoder_attempts.uses_adapter_policy() ||
            (probe_video_sidecar_hardware(compiled_hw, available_hw) &&
            (available_hw & (LPB_VIDEO_HW_ENCODER_H264_NVENC | LPB_VIDEO_HW_ENCODER_H264_MF)) != 0U)) {
            owner = video_conversion_owner::minimal_libav_sidecar;
        }
    }
    if (owner == video_conversion_owner::media_foundation_software &&
        target_codec == LPB_VIDEO_CODEC_H264) {
        deployment = probe_software_video_encoder(context, target_codec);
        if (deployment.state != mf_deployment_state::available) {
            if (!deployment.permits_h264_fallback()) {
                char error[256]{};
                std::snprintf(error, sizeof(error), "BackendUnavailable: %s code=0x%08X; no fallback.",
                    deployment.reason, static_cast<unsigned>(deployment.error_code));
                set_error(context, error); return LPB_RESULT_INTERNAL_ERROR;
            }
            if (semantic_profile.classification != video_profile_class::ordinary_sdr ||
                strict_source_codec != LPB_VIDEO_CODEC_H264 || semantic_profile.bit_depth_luma != 8U ||
                semantic_profile.bit_depth_chroma != 8U) {
                set_error(context, "Unsupported: missing-MF fallback requires ordinary 8-bit AVC SDR; no output created.");
                return LPB_RESULT_INVALID_ARGUMENT;
            }
            owner = video_conversion_owner::minimal_libav_sidecar;
            mf_fallback = true;
        }
    }
    const auto set_sidecar_diagnostics = [&](const char* identity, const char* detail) noexcept {
        char reason[128]{};
        const bool adapter_fallback = active_hardware_used && last_hardware_failure[0] != '\0';
        const bool fallback_flag = mf_fallback || hw_fallback_occurred || adapter_fallback;
        const bool has_reason_prefix = fallback_flag || remux_fallback;
        const lpb_video_hardware_mode hw_mode = active_hardware_used
            ? LPB_VIDEO_HARDWARE_ACCELERATED
            : LPB_VIDEO_HARDWARE_SOFTWARE_FORCED;
        if (mf_fallback) {
            std::snprintf(reason, sizeof(reason), "%s controlled x264 route; %s",
                deployment.state == mf_deployment_state::component_missing ? "MFComponentMissing:" : "MFH264EncoderAbsent:",
                detail != nullptr ? detail : "");
        } else if (hw_fallback_occurred) {
            std::snprintf(reason, sizeof(reason), "%sHardwareFallback: CPU encoding; %s",
                remux_fallback ? "RemuxFallback+" : "",
                last_hardware_failure[0] != '\0' ? last_hardware_failure.data() : (detail != nullptr ? detail : ""));
        } else if (adapter_fallback) {
            std::snprintf(reason, sizeof(reason), "%sAdapterFallback: used next GPU; %s",
                remux_fallback ? "RemuxFallback+" : "", last_hardware_failure.data());
        } else if (remux_fallback) {
            std::snprintf(reason, sizeof(reason), "RemuxFallback: transcoded after remux failed; %s",
                detail != nullptr ? detail : "");
        }
        set_backend_diagnostics(out_diagnostics, LPB_VIDEO_BACKEND_MINIMAL_LIBAV,
            hw_mode, fallback_flag, identity, has_reason_prefix ? reason : detail);
    };

    // Only an explicit Copy request selects the project-owned stream remux.
    // An explicit codec request always requests a codec transform, even when
    // the selected codec happens to match the source codec.


    if (owner == video_conversion_owner::project_remux) {
        char identity[64]{};
        if (!remux_identity(semantic_profile, semantic_profile, identity, sizeof(identity))) {
            set_error(context, "Video remux failed closed: Native could not encode strict input/output profile diagnostics.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        set_backend_diagnostics(out_diagnostics, LPB_VIDEO_BACKEND_PROJECT_ISOBMFF_REMUX,
            LPB_VIDEO_HARDWARE_NOT_APPLICABLE, false, identity,
            "Project-owned remux selected; source sample-entry profile is retained.");
        if (out_encoder_used && encoder_buf_len > 0) {
            strncpy_s(out_encoder_used, encoder_buf_len, "ProjectIsoBmffStreamRemux", _TRUNCATE);
        }
        lpb_result remux_result = remux_video_file(context, input_video_path, output_video_path, target_container, out_preservation, out_complete_proof);
        if (remux_result == LPB_RESULT_OK || remux_result == LPB_RESULT_CANCELLED || !compatible_profile) {
            return remux_result;
        }
        // 兼容模式下快速零拷贝 Remux 失败（例如源视频存在非常规 ctts/hdlr/时间线偏移）时，
        // 自动平滑降级到 minimal-libav 转码管线重编码出规范视频，不直接拒收普通视频。
        remux_fallback = true;
        {
            char remux_err[192]{};
            if (context != nullptr) {
                std::scoped_lock lock(context->error_mutex);
                if (!context->last_error.empty()) {
                    strncpy_s(remux_err, sizeof(remux_err), context->last_error.c_str(), _TRUNCATE);
                }
            }
            char msg[384]{};
            std::snprintf(msg, sizeof(msg),
                "Compatible-mode zero-copy remux failed (result=%d: %s); falling back to minimal-libav transcode.",
                static_cast<int>(remux_result),
                remux_err[0] != '\0' ? remux_err : "unspecified remux failure");
            log_message(context, LPB_LOG_WARNING, msg);
        }
        owner = video_conversion_owner::minimal_libav_sidecar;
        if (target_codec == LPB_VIDEO_CODEC_COPY) {
            target_codec = strict_source_codec;
        }
        if (out_complete_proof != nullptr) {
            const uint32_t saved_size = out_complete_proof->struct_size;
            const uint32_t saved_ver = out_complete_proof->api_version;
            std::memset(out_complete_proof, 0, sizeof(*out_complete_proof));
            out_complete_proof->struct_size = saved_size;
            out_complete_proof->api_version = saved_ver;
        }
    }

    if (owner == video_conversion_owner::minimal_libav_sidecar) {
        // The strict preservation mapper supports ISO AAC sample entries, not
        // the QuickTime wave wrapper generated by libav's MOV muxer. Plan this
        // newly approved route as one x264 encode followed by our existing
        // validated owned MOV remux, as the MF path already does. No retry.
        const bool fallback_mov = mf_fallback && target_container == LPB_VIDEO_CONTAINER_MOV;
        const lpb_video_container sidecar_container = fallback_mov ? LPB_VIDEO_CONTAINER_MP4 : target_container;
        if (semantic_profile.bit_depth_luma != semantic_profile.bit_depth_chroma ||
            (semantic_profile.bit_depth_luma != 8U && semantic_profile.bit_depth_luma != 10U)) {
            set_error(context, "Unsupported: minimal-libav requires an exact supported 8-bit or 10-bit source depth; no output was created.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        // Repair must not silently downgrade HDR: keep the source profile or fail
        // validation. Explicit target conversion in compatible mode tone-maps
        // 10-bit BT.2020 HLG (18) or HDR10 PQ (16) to 8-bit SDR BT.709 for H.264.
        const bool hdr_to_sdr = !repair_orientation && compatible_profile && target_codec == LPB_VIDEO_CODEC_H264 &&
            semantic_profile.bit_depth_luma == 10U && semantic_profile.bit_depth_chroma == 10U &&
            semantic_profile.color_primaries == 9U &&
            (semantic_profile.transfer_characteristics == 18U || semantic_profile.transfer_characteristics == 16U) &&
            semantic_profile.matrix_coefficients == 9U;
        auto expected_profile = semantic_profile;
        if (hdr_to_sdr) {
            expected_profile.classification = video_profile_class::ordinary_sdr;
            expected_profile.bit_depth_luma = expected_profile.bit_depth_chroma = 8U;
            expected_profile.chroma_format = 1U;
            expected_profile.color_primaries = expected_profile.transfer_characteristics = expected_profile.matrix_coefficients = 1U;
            expected_profile.full_range = 0U;
            expected_profile.has_hdr_static_metadata = 0U;
            expected_profile.has_dolby_vision_rpu = 0U;
            log_message(context, LPB_LOG_INFO,
                semantic_profile.transfer_characteristics == 16U
                    ? "Compatible-mode H.264 target: tone-mapping 10-bit HDR10 PQ BT.2020 source video to 8-bit SDR BT.709."
                    : "Compatible-mode H.264 target: tone-mapping 10-bit HLG BT.2020 source video to 8-bit SDR BT.709.");
        } else if (semantic_profile.has_dolby_vision_rpu != 0) {
            expected_profile.has_dolby_vision_rpu = 0U;
            if (expected_profile.bit_depth_luma == 8U && expected_profile.bit_depth_chroma == 8U &&
                expected_profile.has_hdr_static_metadata == 0U &&
                expected_profile.transfer_characteristics != 14U && expected_profile.transfer_characteristics != 15U &&
                expected_profile.transfer_characteristics != 16U && expected_profile.transfer_characteristics != 17U &&
                expected_profile.transfer_characteristics != 18U) {
                expected_profile.classification = video_profile_class::ordinary_sdr;
            }
        }
        char selected_identity[64]{};
        if (!sidecar_identity('s', "?", "?", semantic_profile, nullptr,
                selected_identity, sizeof(selected_identity))) {
            set_error(context, "Video conversion failed closed: Native could not encode selected minimal-libav diagnostics.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        set_sidecar_diagnostics(selected_identity, mf_fallback ? "Selected; encoder not yet executed." :
            "minimal-libav selected from the Native preservation profile; no fallback.");
        if (mf_fallback) {
            VideoSidecarModule sidecar;
            if (!sidecar.load() || sidecar.info() == nullptr ||
                (sidecar.info()->capability_flags & LPB_VIDEO_SIDECAR_CAP_H264) == 0U) {
                set_error(context, "BackendUnavailable: controlled H264 fallback requires the exact packaged sidecar with H264 capability; no output created.");
                return LPB_RESULT_INTERNAL_ERROR;
            }
            std::vector<uint8_t> timeline_bytes;
            if (!read_all_bytes(semantic_reader, timeline_bytes) ||
                !inspect_isobmff_video_presentation_timeline(timeline_bytes, fallback_source_timeline) ||
                fallback_source_timeline.sample_count == 0U ||
                fallback_source_timeline.presentation_order.size() != fallback_source_timeline.sample_count) {
                set_error(context, "Unsupported: controlled H264 fallback requires one complete source presentation timeline; no output created.");
                return LPB_RESULT_INVALID_ARGUMENT;
            }
        }
        if (out_encoder_used && encoder_buf_len > 0U) {
            strncpy_s(out_encoder_used, encoder_buf_len,
                mf_fallback ? "minimal-libav/selected-encoder-unknown" : "minimal-libav/P7-R4-HEVC-v2", _TRUNCATE);
        }

        std::vector<uint8_t> source_bytes;
        bool has_mebx = false;
        std::vector<isobmff_mebx_track_facts> source_mebx_facts;
        if (!read_all_bytes(semantic_reader, source_bytes) ||
            (!compatible_profile && !inspect_isobmff_mebx_tracks(source_bytes, source_mebx_facts))) {
            set_error(context, "Preservation-critical source contains malformed, ambiguous, or unsupported MEBX track facts; no output was created.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }
        has_mebx = !source_mebx_facts.empty();
        if (hdr_to_sdr && !supports_isobmff_color_conversion_geometry(source_bytes)) {
            set_error(context, "Unsupported: HDR compatibility conversion cannot safely map this track display aperture; no output was created.");
            return LPB_RESULT_UNSUPPORTED;
        }

        windows_owned_output stage_a;
        windows_owned_output stage_b;
        windows_owned_output stage_c;
        windows_owned_output stage_audio;
        windows_owned_output apple_stage;
        bool stage_a_cleanup_attempted = false;
        bool stage_a_cleanup_confirmed = false;
        DWORD stage_a_cleanup_error = ERROR_SUCCESS;
        bool stage_a_identity_captured = false;
        lpb_file_identity stage_a_identity{};
        std::string stage_a_staging_path;
        std::string stage_a_owned_handle_path;
        auto abort_stage_a = [&]() noexcept {
            if (!stage_a_cleanup_attempted) {
                stage_a_identity_captured = stage_a.capture_cleanup_identity(
                    stage_a_identity, stage_a_staging_path, stage_a_owned_handle_path);
                stage_a_cleanup_attempted = true;
                stage_a_cleanup_confirmed = stage_a.abort_and_confirm();
                if (!stage_a_cleanup_confirmed) stage_a_cleanup_error = GetLastError();
            }
            return stage_a_cleanup_confirmed;
        };
        auto fail_sidecar = [&](lpb_result result, const char* message) noexcept {
            const bool apple_stage_cleaned = apple_stage.abort_and_confirm();
            const bool stage_a_cleaned = abort_stage_a();
            lpb_file_identity stage_b_identity{};
            std::string stage_b_staging_path;
            std::string stage_b_owned_handle_path;
            const bool stage_b_identity_captured = stage_b.capture_cleanup_identity(
                stage_b_identity, stage_b_staging_path, stage_b_owned_handle_path);
            const bool stage_c_cleaned = stage_c.abort_and_confirm();
            const bool stage_audio_cleaned = stage_audio.abort_and_confirm();
            const bool stage_b_cleaned = stage_b.abort_and_confirm();
            const DWORD stage_b_cleanup_error = stage_b_cleaned ? ERROR_SUCCESS : GetLastError();
            if (stage_a_cleaned && stage_b_cleaned && stage_c_cleaned && stage_audio_cleaned && apple_stage_cleaned) {
                // A nested operation (owned MOV remux) already supplied the
                // precise failure. Null means preserve it, not replace it with
                // set_error's generic "Unknown native error" fallback.
                if (message != nullptr) set_error(context, message);
                return result;
            }
            try {
                std::string cleanup_error = "[CleanupFailed] Original failure: ";
                if (message != nullptr) cleanup_error += message;
                else {
                    // Owned-output cleanup above does not mutate context error.
                    std::scoped_lock lock(context->error_mutex);
                    cleanup_error += context->last_error.empty() ? "Native operation failed." : context->last_error;
                }
                auto append_identity = [&](const char* label, bool captured,
                    const lpb_file_identity& identity, const std::string& staging_path,
                    const std::string& owned_handle_path, DWORD cleanup_error_code) {
                    cleanup_error += "; ";
                    cleanup_error += label;
                    cleanup_error += " Win32 error=";
                    cleanup_error += std::to_string(cleanup_error_code);
                    cleanup_error += ", originalStagingPath=";
                    cleanup_error += staging_path.empty() ? "<unavailable>" : staging_path;
                    if (captured) {
                        cleanup_error += ", ownedHandleIdentity.volumeSerial=";
                        cleanup_error += std::to_string(identity.volume_serial);
                        cleanup_error += ", ownedHandleIdentity.fileIndex=";
                        cleanup_error += std::to_string(identity.file_index);
                        cleanup_error += ", actualFinalPathFromOwnedHandle=";
                        cleanup_error += owned_handle_path.empty() ? "<unavailable>" : owned_handle_path;
                    } else {
                        cleanup_error += ", ownedHandleIdentity=<unavailable>";
                    }
                };
                append_identity("Stage A", stage_a_identity_captured, stage_a_identity,
                    stage_a_staging_path, stage_a_owned_handle_path,
                    stage_a_cleanup_confirmed ? ERROR_SUCCESS : stage_a_cleanup_error);
                append_identity("Stage B", stage_b_identity_captured, stage_b_identity,
                    stage_b_staging_path, stage_b_owned_handle_path, stage_b_cleanup_error);
                cleanup_error += "; identity and actual paths came from retained owned handles; staging pathnames were not re-resolved.";
                set_error(context, cleanup_error.c_str());
            } catch (...) {
                set_error(context, "[CleanupFailed] Native could not dispose of every exact owned staging object; held-handle identity capture was attempted.");
            }
            return LPB_RESULT_INTERNAL_ERROR;
        };

        const bool rotated = (target_codec != LPB_VIDEO_CODEC_COPY) && (src_facts.rotation_degrees != 0 || reflection);
        uint32_t frame_w = src_facts.width - (display_area_policy && !keep_stabilization_edges ? display_geometry.left + display_geometry.right : 0);
        uint32_t frame_h = src_facts.height - (display_area_policy && !keep_stabilization_edges ? display_geometry.top + display_geometry.bottom : 0);
        if (compatible_profile && target_codec != LPB_VIDEO_CODEC_COPY) {
            frame_w &= ~1U;
            frame_h &= ~1U;
        }
        const uint32_t expected_w = rotated && (src_facts.rotation_degrees == 90 || src_facts.rotation_degrees == 270) ? frame_h : frame_w;
        const uint32_t expected_h = rotated && (src_facts.rotation_degrees == 90 || src_facts.rotation_degrees == 270) ? frame_w : frame_h;
        const int32_t expected_rot = rotated ? 0 : src_facts.rotation_degrees;

        video_sidecar_bridge_result bridge{};
        lpb_video_item_facts stage_a_facts{};
        isobmff_video_profile stage_a_profile{};
        std::vector<uint8_t> stage_a_bytes;
        lpb::random_access_reader stage_a_reader{};
        char candidate_identity[64]{};
        uint64_t successful_adapter_luid = 0U;

        const size_t attempt_count = target_codec == LPB_VIDEO_CODEC_COPY ? 1U : encoder_attempts.count();
        if (target_codec != LPB_VIDEO_CODEC_COPY && encoder_attempts.uses_adapter_policy() && attempt_count == 1U)
            strncpy_s(last_hardware_failure.data(), last_hardware_failure.size(), "Preferred GPU unavailable.", _TRUNCATE);

        for (size_t attempt = 0; attempt < attempt_count; ++attempt) {
            const bool attempt_hardware = target_codec != LPB_VIDEO_CODEC_COPY && encoder_attempts.is_hardware(attempt);
            const auto* adapter = attempt_hardware ? encoder_attempts.adapter(attempt) : nullptr;
            const auto retry_if_hardware = [&](const char* failure_detail) noexcept -> bool {
                if (!attempt_hardware || attempt + 1U >= attempt_count) return false;
                if (!stage_a.abort_and_confirm()) return false;
                active_hardware_used = false;
                strncpy_s(last_hardware_failure.data(), last_hardware_failure.size(), failure_detail, _TRUNCATE);
                log_encoder_adapter(context, adapter, nullptr, failure_detail);
                return true;
            };

            if (!attempt_hardware && last_hardware_failure[0] != '\0')
                log_encoder_adapter(context, nullptr, nullptr, last_hardware_failure.data());

            if (!stage_a.create(p_out, L"lpb-video-sidecar-stage-a", L".tmp", true)) {
                return fail_sidecar(LPB_RESULT_INTERNAL_ERROR,
                    "Cannot create an owned staging object for the preservation-critical sidecar conversion.");
            }

            bridge = run_video_sidecar_transcode(
                context, semantic_reader, stage_a, sidecar_container, target_codec, crf,
                has_mebx,
                semantic_profile,
                compatible_profile, all_intra, all_intra, reflection, display_area_policy, keep_stabilization_edges,
                attempt_hardware, adapter);
            active_hardware_used = bridge.used_hardware;
            hw_fallback_occurred = bridge.hardware_fallback ||
                (!attempt_hardware && last_hardware_failure[0] != '\0');
            if (lpb_context_check_cancelled(context) == LPB_RESULT_CANCELLED || bridge.native_result == LPB_RESULT_CANCELLED) {
                return fail_sidecar(LPB_RESULT_CANCELLED,
                    bridge.native_result == LPB_RESULT_CANCELLED
                        ? bridge.reason.data()
                        : "Video sidecar conversion was cancelled before Native post-validation.");
            }
            if (bridge.native_result != LPB_RESULT_OK) {
                const auto& failed_sidecar = bridge.sidecar_result;
                const bool sidecar_missing = std::strncmp(bridge.reason.data(), "BackendUnavailable:",
                    sizeof("BackendUnavailable:") - 1U) == 0;
                if (!sidecar_missing && retry_if_hardware(bridge.reason.data())) {
                    continue;
                }
                char failure_identity[64]{};
                if (sidecar_identity('s', sidecar_missing ? "np" :
                        (failed_sidecar.library_version[0] == '\0' ? "?" : failed_sidecar.library_version),
                        failed_sidecar.encoder_name[0] == '\0' ? "na" : failed_sidecar.encoder_name,
                        semantic_profile, nullptr, failure_identity, sizeof(failure_identity))) {
                    set_sidecar_diagnostics(failure_identity, mf_fallback ? "Selected attempt failed; no retry." :
                        "minimal-libav selected from the Native preservation profile; no fallback.");
                }
                return fail_sidecar(bridge.native_result, bridge.reason.data());
            }

            const auto& sidecar_facts_try = bridge.sidecar_result;
            if (!sidecar_identity('c', sidecar_facts_try.library_version, sidecar_facts_try.encoder_name,
                    semantic_profile, nullptr, candidate_identity, sizeof(candidate_identity))) {
                return fail_sidecar(LPB_RESULT_INTERNAL_ERROR,
                    "Native could not encode bounded minimal-libav candidate diagnostics.");
            }
            set_sidecar_diagnostics(candidate_identity, mf_fallback ? "Stage A candidate; no retry." :
                "minimal-libav Stage A candidate; no fallback.");

            stage_a_facts = {};
            stage_a_facts.struct_size = sizeof(stage_a_facts);
            stage_a_reader = stage_a.reader();
            stage_a_profile = {};
            video_profile_failure stage_a_profile_failure{};
            video_profile_diagnostic stage_a_profile_diagnostic{};
            uint64_t stage_a_size = 0U;
            const bool stage_a_ready = stage_a.ready_to_consume() &&
                stage_a.size(stage_a_size) && stage_a_size > 0U;
            const lpb_result stage_a_probe_result = stage_a_ready
                ? probe_video_reader(context, stage_a_reader, &stage_a_facts)
                : LPB_RESULT_INTERNAL_ERROR;
            const bool stage_a_profile_inspected = stage_a_ready &&
                stage_a_probe_result == LPB_RESULT_OK &&
                inspect_isobmff_video_profile(stage_a_reader, stage_a_profile, stage_a_profile_failure,
                    &stage_a_profile_diagnostic);
            if (!stage_a_ready || stage_a_probe_result != LPB_RESULT_OK) {
                if (bridge.used_hardware && retry_if_hardware("Stage A container/probe validation failed")) continue;
                return fail_sidecar(LPB_RESULT_INTERNAL_ERROR,
                    "Minimal-libav Stage A failed Native pre-publication container/profile validation.");
            }
            if (!stage_a_profile_inspected) {
                if (bridge.used_hardware && retry_if_hardware("Stage A profile inspection failed")) continue;
                if (target_codec == LPB_VIDEO_CODEC_H264 &&
                    semantic_profile.classification == video_profile_class::preservation_critical) {
                    return fail_sidecar(LPB_RESULT_INVALID_ARGUMENT,
                        "Unsupported: Native cannot verify that minimal-libav H.264 output preserves the required HDR profile; no Media Foundation retry.");
                }
                char message[256]{};
                std::snprintf(message, sizeof(message),
                    "OutputValidation: minimal-libav Stage A profile rejected (failure=%u, diagnostic=%u); no fallback.",
                    static_cast<unsigned>(stage_a_profile_failure), static_cast<unsigned>(stage_a_profile_diagnostic));
                return fail_sidecar(LPB_RESULT_INTERNAL_ERROR, message);
            }

            if (!sidecar_identity('c', sidecar_facts_try.library_version, sidecar_facts_try.encoder_name,
                    semantic_profile, &stage_a_profile, candidate_identity, sizeof(candidate_identity))) {
                return fail_sidecar(LPB_RESULT_INTERNAL_ERROR,
                    "Native could not encode bounded minimal-libav Stage A profile diagnostics.");
            }
            set_sidecar_diagnostics(candidate_identity, mf_fallback ? "Stage A profile inspected; no retry." :
                "minimal-libav Stage A profile inspected; no fallback.");

            const uint32_t stage_a_profile_depth = std::min<uint32_t>(
                stage_a_profile.bit_depth_luma, stage_a_profile.bit_depth_chroma);
            const int32_t stage_a_expected_range = stage_a_profile.full_range != 0U ? 2 : 1;
            stage_a_bytes.clear();
            if (!read_all_bytes(stage_a_reader, stage_a_bytes)) {
                return fail_sidecar(LPB_RESULT_INTERNAL_ERROR,
                    "Minimal-libav Stage A could not be re-read.");
            }
            if (mf_fallback) {
                isobmff_video_presentation_timeline timeline{};
                uint32_t failed_frame = 0U;
                if (!inspect_isobmff_video_presentation_timeline(stage_a_bytes, timeline) ||
                    !presentation_timing_within_source_frame_intervals(fallback_source_timeline, timeline, failed_frame)) {
                    if (bridge.used_hardware && retry_if_hardware("Stage A presentation timing mismatch")) continue;
                    return fail_sidecar(LPB_RESULT_INTERNAL_ERROR,
                        "OutputValidation: controlled H264 Stage A failed exact source-frame interval timing; no retry.");
                }
            }
            const bool compatible_sdr_output = compatible_profile &&
                expected_profile.classification == video_profile_class::ordinary_sdr &&
                stage_a_profile.classification == video_profile_class::ordinary_sdr &&
                stage_a_profile.bit_depth_luma == 8U && stage_a_profile.bit_depth_chroma == 8U;
            const bool color_profile_ok = compatible_sdr_output ||
                (stage_a_profile.color_primaries == expected_profile.color_primaries &&
                 stage_a_profile.transfer_characteristics == expected_profile.transfer_characteristics &&
                 stage_a_profile.matrix_coefficients == expected_profile.matrix_coefficients &&
                 stage_a_profile.full_range_known != 0U && expected_profile.full_range_known != 0U &&
                 stage_a_profile.full_range == expected_profile.full_range &&
                 sidecar_facts_try.color_range == stage_a_expected_range &&
                 sidecar_facts_try.color_primaries == stage_a_profile.color_primaries &&
                 sidecar_facts_try.color_transfer == stage_a_profile.transfer_characteristics &&
                 sidecar_facts_try.color_matrix == stage_a_profile.matrix_coefficients);
            const bool stage_a_profile_valid =
                stage_a_facts.container == sidecar_container &&
                (target_codec == LPB_VIDEO_CODEC_COPY ? (stage_a_facts.codec == src_facts.codec) : (stage_a_facts.codec == target_codec)) &&
                stage_a_facts.width == sidecar_facts_try.output_width && stage_a_facts.height == sidecar_facts_try.output_height &&
                stage_a_facts.width == expected_w && stage_a_facts.height == expected_h &&
                stage_a_facts.rotation_degrees == expected_rot &&
                (compatible_profile || stage_a_facts.has_audio == src_facts.has_audio) &&
                stage_a_profile.classification == expected_profile.classification &&
                stage_a_profile.bit_depth_luma == expected_profile.bit_depth_luma &&
                stage_a_profile.bit_depth_chroma == expected_profile.bit_depth_chroma &&
                stage_a_profile.chroma_format == expected_profile.chroma_format &&
                sidecar_facts_try.output_pixel_depth == stage_a_profile_depth &&
                color_profile_ok &&
                sidecar_facts_try.output_bytes == stage_a_size && sidecar_facts_try.video_frames > 0U &&
                (src_facts.has_audio == 0 || sidecar_facts_try.audio_packets > 0U || compatible_profile);
            if (!stage_a_profile_valid) {
                if (bridge.used_hardware && retry_if_hardware("Stage A output profile validation failed")) continue;
                if (target_codec == LPB_VIDEO_CODEC_H264) {
                    return fail_sidecar(LPB_RESULT_INVALID_ARGUMENT,
                        "Unsupported: minimal-libav H.264 output did not preserve the required HDR codec, depth, CICP/range, audio, or orientation facts; no Media Foundation retry.");
                }
                return fail_sidecar(LPB_RESULT_INTERNAL_ERROR,
                    "Minimal-libav Stage A did not preserve the requested codec, container, depth, CICP/range, audio, or orientation facts.");
            }
            if (all_intra && !bridge.stream_copied) {
                isobmff_reader_observation stage_a_sync_obs{};
                isobmff_reader_diagnostic stage_a_sync_diag{};
                if (!inspect_isobmff_reader(stage_a_reader, true, stage_a_sync_obs, stage_a_sync_diag) ||
                    !lpb::media::all_video_samples_sync(stage_a_sync_obs.moov_bytes)) {
                    if (bridge.used_hardware && retry_if_hardware("Stage A all-intra sync sample validation failed")) continue;
                    return fail_sidecar(LPB_RESULT_INTERNAL_ERROR,
                        "Stage A all-intra output failed sync-sample validation.");
                }
            }
            if (bridge.used_hardware && compatible_profile && !bridge.stream_copied) {
                isobmff_video_presentation_timeline src_tl{}, out_tl{};
                uint32_t bad_frame = 0U;
                if (!inspect_isobmff_video_presentation_timeline(source_bytes, src_tl) ||
                    !inspect_isobmff_video_presentation_timeline(stage_a_bytes, out_tl) ||
                    !presentation_timing_within_source_frame_intervals(src_tl, out_tl, bad_frame)) {
                    if (retry_if_hardware("Stage A compatible-mode presentation timing mismatch")) continue;
                    return fail_sidecar(LPB_RESULT_INTERNAL_ERROR,
                        "Stage A compatible-mode presentation timing validation failed.");
                }
            }
            if (bridge.used_hardware && adapter != nullptr) {
                successful_adapter_luid = adapter->luid;
                log_encoder_adapter(context, adapter, bridge.sidecar_result.encoder_name, nullptr);
            }
            break;
        }
        const auto& sidecar_facts = bridge.sidecar_result;

        windows_owned_output* publish_stage = &stage_a;
        lpb::random_access_reader final_staged_reader = stage_a_reader;
        if (src_facts.has_audio != 0 && stage_a_facts.has_audio == 0 &&
            sidecar_container == LPB_VIDEO_CONTAINER_MP4) {
            mf_runtime_guard mf_guard;
            if (!mf_guard.start(context)) {
                return fail_sidecar(LPB_RESULT_INTERNAL_ERROR, "Failed to initialize Media Foundation for PCM to AAC audio conversion.");
            }
            UINT32 audio_rate = 0U;
            UINT32 audio_channels = 0U;
            mf_owned_ptr<IMFMediaType> verified_pcm_type;
            std::vector<mf_retained_audio_sample> decoded_audio;
            // MF's FIRST_AUDIO_STREAM can resolve to a different same-codec
            // track. Decode an isolated movie selected by Native identity.
            std::vector<uint8_t> isolated_primary;
            windows_owned_output primary_audio_source;
            if(!extract_isobmff_audio_track(source_bytes,0U,isolated_primary)||
                !primary_audio_source.create(p_out,L"lpb-main-audio-source",L".mov",true)||
                !primary_audio_source.write_all(isolated_primary)||!primary_audio_source.ready_to_consume())
                return fail_sidecar(LPB_RESULT_INTERNAL_ERROR,"Cannot isolate the primary audio identity before decoding.");
            lpb_result audio_res = read_software_pcm_audio(
                context, primary_audio_source.path(), audio_rate, audio_channels, verified_pcm_type, decoded_audio);
            if(!primary_audio_source.abort_and_confirm())
                return fail_sidecar(LPB_RESULT_INTERNAL_ERROR,"Cannot retire primary audio source staging.");
            if (audio_res != LPB_RESULT_OK) {
                return fail_sidecar(audio_res, "Failed to decode PCM audio from source for AAC transcode.");
            }
            if (decoded_audio.empty()) return fail_sidecar(LPB_RESULT_INTERNAL_ERROR,"PCM decoder returned no source audio samples.");
            if (!stage_audio.create(p_out,L"lpb-aac-audio",L".mp4"))
                return fail_sidecar(LPB_RESULT_INTERNAL_ERROR,"Cannot create owned AAC audio staging.");
            const lpb_result mux_res=mux_retained_software_samples(context,stage_audio.path(),nullptr,true,
                verified_pcm_type.get(),audio_rate,audio_channels,{},decoded_audio);
            if(mux_res!=LPB_RESULT_OK||!stage_audio.ready_to_consume())
                return fail_sidecar(mux_res!=LPB_RESULT_OK?mux_res:LPB_RESULT_INTERNAL_ERROR,nullptr);
            std::vector<uint8_t> aac_bytes,combined;
            if(!read_all_bytes(stage_audio.reader(),aac_bytes)||
                !combine_isobmff_video_audio(bridge.stream_copied?std::span<const uint8_t>(source_bytes):std::span<const uint8_t>(stage_a_bytes),aac_bytes,combined))
                return fail_sidecar(LPB_RESULT_UNSUPPORTED,"Cannot bind encoded AAC to the unchanged source video schedule.");
            if(!stage_b.create(p_out,L"lpb-video-aac",L".mp4",true)||!stage_b.write_all(combined)||!stage_b.ready_to_consume())
                return fail_sidecar(LPB_RESULT_INTERNAL_ERROR,"Cannot stage video plus encoded AAC.");
            if(!stage_audio.abort_and_confirm())return fail_sidecar(LPB_RESULT_INTERNAL_ERROR,"Cannot retire AAC audio staging.");
            publish_stage=&stage_b;final_staged_reader=stage_b.reader();
        }

        const bool retire_aperture = display_area_policy && !bridge.stream_copied;
        if (!repair_orientation)
        {
            std::vector<uint8_t> staged_for_meta;
            if (!read_all_bytes(final_staged_reader, staged_for_meta)) {
                return fail_sidecar(LPB_RESULT_INTERNAL_ERROR, "Cannot read staged bytes for metadata transplant.");
            }
            std::vector<isobmff_mebx_track_facts> transplanted_facts;
            std::vector<uint8_t> metadata_seed;
            bool mebx_ok = true;
            if (has_mebx) {
                if (!transplant_isobmff_mebx_tracks(source_bytes, staged_for_meta, metadata_seed, transplanted_facts) ||
                    transplanted_facts.size() != source_mebx_facts.size()) {
                    mebx_ok = false;
                    if (!compatible_profile) {
                        return fail_sidecar(LPB_RESULT_INTERNAL_ERROR,
                            "Native could not safely transplant and validate the source MEBX track into Stage B.");
                    }
                }
            }
            std::vector<uint8_t> stage_meta_bytes;
            bool static_metadata_changed = false;
            const char* meta_diag_err = nullptr;
            const bool meta_seed_valid = (has_mebx && mebx_ok && !metadata_seed.empty());
            const bool meta_preserved = preserve_isobmff_static_metadata(source_bytes,
                    meta_seed_valid ? std::span<const uint8_t>(metadata_seed) : std::span<const uint8_t>(staged_for_meta),
                    stage_meta_bytes, static_metadata_changed, &meta_diag_err, retire_aperture,
                    hdr_to_sdr, compatible_profile);
            if (!meta_preserved && !compatible_profile) {
                char meta_msg[256]{};
                std::snprintf(meta_msg, sizeof(meta_msg),
                    "Native could not safely preserve the source movie/video static metadata and aperture boxes (%s).",
                    meta_diag_err ? meta_diag_err : "unknown");
                return fail_sidecar(LPB_RESULT_INTERNAL_ERROR, meta_msg);
            }
            if (mebx_ok && (meta_seed_valid || (meta_preserved && static_metadata_changed))) {
                windows_owned_output* meta_stage = (publish_stage == &stage_b) ? &stage_c : &stage_b;
                if (!meta_stage->create(p_out, L"lpb-video-sidecar-stage-b", L".tmp", true) ||
                    !meta_stage->write_all(meta_seed_valid && !static_metadata_changed ? metadata_seed : stage_meta_bytes) || !meta_stage->ready_to_consume()) {
                    return fail_sidecar(LPB_RESULT_INTERNAL_ERROR,
                        "Native could not materialize its metadata-preserving Stage B output.");
                }
                std::vector<uint8_t> stage_readback;
                if (!read_all_bytes(meta_stage->reader(), stage_readback) ||
                    !validate_isobmff_static_metadata(source_bytes, stage_readback, retire_aperture, hdr_to_sdr, compatible_profile) ||
                    (meta_seed_valid && !validate_isobmff_mebx_transplants(source_bytes, stage_readback, transplanted_facts))) {
                    if (!compatible_profile) {
                        return fail_sidecar(LPB_RESULT_INTERNAL_ERROR,
                            "Native Stage B readback did not match the exact source static metadata.");
                    }
                } else {
                    publish_stage = meta_stage;
                    final_staged_reader = publish_stage->reader();
                }
            }
        }

        if (compatible_profile && bridge.stream_copied) {
            std::vector<uint8_t> current, with_geometry;
            bool geometry_changed = false;
            if (!read_all_bytes(final_staged_reader, current) ||
                !preserve_isobmff_copy_display_geometry(source_bytes, current, with_geometry, geometry_changed)) {
                return fail_sidecar(LPB_RESULT_INTERNAL_ERROR,
                    "Cannot preserve the copied video's validated display aperture/aspect ratio.");
            }
            std::vector<uint8_t> timed;
            bool timing_changed=false;
            const char* timing_failure=nullptr;
            if (!preserve_isobmff_copy_timing(source_bytes,with_geometry,timed,timing_changed,&timing_failure)) {
                const std::string reason="Copied video timeline cannot be safely mapped: "+std::string(timing_failure?timing_failure:"unknown");
                return fail_sidecar(LPB_RESULT_UNSUPPORTED,reason.c_str());
            }
            with_geometry.swap(timed);geometry_changed=geometry_changed||timing_changed;
            if (geometry_changed) {
                // Geometry/timing bytes have been fully read above. Stage C
                // may already own the retained metadata candidate; retire that
                // exact object before reusing its slot, never its pathname.
                if(!stage_c.path().empty()&&!stage_c.abort_and_confirm())
                    return fail_sidecar(LPB_RESULT_INTERNAL_ERROR,"Cannot retire prior copied-video display staging.");
                if (!stage_c.create(p_out, L"lpb-video-display-stage", L".tmp", true) ||
                    !stage_c.write_all(with_geometry) || !stage_c.ready_to_consume())
                    return fail_sidecar(LPB_RESULT_INTERNAL_ERROR, "Cannot stage the copied video display geometry.");
                publish_stage = &stage_c;
                final_staged_reader = stage_c.reader();
            }
        }

        bool sibling_audio_transcoded = false;
        if (compatible_profile && !repair_orientation) {
            std::vector<uint8_t> current, retained;
            if (read_all_bytes(final_staged_reader, current) &&
                preserve_isobmff_additional_tracks(source_bytes, current, retained, bridge.stream_copied?0U:static_cast<uint32_t>(src_facts.rotation_degrees))) {
            if (sidecar_container == LPB_VIDEO_CONTAINER_MP4) {
                std::vector<uint32_t> ids;
                if (!isobmff_audio_tracks_requiring_aac(retained, ids))
                    return fail_sidecar(LPB_RESULT_INTERNAL_ERROR, "Cannot inventory final audio codec requirements.");
                if (!ids.empty()) {
                    mf_runtime_guard guard;
                    if (!guard.start(context)) return fail_sidecar(LPB_RESULT_INTERNAL_ERROR, "Cannot initialize per-track AAC encoding.");
                    for (const auto id : ids) {
                        const auto cancelled = lpb_context_check_cancelled(context);
                        if (cancelled != LPB_RESULT_OK) return fail_sidecar(cancelled, "Cancelled before additional audio encoding.");
                        std::vector<uint8_t> isolated, encoded, replaced;
                        windows_owned_output isolated_audio, encoded_audio;
                        if (!extract_isobmff_audio_track(source_bytes, id, isolated) ||
                            !isolated_audio.create(p_out,L"lpb-audio-source",L".mov",true) ||
                            !isolated_audio.write_all(isolated) || !isolated_audio.ready_to_consume())
                            return fail_sidecar(LPB_RESULT_INTERNAL_ERROR,"Cannot isolate the identity-bound source audio track.");
                        UINT32 rate=0U,channels=0U;
                        mf_owned_ptr<IMFMediaType> pcm;
                        std::vector<mf_retained_audio_sample> samples;
                        const auto decoded=read_software_pcm_audio(context,isolated_audio.path(),rate,channels,pcm,samples);
                        if(decoded!=LPB_RESULT_OK||samples.empty())
                            return fail_sidecar(decoded!=LPB_RESULT_OK?decoded:LPB_RESULT_INTERNAL_ERROR,"Additional source audio could not be decoded without dropping it.");
                        if(!encoded_audio.create(p_out,L"lpb-audio-aac",L".mp4"))
                            return fail_sidecar(LPB_RESULT_INTERNAL_ERROR,"Cannot create additional AAC staging.");
                        const auto muxed=mux_retained_software_samples(context,encoded_audio.path(),nullptr,true,pcm.get(),rate,channels,{},samples);
                        if(muxed!=LPB_RESULT_OK||!encoded_audio.ready_to_consume()||!read_all_bytes(encoded_audio.reader(),encoded)||
                            !replace_isobmff_audio_track(retained,id,encoded,replaced))
                            return fail_sidecar(muxed!=LPB_RESULT_OK?muxed:LPB_RESULT_INTERNAL_ERROR,"Additional AAC track could not be bound to its source identity.");
                        if(!isolated_audio.abort_and_confirm()||!encoded_audio.abort_and_confirm())
                            return fail_sidecar(LPB_RESULT_INTERNAL_ERROR,"Cannot retire additional audio staging.");
                        retained.swap(replaced);sibling_audio_transcoded=true;
                    }
                }
            }
            if (!stage_c.path().empty()) {
                if (!stage_c.abort_and_confirm()) return fail_sidecar(LPB_RESULT_INTERNAL_ERROR, "Cannot retire previous display staging.");
            }
            if (!stage_c.create(p_out,L"lpb-retained-tracks",L".tmp",true) ||
                !stage_c.write_all(retained) || !stage_c.ready_to_consume())
                return fail_sidecar(LPB_RESULT_INTERNAL_ERROR,"Cannot stage retained Neutral tracks.");
            publish_stage=&stage_c;final_staged_reader=stage_c.reader();
            }
        }

        if(retire_aperture) {
            std::vector<uint8_t> current,cleared;
            video_display_geometry final_geometry;
            if(!read_all_bytes(final_staged_reader,current)||!remove_isobmff_clean_aperture(current,cleared)||
                !inspect_video_display_geometry(cleared,final_geometry)||final_geometry.has_aperture)
                return fail_sidecar(LPB_RESULT_UNSUPPORTED,"DisplayGeometry: cannot safely retire the old aperture after pixel preparation.");
            if(cleared!=current) {
                windows_owned_output* display_stage=publish_stage==&stage_b?&stage_c:&stage_b;
                if(!display_stage->path().empty()&&!display_stage->abort_and_confirm())
                    return fail_sidecar(LPB_RESULT_INTERNAL_ERROR,"Cannot retire previous aperture staging.");
                if(!display_stage->create(p_out,L"lpb-display-area",L".tmp",true)||
                    !display_stage->write_all(cleared)||!display_stage->ready_to_consume())
                    return fail_sidecar(LPB_RESULT_INTERNAL_ERROR,"Cannot stage the prepared display area.");
                publish_stage=display_stage;final_staged_reader=display_stage->reader();
            }
        }

        if (sidecar_container == LPB_VIDEO_CONTAINER_MP4 && !repair_orientation) {
            std::vector<uint8_t> ts_current, ts_normalized;
            bool ts_changed = false;
            if (read_all_bytes(final_staged_reader, ts_current) &&
                normalize_isobmff_mp4_video_timescale(ts_current, ts_normalized, ts_changed, 90000U) &&
                ts_changed) {
                windows_owned_output* ts_stage = (publish_stage == &stage_b) ? &stage_c : &stage_b;
                if (!ts_stage->path().empty() && !ts_stage->abort_and_confirm()) {
                    return fail_sidecar(LPB_RESULT_INTERNAL_ERROR, "Cannot retire previous timescale staging.");
                }
                if (!ts_stage->create(p_out, L"lpb-video-timescale", L".tmp", true) ||
                    !ts_stage->write_all(ts_normalized) || !ts_stage->ready_to_consume()) {
                    return fail_sidecar(LPB_RESULT_INTERNAL_ERROR, "Cannot stage 90kHz-normalized MP4 video.");
                }
                publish_stage = ts_stage;
                final_staged_reader = ts_stage->reader();
            }
        }

        lpb_video_item_facts output_facts{};
        output_facts.struct_size = sizeof(output_facts);
        isobmff_video_profile output_profile{};
        video_profile_failure output_profile_failure{};
        uint64_t output_size = 0U;
        const bool final_output_valid = publish_stage->ready_to_consume() &&
            publish_stage->size(output_size) && output_size > 0U &&
            probe_video_reader(context, final_staged_reader, &output_facts) == LPB_RESULT_OK &&
            inspect_isobmff_video_profile(final_staged_reader, output_profile, output_profile_failure);
        if (!final_output_valid) {
            return fail_sidecar(LPB_RESULT_INTERNAL_ERROR,
                "Native Stage B output failed structural/profile post-validation before publication.");
        }

        if (!sidecar_identity('c', sidecar_facts.library_version, sidecar_facts.encoder_name,
                semantic_profile, &output_profile, candidate_identity, sizeof(candidate_identity))) {
            return fail_sidecar(LPB_RESULT_INTERNAL_ERROR,
                "Native could not encode bounded final Stage B profile diagnostics.");
        }
        set_sidecar_diagnostics(candidate_identity, mf_fallback ? "Final staged profile inspected; no retry." :
            "minimal-libav Native Stage B profile inspected; no fallback.");

        const lpb_video_codec effective_target_codec = target_codec == LPB_VIDEO_CODEC_COPY ? src_facts.codec : target_codec;
        const bool expected_sample_entry = effective_target_codec == LPB_VIDEO_CODEC_HEVC
            ? output_profile.codec_fourcc == make_fourcc('h', 'v', 'c', '1') ||
                output_profile.codec_fourcc == make_fourcc('h', 'e', 'v', '1')
            : output_profile.codec_fourcc == make_fourcc('a', 'v', 'c', '1') ||
                output_profile.codec_fourcc == make_fourcc('a', 'v', 'c', '3');
        const uint32_t output_profile_depth = std::min<uint32_t>(
            output_profile.bit_depth_luma, output_profile.bit_depth_chroma);
        const int32_t expected_range = output_profile.full_range != 0U ? 2 : 1;
        const bool stage_b_compatible_sdr = compatible_profile &&
            expected_profile.classification == video_profile_class::ordinary_sdr &&
            output_profile.classification == video_profile_class::ordinary_sdr &&
            output_profile.bit_depth_luma == 8U && output_profile.bit_depth_chroma == 8U;
        const bool stage_b_color_ok = stage_b_compatible_sdr ||
            (output_profile.color_primaries == expected_profile.color_primaries &&
             output_profile.transfer_characteristics == expected_profile.transfer_characteristics &&
             (output_profile.matrix_coefficients == expected_profile.matrix_coefficients ||
              (compatible_profile && ((output_profile.matrix_coefficients == 5 && expected_profile.matrix_coefficients == 6) ||
                                      (output_profile.matrix_coefficients == 6 && expected_profile.matrix_coefficients == 5)))) &&
             output_profile.full_range_known != 0U && expected_profile.full_range_known != 0U &&
             output_profile.full_range == expected_profile.full_range &&
             sidecar_facts.color_range == expected_range &&
             sidecar_facts.color_primaries == output_profile.color_primaries &&
             sidecar_facts.color_transfer == output_profile.transfer_characteristics &&
             (sidecar_facts.color_matrix == output_profile.matrix_coefficients ||
              (compatible_profile && ((sidecar_facts.color_matrix == 5 && output_profile.matrix_coefficients == 6) ||
                                      (sidecar_facts.color_matrix == 6 && output_profile.matrix_coefficients == 5)))));
        const bool preserved_profile =
            output_facts.container == sidecar_container && output_facts.codec == effective_target_codec &&
            output_facts.width == sidecar_facts.output_width && output_facts.height == sidecar_facts.output_height &&
            output_facts.width == expected_w && output_facts.height == expected_h &&
            output_facts.rotation_degrees == expected_rot &&
            output_facts.has_audio == src_facts.has_audio &&
            expected_sample_entry &&
            output_profile.classification == expected_profile.classification &&
            output_profile.bit_depth_luma == expected_profile.bit_depth_luma &&
            output_profile.bit_depth_chroma == expected_profile.bit_depth_chroma &&
            output_profile.chroma_format == expected_profile.chroma_format &&
            sidecar_facts.output_pixel_depth == output_profile_depth &&
            stage_b_color_ok &&
            sidecar_facts.video_frames > 0U &&
            (src_facts.has_audio == 0 || output_facts.has_audio != 0);
        if (!preserved_profile) {
            return fail_sidecar(LPB_RESULT_INTERNAL_ERROR,
                "Minimal-libav output did not preserve the requested codec, container, depth, CICP/range, audio, or orientation facts.");
        }

        char validated_identity[64]{};
        if (!sidecar_identity('v', sidecar_facts.library_version, sidecar_facts.encoder_name,
                semantic_profile, &output_profile, validated_identity, sizeof(validated_identity))) {
            return fail_sidecar(LPB_RESULT_INTERNAL_ERROR,
                "Native could not encode bounded validated minimal-libav diagnostics.");
        }
        char backend_encoder[64]{};
        const int encoder_written = std::snprintf(backend_encoder, sizeof(backend_encoder),
            mf_fallback ? "minimal-libav/%s" : "minimal-libav/P7-R4-HEVC-v2/%s", sidecar_facts.encoder_name);
        if (encoder_written < 0 || static_cast<size_t>(encoder_written) >= sizeof(backend_encoder)) {
            return fail_sidecar(LPB_RESULT_INTERNAL_ERROR,
                "Native could not encode the minimal-libav encoder identity.");
        }

        if (publish_stage != &stage_a && !abort_stage_a()) {
            return fail_sidecar(LPB_RESULT_INTERNAL_ERROR,
                "Native could not confirm disposal of Stage A before Stage B publication.");
        }
        if (publish_stage != &stage_b && !stage_b.path().empty() && !stage_b.abort_and_confirm())
            return fail_sidecar(LPB_RESULT_INTERNAL_ERROR, "Cannot dispose of intermediate staging before publication.");
        if (publish_stage != &stage_c && !stage_c.path().empty() && !stage_c.abort_and_confirm())
            return fail_sidecar(LPB_RESULT_INTERNAL_ERROR, "Cannot dispose of intermediate staging before publication.");
        const lpb_result cancellation = lpb_context_check_cancelled(context);
        if (cancellation != LPB_RESULT_OK) return fail_sidecar(cancellation,
            "[Cancelled] Video transcode was cancelled before publication.");
        std::vector<uint8_t> metadata_readback;
        if (!read_all_bytes(publish_stage->reader(), metadata_readback)) {
            return fail_sidecar(LPB_RESULT_INTERNAL_ERROR,
                "Native could not read back staged video bytes for validation.");
        }
        if (!record_static_preservation(source_bytes, metadata_readback, out_preservation, {}, {},
                target_codec == LPB_VIDEO_CODEC_COPY, retire_aperture, hdr_to_sdr, compatible_profile)) {
            if (!compatible_profile) {
                return fail_sidecar(LPB_RESULT_INTERNAL_ERROR,
                    "OutputValidation: protected sidecar metadata inventory differs from the source.");
            }
            if (out_preservation != nullptr) {
                out_preservation->status = 0U;
            }
        }
        if (mf_fallback) {
            isobmff_video_presentation_timeline timeline{};
            uint32_t failed_frame = 0U;
            if (!inspect_isobmff_video_presentation_timeline(metadata_readback, timeline) ||
                !presentation_timing_within_source_frame_intervals(fallback_source_timeline, timeline, failed_frame))
                return fail_sidecar(LPB_RESULT_INTERNAL_ERROR,
                    "OutputValidation: controlled H264 final staging failed exact source-frame interval timing; no retry.");
        }
        if (compatible_profile && !bridge.stream_copied) {
            isobmff_video_presentation_timeline source_timeline{}, final_timeline{};
            uint32_t failed_frame = 0U;
            if (!inspect_isobmff_video_presentation_timeline(source_bytes, source_timeline) ||
                !inspect_isobmff_video_presentation_timeline(metadata_readback, final_timeline) ||
                !presentation_timing_within_source_frame_intervals(source_timeline, final_timeline, failed_frame)) {
                char message[256]{};
                std::snprintf(message, sizeof(message),
                    "OutputValidation: compatible transcode changed visible sample correspondence or presentation intervals (source=%u, output=%u, frame=%u).",
                    source_timeline.visible_sample_count, final_timeline.visible_sample_count, failed_frame);
                return fail_sidecar(LPB_RESULT_INTERNAL_ERROR, message);
            }
        }
        if (repair_orientation && repair_source.pairing_identifier[0] != 0) {
            std::vector<uint8_t> restored;
            if (lpb::target::apple_movie(context, metadata_readback,
                repair_source.timing.cover_timestamp_us, repair_source.pairing_identifier, restored) != LPB_RESULT_OK)
                return fail_sidecar(LPB_RESULT_INVALID_ARGUMENT, nullptr);
            if (!apple_stage.create(p_out, L"lpb-repair-apple", L".mov", true) ||
                !apple_stage.write_all(restored) || !apple_stage.ready_to_consume())
                return fail_sidecar(LPB_RESULT_INTERNAL_ERROR, "Cannot stage repaired Apple metadata.");
            lpb_source_media_facts verified{};
            verified.struct_size = sizeof(verified);
            const auto stage_path = path_to_utf8(apple_stage.path());
            const auto inspected_result = inspect_source(context, stage_path.c_str(), nullptr, &verified, nullptr, true);
            if (inspected_result != LPB_RESULT_OK)
                return fail_sidecar(inspected_result, nullptr);
            if (std::strcmp(verified.pairing_identifier, repair_source.pairing_identifier) != 0 ||
                verified.timing.cover_timestamp_us != repair_source.timing.cover_timestamp_us) {
                char reason[384]{};
                std::snprintf(reason, sizeof(reason), "Repaired Apple metadata differs: CID=%s/%s; cover=%lld/%lld.",
                    verified.pairing_identifier, repair_source.pairing_identifier,
                    static_cast<long long>(verified.timing.cover_timestamp_us),
                    static_cast<long long>(repair_source.timing.cover_timestamp_us));
                return fail_sidecar(LPB_RESULT_INVALID_ARGUMENT, reason);
            }
            if (!publish_stage->abort_and_confirm())
                return fail_sidecar(LPB_RESULT_INTERNAL_ERROR, "Cannot retire consumed video staging.");
            publish_stage = &apple_stage;
        }
        const lpb_result metadata_cancel = lpb_context_check_cancelled(context);
        if (metadata_cancel != LPB_RESULT_OK) return fail_sidecar(metadata_cancel,
            "Video conversion was cancelled after metadata verification and before publication.");
        if (fallback_mov) {
            // Non-consumed Stage A was disposed above when Stage B is used.
            // The remux helper validates the actual MOV container, original
            // metadata/MEBX and source timing, consumes publish_stage before
            // publication, and publishes only its own creating-handle object.
            const lpb_result remux_result = remux_video_reader(context, publish_stage->reader(),
                output_video_path, target_container, publish_stage, source_bytes,
                nullptr, &fallback_source_timeline, out_preservation);
            if (remux_result != LPB_RESULT_OK) return fail_sidecar(remux_result, nullptr);
        } else if (!publish_stage->publish_registered_no_replace(
                context, LPB_ARTIFACT_MOTION_VIDEO, p_out)) {
            return fail_sidecar(LPB_RESULT_INTERNAL_ERROR,
                "Validated minimal-libav output could not be published without replacement.");
        }

        if (out_encoder_used && encoder_buf_len > 0U) {
            strncpy_s(out_encoder_used, encoder_buf_len, backend_encoder, _TRUNCATE);
        }
        std::array<char, 256> success_reason{};
        if (repair_orientation) {
            static_cast<void>(_snprintf_s(success_reason.data(), success_reason.size(), _TRUNCATE,
                "repair: omitted auxiliary video=%u, metadata=%u, other=%u; Apple binding restored when known.",
                bridge.dropped_aux_video, bridge.dropped_mebx, bridge.dropped_other));
        } else if (has_mebx) {
            static_cast<void>(_snprintf_s(success_reason.data(), success_reason.size(), _TRUNCATE,
                "Native preserved %zu MEBX tracks; FFmpeg %s; no fallback.",
                source_mebx_facts.size(), sidecar_facts.library_version));
        }
        set_sidecar_diagnostics(validated_identity, mf_fallback ? "Validated minimal-libav/libx264; metadata and timing verified." :
            (has_mebx || repair_orientation) ? success_reason.data() : bridge.reason.data());
        if (compatible_profile && out_diagnostics != nullptr) {
            // The sidecar can now encode PCM to AAC itself. Derive the receipt
            // from independently parsed source/final sample entries as well as
            // the older Native audio stage, rather than claiming audio Copy.
            std::vector<uint32_t> source_non_aac, final_non_aac;
            const bool sidecar_audio_transcoded = sidecar_container == LPB_VIDEO_CONTAINER_MP4 &&
                isobmff_audio_tracks_requiring_aac(source_bytes, source_non_aac) && !source_non_aac.empty() &&
                isobmff_audio_tracks_requiring_aac(metadata_readback, final_non_aac) && final_non_aac.empty();
            const bool pcm_to_aac = (src_facts.has_audio != 0 && stage_a_facts.has_audio == 0 &&
                sidecar_container == LPB_VIDEO_CONTAINER_MP4 && output_facts.has_audio != 0) || sidecar_audio_transcoded;
            if (pcm_to_aac || sibling_audio_transcoded || bridge.stream_copied) {
                char compat_diag[128]{};
                std::snprintf(compat_diag, sizeof(compat_diag),
                    "compat:aux_vid=%u;mebx=%u;other=%u;pcm_aac=%d;copied=%d",
                    0U, 0U, 0U,
                    (pcm_to_aac || sibling_audio_transcoded) ? 1 : 0, bridge.stream_copied ? 1 : 0);
                // These flags are consumed by managed conversion truth. Keep
                // them ahead of optional prose so truncation cannot erase them.
                std::array<char, sizeof(out_diagnostics->fallback_reason)> detail{};
                std::memcpy(detail.data(), out_diagnostics->fallback_reason, detail.size());
                const char* fallback_tag = mf_fallback
                    ? "controlled fallback"
                    : (out_diagnostics->hardware_fallback_occurred != 0
                        ? (remux_fallback ? "remux+hardware fallback" : "hardware fallback")
                        : (remux_fallback ? "remux fallback" : "no fallback"));
                std::snprintf(out_diagnostics->fallback_reason, sizeof(out_diagnostics->fallback_reason),
                    "%s;%s;%s", compat_diag, fallback_tag, detail.data());
            }
        }
        if (out_diagnostics != nullptr && out_diagnostics->struct_size == sizeof(lpb_video_backend_diagnostics_v2))
            reinterpret_cast<lpb_video_backend_diagnostics_v2*>(out_diagnostics)->selected_adapter_luid = successful_adapter_luid;
        return LPB_RESULT_OK;
    }
    if (owner != video_conversion_owner::media_foundation_software) {
        set_error(context, "Unsupported: Video conversion request or source profile is unsupported; no output was created.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }

    isobmff_video_presentation_timeline source_timeline{};
    std::vector<uint8_t> mf_source_bytes;
    {
        if (!read_all_bytes(semantic_reader, mf_source_bytes) ||
            !inspect_isobmff_video_presentation_timeline(mf_source_bytes, source_timeline) ||
            source_timeline.sample_count == 0U ||
            source_timeline.presentation_order.size() != source_timeline.sample_count) {
            set_error(context, "Video conversion failed closed: Native could not validate one complete, unambiguous source presentation timeline; no output was created.");
            return LPB_RESULT_INVALID_ARGUMENT;
        }
    }

    char selected_mf_identity[64]{};
    if (!media_foundation_identity(semantic_profile, nullptr, target_codec,
            selected_mf_identity, sizeof(selected_mf_identity))) {
        set_error(context, "Video conversion failed closed: Native could not encode selected Media Foundation diagnostics.");
        return LPB_RESULT_INVALID_ARGUMENT;
    }
    set_backend_diagnostics(out_diagnostics, LPB_VIDEO_BACKEND_WINDOWS_MEDIA_FOUNDATION,
        LPB_VIDEO_HARDWARE_SOFTWARE_FORCED, false, selected_mf_identity,
        "Software-only Media Foundation selected by Native; no fallback.");

    // Always transcode into a sibling staging file. The helper releases every
    // SourceReader, MFT, SinkWriter and byte stream before the caller validates,
    // removes or publishes the owned output.
    const bool needs_mov_remux = (target_container == LPB_VIDEO_CONTAINER_MOV);
    windows_owned_output output;
    windows_owned_output metadata_output;
    windows_owned_output timescale_output;
    if (!output.create(p_out, L"lpb-transcode", L".mp4")) {
        static_cast<void>(abort_owned_output_and_report(context, output,
            "Failed to create an owned transcoding staging file."));
        return LPB_RESULT_INTERNAL_ERROR;
    }
    const fs::path temp_mp4_path = output.path();

    const lpb_result transcode_res = transcode_sdr_video_to_owned_staging(
        context, p_in, temp_mp4_path, src_facts, semantic_profile,
        target_codec, crf, source_timeline);
    if (transcode_res != LPB_RESULT_OK) {
        return abort_owned_output_and_report(context, output, nullptr)
            ? transcode_res : LPB_RESULT_INTERNAL_ERROR;
    }
    // Strictly re-read the software-forced output profile while it remains in
    // Native-owned staging. Do not publish an output whose actual sample
    // entry/profile disagrees with the selected SDR transcode owner.
    lpb_video_item_facts transcoded_facts{};
    transcoded_facts.struct_size = sizeof(lpb_video_item_facts);
    isobmff_video_profile transcoded_profile{};
    video_profile_failure transcoded_profile_failure{};
    const lpb::random_access_reader transcoded_reader = output.reader();
    video_profile_diagnostic transcoded_profile_diagnostic{};
    const lpb_result transcoded_probe_result = output.ready_to_consume()
        ? probe_video_reader(context, transcoded_reader, &transcoded_facts)
        : LPB_RESULT_INTERNAL_ERROR;
    const bool transcoded_profile_valid = transcoded_probe_result == LPB_RESULT_OK &&
        inspect_isobmff_video_profile(transcoded_reader, transcoded_profile, transcoded_profile_failure,
            &transcoded_profile_diagnostic);
    const auto report_output_validation_failure = [&](const char* detail) noexcept {
        static_cast<void>(abort_owned_output_and_report(context, timescale_output, detail));
        static_cast<void>(abort_owned_output_and_report(context, metadata_output, detail));
        static_cast<void>(abort_owned_output_and_report(context, output, detail));
        return LPB_RESULT_INTERNAL_ERROR;
    };
    if (!transcoded_profile_valid ||
        transcoded_facts.codec != target_codec ||
        (target_codec == LPB_VIDEO_CODEC_H264 && transcoded_profile.avc_profile_idc != 66U) ||
        transcoded_profile.classification != video_profile_class::ordinary_sdr ||
        transcoded_profile.bit_depth_luma != 8U || transcoded_profile.bit_depth_chroma != 8U) {
        char validation_error[320]{};
        static_cast<void>(std::snprintf(validation_error, sizeof(validation_error),
            "OutputValidation: Media Foundation output profile failed strict Native validation (probe=%d, profile=%u/%u@%u, codec=%u/%u, class=%u, depth=%u/%u, CICP=%u/%u/%u, rangeKnown=%u).",
            static_cast<int>(transcoded_probe_result),
            transcoded_profile_valid ? 1U : 0U,
            static_cast<unsigned>(transcoded_profile_failure),
            static_cast<unsigned>(transcoded_profile_diagnostic),
            static_cast<unsigned>(transcoded_facts.codec), static_cast<unsigned>(target_codec),
            static_cast<unsigned>(transcoded_profile.classification),
            static_cast<unsigned>(transcoded_profile.bit_depth_luma),
            static_cast<unsigned>(transcoded_profile.bit_depth_chroma),
            static_cast<unsigned>(transcoded_profile.color_primaries),
            static_cast<unsigned>(transcoded_profile.transfer_characteristics),
            static_cast<unsigned>(transcoded_profile.matrix_coefficients),
            static_cast<unsigned>(transcoded_profile.full_range_known)));
        return report_output_validation_failure(validation_error);
    }

    isobmff_video_presentation_timeline transcoded_timeline{};
    std::vector<uint8_t> transcoded_timeline_bytes;
    uint32_t timing_failure_frame = 0U;
    const bool transcoded_timing_valid = output.ready_to_consume() &&
        read_all_bytes(transcoded_reader, transcoded_timeline_bytes) &&
        inspect_isobmff_video_presentation_timeline(transcoded_timeline_bytes, transcoded_timeline) &&
        presentation_timing_within_source_frame_intervals(
            source_timeline, transcoded_timeline, timing_failure_frame);
    if (!transcoded_timing_valid) {
        char validation_error[288]{};
        static_cast<void>(std::snprintf(validation_error, sizeof(validation_error),
            "OutputValidation: Media Foundation output presentation timing failed the frozen source-frame count/interval rule (sourceVisible=%u, outputVisible=%u, frame=%u).",
            source_timeline.visible_sample_count, transcoded_timeline.visible_sample_count,
            timing_failure_frame));
        return report_output_validation_failure(validation_error);
    }

    media_foundation_cicp_patch cicp_patch{};
    video_profile_failure cicp_patch_failure{};
    video_profile_diagnostic cicp_patch_diagnostic{};
    if (!prepare_media_foundation_cicp_patch(transcoded_reader, semantic_profile,
            cicp_patch, cicp_patch_failure, &cicp_patch_diagnostic)) {
        char validation_error[384]{};
        static_cast<void>(std::snprintf(validation_error, sizeof(validation_error),
            "OutputValidation: Media Foundation output CICP/range differs from the source outside the frozen enum-collapse rule (failure=%u, diagnostic=%u, CICP=%u/%u/%u expected=%u/%u/%u, range=%u/%u expected=%u/%u, SPS=%u/%u/%u/%u).",
            static_cast<unsigned>(cicp_patch_failure),
            static_cast<unsigned>(cicp_patch_diagnostic),
            static_cast<unsigned>(transcoded_profile.color_primaries),
            static_cast<unsigned>(transcoded_profile.transfer_characteristics),
            static_cast<unsigned>(transcoded_profile.matrix_coefficients),
            static_cast<unsigned>(semantic_profile.color_primaries),
            static_cast<unsigned>(semantic_profile.transfer_characteristics),
            static_cast<unsigned>(semantic_profile.matrix_coefficients),
            static_cast<unsigned>(transcoded_profile.full_range_known),
            static_cast<unsigned>(transcoded_profile.full_range),
            static_cast<unsigned>(semantic_profile.full_range_known),
            static_cast<unsigned>(semantic_profile.full_range),
            static_cast<unsigned>(transcoded_profile.bitstream_color_description_present),
            static_cast<unsigned>(transcoded_profile.bitstream_color_primaries),
            static_cast<unsigned>(transcoded_profile.bitstream_transfer_characteristics),
            static_cast<unsigned>(transcoded_profile.bitstream_matrix_coefficients)));
        return report_output_validation_failure(validation_error);
    }
    if (cicp_patch.changed &&
        (!output.ready_to_consume() || !output.write_at(cicp_patch.moov_offset, cicp_patch.moov_bytes) ||
            !output.flush())) {
        return report_output_validation_failure(
            "OutputValidation: Native could not apply the size-preserving CICP correction to MF staging.");
    }

    // Reuse the same Native-owned metadata preservation stage as libav. MF
    // supplies coded A/V; it is not authoritative for discarding source metadata.
    windows_owned_output* final_output = &output;
    std::vector<uint8_t> mf_stage_bytes, mf_preserved_bytes;
    bool mf_static_changed = false;
    if (!read_all_bytes(output.reader(), mf_stage_bytes) ||
        !preserve_isobmff_static_metadata(mf_source_bytes,
            std::span<const uint8_t>(mf_stage_bytes),
            mf_preserved_bytes, mf_static_changed)) {
        return report_output_validation_failure("OutputValidation: MF staging could not preserve exact source static metadata.");
    }
    if (mf_static_changed) {
        std::vector<uint8_t> readback;
        if (!metadata_output.create(p_out, L"lpb-mf-metadata", L".mp4", true) ||
            !metadata_output.write_all(mf_preserved_bytes) || !metadata_output.ready_to_consume() ||
            !read_all_bytes(metadata_output.reader(), readback) ||
            !validate_isobmff_static_metadata(mf_source_bytes, readback)) {
            return report_output_validation_failure("OutputValidation: MF metadata staging/readback failed exact preservation.");
        }
        if (!abort_owned_output_and_report(context, output, nullptr)) {
            static_cast<void>(abort_owned_output_and_report(context, metadata_output, nullptr));
            return LPB_RESULT_INTERNAL_ERROR;
        }
        final_output = &metadata_output;
    }

    if (!needs_mov_remux) {
        std::vector<uint8_t> mf_norm_input, mf_clean_bytes, mf_ts_bytes;
        bool mf_qt_changed = false;
        bool mf_ts_changed = false;
        if (final_output->ready_to_consume() && read_all_bytes(final_output->reader(), mf_norm_input)) {
            std::span<const uint8_t> current_span(mf_norm_input);
            if (compatible_profile &&
                strip_isobmff_mp4_quicktime_scaffolding(current_span, mf_clean_bytes, mf_qt_changed) &&
                mf_qt_changed) {
                current_span = mf_clean_bytes;
            }
            const bool mf_ts_ok = normalize_isobmff_mp4_video_timescale(current_span, mf_ts_bytes, mf_ts_changed, 90000U);
            if ((mf_ts_ok && mf_ts_changed) || mf_qt_changed) {
                const std::vector<uint8_t>& staged_bytes = (mf_ts_ok && mf_ts_changed) ? mf_ts_bytes : mf_clean_bytes;
                if (!timescale_output.create(p_out, L"lpb-mf-timescale", L".mp4", true) ||
                    !timescale_output.write_all(staged_bytes) || !timescale_output.ready_to_consume()) {
                    return report_output_validation_failure("OutputValidation: MF 90kHz timescale staging failed.");
                }
                if (!abort_owned_output_and_report(context, *final_output, nullptr)) {
                    static_cast<void>(abort_owned_output_and_report(context, timescale_output, nullptr));
                    return LPB_RESULT_INTERNAL_ERROR;
                }
                final_output = &timescale_output;
            }
        }
    }

    lpb_video_item_facts final_transcoded_facts{};
    final_transcoded_facts.struct_size = sizeof(lpb_video_item_facts);
    isobmff_video_profile final_transcoded_profile{};
    video_profile_failure final_profile_failure{};
    video_profile_diagnostic final_profile_diagnostic{};
    const lpb::random_access_reader final_transcoded_reader = final_output->ready_to_consume()
        ? final_output->reader() : lpb::random_access_reader{};
    const lpb_result final_probe_result = final_transcoded_reader.read_at != nullptr
        ? probe_video_reader(context, final_transcoded_reader, &final_transcoded_facts)
        : LPB_RESULT_INTERNAL_ERROR;
    const bool final_profile_valid = final_probe_result == LPB_RESULT_OK &&
        inspect_isobmff_video_profile(final_transcoded_reader, final_transcoded_profile,
            final_profile_failure, &final_profile_diagnostic);
    // The MF-writable Stage A was checked earlier; the immutable final stage
    // must independently pass the same source timing rule after its copy.
    std::vector<uint8_t> final_timeline_bytes;
    isobmff_video_presentation_timeline final_timeline{};
    uint32_t final_failed_frame = 0U;
    if (!read_all_bytes(final_transcoded_reader, final_timeline_bytes) ||
        !inspect_isobmff_video_presentation_timeline(final_timeline_bytes, final_timeline) ||
        !presentation_timing_within_source_frame_intervals(source_timeline, final_timeline, final_failed_frame))
        return report_output_validation_failure("OutputValidation: protected MF final staging failed source timing validation.");
    if (!final_profile_valid || final_transcoded_facts.codec != target_codec ||
        (target_codec == LPB_VIDEO_CODEC_H264 && final_transcoded_profile.avc_profile_idc != 66U) ||
        final_transcoded_profile.classification != video_profile_class::ordinary_sdr ||
        final_transcoded_profile.bit_depth_luma != 8U || final_transcoded_profile.bit_depth_chroma != 8U ||
        final_transcoded_profile.color_primaries != semantic_profile.color_primaries ||
        final_transcoded_profile.transfer_characteristics != semantic_profile.transfer_characteristics ||
        final_transcoded_profile.matrix_coefficients != semantic_profile.matrix_coefficients ||
        final_transcoded_profile.full_range_known != semantic_profile.full_range_known ||
        final_transcoded_profile.full_range != semantic_profile.full_range) {
        char validation_error[320]{};
        static_cast<void>(std::snprintf(validation_error, sizeof(validation_error),
            "OutputValidation: Normalized MF output failed exact Native profile validation (probe=%d, profile=%u/%u@%u, codec=%u/%u, class=%u, depth=%u/%u, CICP=%u/%u/%u expected=%u/%u/%u, range=%u/%u expected=%u/%u).",
            static_cast<int>(final_probe_result),
            final_profile_valid ? 1U : 0U,
            static_cast<unsigned>(final_profile_failure),
            static_cast<unsigned>(final_profile_diagnostic),
            static_cast<unsigned>(final_transcoded_facts.codec), static_cast<unsigned>(target_codec),
            static_cast<unsigned>(final_transcoded_profile.classification),
            static_cast<unsigned>(final_transcoded_profile.bit_depth_luma),
            static_cast<unsigned>(final_transcoded_profile.bit_depth_chroma),
            static_cast<unsigned>(final_transcoded_profile.color_primaries),
            static_cast<unsigned>(final_transcoded_profile.transfer_characteristics),
            static_cast<unsigned>(final_transcoded_profile.matrix_coefficients),
            static_cast<unsigned>(semantic_profile.color_primaries),
            static_cast<unsigned>(semantic_profile.transfer_characteristics),
            static_cast<unsigned>(semantic_profile.matrix_coefficients),
            static_cast<unsigned>(final_transcoded_profile.full_range_known),
            static_cast<unsigned>(final_transcoded_profile.full_range),
            static_cast<unsigned>(semantic_profile.full_range_known),
            static_cast<unsigned>(semantic_profile.full_range)));
        return report_output_validation_failure(validation_error);
    }

    char validated_mf_identity[64]{};
    if (!media_foundation_identity(semantic_profile, &final_transcoded_profile, target_codec,
            validated_mf_identity, sizeof(validated_mf_identity))) {
        static_cast<void>(abort_owned_output_and_report(context, *final_output,
            "OutputValidation: Native could not encode bounded Media Foundation profile diagnostics."));
        return LPB_RESULT_INTERNAL_ERROR;
    }
    set_backend_diagnostics(out_diagnostics, LPB_VIDEO_BACKEND_WINDOWS_MEDIA_FOUNDATION,
        LPB_VIDEO_HARDWARE_SOFTWARE_FORCED, false, validated_mf_identity,
        "Hardware transforms are disabled by frozen P4 policy; software forced; no fallback.");

    // 7. If MOV container was requested, remux temp MP4 to MOV
    if (needs_mov_remux) {
        if (!final_output->ready_to_consume()) {
            return report_output_validation_failure(
                "Transcoded staging MP4 no longer matches its creating handle.");
        }
        lpb_result remux_res = remux_video_reader(context, final_output->reader(),
            output_video_path, LPB_VIDEO_CONTAINER_MOV, final_output,
            mf_source_bytes, nullptr, &source_timeline, out_preservation);
        if (remux_res != LPB_RESULT_OK) {
            return abort_owned_output_and_report(context, *final_output, nullptr)
                ? remux_res : LPB_RESULT_INTERNAL_ERROR;
        }
    } else {
        lpb_video_item_facts output_mp4_facts{};
        output_mp4_facts.struct_size = sizeof(lpb_video_item_facts);
        if (!final_output->ready_to_consume() ||
            probe_video_reader(context, final_output->reader(), &output_mp4_facts) != LPB_RESULT_OK) {
            static_cast<void>(abort_owned_output_and_report(context, *final_output,
                "Transcoded MP4 failed Native structural validation."));
            return LPB_RESULT_INTERNAL_ERROR;
        }
        const lpb_result cancellation = lpb_context_check_cancelled(context);
        if (cancellation != LPB_RESULT_OK) {
            return abort_owned_output_and_report(context, *final_output,
                "[Cancelled] Transcoded MP4 was cancelled before publication.")
                ? cancellation : LPB_RESULT_INTERNAL_ERROR;
        }
        if (!record_static_preservation(mf_source_bytes, final_timeline_bytes, out_preservation)) {
            if (!compatible_profile)
                return report_output_validation_failure("OutputValidation: protected MF metadata inventory differs from the source.");
            if (out_preservation != nullptr) out_preservation->status = 0U;
        }
        const lpb_result metadata_cancel = lpb_context_check_cancelled(context);
        if (metadata_cancel != LPB_RESULT_OK) return abort_owned_output_and_report(context, *final_output,
            "[Cancelled] MF conversion was cancelled after metadata verification and before publication.")
            ? metadata_cancel : LPB_RESULT_INTERNAL_ERROR;
        if (!final_output->publish_registered_no_replace(context, LPB_ARTIFACT_MOTION_VIDEO, p_out)) {
            static_cast<void>(abort_owned_output_and_report(context, *final_output,
                "Failed to publish the owned transcoded MP4 without replacing an existing artifact."));
            return LPB_RESULT_INTERNAL_ERROR;
        }
    }

    const char* enc_name = (target_codec == LPB_VIDEO_CODEC_HEVC)
        ? "WindowsMediaFoundationSoftwareHEVC"
        : "WindowsMediaFoundationSoftwareH264";
    if (out_encoder_used && encoder_buf_len > 0) {
        strncpy_s(out_encoder_used, encoder_buf_len, enc_name, _TRUNCATE);
    }

    return LPB_RESULT_OK;
}

} // namespace lpb::media
