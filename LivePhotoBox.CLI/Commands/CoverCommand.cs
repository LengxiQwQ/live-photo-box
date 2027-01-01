/*
 * CoverCommand.cs
 *
 * CLI cover 命令：修改已有实况照片的封面帧（Key Photo），或查看当前封面信息。
 * 实际协议写入逻辑统一复用 Core 的 CoverChangeService。
 */

using LivePhotoBox.Cli.Infrastructure;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Inspection;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Media.Workspace;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using System;
using System.CommandLine;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LivePhotoBox.Cli.Commands
{
    internal static class CoverCommand
    {
        internal static int ResolveReportedCoverFrameIndex(TimingFacts timing) =>
            timing.CoverTimestampUs >= 0 && timing.CoverFrameIndex >= 0 && timing.TotalFrames > 0
                ? timing.CoverFrameIndex
                : -1;

        public static Command Create()
        {
            var filesArg = new Argument<string[]>("files") { Description = "Live photo file path. Single file: auto-detected as single-file live photo or dual-file image (auto-pair). Two files: image + video pair." };
            filesArg.Arity = new ArgumentArity(1, 2);

            var atOpt = new Option<string?>("--at", "-a") { Description = "New cover position on the video timeline. Accepts seconds (2.500), mm:ss (1:30.500) or hh:mm:ss (0:01:30.500). Mutually exclusive with --frame." };
            var frameOpt = new Option<int?>("--frame") { Description = "New cover frame number (1-based). 1 = first frame. Mutually exclusive with --at." };

            var outputOpt = new Option<DirectoryInfo?>("--output", "-o") { Description = "Output directory. Default: source file's own directory." };
            var namingOpt = new Option<string>("--naming", "-n") { DefaultValueFactory = _ => "suffix", Description = "Output filename rule. keep (keep original name)|suffix (append _cover)|custom:TEMPLATE.\n" +
                "Template tokens: {name} {protocol} {date} {time} {exif_date} {exif_time} {frame} {counter} {counter:D3}" };
            var overwriteOpt = new Option<bool>("--overwrite", "-w") { Description = "Replace existing files. Without this, name conflicts get auto-renamed." };
            var yesOpt = new Option<bool>("--yes", "-y") { Description = "Skip confirmation prompts. Useful for scripts / automation." };
            var dryRunOpt = new Option<bool>("--dry-run") { Description = "Preview only: show current cover info and what would be done, without modifying any files." };

            var verboseOpt = new Option<bool>("--verbose", "-v") { Description = "Show detailed progress messages." };
            var jsonOpt = new Option<bool>("--json") { Description = "Output machine-readable JSON to stdout (implies --yes)." };

            var command = new Command("cover",
                "Change the cover frame (Key Photo) of an existing live photo, or view current cover info.\n" +
                "Alias: keyphoto\n\n" +
                "Single file (auto-detect):  lpb cover photo.jpg --at 2.5\n" +
                "Dual file (Apple):          lpb cover photo.heic video.mov --at 2.5\n" +
                "View cover info only:       lpb cover photo.jpg\n" +
                "Preview without changes:    lpb cover photo.jpg --dry-run\n" +
                "Custom naming:              lpb cover photo.jpg --at 2.5 -n \"custom:{name}_cover{frame}\"")
            {
                filesArg,
                atOpt,
                frameOpt,
                outputOpt,
                namingOpt,
                overwriteOpt,
                yesOpt,
                dryRunOpt,
                verboseOpt,
                jsonOpt
            };

            command.Aliases.Add("keyphoto");
            command.SetAction(async (parseResult, cancellationToken) =>
            {
                var files = parseResult.GetValue(filesArg);
                var at = parseResult.GetValue(atOpt);
                var frame = parseResult.GetValue(frameOpt);
                var output = parseResult.GetValue(outputOpt);
                var naming = parseResult.GetValue(namingOpt)!;
                var overwrite = parseResult.GetValue(overwriteOpt);
                var yes = parseResult.GetValue(yesOpt);
                var dryRun = parseResult.GetValue(dryRunOpt);
                var verbose = parseResult.GetValue(verboseOpt);
                var json = parseResult.GetValue(jsonOpt);

                string? wildcard = files!.FirstOrDefault(CliInputValidator.HasWildcard);
                if (wildcard != null)
                {
                    if (json)
                        WriteJsonError("invalid_argument", "Wildcards are not supported.");
                    else
                        CliInputValidator.WriteWildcardNotSupported();
                    LocalInsights.Discard();
                    Environment.ExitCode = 1;
                    return;
                }

                if (at != null && frame.HasValue)
                {
                    string msg = "--at and --frame are mutually exclusive. Specify only one.";
                    if (json)
                        WriteJsonError("invalid_argument", msg);
                    else
                        CliConsole.WriteErrorLine($"Error: {msg}");
                    LocalInsights.Discard();
                    Environment.ExitCode = 1;
                    return;
                }

                if (frame.HasValue && frame.Value <= 0)
                {
                    string msg = $"--frame must be >= 1 (1-based frame index). Received: {frame.Value}.";
                    if (json)
                        WriteJsonError("invalid_argument", msg);
                    else
                        CliConsole.WriteErrorLine($"Error: {msg}");
                    LocalInsights.Discard();
                    Environment.ExitCode = 1;
                    return;
                }

                long? timestampUs = null;
                int? frameNumber = frame;
                if (at != null)
                {
                    if (!CliInputValidator.TryParseKeyTimestamp(at, out long parsedUs))
                    {
                        string msg = $"Invalid --at '{at}'. Use seconds (e.g. 2.500), mm:ss (e.g. 1:30.500) or hh:mm:ss (e.g. 0:01:30.500).";
                        if (json)
                            WriteJsonError("invalid_argument", msg);
                        else
                            CliConsole.WriteErrorWithHint(
                                $"Error: Invalid --at '{at}'.",
                                "Use seconds (e.g. 2.500), mm:ss (e.g. 1:30.500) or hh:mm:ss (e.g. 0:01:30.500).");
                        LocalInsights.Discard();
                        Environment.ExitCode = 1;
                        return;
                    }
                    timestampUs = parsedUs;
                }

                bool viewOnly = !timestampUs.HasValue && !frameNumber.HasValue;
                if (json)
                    yes = true;

                Environment.ExitCode = await RunAsync(
                    files!,
                    timestampUs,
                    frameNumber,
                    output,
                    naming,
                    overwrite,
                    yes,
                    dryRun,
                    verbose,
                    json,
                    viewOnly,
                    cancellationToken);
            });

            return command;
        }

        private static async Task<int> RunAsync(
            string[] files,
            long? timestampUs,
            int? frameNumber,
            DirectoryInfo? output,
            string naming,
            bool overwrite,
            bool yes,
            bool dryRun,
            bool verbose,
            bool json,
            bool viewOnly,
            CancellationToken ct)
        {
            if (viewOnly || dryRun)
                LocalInsights.Discard();
            using var insights = LocalInsights.Begin("cover", !viewOnly && !dryRun);
            if (output != null && !CliInputValidator.ValidateOutputDirectory(output))
            {
                if (json)
                    WriteJsonError("invalid_argument", $"Invalid output directory '{output.FullName}'.");
                LocalInsights.Discard();
                return 1;
            }

            if (!TryParseNamingRule(naming, out int namingRuleIndex, out string? customPattern, out string? namingError))
            {
                if (json)
                    WriteJsonError("invalid_argument", namingError!);
                else
                    CliConsole.WriteErrorLine($"Error: {namingError}");
                LocalInsights.Discard();
                return 1;
            }

            Func<ProductOperationOutcome?>? getCaptured = null;
            SourceProtocol? resolvedProtocol = null;
            var sw = Stopwatch.StartNew();
            try
            {
                var resolution = await CoverInputResolver.ResolveAsync(files, ct).ConfigureAwait(false);
                if (resolution == null)
                {
                    string msg = $"Input is missing or not a recognized live photo: {string.Join(", ", files)}";
                    if (json)
                        WriteJsonError("invalid_input", msg);
                    else
                        CliConsole.WriteErrorLine($"Error: {msg}");
                    LocalInsights.Discard();
                    return 1;
                }

                var facts = await new SourceInspector()
                    .InspectAsync(resolution.ImagePath, resolution.VideoPath, ct)
                    .ConfigureAwait(false);
                resolvedProtocol = facts.Protocol;

                if (viewOnly)
                {
                    double durationSeconds = facts.MotionVideo?.DurationSeconds ?? 0;
                    double fps = facts.MotionVideo?.Fps ?? 0;
                    int totalFrames = facts.Timing.TotalFrames;

                    if (durationSeconds <= 0 || fps <= 0)
                    {
                        var wsAttempt = MediaWorkspace.TryCreate(ct);
                        if (wsAttempt.Workspace is { } inspectWs)
                        {
                            using (inspectWs)
                            {
                                string? probeVideo = resolution.VideoPath != null
                                    ? resolution.VideoPath
                                    : await CoverChangeService.ExtractEmbeddedVideoForPreviewAsync(
                                        resolution.ImagePath, resolution.Protocol, inspectWs.RootDirectory, ct).ConfigureAwait(false);
                                if (!string.IsNullOrEmpty(probeVideo) && File.Exists(probeVideo))
                                {
                                    var probed = await NativeMediaService.TryProbeVideoAsync(probeVideo, ct).ConfigureAwait(false);
                                    if (probed.Succeeded && probed.Facts is { } vf)
                                    {
                                        if (vf.DurationSeconds > 0) durationSeconds = vf.DurationSeconds;
                                        if (vf.Fps > 0) fps = vf.Fps;
                                    }
                                }
                            }
                        }
                    }

                    if (totalFrames <= 0 && durationSeconds > 0 && fps > 0)
                        totalFrames = (int)Math.Max(1, Math.Round(durationSeconds * fps));

                    int resolvedCoverFrameIndex = ResolveReportedCoverFrameIndex(facts.Timing);

                    if (json)
                    {
                        Console.WriteLine(JsonSerializer.Serialize(new
                        {
                            status = "ok",
                            mode = "inspect",
                            imagePath = Path.GetFullPath(resolution.ImagePath),
                            videoPath = resolution.VideoPath != null ? Path.GetFullPath(resolution.VideoPath) : null,
                            livePhotoType = resolution.LivePhotoType.ToString(),
                            protocol = facts.Protocol.ToString(),
                            coverTimestampUs = facts.Timing.CoverTimestampUs,
                            coverTimestampSeconds = facts.Timing.CoverTimestampUs / 1_000_000.0,
                            coverFrameIndex = resolvedCoverFrameIndex,
                            totalFrames,
                            durationSeconds,
                            fps
                        }));
                    }
                    else
                    {
                        CliConsole.WriteFieldRgb("File", Path.GetFileName(resolution.ImagePath), width: 14, valueColor: CliConsole.PathGreen);
                        if (resolution.VideoPath != null)
                            CliConsole.WriteFieldRgb("Video", Path.GetFileName(resolution.VideoPath), width: 14, valueColor: CliConsole.PathGreen);
                        CliConsole.WriteField("Protocol", facts.Protocol.ToString(), width: 14, valueColor: CliConsole.Highlight);
                        CliConsole.WriteField("Type", resolution.LivePhotoType.ToString(), width: 14);
                        CliConsole.WriteField("Cover time", $"{facts.Timing.CoverTimestampUs / 1_000_000.0:F3}s ({facts.Timing.CoverTimestampUs} us)", width: 14, valueColor: CliConsole.Highlight);
                        CliConsole.WriteField("Cover frame", resolvedCoverFrameIndex >= 0 ? $"{resolvedCoverFrameIndex + 1} (0-based: {resolvedCoverFrameIndex})" : "unspecified", width: 14);
                        if (durationSeconds > 0)
                            CliConsole.WriteField("Duration", $"{durationSeconds:F3}s ({fps:F2} fps, {totalFrames} frames)", width: 14);
                    }
                    return 0;
                }

                string fullSourceImage = Path.GetFullPath(resolution.ImagePath);
                string? fullSourceVideo = resolution.VideoPath != null ? Path.GetFullPath(resolution.VideoPath) : null;
                string outputDir = Path.GetFullPath(output?.FullName ?? Path.GetDirectoryName(fullSourceImage)!);
                string plannedOutput = BuildPlannedOutputPath(
                    fullSourceImage, outputDir, facts, namingRuleIndex, customPattern, frameNumber, overwrite);

                string? companionExt = facts.Protocol switch
                {
                    SourceProtocol.AppleLivePhoto => ".mov",
                    SourceProtocol.VivoLegacyDualFile => ".mp4",
                    _ => null
                };
                string? plannedCompanion = companionExt != null ? Path.ChangeExtension(plannedOutput, companionExt) : null;
                if (SourceFileOverwriteGuard.IsSameFile(plannedOutput, fullSourceImage) ||
                    (fullSourceVideo != null && SourceFileOverwriteGuard.IsSameFile(plannedOutput, fullSourceVideo)) ||
                    (plannedCompanion != null && (SourceFileOverwriteGuard.IsSameFile(plannedCompanion, fullSourceImage) ||
                        (fullSourceVideo != null && SourceFileOverwriteGuard.IsSameFile(plannedCompanion, fullSourceVideo)))))
                {
                    string msg = $"Planned output path '{plannedOutput}' would overwrite the source file in-place. Use --naming suffix, --naming custom:..., or -o <dir>.";
                    if (json)
                        WriteJsonError("in_place_overwrite_forbidden", msg);
                    else
                        CliConsole.WriteErrorLine($"Error: {msg}");
                    LocalInsights.Discard();
                    return 1;
                }

                if (dryRun)
                {
                    if (json)
                    {
                        Console.WriteLine(JsonSerializer.Serialize(new
                        {
                            status = "dry_run",
                            imagePath = fullSourceImage,
                            videoPath = fullSourceVideo,
                            livePhotoType = resolution.LivePhotoType.ToString(),
                            protocol = facts.Protocol.ToString(),
                            currentCoverTimestampUs = facts.Timing.CoverTimestampUs,
                            requestedTimestampUs = timestampUs,
                            requestedFrameIndex = frameNumber.HasValue ? frameNumber.Value - 1 : (int?)null,
                            plannedOutputPath = plannedOutput
                        }));
                    }
                    else
                    {
                        CliConsole.WriteFieldRgb("Source", fullSourceImage, width: 14, valueColor: CliConsole.PathGreen);
                        CliConsole.WriteField("Protocol", facts.Protocol.ToString(), width: 14, valueColor: CliConsole.Highlight);
                        CliConsole.WriteField("Current cover", $"{facts.Timing.CoverTimestampUs / 1_000_000.0:F3}s", width: 14);
                        CliConsole.WriteField("Requested", frameNumber.HasValue ? $"frame #{frameNumber.Value}" : $"{(timestampUs ?? 0) / 1_000_000.0:F3}s", width: 14, valueColor: CliConsole.Highlight);
                        CliConsole.WriteFieldRgb("Planned", plannedOutput, width: 14, valueColor: CliConsole.PathGreen);
                        Console.WriteLine("[DRY RUN] Would change cover frame for 1 live photo.");
                    }
                    return 0;
                }

                if (!yes && !json)
                {
                    CliConsole.WriteFieldRgb("Source", Path.GetFileName(fullSourceImage), width: 12, valueColor: CliConsole.PathGreen);
                    CliConsole.WriteField("Protocol", facts.Protocol.ToString(), width: 12, valueColor: CliConsole.Highlight);
                    CliConsole.WriteField("Target", frameNumber.HasValue ? $"frame #{frameNumber.Value}" : $"{(timestampUs ?? 0) / 1_000_000.0:F3}s", width: 12, valueColor: CliConsole.Highlight);
                    CliConsole.WriteFieldRgb("Output", plannedOutput, width: 12, valueColor: CliConsole.PathGreen);
                    Console.Write("Proceed? [Y/n] ");
                    var key = Console.ReadLine();
                    if (ct.IsCancellationRequested)
                    {
                        Console.WriteLine("Cancelled.");
                        LocalInsights.Discard();
                        return 130;
                    }
                    if (key is null ||
                        string.Equals(key.Trim(), "n", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(key.Trim(), "no", StringComparison.OrdinalIgnoreCase))
                    {
                        Console.WriteLine("Cancelled.");
                        LocalInsights.Discard();
                        return 0;
                    }
                }

                if (verbose && !json)
                    LogService.Info($"[Cover] Extracting frame and rewriting '{fullSourceImage}' -> '{plannedOutput}'", LogSource.System);

                sw.Restart();
                CoverChangeResult result;
                using (LocalInsights.CaptureInnerOutcome(out getCaptured))
                {
                    result = await CoverChangeService.ChangeCoverWithOutcomeAsync(new CoverChangeRequest
                    {
                        ImagePath = fullSourceImage,
                        VideoPath = fullSourceVideo,
                        LivePhotoType = resolution.LivePhotoType,
                        Protocol = resolution.Protocol,
                        TimestampUs = timestampUs ?? 0,
                        FrameIndex = frameNumber.HasValue ? frameNumber.Value - 1 : null,
                        OutputImagePath = plannedOutput,
                        OverwriteExisting = overwrite
                    }, ct).ConfigureAwait(false);
                }
                sw.Stop();
                var camera = await LocalInsights.ReadCameraAsync(fullSourceImage, ct).ConfigureAwait(false);
                LocalInsights.RecordItem(LocalInsights.BuildItemFromCapturedOutcome(
                    operation: "Cover",
                    inner: getCaptured?.Invoke() ?? result.Outcome,
                    target: null,
                    format: null,
                    exported: 1,
                    failed: 0,
                    cancelled: 0,
                    source: facts.Protocol.ToString(),
                    camera: camera,
                    actualFormat: LocalInsights.ActualFormat(new[] { result.OutputImagePath, result.OutputVideoPath }.OfType<string>()),
                    cameraSource: camera != null ? fullSourceImage : null,
                    durationMs: sw.ElapsedMilliseconds));

                if (json)
                {
                    Console.WriteLine(JsonSerializer.Serialize(new
                    {
                        status = "ok",
                        imagePath = fullSourceImage,
                        videoPath = fullSourceVideo,
                        protocol = facts.Protocol.ToString(),
                        outputImagePath = result.OutputImagePath,
                        outputVideoPath = result.OutputVideoPath,
                        actualTimestampUs = result.ActualTimestampUs,
                        actualTimestampSeconds = result.ActualTimestampUs / 1_000_000.0,
                        actualFrameIndex = result.ActualFrameIndex
                    }));
                }
                else
                {
                    CliConsole.Write("Done: ", CliConsole.Success);
                    Console.WriteLine(result.OutputImagePath);
                    if (!string.IsNullOrEmpty(result.OutputVideoPath))
                    {
                        CliConsole.Write("Video: ", CliConsole.Success);
                        Console.WriteLine(result.OutputVideoPath);
                    }
                    CliConsole.WriteField("New cover", $"{result.ActualTimestampUs / 1_000_000.0:F3}s (frame #{result.ActualFrameIndex + 1})", width: 12, valueColor: CliConsole.Highlight);
                }
                return 0;
            }
            catch (OperationCanceledException)
            {
                LocalInsights.RecordItem(new("Cover", null, null, 0, 0, 1));
                if (json)
                {
                    Console.WriteLine(JsonSerializer.Serialize(new
                    {
                        status = "cancelled",
                        errorCode = "cancelled",
                        error = "Operation cancelled."
                    }));
                }
                else
                    CliConsole.WriteErrorLine("Cancelled.");
                return 130;
            }
            catch (Exception ex)
            {
                sw.Stop();
                LocalInsights.RecordItem(LocalInsights.BuildItemFromCapturedOutcome(
                    operation: "Cover",
                    inner: getCaptured?.Invoke(),
                    target: null,
                    format: null,
                    exported: 0,
                    failed: 1,
                    cancelled: 0,
                    fallbackError: LocalInsights.Describe(ex, "Cover"),
                    source: resolvedProtocol?.ToString(),
                    durationMs: sw.ElapsedMilliseconds));
                LogService.Error($"Cover command failed: {ex.Message}", ex, LogSource.System);
                if (json)
                    WriteJsonError("cover_failed", ex.Message);
                else
                    CliConsole.WriteErrorLine($"Error: {ex.Message}");
                return 1;
            }
        }

        private static bool TryParseNamingRule(
            string naming,
            out int namingRuleIndex,
            out string? customPattern,
            out string? error)
        {
            namingRuleIndex = 1;
            customPattern = null;
            error = null;

            if (naming.Equals("keep", StringComparison.OrdinalIgnoreCase))
            {
                namingRuleIndex = 0;
                return true;
            }
            if (naming.Equals("suffix", StringComparison.OrdinalIgnoreCase))
            {
                namingRuleIndex = 1;
                return true;
            }
            if (naming.StartsWith("custom:", StringComparison.OrdinalIgnoreCase))
            {
                namingRuleIndex = 2;
                customPattern = naming.Substring(7);
                if (string.IsNullOrWhiteSpace(customPattern))
                {
                    error = "custom: naming template cannot be empty. Example: -n \"custom:{name}_cover{frame}\"";
                    return false;
                }
                return true;
            }

            error = $"Unknown naming rule '{naming}'. Valid: keep, suffix, custom:<pattern>.";
            return false;
        }

        private static string BuildPlannedOutputPath(
            string fullSourceImage,
            string outputDir,
            SourceMediaFacts facts,
            int namingRuleIndex,
            string? customPattern,
            int? frameNumber,
            bool overwrite)
        {
            SourceProtocol sourceProtocol = facts.Protocol;
            string baseName = Path.GetFileNameWithoutExtension(fullSourceImage);
            string ext = Path.GetExtension(fullSourceImage);
            var resolvedProfile = OutputProfileResolver.TryMapKeepOriginal(
                facts.Protocol,
                facts.PrimaryImage.Container,
                facts.MotionVideo?.Container ?? VideoContainer.Unknown,
                facts.MotionVideo?.Codec ?? VideoCodec.Unknown);
            if (resolvedProfile is { } mapped)
            {
                if (mapped.Profile.MediaRequirement.ImageContainer == ImageContainer.Jpeg &&
                    !string.Equals(ext, ".jpg", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(ext, ".jpeg", StringComparison.OrdinalIgnoreCase))
                {
                    ext = ".jpg";
                }
                else if (mapped.Profile.MediaRequirement.ImageContainer == ImageContainer.Heic &&
                    !string.Equals(ext, ".heic", StringComparison.OrdinalIgnoreCase))
                {
                    ext = ".heic";
                }
            }
            else if (string.Equals(ext, ".heif", StringComparison.OrdinalIgnoreCase))
            {
                ext = ".heic";
            }

            string candidateBase = namingRuleIndex switch
            {
                0 => baseName,
                2 => LivePhotoMergeService.RenderNamingTemplate(
                    customPattern!,
                    baseName,
                    MapProtocolIndex(sourceProtocol),
                    taskIndex: 1,
                    sourceImagePath: fullSourceImage,
                    frameNumber: frameNumber ?? 0),
                _ => $"{baseName}_cover"
            };

            candidateBase = LivePhotoMergeService.SanitizeOutputStem(candidateBase, $"{baseName}_cover");

            string fileName = candidateBase + ext;
            string planned = Path.Combine(outputDir, fileName);

            if (!overwrite &&
                !string.Equals(Path.GetFullPath(planned), fullSourceImage, StringComparison.OrdinalIgnoreCase))
            {
                string? companionExtension = sourceProtocol switch
                {
                    SourceProtocol.AppleLivePhoto => ".mov",
                    SourceProtocol.VivoLegacyDualFile => ".mp4",
                    _ => null
                };
                planned = PathHelper.FindAvailableFilePath(outputDir, fileName, companionExtension: companionExtension);
            }

            return Path.GetFullPath(planned);
        }

        private static int MapProtocolIndex(SourceProtocol protocol) => protocol switch
        {
            SourceProtocol.GoogleMicroVideoV1 => 1,
            SourceProtocol.GoogleMotionPhotoV2 => 2,
            SourceProtocol.OppoLivePhoto => 3,
            SourceProtocol.VivoLivePhoto => 4,
            SourceProtocol.VivoLegacyDualFile => 8,
            SourceProtocol.SamsungMotionPhotoJpeg or SourceProtocol.SamsungMotionPhotoHeic => 5,
            SourceProtocol.HuaweiMovingPhoto or SourceProtocol.HonorMovingPhoto => 6,
            SourceProtocol.AppleLivePhoto => 7,
            _ => 2
        };

        private static void WriteJsonError(string errorCode, string error)
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                status = "failed",
                errorCode,
                error
            }));
        }
    }
}
