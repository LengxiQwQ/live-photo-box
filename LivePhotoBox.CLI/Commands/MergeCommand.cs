using LivePhotoBox.Interop;
using LivePhotoBox.Cli.Infrastructure;
using LivePhotoBox.Cli.Models;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Media;
using LivePhotoBox.Media.Inspection;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.CommandLine;
using System.Text.Json;

namespace LivePhotoBox.Cli.Commands
{
    internal static class MergeCommand
    {
        // Recognized file extensions for auto-detection
        private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
            { ".jpg", ".jpeg", ".heic", ".heif" };
        private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
            { ".mp4", ".mov" };

        public static Command Create()
        {
            // Positional: just drop two files, auto-detect image/video by extension
            var filesArg = new Argument<string[]>("files") { Description = "Original live photo, image + video pair, or folder (batch mode). Uses the structured candidate writer; device acceptance remains pending." };
            filesArg.Arity = new ArgumentArity(0, 2);

            var dirOpt = new Option<DirectoryInfo?>("--dir", "-d") { Description = "Folder with images + videos. Files with matching names are paired. For batch mode; a folder path can also be passed as the positional argument." };

            var protocolOpt = new Option<string>("--protocol", "-p") { DefaultValueFactory = _ => "motion photo", Description = "Target phone format. micro video (v1)|motion photo (v2)|oppo|vivo|samsung|huawei.\n" +
                "Multi-word names also work without spaces (no quotes): microvideo, motionphoto.\n" +
                "Use 'protocols' command to see all supported combinations." };

            var outputOpt = new Option<DirectoryInfo?>("--output", "-o") { Description = "Output folder. Default: image's own directory for a single pair; a \"{folder}_<protocol>\" subfolder inside the input folder for batch mode." };

            var formatOpt = new Option<string?>("--format", "-f") { Description = "Container format. jpg+mp4 (most compatible)|jpg+mov (Apple-style)|heic+mp4 (compact)|heic+mov|heic+mp4-h265 (HUAWEI native, HEVC).\nDefault: first available for the chosen protocol." };

            var namingOpt = new Option<string>("--naming", "-n") { DefaultValueFactory = _ => "keep", Description = "Output filename. keep (same name)|suffix (append protocol; default for single-pair)|custom:TEMPLATE.\nTemplate tokens: {name} {protocol} {date} {date:yyyy-MM-dd} {time} {exif_date} {exif_time} {counter} {counter:D3}" };

            var parallelOpt = new Option<int>("--parallel", "-j") { DefaultValueFactory = _ => Math.Min(Environment.ProcessorCount, 5), Description = "How many files to process at once (1-64). More = faster CPU usage." };

            var yesOpt = new Option<bool>("--yes", "-y") { Description = "Skip confirmation prompts. Useful for scripts / automation." };

            var jsonOpt = new Option<bool>("--json") { Description = "Output machine-readable JSON to stdout (implies --yes)." };

            var dryRunOpt = new Option<bool>("--dry-run") { Description = "Preview: show what would be done, don't actually process files." };

            var verboseOpt = new Option<bool>("--verbose", "-v") { Description = "Show per-file status messages instead of summary only." };

            var overwriteOpt = new Option<bool>("--overwrite", "-w") { Description = "Replace existing files. Outside --all-variants, name conflicts get auto-renamed without this option (photo.jpg -> photo (2).jpg)." };

            var recursiveOpt = new Option<bool>("--recursive", "-r") { Description = "Also scan subdirectories inside the input folder." };

            var preserveSubdirsOpt = new Option<bool>("--preserve-subdirs", "-s") { Description = "Keep source subdirectory structure in the output folder." };

            var pairingOpt = new Option<string>("--pairing") { DefaultValueFactory = _ => "name", Description = "How to match images with videos. name (same filename)|cid (Apple ContentIdentifier UUID)|vivo (vivo camera ID)." };

            var afterOpt = new Option<string>("--after") { DefaultValueFactory = _ => "none", Description = "After successful merge: none (keep source)|move:PATH (move to folder)|recycle (Windows recycle bin)." };

            var allVariantsOpt = new Option<bool>("--all-variants") { Description = "Generate every supported protocol, target version, and format for one input.\n" +
                "Output goes to {output}/{name}_variants/. Non-default target versions are included in filenames; repeat exports replace existing variant outputs." };

            var keyTimestampOpt = new Option<string?>("--key-timestamp") { Description = "Set the key photo position on the video timeline (single-pair mode only).\n" +
                "Accepts seconds (2.500), mm:ss (1:30.500) or hh:mm:ss (0:01:30.500).\n" +
                "Default: follow the source video's own timeline (Apple MOV / vivo metadata)." };

            var includeLiveOpt = new Option<bool>("--include-live") { Description = "In batch mode also process successfully inspected, unmatched complete single-file live images. Ordinary, rejected or conflicted inputs are not included." };
            var keepEdgesOpt = new Option<bool>("--keep-video-stabilization-edges") { Description = "Keep the complete recorded video frame. By default apply the source's declared display aperture; never guess a crop." };
            var preservationOpt = new Option<string>("--preservation") { DefaultValueFactory = _ => "best-effort", Description = "Output preservation profile: best-effort (compatible profile, default)|strict (full preservation profile)." };
            var targetVersionOpt = new Option<string?>("--target-version") { Description = "Explicit target version: samsung mpv2|mpv3; huawei v6|honor-v2. Candidate support; device acceptance pending." };
            var unspecifiedDirectionOpt = new Option<string>("--unspecified-image-orientation") { DefaultValueFactory=_=>"reject",
                Description="Explicit choice for this input only: reject|keep-stored. keep-stored resolves an unspecified JPEG direction using current pixels, without rotating/reencoding. Original files remain unchanged. Single-input mode only." };

            var cmd = new Command("merge",
                "Combine images and videos into phone-compatible live photos.\n" +
                "Images: .jpg .jpeg .heic .heif   Videos: .mp4 .mov\n\n" +
                "Single pair:  lpb merge photo.jpg video.mp4 -p huawei\n" +
                "              (writes next to photo.jpg as photo_huawei.jpg)\n" +
                "Batch folder: lpb merge ./MyPhotos -p motionphoto -y\n" +
                "              (folder auto-detected by missing extension; -d/--dir also works)\n" +
                "              (writes ./MyPhotos/MyPhotos_motionphoto/)\n" +
                "Preview:      lpb merge -d ./MyPhotos --dry-run\n" +
                "All variants: lpb merge photo.jpg video.mp4 --all-variants\n" +
                "Key time:     lpb merge photo.jpg video.mp4 --key-timestamp 2.500\n" +
                "Wildcards:    not supported — pass a folder or explicit files\n" +
                "Formats:      lpb protocols")
            {
                filesArg,
                dirOpt, protocolOpt, outputOpt, formatOpt,
                namingOpt, parallelOpt, yesOpt, jsonOpt, dryRunOpt, verboseOpt,
                overwriteOpt, recursiveOpt, preserveSubdirsOpt, pairingOpt, afterOpt,
                allVariantsOpt, keyTimestampOpt, includeLiveOpt, preservationOpt, targetVersionOpt, unspecifiedDirectionOpt, keepEdgesOpt
            };

            cmd.SetAction(async (parseResult, cancellationToken) =>
            {
                var dir = parseResult.GetValue(dirOpt);

                // Auto-detect image/video from positional file arguments
                FileInfo? image = null;
                FileInfo? video = null;
                var files = parseResult.GetValue(filesArg);
                // System.CommandLine 会把未知选项当成位置参数（文件名）吞掉，提前识别避免误导性报错
                if (files is { Length: > 0 })
                {
                    // 通配符在 cmd/PowerShell 下原样传递（Git Bash 会先展开），统一给出友好提示
                    string? wildcard = files.FirstOrDefault(CliInputValidator.HasWildcard);
                    if (wildcard != null)
                    {
                        CliInputValidator.WriteWildcardNotSupported();
                        LocalInsights.Discard();
                        Environment.ExitCode = 1;
                        return;
                    }

                    string? unknown = files.FirstOrDefault(f => CliInputValidator.IsUnknownOption(f, ImageExtensions.Concat(VideoExtensions)));
                    if (unknown != null)
                    {
                        CliInputValidator.WriteUnknownOptionError(unknown, cmd);
                        LocalInsights.Discard();
                        Environment.ExitCode = 1;
                        return;
                    }
                }
                if (files is { Length: 2 })
                {
                    var resolved = ResolveImageVideo(files[0], files[1]);
                    if (resolved == null)
                    {
                        CliConsole.WriteErrorWithHint(
                            "Error: Cannot determine which file is the image and which is the video.",
                            "Pass one image (.jpg/.jpeg/.heic/.heif) and one video (.mp4/.mov), e.g. 'lpb merge photo.jpg video.mp4'.");
                        LocalInsights.Discard();
                        Environment.ExitCode = 1;
                        return;
                    }
                    var img = resolved.Value.Image;
                    var vid = resolved.Value.Video;
                    if (!CliInputValidator.ValidateInputFile(img) || !CliInputValidator.ValidateInputFile(vid))
                    {
                        LocalInsights.Discard();
                        Environment.ExitCode = 1;
                        return;
                    }
                    image ??= img;
                    video ??= vid;
                }
                else if (files is { Length: 1 })
                {
                    // 位置参数不带扩展名即自动识别为目录（批量模式，等价 -d/--dir）。
                    // 已存在的目录优先按目录处理，即使目录名含点（如 "My.Photos"）。
                    string p = files[0];
                    var folderStatus = CliInputValidator.ResolveFolderInput(
                        p, "images need .jpg/.jpeg/.heic/.heif, videos need .mp4/.mov", ref dir);
                    if (folderStatus == CliInputValidator.FolderInputStatus.NotFound)
                    {
                        LocalInsights.Discard();
                        Environment.ExitCode = 1;
                        return;
                    }
                    if (folderStatus == CliInputValidator.FolderInputStatus.NotFolder)
                    {
                        var source = new FileInfo(p);
                        if (!ImageExtensions.Contains(source.Extension) || !CliInputValidator.ValidateInputFile(source))
                        {
                            CliConsole.WriteErrorLine("Error: Provide an original live image, an image + video pair, or a folder.");
                            LocalInsights.Discard();
                            Environment.ExitCode = 1;
                            return;
                        }
                        image = source;
                    }
                }

                var protocolName = parseResult.GetValue(protocolOpt)!;
                var output = parseResult.GetValue(outputOpt);
                var formatName = parseResult.GetValue(formatOpt);
                var naming = parseResult.GetValue(namingOpt)!;
                // 用户是否显式传了 --naming（未传时按模式用默认值：单文件=suffix，批量=keep）
                // 注意：beta4 版 FindResultFor 会把带默认值的选项也物化成结果，无法据此判断"是否显式传入"，
                // 只能扫描命令行 token 判断。
                bool namingExplicit = parseResult.Tokens.Any(t =>
                    t.Value == "--naming" || t.Value == "-n"
                    || t.Value.StartsWith("--naming=", StringComparison.Ordinal)
                    || t.Value.StartsWith("-n=", StringComparison.Ordinal));
                var parallel = parseResult.GetValue(parallelOpt);
                var yes = parseResult.GetValue(yesOpt);
                var json = parseResult.GetValue(jsonOpt);
                var dryRun = parseResult.GetValue(dryRunOpt);
                var verbose = parseResult.GetValue(verboseOpt);
                var overwrite = parseResult.GetValue(overwriteOpt);
                var recursive = parseResult.GetValue(recursiveOpt);
                var preserveSubdirs = parseResult.GetValue(preserveSubdirsOpt);
                var pairing = parseResult.GetValue(pairingOpt)!;
                var after = parseResult.GetValue(afterOpt)!;
                var allVariants = parseResult.GetValue(allVariantsOpt);
                var keyTimestampText = parseResult.GetValue(keyTimestampOpt);
                long? keyTimestampUs = null;
                if (keyTimestampText != null)
                {
                    if (!CliInputValidator.TryParseKeyTimestamp(keyTimestampText, out long parsedUs))
                    {
                        CliConsole.WriteErrorWithHint(
                            $"Error: Invalid --key-timestamp '{keyTimestampText}'.",
                            "Use seconds (e.g. 2.500), mm:ss (e.g. 1:30.500) or hh:mm:ss (e.g. 0:01:30.500).");
                        LocalInsights.Discard();
                        Environment.ExitCode = 1;
                        return;
                    }
                    keyTimestampUs = parsedUs;
                }

                // 批量目录必须存在（-d/--dir 兜底）、输出路径不能是文件、并发数 1..64
                if (!CliInputValidator.ValidateInputDirectory(dir)
                    || !CliInputValidator.ValidateOutputDirectory(output)
                    || !CliInputValidator.ValidateParallel(parallel))
                {
                    if (json && dir != null && !Directory.Exists(dir.FullName))
                        PrintBatchJson(dir.FullName, output?.FullName ?? string.Empty, 0, 0, 0, new List<MergeJsonFileEntry>(),
                            scanDiagnostics: new[] { LivePhotoScanSupport.Failure(dir.FullName,
                                new IOException("The selected input directory is unavailable or cannot be accessed."),
                                "DirectoryEnumerationFailed", stage: ScanDiagnosticStage.Enumeration) }, scanStatus: "failed");
                    LocalInsights.Discard();
                    Environment.ExitCode = 1;
                    return;
                }

                string policyText = parseResult.GetValue(preservationOpt)!;
                if (policyText is not ("strict" or "best-effort" or "compatible"))
                {
                    CliConsole.WriteErrorLine("Error: --preservation must be compatible (default), best-effort, or strict.");
                    LocalInsights.Discard();
                    Environment.ExitCode = 1;
                    return;
                }
                var version = parseResult.GetValue(targetVersionOpt);
                string unspecifiedDirection=parseResult.GetValue(unspecifiedDirectionOpt)!;
                if(unspecifiedDirection is not ("reject" or "keep-stored")||(unspecifiedDirection=="keep-stored"&&dir is not null))
                {
                    CliConsole.WriteErrorLine("Error: --unspecified-image-orientation must be reject or keep-stored; keep-stored requires one explicit input, not a folder.");
                    LocalInsights.Discard();
                    Environment.ExitCode=1;return;
                }
                ProtocolNameResolver.TryResolveProtocol(protocolName, out int selectedProtocol);
                if (version is not null && (version == "default" ||
                        !ProtocolNameResolver.GetTargetVersions(selectedProtocol).Contains(version)))
                {
                    CliConsole.WriteErrorLine("Error: Invalid protocol or --target-version for selected protocol.");
                    LocalInsights.Discard();
                    Environment.ExitCode = 1;
                    return;
                }
                var candidate = new StructuredMergeOptions
                {
                    KeepVideoStabilizationEdges = parseResult.GetValue(keepEdgesOpt),
                    PreservationPolicy = policyText == "strict" ? PreservationPolicy.Strict : PreservationPolicy.BestEffort,
                    UnspecifiedImageOrientationHandling=unspecifiedDirection=="keep-stored"?UnspecifiedImageOrientationHandling.UseStoredPixels:UnspecifiedImageOrientationHandling.Reject
                };
                candidate = ApplyTargetVersion(candidate, version);
                bool includeLive = parseResult.GetValue(includeLiveOpt);
                if (parseResult.GetValue(allVariantsOpt) && version is not null)
                {
                    CliConsole.WriteErrorLine("Error: --target-version selects one target and cannot be combined with --all-variants.");
                    LocalInsights.Discard();
                    Environment.ExitCode = 1;
                    return;
                }
                Environment.ExitCode = await RunAsync(
                    image, video, dir, protocolName, output, formatName,
                    naming, namingExplicit, parallel, yes, json, dryRun, verbose,
                    overwrite, recursive, preserveSubdirs, pairing, after,
                    allVariants, keyTimestampUs,
                    candidate, includeLive, cancellationToken);
            });

            return cmd;
        }

        /// <summary>
        /// Auto-detect which of two files is the image and which is the video,
        /// based on extension. Returns null if the pair is ambiguous.
        /// </summary>
        private static (FileInfo Image, FileInfo Video)? ResolveImageVideo(string path1, string path2)
        {
            string ext1 = Path.GetExtension(path1);
            string ext2 = Path.GetExtension(path2);

            bool is1Image = ImageExtensions.Contains(ext1);
            bool is2Image = ImageExtensions.Contains(ext2);
            bool is1Video = VideoExtensions.Contains(ext1);
            bool is2Video = VideoExtensions.Contains(ext2);

            // Both are images or both are videos — ambiguous
            if (is1Image && is2Image) return null;
            if (is1Video && is2Video) return null;

            // One is image, one is video
            if (is1Image && is2Video) return (new FileInfo(path1), new FileInfo(path2));
            if (is1Video && is2Image) return (new FileInfo(path2), new FileInfo(path1));

            // Unknown extension(s)
            return null;
        }

        private static async Task<int> RunAsync(
            FileInfo? image, FileInfo? video, DirectoryInfo? dir,
            string protocolName, DirectoryInfo? output, string? formatName,
            string naming, bool namingExplicit, int parallel, bool yes, bool json, bool dryRun, bool verbose,
            bool overwrite, bool recursive, bool preserveSubdirs,
            string pairing, string after, bool allVariants, long? keyTimestampUs, StructuredMergeOptions candidate, bool includeLive, CancellationToken ct)
        {
            try
            {
                if (ct.IsCancellationRequested)
                {
                    if (json) PrintJson(new { command = "merge", status = "cancelled" });
                    else CliConsole.WriteErrorLine("Cancelled.");
                    return 130;
                }
                return await ProcessingPipelineRouter.RunAsync("merge", () => RunMergeAsync(
                    image, video, dir, protocolName, output, formatName, naming, namingExplicit,
                    parallel, yes, json, dryRun, verbose, overwrite, recursive, preserveSubdirs,
                    pairing, after, allVariants, keyTimestampUs, candidate, includeLive, ct));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                if (json)
                    PrintJson(new { command = "merge", status = "cancelled" });
                else
                    CliConsole.WriteErrorLine("Cancelled.");
                return 130;
            }
            catch (RebuiltPipelineNotReadyException exception)
            {
                if (json)
                    Console.WriteLine(JsonSerializer.Serialize(new { status = "failed", errorCode = "rebuilt_not_ready", operation = exception.Operation, error = exception.Message }));
                else
                    CliConsole.WriteErrorLine($"Error: {exception.Message}");
                return 1;
            }
        }

        private static async Task<int> RunMergeAsync(
            FileInfo? image, FileInfo? video, DirectoryInfo? dir,
            string protocolName, DirectoryInfo? output, string? formatName,
            string naming, bool namingExplicit, int parallel, bool yes, bool json, bool dryRun, bool verbose,
            bool overwrite, bool recursive, bool preserveSubdirs,
            string pairing, string after, bool allVariants, long? keyTimestampUs, StructuredMergeOptions candidate, bool includeLive, CancellationToken ct)
        {
            // ── --all-variants path ─────────────────────────────────
            if (allVariants)
            {
                if (dir != null)
                {
                    CliConsole.WriteErrorLine("Error: --all-variants only works with a single image+video pair (not --dir batch mode).");
                    LocalInsights.Discard();
                    return 1;
                }
                if (image == null)
                {
                    CliConsole.WriteErrorLine("Error: --all-variants requires an original live image or an image + video pair.");
                    LocalInsights.Discard();
                    return 1;
                }

                // Default output to the input image's directory (not cwd)
                string variantsParent = output?.FullName ?? Path.GetDirectoryName(image.FullName)!;
                if (!dryRun && !CliOutputDirectory.TryEnsure(variantsParent, json, "merge")) return 1;
                return await RunAllVariantsAsync(
                    image.FullName, video?.FullName ?? string.Empty, variantsParent, variantsParent,
                    parallel, dryRun, json, keyTimestampUs, candidate, ct);
            }

            // Validate: need either --image+--video or --dir
            bool isSingle = image != null;
            bool isBatch = dir != null;

            if (!isSingle && !isBatch)
            {
                CliConsole.WriteErrorLine("Error: Specify two files (image+video) for single-pair, or --dir for batch mode.");
                LocalInsights.Discard();
                return 1;
            }

            if (isSingle && isBatch)
            {
                CliConsole.WriteErrorWithHint(
                    "Error: Cannot use both single-pair and batch (--dir) mode.",
                    "Pass either a file pair (photo.jpg video.mp4) or a folder (./MyPhotos), not both.");
                LocalInsights.Discard();
                return 1;
            }

            if (keyTimestampUs.HasValue && isBatch)
            {
                CliConsole.WriteErrorLine("Error: --key-timestamp only works with a single image+video pair, not batch (--dir) mode.");
                LocalInsights.Discard();
                return 1;
            }

            // Resolve protocol
            if (!ProtocolNameResolver.TryResolveProtocol(protocolName, out int protocolIndex))
            {
                string[] protocolSuggestions = ["micro video", "microvideo", "motion photo", "motionphoto", "oppo", "vivo", "samsung", "huawei", "apple"];
                CliConsole.WriteErrorLine($"Error: Unknown protocol '{protocolName}'.{CliConsole.DidYouMean(protocolName, protocolSuggestions)} Use 'lpb protocols' to list available.");
                LocalInsights.Discard();
                return 1;
            }

            // Resolve format
            int formatIndex = ProtocolFormatMatrix.GetDefaultFormat(protocolIndex);
            if (formatName != null)
            {
                if (!ProtocolNameResolver.TryResolveFormat(formatName, out formatIndex))
                {
                    string[] validFormats = ["jpg+mp4", "jpg+mov", "heic+mp4", "heic+mov", "heic+mp4-h265"];
                    var matches = validFormats
                        .Where(v => v.StartsWith(formatName.Trim(), StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    CliConsole.WriteErrorLine(
                        matches.Count > 0
                            ? $"Error: Unknown format '{formatName}'. Did you mean: {string.Join(", ", matches)}?"
                            : $"Error: Unknown format '{formatName}'. Valid: {string.Join(", ", validFormats)}");
                    LocalInsights.Discard();
                    return 1;
                }

                if (!ProtocolFormatMatrix.IsAvailable(protocolIndex, formatIndex))
                {
                    string available = string.Join(", ", ProtocolFormatMatrix
                        .GetAvailableFormats(protocolIndex)
                        .Select(f => ProtocolFormatMatrix.FormatNames[f]));
                    CliConsole.WriteErrorLine($"Error: Format '{formatName}' is not available for protocol '{protocolName}'. Available: {available}");
                    LocalInsights.Discard();
                    return 1;
                }
            }

            // 用户未显式传 --naming 时按模式给默认值：
            //   单文件合成 → suffix（输出默认在照片原目录，加协议后缀避免覆盖源文件；仍可用 --naming 改）
            //   批量合成   → keep（输出默认进独立子文件夹，文件名不变不会重名，协议后缀体现在文件夹名）
            if (!namingExplicit)
                naming = isSingle ? "suffix" : "keep";

            // Resolve naming rule
            int namingRuleIndex = 0;
            string? customPattern = null;
            if (naming.Equals("keep", StringComparison.OrdinalIgnoreCase))
                namingRuleIndex = 0;
            else if (naming.Equals("suffix", StringComparison.OrdinalIgnoreCase))
                namingRuleIndex = 1;
            else if (naming.StartsWith("custom:", StringComparison.OrdinalIgnoreCase))
            {
                namingRuleIndex = 2;
                customPattern = naming.Substring(7);
                if (string.IsNullOrWhiteSpace(customPattern))
                {
                    CliConsole.WriteErrorWithHint(
                        "Error: custom: naming template cannot be empty.",
                        "Example: -n \"custom:{name}_{protocol}_{date:yyyy-MM-dd}\"");
                    LocalInsights.Discard();
                    return 1;
                }
            }
            else
            {
                CliConsole.WriteErrorLine($"Error: Unknown naming rule '{naming}'. Valid: keep, suffix, custom:<pattern>{CliConsole.DidYouMean(naming, ["keep", "suffix", "custom:TEMPLATE"])}");
                LocalInsights.Discard();
                return 1;
            }

            // Resolve pairing method
            bool useCid = pairing.Equals("cid", StringComparison.OrdinalIgnoreCase);
            bool useVivo = pairing.Equals("vivo", StringComparison.OrdinalIgnoreCase);
            bool useName = pairing.Equals("name", StringComparison.OrdinalIgnoreCase);
            if (!useName && !useCid && !useVivo)
            {
                CliConsole.WriteErrorLine($"Error: Unknown pairing method '{pairing}'. Valid: name, cid, vivo{CliConsole.DidYouMean(pairing, ["name", "cid", "vivo"])}");
                LocalInsights.Discard();
                return 1;
            }

            // Resolve after-completion action
            string? afterMoveDir = null;
            bool afterRecycle = false;
            if (after.StartsWith("move:", StringComparison.OrdinalIgnoreCase))
            {
                afterMoveDir = after.Substring(5);
                if (string.IsNullOrWhiteSpace(afterMoveDir))
                {
                    CliConsole.WriteErrorWithHint(
                        "Error: --after move: requires a non-empty folder path.",
                        "Example: --after \"move:./Archived\"");
                    LocalInsights.Discard();
                    return 1;
                }
            }
            else if (after.Equals("recycle", StringComparison.OrdinalIgnoreCase))
                afterRecycle = true;
            else if (!after.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                CliConsole.WriteErrorLine($"Error: Unknown after-completion action '{after}'. Valid: none, move:<dir>, recycle{CliConsole.DidYouMean(after, ["none", "move:PATH", "recycle"])}");
                LocalInsights.Discard();
                return 1;
            }

            // Resolve output directory:
            //   未显式传 -o 时 —— 单文件模式默认输出到照片（图片）所在目录，以照片为准
            //   （照片和视频可能不在同一文件夹）；批量模式默认在输入目录下新建
            //   {输入目录名}_{协议后缀} 子文件夹（如 ./MyPhotos/MyPhotos_motionphoto/）。
            string outputDir = output?.FullName ?? (isSingle
                ? Path.GetDirectoryName(image!.FullName)!
                : DefaultBatchOutputDirectory(dir!.FullName, protocolIndex));
            string tempDir = Path.Combine(outputDir, "Temp");

            // Print summary
            string protoDisplay = ProtocolNameResolver.GetProtocolDisplayName(protocolIndex);
            string fmtDisplay = ProtocolFormatMatrix.FormatNames[formatIndex];

            // 命令层日志：完整有效配置，让日志能还原"当时跑了什么命令、什么参数"。
            LogService.Merge(
                $"Command config: mode={(isSingle ? "single" : "batch")} " +
                $"protocol={protoDisplay}({protocolIndex}) format={fmtDisplay}({formatIndex}) " +
                $"naming={naming} output={outputDir} overwrite={overwrite} dryRun={dryRun} " +
                $"keyTimestamp={(keyTimestampUs.HasValue ? $"{keyTimestampUs.Value / 1_000_000.0:F3}s" : "auto")}");
            if (isBatch)
                LogService.Merge(
                    $"Batch: dir={dir!.FullName} pairing={pairing} parallel={parallel} recursive={recursive} " +
                    $"preserveSubdirs={preserveSubdirs} after={after}");
            else
                LogService.Merge($"Sources: image={image!.FullName}, video={(video?.FullName ?? string.Empty)}");

            if (!json)
            {
                // 双文件合成：图片/视频两个文件名放到最顶部（含扩展名），不再重复打印全路径
                if (isSingle)
                {
                    CliConsole.WriteFieldRgb("Image", Path.GetFileName(image!.FullName), width: 10, valueColor: CliConsole.PathGreen);
                    CliConsole.WriteFieldRgb("Video", Path.GetFileName((video?.FullName ?? string.Empty)), width: 10, valueColor: CliConsole.PathGreen);
                }
                CliConsole.WriteField("Protocol", protoDisplay, width: 10, valueColor: CliConsole.Highlight);
                CliConsole.WriteField("Format", fmtDisplay, width: 10, valueColor: CliConsole.Highlight);
                if (isBatch)
                    CliConsole.WriteField("Pairing", pairing, width: 10, valueColor: CliConsole.Highlight);
                CliConsole.WriteFieldRgb("Output", outputDir, width: 10, valueColor: CliConsole.PathGreen);
            }

            if (isSingle)
            {
                if (!json)
                {
                    if (keyTimestampUs.HasValue)
                        CliConsole.WriteField("Key photo", $"{keyTimestampUs.Value / 1_000_000.0:F3}s (custom)",
                            width: 10, valueColor: CliConsole.Highlight);
                    else
                        CliConsole.WriteField("Key photo", "auto (from source video)", width: 10, valueColor: CliConsole.Highlight);
                }

                // 预估最终输出文件名（与 Runner 内部逻辑一致：按目标与输出格式能力决定 JPG/HEIC 扩展名），
                // 让用户在确认前知道会生成哪个文件。
                string outputName = LivePhotoMergeService.CreateOutputFileName(
                    Path.GetFileNameWithoutExtension(image!.FullName),
                    protocolIndex, image!.FullName, formatIndex, namingRuleIndex,
                    customPattern: namingRuleIndex == 2 ? customPattern : null,
                    taskIndex: namingRuleIndex == 2 ? 1 : null);
                string estimatedOutput = Path.Combine(outputDir, outputName);
                if (!json)
                    CliConsole.WriteFieldRgb("Planned", Path.GetFileName(estimatedOutput), width: 10, valueColor: CliConsole.PathGreen);

                if (dryRun)
                {
                    LogService.Merge("DRY RUN: would merge 1 pair.");
                    if (json) PrintSingleJson(image!.FullName, (video?.FullName ?? string.Empty), estimatedOutput, "would-merge");
                    else
                    {
                        Console.Write("[DRY RUN] Would merge ");
                        CliConsole.Write("1", CliConsole.Highlight);
                        Console.WriteLine(" pair.");
                    }
                    return 0;
                }

                if (!yes && !json)
                {
                    Console.Write("Proceed? [Y/n] ");
                    var key = Console.ReadLine();
                    if (ct.IsCancellationRequested)
                    {
                        CliConsole.WriteLine("Cancelled.", CliConsole.Muted);
                        LocalInsights.Discard();
                        return 130;
                    }
                    if (key is null ||
                        string.Equals(key, "n", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(key, "no", StringComparison.OrdinalIgnoreCase))
                    {
                        CliConsole.WriteLine("Cancelled.", CliConsole.Muted);
                        LocalInsights.Discard();
                        return 0;
                    }
                }

                // 确认通过后才创建目录，dry-run / 取消不产生任何副作用
                if (!CliOutputDirectory.TryEnsure(outputDir, json, "merge")) return 1;
                return await MergeSinglePairAsync(
                    image!.FullName, (video?.FullName ?? string.Empty), outputDir, tempDir,
                    protocolIndex, formatIndex, namingRuleIndex, customPattern,
                    keyTimestampUs, overwrite, verbose, json, candidate, ct, afterMoveDir, afterRecycle);
            }
            else
            {
                return await MergeBatchAsync(
                    dir!.FullName, outputDir,
                    protocolIndex, formatIndex, namingRuleIndex, customPattern,
                    parallel, yes, json, dryRun, verbose,
                    overwrite, preserveSubdirs, pairing, recursive,
                    afterMoveDir, afterRecycle, candidate, includeLive, ct);
            }
        }

        // 批量模式默认输出目录：在输入目录下新建 {输入目录名}_{协议后缀} 子文件夹。
        // 例: merge -d ./MyPhotos -p motionphoto → ./MyPhotos/MyPhotos_motionphoto/
        private static string DefaultBatchOutputDirectory(string inputDir, int protocolIndex)
        {
            string dirName = Path.GetFileName(inputDir.TrimEnd(
                Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrEmpty(dirName))
                dirName = "output"; // 盘符根目录等极端情况
            string suffix = LivePhotoMergeService.GetProtocolSuffixName(protocolIndex) ?? "livephoto";
            return Path.Combine(inputDir, $"{dirName}_{suffix}");
        }

        private static async Task<int> MergeSinglePairAsync(
            string imagePath, string videoPath, string outputDir, string tempDir,
            int protocolIndex, int formatIndex, int namingRuleIndex, string? customPattern,
            long? keyTimestampUs, bool overwrite, bool verbose, bool json,
            StructuredMergeOptions candidate, CancellationToken ct, string? afterMoveDir, bool afterRecycle)
        {
            // 放 try 外：catch 里也要记录文件名（baseName 在 catch 作用域不可见）
            string baseName = Path.GetFileNameWithoutExtension(imagePath);
            try
            {
                var options = new LivePhotoMergeRunOptions
                {
                    StructuredOptions = candidate,
                    UnspecifiedImageOrientationHandling=candidate.UnspecifiedImageOrientationHandling,
                    OutputDirectory = outputDir,
                    OutputProfile = LivePhotoBox.Services.ProductSelectionAdapter.Merge(protocolIndex, formatIndex),
                    NamingRuleIndex = namingRuleIndex,
                    CustomNamingPattern = customPattern,
                    KeyPhotoTimestampUs = keyTimestampUs,
                    CaptureSourceAction = afterMoveDir is not null || afterRecycle,
                    OverwriteExisting = overwrite,
                };

                if (verbose && !json)
                    Console.WriteLine($"Starting merge: {Path.GetFileName(imagePath)}...");

                var capability = ProductCapabilityQuery.Query(options.OutputProfile!);
                if (!json) Console.WriteLine($"Preparation capability: {capability.Diagnostic}");
                var outcome = await LivePhotoMergeRunnerService.ProcessSinglePairWithOutcomeAsync(
                    imagePath, videoPath, baseName, taskIndex: 1,
                    options, tempDir, ct);

                var afterAction = outcome.IsSuccess && (afterMoveDir is not null || afterRecycle)
                    ? ApplySourceAction(imagePath, videoPath, outcome, afterMoveDir, ct) : null;
                if (outcome.IsSuccess)
                {
                    if (json) PrintJson(ProjectSingleOutcome(imagePath, videoPath, outcome, capability, afterAction));
                    else
                    {
                        CliConsole.WriteLine("Done", CliConsole.Success);
                        PrintOutcome(outcome);
                    }
                    if (afterAction?.Status == "failed") { if (!json) CliConsole.WriteErrorLine("Source post-processing failed: " + afterAction.Reason); return 1; }
                    return afterAction?.Status == "cancelled" ? 130 : 0;
                }
                else
                {
                    if (json) PrintJson(ProjectSingleOutcome(imagePath, videoPath, outcome, capability));
                    else { CliConsole.WriteErrorLine($"{OutcomeStatus(outcome)}  {Path.GetFileName(imagePath)}  {outcome.Details}"); PrintOutcome(outcome); }
                    return outcome.ExitCode;
                }
            }
            catch (OperationCanceledException)
            {
                if (json) PrintSingleJson(imagePath, videoPath, "", "cancelled");
                else CliConsole.WriteErrorLine("Cancelled.");
                return 130;
            }
            catch (Exception ex)
            {
                LocalInsights.RecordFailure(LocalInsights.Describe(ex, "Merge"));
                LogService.Error($"Merge failed for {baseName}: {ex.Message}", ex, LogSource.Merge);
                if (json) PrintSingleJson(imagePath, videoPath, "", "failed", reason: $"{ex.GetType().Name}: {ex.Message}");
                else
                {
                    CliConsole.WriteErrorLine($"ERROR: {ex.GetType().Name}: {ex.Message}");
                    if (verbose) Console.Error.WriteLine(ex.StackTrace);
                }
                return 1;
            }
        }

        private static async Task<int> MergeBatchAsync(
            string inputDir, string outputDir,
            int protocolIndex, int formatIndex, int namingRuleIndex, string? customPattern,
            int parallel, bool yes, bool json, bool dryRun, bool verbose,
            bool overwrite, bool preserveSubdirs, string pairing, bool recursive,
            string? afterMoveDir, bool afterRecycle, StructuredMergeOptions candidate, bool includeLive, CancellationToken ct)
        {
            // 1. Scan — using unified LivePhotoMergeScanService.ScanAsync
            if (!json)
            {
                if (CliConsole.UseColor)
                {
                    CliConsole.Write("Scanning".PadRight(10), CliConsole.Accent);
                    Console.Write(": ");
                    CliConsole.Write(inputDir, CliConsole.PathGreen);
                    Console.Write(" ... ");
                }
                else
                {
                    Console.Write($"{"Scanning".PadRight(10)}: {inputDir} ... ");
                }
            }

            PairingMode pairingMode = pairing.ToLowerInvariant() switch
            {
                "cid" => PairingMode.Cid,
                "vivo" => PairingMode.Vivo,
                _ => PairingMode.Name
            };

            var scanOptions = new MergeScanOptions
            {
                InputDirectory = inputDir,
                Mode = pairingMode,
                Recursive = recursive,
                ExcludedDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(outputDir))
            };

            var scanResult = await LivePhotoMergeScanService.ScanAsync(scanOptions, ct).ConfigureAwait(false);

            var scanDiagnostics = scanResult.Diagnostics.ToList();
            if (scanResult.Status == ScanOperationStatus.Cancelled)
            {
                if (json) PrintBatchJson(inputDir, outputDir, 0, 0, 0, new List<MergeJsonFileEntry>(),
                    scanDiagnostics: scanDiagnostics, scanStatus: "cancelled");
                else CliConsole.WriteErrorLine("Scan cancelled; no processing started.");
                return 130;
            }
            var allPairs = new List<(string ImagePath, string VideoPath, string BaseName)>();

            foreach (var pair in scanResult.Pairs)
            {
                allPairs.Add((pair.ImagePath, pair.VideoPath, pair.BaseName));
            }

            if (includeLive && scanResult.StandaloneImagePaths.Count > 0)
            {
                var inspector = new SourceInspector();
                foreach (var imgPath in scanResult.StandaloneImagePaths)
                {
                    try
                    {
                        if (ct.IsCancellationRequested)
                        {
                            if (json) PrintBatchJson(inputDir, outputDir, 0, 0, 0, new List<MergeJsonFileEntry>(),
                                scanDiagnostics: scanDiagnostics, scanStatus: "cancelled");
                            else CliConsole.WriteErrorLine("Scan cancelled; no processing started.");
                            return 130;
                        }
                        var inspection = await NativeMediaService.TryInspectMediaWithPlanAsync(imgPath, cancellationToken: ct).ConfigureAwait(false);
                        if (inspection.Failure is OperationCanceledException)
                        {
                            if (json) PrintBatchJson(inputDir, outputDir, 0, 0, 0, new List<MergeJsonFileEntry>(),
                                scanDiagnostics: scanDiagnostics, scanStatus: "cancelled");
                            else CliConsole.WriteErrorLine("Scan cancelled; no processing started.");
                            return 130;
                        }
                        if (inspection.Failure is { } inspectionFailure)
                        { scanDiagnostics.Add(LivePhotoScanSupport.Failure(imgPath, inspectionFailure)); continue; }
                        using var inspected = inspection.Source!;
                        var facts = inspected.Facts;
                        if (facts.PrimaryImage?.IsPresent == true &&
                            facts.MotionVideo?.IsPresent == true &&
                            facts.Protocol != SourceProtocol.NonLive &&
                            facts.Protocol != SourceProtocol.Unknown)
                        {
                            allPairs.Add((imgPath, string.Empty, Path.GetFileNameWithoutExtension(imgPath)));
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        if (json) PrintBatchJson(inputDir, outputDir, 0, 0, 0, new List<MergeJsonFileEntry>(),
                            scanDiagnostics: scanDiagnostics, scanStatus: "cancelled");
                        else CliConsole.WriteErrorLine("Scan cancelled; no processing started.");
                        return 130;
                    }
                    catch (Exception ex) when (LivePhotoScanSupport.IsInputFailure(ex))
                    {
                        scanDiagnostics.Add(LivePhotoScanSupport.Failure(imgPath, ex));
                    }
                    catch (Exception ex) when (LivePhotoScanSupport.CanReportOperationFailure(ex))
                    {
                        scanDiagnostics.Add(LivePhotoScanSupport.Failure(imgPath, ex, "ScanOperationFailed", stage: ScanDiagnosticStage.Capability));
                        if (json) PrintBatchJson(inputDir, outputDir, 0, 0, 0, new List<MergeJsonFileEntry>(),
                            scanDiagnostics: scanDiagnostics, scanStatus: "failed");
                        else CliConsole.WriteErrorLine($"Scan failed; no processing started: {ex.Message}");
                        return 1;
                    }
                }
            }

            var scanSummary = new
            {
                pairsCount = scanResult.Pairs.Count,
                standaloneImagesCount = scanResult.StandaloneImagesCount,
                standaloneVideosCount = scanResult.StandaloneVideosCount,
                diagnosticsCount = scanDiagnostics.Count,
                isPartial = scanResult.IsPartial
            };
            string scanStatus = scanResult.Status.ToString().ToLowerInvariant();
            bool hasScanErrors = scanResult.Status == ScanOperationStatus.Failed || scanDiagnostics.Any(d => d.Severity == ScanDiagnosticSeverity.Error);
            if (scanDiagnostics.Count > 0) LocalInsights.RecordScanIssues(scanDiagnostics);

            if (!json)
            {
                Console.WriteLine();
                CliConsole.Write(scanResult.Pairs.Count.ToString(), CliConsole.Highlight);
                Console.Write($" pairs ({pairing}), ");
                CliConsole.Write(scanResult.StandaloneImagesCount.ToString(), CliConsole.Highlight);
                Console.Write(" standalone images, ");
                CliConsole.Write(scanResult.StandaloneVideosCount.ToString(), CliConsole.Highlight);
                Console.Write(" standalone videos, ");
                CliConsole.Write(scanDiagnostics.Count.ToString(), CliConsole.Highlight);
                Console.WriteLine(" diagnostics");

                if (scanDiagnostics.Count > 0)
                {
                    foreach (var diag in scanDiagnostics)
                    {
                        var color = diag.Severity switch
                        {
                            ScanDiagnosticSeverity.Error => CliConsole.Error,
                            ScanDiagnosticSeverity.Warning => CliConsole.Highlight,
                            _ => CliConsole.Muted
                        };
                        CliConsole.Write($"  [{diag.Severity}] ", color);
                        Console.WriteLine($"{Path.GetFileName(diag.PrimaryPath)}: {diag.Summary}");
                    }
                }
            }

            if (allPairs.Count == 0)
            {
                if (json)
                    PrintBatchJson(inputDir, outputDir, 0, 0, 0, new List<MergeJsonFileEntry>(),
                        scanDiagnostics: scanDiagnostics, scanSummary: scanSummary, scanStatus: scanStatus);
                else
                {
                    if (scanDiagnostics.Count > 0)
                    {
                        Console.WriteLine();
                        CliConsole.WriteLine("Scan diagnostics:", CliConsole.Muted);
                        foreach (var diag in scanDiagnostics)
                        {
                            var color = diag.Severity switch
                            {
                                ScanDiagnosticSeverity.Error => CliConsole.Error,
                                ScanDiagnosticSeverity.Warning => CliConsole.Highlight,
                                _ => CliConsole.Muted
                            };
                            CliConsole.Write($"  [{diag.Severity}] ", color);
                            Console.WriteLine($"{Path.GetFileName(diag.PrimaryPath)}: {diag.Summary}");
                        }
                    }
                    CliConsole.WriteErrorLine("No image+video pairs found. Nothing to do.");
                }
                return hasScanErrors ? 1 : 0;
            }

            // 3. Build task list
            var tasks = new List<CliMergeTask>(allPairs.Count);
            var jsonFiles = new List<MergeJsonFileEntry>();
            for (int i = 0; i < allPairs.Count; i++)
            {
                var p = allPairs[i];
                tasks.Add(new CliMergeTask
                {
                    Index = i + 1,
                    SelectionScope = scanResult.Pairs.FirstOrDefault(pair => string.Equals(pair.ImagePath, p.ImagePath, StringComparison.OrdinalIgnoreCase))?.SelectionScope,
                    ImagePath = p.ImagePath,
                    SelectionIntent = string.IsNullOrEmpty(p.VideoPath)
                        ? SelectionIntent.SourceRelationship
                        : pairing switch { "cid" => SelectionIntent.AppleIdentity, "vivo" => SelectionIntent.VivoIdentity, _ => SelectionIntent.UserComposition },
                    VideoPath = p.VideoPath,
                    BaseName = p.BaseName,
                });
                if (json)
                {
                    jsonFiles.Add(new MergeJsonFileEntry
                    {
                        Image = p.ImagePath,
                        Video = p.VideoPath,
                        Name = p.BaseName,
                        Status = dryRun ? "would-merge" : "pending",
                    });
                }
            }

            // 4. Dry run
            if (dryRun)
            {
                LogService.Merge($"DRY RUN: would merge {tasks.Count} pairs.");
                if (json)
                    PrintBatchJson(inputDir, outputDir, tasks.Count, 0, 0, jsonFiles,
                        scanDiagnostics: scanDiagnostics, scanSummary: scanSummary, scanStatus: scanStatus);
                else
                {
                    Console.WriteLine();
                    Console.Write("[DRY RUN] Would merge ");
                    CliConsole.Write(tasks.Count.ToString(), CliConsole.Highlight);
                    Console.WriteLine(" pairs:");
                    foreach (var t in tasks)
                    {
                        CliConsole.Write($"#{t.Index}", CliConsole.Highlight);
                        Console.Write("  ");
                        CliConsole.Write(Path.GetFileName(t.ImagePath), CliConsole.PathGreen);
                        if (!string.IsNullOrEmpty(t.VideoPath))
                        {
                            Console.Write("  +  ");
                            CliConsole.Write(Path.GetFileName(t.VideoPath), CliConsole.PathGreen);
                        }
                        Console.WriteLine();
                    }
                    if (scanDiagnostics.Count > 0)
                    {
                        Console.WriteLine();
                        CliConsole.WriteLine("Scan diagnostics:", CliConsole.Muted);
                        foreach (var diag in scanDiagnostics)
                        {
                            var color = diag.Severity switch
                            {
                                ScanDiagnosticSeverity.Error => CliConsole.Error,
                                ScanDiagnosticSeverity.Warning => CliConsole.Highlight,
                                _ => CliConsole.Muted
                            };
                            CliConsole.Write($"  [{diag.Severity}] ", color);
                            Console.WriteLine($"{Path.GetFileName(diag.PrimaryPath)}: {diag.Summary}");
                        }
                    }
                }
                return hasScanErrors ? 1 : 0;
            }

            // 5. Confirmation（交互模式先列出匹配对，确认后再处理；-y / --json 静默跳过）
            if (!yes && !json)
            {
                Console.WriteLine();
                Console.Write("Matched ");
                CliConsole.Write(tasks.Count.ToString(), CliConsole.Highlight);
                Console.WriteLine(" pairs:");
                foreach (var t in tasks)
                {
                    Console.Write("  ");
                    CliConsole.Write($"#{t.Index}", CliConsole.Highlight);
                    Console.Write("  ");
                    CliConsole.Write(Path.GetFileName(t.ImagePath), CliConsole.PathGreen);
                    Console.Write("  +  ");
                    CliConsole.Write(Path.GetFileName(t.VideoPath), CliConsole.PathGreen);
                    Console.WriteLine();
                }
                Console.Write("\nMerge ");
                CliConsole.Write(tasks.Count.ToString(), CliConsole.Highlight);
                Console.Write(" pairs? [Y/n] ");
                var key = Console.ReadLine();
                if (ct.IsCancellationRequested)
                {
                    CliConsole.WriteLine("Cancelled.", CliConsole.Muted);
                    LocalInsights.Discard();
                    return 130;
                }
                if (key is null ||
                    string.Equals(key, "n", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(key, "no", StringComparison.OrdinalIgnoreCase))
                {
                    CliConsole.WriteLine("Cancelled.", CliConsole.Muted);
                    LocalInsights.Discard();
                    return 0;
                }
            }

            // 6. Run batch（实际处理前才创建输出目录，dry-run / 取消不产生副作用）
            if (!CliOutputDirectory.TryEnsure(outputDir, json, "merge")) return 1;
            if (!json)
            {
                Console.Write("\nProcessing ");
                CliConsole.Write(tasks.Count.ToString(), CliConsole.Highlight);
                Console.Write(" pairs (parallel=");
                CliConsole.Write(parallel.ToString(), CliConsole.Highlight);
                Console.WriteLine(")...");
                Console.WriteLine();
            }

            var options = new LivePhotoMergeRunOptions
            {
                StructuredOptions = candidate,
                UnspecifiedImageOrientationHandling=candidate.UnspecifiedImageOrientationHandling,
                OutputDirectory = outputDir,
                OutputProfile = LivePhotoBox.Services.ProductSelectionAdapter.Merge(protocolIndex, formatIndex),
                NamingRuleIndex = namingRuleIndex,
                CustomNamingPattern = customPattern,
                MaxDegreeOfParallelism = parallel,
                OverwriteExisting = overwrite,
                CaptureSourceAction = afterMoveDir is not null || afterRecycle,
                PreserveSubfolders = preserveSubdirs,
                InputDirectory = preserveSubdirs ? inputDir : null,
            };

            int ok = 0, fail = 0;
            var pause = new ManualResetEventSlim(true);
            var capability = ProductCapabilityQuery.Query(options.OutputProfile!);
            if (!json) Console.WriteLine($"Preparation capability: {capability.Diagnostic}");
            foreach (var entry in jsonFiles) entry.Capability = capability;

            try
            {
            await LivePhotoMergeRunnerService.RunWithOutcomesAsync(
                tasks,
                options,
                pause,
                ct,
                onTaskStarted: task =>
                {
                    if (verbose && !json)
                        Console.Write($"[{task.Index}/{tasks.Count}] {Path.GetFileName(task.ImagePath)} ... ");
                },
                onTaskCompleted: (task, outcome, completed) =>
                {
                    ((CliMergeTask)task).Outcome = outcome;
                    bool success = outcome.IsSuccess;
                    string details = outcome.Details;
                    task.Status = outcome.Status == ProductOperationStatus.Cancelled ? ProcessStatus.Cancelled : success ? ProcessStatus.Success : ProcessStatus.Failed;
                    task.Details = outcome.Details;
                    var entry = json ? jsonFiles[task.Index - 1] : null;
                    if (entry != null) { entry.Outcome = outcome; entry.Output = CommittedPath(outcome); entry.HistoryWarning = outcome.HistoryWarning; entry.NotCarried = outcome.NotCarried; }
                    if (!json) PrintOutcome(outcome);
                    if (outcome.Status == ProductOperationStatus.Cancelled)
                    {
                        if (entry != null) { entry.Status = "cancelled"; entry.Reason = details; }
                        return;
                    }
                    if (success)
                    {
                        Interlocked.Increment(ref ok);
                        if (entry != null) entry.Status = "merged";
                        if (!json)
                        {
                            if (verbose)
                                CliConsole.WriteLine("SUCCESS", CliConsole.Success);
                            else
                            {
                                Console.Write($"[{completed}/{tasks.Count}] ");
                                CliConsole.Write("SUCCESS  ", CliConsole.Success);
                                Console.WriteLine(Path.GetFileName(task.ImagePath));
                            }
                        }
                    }
                    else
                    {
                        Interlocked.Increment(ref fail);
                        if (entry != null) { entry.Status = OutcomeStatus(outcome); entry.Reason = details; }
                        if (!json)
                        {
                            if (verbose)
                                CliConsole.WriteLine($"FAIL ({details})", CliConsole.Error);
                            else
                            {
                                Console.Write($"[{completed}/{tasks.Count}] ");
                                CliConsole.Write("FAIL  ", CliConsole.Error);
                                Console.WriteLine($"{Path.GetFileName(task.ImagePath)}  ({details})");
                            }
                        }
                    }
                });
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                foreach (var entry in jsonFiles.Where(entry => entry.Status == "pending")) entry.Status = "unprocessed";
                if (json) PrintBatchJson(inputDir, outputDir, tasks.Count, ok, fail, jsonFiles,
                    afterFailed: 0, afterCancelled: true,
                    scanDiagnostics: scanDiagnostics, scanSummary: scanSummary, scanStatus: "cancelled");
                else CliConsole.WriteErrorLine($"Cancelled: {ok} succeeded, {fail} failed.");
                return 130;
            }
            catch (Exception ex) when (LivePhotoScanSupport.CanReportOperationFailure(ex))
            {
                foreach (var entry in jsonFiles.Where(entry => entry.Status == "pending")) entry.Status = "unprocessed";
                scanDiagnostics.Add(LivePhotoScanSupport.Failure(inputDir, ex, "BatchSafetyFailed"));
                LocalInsights.RecordFailure(LocalInsights.Describe(ex, "Preparation"));
                LocalInsights.SetTaskStatus("PreparationFailed");
                if (json) PrintBatchJson(inputDir, outputDir, tasks.Count, ok, fail, jsonFiles,
                    scanDiagnostics: scanDiagnostics, scanSummary: scanSummary, scanStatus: scanStatus);
                else CliConsole.WriteErrorLine($"Processing stopped; input protection was not bypassed: {ex.Message}");
                return 1;
            }

            if (ct.IsCancellationRequested || tasks.Any(task => task.Status == ProcessStatus.Cancelled))
            {
                foreach (var entry in jsonFiles.Where(entry => entry.Status == "pending")) entry.Status = "unprocessed";
                if (json) PrintBatchJson(inputDir, outputDir, tasks.Count, ok, fail, jsonFiles,
                    afterFailed: 0, afterCancelled: true,
                    scanDiagnostics: scanDiagnostics, scanSummary: scanSummary, scanStatus: "cancelled");
                else CliConsole.WriteErrorLine($"Cancelled: {ok} succeeded, {fail} failed.");
                return 130;
            }

            // Keep conversion receipts separate from source post-processing.
            int afterFailed = 0;
            bool afterCancelled = false;
            if (!string.IsNullOrEmpty(afterMoveDir) || afterRecycle)
            {
                foreach (var task in tasks.Where(t => t.Status == ProcessStatus.Success))
                {
                    var action = ApplySourceAction(task.ImagePath, task.VideoPath, task.Outcome!, afterMoveDir, ct);
                    if (json) jsonFiles[task.Index - 1].AfterAction = action;
                    if (action.Status == "failed")
                    {
                        afterFailed++;
                        if (!json) CliConsole.WriteErrorLine($"WARN: Source {action.Action} failed for '{Path.GetFileName(task.ImagePath)}': {action.Reason}");
                    }
                    if (action.Status == "cancelled") { afterCancelled = true; break; }
                }
            }

            // 8. Summary
            if (json)
                PrintBatchJson(inputDir, outputDir, tasks.Count, ok, fail, jsonFiles, afterFailed, afterCancelled,
                    scanDiagnostics: scanDiagnostics, scanSummary: scanSummary, scanStatus: scanStatus);
            else
            {
                Console.WriteLine();
                CliConsole.Write("Done: ", CliConsole.Success);
                CliConsole.Write(ok.ToString(), CliConsole.Highlight);
                Console.Write(" SUCCESS, ");
                CliConsole.Write(fail.ToString(), CliConsole.Highlight);
                Console.Write(" FAIL, ");
                CliConsole.Write(tasks.Count.ToString(), CliConsole.Highlight);
                Console.WriteLine(" total");
                if (afterFailed > 0) CliConsole.WriteErrorLine($"Source post-processing failed for {afterFailed} pair(s); converted outputs are retained.");
                if (afterCancelled) CliConsole.WriteErrorLine("Source post-processing cancelled; converted outputs are retained.");
            }
            return afterCancelled ? 130 : (fail > 0 || afterFailed > 0 || hasScanErrors) ? 1 : 0;
        }

        internal sealed class SourceActionFile
        {
            public required string Source { get; init; }
            public string? Destination { get; set; }
            public string Status { get; set; } = "pending";
        }

        internal sealed class SourceActionResult
        {
            public required string Action { get; init; }
            public string Status { get; set; } = "pending";
            public string Reason { get; set; } = "";
            public required SourceActionFile[] Files { get; init; }
        }

        internal static SourceActionResult ApplySourceAction(
            string imagePath, string videoPath, ProductOperationOutcome outcome, string? moveDirectory, CancellationToken ct)
        {
            var paths = new[] { imagePath, videoPath }.Where(p => !string.IsNullOrEmpty(p))
                .Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var result = new SourceActionResult
            {
                Action = moveDirectory is null ? "recycle" : "move",
                Files = paths.Select(path => new SourceActionFile
                {
                    Source = path
                }).ToArray()
            };
            bool recordedInProcessor = false;
            try
            {
                if (moveDirectory is not null)
                {
                    moveDirectory = Path.GetFullPath(moveDirectory);
                    foreach (var file in result.Files) file.Destination = Path.Combine(moveDirectory, Path.GetFileName(file.Source));
                }
                var processing = ProductSourcePostProcessor.ProcessAsync(outcome, paths, moveDirectory is not null,
                    moveDirectory, ct, (path, status) =>
                    {
                        var file = result.Files.Single(f => string.Equals(f.Source, path, StringComparison.OrdinalIgnoreCase));
                        file.Status = status;
                    }).GetAwaiter().GetResult();
                result.Status = processing.Status;
                result.Reason = processing.Reason;
                recordedInProcessor = processing.Status == "failed";
                foreach (var file in result.Files.Where(f => f.Status == "pending"))
                    file.Status = File.Exists(file.Source) ? "retained" : "unknown";
            }
            catch (Exception ex)
            {
                result.Status = ex is OperationCanceledException && ct.IsCancellationRequested ? "cancelled" : "failed";
                result.Reason = ex.Message;
                // A late I/O error can follow a successful first move. Report
                // that exact state; no path-only rollback may clobber a new file.
                foreach (var file in result.Files.Where(f => f.Status == "pending"))
                    file.Status = File.Exists(file.Source) ? "retained" : "unknown";
            }
            if (result.Status == "failed" && !recordedInProcessor)
            {
                LocalInsights.RecordFailure(new("SourcePostProcessing", "SourceActionFailed", result.Action, "confirmed",
                    Category: "Io", NativeCode: result.Action,
                    Fingerprint: LocalInsights.ComputeFingerprint(outcome.Operation.ToString(), "SourcePostProcessing", null, "SourceActionFailed", result.Action, null)));
            }
            ProductOutcomeCompletion.Record(outcome with
            {
                SourcePostProcessing = new(result.Action, result.Status, result.Reason, moveDirectory)
            });
            LogService.Info("Source post-processing: " + JsonSerializer.Serialize(result), LogSource.File);
            return result;
        }

        // 序列化 JSON 到 stdout（脚本模式 --json 用，方便脚本稳定解析，不受文件名长度/终端宽度影响）。
        private static void PrintJson(object data)
            => Console.WriteLine(JsonSerializer.Serialize(data, new JsonSerializerOptions
            {
                WriteIndented = true,
                Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            }));

        // 单文件模式的 JSON 结果。
        private static void PrintSingleJson(string image, string video, string output, string status, string reason = "")
            => PrintJson(new { command = "merge", mode = "single", image, video, output, status, reason });

        // 批量模式的 JSON 结果。
        private static void PrintBatchJson(string input, string output, int scanned, int merged, int failed, List<MergeJsonFileEntry> files,
            int afterFailed = 0, bool afterCancelled = false,
            IReadOnlyList<ScanDiagnostic>? scanDiagnostics = null,
            object? scanSummary = null,
            string scanStatus = "completed")
            => PrintJson(new {
                command = "merge",
                mode = "batch",
                targetSupport = "experimental-device-acceptance-pending",
                input,
                output,
                status = afterCancelled || scanStatus == "cancelled" ? "cancelled" : (scanStatus == "failed" || failed > 0 || afterFailed > 0 || (scanDiagnostics != null && scanDiagnostics.Any(d => d.Severity == ScanDiagnosticSeverity.Error))) ? "failed" : "completed",
                scanned,
                merged,
                failed,
                afterFailed,
                scanStatus,
                scanSummary,
                scanDiagnostics = scanDiagnostics?.Select(d => new
                {
                    code = d.DiagnosticCode,
                    severity = d.Severity.ToString().ToLowerInvariant(),
                    stage = d.Stage.ToString().ToLowerInvariant(),
                    primaryPath = d.PrimaryPath,
                    relatedPaths = d.RelatedPaths,
                    groupKey = d.GroupKey,
                    summary = d.Summary,
                    messageKey = d.MessageKey,
                    category = d.RawCategory?.ToString(),
                    inspectionStage = d.RawStage?.ToString(),
                    capability = d.RawCapability
                }).ToList() ?? (object)Array.Empty<object>(),
                files
            });

        // 脚本模式（--json）下单个文件的 JSON 结果条目。
        private sealed class MergeJsonFileEntry
        {
            public string Image { get; set; } = "";
            public string Video { get; set; } = "";
            public string Name { get; set; } = "";
            [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
            public string? TargetVersion { get; init; }
            public string Status { get; set; } = "";  // merged / would-merge / failed
            public string Reason { get; set; } = "";  // 失败原因
            public string Output { get; set; } = "";
            public SourceActionResult? AfterAction { get; set; }
            public ProductOperationOutcome? Outcome { get; set; }
            public string Color => Outcome?.Status == ProductOperationStatus.Cancelled ? "neutral" : Status is "merged" or "split" ? "green" : Status is "failed" or "unsupported" ? "red" : "neutral";
            public string? HistoryWarning { get; set; }
            public IReadOnlyList<NotCarriedItem> NotCarried { get; set; } = [];
            public ProductCapabilityAssessment? Capability { get; set; }
        }

        private static string OutcomeStatus(ProductOperationOutcome outcome) => outcome.IsSuccess ? "merged" : outcome.Status.ToString().ToLowerInvariant();
        private static string CommittedPath(ProductOperationOutcome outcome) => outcome.HasUsableOutputs ? outcome.CommittedOutputs.FirstOrDefault()?.Path ?? "" : "";
        internal static object ProjectSingleOutcome(string image, string video, ProductOperationOutcome outcome, ProductCapabilityAssessment? capability = null, object? afterAction = null) =>
            new { command = "merge", mode = "single", targetSupport = "experimental-device-acceptance-pending", image, video, output = CommittedPath(outcome), status = OutcomeStatus(outcome),
                color = outcome.Status == ProductOperationStatus.Cancelled ? "neutral" : outcome.IsSuccess ? "green" : "red",
                warnings = outcome.Warnings, reason = outcome.IsSuccess ? "" : outcome.Details, outcome, notCarried = outcome.NotCarried, capability, afterAction, historyWarning = outcome.HistoryWarning };

        private static void PrintOutcome(ProductOperationOutcome outcome)
        {
            Console.WriteLine("Target support: experimental; device acceptance pending.");
            foreach (var artifact in outcome.CommittedOutputs) Console.WriteLine($"-> {artifact.Path}");
            Console.WriteLine($"Final target preservation: {outcome.FinalTargetPreservation}");
            if (outcome.PreparationExecution is { } execution)
            {
                if (execution.Image is { } image)
                    Console.WriteLine($"Image preparation backend: {image.Truth.BackendName}; prepared media outcome: {image.Truth.PreservationOutcome}");
                foreach (var record in execution.Videos)
                    Console.WriteLine($"Video preparation backend: {record.Truth.BackendName}; encoder: {record.SelectedEncoder}; fallback selected: {record.HardwareFallbackOccurred}; prepared media outcome: {record.Truth.PreservationOutcome}; {record.HardwareFallbackReason}");
                if (execution.Image is null && execution.Videos.Count == 0) Console.WriteLine("Preparation backend: not executed or unknown.");
            }
            else Console.WriteLine("Preparation backend: not executed or unknown.");
            if (!outcome.IsSuccess) Console.WriteLine($"Diagnostic: {outcome.Diagnostic.Stage}/{outcome.Diagnostic.Category}; {outcome.Details}");
            if (!string.IsNullOrEmpty(outcome.HistoryWarning)) CliConsole.WriteErrorLine($"WARN: {outcome.HistoryWarning}");
        }

        // ══════════════════════════════════════════════════════════════
        //  --all-variants: generate all protocol × version × format combos
        // ══════════════════════════════════════════════════════════════

        private static async Task<int> RunAllVariantsAsync(
            string imagePath, string videoPath, string outputDir, string tempDir,
            int parallel, bool dryRun, bool json, long? keyTimestampUs, StructuredMergeOptions candidate, CancellationToken ct)
        {
            string originalBaseName = Path.GetFileNameWithoutExtension(imagePath);
            string variantsDir = Path.Combine(outputDir, $"{originalBaseName}_variants");
            if (!dryRun && !CliOutputDirectory.TryEnsure(variantsDir, json, "merge")) return 1;
            var combos = new List<(int Proto, int Fmt, string Version, string BaseName, string Label)>();
            for (int p = 1; p < ProtocolFormatMatrix.Matrix.Length; p++)
                foreach (int f in ProtocolFormatMatrix.GetAvailableFormats(p))
                foreach (string version in ProtocolNameResolver.GetTargetVersions(p))
                {
                    string protocol = ProtocolNameResolver.ProtocolNames[p];
                    string format = ProtocolFormatMatrix.FormatNames[f];
                    string versionSuffix = version == ProtocolNameResolver.GetDefaultTargetVersion(p) ? "" : $"_{version}";
                    string name = $"{originalBaseName}_{protocol}{versionSuffix}_{format.Replace(" + ", "+")}";
                    combos.Add((p, f, version, name, $"{protocol} {version} {format}"));
                }
            var entries = combos.Select(c => new MergeJsonFileEntry { Image = imagePath, Video = videoPath,
                Name = c.BaseName, TargetVersion = c.Version, Status = dryRun ? "would-merge" : "unprocessed" }).ToArray();
            if (dryRun)
            {
                if (json) PrintJson(new { command = "merge", mode = "all-variants", targetSupport = "experimental-device-acceptance-pending", output = variantsDir, status = "dry-run", files = entries });
                else
                {
                    Console.WriteLine($"[DRY RUN] Would generate {combos.Count} variants in {variantsDir}:");
                    foreach (var c in combos)
                        Console.WriteLine($"{c.BaseName}{(c.Fmt is 2 or 3 or ProtocolFormatMatrix.FormatHeicMp4H265 ? ".heic" : ".jpg")}");
                }
                return 0;
            }
            int ok = 0, fail = 0, completed = 0;
            using var semaphore = new SemaphoreSlim(Math.Max(1, parallel));
            var cacheAttempt = NeutralPreparationSessionCache.TryCreate(ct);
            using var preparationCache = cacheAttempt.Cache;
            int cancelledOutcome = 0;
            var tasks = combos.Select(async (c, index) =>
            {
                await semaphore.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (ct.IsCancellationRequested) { Interlocked.Exchange(ref cancelledOutcome, 1); entries[index].Status = "unprocessed"; return; }
                    var options = new LivePhotoMergeRunOptions { OutputDirectory = variantsDir,
                        StructuredOptions = ApplyTargetVersion(candidate, c.Version),
                        UnspecifiedImageOrientationHandling=candidate.UnspecifiedImageOrientationHandling,
                        OutputProfile = ProductSelectionAdapter.Merge(c.Proto, c.Fmt), NamingRuleIndex = 0,
                        KeyPhotoTimestampUs = keyTimestampUs, OverwriteExisting = true };
                    entries[index].Capability = ProductCapabilityQuery.Query(options.OutputProfile!);
                    if (!json) Console.WriteLine($"Preparation capability: {entries[index].Capability!.Diagnostic}");
                    var outcome = await LivePhotoMergeRunnerService.ProcessSinglePairWithOutcomeAsync(
                        imagePath, videoPath, c.BaseName, taskIndex: 0, options, tempDir, ct, preparationCache);
                    var entry = entries[index];
                    entry.Outcome = outcome; entry.Status = OutcomeStatus(outcome); entry.Output = CommittedPath(outcome);
                    entry.Reason = outcome.IsSuccess ? "" : outcome.Details; entry.HistoryWarning = outcome.HistoryWarning; entry.NotCarried = outcome.NotCarried;
                    if (outcome.Status == ProductOperationStatus.Cancelled) { Interlocked.Exchange(ref cancelledOutcome, 1); return; }
                    if (outcome.IsSuccess) Interlocked.Increment(ref ok); else Interlocked.Increment(ref fail);
                    int count = Interlocked.Increment(ref completed);
                    if (!json) { Console.WriteLine($"[{count}/{combos.Count}] {entry.Status}  {c.Label}  {entry.Reason}"); PrintOutcome(outcome); }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    LocalInsights.RecordFailure(LocalInsights.Describe(ex, "Merge"));
                    entries[index].Status = "failed"; entries[index].Reason = ex.Message;
                    Interlocked.Increment(ref fail); Interlocked.Increment(ref completed);
                    if (!json) CliConsole.WriteErrorLine($"ERROR  {c.Label}  ({ex.Message})");
                }
                finally { semaphore.Release(); }
            });
            bool cancelled = false;
            try { await Task.WhenAll(tasks); } catch (OperationCanceledException) { cancelled = true; }
            cancelled |= cancelledOutcome != 0;
            if (json) PrintJson(new { command = "merge", mode = "all-variants", targetSupport = "experimental-device-acceptance-pending", output = variantsDir,
                status = cancelled ? "cancelled" : fail > 0 ? "failed" : "completed", scanned = combos.Count, merged = ok, failed = fail, files = entries });
            else Console.WriteLine($"{(cancelled ? "Cancelled" : "Done")}: {ok} SUCCESS, {fail} FAIL, {combos.Count} total");
            return cancelled ? 130 : fail > 0 ? 1 : 0;
        }

        private static StructuredMergeOptions ApplyTargetVersion(StructuredMergeOptions options, string? version) =>
            version switch
            {
                "mpv2" => options with { SamsungVariant = SamsungTargetVariant.Mpv2 },
                "honor-v2" => options with { HuaweiVariant = HuaweiTargetVariant.HonorV2 },
                _ => options
            };

    }
}
