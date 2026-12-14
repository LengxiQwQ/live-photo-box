#pragma once

#include "video_sidecar_abi.h"

namespace lpb::media
{

class VideoSidecarModule final
{
public:
    VideoSidecarModule() noexcept = default;
    ~VideoSidecarModule() noexcept;

    VideoSidecarModule(const VideoSidecarModule&) = delete;
    VideoSidecarModule& operator=(const VideoSidecarModule&) = delete;

    bool load() noexcept;
    const lpb_video_sidecar_abi_info_v1* info() const noexcept;
    lpb_video_sidecar_transcode_fn_v1 transcode() const noexcept;
    lpb_video_sidecar_probe_hw_fn_v1 probe_hardware() const noexcept;
    lpb_video_sidecar_extract_frames_fn_v1 extract_frames() const noexcept;
    lpb_video_sidecar_edit_fn_v1 edit() const noexcept;
    lpb_video_sidecar_edit_frames_fn_v1 edit_frames() const noexcept;
    lpb_video_sidecar_encode_images_fn_v1 encode_images() const noexcept;
    const char* failure_reason() const noexcept;

private:
    void* module_{};
    void* pinned_file_{};
    lpb_video_sidecar_query_fn_v1 query_{};
    lpb_video_sidecar_transcode_fn_v1 transcode_{};
    lpb_video_sidecar_probe_hw_fn_v1 probe_hardware_{};
    lpb_video_sidecar_extract_frames_fn_v1 extract_frames_{};
    lpb_video_sidecar_edit_fn_v1 edit_{};
    lpb_video_sidecar_edit_frames_fn_v1 edit_frames_{};
    lpb_video_sidecar_encode_images_fn_v1 encode_images_{};
    lpb_video_sidecar_abi_info_v1 info_{};
    const char* failure_reason_{"The exact video sidecar has not been loaded."};
};

} // namespace lpb::media
