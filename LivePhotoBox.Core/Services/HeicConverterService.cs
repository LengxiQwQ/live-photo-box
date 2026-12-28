using LivePhotoBox.Interop;
using LivePhotoBox.Media;
using LivePhotoBox.Media.Image;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Media.Workspace;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace LivePhotoBox.Services;

/// <summary>Compatibility signatures over the canonical Native image converter.</summary>
public static class HeicConverterService
{
    // Extension-only helper retained for callers deciding whether conversion is needed.
    public static bool IsHeicFile(string path) =>
        path.EndsWith(".heic", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".heif", StringComparison.OrdinalIgnoreCase);

    public static int DecoderIndex => 0;

    public static async Task<string> ConvertToJpegAsync(string heicPath, CancellationToken token = default)
    {
        if (!IsHeicFile(heicPath)) return heicPath;
        token.ThrowIfCancellationRequested();
        string fullSource = Path.GetFullPath(heicPath);
        string directory = Path.GetDirectoryName(fullSource)!;
        if (await StandardHdrConversionService.HasHeicGainMapAsync(fullSource, token).ConfigureAwait(false))
            return await ConvertHdrToJpegOrFailAsync(fullSource, directory, token).ConfigureAwait(false);

        string destination = Path.ChangeExtension(fullSource, ".jpg");
        await ConvertAndPublishNoReplaceAsync(fullSource, destination, ImageContainer.Jpeg, 100, token).ConfigureAwait(false);
        return destination;
    }

    public static Task<string> ConvertToJpegAsync(string heicPath, string outputDirectory,
        CancellationToken token = default) => ConvertToJpegAsync(heicPath, outputDirectory, 100, token);

    public static async Task<string> ConvertToJpegAsync(string heicPath, string outputDirectory,
        int quality, CancellationToken token = default)
    {
        if (!IsHeicFile(heicPath)) return heicPath;
        token.ThrowIfCancellationRequested();
        if (await StandardHdrConversionService.HasHeicGainMapAsync(heicPath, token).ConfigureAwait(false))
            return await ConvertHdrToJpegOrFailAsync(heicPath, outputDirectory, token).ConfigureAwait(false);

        string destination = AllocateOutputPath(outputDirectory, ".jpg");
        await ConvertAndPublishNoReplaceAsync(heicPath, destination, ImageContainer.Jpeg, quality, token).ConfigureAwait(false);
        return destination;
    }

    public static async Task<string> ConvertToHeicAsync(string sourcePath, string outputDirectory,
        CancellationToken token = default)
    {
        if (IsHeicFile(sourcePath)) return sourcePath;
        token.ThrowIfCancellationRequested();
        if (await StandardHdrConversionService.HasStandardJpegGainMapAsync(sourcePath, token).ConfigureAwait(false))
        {
            // This legacy signature has no trusted semantic binding. Preserve its
            // explicit Unsupported behavior; never fall back to plain SDR.
            return await StandardHdrConversionService.ConvertJpegToHeicAsync(
                sourcePath, outputDirectory, token).ConfigureAwait(false);
        }
        string destination = AllocateOutputPath(outputDirectory, ".heic");
        await ConvertAndPublishNoReplaceAsync(sourcePath, destination, ImageContainer.Heic, 90, token).ConfigureAwait(false);
        return destination;
    }

    private static string AllocateOutputPath(string outputDirectory, string extension)
    {
        string fullDir = Path.GetFullPath(outputDirectory);
        Directory.CreateDirectory(fullDir);
        return Path.Combine(fullDir, $"img-conv-{Guid.NewGuid():N}{extension}");
    }

    private static async Task ConvertAndPublishNoReplaceAsync(string sourcePath, string destinationPath,
        ImageContainer targetContainer, int quality, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var workspaceAttempt = MediaWorkspace.TryCreate(token);
        if (workspaceAttempt.Failure is { } workspaceFailure)
            throw workspaceFailure;
        await using var workspace = workspaceAttempt.Workspace!;
        var preparation = await new NeutralMediaService(
            imageConverter: new RequestedQualityImageConverter(quality)).TryCreateStandaloneImageBundleAsync(
            sourcePath,
            workspace,
            new MediaFormatRequirement
            {
                ImageContainer = targetContainer,
                VideoContainer = VideoContainer.Unknown,
                VideoCodec = VideoCodec.Copy
            },
            PreservationPolicy.BestEffort,
            token).ConfigureAwait(false);
        if (preparation.Failure is { } preparationFailure)
        {
            if (preparationFailure is OperationCanceledException)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(preparationFailure).Throw();
            throw new InvalidOperationException($"Native image conversion failed: {preparationFailure.Message}", preparationFailure);
        }
        if (preparation.Bundle?.PrimaryImage is not { } output || !File.Exists(output.Path))
            throw new InvalidOperationException("Native image conversion produced no output.");

        var publication = await WindowsOutputArtifactPublisher.TryPublishCopyAsync(
            output, destinationPath, overwriteExisting: false, token).ConfigureAwait(false);
        if (publication.Failure is { } publicationFailure)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(publicationFailure).Throw();
    }

    private sealed class RequestedQualityImageConverter(int quality) : IImageConverter
    {
        public Task<ImageConversionResult> ConvertAsync(ImageConversionRequest request,
            CancellationToken cancellationToken = default) =>
            new ImageConverter().TryConvertAsync(request with { Quality = quality }, cancellationToken);
    }

    private static async Task<string> ConvertHdrToJpegOrFailAsync(string sourcePath, string outputDirectory,
        CancellationToken token)
    {
        try
        {
            return await StandardHdrConversionService.ConvertHeicToJpegAsync(
                sourcePath, outputDirectory, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"HDR/GainMap conversion failed for {Path.GetFileName(sourcePath)}; plain JPEG fallback is forbidden.", ex);
        }
    }
}
