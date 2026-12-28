/*
 * LivePhotoVideoExtractor.cs
 *
 * 实况照片视频提取共享方法。
 * 通过 Rebuilt 单一权威链路（SourceInspector.InspectWithPlanAsync +
 * NativeMediaService.ExtractMediaAsync）将内嵌实况视频提取到受验证的临时文件，
 * 供灯箱、Edit 页面等 UI 预览统一使用。
 */

using LivePhotoBox.Models;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Inspection;
using LivePhotoBox.Media.Models;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace LivePhotoBox.Services
{
    public static class LivePhotoVideoExtractor
    {
        /// <summary>
        /// 按 Rebuilt 单一权威计划自动探测并提取嵌入的视频到临时文件。
        /// </summary>
        /// <param name="filePath">实况照片文件路径</param>
        /// <param name="appendedVideoLength">保留兼容参数（Rebuilt 链路以 Inspector 权威范围为准）</param>
        /// <param name="ct">取消令牌</param>
        /// <returns>临时视频文件路径，失败返回 null</returns>
        public static async Task<string?> ExtractVideoAutoAsync(
            string filePath,
            long appendedVideoLength,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                return null;

            return await ExtractVideoRebuiltAsync(filePath, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// 优先复用已由 Native SourceInspector 验真的内嵌视频偏移量与长度直接切片写出（&lt;3ms，零二次全文件扫描）；
        /// 若偏移无效或头部非标准 ISO-BMFF ftyp，则平滑回退完整 Rebuilt 提取链路。
        /// </summary>
        public static async Task<string?> ExtractVideoWithVerifiedRangeAsync(
            string filePath,
            long verifiedByteOffset,
            long verifiedByteLength,
            VideoContainer container = VideoContainer.Unknown,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                return null;

            if (verifiedByteOffset > 0 && verifiedByteLength > 16)
            {
                try
                {
                    using var fs = new FileStream(
                        filePath,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete,
                        bufferSize: 65536,
                        FileOptions.SequentialScan);

                    if (verifiedByteOffset + verifiedByteLength <= fs.Length)
                    {
                        fs.Seek(verifiedByteOffset, SeekOrigin.Begin);
                        byte[] header = new byte[12];
                        int headerRead = await fs.ReadAsync(header.AsMemory(0, 12), ct).ConfigureAwait(false);
                        if (headerRead == 12 &&
                            header[4] == (byte)'f' &&
                            header[5] == (byte)'t' &&
                            header[6] == (byte)'y' &&
                            header[7] == (byte)'p')
                        {
                            bool isQuickTime = container == VideoContainer.Mov ||
                                               (header[8] == (byte)'q' && header[9] == (byte)'t' && header[10] == (byte)' ');
                            string ext = isQuickTime ? ".mov" : ".mp4";
                            string outPath = Path.Combine(Path.GetTempPath(), $"lpb_live_{Guid.NewGuid():N}{ext}");
                            try
                            {
                                fs.Seek(verifiedByteOffset, SeekOrigin.Begin);
                                using (var outFs = new FileStream(outPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
                                {
                                    byte[] buf = System.Buffers.ArrayPool<byte>.Shared.Rent(131072);
                                    try
                                    {
                                        long remaining = verifiedByteLength;
                                        while (remaining > 0)
                                        {
                                            ct.ThrowIfCancellationRequested();
                                            int toRead = (int)Math.Min(buf.Length, remaining);
                                            int read = await fs.ReadAsync(buf.AsMemory(0, toRead), ct).ConfigureAwait(false);
                                            if (read <= 0) break;
                                            await outFs.WriteAsync(buf.AsMemory(0, read), ct).ConfigureAwait(false);
                                            remaining -= read;
                                        }
                                    }
                                    finally
                                    {
                                        System.Buffers.ArrayPool<byte>.Shared.Return(buf);
                                    }
                                }

                                if (new FileInfo(outPath).Length == verifiedByteLength)
                                    return outPath;
                                try { if (File.Exists(outPath)) File.Delete(outPath); } catch { }
                            }
                            catch
                            {
                                try { if (File.Exists(outPath)) File.Delete(outPath); } catch { }
                                throw;
                            }
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    // Fall through to full Rebuilt extraction path.
                }
            }

            return await ExtractVideoRebuiltAsync(filePath, ct).ConfigureAwait(false);
        }

        private static async Task<string?> ExtractVideoRebuiltAsync(string filePath, CancellationToken ct)
        {
            try
            {
                using var inspected = await new SourceInspector()
                    .InspectWithPlanAsync(filePath, null, ct).ConfigureAwait(false);
                SourceMediaFacts facts = inspected.Facts;
                if (facts.MotionVideo is not { IsPresent: true } videoFacts
                    || videoFacts.ByteLength <= 0)
                    return null;

                string extension = videoFacts.Container == VideoContainer.Mov ? ".mov" : ".mp4";
                string outputPath = Path.Combine(Path.GetTempPath(), $"lpb_live_{Guid.NewGuid():N}{extension}");
                try
                {
                    await NativeMediaService.ExtractMediaAsync(
                        inspected.ExtractionPlan,
                        filePath,
                        null,
                        null,
                        outputPath,
                        null,
                        ct).ConfigureAwait(false);

                    if (File.Exists(outputPath) && new FileInfo(outputPath).Length == videoFacts.ByteLength)
                        return outputPath;
                    try { if (File.Exists(outputPath)) File.Delete(outputPath); } catch { }
                    return null;
                }
                catch
                {
                    try { if (File.Exists(outputPath)) File.Delete(outputPath); } catch { }
                    throw;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                LogService.Split($"Rebuilt Native video extraction failed: {ex.Message}", LogLevel.Warning);
                return null;
            }
        }

        /// <summary>
        /// 按协议从实况照片文件中提取嵌入的视频到临时文件。
        /// </summary>
        public static Task<string?> ExtractVideoAsync(
            string filePath,
            LivePhotoProtocolType protocol,
            long appendedVideoLength,
            CancellationToken ct = default) =>
            ExtractVideoAutoAsync(filePath, appendedVideoLength, ct);
    }
}
