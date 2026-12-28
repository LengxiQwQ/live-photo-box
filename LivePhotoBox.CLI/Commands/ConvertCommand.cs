using LivePhotoBox.Cli.Infrastructure;
using LivePhotoBox.Interop;
using LivePhotoBox.Media;
using LivePhotoBox.Media.Image;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Media.Video;
using LivePhotoBox.Media.Workspace;
using LivePhotoBox.Services;
using System;
using System.CommandLine;
using System.Diagnostics;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace LivePhotoBox.Cli.Commands;

/// <summary>
/// Rebuilt-only standalone media conversion.  This command deliberately calls
/// the Native image/video converters and never starts an external media CLI.
/// </summary>
internal static class ConvertCommand
{
    public static Command Create()
    {
        var source = new Argument<FileInfo>("source")
        {
            Description = "Source image or video (.jpg/.jpeg/.heic/.heif/.mp4/.mov)."
        };
        var output = new Option<FileInfo?>("--output", "-o")
        {
            Description = "Destination path. The extension selects the target container."
        };
        var codec = new Option<string>("--codec")
        {
            DefaultValueFactory = _ => "copy",
            Description = "Video codec: copy (when display geometry permits), h264, or hevc. Ignored for images."
        };
        var overwrite = new Option<bool>("--overwrite", "-w")
        {
            Description = "Replace an existing destination file."
        };

        var command = new Command(
            "convert",
            "Convert a standalone image/video through the Rebuilt Native media pipeline.\n" +
            "Examples:\n" +
            "  lpb convert input.mov -o output.mp4 --codec h264\n" +
            "  lpb convert input.heic -o output.jpg\n" +
            "  lpb convert input.jpg -o output.heic")
        {
            source,
            output,
            codec,
            overwrite
        };

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            FileInfo sourceFile = parseResult.GetValue(source)!;
            FileInfo? outputFile = parseResult.GetValue(output);
            string codecValue = parseResult.GetValue(codec)!;
            bool allowOverwrite = parseResult.GetValue(overwrite);

            if (outputFile == null)
            {
                CliConsole.WriteErrorLine("Error: Required option '--output' was not provided.");
                LocalInsights.Discard();
                Environment.ExitCode = 1;
                return;
            }

            try
            {
                int exitCode = await ProcessingPipelineRouter.RunRebuiltAsync(
                    "convert",
                    () => RunAsync(sourceFile, outputFile, codecValue, allowOverwrite, cancellationToken));
                Environment.ExitCode = exitCode;
            }
            catch (Exception ex)
            {
                CliConsole.WriteErrorLine($"Error: {ex.Message}");
                Environment.ExitCode = RecordFailure(ex, "Conversion");
            }
        });

        return command;
    }

    private static async Task<int> RunAsync(
        FileInfo sourceFile,
        FileInfo outputFile,
        string codecValue,
        bool overwrite,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested) return RecordFailure(new OperationCanceledException(), "Selection");
        if (CliInputValidator.HasWildcard(sourceFile.FullName) || CliInputValidator.HasWildcard(outputFile.FullName))
        {
            CliInputValidator.WriteWildcardNotSupported();
            LocalInsights.Discard();
            return 1;
        }
        string sourcePath = Path.GetFullPath(sourceFile.FullName);
        string outputPath = Path.GetFullPath(outputFile.FullName);
        if (!sourceFile.Exists)
        {
            CliConsole.WriteErrorLine($"Error: File not found: {sourcePath}");
            LocalInsights.Discard();
            return 1;
        }

        if (Directory.Exists(outputPath))
        {
            CliConsole.WriteErrorLine($"Error: Output path is an existing directory: {outputPath}");
            LocalInsights.Discard();
            return 1;
        }

        if (SourceFileOverwriteGuard.IsSameFile(sourcePath, outputPath))
        {
            CliConsole.WriteErrorLine("Error: Source and output paths must be different.");
            LocalInsights.Discard();
            return 1;
        }

        if (File.Exists(outputPath) && !overwrite)
        {
            CliConsole.WriteErrorLine($"Error: Output already exists: {outputPath}. Use --overwrite to replace it.");
            LocalInsights.Discard();
            return 1;
        }

        string outputExtension = Path.GetExtension(outputPath);
        string sourceExtension = Path.GetExtension(sourcePath);
        bool isImageOutput = TryGetImageContainer(outputExtension, out ImageContainer imageContainer);
        VideoContainer videoContainer = VideoContainer.Unknown;
        bool isVideoOutput = !isImageOutput && TryGetVideoContainer(outputExtension, out videoContainer);
        if (!isImageOutput && !isVideoOutput)
        {
            CliConsole.WriteErrorLine("Error: Output extension must be .jpg, .jpeg, .heic, .heif, .mp4, or .mov.");
            LocalInsights.Discard();
            return 1;
        }
        if (isImageOutput && !TryGetImageContainer(sourceExtension, out _))
        {
            CliConsole.WriteErrorLine("Error: Image conversion requires an image source.");
            LocalInsights.Discard();
            return 1;
        }
        VideoCodec targetCodec = VideoCodec.Unknown;
        if (isVideoOutput)
        {
            if (!TryGetVideoContainer(sourceExtension, out _))
            {
                CliConsole.WriteErrorLine("Error: Video conversion requires a video source.");
                LocalInsights.Discard();
                return 1;
            }
            targetCodec = codecValue.Trim().ToLowerInvariant() switch
            { "copy" => VideoCodec.Copy, "h264" or "avc" => VideoCodec.H264, "hevc" or "h265" => VideoCodec.Hevc, _ => VideoCodec.Unknown };
            if (targetCodec == VideoCodec.Unknown)
            {
                CliConsole.WriteErrorLine("Video codec must be copy, h264, or hevc.");
                LocalInsights.Discard();
                return 1;
            }
        }

        if (OutputDirectoryAttempt.Ensure(Path.GetDirectoryName(outputPath)!) is { } directoryFailure)
        { CliConsole.WriteErrorLine(directoryFailure.Message); return RecordFailure(directoryFailure, "Publication"); }
        using var sourceRead = SourceReadAttempt.Open(sourcePath);
        if (!sourceRead.Succeeded || !sourceRead.TryGetLength(out long sourceLength, out _))
        {
            CliConsole.WriteErrorLine($"Cannot read source (system error {sourceRead.Error}).");
            LocalInsights.RecordItem(new("Convert", null, null, 0, 1, 0,
                LocalInsights.DescribeWin32(sourceRead.Error, "Inspection")));
            return 1;
        }

        var sw = Stopwatch.StartNew();
        if (isImageOutput)
        {
            var workspaceAttempt = MediaWorkspace.TryCreate(cancellationToken);
            if (workspaceAttempt.Failure is { } workspaceFailure)
            {
                CliConsole.WriteErrorLine($"Error: {workspaceFailure.Message}");
                return RecordFailure(workspaceFailure, "Workspace");
            }
            await using var workspace = workspaceAttempt.Workspace!;

            var preparation = await new NeutralMediaService(
                imageConverter: new RequestedQualityImageConverter(95)).TryCreateStandaloneImageBundleAsync(
                sourcePath,
                workspace,
                new MediaFormatRequirement
                {
                    ImageContainer = imageContainer,
                    VideoContainer = VideoContainer.Unknown,
                    VideoCodec = VideoCodec.Copy,
                    UnspecifiedImageOrientationHandling = UnspecifiedImageOrientationHandling.UseStoredPixels
                },
                PreservationPolicy.BestEffort,
                cancellationToken).ConfigureAwait(false);

            if (!preparation.Succeeded || preparation.Bundle?.PrimaryImage is not { } outputImage)
            {
                Exception? prepFailure = preparation.Failure;
                CliConsole.WriteErrorLine($"Error: {prepFailure?.Message ?? "Neutral image conversion did not complete."}");
                return RecordFailure(cancellationToken.IsCancellationRequested ? new OperationCanceledException() : prepFailure, "ImageConversion");
            }

            var publication = await WindowsOutputArtifactPublisher.TryPublishCopyAsync(
                outputImage, outputPath, overwrite, cancellationToken).ConfigureAwait(false);
            if (publication.Failure is { } failure)
            {
                CliConsole.WriteErrorLine($"Error: {failure.Message}");
                return RecordFailure(failure, "Publication");
            }
            sw.Stop();
            var camera = await LocalInsights.ReadCameraAsync(sourcePath, cancellationToken).ConfigureAwait(false);
            bool imageHdrDegraded = preparation.Execution?.Image?.Truth.HdrGainMap == ConversionComponentOutcome.Degraded;
            LocalInsights.RecordItem(new("Convert", null, imageContainer.ToString(), 0, 0, 0,
                Images: 1, Camera: camera, ActualFormat: imageContainer.ToString(),
                DurationMs: sw.ElapsedMilliseconds,
                HdrDegraded: imageHdrDegraded));
            CliConsole.WriteLine($"Converted image: {outputPath}", CliConsole.Success);
            return 0;
        }

        {
            var workspaceAttempt = MediaWorkspace.TryCreate(cancellationToken);
            if (workspaceAttempt.Failure is { } workspaceFailure)
            {
                CliConsole.WriteErrorLine($"Error: {workspaceFailure.Message}");
                return RecordFailure(workspaceFailure, "Workspace");
            }
            await using var workspace = workspaceAttempt.Workspace!;

            var converter = new VideoConverter();
            var probe = await NativeMediaService.TryProbeVideoAsync(sourcePath, cancellationToken).ConfigureAwait(false);
            if (!probe.Succeeded)
            {
                CliConsole.WriteErrorLine($"Error: {probe.Diagnostic ?? "Video inspection did not complete."}");
                if (probe.Result == NativeResult.Cancelled) return RecordFailure(new OperationCanceledException(), "Inspection");
                LocalInsights.RecordItem(new("Convert", null, null, 0, 1, 0,
                    new("Inspection", "VideoProbeFailed", probe.Result.ToString(), "unknown")));
                return 1;
            }
            VideoFacts facts = probe.Facts!;
            var result = await converter.TryConvertAsync(new VideoConversionRequest
            {
                SourceArtifact = new MediaArtifact
                {
                    Path = sourcePath,
                    Kind = MediaArtifactKind.MotionVideo,
                    MimeType = facts.Container == VideoContainer.Mov ? "video/quicktime" : "video/mp4",
                    VideoContainer = facts.Container,
                    VideoCodec = facts.Codec,
                    ByteLength = sourceLength
                },
                TargetContainer = videoContainer,
                // A container copy cannot retire an aperture or normalize its
                // pixels. Use the existing encoder once, before publication,
                // just as the shared neutral preparation stage does.
                TargetCodec = targetCodec == VideoCodec.Copy &&
                    (facts.HasDisplayAperture || facts.RotationDegrees != 0 || facts.Reflection != 0)
                    ? facts.Codec : targetCodec,
                TargetDirectory = workspace.RootDirectory,
                Crf = 23,
                PreferHardwareAcceleration = HardwareService.ShouldPreferHardwareAcceleration(),
                TrustedSourceFacts = new VideoConversionSourceFacts
                {
                    Container = facts.Container,
                    Codec = facts.Codec,
                    HasAudio = facts.HasAudio,
                    RotationDegrees = facts.RotationDegrees,
                    DurationSeconds = facts.DurationSeconds
                }
            }, cancellationToken).ConfigureAwait(false);

            if (!result.Success || result.OutputArtifact == null)
            {
                CliConsole.WriteErrorLine($"Error: {result.ErrorMessage ?? "Native video conversion did not complete."}");
                return RecordFailure(cancellationToken.IsCancellationRequested ? new OperationCanceledException() : null, "VideoConversion");
            }

            var publication = await WindowsOutputArtifactPublisher.TryPublishCopyAsync(
                result.OutputArtifact, outputPath, overwrite, cancellationToken).ConfigureAwait(false);
            if (publication.Failure is { } failure) { CliConsole.WriteErrorLine(failure.Message); return RecordFailure(failure, "Publication"); }
            sw.Stop();
            var exec = result.ExecutionRecord;
            bool remuxUsed = exec.RemuxUsed || exec.StreamCopied;
            bool reencoded = !remuxUsed;
            bool hdrDegraded = exec.Truth.HdrGainMap == ConversionComponentOutcome.Degraded;
            bool hwFallback = exec.HardwareFallbackOccurred;
            string? selectedEncoder = !string.IsNullOrWhiteSpace(exec.SelectedEncoder)
                ? LocalInsights.NormalizeEncoder(exec.SelectedEncoder)
                : null;
            if (string.IsNullOrEmpty(selectedEncoder)) selectedEncoder = null;
            string? fallbackReason = hwFallback
                ? LocalInsights.NormalizeFallbackKey(exec.HardwareFallbackReason)
                : null;
            LocalInsights.RecordItem(new("Convert", null, videoContainer.ToString(), 0, 0, 0,
                Videos: 1, ActualFormat: videoContainer.ToString(),
                DurationMs: sw.ElapsedMilliseconds,
                RemuxUsed: remuxUsed,
                Reencoded: reencoded,
                HdrDegraded: hdrDegraded,
                HardwareFallback: hwFallback,
                SelectedEncoder: selectedEncoder,
                FallbackReason: fallbackReason));
            CliConsole.WriteLine(
                $"Converted video: {outputPath} ({result.ExecutionRecord.InputCodec} -> {result.ExecutionRecord.OutputCodec}, " +
                $"{result.ExecutionRecord.Truth.ActualOperationKind})",
                CliConsole.Success);
            return 0;
        }
    }

    private static int RecordFailure(Exception? failure, string stage)
    {
        bool cancelled = failure is OperationCanceledException;
        LocalInsights.RecordItem(new("Convert", null, null, 0, cancelled ? 0 : 1, cancelled ? 1 : 0,
            cancelled ? null : failure == null ? new(stage, "ConversionFailed", "ResultFailed", "unknown")
                : LocalInsights.Describe(failure, stage)));
        return cancelled ? 130 : 1;
    }

    // Strict compatibility wrapper retained for callers/tests requesting exceptions.
    internal static async Task PublishConvertedArtifactAsync(string finalPath, bool overwriteExisting, MediaArtifact artifact,
        Func<SplitPublicationTraceEvent, CancellationToken, Task>? testHook, CancellationToken cancellationToken)
    {
        var failure = await TryPublishConvertedArtifactAsync(finalPath, finalPath, overwriteExisting, artifact, testHook, cancellationToken).ConfigureAwait(false);
        if (failure != null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static async Task<Exception?> TryPublishConvertedArtifactAsync(string ownershipDestination, string finalPath,
        bool overwriteExisting, MediaArtifact artifact, Func<SplitPublicationTraceEvent, CancellationToken, Task>? testHook, CancellationToken token)
    {
        if (artifact.FileIdentity == null || artifact.Sha256 is not { Length: 64 })
            return new InvalidDataException("Native converter artifact is missing creating-handle identity or SHA-256 evidence; refusing pathname-only ownership.");
        string expectedDirectory = Path.GetDirectoryName(Path.GetFullPath(ownershipDestination))!;
        string artifactPath = Path.GetFullPath(artifact.Path);
        if (string.Equals(Path.GetFullPath(finalPath), artifactPath, StringComparison.OrdinalIgnoreCase))
            return new IOException("Final output must differ from the temporary converter artifact.");
        if (!string.Equals(expectedDirectory, Path.GetDirectoryName(artifactPath), StringComparison.OrdinalIgnoreCase))
            return new IOException("Converter output artifact must be in the requested output directory.");
        string name = Path.GetFileNameWithoutExtension(artifactPath);
        string[] prefixes = artifact.Kind switch { MediaArtifactKind.PrimaryImage => ["img-conv-", "img-hdr-conv-"], MediaArtifactKind.MotionVideo => ["vid-conv-"], _ => [] };
        bool valid = false;
        foreach (var prefix in prefixes) if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && Guid.TryParseExact(name[prefix.Length..], "N", out _)) valid = true;
        if (!valid) return new IOException($"Converter artifact '{artifactPath}' does not match the unique output-name shape for {artifact.Kind}.");
        WindowsOutputArtifactCopySource? owned = null;
        var publication = await WindowsOutputArtifactPublisher.TryPublishCopyAsync(artifact, finalPath, overwriteExisting, token,
            testHook, captured => owned = captured).ConfigureAwait(false);
        // No capture means that publication did not establish ownership of
        // the current pathname (for example a same-byte foreign replacement).
        // Preserve that object and the strict API's original refusal category.
        if (owned == null && publication.Failure != null && !token.IsCancellationRequested) return publication.Failure;
        owned ??= new WindowsOutputArtifactCopySource(artifactPath, artifact.FileIdentity, artifact.ByteLength, artifact.Sha256);
        Exception? cleanupFailure = null;
        using (var source = SourceReadAttempt.Open(owned.Path, share: 1, access: 0x80010080))
        {
            if (!source.Succeeded) cleanupFailure = new IOException($"Cannot retain converter output cleanup object (system error {source.Error}).");
            else if (!WindowsFileIdentity.TryCapture(source.Handle, out var identity, out int error) || !identity!.Matches(owned.Identity) || identity.IsReparsePoint || identity.LinkCount != 1)
                cleanupFailure = new IOException($"Converter output cleanup identity changed (system error {error}).");
            else if (!source.TryGetLength(out long length, out int lengthError)) cleanupFailure = new IOException($"Cannot verify converter cleanup length (system error {lengthError}).");
            else
            {
                var hash = MediaFileHashAttempt.ComputeHeld(source.Handle, length, CancellationToken.None);
                cleanupFailure = hash.Failure;
                if (cleanupFailure == null && (length != owned.ByteLength || !string.Equals(hash.Sha256, owned.Sha256, StringComparison.OrdinalIgnoreCase))) cleanupFailure = new IOException("Converter artifact changed content; retained without modification.");
                if (cleanupFailure == null)
                {
                    var proof = WindowsOwnedFilePublisher.DeleteOwnedObjectWithProof(source.Handle, owned.Identity, owned.Path, out _);
                    if (proof is not (OwnedObjectCleanupProof.Gone or OwnedObjectCleanupProof.Unlinked)) cleanupFailure = new IOException($"Exact-object converter cleanup unproven ({proof}).");
                }
            }
        }
        return publication.Failure != null && cleanupFailure != null ? new AggregateException("Convert publication and cleanup failed.", publication.Failure, cleanupFailure) : publication.Failure ?? cleanupFailure;
    }

    private sealed class RequestedQualityImageConverter(int quality) : IImageConverter
    {
        public Task<ImageConversionResult> ConvertAsync(
            ImageConversionRequest request,
            CancellationToken cancellationToken = default) =>
            new ImageConverter().TryConvertAsync(request with { Quality = quality }, cancellationToken);
    }

    private static bool TryGetImageContainer(string extension, out ImageContainer container)
    {
        container = extension.ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => ImageContainer.Jpeg,
            ".heic" or ".heif" => ImageContainer.Heic,
            _ => ImageContainer.Unknown
        };
        return container != ImageContainer.Unknown;
    }

    private static bool TryGetVideoContainer(string extension, out VideoContainer container)
    {
        container = extension.ToLowerInvariant() switch
        {
            ".mp4" => VideoContainer.Mp4,
            ".mov" => VideoContainer.Mov,
            _ => VideoContainer.Unknown
        };
        return container != VideoContainer.Unknown;
    }
}
