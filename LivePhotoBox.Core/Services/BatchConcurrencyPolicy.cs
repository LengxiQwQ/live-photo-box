using System;

namespace LivePhotoBox.Services;

/// <summary>
/// 三档位自适应批处理并发策略：
/// - 0: Auto（自动自适应，默认推荐）— 根据 CPU 逻辑核心数、任务轻重（纯封装/直拆 vs HEIC/视频转码）与 GPU 硬编状态自动分配最优并发。
/// - 1: Eco（节能 / 低占用）— 适合后台运行、轻薄本或外置存储，保持系统流畅与低内存占用。
/// - 2: Performance（高性能 / 全速）— 适合多核台式机 + NVMe 固态硬盘批量冲刺，同时避开消费级显卡 NVENC 并发会话上限。
/// </summary>
public enum BatchConcurrencyTier
{
    Auto = 0,
    Eco = 1,
    Performance = 2
}

public static class BatchConcurrencyPolicy
{
    public const string SettingsKey = "BatchConcurrencyTier";

    public static BatchConcurrencyTier GetCurrentTier()
    {
        int raw = AppSettingsService.GetValue(SettingsKey, (int)BatchConcurrencyTier.Auto);
        return raw switch
        {
            1 => BatchConcurrencyTier.Eco,
            2 => BatchConcurrencyTier.Performance,
            _ => BatchConcurrencyTier.Auto
        };
    }

    public static int ResolveMergeParallelism(bool involvesHeic, BatchConcurrencyTier? tierOverride = null)
    {
        BatchConcurrencyTier tier = tierOverride ?? GetCurrentTier();
        int cores = Math.Max(1, Environment.ProcessorCount);

        if (involvesHeic)
        {
            return tier switch
            {
                BatchConcurrencyTier.Eco => 1,
                BatchConcurrencyTier.Performance => Math.Clamp(cores / 2, 3, 6),
                _ => Math.Clamp(cores / 4, 2, 4)
            };
        }

        return tier switch
        {
            BatchConcurrencyTier.Eco => 2,
            BatchConcurrencyTier.Performance => Math.Clamp(cores, 4, 12),
            _ => Math.Clamp(cores / 2, 2, 8)
        };
    }

    public static int ResolveSplitParallelism(bool involvesTranscode, bool preferHardware, BatchConcurrencyTier? tierOverride = null)
    {
        BatchConcurrencyTier tier = tierOverride ?? GetCurrentTier();
        int cores = Math.Max(1, Environment.ProcessorCount);

        if (involvesTranscode)
        {
            return tier switch
            {
                BatchConcurrencyTier.Eco => 1,
                BatchConcurrencyTier.Performance => preferHardware
                    ? Math.Clamp(cores / 2, 4, 8)
                    : Math.Clamp(cores / 2, 3, 6),
                _ => preferHardware
                    ? Math.Clamp(cores / 3, 2, 6)
                    : Math.Clamp(cores / 4, 2, 4)
            };
        }

        return tier switch
        {
            BatchConcurrencyTier.Eco => 2,
            BatchConcurrencyTier.Performance => Math.Clamp(cores, 4, 12),
            _ => Math.Clamp(cores / 2, 2, 8)
        };
    }

    public static int ResolveRepairScanParallelism(BatchConcurrencyTier? tierOverride = null)
    {
        BatchConcurrencyTier tier = tierOverride ?? GetCurrentTier();
        int cores = Math.Max(1, Environment.ProcessorCount);

        return tier switch
        {
            BatchConcurrencyTier.Eco => 2,
            BatchConcurrencyTier.Performance => Math.Clamp(cores, 4, 10),
            _ => Math.Clamp(cores / 2, 2, 6)
        };
    }
}
