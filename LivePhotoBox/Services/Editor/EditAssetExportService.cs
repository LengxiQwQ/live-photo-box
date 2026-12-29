using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Models;
using LivePhotoBox.ViewModels;

namespace LivePhotoBox.Services.Editor;

/// <summary>
/// Editor paired-asset export service (cover image + motion video) and cover snapshot baking,
/// composed directly over <see cref="EditFrameExportService"/> and <see cref="EditVideoExportService"/>.
/// </summary>
public sealed class EditAssetExportService
{
    private readonly EditFrameExportService _frames;
    private readonly EditVideoExportService _video;
    private readonly ExportCancellationCoordinator _cancellation;

    public EditAssetExportService(
        EditFrameExportService? frames = null,
        EditVideoExportService? video = null)
        : this(
            frames ?? new EditFrameExportService(),
            video ?? new EditVideoExportService(),
            new ExportCancellationCoordinator())
    {
    }

    internal EditAssetExportService(
        EditFrameExportService frames,
        EditVideoExportService video,
        ExportCancellationCoordinator cancellation)
    {
        _frames = frames ?? throw new ArgumentNullException(nameof(frames));
        _video = video ?? throw new ArgumentNullException(nameof(video));
        _cancellation = cancellation ?? throw new ArgumentNullException(nameof(cancellation));
    }

    internal async Task ExportCoverSnapshotAsync(
        EditDocument doc,
        EditDraftState draft,
        TimelineFrame? frame,
        string? video,
        string path,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(draft);

        var work = BatchWorkCoordinator.Instance.Work;
        using var lease = work.TryBegin("ExportCoverSnapshot");
        if (lease == null)
            throw new OperationCanceledException(work.Token);

        using var linked = cancellationToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, work.Token)
            : null;
        CancellationToken token = linked?.Token ?? work.Token;

        await _frames.ExportFrameFileAsync(doc, draft, frame, video, path, positionMapping: null, token)
            .ConfigureAwait(false);
    }

    public async Task<string> ExportAssetsAsync(
        EditDocument doc,
        EditDraftState draft,
        TimelineFrame? coverFrame,
        string? selectedImage,
        string? video,
        string parent,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(draft);

        var work = BatchWorkCoordinator.Instance.Work;
        using var lease = work.TryBegin("ExportAssets");
        if (lease == null)
            throw new OperationCanceledException(work.Token);

        using var activeScope = _cancellation.BeginScope(cancellationToken, work.Token);
        CancellationToken token = activeScope.Token;

        draft.ValidateAssets(doc);

        string folderSuffix = ResolveLocalizedAssetName("EditPage_ExportAssetsFolderSuffix", "_assets");
        string coverFileName = ResolveLocalizedAssetName("EditPage_ExportAssetsCoverFileName", "cover.jpg");
        string motionFileName = ResolveLocalizedAssetName("EditPage_ExportAssetsMotionFileName", "motion.mp4");

        string folderName = Path.GetFileNameWithoutExtension(doc.PrimaryPath) + folderSuffix;
        DirectoryInfo stage = Directory.CreateDirectory(Path.Combine(parent, $".lpb-{Guid.NewGuid():N}"));
        bool published = false;
        string coverPath = Path.Combine(stage.FullName, coverFileName);
        string motionPath = Path.Combine(stage.FullName, motionFileName);

        string source = doc.SourceProtocol.ToString();
        string? camera = EditExportService.ResolveExportCamera(doc, draft);
        var sw = Stopwatch.StartNew();

        try
        {
            EditDraftState coverDraft = draft;
            TimelineFrame? effectiveCoverFrame = coverFrame;
            if (!string.IsNullOrWhiteSpace(draft.ReplacedCoverPath) || !string.IsNullOrWhiteSpace(selectedImage))
            {
                coverDraft = draft.WithReplacedCover(draft.ReplacedCoverPath ?? selectedImage!);
                effectiveCoverFrame = null;
            }

            await _frames.ExportFrameFileAsync(doc, coverDraft, effectiveCoverFrame, video, coverPath, positionMapping: null, token)
                .ConfigureAwait(false);

            var videoExec = await _video.ExportVideoFileAsync(doc, draft, video, motionPath, token)
                .ConfigureAwait(false);

            token.ThrowIfCancellationRequested();
            string destination = EditExportService.GetUniqueFolderPath(parent, folderName);
            Directory.Move(stage.FullName, destination);
            published = true;

            sw.Stop();
            using (LocalInsights.Begin("ExportVideo", selection: "Explicit"))
            {
                LocalInsights.RecordItem(new("ExportVideo", null, videoExec.TargetContainer.ToString(), 0, 0, 0,
                    Source: source, Images: 1, Videos: 1, Camera: camera,
                    ActualFormat: LocalInsights.ActualFormat([Path.Combine(destination, coverFileName), Path.Combine(destination, motionFileName)]),
                    DurationMs: sw.ElapsedMilliseconds,
                    RemuxUsed: videoExec.RemuxUsed,
                    Reencoded: videoExec.Reencoded,
                    HdrDegraded: videoExec.HdrDegraded,
                    HardwareFallback: videoExec.HardwareFallback,
                    SelectedEncoder: videoExec.SelectedEncoder,
                    FallbackReason: videoExec.FallbackReason));
            }

            LogService.FileOp($"ExportAssets -> '{destination}'", LogLevel.Info);
            return destination;
        }
        catch (Exception ex)
        {
            sw.Stop();
            using (LocalInsights.Begin("ExportVideo", selection: "Explicit"))
                EditExportService.RecordExportFailure("ExportVideo", ex, source, camera, sw.ElapsedMilliseconds);
            throw;
        }
        finally
        {
            if (!published)
                CleanStage(stage.FullName, coverPath, motionPath);
        }
    }

    public static Task CopyOriginalAsync(string source, string target, CancellationToken token) =>
        EditExportService.PublishCopySafeAsync(source, target, MediaArtifactKind.MotionVideo, overwrite: false, token);

    private static string ResolveLocalizedAssetName(string resourceKey, string headlessFallback)
    {
        string value = ResourceService.GetString(resourceKey);
        return string.IsNullOrWhiteSpace(value) || string.Equals(value, resourceKey, StringComparison.Ordinal)
            ? headlessFallback
            : value;
    }

    private static void CleanStage(string folder, string cover, string motion)
    {
        try
        {
            if (File.Exists(cover))
                File.Delete(cover);
            if (File.Exists(motion))
                File.Delete(motion);
            if (Directory.Exists(folder))
                Directory.Delete(folder);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
