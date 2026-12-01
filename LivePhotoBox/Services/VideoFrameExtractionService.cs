/*
 * VideoFrameExtractionService.cs
 *
 * 视频帧提取服务（通过 Native/Libav 提取全量时间轴帧 JPEG）。
 */

using LivePhotoBox.Interop;
using LivePhotoBox.Models;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace LivePhotoBox.Services
{
    /// <summary>视频帧提取结果</summary>
    public sealed class FrameExtractionResult
    {
        /// <summary>临时目录路径（调用方用完后需删除）</summary>
        public required string TempDirectory { get; init; }

        /// <summary>实际提取的帧数</summary>
        public int FrameCount { get; init; }

        /// <summary>按帧序号排序的 JPEG 文件路径列表</summary>
        public required List<string> JpegPaths { get; init; }
    }

    public static class VideoFrameExtractionService
    {
        /// <summary>
        /// 使用 Native 提取视频全部帧为 JPEG，调用方负责清理 TempDirectory。
        /// </summary>
        public static async Task<FrameExtractionResult?> ExtractAllFramesAsync(
            string videoPath, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath))
                return null;

            ct.ThrowIfCancellationRequested();

            string tempDir = Path.Combine(
                Path.GetTempPath(),
                "LivePhotoBox",
                "frames",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);

            try
            {
                var attempt = await NativeMediaService.TryExtractVideoTimelineFramesAsync(
                    videoPath,
                    tempDir,
                    maxDimension: 1280,
                    maxFrames: 300,
                    quality: 85,
                    token: ct).ConfigureAwait(false);

                if (!attempt.Succeeded)
                {
                    LogService.FileOp(
                        $"VideoFrameExtraction failed: {attempt.Diagnostic ?? attempt.Failure?.Message ?? "unknown error"}",
                        LogLevel.Warning);
                    TryDeleteTempDirectory(tempDir);
                    return null;
                }

                var paths = new List<string>(attempt.Frames.Count);
                foreach (var frame in attempt.Frames)
                {
                    if (File.Exists(frame.FilePath))
                        paths.Add(frame.FilePath);
                }

                return new FrameExtractionResult
                {
                    TempDirectory = tempDir,
                    FrameCount = paths.Count,
                    JpegPaths = paths
                };
            }
            catch
            {
                TryDeleteTempDirectory(tempDir);
                throw;
            }
        }

        private static void TryDeleteTempDirectory(string dir)
        {
            try
            {
                if (Directory.Exists(dir))
                    Directory.Delete(dir, recursive: true);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }
}
