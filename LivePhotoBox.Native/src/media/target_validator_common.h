#pragma once

#include "containers/isobmff.h"
#include "foundation/internal.h"
#include "foundation/sha256_core.h"

#include <algorithm>
#include <array>
#include <cstdint>
#include <mutex>
#include <span>

namespace lpb::media {

inline lpb_result target_validator_check_cancelled(lpb_context* context)
{
    const auto result = lpb_context_check_cancelled(context);
    if (result != LPB_RESULT_OK) return result;
    std::scoped_lock lock(context->lifetime_mutex);
    return context->destroy_requested ? LPB_RESULT_CANCELLED : LPB_RESULT_OK;
}

struct target_reader_adapter
{
    lpb_context* context;
    const lpb_target_reader_v1& source;
    lpb_result error{LPB_RESULT_OK};

    static bool read(void* user, uint64_t offset, std::span<uint8_t> bytes) noexcept
    {
        auto& self = *static_cast<target_reader_adapter*>(user);
        if (self.error != LPB_RESULT_OK) return false;
        if (offset > self.source.byte_length || bytes.size() > self.source.byte_length - offset)
        {
            self.error = LPB_RESULT_INVALID_ARGUMENT;
            return false;
        }
        try
        {
            while (!bytes.empty())
            {
                self.error = target_validator_check_cancelled(self.context);
                if (self.error != LPB_RESULT_OK) return false;
                const uint32_t count = static_cast<uint32_t>(std::min<size_t>(bytes.size(), 1024 * 1024));
                uint32_t got = 0;
                {
                    lpb_writer_callback_frame callback(self.context);
                    self.error = self.source.read_at(self.source.user, offset, bytes.data(), count, &got);
                }
                if (self.error != LPB_RESULT_OK) return false;
                if (got != count)
                {
                    self.error = LPB_RESULT_INTERNAL_ERROR;
                    return false;
                }
                self.error = target_validator_check_cancelled(self.context);
                if (self.error != LPB_RESULT_OK) return false;
                offset += count;
                bytes = bytes.subspan(count);
            }
            return true;
        }
        catch (...)
        {
            self.error = LPB_RESULT_INTERNAL_ERROR;
            return false;
        }
    }

    lpb::random_access_reader view() { return {source.byte_length, this, read}; }
};

struct target_slice_reader
{
    lpb::random_access_reader parent;
    uint64_t start;
    uint64_t length;

    static bool read(void* user, uint64_t offset, std::span<uint8_t> bytes) noexcept
    {
        const auto& self = *static_cast<target_slice_reader*>(user);
        return offset <= self.length && bytes.size() <= self.length - offset &&
            self.parent.read_exact(self.start + offset, bytes);
    }

    lpb::random_access_reader view() { return {length, this, read}; }
};

inline bool target_hash_range(
    const lpb::random_access_reader& reader,
    uint64_t at,
    uint64_t count,
    uint8_t out[32])
{
    if (at > reader.length || count > reader.length - at) return false;
    lpb::crypto::sha256_ctx hash;
    std::array<uint8_t, 65536> bytes{};
    while (count)
    {
        const size_t n = static_cast<size_t>(std::min<uint64_t>(bytes.size(), count));
        if (!reader.read_exact(at, std::span<uint8_t>(bytes.data(), n))) return false;
        hash.update(bytes.data(), n);
        at += n;
        count -= n;
    }
    hash.finalize(out);
    return true;
}

} // namespace lpb::media
