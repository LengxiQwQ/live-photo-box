#pragma once

#include "lpb/lpb_convert.h"

namespace lpb::media {

lpb_result encode_gif(
    lpb_context* context,
    const char* output_gif_path,
    const lpb_encode_gif_request_v1* request,
    const lpb_gif_frame_v1* frames,
    uint32_t frame_count) noexcept;

} // namespace lpb::media
