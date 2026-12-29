using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Models;
using LivePhotoBox.Services;

namespace LivePhotoBox.ViewModels.Editor;

/// <summary>
/// 负责编辑保存副本后的匿名诊断统计（LocalInsights）与 Windows Explorer 文件创建通知（SHChangeNotify），
/// 统一遵循 <see cref="PhotoMetadata.IsCameraStripped"/> 隐私过滤规则。
/// </summary>
internal static class EditInsightsReporter
{
    public static string? ResolveTelemetryCamera(EditDocument doc, EditDraftState draft)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(draft);

        if (PhotoMetadata.IsCameraStripped(draft, doc.Metadata.Photo) || !InsightsUpload.IsDetailedEnabled)
            return null;

        string? make = null;
        string? model = null;
        doc.Metadata.Photo?.Fields.TryGetValue(PhotoField.CameraMake, out make);
        doc.Metadata.Photo?.Fields.TryGetValue(PhotoField.CameraModel, out model);
        return LocalInsights.NormalizeCameraModel(make, model);
    }

    public static int ComputeEditFeaturesMask(EditDocument doc, EditDraftEvaluation eval, bool isComposingLivePhoto)
    {
        int mask = 0;
        if (eval.HasCoverChange) mask |= 1;
        if (eval.HasTrimChange) mask |= 2;
        if (eval.HasTransformChange) mask |= 4;
        if (eval.HasAudioChange) mask |= 8;
        if (eval.HasFrameEdits) mask |= 16;
        if (eval.HasMetadataChange) mask |= 32;
        if (doc.MediaKind == EditMediaKind.ImageSequence) mask |= 64;
        if (isComposingLivePhoto) mask |= 128;
        return mask;
    }

    public static void RecordSaveSuccess(
        EditDocument doc,
        EditSaveResult result,
        ProductOperationOutcome? capturedOutcome,
        string? camera,
        long durationMs)
    {
        var saveItem = LocalInsights.BuildItemFromCapturedOutcome(
            operation: "EditSave",
            inner: capturedOutcome ?? result.Outcome,
            target: result.AppliedProfile.TargetProtocol.ToString(),
            format: result.AppliedProfile.Format.ToString(),
            exported: 1,
            failed: 0,
            cancelled: 0,
            source: doc.SourceProtocol.ToString(),
            camera: camera,
            actualFormat: LocalInsights.ActualFormat(new[] { result.OutputImagePath, result.OutputVideoPath }.OfType<string>()),
            durationMs: durationMs);

        if (result.VideoReencoded)
        {
            saveItem = saveItem with
            {
                Reencoded = true,
                RemuxUsed = false,
                SelectedEncoder = !string.IsNullOrWhiteSpace(result.PreTranscodeEncoder)
                    ? result.PreTranscodeEncoder
                    : saveItem.SelectedEncoder,
                HardwareFallback = saveItem.HardwareFallback || result.PreTranscodeHardwareFallback,
                FallbackReason = saveItem.FallbackReason ?? result.PreTranscodeFallbackReason,
                HdrDegraded = saveItem.HdrDegraded || result.PreTranscodeHdrDegraded
            };
        }
        else if (result.PreTranscodeHardwareFallback || result.PreTranscodeHdrDegraded)
        {
            saveItem = saveItem with
            {
                HardwareFallback = saveItem.HardwareFallback || result.PreTranscodeHardwareFallback,
                FallbackReason = saveItem.FallbackReason ?? result.PreTranscodeFallbackReason,
                HdrDegraded = saveItem.HdrDegraded || result.PreTranscodeHdrDegraded
            };
        }

        LocalInsights.RecordItem(saveItem);
    }

    public static void RecordSaveFailure(
        EditDocument doc,
        EditDraftState draft,
        Exception ex,
        ProductOperationOutcome? capturedOutcome,
        string? camera,
        long durationMs)
    {
        bool cancelled = ex is OperationCanceledException;
        string? targetProto = draft.TargetProtocol?.ToString();
        string? targetFmt = draft.TargetMediaFormat?.ToString();
        try
        {
            OutputProfile planned = OutputProfileResolver.Resolve(
                doc.SourceProtocol,
                doc.ImageContainer,
                doc.VideoContainer,
                draft.TargetProtocol,
                draft.TargetMediaFormat,
                doc.VideoCodec);
            targetProto = planned.TargetProtocol.ToString();
            targetFmt = planned.Format.ToString();
        }
        catch
        {
            // Fall back to explicit draft selection.
        }

        Dictionary<string, object>? mediaProfile = cancelled
            ? null
            : new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["imageContainer"] = doc.ImageContainer.ToString(),
                ["videoContainer"] = doc.VideoContainer.ToString(),
                ["isLivePhoto"] = doc.IsLivePhoto,
                ["hasReplacedCover"] = !string.IsNullOrWhiteSpace(draft.ReplacedCoverPath),
                ["hasReplacedVideo"] = !string.IsNullOrWhiteSpace(draft.ReplacedVideoPath)
            };

        LocalInsights.RecordItem(LocalInsights.BuildItemFromCapturedOutcome(
            operation: "EditSave",
            inner: capturedOutcome,
            target: targetProto,
            format: targetFmt,
            exported: 0,
            failed: cancelled ? 0 : 1,
            cancelled: cancelled ? 1 : 0,
            fallbackError: cancelled ? null : LocalInsights.Describe(ex, "EditSave"),
            source: doc.SourceProtocol.ToString(),
            camera: camera,
            durationMs: durationMs,
            extraMediaProfile: mediaProfile));
    }

    public static void NotifyShellFilesCreated(string primaryPath, string? companionVideoPath = null)
    {
        if (!string.IsNullOrWhiteSpace(primaryPath))
            NotifyShellFileCreated(primaryPath);
        if (!string.IsNullOrWhiteSpace(companionVideoPath))
            NotifyShellFileCreated(companionVideoPath);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern void SHChangeNotify(int wEventId, int uFlags, string dwItem1, nint dwItem2);

    private static void NotifyShellFileCreated(string filePath)
    {
        try { SHChangeNotify(0x2, 0x0005 | 0x1000, filePath, nint.Zero); }
        catch { }
    }
}
