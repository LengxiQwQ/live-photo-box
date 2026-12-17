using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using LivePhotoBox.Media;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Models;

namespace LivePhotoBox.Services;

public sealed partial class EditExportService
{
    // The two existing exporters report completion through the notifier. Publish the
    // directory only once both have finished, so a failed pair never looks complete.
    private sealed class AssetProgress : IEditExportProgressNotifier
    {
        public void NotifyBegin(string progressText, string? progressPrefix = null) { }
        public void NotifyProgress(int completed, int total) { }
        public void NotifyFinalize() { }
        public void NotifyComplete(string completionText, string? outputDir) => _complete = true;
        public void NotifyGuardError(string errorText) => _error = errorText;
        public void NotifyWarning(string message, string? outputDir) => _error = message;
        public void NotifyFailure(string failureText, string errorMessage, string? outputDir = null) =>
            _error = $"{failureText} {errorMessage}";

        private string? _error;
        private bool _complete;
        public void Check(string path)
        {
            if (!_complete || _error != null || !File.Exists(path) || new FileInfo(path).Length == 0)
                throw new IOException(_error ?? Path.GetFileName(path));
            _complete = false;
        }
    }

    internal async Task ExportCoverSnapshotAsync(EditDocument doc, EditDraftState draft,
        TimelineFrame? frame, string? video, string path)
    {
        var status = new AssetProgress();
        await ExportCurrentFrameAsync(doc, draft, frame, video, status, path);
        status.Check(path);
    }

    public async Task<string> ExportAssetsAsync(EditDocument doc, EditDraftState draft,
        TimelineFrame? coverFrame, string? selectedImage, string? video, string parent, bool zh,
        CancellationToken token = default)
    {
        var work = LivePhotoBox.ViewModels.BatchWorkCoordinator.Instance.Work;
        using var lease = work.TryBegin("ExportAssets");
        if (lease == null) throw new OperationCanceledException(work.Token);
        using var stopping = token.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(token, work.Token)
            : null;
        token = stopping?.Token ?? work.Token;

        draft.ValidateAssets(doc);
        string name = Path.GetFileNameWithoutExtension(doc.PrimaryPath) + (zh ? "_编辑素材" : "_assets");
        var stage = Directory.CreateDirectory(Path.Combine(parent, $".lpb-{Guid.NewGuid():N}"));
        bool published = false;
        string cover = Path.Combine(stage.FullName, zh ? "封面.jpg" : "cover.jpg");
        string motion = Path.Combine(stage.FullName, zh ? "动态视频.mp4" : "motion.mp4");
        try
        {
            var status = new AssetProgress();
            if (draft.ReplacedCoverPath != null || selectedImage != null)
            {
                draft = draft.WithReplacedCover(draft.ReplacedCoverPath ?? selectedImage!);
                coverFrame = null;
            }
            await ExportCurrentFrameAsync(doc, draft, coverFrame, video, status, cover, token);
            status.Check(cover);
            await ExportVideoAsync(doc, draft, video, status, motion, token);
            status.Check(motion);
            token.ThrowIfCancellationRequested();
            string destination = GetUniqueFolderPath(parent, name);
            Directory.Move(stage.FullName, destination);
            published = true;
            return destination;
        }
        finally
        {
            if (!published) CleanStage(stage.FullName, cover, motion);
        }
    }

    private static void CleanStage(string folder, string cover, string motion)
    {
        try { File.Delete(cover); File.Delete(motion); Directory.Delete(folder); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public static Task CopyOriginalAsync(string source, string target, CancellationToken token) =>
        PublishCopySafeAsync(source, target, MediaArtifactKind.MotionVideo, overwrite: false, token);
}
