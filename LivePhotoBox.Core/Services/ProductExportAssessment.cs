using System;
using System.Collections.Generic;
using System.Linq;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Protocols.Cleaning;

namespace LivePhotoBox.Services;

/// <summary>
/// 导出兼容说明收集器。
/// 仅汇总非阻塞的兼容性适配信息（例如 HDR 适配为 SDR、音频转码为 AAC、封面回退首帧等），
/// 供任务详情区展示和日志记录；绝不触发目录隔离或将正常成品降级为警告/失败。
/// </summary>
internal static class ProductExportAssessment
{
    internal static IReadOnlyList<string> Warnings(
        NeutralMediaBundle bundle,
        IEnumerable<NotCarriedItem>? notes = null,
        bool usesCoverBinding = true)
    {
        var compatibilityNotes = new List<string>();

        // 仅在目标协议预期可保留但实际丢失 HDR 时记录提示；常规 SDR 降级属于正常兼容适配
        if (bundle.PreparationExecution?.Image?.Truth.HdrGainMap == ConversionComponentOutcome.Lost ||
            bundle.PreparationExecution?.Videos?.Any(video => video.Truth.HdrGainMap == ConversionComponentOutcome.Lost) == true)
        {
            compatibilityNotes.Add(ResourceService.GetString("ProductWarning_Hdr"));
        }

        // 色彩空间/ICC 若发生实质性降级或丢失，记录为详情备注
        if (bundle.PreparationExecution?.Image?.Truth.ColorIcc is ConversionComponentOutcome.Degraded or ConversionComponentOutcome.Lost ||
            bundle.PreparationExecution?.Videos?.Any(v => v.Truth.ColorIcc is ConversionComponentOutcome.Degraded or ConversionComponentOutcome.Lost) == true)
        {
            compatibilityNotes.Add(ResourceService.GetString("ProductWarning_Color"));
        }

        // 音频为适配目标容器（如 MP4 需 AAC）被重编码时，仅记录一条温和备注
        if (bundle.PreparationExecution?.Videos?.Any(v =>
            v.Truth.Audio is ConversionComponentOutcome.Degraded or ConversionComponentOutcome.Lost) == true)
        {
            compatibilityNotes.Add(ResourceService.GetString("ProductWarning_AudioConverted"));
        }

        // 补充管线透传的非阻塞适配条目（如封面越界回退首帧等）
        compatibilityNotes.AddRange((notes ?? [])
            .Where(n => !string.IsNullOrWhiteSpace(n.Reason) &&
                        n.Outcome is PreservationOutcome.Unsupported or PreservationOutcome.PartiallyPreserved)
            .Select(n => n.Reason));

        return compatibilityNotes.Distinct().ToArray();
    }

    internal static string Details(IReadOnlyList<string> notes, string? baseSuccessMessage = null)
    {
        string header = string.IsNullOrWhiteSpace(baseSuccessMessage)
            ? ResourceService.GetString("Task_Success")
            : baseSuccessMessage;
        if (notes == null || notes.Count == 0)
            return header;
        return header + Environment.NewLine + string.Join(Environment.NewLine, notes);
    }
}
