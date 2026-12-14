using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.Input;
using LivePhotoBox.Media;
using LivePhotoBox.Interop;
using LivePhotoBox.Models;
using LivePhotoBox.Services;

namespace LivePhotoBox.ViewModels;

public sealed partial class EditViewModel
{
    private static bool ChineseAssets => LocalizationService.Instance.IsChineseUi;
    public string ExtractOriginalLabel => ChineseAssets ? "提取原始动态（不含编辑）…" : "Extract original motion…";
    public string ExportAssetsLabel => ChineseAssets ? "导出编辑素材（封面和视频）…" : "Export cover and video…";
    public string ReplaceNumberedLabel => ChineseAssets ? "按编号换图，保留时长…" : "Replace by number, keep timing…";
    public bool HasOriginalMotion => IsSelectedFileVideo || (IsSelectedLivePhoto && !IsSelectedPairIncomplete);

    [RelayCommand]
    private async Task ExportAssetsAsync()
    {
        if (!CanSaveCopy || !await EnsureAssetsAvailableAsync() || CurrentDocument is not { } doc) return;
        string? parent = await FilePickerService.Instance.PickFolderAsync(ExportAssetsLabel);
        if (parent == null || !ReferenceEquals(doc, CurrentDocument) || !CanSaveCopy) return;
        var draft = CurrentDraft;
        bool zh = ChineseAssets;
        BeginExportProgress(zh ? "正在导出编辑素材…" : "Exporting assets…");
        try
        {
            var frame = ResolveCoverExportFrame();
            var image = ResolveSelectedCoverClipImagePath();
            string? source = await GetPlayableMotionVideoAsync(doc);
            string output = await _exportService.ExportAssetsAsync(doc, draft, frame, image, source, parent, zh);
            CompleteExportProgress(zh ? "编辑素材已导出" : "Assets exported", output);
        }
        catch (Exception ex) { FailExportProgress(zh ? "素材导出失败" : "Asset export failed", ex.Message); }
        finally { FinalizeExportProgress(); }
    }

    [RelayCommand]
    private async Task ExtractOriginalMotionAsync()
    {
        if (!HasOriginalMotion || IsExportInProgress || CurrentDocument is not { } doc) return;
        bool zh = ChineseAssets;
        BeginExportProgress(zh ? "正在提取原始动态…" : "Extracting original motion…");
        try
        {
            var path = await GetOriginalMotionAsync(doc, CancellationToken.None);
            if (path == null) throw new IOException(zh ? "找不到原始动态视频" : "Original motion unavailable");
            string ext = Path.GetExtension(path);
            string? dest = await FilePickerService.Instance.SaveFileAsync(
                Path.GetFileNameWithoutExtension(doc.PrimaryPath) + "_original" + ext, ExtractOriginalLabel,
                [new FilePickerFileType(ext) { Patterns = ["*" + ext] }]);
            if (dest == null) return;
            SourceFileOverwriteGuard.EnsureNotSourceOverwrite(dest, doc, CurrentDraft);
            await EditExportService.CopyOriginalAsync(path, dest, CancellationToken.None);
            CompleteExportProgress(zh ? "原始动态已提取" : "Original extracted", Path.GetDirectoryName(dest));
        }
        catch (Exception ex) { FailExportProgress(zh ? "提取失败" : "Extraction failed", ex.Message); }
        finally { FinalizeExportProgress(); }
    }

    [RelayCommand]
    private async Task ReplaceNumberedFramesAsync()
    {
        if (!CanSortFrameSequence || IsExportInProgress) return;
        var original = CurrentDraft;
        var files = await FilePickerService.Instance.PickFilesAsync(ChineseAssets
            ? "选择编号图片，如 frame_001.png。未选择的帧保持不变" : "Choose numbered images such as frame_001.png",
            [new FilePickerFileType("Images") { Patterns = ["*.jpg", "*.jpeg", "*.heic", "*.heif", "*.png", "*.webp", "*.bmp"] }]);
        if (ReferenceEquals(original, CurrentDraft)) await ApplyNumberedFramesAsync(files);
    }

    public async Task ApplyNumberedFramesAsync(IReadOnlyList<string> files)
    {
        if (!CanSortFrameSequence || IsExportInProgress || files.Count == 0) return;
        var before = EffectiveVideoClips;
        var matched = new Dictionary<int, string>();
        foreach (string path in files)
        {
            string stem = Path.GetFileNameWithoutExtension(path);
            int pos = stem.Length;
            while (pos > 0 && char.IsAsciiDigit(stem[pos - 1])) pos--;
            if (!int.TryParse(stem.AsSpan(pos), out int n) || n < 1 || n > before.Count || !matched.TryAdd(n, path))
            {
                ((IEditExportProgressNotifier)this).NotifyGuardError(ChineseAssets
                    ? $"{Path.GetFileName(path)} 编号重复或无效，请使用 1 到 {before.Count}，原图已保留"
                    : $"Invalid or duplicate number in {Path.GetFileName(path)}. Use 1–{before.Count}.");
                return;
            }
        }
        if (!await ValidateIncomingImagesAsync(files) || !ReferenceEquals(EffectiveVideoClips, before)) return;
        var next = before.ToBuilder();
        foreach (var (n, file) in matched) next[n - 1] = next[n - 1] with { FrameImagePath = file };
        CommitImageSequence(next.ToImmutable(), EffectiveAudioClips);
        NotificationService.Instance.ShowInAppBanner(ChineseAssets ? "已按编号换图" : "Frames replaced",
            ChineseAssets ? $"替换 {matched.Count} 张，其余 {before.Count - matched.Count} 张保留，时长不变"
                : $"{matched.Count} replaced, {before.Count - matched.Count} kept. Timing unchanged.",
            InAppBannerSeverity.Informational);
    }

    // Resolve missing inputs as one undoable change. Cancelling never commits a partial relink.
    private async Task<bool> EnsureAssetsAvailableAsync()
    {
        if (CurrentDocument is not { } doc || IsExportInProgress) return false;
        var before = CurrentDraft;
        var next = before;
        while (true)
        {
            try { next.ValidateAssets(doc); break; }
            catch (FileNotFoundException missing) when (!string.IsNullOrEmpty(missing.FileName))
            {
                string old = missing.FileName;
                bool video = IsSupportedVideoExtension(Path.GetExtension(old));
                string name = Path.GetFileName(old);
                string? path = await FilePickerService.Instance.PickFileAsync(
                    ChineseAssets ? $"找不到 {name}，请选择它的新位置" : $"Locate missing file {name}",
                    video ? [new FilePickerFileType("Videos") { Patterns = ["*.mov", "*.mp4"] }]
                        : [new FilePickerFileType("Images") { Patterns = ["*.jpg", "*.jpeg", "*.heic", "*.heif", "*.png", "*.webp", "*.bmp"] }]);
                if (path == null || !ReferenceEquals(before, CurrentDraft) || !ReferenceEquals(doc, CurrentDocument)) return false;
                if (video)
                {
                    var probe = await NativeMediaService.TryProbeVideoAsync(path);
                    if (!probe.Succeeded || probe.Facts is not { DurationSeconds: > 0 })
                    {
                        ((IEditExportProgressNotifier)this).NotifyGuardError(ChineseAssets ? "无法读取视频，已保留原编辑" : "Cannot read video. Your edits were kept.");
                        return false;
                    }
                }
                else if (!await ValidateIncomingImagesAsync([path])) return false;
                if (!ReferenceEquals(before, CurrentDraft) || !ReferenceEquals(doc, CurrentDocument)) return false;
                if (next.VideoClips.Count == 0 && next.UsesImageSequence(doc))
                    next = next.WithTimelineClips(EffectiveVideoClips, EffectiveAudioClips);
                next = next.RelinkAsset(old, path);
            }
        }
        if (!ReferenceEquals(next, before))
        {
            _historyStack.Commit(next);
            NotifyClipBindingsChanged();
            RefreshPreviewAfterHistoryOrDraftChange();
        }
        return true;
    }

    private async Task<bool> ValidateIncomingImagesAsync(IReadOnlyList<string> paths)
    {
        string? invalid = await Task.Run(() => paths.FirstOrDefault(path =>
        {
            try { return !File.Exists(path) || MediaImageDecoder.TryProbeImageDimensions(path).Width == 0; }
            catch (Exception) { return true; }
        }));
        if (invalid == null) return true;
        ShowFrameImageUnavailable(invalid);
        return false;
    }
}
