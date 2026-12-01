#pragma once

/*
 * Centralized test-harness accounting hooks.
 * Production builds compile all LPB_TEST_* macros to zero-overhead no-ops and
 * never pull in lpb/lpb_test_harness.h.
 */

#if defined(LPB_NATIVE_TEST_HARNESS)

#include "lpb/lpb_test_harness.h"
#include <cstdint>
#include <vector>

struct lpb_context;

struct lpb_test_destroyed_context_archive
{
    lpb_test_plan_accounting accounting{};
    std::vector<uint64_t> plan_tokens;
};

void test_assign_context_id(lpb_context* context) noexcept;
uint64_t test_context_id(const lpb_context* context) noexcept;
bool test_get_plan_accounting(
    lpb_context* context,
    lpb_test_plan_accounting& accounting) noexcept;
bool test_get_destroyed_plan_accounting(
    uint64_t context_id,
    lpb_test_plan_accounting& accounting) noexcept;
lpb_result test_probe_destroyed_plan(
    uint64_t context_id,
    uint64_t plan_token) noexcept;
void test_archive_destroyed_context(lpb_context* context) noexcept;
bool test_get_cleanup_plan_accounting(
    lpb_context* context,
    lpb_test_plan_accounting& accounting) noexcept;

#define LPB_TEST_INC(ctx, field) (++(ctx)->field)
#define LPB_TEST_INIT_CONTEXT_ID(ctx) test_assign_context_id(ctx)
#define LPB_TEST_ARCHIVE_CONTEXT(ctx) test_archive_destroyed_context(ctx)

#else

#define LPB_TEST_INC(ctx, field) ((void)0)
#define LPB_TEST_INIT_CONTEXT_ID(ctx) ((void)0)
#define LPB_TEST_ARCHIVE_CONTEXT(ctx) ((void)0)

#endif /* defined(LPB_NATIVE_TEST_HARNESS) */
