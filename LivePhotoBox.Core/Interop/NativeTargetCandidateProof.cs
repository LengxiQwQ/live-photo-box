using System;
using System.Threading;

namespace LivePhotoBox.Interop;

/// <summary>Read-only capability for a sealed pair rejected by Native content validation.
/// This capability can only authorize isolation, never normal publication.</summary>
internal sealed class NativeTargetCandidateProof
{
    private readonly ulong _imageLength, _videoLength;
    private readonly string _imageHash, _videoHash;
    internal TargetValidationException Reason { get; }

    private unsafe NativeTargetCandidateProof(NativeTargetWriterOutputV1 image,
        NativeTargetWriterOutputV1 video, string reason)
    {
        _imageLength = image.ByteLength; _videoLength = video.ByteLength;
        _imageHash = Convert.ToHexString(new ReadOnlySpan<byte>(image.Sha256, 32));
        _videoHash = Convert.ToHexString(new ReadOnlySpan<byte>(video.Sha256, 32));
        Reason = new TargetValidationException(string.IsNullOrWhiteSpace(reason)
            ? "Native content validation rejected the complete sealed target pair." : reason);
    }

    internal static unsafe NativeTargetCandidateProof? TryObserve(nint context, nint plan, string reason)
    {
        NativeTargetWriterOutputV1* outputs = stackalloc NativeTargetWriterOutputV1[2];
        for (int i = 0; i < 2; i++) outputs[i] = new()
            { StructSize = (uint)sizeof(NativeTargetWriterOutputV1), Version = 1 };
        var status = new NativeTargetWriterStatusV1
            { StructSize = (uint)sizeof(NativeTargetWriterStatusV1), Version = 1 };
        if (NativeMethods.TargetWriterGetCandidates(context, plan, outputs, 2, out uint count, ref status) != NativeResult.Ok ||
            count != 2 || status.State != 6 || status.FailureCategory != 8 || status.OutputCount != 2 ||
            status.TargetProfile is not (7 or 8)) return null;
        for (uint i = 0; i < 2; i++)
        {
            var output = outputs[i];
            if (output.StructSize != sizeof(NativeTargetWriterOutputV1) || output.Version != 1 ||
                output.ArtifactRole != i || output.ArtifactIndex != i || output.Generation != status.Generation ||
                output.TargetProfile != status.TargetProfile || output.StageId == 0 || output.ByteLength == 0 ||
                output.ByteLength > long.MaxValue || output.Identity.LinkCount != 1 ||
                output.Identity.FileSize != output.ByteLength) return null;
        }
        if (outputs[0].StageId == outputs[1].StageId || outputs[0].TargetVersion != outputs[1].TargetVersion) return null;
        return new(outputs[0], outputs[1], reason);
    }

    internal Exception? ValidationFailure(WindowsSplitOutputPublisher.TargetPublicationStage image,
        WindowsSplitOutputPublisher.TargetPublicationStage video, CancellationToken token)
    {
        if (token.IsCancellationRequested) return new OperationCanceledException(token);
        var imageAttempt = image.TryOpenRead();
        if (imageAttempt.Failure is { } imageFailure) return imageFailure;
        using var imageReader = imageAttempt.Reader!;
        var videoAttempt = video.TryOpenRead();
        if (videoAttempt.Failure is { } videoFailure) return videoFailure;
        using var videoReader = videoAttempt.Reader!;
        if ((ulong)image.ByteLength != _imageLength || (ulong)video.ByteLength != _videoLength ||
            image.Sha256 != _imageHash || video.Sha256 != _videoHash)
            return new TargetTransportMismatchException("Transported candidate differs from the Native sealed pair.");
        return token.IsCancellationRequested ? new OperationCanceledException(token) : Reason;
    }
}
