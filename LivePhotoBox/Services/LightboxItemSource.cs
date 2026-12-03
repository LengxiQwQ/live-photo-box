/*
 * LightboxItemSource.cs
 *
 * 灯箱条目源工具类。将各页面的 Task 列表转换为 LightboxItem 列表，
 * 自动填充 Live Photo 视频源信息，供 LightboxPreview 使用。
 *
 * 两种来源模式：
 * - FromMergeTasks：配对文件，直接用 MergeTask.VideoPath
 * - FromSplitTasks：复用扫描事实，同名配对候选仍需 Native Inspector 确认
 * - FromPaths：通过 Native Inspector 读取单文件视频事实
 */

using LivePhotoBox.Models;
using LivePhotoBox.Media.Inspection;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace LivePhotoBox.Services
{
    /// <summary>
    /// 将 Task 列表或文件路径列表转换为 LightboxItem 列表的静态工具类。
    /// </summary>
    public static class LightboxItemSource
    {

        /// <summary>
        /// 从 MergeTask 列表构造 LightboxItem（模式 A — 配对文件）。
        /// 直接使用 MergeTask 中已有的 VideoPath——扫描阶段已确认配对。
        /// </summary>
        public static List<LightboxItem> FromMergeTasks(IEnumerable<MergeTask> tasks)
        {
            return tasks.Select(t => new LightboxItem
            {
                ImagePath = t.ImagePath,

                // 空 VideoPath 必须传 null，否则灯箱底层的 IsLivePhoto 属性会判断失误
                VideoPath = string.IsNullOrWhiteSpace(t.VideoPath) ? null : t.VideoPath,

                AppendedVideoLength = 0
            }).ToList();
        }

        /// <summary>
        /// 异步从 RepairTask 列表构造 LightboxItem。
        /// 配对任务直接复用扫描阶段的 File1+File2 配对信息，独立图片异步调用 Native Inspector 探测单文件实况视频。
        /// </summary>
        public static async Task<IReadOnlyList<LightboxItem>> FromRepairTasksAsync(IReadOnlyList<RepairTask> tasks)
        {
            var items = new List<LightboxItem>(tasks.Count);
            foreach (var t in tasks)
            {
                // 跳过分组标题
                if (t.IsGroupHeader) continue;

                string imagePath = t.File1Path;
                string? videoPath = null;
                long videoLen = 0;

                if (t.IsPaired)
                {
                    // 配对任务：照片=ImagePath，对应的另一个=VideoPath
                    var e1 = t.File1Entry;
                    var e2 = t.File2Entry;
                    if (e1 != null && e2 != null)
                    {
                        imagePath = e1.IsImage ? e1.FilePath : e2.FilePath;
                        videoPath = e1.IsImage ? e2.FilePath : e1.FilePath;
                    }
                }
                else if (t.File1IsImage)
                {
                    // 独立图片：可能是单文件实况（OPPO/vivo/小米 XMP 尾部 / 华为/荣耀 LIVE_ 尾标）。
                    // 异步调用 Native Inspector 读取单文件视频事实，避免阻塞 UI 线程。
                    videoLen = await DetectSingleFileVideoAsync(imagePath).ConfigureAwait(false);
                }
                // 独立视频条目（!File1IsImage）：保持现状，不做任何探测（灯箱单独播放视频）

                items.Add(new LightboxItem
                {
                    ImagePath = imagePath,
                    VideoPath = videoPath,
                    AppendedVideoLength = videoLen > 0 ? videoLen : 0
                });
            }
            return items;
        }

        /// <summary>
        /// 异步从 SplitTask 列表构造 LightboxItem（模式 B — 单文件实况 + 模式 A 苹果配对兜底）。
        /// 视频长度直接从 SplitTask.AppendedVideoLength 读取，需要确认同名视频配对时异步调用 Native Inspector。
        /// </summary>
        public static async Task<IReadOnlyList<LightboxItem>> FromSplitTasksAsync(IReadOnlyList<SplitTask> tasks)
        {
            var items = new List<LightboxItem>(tasks.Count);
            foreach (var t in tasks)
            {
                // 单文件实况：优先用扫描时已解析的视频段长度（零 I/O）
                long videoLen = t.AppendedVideoLength;

                // A same-name file is only a candidate; Native must confirm it.
                string? videoPath = t.SecondaryPath ?? (videoLen > 0 ? null : await FindPairedVideoAsync(t.SourcePath).ConfigureAwait(false));

                items.Add(new LightboxItem
                {
                    ImagePath = t.SourcePath,
                    VideoPath = videoPath,
                    AppendedVideoLength = videoLen > 0 ? videoLen : 0
                });
            }
            return items;
        }

        /// <summary>
        /// 从文件路径列表构造 LightboxItem（通用回退）。
        /// 用信号量限制并发解码，防止多选文件时卡死 UI。
        /// </summary>
        public static async Task<List<LightboxItem>> FromPathsAsync(IReadOnlyList<string> paths)
        {
            if (paths.Count == 0) return new List<LightboxItem>();

            var items = new LightboxItem[paths.Count];
            using var semaphore = new SemaphoreSlim(System.Environment.ProcessorCount * 2);

            var loadTasks = paths.Select(async (path, index) =>
            {
                await semaphore.WaitAsync();
                try
                {
                    string? videoPath = null;
                    long videoLen = 0;

                    if (!File.Exists(path))
                        throw new FileNotFoundException("Preview source was not found.", path);
                    if (IsImagePath(path))
                    {
                        var facts = await new SourceInspector().InspectAsync(path);
                        videoLen = facts.MotionVideo is { IsPresent: true, SourceIndex: 0 } video
                            ? video.ByteLength : 0;
                    }

                    items[index] = new LightboxItem
                    {
                        ImagePath = path,
                        VideoPath = videoPath,
                        AppendedVideoLength = videoLen > 0 ? videoLen : 0
                    };
                }
                finally
                {
                    semaphore.Release();
                }
            });

            await Task.WhenAll(loadTasks);
            return new List<LightboxItem>(items);
        }

        /// <summary>
        /// 异步在同目录中查找与图片同名的视频文件（.mp4 / .mov）。
        /// </summary>
        private static async Task<string?> FindPairedVideoAsync(string imagePath)
        {
            string? dir = Path.GetDirectoryName(imagePath);
            if (dir == null) return null;
            string baseName = Path.GetFileNameWithoutExtension(imagePath);
            foreach (var ext in new[] { ".mp4", ".mov" })
            {
                string candidate = Path.Combine(dir, baseName + ext);
                if (File.Exists(candidate))
                {
                    var facts = await new SourceInspector().InspectAsync(imagePath, candidate).ConfigureAwait(false);
                    if (facts.MotionVideo is { IsPresent: true, SourceIndex: 1 })
                        return candidate;
                }
            }
            return null;
        }

        private static bool IsImagePath(string path)
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            return ext is ".jpg" or ".jpeg" or ".heic" or ".heif";
        }

        // Read-only preview detection uses the same Native authority as export.
        // Inspection errors propagate to the caller; they are not "no video".
        internal static async Task<long> DetectSingleFileVideoAsync(string filePath)
        {
            var facts = await new SourceInspector().InspectAsync(filePath).ConfigureAwait(false);
            return facts.MotionVideo is { IsPresent: true, SourceIndex: 0 } video
                ? video.ByteLength : 0;
        }
    }
}
