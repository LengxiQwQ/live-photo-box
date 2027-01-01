using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Models;
using LivePhotoBox.Services.Protocols;

namespace LivePhotoBox.Services
{
    // Compatibility API: high-level writes use the shared validated pipeline.
    // Raw byte assembly entry points are retired; naming helpers remain shared.
    public static class LivePhotoMergeService
    {
        // Generate the live photo output filename.
        // Extension (".heic" or ".jpg") is determined strictly from the typed OutputProfile
        // capability for (selectedModeIndex, outputFormatIndex); unsupported/out-of-range pairs
        // fall back to ".jpg".
        // baseName: Filename base (without extension).
        // selectedModeIndex: Protocol index.
        // sourceImagePath: Source image path — used for {exif_date}/{exif_time} naming tokens.
        // outputFormatIndex: User-selected output format (0=JPG+MP4, 1=JPG+MOV, 2=HEIC+MP4, 3=HEIC+MOV, 4=HEIC+MP4+H265).
        // namingRuleIndex: 0=keep original name, 1=append protocol suffix, 2=custom template.
        // customPattern: Template string with {name}/{protocol}/{date}/{time}/{counter} tokens (used when namingRuleIndex==2).
        // taskIndex: 1-based task index for {counter} token (used when namingRuleIndex==2).
        public static string CreateOutputFileName(string baseName, int selectedModeIndex,
            string? sourceImagePath = null, int outputFormatIndex = 0, int namingRuleIndex = 0,
            string? customPattern = null, int? taskIndex = null)
        {
            string name;

            if (namingRuleIndex == 2 && !string.IsNullOrWhiteSpace(customPattern))
            {
                // 自定义模板渲染
                name = RenderNamingTemplate(customPattern, baseName, selectedModeIndex, taskIndex ?? 1, sourceImagePath);
            }
            else
            {
                // 协议后缀（命名规则 = 添加协议后缀时使用）
                string? protocolSuffix = namingRuleIndex == 1
                    ? GetProtocolSuffixName(selectedModeIndex)
                    : null;

                name = protocolSuffix != null ? baseName + protocolSuffix : baseName;
            }

            // 清理首尾冗余分隔符、非法文件名字符、末尾点号及 Windows 保留设备名
            name = SanitizeOutputStem(name, baseName);

            if (ProtocolFormatMatrix.IsAvailable(selectedModeIndex, outputFormatIndex))
            {
                TargetProtocol target = ProductSelectionAdapter.MergeTarget(selectedModeIndex);
                OutputMediaFormat format = ProductSelectionAdapter.MergeFormat(outputFormatIndex);
                if (OutputProfile.IsSupported(target, format) &&
                    OutputProfile.Create(target, format).MediaRequirement.ImageContainer == ImageContainer.Heic)
                {
                    return $"{name}.heic";
                }
            }
            return $"{name}.jpg";
        }

        // ── 命名模板引擎 ──────────────────────────────────────────────────

        // Token 匹配正则: {name}, {protocol}, {date}, {date:format}, {time}, {time:format}, {counter}, {counter:format}
        private static readonly Regex NamingTokenRegex = new(
            @"\{(\w+)(?::([^}]+))?\}",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        // 非法文件名字符正则
        private static readonly Regex IllegalFileNameChars = new(
            @"[\\/:*?""<>|]",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        // Windows 保留设备名集合（不区分大小写）
        private static readonly HashSet<string> WindowsReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
        };

        // 统一清理输出文件基本名：非法字符、首尾冗余分隔符、末尾点号及 Windows 保留设备名（含 CON.foo 形式）。
        internal static string SanitizeOutputStem(string? name, string? fallback = null)
        {
            static string CleanCandidate(string? raw)
            {
                if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
                return SanitizeFileName(raw).Trim('_', '-', ' ', '+').TrimEnd('.', ' ');
            }

            string cleaned = CleanCandidate(name);
            if (string.IsNullOrWhiteSpace(cleaned))
                cleaned = CleanCandidate(fallback);
            if (string.IsNullOrWhiteSpace(cleaned))
                cleaned = "livephoto";

            int firstDot = cleaned.IndexOf('.');
            string devicePrefix = firstDot >= 0 ? cleaned[..firstDot] : cleaned;
            if (WindowsReservedDeviceNames.Contains(devicePrefix))
                cleaned = firstDot >= 0 ? $"{devicePrefix}_{cleaned[firstDot..]}" : $"{cleaned}_";
            return cleaned;
        }

        // 清理文件名中的非法字符（含 ASCII 控制字符 0x00-0x1F）。
        private static string SanitizeFileName(string name)
        {
            if (string.IsNullOrEmpty(name)) return string.Empty;
            string cleaned = IllegalFileNameChars.Replace(name, "_");
            char[] invalid = Path.GetInvalidFileNameChars();
            if (cleaned.IndexOfAny(invalid) >= 0)
            {
                char[] chars = cleaned.ToCharArray();
                for (int i = 0; i < chars.Length; i++)
                {
                    if (Array.IndexOf(invalid, chars[i]) >= 0)
                        chars[i] = '_';
                }
                cleaned = new string(chars);
            }
            return cleaned;
        }

        // 协议后缀名称 —— 命名规则(suffix)、{protocol} token、CLI 批量输出文件夹名共用同一映射。
        // 已知协议返回小写后缀名；未知/越界索引返回 null（不追加后缀）。
        public static string? GetProtocolSuffixName(int protocolIndex) => protocolIndex switch
        {
            0 => "fusion",
            1 => "microvideo",
            2 => "motionphoto",
            3 => "oppo",
            4 => "vivo",
            5 => "samsung",
            6 => "huawei",
            7 => "apple",
            8 => "vivo-legacy",
            _ => null
        };

        // 将命名模板字符串渲染为实际文件名。
        // template: 含 token 的模板，如 "{name}_{protocol}" 或 "LivePhoto_{date}_{counter:D3}"
        // baseName: 原文件基本名（不含扩展名）
        // protocolIndex: 协议索引
        // taskIndex: 任务序号（1-based，用于 counter token）
        // sourceImagePath: 原图片路径（用于 {exif_date}/{exif_time} 读取文件时间）
        public static string RenderNamingTemplate(string template, string baseName, int protocolIndex, int taskIndex,
            string? sourceImagePath = null, int frameNumber = 0)
        {
            // 解析拍摄日期/时间（懒加载，仅在需要时读取）
            DateTime? _captureTime = null;
            DateTime GetCaptureTime()
            {
                if (_captureTime == null && !string.IsNullOrEmpty(sourceImagePath) && File.Exists(sourceImagePath))
                    _captureTime = File.GetLastWriteTime(sourceImagePath);
                return _captureTime ?? DateTime.Now;
            }

            static string FormatDateTime(DateTime value, string? format, string fallbackFormat)
            {
                if (string.IsNullOrEmpty(format)) return value.ToString(fallbackFormat);
                try { return value.ToString(format); }
                catch (FormatException) { return value.ToString(fallbackFormat); }
            }

            static string FormatNumber(int value, string? format)
            {
                if (string.IsNullOrEmpty(format)) return value.ToString();
                try { return value.ToString(format); }
                catch (FormatException) { return value.ToString(); }
            }

            return NamingTokenRegex.Replace(template, match =>
            {
                string token = match.Groups[1].Value;
                string? format = match.Groups[2].Success ? match.Groups[2].Value : null;

                return token switch
                {
                    "name" => baseName,
                    "protocol" => GetProtocolSuffixName(protocolIndex) ?? "",
                    "date" => FormatDateTime(DateTime.Now, format, "yyyyMMdd"),
                    "time" => FormatDateTime(DateTime.Now, format, "HHmmss"),
                    "exif_date" => FormatDateTime(GetCaptureTime(), format, "yyyyMMdd"),
                    "exif_time" => FormatDateTime(GetCaptureTime(), format, "HHmmss"),
                    "counter" => FormatNumber(taskIndex, format),
                    "frame" => FormatNumber(frameNumber, format),
                    _ => match.Value, // 未知 token：保留原样
                };
            });
        }

        // 将模板字符串解析为 NamingSegment 列表（用于从已保存模板恢复 UI 状态）。
        public static List<NamingSegment> ParseNamingPattern(string template)
        {
            var segments = new List<NamingSegment>();

            if (string.IsNullOrWhiteSpace(template))
            {
                segments.Add(new NamingSegment(NamingSegmentType.OriginalName));
                return segments;
            }

            int lastIndex = 0;
            foreach (Match match in NamingTokenRegex.Matches(template))
            {
                // 在 token 之前的纯文本作为 Literal segment
                if (match.Index > lastIndex)
                {
                    string literal = template.Substring(lastIndex, match.Index - lastIndex);
                    if (!string.IsNullOrEmpty(literal))
                        segments.Add(new NamingSegment(NamingSegmentType.Literal, literal));
                }

                string token = match.Groups[1].Value;
                string? format = match.Groups[2].Success ? match.Groups[2].Value : null;

                segments.Add(token switch
                {
                    "name" => new NamingSegment(NamingSegmentType.OriginalName),
                    "protocol" => new NamingSegment(NamingSegmentType.Protocol),
                    "date" => new NamingSegment(NamingSegmentType.Date, format ?? "yyyyMMdd"),
                    "time" => new NamingSegment(NamingSegmentType.Time, format ?? "HHmmss"),
                    "exif_date" => new NamingSegment(NamingSegmentType.ExifDate, format ?? "yyyyMMdd"),
                    "exif_time" => new NamingSegment(NamingSegmentType.ExifTime, format ?? "HHmmss"),
                    "counter" => new NamingSegment(NamingSegmentType.Counter, format ?? "D3"),
                    _ => new NamingSegment(NamingSegmentType.Literal, match.Value),
                });

                lastIndex = match.Index + match.Length;
            }

            // 模板末尾剩余文本
            if (lastIndex < template.Length)
            {
                string trailing = template.Substring(lastIndex);
                if (!string.IsNullOrEmpty(trailing))
                    segments.Add(new NamingSegment(NamingSegmentType.Literal, trailing));
            }

            // 空模板 → 默认添加原文件名 segment
            if (segments.Count == 0)
                segments.Add(new NamingSegment(NamingSegmentType.OriginalName));

            return segments;
        }

        // Combine an image and video into a live photo file.
        // Dispatches to the structured writer matching the target protocol and container
        // (HEIC targets are Samsung/Huawei/Apple; Motion Photo V2 outputs JPEG only).
        // XMP already contains the LivePhotoBox namespace marker (WrapXmp), so no
        // post-write exiftool dc:subject patch is needed.
        // sourceImg: Source image path (JPEG or HEIC).
        // sourceVid: Source video path (MOV or MP4) — already in the target container
        //            by the time this is called (caller handles transcode/remux).
        // targetPath: Output file path.
        // selectedModeIndex: Protocol index.
        // token: Cancellation token.
        public static Task WriteLivePhotoAsync(
            string sourceImg,
            string sourceVid,
            string targetPath,
            int selectedModeIndex,
            CancellationToken token,
            long presentationTimestampUs = 0,
            int outputFormatIndex = 0)
        {
            return WriteLivePhotoRebuiltAsync(
                sourceImg, sourceVid, targetPath, selectedModeIndex, token,
                presentationTimestampUs, outputFormatIndex);
        }

        // Preserve the historical signature while delegating all media work to
        // the same Neutral/Writer/Validator/publication path as the main CLI.
        internal static Task WriteLivePhotoRebuiltAsync(
            string sourceImg,
            string sourceVid,
            string targetPath,
            int selectedModeIndex,
            CancellationToken token,
            long presentationTimestampUs = 0,
            int outputFormatIndex = 0)
        {
            return WriteLivePhotoRebuiltAsync(
                sourceImg,
                sourceVid,
                targetPath,
                selectedModeIndex,
                token,
                presentationTimestampUs,
                outputFormatIndex,
                overwriteExisting: true,
                testHook: null);
        }

        internal static Task WriteLivePhotoRebuiltAsync(
            string sourceImg,
            string sourceVid,
            string targetPath,
            int selectedModeIndex,
            CancellationToken token,
            long presentationTimestampUs,
            int outputFormatIndex,
            bool overwriteExisting,
            Func<SplitPublicationTraceEvent, CancellationToken, Task>? testHook)
        {
            return WriteValidatedPairAsync(sourceImg, sourceVid, targetPath,
                selectedModeIndex, outputFormatIndex, presentationTimestampUs,
                overwriteExisting, testHook, token);
        }

        private static async Task WriteValidatedPairAsync(
            string sourceImg, string sourceVid, string targetPath,
            int protocolIndex, int formatIndex, long presentationTimestampUs,
            bool overwriteExisting, Func<SplitPublicationTraceEvent, CancellationToken, Task>? testHook,
            CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            EnsureNoSourceAliasesTarget(sourceImg, sourceVid, targetPath);
            _ = new FileInfo(sourceImg).Length;
            _ = new FileInfo(sourceVid).Length;
            string destination = Path.GetFullPath(targetPath);
            var previousHook = WindowsSplitOutputPublisher.TestHook.Value;
            try
            {
                if (testHook is not null) WindowsSplitOutputPublisher.TestHook.Value = testHook;
                var outcome = await LivePhotoMergeRunnerService.ProcessSinglePairWithOutcomeAsync(
                    sourceImg, sourceVid, Path.GetFileNameWithoutExtension(destination), 1,
                    new LivePhotoMergeRunOptions
                    {
                        OutputProfile = ProductSelectionAdapter.Merge(protocolIndex, formatIndex),
                        OutputFilePath = destination,
                        OutputDirectory = Path.GetDirectoryName(destination)!,
                        OverwriteExisting = overwriteExisting,
                        KeyPhotoTimestampUs = presentationTimestampUs
                    }, string.Empty, token).ConfigureAwait(false);
                if (outcome.IsSuccess) return;
                if (outcome.Status == ProductOperationStatus.Cancelled)
                    throw new OperationCanceledException(outcome.Details, token);
                if (outcome.Status == ProductOperationStatus.Unsupported)
                    throw new NotSupportedException(outcome.Details);
                throw new IOException(outcome.Details);
            }
            finally { WindowsSplitOutputPublisher.TestHook.Value = previousHook; }
        }

        private static void EnsureNoSourceAliasesTarget(
            string sourceImg,
            string sourceVid,
            string targetPath)
        {
            string fullTargetPath = Path.GetFullPath(targetPath);
            EnsureNoAlias(sourceImg, fullTargetPath, nameof(sourceImg));
            EnsureNoAlias(sourceVid, fullTargetPath, nameof(sourceVid));
        }

        private static void EnsureNoAlias(string sourcePath, string fullTargetPath, string sourceName)
        {
            string fullSourcePath = Path.GetFullPath(sourcePath);
            if (string.Equals(fullSourcePath, fullTargetPath, StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException(
                    $"Merge {sourceName} '{fullSourcePath}' cannot also be the output target.");
            }

            if (!File.Exists(fullSourcePath) || !File.Exists(fullTargetPath))
                return;

            // Follow any source reparse indirection when comparing identities:
            // the merge writer opens the media path normally and therefore reads
            // the referenced object, not a reparse-point directory entry.
            using var source = new FileStream(
                fullSourcePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 1,
                FileOptions.SequentialScan);
            using var target = new FileStream(
                fullTargetPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 1,
                FileOptions.SequentialScan);

            WindowsFileIdentity sourceIdentity = WindowsFileIdentity.Capture(source.SafeFileHandle);
            WindowsFileIdentity targetIdentity = WindowsFileIdentity.Capture(target.SafeFileHandle);
            if (sourceIdentity.VolumeSerialNumber == targetIdentity.VolumeSerialNumber &&
                sourceIdentity.FileIndex == targetIdentity.FileIndex)
            {
                throw new IOException(
                    $"Merge {sourceName} '{fullSourcePath}' aliases output target '{fullTargetPath}' by filesystem identity.");
            }
        }
    }
}
