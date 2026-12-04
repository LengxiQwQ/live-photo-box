/*
 * NativeTimelineProvider.cs
 *
 * 基于 Native/Libav 的时间轴帧数据提供者。
 * 在受管临时目录中为实况照片提取视频帧序列并构造 TimelineFrame 模型。
 */

using LivePhotoBox.Interop;
using LivePhotoBox.Models;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace LivePhotoBox.Services;

/// <summary>
/// 使用 Native 视频帧提取引擎加载实况照片时间轴帧。
/// </summary>
public sealed class NativeTimelineProvider : ITimelineProvider, IDisposable
{
    private readonly Lock _dirLock = new();
    private string? _activeTempRoot;
    private bool _disposed;

    public TimelineState State { get; private set; } = TimelineState.NotLoaded;

    public async Task<IReadOnlyList<TimelineFrame>> LoadTimelineFramesAsync(EditDocument doc, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ObjectDisposedException.ThrowIf(_disposed, this);
        token.ThrowIfCancellationRequested();

        if ((doc.MediaKind != EditMediaKind.LivePhoto || !doc.IsPairComplete) &&
            doc.MediaKind != EditMediaKind.Video)
        {
            State = TimelineState.NotLoaded;
            return Array.Empty<TimelineFrame>();
        }

        State = TimelineState.Loading;

        string workDir = AllocateNewTempRoot();
        try
        {
            string? videoPath = !string.IsNullOrEmpty(doc.MotionPath) && File.Exists(doc.MotionPath)
                ? doc.MotionPath
                : (doc.MediaKind == EditMediaKind.Video && File.Exists(doc.PrimaryPath)
                    ? doc.PrimaryPath
                    : await CoverChangeService.ExtractEmbeddedVideoForPreviewAsync(
                        doc.PrimaryPath, doc.Protocol, workDir, token).ConfigureAwait(false));

            if (string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath))
            {
                State = TimelineState.NotLoaded;
                return Array.Empty<TimelineFrame>();
            }

            string framesDir = Path.Combine(workDir, "frames");
            var attempt = await NativeMediaService.TryExtractVideoTimelineFramesAsync(
                videoPath,
                framesDir,
                maxDimension: 1280,
                maxFrames: 300,
                quality: 85,
                token: token).ConfigureAwait(false);

            if (!attempt.Succeeded)
            {
                State = token.IsCancellationRequested ? TimelineState.NotLoaded : TimelineState.Failed;
                throw attempt.Failure ?? new InvalidOperationException(
                    attempt.Diagnostic ?? "Native video timeline frame extraction failed.");
            }

            var frames = new List<TimelineFrame>(attempt.Frames.Count);
            foreach (var meta in attempt.Frames)
            {
                frames.Add(new TimelineFrame
                {
                    FrameIndex = meta.FrameIndex,
                    Timestamp = TimeSpan.FromTicks(Math.Max(0L, meta.PtsUs) * 10L),
                    FullFramePath = meta.FilePath,
                    Thumbnail = null
                });
            }

            if (frames.Count > 0 && doc.MediaKind != EditMediaKind.Video)
            {
                long coverUs = doc.CurrentKeyPhoto?.TimestampUs ?? 0;
                int bestIndex = 0;
                long bestDiff = long.MaxValue;
                for (int i = 0; i < attempt.Frames.Count; i++)
                {
                    long diff = Math.Abs(attempt.Frames[i].PtsUs - coverUs);
                    if (diff < bestDiff)
                    {
                        bestDiff = diff;
                        bestIndex = i;
                    }
                }
                frames[bestIndex].IsStillPhoto = true;
                frames[bestIndex].IsSourceStillFrame = true;

                if (doc.OriginalKeyPhoto is { TimestampUs: >= 0 } origKey &&
                    doc.CurrentKeyPhoto is { TimestampUs: >= 0 } curKey &&
                    origKey.TimestampUs != curKey.TimestampUs)
                {
                    int origIndex = 0;
                    long origDiff = long.MaxValue;
                    for (int i = 0; i < attempt.Frames.Count; i++)
                    {
                        long diff = Math.Abs(attempt.Frames[i].PtsUs - origKey.TimestampUs);
                        if (diff < origDiff)
                        {
                            origDiff = diff;
                            origIndex = i;
                        }
                    }
                    if (origIndex != bestIndex)
                    {
                        frames[origIndex].IsOriginalPhoto = true;
                    }
                }
            }

            State = frames.Count > 0 ? TimelineState.Ready : TimelineState.NotLoaded;
            return frames;
        }
        catch (OperationCanceledException)
        {
            State = TimelineState.NotLoaded;
            CleanupDirectory(workDir);
            throw;
        }
        catch
        {
            State = TimelineState.Failed;
            throw;
        }
    }

    private string AllocateNewTempRoot()
    {
        string newRoot = Path.Combine(
            Path.GetTempPath(),
            "LivePhotoBox",
            "timeline",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(newRoot);

        string? previous;
        lock (_dirLock)
        {
            previous = _activeTempRoot;
            _activeTempRoot = newRoot;
        }

        if (!string.IsNullOrEmpty(previous))
            CleanupDirectory(previous);

        return newRoot;
    }

    private static void CleanupDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        string? toDelete;
        lock (_dirLock)
        {
            toDelete = _activeTempRoot;
            _activeTempRoot = null;
        }
        if (!string.IsNullOrEmpty(toDelete))
            CleanupDirectory(toDelete);
    }
}
