using LivePhotoBox.Interop;

namespace LivePhotoBox.Core.Tests.Support;

/// <summary>
/// Test-only <see cref="ICleanupNativeBackend"/> bound to
/// <c>LivePhotoBox.Native.TestHarness.dll</c>.
/// </summary>
internal sealed class TestHarnessCleanupNativeBackend : ICleanupNativeBackend
{
    internal static readonly TestHarnessCleanupNativeBackend Instance = new();

    private TestHarnessCleanupNativeBackend()
    {
    }

    public bool SupportsCompoundHandoff => false;

    public NativeResult ClaimCleanupPlan(nint context, nint plan, ulong generation) =>
        TestHarnessNativeMethods.ClaimCleanupPlan(context, plan, generation);

    public NativeResult FinishCleanupPlan(nint context, nint plan, ulong generation) =>
        TestHarnessNativeMethods.FinishCleanupPlan(context, plan, generation);

    public NativeResult ReleaseCleanupPlan(nint context, nint plan) =>
        TestHarnessNativeMethods.ReleaseCleanupPlan(context, plan);

    public NativeResult GetLastError(nint context, nint utf8Buffer, nuint bufferSize, out nuint requiredSize) =>
        TestHarnessNativeMethods.GetLastError(context, utf8Buffer, bufferSize, out requiredSize);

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
        TestHarnessNativeMethods.CleanSourceProtocolWithCleanupPlan(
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
        TestHarnessNativeMethods.CleanGetStagedOutputs(context, records, capacity);
}
