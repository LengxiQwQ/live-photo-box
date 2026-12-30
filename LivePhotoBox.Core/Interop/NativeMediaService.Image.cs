using System;
using System.Collections.Generic;
using System.IO;
using System.Globalization;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using LivePhotoBox.Media.Extraction;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Media.Inspection;
using LivePhotoBox.Protocols.Cleaning;
using LivePhotoBox.Media.Workspace;
namespace LivePhotoBox.Interop;

public static partial class NativeMediaService
{
    internal static Task<NativeHdrGainMapConversionTransaction> StageHeicGainMapToJpegUltraHdrAsync(
        string sourcePath,
        string outputPath,
        ImageHdrGainMapSourceBinding binding,
        long expectedFileSize,
        int quality,
        HdrOutputPolicy hdrOutputPolicy,
        CancellationToken cancellationToken = default) =>
        StageBoundHdrGainMapAsync(sourcePath, outputPath, binding, expectedFileSize, quality,
            hdrOutputPolicy, ImageHdrGainMapTargetSemantic.JpegIsoGainMap, cancellationToken);

    internal static Task<NativeHdrGainMapConversionTransaction> StageJpegGainMapToHeicAsync(
        string sourcePath,
        string outputPath,
        ImageHdrGainMapSourceBinding binding,
        long expectedFileSize,
        int quality,
        HdrOutputPolicy hdrOutputPolicy,
        CancellationToken cancellationToken = default) =>
        StageBoundHdrGainMapAsync(sourcePath, outputPath, binding, expectedFileSize, quality,
            hdrOutputPolicy, ImageHdrGainMapTargetSemantic.HeicGainMapAuxiliary, cancellationToken);

    private static async Task<NativeHdrGainMapConversionTransaction> StageBoundHdrGainMapAsync(
        string sourcePath,
        string outputPath,
        ImageHdrGainMapSourceBinding binding,
        long expectedFileSize,
        int quality,
        HdrOutputPolicy hdrOutputPolicy,
        ImageHdrGainMapTargetSemantic targetSemantic,
        CancellationToken cancellationToken)
    {
        var attempt = await TryStageBoundHdrGainMapAsync(sourcePath, outputPath, binding, expectedFileSize, quality,
            hdrOutputPolicy, targetSemantic, cancellationToken).ConfigureAwait(false);
        if (attempt.Failure is { } failure) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        return attempt.Transaction!;
    }

    internal sealed record HdrStageAttempt(NativeHdrGainMapConversionTransaction? Transaction, Exception? Failure);

    internal static Task<HdrStageAttempt> TryStageBoundHdrGainMapAsync(
        string sourcePath,
        string outputPath,
        ImageHdrGainMapSourceBinding binding,
        long expectedFileSize,
        int quality,
        HdrOutputPolicy hdrOutputPolicy,
        ImageHdrGainMapTargetSemantic targetSemantic,
        CancellationToken cancellationToken,
        PreservationPolicy preservationPolicy = PreservationPolicy.Strict)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        ArgumentNullException.ThrowIfNull(binding);

        if (expectedFileSize <= 0 || quality is < 1 or > 100)
            return Task.FromResult(new HdrStageAttempt(null, new InvalidDataException("HDR/GainMap conversion requires a positive source size and quality in [1,100].")));
        if ((targetSemantic == ImageHdrGainMapTargetSemantic.JpegIsoGainMap && binding.SourceContainer != ImageContainer.Heic) ||
            (targetSemantic == ImageHdrGainMapTargetSemantic.HeicGainMapAuxiliary && binding.SourceContainer is not (ImageContainer.Jpeg or ImageContainer.Heic)) ||
            targetSemantic is not ImageHdrGainMapTargetSemantic.JpegIsoGainMap and
                not ImageHdrGainMapTargetSemantic.HeicGainMapAuxiliary)
            return Task.FromResult(new HdrStageAttempt(null, new InvalidDataException("The bound GainMap source and target semantic pair is unsupported.")));
        if (cancellationToken.IsCancellationRequested) return Task.FromResult(new HdrStageAttempt(null, new OperationCanceledException(cancellationToken)));

        return Task.Run<HdrStageAttempt>(() =>
        {
            byte[] sourceHash = ParseRequiredSha256(binding.SourceSha256, "source");
            byte[] primaryHash = ParseRequiredSha256(binding.PrimaryImageSha256, "primary image");
            byte[] gainMapHash = ParseRequiredSha256(binding.GainMapSha256, "GainMap");
            var request = new NativeHdrGainMapConversionRequestV1
            {
                StructSize = checked((uint)Marshal.SizeOf<NativeHdrGainMapConversionRequestV1>()),
                ApiVersion = 1,
                SourceContainer = (int)binding.SourceContainer,
                TargetSemantic = (int)targetSemantic,
                Quality = quality,
                HdrOutputPolicy = (int)hdrOutputPolicy,
                ItemId = binding.ItemId,
                AuxiliaryIndex = binding.AuxiliaryIndex,
                Representation = (int)binding.Representation,
                Ownership = (int)binding.Ownership,
                OwnerArtifactRole = (int)binding.OwnerArtifactRole,
                Reserved = preservationPolicy == PreservationPolicy.BestEffort ? 1u : 0u,
                SourceRange = new NativeMediaRange
                {
                    Offset = checked((ulong)binding.ByteOffset),
                    Length = checked((ulong)binding.ByteLength)
                },
                ExpectedVolumeSerial = binding.SourceFileIdentity.VolumeSerialNumber,
                ExpectedLinkCount = binding.SourceFileIdentity.LinkCount,
                ExpectedFileIndex = binding.SourceFileIdentity.FileIndex,
                ExpectedFileSize = checked((ulong)expectedFileSize)
            };

            unsafe
            {
                byte* sourceHashBuffer = request.SourceSha256;
                byte* primaryHashBuffer = request.PrimarySha256;
                byte* gainMapHashBuffer = request.GainMapSha256;
                byte* stableIdentityBuffer = request.StableIdentity;
                byte* inspectedStableIdentityBuffer = request.InspectedStableIdentity;
                byte* semanticBuffer = request.Semantic;
                byte* ownerIdentityBuffer = request.OwnerIdentity;
                byte* inspectedOwnerIdentityBuffer = request.InspectedOwnerIdentity;
                byte* relationshipBuffer = request.Relationship;
                sourceHash.CopyTo(new Span<byte>(sourceHashBuffer, 32));
                primaryHash.CopyTo(new Span<byte>(primaryHashBuffer, 32));
                gainMapHash.CopyTo(new Span<byte>(gainMapHashBuffer, 32));
                CopyStrictUtf8(stableIdentityBuffer, binding.StableIdentity, 96);
                CopyStrictUtf8(inspectedStableIdentityBuffer, binding.InspectedStableIdentity, 96);
                CopyStrictUtf8(semanticBuffer, binding.Semantic, 64);
                CopyStrictUtf8(ownerIdentityBuffer, binding.OwnerIdentity, 96);
                CopyStrictUtf8(inspectedOwnerIdentityBuffer, binding.InspectedOwnerIdentity, 96);
                CopyStrictUtf8(relationshipBuffer, binding.Relationship, 64);
            }

            var context = NativeContext.Create(cancellationToken);
            var result = new NativeHdrGainMapConversionResultV1
            {
                StructSize = checked((uint)Marshal.SizeOf<NativeHdrGainMapConversionResultV1>()),
                ApiVersion = 1
            };
            try
            {
                NativeResult nativeResult = NativeMethods.StageHdrGainMapV1(
                context.Handle, sourcePath, outputPath, ref request, ref result);
                if (nativeResult != NativeResult.Ok) { var failure = context.CreateFailure(nativeResult); context.Dispose(); return new(null, failure); }
                if (result.TransactionToken == 0)
                    { context.Dispose(); return new(null, new InvalidDataException("Native HDR/GainMap stage did not return an owned transaction token.")); }
                string stagingPath = result.GetStagingPath();
                if (!Path.IsPathFullyQualified(stagingPath))
                    { context.Dispose(); return new(null, new InvalidDataException("Native HDR/GainMap stage path is not absolute.")); }
                return new(new NativeHdrGainMapConversionTransaction(context, result, stagingPath), null);
            }
            catch
            {
                context.Dispose();
                throw;
            }
        }, CancellationToken.None);
    }

    private static byte[] ParseRequiredSha256(string value, string label)
    {
        byte[] bytes;
        try { bytes = Convert.FromHexString(value); }
        catch (FormatException ex) { throw new InvalidDataException($"Bound {label} SHA-256 is malformed.", ex); }
        if (bytes.Length != 32) throw new InvalidDataException($"Bound {label} SHA-256 is not 32 bytes.");
        return bytes;
    }

    private static unsafe void CopyStrictUtf8(byte* destination, string value, int capacity)
    {
        int count = Encoding.UTF8.GetByteCount(value);
        if (count >= capacity)
            throw new InvalidDataException("A bound UTF-8 GainMap identity exceeds its versioned Native ABI field.");
        int written = Encoding.UTF8.GetBytes(value.AsSpan(), new Span<byte>(destination, count));
        destination[written] = 0;
    }

    // R5 codec foundation only: Native encodes two HEVC image items. It does
    // not attach auxC/auxl or assign GainMap/vendor meaning; those remain the
    // project-owned structural writer's responsibility.
    internal static Task<NativeHeicEncodedImagesInfo> EncodeHeicPrimaryAndSecondaryJpegsAsync(
        string primaryJpegPath,
        string secondaryJpegPath,
        string outputHeicPath,
        int quality,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(primaryJpegPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(secondaryJpegPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputHeicPath);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var context = NativeContext.Create(cancellationToken);
            var info = new NativeHeicEncodedImagesInfo
            {
                StructSize = checked((uint)Marshal.SizeOf<NativeHeicEncodedImagesInfo>())
            };
            NativeResult result = NativeMethods.EncodeHeicPrimaryAndSecondaryJpegs(
                context.Handle, primaryJpegPath, secondaryJpegPath, outputHeicPath, quality, ref info);
            context.ThrowIfFailed(result);
            if (info.PrimaryItemId == 0 || info.SecondaryItemId == 0 || info.PrimaryItemId == info.SecondaryItemId)
            {
                throw new InvalidOperationException("Native HEIC two-image codec staging returned invalid item identities.");
            }
            return info;
        }, cancellationToken);
    }

    // Read-only codec evidence for the actual primary pixel surface. This does
    // not grant vendor or GainMap semantic authority to libheif.
    internal static Task<NativeHeicPrimaryDecodeInfo> DecodeHeicPrimaryAsync(
        string inputHeicPath,
        CancellationToken cancellationToken = default)
        => DecodeHeicPrimaryStrictAsync(inputHeicPath, cancellationToken);

    private static async Task<NativeHeicPrimaryDecodeInfo> DecodeHeicPrimaryStrictAsync(
        string inputHeicPath, CancellationToken cancellationToken)
    {
        var attempt = await TryDecodeHeicPrimaryAsync(inputHeicPath, cancellationToken).ConfigureAwait(false);
        if (attempt.Failure is { } failure) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        return attempt.Info;
    }

    internal sealed record HeicPrimaryDecodeAttempt(NativeHeicPrimaryDecodeInfo Info, Exception? Failure);

    internal static Task<HeicPrimaryDecodeAttempt> TryDecodeHeicPrimaryAsync(
        string inputHeicPath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputHeicPath);
        if (cancellationToken.IsCancellationRequested)
            return Task.FromResult(new HeicPrimaryDecodeAttempt(default, new OperationCanceledException(cancellationToken)));
        return Task.Run(() =>
        {
            if (cancellationToken.IsCancellationRequested)
                return new HeicPrimaryDecodeAttempt(default, new OperationCanceledException(cancellationToken));
            using var context = NativeContext.Create(cancellationToken);
            var info = new NativeHeicPrimaryDecodeInfo
            {
                StructSize = checked((uint)Marshal.SizeOf<NativeHeicPrimaryDecodeInfo>())
            };
            NativeResult result = NativeMethods.DecodeHeicPrimaryImage(context.Handle, inputHeicPath, ref info);
            if (result != NativeResult.Ok) return new HeicPrimaryDecodeAttempt(default, context.CreateFailure(result));
            if (info.PrimaryItemId == 0 || info.Width == 0 || info.Height == 0 ||
                info.SourceBitDepth == 0 || info.DecodedSignalBitDepth == 0 || info.DecodedStorageBitDepth == 0)
            {
                return new HeicPrimaryDecodeAttempt(default, new InvalidOperationException("Native HEIC primary decode returned incomplete pixel facts."));
            }
            return new HeicPrimaryDecodeAttempt(info, null);
        }, CancellationToken.None);
    }

    public static Task<bool> ConvertImageAsync(
        string inputImagePath,
        string outputImagePath,
        ImageContainer targetContainer,
        int quality,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        return Task.Run(() =>
        {
            using var ctx = NativeContext.Create(cancellationToken);
            NativeResult res = NativeMethods.ConvertImage(
                ctx.Handle,
                inputImagePath,
                outputImagePath,
                (int)targetContainer,
                quality,
                out int outReencoded);

            ctx.ThrowIfFailed(res);

            return outReencoded != 0;
        }, cancellationToken);
    }

    // Private producer binding for ImageConverter.  The staged-output record
    // uses the existing ABI data shape, populated by Native from the CREATE_NEW
    // handle.  Hash/length are then captured from a managed held handle only
    // after that registered file ID has been matched; no pathname-only claim
    // can become artifact ownership.
    internal static Task<NativeImageConversionAttempt> ConvertImageWithOutputEvidenceAsync(
        string inputImagePath,
        string outputImagePath,
        ImageContainer targetContainer,
        int quality,
        CancellationToken cancellationToken = default)
    {

        return Task.Run(() =>
        {
            if(cancellationToken.IsCancellationRequested)return new NativeImageConversionAttempt(false,null,null)
                {ResultCode=NativeResult.Cancelled,Diagnostic="Image operation cancelled."};
            using var ctx = NativeContext.Create(cancellationToken);
            NativeResult result = NativeMethods.ConvertImage(
                ctx.Handle,
                inputImagePath,
                outputImagePath,
                (int)targetContainer,
                quality,
                out int outReencoded);
            if (result != NativeResult.Ok)
                return new NativeImageConversionAttempt(false, null, null)
                { ResultCode = result, Diagnostic = ctx.GetLastError() };

            var evidence = TryCaptureRegisteredOutputEvidence(ctx, outputImagePath, MediaArtifactKind.PrimaryImage);
            return new NativeImageConversionAttempt(outReencoded != 0, evidence.Evidence, evidence.Failure);
        }, CancellationToken.None);
    }

    internal sealed record ImageExifRepairProbe(bool Supported, uint Changes, string? Diagnostic);

    // Expected file/capability limitations are data during discovery, not exceptions.
    internal static async Task<ImageExifRepairProbe> ProbeImageExifRepairAsync(string source, uint actions, CancellationToken token)
    {
        var attempt = await TryRepairImageExifAsync(source, null, actions, token).ConfigureAwait(false);
        if (attempt.Failure is NotSupportedException) return new(false, 0, attempt.Failure.Message);
        if (attempt.Failure is { } failure) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        return new(true, attempt.Changes, null);
    }

    internal sealed record ImageExifRepairAttempt(uint Changes, NativeRegisteredOutputEvidence? Evidence, Exception? Failure);

    internal static Task<ImageExifRepairAttempt> TryRepairImageExifAsync(string source, string? output, uint actions, CancellationToken token)
        => Task.Run<ImageExifRepairAttempt>(() =>
        {
            if (token.IsCancellationRequested) return new(0, null, new OperationCanceledException(token));
            using var context = NativeContext.Create(token);
            var result = NativeMethods.RepairImageExif(context.Handle, source, output, actions, out uint changed);
            if (result != NativeResult.Ok) return new(0, null, context.CreateFailure(result));
            var evidence = changed != 0 && output != null ? TryCaptureRegisteredOutputEvidence(context, output, MediaArtifactKind.PrimaryImage) : new RegisteredOutputAttempt(null, null);
            return new(changed, evidence.Evidence, evidence.Failure);
        }, CancellationToken.None);

    internal static async Task<(uint Changes, NativeRegisteredOutputEvidence? Evidence)> RepairImageExifAsync(
        string source, string? output, uint actions, CancellationToken token)
    {
        var attempt = await TryRepairImageExifAsync(source, output, actions, token).ConfigureAwait(false);
        if (attempt.Failure is { } failure)
        {
            if (failure is NotSupportedException) throw new InvalidOperationException(failure.Message, failure);
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }
        return (attempt.Changes, attempt.Evidence);
    }

    public static Task TransformJpegLosslesslyAsync(
        string inputImagePath,
        string outputImagePath,
        int transform,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.Run(() =>
        {
            using var ctx = NativeContext.Create(cancellationToken);
            NativeResult res = NativeMethods.TransformJpegLosslessly(
                ctx.Handle, inputImagePath, outputImagePath, transform);
            ctx.ThrowIfFailed(res);
        }, cancellationToken);
    }

    internal static Task<NativeImageConversionAttempt> TransformJpegLosslesslyWithOutputEvidenceAsync(
        string inputImagePath,
        string outputImagePath,
        int transform,
        CancellationToken cancellationToken = default, bool allowReencode = false)
    {

        return Task.Run(() =>
        {
            if(cancellationToken.IsCancellationRequested)return new NativeImageConversionAttempt(false,null,null)
                {ResultCode=NativeResult.Cancelled,Diagnostic="Image operation cancelled."};
            using var ctx = NativeContext.Create(cancellationToken);
            int encoded = 0;
            NativeResult result = allowReencode && transform == 7
                ? NativeMethods.NormalizeJpegCompatible(ctx.Handle, inputImagePath, outputImagePath, out encoded)
                : NativeMethods.TransformJpegLosslessly(ctx.Handle, inputImagePath, outputImagePath, transform);
            if (result != NativeResult.Ok)
                return new NativeImageConversionAttempt(false, null, null)
                { ResultCode = result, Diagnostic = ctx.GetLastError() };

            var evidence = TryCaptureRegisteredOutputEvidence(ctx, outputImagePath, MediaArtifactKind.PrimaryImage);
            return new NativeImageConversionAttempt(encoded != 0, evidence.Evidence, evidence.Failure);
        }, CancellationToken.None);
    }

    public static Task ReassembleJpegGainMapAsync(
        string primaryJpegPath,
        string gainmapJpegPath,
        string outputPath,
        string expectedGainMapSha256,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ReassembleJpegGainMapWithOutputEvidenceAsync(
            primaryJpegPath,
            gainmapJpegPath,
            outputPath,
            expectedGainMapSha256,
            cancellationToken);
    }

    internal static async Task<NativeRegisteredOutputEvidence> ReassembleJpegGainMapWithOutputEvidenceAsync(
        string primaryJpegPath,
        string gainmapJpegPath,
        string outputPath,
        string expectedGainMapSha256,
        CancellationToken cancellationToken = default)
    {
        var attempt = await TryReassembleJpegGainMapAsync(primaryJpegPath, gainmapJpegPath, outputPath,
            expectedGainMapSha256, cancellationToken).ConfigureAwait(false);
        if (attempt.Failure is { } failure) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        return attempt.Evidence!;
    }

    internal static Task<RegisteredOutputAttempt> TryReassembleJpegGainMapAsync(
        string primaryJpegPath, string gainmapJpegPath, string outputPath,
        string expectedGainMapSha256, CancellationToken cancellationToken = default)
    {
        return Task.Run<RegisteredOutputAttempt>(() =>
        {
            if (cancellationToken.IsCancellationRequested) return new(null, new OperationCanceledException(cancellationToken));
            using var ctx = NativeContext.Create(cancellationToken);
            NativeResult res = NativeMethods.lpb_reassemble_jpeg_gainmap(
                ctx.Handle,
                primaryJpegPath,
                gainmapJpegPath,
                outputPath,
                expectedGainMapSha256);
            if (res != NativeResult.Ok) return new(null, ctx.CreateFailure(res));
            return TryCaptureRegisteredOutputEvidence(ctx, outputPath, MediaArtifactKind.PrimaryImage);
        }, CancellationToken.None);
    }

    internal sealed record EncodeGifOptions(
        uint MaxDimension = 720,
        uint OutputWidth = 0,
        uint OutputHeight = 0,
        uint FitMode = 0,
        int RotationDegrees = 0,
        bool FlipHorizontal = false,
        uint LoopCount = 0,
        bool Dither = true,
        uint MaxColors = 256);

    internal sealed record GifFrameInput(
        string ImagePath,
        long DurationUs);

    internal sealed record EncodeGifAttempt(
        NativeResult Result,
        string? Diagnostic,
        Exception? Failure)
    {
        internal bool Succeeded => Result == NativeResult.Ok;
    }

    internal static Task<EncodeGifAttempt> TryEncodeGifAsync(
        string outputGifPath,
        EncodeGifOptions options,
        IReadOnlyList<GifFrameInput> frames,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(outputGifPath))
            throw new ArgumentException("Output GIF path cannot be empty.", nameof(outputGifPath));
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(frames);
        if (frames.Count == 0)
            throw new ArgumentException("GIF must contain at least one frame.", nameof(frames));

        return Task.Run(() =>
        {
            if (cancellationToken.IsCancellationRequested)
                return new EncodeGifAttempt(
                    NativeResult.Cancelled, "GIF encode cancelled.", new OperationCanceledException(cancellationToken));

            using var context = NativeContext.Create(cancellationToken);
            var allocatedStrings = new List<nint>(frames.Count);
            try
            {
                unsafe
                {
                    if (sizeof(NativeEncodeGifRequestV1) != 48 ||
                        sizeof(NativeGifFrameV1) != 40)
                    {
                        throw new InvalidDataException("EncodeGif ABI struct layout mismatch.");
                    }

                    var nativeFrames = new NativeGifFrameV1[frames.Count];
                    for (int i = 0; i < frames.Count; i++)
                    {
                        GifFrameInput item = frames[i];
                        if (string.IsNullOrWhiteSpace(item.ImagePath))
                            return new EncodeGifAttempt(
                                NativeResult.InvalidArgument, $"GIF frame #{i + 1} has an empty path.", null);

                        nint pathPtr = Marshal.StringToCoTaskMemUTF8(item.ImagePath);
                        allocatedStrings.Add(pathPtr);

                        nativeFrames[i] = new NativeGifFrameV1
                        {
                            StructSize = (uint)sizeof(NativeGifFrameV1),
                            Width = 0,
                            Height = 0,
                            Stride = 0,
                            DurationUs = Math.Max(20_000L, item.DurationUs),
                            ImagePathUtf8 = pathPtr,
                            Rgb24Pixels = nint.Zero
                        };
                    }

                    int normalizedRotation = ((options.RotationDegrees % 360) + 360) % 360;
                    var req = new NativeEncodeGifRequestV1
                    {
                        StructSize = (uint)sizeof(NativeEncodeGifRequestV1),
                        ApiVersion = 1,
                        OutputWidth = options.OutputWidth,
                        OutputHeight = options.OutputHeight,
                        MaxDimension = options.MaxDimension,
                        FitMode = options.FitMode,
                        RotationDegrees = normalizedRotation,
                        FlipHorizontal = options.FlipHorizontal ? 1u : 0u,
                        LoopCount = options.LoopCount,
                        Dither = options.Dither ? 1u : 0u,
                        MaxColors = options.MaxColors,
                        Reserved = 0
                    };

                    NativeResult res;
                    fixed (NativeGifFrameV1* ptr = nativeFrames)
                    {
                        res = NativeMethods.EncodeGifV1(
                            context.Handle,
                            outputGifPath,
                            ref req,
                            ptr,
                            (uint)nativeFrames.Length);
                    }

                    RegisterEditorOutputs(context);
                    if (res != NativeResult.Ok)
                        return new EncodeGifAttempt(res, context.GetLastError(), context.CreateFailure(res));

                    return new EncodeGifAttempt(res, null, null);
                }
            }
            finally
            {
                foreach (nint ptr in allocatedStrings)
                {
                    if (ptr != nint.Zero)
                        Marshal.FreeCoTaskMem(ptr);
                }
            }
        }, CancellationToken.None);
    }
}
