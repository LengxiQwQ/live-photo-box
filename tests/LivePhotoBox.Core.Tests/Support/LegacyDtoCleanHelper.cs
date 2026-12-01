using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Protocols.Cleaning;

namespace LivePhotoBox.Core.Tests.Support;

/// <summary>
/// Test-only helper that invokes the legacy DTO-based Native cleanup entry points
/// against the production Native library to prove they fail closed with
/// <see cref="LivePhotoBox.Media.Extraction.ExtractionFailureCategory.AuthorityViolation"/>.
/// </summary>
internal static class LegacyDtoCleanHelper
{
    internal static Task<IReadOnlyList<RemovedProtocolFact>> CleanSourceProtocolAsync(
        SourceMediaFacts facts,
        IReadOnlyList<PlannedCleanupAction> actions,
        string inputImagePath,
        string? inputVideoPath,
        string? outputImagePath,
        string? outputVideoPath,
        CancellationToken cancellationToken = default)
    {
        var targets = new List<PlannedArtifactTarget>();
        if (File.Exists(inputImagePath))
        {
            var fi = new FileInfo(inputImagePath);
            using var sha = SHA256.Create();
            using var stream = File.OpenRead(inputImagePath);
            string hash = Convert.ToHexString(sha.ComputeHash(stream));
            targets.Add(new PlannedArtifactTarget
            {
                Role = MediaArtifactKind.PrimaryImage,
                ExpectedByteLength = fi.Length,
                ExpectedSha256 = hash
            });
        }
        if (!string.IsNullOrEmpty(inputVideoPath) && File.Exists(inputVideoPath))
        {
            var fi = new FileInfo(inputVideoPath);
            using var sha = SHA256.Create();
            using var stream = File.OpenRead(inputVideoPath);
            string hash = Convert.ToHexString(sha.ComputeHash(stream));
            targets.Add(new PlannedArtifactTarget
            {
                Role = MediaArtifactKind.MotionVideo,
                ExpectedByteLength = fi.Length,
                ExpectedSha256 = hash
            });
        }
        return CleanSourceProtocolAsync(
            facts,
            actions,
            targets,
            inputImagePath,
            inputVideoPath,
            outputImagePath ?? throw new ArgumentNullException(nameof(outputImagePath)),
            outputVideoPath,
            cancellationToken);
    }

    internal static Task<IReadOnlyList<RemovedProtocolFact>> CleanSourceProtocolAsync(
        SourceMediaFacts facts,
        IReadOnlyList<PlannedCleanupAction> actions,
        IReadOnlyList<PlannedArtifactTarget>? targets,
        string inputImagePath,
        string? inputVideoPath,
        string outputImagePath,
        string? outputVideoPath,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        return Task.Run(() =>
        {
            using var ctx = NativeContext.Create(cancellationToken);
            NativeSourceMediaFacts nativeFacts = NativeMediaService.MapToNativeFacts(facts);

            int actionCount = actions?.Count ?? 0;
            Span<NativeCleanupAction> actionsBuf = actionCount > 0 ? stackalloc NativeCleanupAction[actionCount] : default;

            int targetCount = targets?.Count ?? 0;
            Span<NativeCleanupArtifactBinding> targetsBuf = targetCount > 0 ? stackalloc NativeCleanupArtifactBinding[targetCount] : default;

            unsafe
            {
                for (int i = 0; i < actionCount; i++)
                {
                    actionsBuf[i].StructSize = (uint)sizeof(NativeCleanupAction);
                    fixed (byte* pId = actionsBuf[i].ResidueId)
                        WriteFixedUtf8String(pId, 64, actions![i].ResidueId);
                    actionsBuf[i].OwnerProtocol = (int)actions[i].OwnerProtocol;
                    actionsBuf[i].ArtifactRole = (int)actions[i].ArtifactRole;
                    actionsBuf[i].StructureKind = (int)actions[i].StructureKind;
                    fixed (byte* pSel = actionsBuf[i].Selector)
                        WriteFixedUtf8String(pSel, 128, actions[i].Selector);
                    fixed (byte* pSem = actionsBuf[i].ExpectedSemantic)
                        WriteFixedUtf8String(pSem, 64, actions[i].ExpectedSemantic);
                    fixed (byte* pFp = actionsBuf[i].ExpectedFingerprint)
                        WriteFixedUtf8String(pFp, 64, actions[i].ExpectedFingerprint);
                    actionsBuf[i].CoordinateSpace = (int)actions[i].CoordinateSpace;
                    actionsBuf[i].RemovalMode = (int)actions[i].RemovalMode;
                    actionsBuf[i].IsMandatory = actions[i].IsMandatory ? 1 : 0;
                }

                for (int i = 0; i < targetCount; i++)
                {
                    targetsBuf[i].StructSize = (uint)sizeof(NativeCleanupArtifactBinding);
                    targetsBuf[i].ArtifactRole = (int)targets![i].Role;
                    targetsBuf[i].ExpectedLength = (ulong)targets[i].ExpectedByteLength;
                    if (string.IsNullOrWhiteSpace(targets[i].ExpectedSha256) || targets[i].ExpectedSha256.Length != 64)
                    {
                        throw new ArgumentException($"Target {targets[i].Role} must have a valid 64-character SHA-256.");
                    }
                    byte[] hashBytes = Convert.FromHexString(targets[i].ExpectedSha256);
                    if (hashBytes.Length != 32)
                    {
                        throw new ArgumentException($"Target {targets[i].Role} SHA-256 does not decode to 32 bytes.");
                    }
                    fixed (byte* pSha = targetsBuf[i].ExpectedSha256)
                    {
                        Marshal.Copy(hashBytes, 0, (nint)pSha, 32);
                    }
                    targetsBuf[i].HasExpectedSha256 = 1;
                }

                Span<NativeRemovedProtocolFact> factsBuf = stackalloc NativeRemovedProtocolFact[256];
                fixed (NativeCleanupAction* pActions = actionsBuf)
                fixed (NativeCleanupArtifactBinding* pTargets = targetsBuf)
                fixed (NativeRemovedProtocolFact* pFacts = factsBuf)
                {
                    for (int i = 0; i < factsBuf.Length; i++)
                    {
                        pFacts[i].StructSize = (uint)sizeof(NativeRemovedProtocolFact);
                    }

                    NativeResult res = NativeMethods.CleanSourceProtocolWithPlan(
                        ctx.Handle,
                        in nativeFacts,
                        pActions,
                        (nuint)actionCount,
                        pTargets,
                        (nuint)targetCount,
                        inputImagePath,
                        inputVideoPath,
                        outputImagePath,
                        outputVideoPath,
                        pFacts,
                        (nuint)factsBuf.Length,
                        out _);

                    if (res != NativeResult.Ok)
                    {
                        ctx.ThrowIfFailed(res);
                    }

                    return (IReadOnlyList<RemovedProtocolFact>)[];
                }
            }
        }, cancellationToken);
    }

    private static unsafe void WriteFixedUtf8String(byte* ptr, int maxLen, string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            ptr[0] = 0;
            return;
        }
        int written = Encoding.UTF8.GetBytes(value, new Span<byte>(ptr, maxLen - 1));
        ptr[written] = 0;
    }
}
