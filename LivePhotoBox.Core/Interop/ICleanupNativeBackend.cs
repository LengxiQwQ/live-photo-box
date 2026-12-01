using System;

namespace LivePhotoBox.Interop;

/// <summary>
/// Internal native dispatch contract for cleanup-plan operations.
/// Production code always uses <see cref="ProductionCleanupNativeBackend.Instance"/>;
/// test assemblies may supply an alternate backend without introducing any
/// test-harness dependency into <c>LivePhotoBox.Core.dll</c>.
/// </summary>
internal interface ICleanupNativeBackend
{
    bool SupportsCompoundHandoff { get; }

    NativeResult ClaimCleanupPlan(nint context, nint plan, ulong generation);

    NativeResult FinishCleanupPlan(nint context, nint plan, ulong generation);

    NativeResult ReleaseCleanupPlan(nint context, nint plan);

    NativeResult GetLastError(nint context, nint utf8Buffer, nuint bufferSize, out nuint requiredSize);

    unsafe NativeResult CleanSourceProtocolWithCleanupPlan(
        nint context,
        nint plan,
        ulong generation,
        string inputImagePath,
        string? inputVideoPath,
        string? cleanupSourcePath,
        string outputImagePath,
        string? outputVideoPath,
        NativeRemovedProtocolFact* outFacts,
        nuint factsCapacity,
        out nuint outFactsCount);

    nuint CleanGetStagedOutputs(nint context, nint records, nuint capacity);
}

internal sealed class ProductionCleanupNativeBackend : ICleanupNativeBackend
{
    internal static readonly ProductionCleanupNativeBackend Instance = new();

    private ProductionCleanupNativeBackend()
    {
    }

    public bool SupportsCompoundHandoff => true;

    public NativeResult ClaimCleanupPlan(nint context, nint plan, ulong generation) =>
        NativeMethods.ClaimCleanupPlan(context, plan, generation);

    public NativeResult FinishCleanupPlan(nint context, nint plan, ulong generation) =>
        NativeMethods.FinishCleanupPlan(context, plan, generation);

    public NativeResult ReleaseCleanupPlan(nint context, nint plan) =>
        NativeMethods.ReleaseCleanupPlan(context, plan);

    public NativeResult GetLastError(nint context, nint utf8Buffer, nuint bufferSize, out nuint requiredSize) =>
        NativeMethods.GetLastError(context, utf8Buffer, bufferSize, out requiredSize);

    public unsafe NativeResult CleanSourceProtocolWithCleanupPlan(
        nint context,
        nint plan,
        ulong generation,
        string inputImagePath,
        string? inputVideoPath,
        string? cleanupSourcePath,
        string outputImagePath,
        string? outputVideoPath,
        NativeRemovedProtocolFact* outFacts,
        nuint factsCapacity,
        out nuint outFactsCount) =>
        NativeMethods.CleanSourceProtocolWithCleanupPlan(
            context,
            plan,
            generation,
            inputImagePath,
            inputVideoPath,
            cleanupSourcePath,
            outputImagePath,
            outputVideoPath,
            outFacts,
            factsCapacity,
            out outFactsCount);

    public nuint CleanGetStagedOutputs(nint context, nint records, nuint capacity) =>
        NativeMethods.CleanGetStagedOutputs(context, records, capacity);
}
