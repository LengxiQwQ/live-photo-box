using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using System.Threading;
using System;
using LivePhotoBox.Core.Tests.Support;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Inspection;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using Xunit.Abstractions;
using Xunit;

namespace LivePhotoBox.Core.Tests;

// ==================== Merged from NativeRuntimeTests.cs ====================

public sealed class NativeRuntimeTests
{
    private readonly ITestOutputHelper _output;
    public NativeRuntimeTests(ITestOutputHelper output) => _output = output;
    [Fact]
    public void Probe_LoadsMatchingNativeRuntime()
    {
        NativeRuntimeInfo info = NativeRuntime.Probe();

        Assert.True(info.IsAvailable, info.Diagnostic);
        Assert.Equal(NativeRuntime.SupportedAbiVersion, info.AbiVersion);
        Assert.False(string.IsNullOrWhiteSpace(info.Version));
        Assert.NotEqual(0UL, info.Capabilities & NativeRuntime.FoundationCapability);
        Assert.NotEqual(0UL, info.Capabilities & NativeRuntime.JpegBackendCapability);
        Assert.NotEqual(0UL, info.Capabilities & NativeRuntime.HeicBackendCapability);
        Assert.NotEqual(0UL, info.Capabilities & NativeRuntime.HevcDecoderCapability);
        Assert.NotEqual(0UL, info.Capabilities & NativeRuntime.HevcEncoderCapability);
        Assert.NotEqual(0UL, info.Capabilities & NativeRuntime.HdrPixelSurfaceCapability);
        Assert.NotEqual(0UL, info.Capabilities & NativeRuntime.HeicSecondaryImageEncoderCapability);
        Assert.Equal("libjpeg-turbo 3002000", info.JpegBackendVersion);
        Assert.Equal("libheif 1.23.4", info.HeicBackendVersion);

        string managedVersion = typeof(NativeRuntime).Assembly.GetName().Version!.ToString(4);
        Assert.Equal(managedVersion, info.Version);
    }

    [Fact]
    public async Task Probe_IsStableAcrossConcurrentContexts()
    {
        Task<NativeRuntimeInfo>[] probes = Enumerable.Range(0, 32)
            .Select(_ => Task.Run(NativeRuntime.Probe))
            .ToArray();

        NativeRuntimeInfo[] results = await Task.WhenAll(probes);

        Assert.All(results, result => Assert.True(result.IsAvailable, result.Diagnostic));
        Assert.Single(results.Select(result => result.Version).Distinct());
    }

    [Fact]
    public void SupportedAbiVersion_IsTwenty()
    {
        Assert.Equal(20u, NativeRuntime.SupportedAbiVersion);
    }

    [Fact]
    public void HdrGainMapConversionV1_ManagedPodLayoutsMatchNativeContract()
    {
        Assert.Equal(696, Marshal.SizeOf<NativeHdrGainMapConversionRequestV1>());
        Assert.Equal(48, (int)Marshal.OffsetOf<NativeHdrGainMapConversionRequestV1>(nameof(NativeHdrGainMapConversionRequestV1.SourceRange)));
        Assert.Equal(88, (int)Marshal.OffsetOf<NativeHdrGainMapConversionRequestV1>(nameof(NativeHdrGainMapConversionRequestV1.SourceSha256)));
        Assert.Equal(184, (int)Marshal.OffsetOf<NativeHdrGainMapConversionRequestV1>(nameof(NativeHdrGainMapConversionRequestV1.StableIdentity)));
        Assert.Equal(632, (int)Marshal.OffsetOf<NativeHdrGainMapConversionRequestV1>(nameof(NativeHdrGainMapConversionRequestV1.Relationship)));
        Assert.Equal(1288, Marshal.SizeOf<NativeHdrGainMapConversionResultV1>());
        Assert.Equal(40, (int)Marshal.OffsetOf<NativeHdrGainMapConversionResultV1>(nameof(NativeHdrGainMapConversionResultV1.GainMapRange)));
        Assert.Equal(56, (int)Marshal.OffsetOf<NativeHdrGainMapConversionResultV1>(nameof(NativeHdrGainMapConversionResultV1.OutputSha256)));
        Assert.Equal(120, (int)Marshal.OffsetOf<NativeHdrGainMapConversionResultV1>(nameof(NativeHdrGainMapConversionResultV1.HdrCapacityMin)));
        Assert.Equal(136, (int)Marshal.OffsetOf<NativeHdrGainMapConversionResultV1>(nameof(NativeHdrGainMapConversionResultV1.GainMapMin)));
        Assert.Equal(232, (int)Marshal.OffsetOf<NativeHdrGainMapConversionResultV1>(nameof(NativeHdrGainMapConversionResultV1.OffsetHdr)));
        Assert.Equal(256, (int)Marshal.OffsetOf<NativeHdrGainMapConversionResultV1>(nameof(NativeHdrGainMapConversionResultV1.TransactionToken)));
        Assert.Equal(264, (int)Marshal.OffsetOf<NativeHdrGainMapConversionResultV1>(nameof(NativeHdrGainMapConversionResultV1.StagingPath)));
    }

    [Fact]
    public void Probe_ReportsTruthfulCapabilityIdentity()
    {
        WindowsH264CapabilityOracle.VerifySidecar();
        var osH264State = WindowsH264CapabilityOracle.Probe(_output.WriteLine);
        NativeRuntimeInfo info = NativeRuntime.Probe();
        Assert.True(info.IsAvailable, info.Diagnostic);
        Assert.Equal(6, info.CapabilityIdentities.Count);
        Assert.Equal(6, info.CapabilityIdentities.Select(item => item.Operation).Distinct().Count());
        foreach (var expected in new[]
        {
            (NativeRuntimeOperationClass.JpegCodec, NativeRuntimeBackend.LibJpegTurbo, NativeRuntimeCodec.Jpeg),
            (NativeRuntimeOperationClass.HeicCodec, NativeRuntimeBackend.LibHeif, NativeRuntimeCodec.HeicHevc),
            (NativeRuntimeOperationClass.VideoRemux, NativeRuntimeBackend.ProjectIsoBmff, NativeRuntimeCodec.Unknown),
            (NativeRuntimeOperationClass.VideoTranscodeSdrH264, NativeRuntimeBackend.Unknown, NativeRuntimeCodec.H264),
            (NativeRuntimeOperationClass.VideoTranscodeSdrHevc, NativeRuntimeBackend.MinimalLibav, NativeRuntimeCodec.Hevc),
            (NativeRuntimeOperationClass.VideoTranscodeHdr10Bit, NativeRuntimeBackend.MinimalLibav, NativeRuntimeCodec.Unknown)
        })
        {
            var identity = Assert.Single(info.CapabilityIdentities, item => item.Operation == expected.Item1);
            if (expected.Item1 == NativeRuntimeOperationClass.VideoTranscodeSdrH264)
            {
                Assert.Equal(osH264State != WindowsH264CapabilityOracle.DeploymentState.ProbeFailure, identity.IsAvailable);
                if (osH264State == WindowsH264CapabilityOracle.DeploymentState.Available)
                {
                    Assert.Contains("Both route owners available", identity.FallbackReason, StringComparison.Ordinal);
                }
                else if (osH264State is WindowsH264CapabilityOracle.DeploymentState.ComponentMissing or
                    WindowsH264CapabilityOracle.DeploymentState.EncoderAbsent)
                {
                    Assert.Contains("controlled x264 route available", identity.FallbackReason, StringComparison.Ordinal);
                }
                else
                {
                    Assert.Contains("MFProbeFailure", identity.FallbackReason, StringComparison.Ordinal);
                }
            }
            else
            {
                Assert.True(identity.IsAvailable, identity.FallbackReason);
            }
            Assert.Equal(expected.Item2, identity.Backend);
            Assert.Equal(expected.Item3, identity.Codec);
            Assert.False(identity.FallbackOccurred);
            Assert.False(string.IsNullOrWhiteSpace(identity.BackendVersion));
            if (identity.Backend == NativeRuntimeBackend.WindowsMediaFoundation)
            {
                Assert.Equal((int)VideoHardwareMode.SoftwareForced, identity.HardwareMode);
                Assert.Contains("encoder activated", identity.FallbackReason, StringComparison.Ordinal);
            }
        }

        NativeRuntimeCapabilityIdentity jpeg = Assert.Single(info.CapabilityIdentities,
            item => item.Operation == NativeRuntimeOperationClass.JpegCodec);
        Assert.True(jpeg.IsAvailable);
        Assert.Equal(NativeRuntimeBackend.LibJpegTurbo, jpeg.Backend);
        Assert.StartsWith("libjpeg-turbo ", jpeg.BackendVersion);
        Assert.False(jpeg.FallbackOccurred);

        NativeRuntimeCapabilityIdentity hdr = Assert.Single(info.CapabilityIdentities,
            item => item.Operation == NativeRuntimeOperationClass.VideoTranscodeHdr10Bit);
        Assert.True(hdr.IsAvailable);
        Assert.Equal(NativeRuntimeBackend.MinimalLibav, hdr.Backend);
        Assert.Equal(NativeRuntimeCodec.Unknown, hdr.Codec);
        Assert.Equal((int)VideoHardwareMode.SoftwareForced, hdr.HardwareMode);
        Assert.False(hdr.FallbackOccurred);
        Assert.Equal("FFmpeg 9.0.1 (minimal static sidecar)", hdr.BackendVersion);
        Assert.Equal("The exact versioned video sidecar was loaded and validated.", hdr.FallbackReason);
    }

    [Fact]
    public unsafe void SourceFacts_AuxiliaryCapacityDoesNotTruncate()
    {
        var native = new NativeSourceMediaFacts
        {
            StructSize = (uint)sizeof(NativeSourceMediaFacts),
            AuxiliaryCount = 9
        };

        SourceInspectionException error = Assert.Throws<SourceInspectionException>(() =>
            NativeMediaService.MapFromNativeFacts(native));
        Assert.Equal(SourceInspectionFailureCategory.Unsupported, error.Category);
        Assert.Equal(SourceInspectionStage.Container, error.Stage);
        Assert.Equal(NativeRuntime.FoundationCapability, error.Capability);
    }

    [Theory]
    [InlineData(1u)]
    [InlineData(0u)]
    [InlineData(3u)]
    [InlineData(4u)]
    [InlineData(999u)]
    public unsafe void CreateContext_MismatchedAbiVersion_FailsClosed(uint wrongAbi)
    {
        var options = new NativeContextOptions
        {
            StructSize = (uint)sizeof(NativeContextOptions),
            AbiVersion = wrongAbi
        };

        NativeResult res = NativeMethods.CreateContext((nint)(&options), out nint handle);
        Assert.Equal(NativeResult.AbiMismatch, res);
        Assert.Equal(nint.Zero, handle);
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(10u)]
    public unsafe void CreateContext_InvalidStructSize_FailsClosed(uint invalidSize)
    {
        var options = new NativeContextOptions
        {
            StructSize = invalidSize,
            AbiVersion = NativeRuntime.SupportedAbiVersion
        };

        NativeResult res = NativeMethods.CreateContext((nint)(&options), out nint handle);
        Assert.Equal(NativeResult.InvalidArgument, res);
        Assert.Equal(nint.Zero, handle);
    }

    [Fact]
    public unsafe void NativeStructs_LayoutAgreement_MatchesNativeDefinition()
    {
        Assert.Equal(252, sizeof(NativeRuntimeCapabilityIdentityData));
        Assert.Equal(28, (int)Marshal.OffsetOf<NativeRuntimeCapabilityIdentityData>(nameof(NativeRuntimeCapabilityIdentityData.BackendVersion)));
        Assert.Equal(124, (int)Marshal.OffsetOf<NativeRuntimeCapabilityIdentityData>(nameof(NativeRuntimeCapabilityIdentityData.FallbackReason)));
        Assert.Equal(16, sizeof(NativeMediaRange));
        Assert.Equal(40, sizeof(NativeImageItemFacts));
        Assert.Equal(80, sizeof(NativeVideoItemFacts));
        Assert.Equal(72, (int)Marshal.OffsetOf<NativeVideoItemFacts>("SourceIndex"));
        Assert.Equal(844, Marshal.SizeOf<NativePreservationObservation>());
        Assert.Equal(32, Marshal.SizeOf<NativeImageOrientationObservationV1>());
        Assert.Equal(4, (int)Marshal.OffsetOf<NativeImageOrientationObservationV1>(nameof(NativeImageOrientationObservationV1.ApiVersion)));
        Assert.Equal(8, (int)Marshal.OffsetOf<NativeImageOrientationObservationV1>(nameof(NativeImageOrientationObservationV1.Status)));
        Assert.Equal(12, (int)Marshal.OffsetOf<NativeImageOrientationObservationV1>(nameof(NativeImageOrientationObservationV1.ClockwiseRotationDegrees)));
        Assert.Equal(16, (int)Marshal.OffsetOf<NativeImageOrientationObservationV1>(nameof(NativeImageOrientationObservationV1.Reflection)));
        Assert.Equal(20, (int)Marshal.OffsetOf<NativeImageOrientationObservationV1>(nameof(NativeImageOrientationObservationV1.RotationEvidence)));
        Assert.Equal(24, (int)Marshal.OffsetOf<NativeImageOrientationObservationV1>(nameof(NativeImageOrientationObservationV1.ReflectionEvidence)));
        Assert.Equal(28, (int)Marshal.OffsetOf<NativeImageOrientationObservationV1>(nameof(NativeImageOrientationObservationV1.Reserved0)));

        Assert.Equal(112, sizeof(NativeGainMapItemFacts));
        Assert.Equal(32, (int)Marshal.OffsetOf<NativeGainMapItemFacts>("FileRange"));
        Assert.Equal(48, (int)Marshal.OffsetOf<NativeGainMapItemFacts>("Relationship"));
        Assert.Equal(2208, sizeof(NativeAuxiliaryItemFacts));
        Assert.Equal(104, (int)Marshal.OffsetOf<NativeAuxiliaryItemFacts>("Codec"));
        Assert.Equal(112, (int)Marshal.OffsetOf<NativeAuxiliaryItemFacts>("Sha256"));
        Assert.Equal(400, (int)Marshal.OffsetOf<NativeAuxiliaryItemFacts>("ItemType"));
        Assert.Equal(408, (int)Marshal.OffsetOf<NativeAuxiliaryItemFacts>("GraphFlags"));
        Assert.Equal(412, (int)Marshal.OffsetOf<NativeAuxiliaryItemFacts>("DependencyCount"));
        Assert.Equal(464, sizeof(NativePreservationCarrierFacts));
        Assert.Equal(32, sizeof(NativeTimingFacts));

        Assert.Equal(21872, sizeof(NativeSourceMediaFacts));
        Assert.Equal(128, (int)Marshal.OffsetOf<NativeSourceMediaFacts>("GainMap"));
        Assert.Equal(240, (int)Marshal.OffsetOf<NativeSourceMediaFacts>("Timing"));
        Assert.Equal(416, (int)Marshal.OffsetOf<NativeSourceMediaFacts>("PrimarySha256"));
        Assert.Equal(448, (int)Marshal.OffsetOf<NativeSourceMediaFacts>("SecondarySha256"));
        Assert.Equal(480, (int)Marshal.OffsetOf<NativeSourceMediaFacts>("HasSecondarySource"));
        Assert.Equal(484, (int)Marshal.OffsetOf<NativeSourceMediaFacts>("AuxiliaryCount"));
        Assert.Equal(18152, (int)Marshal.OffsetOf<NativeSourceMediaFacts>("PreservationCarrierCount"));

        Assert.Equal(348, sizeof(NativeConfirmedResidue));
        Assert.Equal(336, (int)Marshal.OffsetOf<NativeConfirmedResidue>("CoordinateSpace"));

        Assert.Equal(348, sizeof(NativeCleanupAction));
        Assert.Equal(336, (int)Marshal.OffsetOf<NativeCleanupAction>("CoordinateSpace"));
        Assert.Equal(340, (int)Marshal.OffsetOf<NativeCleanupAction>("RemovalMode"));
        Assert.Equal(344, (int)Marshal.OffsetOf<NativeCleanupAction>("IsMandatory"));
        Assert.Equal(56, sizeof(NativeCleanupArtifactBinding));
        Assert.Equal(524, sizeof(NativeRemovedProtocolFact));

        Assert.Equal(36, sizeof(NativeHeicImageInfo));
        Assert.Equal(24, (int)Marshal.OffsetOf<NativeHeicImageInfo>(nameof(NativeHeicImageInfo.NclxPrimaries)));
        Assert.Equal(30, (int)Marshal.OffsetOf<NativeHeicImageInfo>(nameof(NativeHeicImageInfo.HasAlpha)));
        Assert.Equal(40, sizeof(NativeHeicPrimaryDecodeInfo));
        Assert.Equal(28, (int)Marshal.OffsetOf<NativeHeicPrimaryDecodeInfo>(nameof(NativeHeicPrimaryDecodeInfo.NclxPrimaries)));
        Assert.Equal(34, (int)Marshal.OffsetOf<NativeHeicPrimaryDecodeInfo>(nameof(NativeHeicPrimaryDecodeInfo.HasAlpha)));
        Assert.Equal(168, sizeof(NativeHeicAuxiliaryInfo));
        Assert.Equal(28, (int)Marshal.OffsetOf<NativeHeicAuxiliaryInfo>(nameof(NativeHeicAuxiliaryInfo.NclxPrimaries)));
        Assert.Equal(38, (int)Marshal.OffsetOf<NativeHeicAuxiliaryInfo>(nameof(NativeHeicAuxiliaryInfo.AuxiliaryType)));
        Assert.Equal(28, sizeof(NativeHeicEncodedImagesInfo));
        Assert.Equal(8, (int)Marshal.OffsetOf<NativeHeicEncodedImagesInfo>(nameof(NativeHeicEncodedImagesInfo.SecondaryItemId)));
        Assert.Equal(20, (int)Marshal.OffsetOf<NativeHeicEncodedImagesInfo>(nameof(NativeHeicEncodedImagesInfo.SecondaryWidth)));
    }

    [Fact]
    public unsafe void Sha256_StandardVectors_MatchDotNetImplementation()
    {
        Span<byte> outHash = stackalloc byte[32];

        // 1. Empty string
        fixed (byte* pHash = outHash)
        {
            NativeResult res = TestNativeHarness.Sha256Buffer(null, 0, pHash);
            Assert.Equal(NativeResult.Ok, res);
            byte[] expected = System.Security.Cryptography.SHA256.HashData([]);
            Assert.True(outHash.SequenceEqual(expected));
        }

        // 2. "abc"
        byte[] abcBytes = "abc"u8.ToArray();
        fixed (byte* pData = abcBytes, pHash = outHash)
        {
            NativeResult res = TestNativeHarness.Sha256Buffer(pData, (nuint)abcBytes.Length, pHash);
            Assert.Equal(NativeResult.Ok, res);
            byte[] expected = System.Security.Cryptography.SHA256.HashData(abcBytes);
            Assert.True(outHash.SequenceEqual(expected));
        }

        // 3. Multi-block payload
        byte[] multiBlock = new byte[1000];
        Array.Fill(multiBlock, (byte)'a');
        fixed (byte* pData = multiBlock, pHash = outHash)
        {
            NativeResult res = TestNativeHarness.Sha256Buffer(pData, (nuint)multiBlock.Length, pHash);
            Assert.Equal(NativeResult.Ok, res);
            byte[] expected = System.Security.Cryptography.SHA256.HashData(multiBlock);
            Assert.True(outHash.SequenceEqual(expected));
        }
    }

    [Fact]
    public unsafe void Sha256File_StreamingOverNon64kAlignedFile_MatchesDotNet()
    {
        string tempFile = Path.Combine(Path.GetTempPath(), "lpb_sha_test_" + Guid.NewGuid().ToString("N"));
        try
        {
            byte[] data = new byte[100_000];
            new Random(42).NextBytes(data);
            File.WriteAllBytes(tempFile, data);

            byte[] expectedHash = System.Security.Cryptography.SHA256.HashData(data);

            Span<byte> outHash = stackalloc byte[32];
            using var fs = new FileStream(tempFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            long initialPos = fs.Position;
            fixed (byte* pHash = outHash)
            {
                NativeResult res = TestNativeHarness.Sha256File(fs.SafeFileHandle.DangerousGetHandle(), pHash);
                Assert.Equal(NativeResult.Ok, res);
            }
            Assert.True(outHash.SequenceEqual(expectedHash));
            Assert.Equal(initialPos, fs.Position);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public unsafe void Sha256File_ReadFailure_ReturnsIoErrorAndPreservesWin32Error()
    {
        string tempFile = Path.Combine(Path.GetTempPath(), "lpb_sha_fail_" + Guid.NewGuid().ToString("N"));
        try
        {
            File.WriteAllBytes(tempFile, new byte[1024]);
            using var fs = new FileStream(tempFile, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            Span<byte> outHash = stackalloc byte[32];
            fixed (byte* pHash = outHash)
            {
                NativeResult res = TestNativeHarness.Sha256File(fs.SafeFileHandle.DangerousGetHandle(), pHash);
                Assert.NotEqual(NativeResult.Ok, res);
                int win32Err = Marshal.GetLastPInvokeError();
                Assert.True(win32Err != 0, $"Expected non-zero Win32 error, got {win32Err}");
            }
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }
}

// ==================== Merged from ProcessingBackendSettingsTests.cs ====================

public sealed class ProcessingBackendSettingsTests
{
    private static readonly SemaphoreSlim SettingsTestLock = new(1, 1);

    [Theory]
    [InlineData("{\"schemaVersion\":1,\"mode\":\"legacy\"}")]
    [InlineData("{\"schemaVersion\":2,\"mode\":\"legacy\",\"protocols\":{\"vivo-legacy\":\"native\"}}")]
    [InlineData("{\"schemaVersion\":3,\"revision\":42,\"mode\":\"legacy\"}")]
    public async Task ReadSettings_IgnoresOldLegacyModeSafely(string json)
    {
        await SettingsTestLock.WaitAsync();
        string directory = Path.Combine(Path.GetTempPath(), "lpb-settings-" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(directory, "settings.json");
        string? previous = Environment.GetEnvironmentVariable("LIVEPHOTOBOX_BACKEND_SETTINGS_PATH");
        try
        {
            Directory.CreateDirectory(directory);
            Environment.SetEnvironmentVariable("LIVEPHOTOBOX_BACKEND_SETTINGS_PATH", path);
            await File.WriteAllTextAsync(path, json);

            ProcessingBackendSettings loaded = ProcessingBackendSettingsService.Load();
            Assert.NotNull(loaded);
            if (json.Contains("\"revision\":42"))
                Assert.Equal(42, loaded.Revision);
            else
                Assert.Equal(0, loaded.Revision);
        }
        finally
        {
            Environment.SetEnvironmentVariable("LIVEPHOTOBOX_BACKEND_SETTINGS_PATH", previous);
            TryDeleteDirectory(directory);
            SettingsTestLock.Release();
        }
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{\"schemaVersion\":3,\"revision\":\"not-a-number\"}")]
    [InlineData("not valid json at all")]
    public async Task MalformedSettings_FallBackToDefaultsSafely(string json)
    {
        await SettingsTestLock.WaitAsync();
        string directory = Path.Combine(Path.GetTempPath(), "lpb-settings-" + Guid.NewGuid().ToString("N"));
        string? previous = Environment.GetEnvironmentVariable("LIVEPHOTOBOX_BACKEND_SETTINGS_PATH");
        try
        {
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, "settings.json");
            Environment.SetEnvironmentVariable("LIVEPHOTOBOX_BACKEND_SETTINGS_PATH", path);
            await File.WriteAllTextAsync(path, json);

            ProcessingBackendSettings loaded = ProcessingBackendSettingsService.Load();
            Assert.NotNull(loaded);
            Assert.Equal(0, loaded.Revision);
        }
        finally
        {
            Environment.SetEnvironmentVariable("LIVEPHOTOBOX_BACKEND_SETTINGS_PATH", previous);
            TryDeleteDirectory(directory);
            SettingsTestLock.Release();
        }
    }

    [Fact]
    public async Task Save_IncrementsRevisionAndPersists()
    {
        await SettingsTestLock.WaitAsync();
        string directory = Path.Combine(Path.GetTempPath(), "lpb-settings-" + Guid.NewGuid().ToString("N"));
        string? previous = Environment.GetEnvironmentVariable("LIVEPHOTOBOX_BACKEND_SETTINGS_PATH");
        try
        {
            string path = Path.Combine(directory, "settings.json");
            Environment.SetEnvironmentVariable("LIVEPHOTOBOX_BACKEND_SETTINGS_PATH", path);

            var settings = new ProcessingBackendSettings { Revision = 5 };
            ProcessingBackendSettingsService.Save(settings);

            ProcessingBackendSettings reloaded = ProcessingBackendSettingsService.Load();
            Assert.True(reloaded.Revision > 5);

            using JsonDocument persisted = JsonDocument.Parse(File.ReadAllText(path));
            Assert.Equal(3, persisted.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.False(persisted.RootElement.TryGetProperty("mode", out _));
        }
        finally
        {
            Environment.SetEnvironmentVariable("LIVEPHOTOBOX_BACKEND_SETTINGS_PATH", previous);
            TryDeleteDirectory(directory);
            SettingsTestLock.Release();
        }
    }

    [Fact]
    public async Task SettingsService_FiresChangedEventOnSaveAndReset()
    {
        await SettingsTestLock.WaitAsync();
        string directory = Path.Combine(Path.GetTempPath(), "lpb-settings-" + Guid.NewGuid().ToString("N"));
        string? previous = Environment.GetEnvironmentVariable("LIVEPHOTOBOX_BACKEND_SETTINGS_PATH");
        try
        {
            Environment.SetEnvironmentVariable("LIVEPHOTOBOX_BACKEND_SETTINGS_PATH", Path.Combine(directory, "settings.json"));
            int changedCount = 0;
            EventHandler handler = (_, _) => changedCount++;
            ProcessingBackendSettingsService.Changed += handler;
            try
            {
                ProcessingBackendSettingsService.Save(new ProcessingBackendSettings());
                Assert.Equal(1, changedCount);

                ProcessingBackendSettingsService.Reset();
                Assert.Equal(2, changedCount);
            }
            finally
            {
                ProcessingBackendSettingsService.Changed -= handler;
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("LIVEPHOTOBOX_BACKEND_SETTINGS_PATH", previous);
            TryDeleteDirectory(directory);
            SettingsTestLock.Release();
        }
    }

    [Fact]
    public async Task Router_RunAsync_ExecutesInSessionAndCleansUpContext()
    {
        await SettingsTestLock.WaitAsync();
        string directory = Path.Combine(Path.GetTempPath(), "lpb-settings-" + Guid.NewGuid().ToString("N"));
        string? previous = Environment.GetEnvironmentVariable("LIVEPHOTOBOX_BACKEND_SETTINGS_PATH");
        try
        {
            Environment.SetEnvironmentVariable("LIVEPHOTOBOX_BACKEND_SETTINGS_PATH", Path.Combine(directory, "settings.json"));
            ProcessingBackendSettingsService.Reset();

            int calls = 0;
            string result = await ProcessingPipelineRouter.RunAsync("convert", async () =>
            {
                Assert.NotNull(ProcessingPipelineRouter.Current);
                Assert.Equal("convert", ProcessingPipelineRouter.Current.Operation);
                calls++;
                await Task.Yield();
                return "native-ok";
            });

            Assert.Equal("native-ok", result);
            Assert.Equal(1, calls);
            Assert.Null(ProcessingPipelineRouter.Current);
        }
        finally
        {
            Environment.SetEnvironmentVariable("LIVEPHOTOBOX_BACKEND_SETTINGS_PATH", previous);
            TryDeleteDirectory(directory);
            SettingsTestLock.Release();
        }
    }

    [Fact]
    public async Task Router_NestedOperationCleansUpContextOnException()
    {
        await SettingsTestLock.WaitAsync();
        string directory = Path.Combine(Path.GetTempPath(), "lpb-settings-" + Guid.NewGuid().ToString("N"));
        string? previous = Environment.GetEnvironmentVariable("LIVEPHOTOBOX_BACKEND_SETTINGS_PATH");
        try
        {
            Environment.SetEnvironmentVariable("LIVEPHOTOBOX_BACKEND_SETTINGS_PATH", Path.Combine(directory, "settings.json"));

            await ProcessingPipelineRouter.RunAsync("merge", async () =>
            {
                Assert.Equal("merge", ProcessingPipelineRouter.Current?.Operation);

                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    ProcessingPipelineRouter.RunAsync("split", () => throw new InvalidOperationException("test failure")));

                Assert.Equal("merge", ProcessingPipelineRouter.Current?.Operation);
            });

            Assert.Null(ProcessingPipelineRouter.Current);
        }
        finally
        {
            Environment.SetEnvironmentVariable("LIVEPHOTOBOX_BACKEND_SETTINGS_PATH", previous);
            TryDeleteDirectory(directory);
            SettingsTestLock.Release();
        }
    }

    [Theory]
    [InlineData("merge")]
    [InlineData("split")]
    [InlineData("cover")]
    [InlineData("repair")]
    public async Task RebuiltPublicServiceBoundaries_FailFastBeforeOutputHandling(string operation)
    {
        await SettingsTestLock.WaitAsync();
        string directory = Path.Combine(Path.GetTempPath(), "lpb-settings-" + Guid.NewGuid().ToString("N"));
        string? previous = Environment.GetEnvironmentVariable("LIVEPHOTOBOX_BACKEND_SETTINGS_PATH");
        try
        {
            Environment.SetEnvironmentVariable("LIVEPHOTOBOX_BACKEND_SETTINGS_PATH", Path.Combine(directory, "settings.json"));
            ProcessingBackendSettingsService.Reset();
            string outputDirectory = Path.Combine(directory, "output");
            string missingImage = Path.Combine(directory, "missing.jpg");
            string missingVideo = Path.Combine(directory, "missing.mp4");

            if (operation == "repair")
            {
                (bool success, string message) = await LivePhotoRepairService.RepairAsync(
                    missingImage, Path.Combine(outputDirectory, "repaired.jpg"), new RepairAnalysisResult(), CancellationToken.None);
                Assert.False(success);
                Assert.False(string.IsNullOrWhiteSpace(message));
            }
            else
            {
                Exception? exception = await Record.ExceptionAsync(() => operation switch
                {
                    "merge" => LivePhotoMergeService.WriteLivePhotoAsync(
                        missingImage, missingVideo, Path.Combine(outputDirectory, "merged.jpg"), 2, CancellationToken.None),
                    "split" => LivePhotoSplitService.SplitAsync(
                        missingImage, outputDirectory, 0, 0, CancellationToken.None),
                    "cover" => CoverChangeService.ChangeCoverAsync(new CoverChangeRequest
                    {
                        ImagePath = missingImage,
                        LivePhotoType = LivePhotoType.SingleFileJpeg,
                        Protocol = LivePhotoProtocolType.GoogleV1,
                        TimestampUs = 0,
                        OutputImagePath = Path.Combine(outputDirectory, "cover.jpg")
                    }, CancellationToken.None),
                    _ => throw new ArgumentOutOfRangeException(nameof(operation), operation, null)
                });

                Assert.NotNull(exception);
                if (operation is "merge" or "cover")
                {
                    Assert.IsType<FileNotFoundException>(exception);
                }
                else if (operation == "split")
                {
                    Assert.IsType<LivePhotoBox.Media.Inspection.SourceInspectionException>(exception);
                }
                else
                {
                    var rebuilt = Assert.IsType<RebuiltPipelineNotReadyException>(exception);
                    Assert.Equal(operation, rebuilt.Operation);
                    Assert.Contains($"'{operation}' is not implemented yet in the Rebuilt Native pipeline", rebuilt.Message);
                }
            }
            Assert.False(Directory.Exists(outputDirectory));
        }
        finally
        {
            Environment.SetEnvironmentVariable("LIVEPHOTOBOX_BACKEND_SETTINGS_PATH", previous);
            TryDeleteDirectory(directory);
            SettingsTestLock.Release();
        }
    }

    [Fact]
    public void ArchitectureGuard_NoLegacyRuntimeOrRequireLegacySymbols()
    {
        Assembly coreAssembly = typeof(ProcessingBackendSettingsService).Assembly;

        // 1. Assert no ProcessingPipelineMode enum or type exists
        Type? modeType = coreAssembly.GetType("LivePhotoBox.Models.ProcessingPipelineMode");
        Assert.Null(modeType);

        // 2. Assert RebuiltPipelineBoundary has no RequireLegacy method
        Type? boundaryType = coreAssembly.GetType("LivePhotoBox.Services.RebuiltPipelineBoundary");
        if (boundaryType != null)
        {
            MethodInfo? requireLegacyMethod = boundaryType.GetMethod("RequireLegacy", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            Assert.Null(requireLegacyMethod);
        }

        // 3. Assert RebuiltPipelineNotReadyException contains no references to disabling or legacy fallback
        var ex = new RebuiltPipelineNotReadyException("test_op");
        Assert.DoesNotContain("switch", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("turn off", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("settings", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("legacy", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static void TryDeleteDirectory(string path)
    {
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
    }
}

// ==================== Merged from EncoderHelperTests.cs ====================

public sealed class EncoderHelperTests
{
    [Theory]
    [InlineData("h264_nvenc", true)]
    [InlineData("hevc_qsv", true)]
    [InlineData("h264_amf", true)]
    [InlineData("hevc_vaapi", true)]
    [InlineData("libx264", false)]
    [InlineData("libx265", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsHardwareEncoder_IdentifiesKnownHardwareEncoders(string? encoder, bool expected)
    {
        Assert.Equal(expected, EncoderHelper.IsHardwareEncoder(encoder!));
    }

    [Theory]
    [InlineData("h264_nvenc", "hevc_nvenc")]
    [InlineData("hevc_qsv", "h264_qsv")]
    [InlineData("h264_amf", "hevc_amf")]
    [InlineData("unknown_codec", null)]
    public void DeriveCrossCodecEncoder_MapsAccurately(string input, string? expected)
    {
        Assert.Equal(expected, EncoderHelper.DeriveCrossCodecEncoder(input));
    }

    [Fact]
    public void IsEncoderAvailable_RebuiltMode_ReturnsFalseForExternalFfmpeg()
    {
        Assert.False(EncoderHelper.IsEncoderAvailable("h264_nvenc"));
        Assert.False(EncoderHelper.IsEncoderAvailable("libx264"));
    }
}
