using LivePhotoBox.Interop;
using LivePhotoBox.Media;
using LivePhotoBox.Media.Inspection;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Media.Workspace;
using LivePhotoBox.Models;
using LivePhotoBox.Services.Protocols;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace LivePhotoBox.Services
{
    /// <summary>
    /// 更换封面帧操作的请求参数。
    /// </summary>
    public sealed class CoverChangeRequest
    {
        public required string ImagePath { get; init; }
        public string? VideoPath { get; init; }
        public required LivePhotoType LivePhotoType { get; init; }
        public required LivePhotoProtocolType Protocol { get; init; }
        public required long TimestampUs { get; init; }
        public int? FrameIndex { get; init; }
        public required string OutputImagePath { get; init; }
        public string? OutputVideoPath { get; init; }
        public bool OverwriteExisting { get; init; }
    }

    /// <summary>
    /// 更换封面帧操作的结果。
    /// </summary>
    public sealed class CoverChangeResult
    {
        public required string OutputImagePath { get; init; }
        public string? OutputVideoPath { get; init; }
        public long ActualTimestampUs { get; init; }
        public int ActualFrameIndex { get; init; }
        internal ProductOperationOutcome? Outcome { get; init; }
    }

    /// <summary>
    /// 实况照片封面更换服务。
    /// 通过 Native 视频解码/色彩映射提取指定帧（保留源 EXIF 并归一为正立无缩略图），
    /// 再复用项目唯一合法的目标协议封装管道写回目标实况照片。
    /// </summary>
    public static class CoverChangeService
    {
        /// <summary>
        /// 按原实况协议更换封面帧并写出目标文件。
        /// </summary>
        public static Task<CoverChangeResult> ChangeCoverAsync(
            CoverChangeRequest request,
            CancellationToken token)
        {
            return ChangeCoverWithOutcomeAsync(request, token);
        }

        internal static async Task<CoverChangeResult> ChangeCoverWithOutcomeAsync(
            CoverChangeRequest request,
            CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(request);
            token.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(request.ImagePath) || !File.Exists(request.ImagePath))
                throw new FileNotFoundException("Source live photo image not found.", request.ImagePath);
            if (!string.IsNullOrWhiteSpace(request.VideoPath) && !File.Exists(request.VideoPath))
                throw new FileNotFoundException("Source live photo video not found.", request.VideoPath);
            if (string.IsNullOrWhiteSpace(request.OutputImagePath))
                throw new ArgumentException("OutputImagePath is required.", nameof(request));
            if (request.FrameIndex is < 0)
                throw new ArgumentOutOfRangeException(nameof(request), "FrameIndex must be >= 0.");
            if (request.FrameIndex is null && request.TimestampUs < 0)
                throw new ArgumentOutOfRangeException(nameof(request), "TimestampUs must be >= 0.");

            string fullSourceImage = Path.GetFullPath(request.ImagePath);
            string? fullSourceVideo = string.IsNullOrWhiteSpace(request.VideoPath)
                ? null
                : Path.GetFullPath(request.VideoPath);
            string fullOutputImage = Path.GetFullPath(request.OutputImagePath);

            if (string.Equals(fullOutputImage, fullSourceImage, StringComparison.OrdinalIgnoreCase) ||
                (fullSourceVideo is not null && string.Equals(fullOutputImage, fullSourceVideo, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException("Output path must not overwrite the source live photo in-place.");
            }

            if (!string.IsNullOrWhiteSpace(request.OutputVideoPath))
            {
                string fullOutputVideo = Path.GetFullPath(request.OutputVideoPath);
                if (string.Equals(fullOutputVideo, fullSourceImage, StringComparison.OrdinalIgnoreCase) ||
                    (fullSourceVideo is not null && string.Equals(fullOutputVideo, fullSourceVideo, StringComparison.OrdinalIgnoreCase)))
                {
                    throw new InvalidOperationException("Output video path must not overwrite the source live photo in-place.");
                }
            }

            if (!request.OverwriteExisting && File.Exists(fullOutputImage))
                throw new IOException($"Output file already exists: '{fullOutputImage}'.");

            var facts = await new SourceInspector()
                .InspectAsync(fullSourceImage, fullSourceVideo, token)
                .ConfigureAwait(false);
            if (facts.Protocol is SourceProtocol.Unknown or SourceProtocol.NonLive ||
                facts.PrimaryImage is not { IsPresent: true } ||
                facts.MotionVideo is not { IsPresent: true })
            {
                throw new InvalidDataException(
                    $"Source '{fullSourceImage}' is not a valid live photo supported for cover change (protocol: {facts.Protocol}).");
            }

            (OutputProfile profile, StructuredMergeOptions structuredOptions) = MapTargetProfile(facts);
            ImageContainer coverContainer = profile.MediaRequirement.ImageContainer;

            var workspaceAttempt = MediaWorkspace.TryCreate(token);
            if (workspaceAttempt.Failure is { } workspaceFailure)
                throw workspaceFailure;

            using var workspace = workspaceAttempt.Workspace!;

            var prepRequirement = profile.MediaRequirement with
            {
                KeepVideoStabilizationEdges = structuredOptions.KeepVideoStabilizationEdges,
                UnspecifiedImageOrientationHandling = UnspecifiedImageOrientationHandling.UseStoredPixels,
                PreferHardwareAcceleration = HardwareService.ShouldPreferHardwareAcceleration()
            };

            var prepAttempt = await new NeutralMediaService().TryCreateNeutralBundleAsync(
                fullSourceImage,
                fullSourceVideo,
                workspace,
                prepRequirement,
                PreservationPolicy.BestEffort,
                token).ConfigureAwait(false);
            if (!prepAttempt.Succeeded || prepAttempt.Bundle?.MotionVideo is not { Path: { Length: > 0 } cleanVideoPath } || !File.Exists(cleanVideoPath))
            {
                throw prepAttempt.Failure ?? new InvalidDataException(
                    "Failed to prepare clean protocol-free motion video from source live photo.");
            }

            string coverExt = coverContainer == ImageContainer.Heic ? ".heic" : ".jpg";
            string extractedCoverPath = Path.Combine(workspace.RootDirectory, "cover_frame" + coverExt);
            var extractAttempt = await NativeMediaService.TryExtractVideoFrameAsync(
                cleanVideoPath,
                extractedCoverPath,
                coverContainer,
                request.TimestampUs,
                request.FrameIndex ?? -1,
                metadataSourceImagePath: fullSourceImage,
                maxDimension: 0,
                quality: 95,
                token: token).ConfigureAwait(false);

            if (!extractAttempt.Succeeded)
            {
                throw extractAttempt.Failure ?? new InvalidOperationException(
                    extractAttempt.Diagnostic ?? "Native video frame extraction failed.");
            }

            string outputDirectory = Path.GetDirectoryName(fullOutputImage)!;
            string baseName = Path.GetFileNameWithoutExtension(fullOutputImage);

            var mergeOptions = new LivePhotoMergeRunOptions
            {
                OutputDirectory = outputDirectory,
                OutputFilePath = fullOutputImage,
                OutputProfile = profile,
                StructuredOptions = structuredOptions with { PreservationPolicy = PreservationPolicy.BestEffort },
                OverwriteExisting = request.OverwriteExisting,
                KeyPhotoTimestampUs = extractAttempt.Info!.SelectedPtsUs
            };

            ProductOperationOutcome outcome = await LivePhotoMergeRunnerService.ProcessSinglePairWithOutcomeAsync(
                extractedCoverPath,
                cleanVideoPath,
                baseName,
                taskIndex: 0,
                mergeOptions,
                token).ConfigureAwait(false);

            if (outcome.Status == ProductOperationStatus.Cancelled)
                throw new OperationCanceledException(token);
            if (!outcome.HasUsableOutputs)
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(outcome.Details)
                    ? "Cover change re-encapsulation failed."
                    : outcome.Details);

            string? committedImage = outcome.CommittedOutputs
                .FirstOrDefault(x => string.Equals(x.Role, "TargetLivePhoto", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(x.Role, "PrimaryImage", StringComparison.OrdinalIgnoreCase))?.Path
                ?? (File.Exists(fullOutputImage) ? fullOutputImage : null);
            if (string.IsNullOrWhiteSpace(committedImage))
                throw new InvalidOperationException("Cover change finished without a committed image output.");

            string? committedVideo = outcome.CommittedOutputs
                .FirstOrDefault(x => string.Equals(x.Role, "MotionVideo", StringComparison.OrdinalIgnoreCase))?.Path;

            return new CoverChangeResult
            {
                OutputImagePath = committedImage,
                OutputVideoPath = committedVideo,
                ActualTimestampUs = extractAttempt.Info.SelectedPtsUs,
                ActualFrameIndex = extractAttempt.Info.SelectedFrameIndex,
                Outcome = outcome
            };
        }

        private static (OutputProfile Profile, StructuredMergeOptions Options) MapTargetProfile(SourceMediaFacts facts)
        {
            ImageContainer img = facts.PrimaryImage.Container;
            VideoContainer vid = facts.MotionVideo?.Container ?? VideoContainer.Unknown;

            return facts.Protocol switch
            {
                SourceProtocol.GoogleMicroVideoV1 => (
                    OutputProfile.Create(
                        TargetProtocol.GoogleMicroVideoV1,
                        vid == VideoContainer.Mov ? OutputMediaFormat.JpegMov : OutputMediaFormat.JpegMp4),
                    new StructuredMergeOptions()),

                SourceProtocol.GoogleMotionPhotoV2 => (
                    OutputProfile.Create(
                        TargetProtocol.GoogleMotionPhotoV2,
                        img == ImageContainer.Heic
                            ? OutputMediaFormat.HeicMov
                            : (vid == VideoContainer.Mov ? OutputMediaFormat.JpegMov : OutputMediaFormat.JpegMp4)),
                    new StructuredMergeOptions()),

                SourceProtocol.OppoLivePhoto => (
                    OutputProfile.Create(TargetProtocol.OppoLivePhoto, OutputMediaFormat.JpegMp4),
                    new StructuredMergeOptions()),

                SourceProtocol.VivoLivePhoto => (
                    OutputProfile.Create(TargetProtocol.VivoLivePhoto, OutputMediaFormat.JpegMp4),
                    new StructuredMergeOptions()),

                SourceProtocol.VivoLegacyDualFile => (
                    OutputProfile.Create(TargetProtocol.VivoLegacyDualFile, OutputMediaFormat.JpegMp4),
                    new StructuredMergeOptions()),

                SourceProtocol.SamsungMotionPhotoJpeg => (
                    OutputProfile.Create(TargetProtocol.SamsungMotionPhoto, OutputMediaFormat.JpegMp4),
                    new StructuredMergeOptions { SamsungVariant = SamsungTargetVariant.Mpv3 }),

                SourceProtocol.SamsungMotionPhotoHeic => (
                    OutputProfile.Create(TargetProtocol.SamsungMotionPhoto, OutputMediaFormat.HeicMp4),
                    new StructuredMergeOptions { SamsungVariant = SamsungTargetVariant.Mpv3 }),

                SourceProtocol.HuaweiMovingPhoto => (
                    OutputProfile.Create(
                        TargetProtocol.HuaweiMovingPhoto,
                        img == ImageContainer.Heic ? OutputMediaFormat.HeicMp4 : OutputMediaFormat.JpegMp4),
                    new StructuredMergeOptions { HuaweiVariant = HuaweiTargetVariant.HuaweiV6 }),

                SourceProtocol.HonorMovingPhoto => (
                    OutputProfile.Create(
                        TargetProtocol.HuaweiMovingPhoto,
                        img == ImageContainer.Heic ? OutputMediaFormat.HeicMp4 : OutputMediaFormat.JpegMp4),
                    new StructuredMergeOptions { HuaweiVariant = HuaweiTargetVariant.HonorV2 }),

                SourceProtocol.AppleLivePhoto => (
                    OutputProfile.Create(
                        TargetProtocol.AppleLivePhoto,
                        img == ImageContainer.Heic ? OutputMediaFormat.HeicMov : OutputMediaFormat.JpegMov),
                    new StructuredMergeOptions()),

                _ => throw new NotSupportedException($"Unsupported source protocol for cover change: {facts.Protocol}.")
            };
        }

        /// <summary>
        /// 为预览/帧序号换算临时提取实况照片内嵌视频。
        /// 调用方负责创建并清理 workDir。
        /// </summary>
        public static async Task<string?> ExtractEmbeddedVideoForPreviewAsync(
            string imagePath,
            LivePhotoProtocolType protocol,
            string workDir,
            CancellationToken token,
            ISourceInspector? sourceInspector = null)
        {
            token.ThrowIfCancellationRequested();
            // The protocol argument is UI context only. Range/container authority
            // always comes from the Native-backed inspector, so a stale protocol
            // label can never select a managed parser or a guessed tail range.
            _ = protocol;
            var facts = await (sourceInspector ?? new SourceInspector())
                .InspectAsync(imagePath, null, token).ConfigureAwait(false);
            var video = facts.MotionVideo;
            if (facts.Protocol is SourceProtocol.NonLive or SourceProtocol.Unknown ||
                video is not { IsPresent: true } || video.SourceIndex != 0)
                return null;
            if (video.ByteOffset < 0 || video.ByteLength <= 0)
                throw new InvalidDataException("Native source inspection returned an invalid embedded video range.");
            if (video.Container is not (VideoContainer.Mp4 or VideoContainer.Mov))
                throw new InvalidDataException("Native source inspection returned an unsupported embedded video container.");

            string extension = video.Container == VideoContainer.Mov ? ".mov" : ".mp4";
            string targetPath = Path.Combine(workDir, "video" + extension);
            await CopyByteRangeAsync(imagePath, targetPath, video.ByteOffset, video.ByteLength, token).ConfigureAwait(false);
            return targetPath;
        }

        private static async Task CopyByteRangeAsync(
            string sourcePath,
            string destPath,
            long start,
            long length,
            CancellationToken token)
        {
            if (start < 0 || length <= 0)
                throw new InvalidDataException("Invalid embedded video range.");

            await using var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                bufferSize: 81920, useAsync: true);
            if (start > src.Length || length > src.Length - start)
                throw new InvalidDataException("Embedded video range is outside the source file.");

            await using var dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None,
                bufferSize: 81920, useAsync: true);
            src.Seek(start, SeekOrigin.Begin);

            var buffer = new byte[81920];
            long remaining = length;
            while (remaining > 0)
            {
                token.ThrowIfCancellationRequested();
                int read = await src.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), token).ConfigureAwait(false);
                if (read == 0)
                    throw new EndOfStreamException("Source changed while extracting the inspected video range.");
                await dst.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                remaining -= read;
            }
        }
    }
}
