using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media;
using Avalonia.Platform;
using LivePhotoBox.Core.Tests.Media;
using LivePhotoBox.Core.Tests.Support;
using LivePhotoBox.Helpers;
using LivePhotoBox.Interop;
using LivePhotoBox.Media;
using LivePhotoBox.Media.Image;
using LivePhotoBox.Media.Inspection;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Media.Video;
using LivePhotoBox.Media.Workspace;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using LivePhotoBox.ViewModels;
using Xunit;

namespace LivePhotoBox.Core.Tests.Runtime;

public sealed class InsightsProductionBugFixTests
{
    private sealed class MergeTaskStub : IMergeTaskInfo
    {
        public MergeScanOptions? SelectionScope { get; init; }
        public SelectionIntent SelectionIntent { get; init; } = SelectionIntent.UserComposition;
        public int Index { get; init; }
        public required string ImagePath { get; init; }
        public required string VideoPath { get; init; }
        public required string BaseName { get; init; }
        public ProcessStatus Status { get; set; }
        public string Details { get; set; } = string.Empty;
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task BatchIdentityMerge_PartialScanDueToBrokenUnrelatedFile_StillProcessesConfirmedPair()
    {
        using var ws = new TestFixtureWorkspace();
        string inputDir = Path.Combine(ws.RootDirectory, "in");
        string outputDir = Path.Combine(ws.RootDirectory, "out");
        Directory.CreateDirectory(inputDir);

        string image = Path.Combine(inputDir, "IMG_0001.JPG");
        string video = Path.Combine(inputDir, "IMG_0001.MOV");
        File.Copy(TestSampleResolver.ResolveSample("苹果-双文件.JPG"), image);
        File.Copy(TestSampleResolver.ResolveSample("苹果-双文件.MOV"), video);
        // Unrelated malformed JPEG causes fast candidate discovery to mark IsPartial=true.
        File.WriteAllText(Path.Combine(inputDir, "corrupt_unrelated.jpg"), "not a valid jpeg");

        var scope = new MergeScanOptions { InputDirectory = inputDir, Mode = PairingMode.Cid };
        var scan = await LivePhotoMergeScanService.ScanAsync(scope);
        Assert.Equal(ScanOperationStatus.Completed, scan.Status);
        Assert.True(scan.IsPartial);
        var pair = Assert.Single(scan.Pairs);
        Assert.Equal(SelectionIntent.AppleIdentity, pair.SelectionIntent);

        var task = new MergeTaskStub
        {
            Index = 1,
            ImagePath = pair.ImagePath,
            VideoPath = pair.VideoPath,
            BaseName = pair.BaseName,
            SelectionIntent = pair.SelectionIntent,
            SelectionScope = pair.SelectionScope
        };
        var options = new LivePhotoMergeRunOptions
        {
            InputDirectory = inputDir,
            OutputDirectory = outputDir,
            OutputProfile = OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4)
        };

        var outcomes = new ConcurrentBag<ProductOperationOutcome>();
        using var pause = new ManualResetEventSlim(true);
        await LivePhotoMergeRunnerService.RunWithOutcomesAsync(
            [task], options, pause, CancellationToken.None, null,
            (_, outcome, _) => outcomes.Add(outcome));

        var result = Assert.Single(outcomes);
        Assert.Equal(ProductOperationStatus.Success, result.Status);
        var output = Assert.Single(result.CommittedOutputs);
        Assert.True(File.Exists(output.Path));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task BatchIdentityMerge_DuplicateIdentityConflictIntroducedBeforeRun_FailsClosed()
    {
        using var ws = new TestFixtureWorkspace();
        string inputDir = Path.Combine(ws.RootDirectory, "in");
        string outputDir = Path.Combine(ws.RootDirectory, "out");
        Directory.CreateDirectory(inputDir);

        string image = Path.Combine(inputDir, "IMG_0001.JPG");
        string video = Path.Combine(inputDir, "IMG_0001.MOV");
        File.Copy(TestSampleResolver.ResolveSample("苹果-双文件.JPG"), image);
        File.Copy(TestSampleResolver.ResolveSample("苹果-双文件.MOV"), video);

        var scope = new MergeScanOptions { InputDirectory = inputDir, Mode = PairingMode.Cid };
        var scan = await LivePhotoMergeScanService.ScanAsync(scope);
        var pair = Assert.Single(scan.Pairs);

        // Introduce a duplicate companion with the same ContentIdentifier before RunWithOutcomesAsync.
        File.Copy(video, Path.Combine(inputDir, "IMG_0001_duplicate.MOV"));

        var task = new MergeTaskStub
        {
            Index = 1,
            ImagePath = pair.ImagePath,
            VideoPath = pair.VideoPath,
            BaseName = pair.BaseName,
            SelectionIntent = pair.SelectionIntent,
            SelectionScope = pair.SelectionScope
        };
        var options = new LivePhotoMergeRunOptions
        {
            InputDirectory = inputDir,
            OutputDirectory = outputDir,
            OutputProfile = OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4)
        };

        var outcomes = new ConcurrentBag<ProductOperationOutcome>();
        using var pause = new ManualResetEventSlim(true);
        await LivePhotoMergeRunnerService.RunWithOutcomesAsync(
            [task], options, pause, CancellationToken.None, null,
            (_, outcome, _) => outcomes.Add(outcome));

        var result = Assert.Single(outcomes);
        Assert.Equal(ProductOperationStatus.Failed, result.Status);
        Assert.Equal("SelectionUnconfirmed", result.Diagnostic?.InsightsFault?.NativeCode);
        Assert.Empty(result.CommittedOutputs);
    }

    [Theory]
    [Trait("Category", "RealSamples")]
    [InlineData(TargetProtocol.AppleLivePhoto, OutputMediaFormat.JpegMov, ".MOV")]
    [InlineData(TargetProtocol.VivoLegacyDualFile, OutputMediaFormat.JpegMp4, ".MP4")]
    public async Task DualFileMerge_OccupiedCompanionVideo_AllocatesUniqueBaseNameWithoutOverwriting(
        TargetProtocol targetProtocol,
        OutputMediaFormat format,
        string companionExtension)
    {
        using var ws = new TestFixtureWorkspace();
        string outputDir = Path.Combine(ws.RootDirectory, "out");
        Directory.CreateDirectory(outputDir);

        // Occupy ONLY the companion video path; primary chosen.jpg does not exist yet.
        string preexistingCompanion = Path.Combine(outputDir, "chosen" + companionExtension);
        byte[] sentinel = Encoding.UTF8.GetBytes("preexisting-companion-must-not-be-overwritten");
        await File.WriteAllBytesAsync(preexistingCompanion, sentinel);

        var options = new LivePhotoMergeRunOptions
        {
            OutputDirectory = outputDir,
            OverwriteExisting = false,
            KeyPhotoTimestampUs = 10_000_000,
            OutputProfile = OutputProfile.Create(targetProtocol, format)
        };

        string image = TestSampleResolver.ResolveSample("oppo.jpg");
        string video = TestSampleResolver.ResolveSample("vivo双文件.mp4");
        var outcome = await LivePhotoMergeRunnerService.ProcessSinglePairWithOutcomeAsync(
            image, video, "chosen", 1, options, CancellationToken.None);

        Assert.Equal(ProductOperationStatus.Success, outcome.Status);
        Assert.Equal(2, outcome.CommittedOutputs.Count);
        var primaryOut = Assert.Single(outcome.CommittedOutputs, a => a.Role == "PrimaryImage");
        var videoOut = Assert.Single(outcome.CommittedOutputs, a => a.Role == "MotionVideo");
        Assert.Contains("chosen (2)", Path.GetFileName(primaryOut.Path), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("chosen (2)", Path.GetFileName(videoOut.Path), StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(primaryOut.Path));
        Assert.True(File.Exists(videoOut.Path));
        Assert.Equal(sentinel, await File.ReadAllBytesAsync(preexistingCompanion));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task DualFileMerge_OverwriteExistingRefusesOverwritingSourceCompanion()
    {
        using var ws = new TestFixtureWorkspace();
        string image = Path.Combine(ws.RootDirectory, "same.HEIC");
        string video = Path.Combine(ws.RootDirectory, "same.MOV");
        File.Copy(TestSampleResolver.ResolveSample("苹果双文件.HEIC"), image);
        File.Copy(TestSampleResolver.ResolveSample("苹果-双文件.MOV"), video);
        byte[] originalVideoBytes = await File.ReadAllBytesAsync(video);

        // Primary output is same.jpg (different from same.HEIC), while companion output is same.MOV (matches source video!).
        var options = new LivePhotoMergeRunOptions
        {
            OutputDirectory = ws.RootDirectory,
            OverwriteExisting = true,
            OutputProfile = OutputProfile.Create(TargetProtocol.AppleLivePhoto, OutputMediaFormat.JpegMov)
        };

        var outcome = await LivePhotoMergeRunnerService.ProcessSinglePairWithOutcomeAsync(
            image, video, "same", 1, options, CancellationToken.None);

        Assert.Equal(ProductOperationStatus.Failed, outcome.Status);
        Assert.Equal("SourceOverwriteRefused", outcome.Diagnostic?.InsightsFault?.NativeCode);
        Assert.Empty(outcome.CommittedOutputs);
        Assert.Equal(originalVideoBytes, await File.ReadAllBytesAsync(video));
    }

    [Fact]
    [Trait("Category", "DerivedRealSamples")]
    public async Task Composition_OrphanVivoGainMapJpeg_InspectFailsClosed_CompositionPreservesGainMap()
    {
        using var ws = new TestFixtureWorkspace();
        using var neutralWs = new MediaWorkspace();
        var profile = OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4);

        // Produce a clean real GainMap JPEG from vivo.jpg, then attach a valid vivo legacy pairing trailer.
        var baseBundle = await new NeutralMediaService().CreateNeutralBundleAsync(
            TestSampleResolver.ResolveSample("vivo.jpg"), null, neutralWs,
            profile.MediaRequirement, PreservationPolicy.BestEffort);
        Assert.NotNull(baseBundle.GainMap);
        byte[] cleanGainMapJpeg = await File.ReadAllBytesAsync(baseBundle.PrimaryImage.Path);
        byte[] vivoJson = Encoding.UTF8.GetBytes("vivo{\"com.android.camera.livephoto\":\"VIVO_ORPHAN_GAINMAP_01\"}");
        Assert.True(TestVivoLegacyMetadata.TryRewriteImage(cleanGainMapJpeg, vivoJson, false, out byte[] orphanBytes, out string? rewriteErr), rewriteErr);

        string orphanPath = Path.Combine(ws.RootDirectory, "orphan_vivo_gainmap.jpg");
        await File.WriteAllBytesAsync(orphanPath, orphanBytes);

        // Standalone SourceInspector must still fail closed on the unmatched vivo pairing trailer.
        var ex = await Assert.ThrowsAsync<SourceInspectionException>(() => new SourceInspector().InspectAsync(orphanPath));
        Assert.Equal(SourceInspectionFailureCategory.Ambiguous, ex.Category);
        Assert.Equal(SourceInspectionStage.Pairing, ex.Stage);
        Assert.Contains("vivo", ex.Message, StringComparison.OrdinalIgnoreCase);

        // User composition inspects the image independently, preserves GainMap, and strips the orphan vivo tail.
        using var composeWs = new MediaWorkspace();
        string plainVideo = TestSampleResolver.ResolveSample("vivo双文件.mp4");
        var composed = await new NeutralMediaService().CreateCompositionBundleAsync(
            orphanPath, plainVideo, composeWs, profile.MediaRequirement, PreservationPolicy.BestEffort, CancellationToken.None);

        Assert.NotNull(composed.GainMap);
        var neutralFacts = await new SourceInspector().InspectAsync(composed.PrimaryImage.Path);
        Assert.Equal(SourceProtocol.NonLive, neutralFacts.Protocol);
        Assert.True(neutralFacts.GainMap?.IsPresent == true);
        Assert.True(string.IsNullOrEmpty(neutralFacts.PairingIdentifier));

        string outPath = Path.Combine(ws.RootDirectory, "composed_vivo_gainmap.jpg");
        await StructuredTargetWriterService.WriteAsync(composed, profile, outPath, composeWs.RootDirectory, false, CancellationToken.None);
        var finalFacts = await new SourceInspector().InspectAsync(outPath);
        Assert.Equal(SourceProtocol.GoogleMotionPhotoV2, finalFacts.Protocol);
        Assert.True(finalFacts.GainMap?.IsPresent == true);
    }

    [Fact]
    [Trait("Category", "DerivedRealSamples")]
    public async Task Composition_MpfJpegWithAppleContentIdentifier_InspectFailsClosed_CompositionSucceedsAndStripsCid()
    {
        using var ws = new TestFixtureWorkspace();
        using var sourceWs = new MediaWorkspace();
        var appleProfile = OutputProfile.Create(TargetProtocol.AppleLivePhoto, OutputMediaFormat.JpegMov);

        // Huawei Mate80 real sample has an MPF auxiliary image + VLDMAGIC metadata carrier.
        // Exporting it to AppleLivePhoto creates a real MPF + VLDMAGIC + Apple CID JPEG.
        var mateBundle = await new NeutralMediaService().CreateNeutralBundleAsync(
            TestSampleResolver.ResolveSample("华为-Mate80.jpg"), null, sourceWs,
            appleProfile.MediaRequirement, PreservationPolicy.BestEffort);
        string appleOutJpg = Path.Combine(ws.RootDirectory, "apple_mpf.jpg");
        await StructuredTargetWriterService.WriteAsync(mateBundle, appleProfile, appleOutJpg, sourceWs.RootDirectory, false, CancellationToken.None);

        // Standalone SourceInspector must reject the orphan MPF+CID JPEG with Ambiguous/Pairing.
        var ex = await Assert.ThrowsAsync<SourceInspectionException>(() => new SourceInspector().InspectAsync(appleOutJpg));
        Assert.Equal(SourceInspectionFailureCategory.Ambiguous, ex.Category);
        Assert.Equal(SourceInspectionStage.Pairing, ex.Stage);

        // User composition accepts it, preserves MPF auxiliary + VLDMAGIC carrier, and strips Apple CID.
        using var composeWs = new MediaWorkspace();
        var targetProfile = OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4);
        string plainVideo = TestSampleResolver.ResolveSample("vivo双文件.mp4");
        var composed = await new NeutralMediaService().CreateCompositionBundleAsync(
            appleOutJpg, plainVideo, composeWs, targetProfile.MediaRequirement, PreservationPolicy.BestEffort, CancellationToken.None);

        Assert.Contains(composed.Manifest, r => r.Semantic == "GainMap");
        var neutralFacts = await new SourceInspector().InspectAsync(composed.PrimaryImage.Path);
        Assert.Equal(SourceProtocol.NonLive, neutralFacts.Protocol);
        Assert.True(string.IsNullOrEmpty(neutralFacts.PairingIdentifier));

        string outPath = Path.Combine(ws.RootDirectory, "composed_mpf_apple.jpg");
        await StructuredTargetWriterService.WriteAsync(composed, targetProfile, outPath, composeWs.RootDirectory, false, CancellationToken.None);
        var finalFacts = await new SourceInspector().InspectAsync(outPath);
        Assert.Equal(SourceProtocol.GoogleMotionPhotoV2, finalFacts.Protocol);
    }

    [Fact]
    [Trait("Category", "DerivedRealSamples")]
    public async Task NativeInspectionStatus_HuaweiCorruptedMpfPrefix_ReportsContainerStageNotRead()
    {
        using var ws = new TestFixtureWorkspace();
        byte[] bytes = await File.ReadAllBytesAsync(TestSampleResolver.ResolveSample("华为-Mate80.jpg"));
        byte[] magic = Encoding.ASCII.GetBytes("VLDMAGIC");
        int idx = bytes.AsSpan().IndexOf(magic);
        Assert.True(idx >= 2, "Expected VLDMAGIC carrier after MP[1] EOI in 华为-Mate80.jpg real sample.");
        Assert.Equal(0xFF, bytes[idx - 2]);
        Assert.Equal(0xD9, bytes[idx - 1]);

        // Corrupt MP[1] secondary JPEG EOI while preserving exact file size & LIVE_ footer so Huawei MPF validation rejects it.
        bytes[idx - 1] = 0x00;
        string mutatedPath = Path.Combine(ws.RootDirectory, "huawei_corrupted_mpf_secondary.jpg");
        await File.WriteAllBytesAsync(mutatedPath, bytes);

        var ex = await Assert.ThrowsAsync<SourceInspectionException>(() => new SourceInspector().InspectAsync(mutatedPath));
        Assert.Equal(SourceInspectionStage.Container, ex.Stage);
        Assert.Equal(SourceInspectionFailureCategory.Malformed, ex.Category);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task BatchIdentityMerge_LockedUnreadableFileInScope_FailsClosed()
    {
        using var ws = new TestFixtureWorkspace();
        string inputDir = Path.Combine(ws.RootDirectory, "in");
        string outputDir = Path.Combine(ws.RootDirectory, "out");
        Directory.CreateDirectory(inputDir);

        string image = Path.Combine(inputDir, "IMG_0001.JPG");
        string video = Path.Combine(inputDir, "IMG_0001.MOV");
        string locked = Path.Combine(inputDir, "locked_unrelated.mov");
        File.Copy(TestSampleResolver.ResolveSample("苹果-双文件.JPG"), image);
        File.Copy(TestSampleResolver.ResolveSample("苹果-双文件.MOV"), video);
        File.WriteAllText(locked, "locked content");

        var scope = new MergeScanOptions { InputDirectory = inputDir, Mode = PairingMode.Cid };
        var initialScan = await LivePhotoMergeScanService.ScanAsync(scope);
        var pair = Assert.Single(initialScan.Pairs);

        // Lock an unrelated file in scope before running: could hold a duplicate CID, so scope MUST fail closed.
        using var fileLock = new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var task = new MergeTaskStub
        {
            Index = 1,
            ImagePath = pair.ImagePath,
            VideoPath = pair.VideoPath,
            BaseName = pair.BaseName,
            SelectionIntent = pair.SelectionIntent,
            SelectionScope = pair.SelectionScope
        };
        var options = new LivePhotoMergeRunOptions
        {
            InputDirectory = inputDir,
            OutputDirectory = outputDir,
            OutputProfile = OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4)
        };

        var outcomes = new ConcurrentBag<ProductOperationOutcome>();
        using var pause = new ManualResetEventSlim(true);
        await LivePhotoMergeRunnerService.RunWithOutcomesAsync(
            [task], options, pause, CancellationToken.None, null,
            (_, outcome, _) => outcomes.Add(outcome));

        var result = Assert.Single(outcomes);
        Assert.Equal(ProductOperationStatus.Failed, result.Status);
        Assert.Equal("SelectionUnconfirmed", result.Diagnostic?.InsightsFault?.NativeCode);
        Assert.Empty(result.CommittedOutputs);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task BatchIdentityMerge_InvalidExplicitPathInScope_FailsClosedWithoutThrowing()
    {
        using var ws = new TestFixtureWorkspace();
        string inputDir = Path.Combine(ws.RootDirectory, "in");
        string outputDir = Path.Combine(ws.RootDirectory, "out");
        Directory.CreateDirectory(inputDir);

        string image = Path.Combine(inputDir, "IMG_0001.JPG");
        string video = Path.Combine(inputDir, "IMG_0001.MOV");
        File.Copy(TestSampleResolver.ResolveSample("苹果-双文件.JPG"), image);
        File.Copy(TestSampleResolver.ResolveSample("苹果-双文件.MOV"), video);

        var scopeWithBadPath = new MergeScanOptions
        {
            ExplicitFiles = [image, video, "invalid\0path.jpg"],
            Mode = PairingMode.Cid
        };
        var task = new MergeTaskStub
        {
            Index = 1,
            ImagePath = image,
            VideoPath = video,
            BaseName = "IMG_0001",
            SelectionIntent = SelectionIntent.AppleIdentity,
            SelectionScope = scopeWithBadPath
        };
        var options = new LivePhotoMergeRunOptions
        {
            OutputDirectory = outputDir,
            OutputProfile = OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4)
        };

        var outcomes = new ConcurrentBag<ProductOperationOutcome>();
        using var pause = new ManualResetEventSlim(true);
        await LivePhotoMergeRunnerService.RunWithOutcomesAsync(
            [task], options, pause, CancellationToken.None, null,
            (_, outcome, _) => outcomes.Add(outcome));

        var result = Assert.Single(outcomes);
        Assert.Equal(ProductOperationStatus.Failed, result.Status);
        Assert.Equal("SelectionUnconfirmed", result.Diagnostic?.InsightsFault?.NativeCode);
        Assert.Empty(result.CommittedOutputs);
    }

    [Fact]
    [Trait("Category", "DerivedRealSamples")]
    public async Task AppleMakerNote_SbyteType6AndOver64Entries_DiscoverInspectCleanAndWriteSucceed()
    {
        using var ws = new TestFixtureWorkspace();
        string movPath = TestSampleResolver.ResolveSample("苹果-双文件.MOV");
        var movFacts = await new SourceInspector().InspectAsync(movPath);
        Assert.False(string.IsNullOrWhiteSpace(movFacts.PairingIdentifier));

        // Build an Apple MakerNote with 72 entries (> 64 cap) including an inline TIFF Type 6 (SBYTE, count=3).
        byte[] makerNote = BuildLargeAppleMakerNoteWithSbyteAndCid(movFacts.PairingIdentifier!, entryCount: 72);
        byte[] jpegWithExif = InjectFormalExifApp1(P9TargetTestInputs.Image, makerNote);
        string jpgPath = Path.Combine(ws.RootDirectory, "iphone15_72entries_sbyte.jpg");
        await File.WriteAllBytesAsync(jpgPath, jpegWithExif);

        // 1. Fast discovery must succeed (not FactState.Incomplete).
        var candidate = await NativeMediaCandidate.ReadAsync(jpgPath, CancellationToken.None, DiscoveryCapability.AppleId);
        Assert.NotNull(candidate);
        Assert.Equal(FactState.Found, candidate!.State);
        Assert.Equal(movFacts.PairingIdentifier, candidate.Pairing?.Identifier, ignoreCase: true);

        // 2. Full dual-file inspection must succeed (not Ambiguous/Pairing).
        var facts = await new SourceInspector().InspectAsync(jpgPath, movPath);
        Assert.Equal(SourceProtocol.AppleLivePhoto, facts.Protocol);
        Assert.Equal(movFacts.PairingIdentifier, facts.PairingIdentifier, ignoreCase: true);

        // 3. Cleaning & neutral preparation must succeed without failing on SBYTE count=3 or >64 entries.
        using var mediaWs = new MediaWorkspace();
        var profile = OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4);
        var bundle = await new NeutralMediaService().CreateNeutralBundleAsync(
            jpgPath, movPath, mediaWs, profile.MediaRequirement, PreservationPolicy.BestEffort);
        var cleanFacts = await new SourceInspector().InspectAsync(bundle.PrimaryImage.Path);
        Assert.Equal(SourceProtocol.NonLive, cleanFacts.Protocol);
        Assert.True(string.IsNullOrEmpty(cleanFacts.PairingIdentifier));

        // 4. Target writer must produce a valid Google V2 live photo.
        string outPath = Path.Combine(ws.RootDirectory, "out_v2.jpg");
        await StructuredTargetWriterService.WriteAsync(bundle, profile, outPath, mediaWs.RootDirectory, false, CancellationToken.None);
        var outFacts = await new SourceInspector().InspectAsync(outPath);
        Assert.Equal(SourceProtocol.GoogleMotionPhotoV2, outFacts.Protocol);
    }

    [Fact]
    [Trait("Category", "DerivedRealSamples")]
    public async Task Composition_GainMapJpegWithAppleCid_ReportsPairingIdAndCleansForTargetWriter()
    {
        using var ws = new TestFixtureWorkspace();
        using var extractWs = new MediaWorkspace();
        var profile = OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4);

        // Extract a real HDR GainMap JPEG (with valid hdrgm metadata) from vivo.jpg.
        var vivoBundle = await new NeutralMediaService().CreateNeutralBundleAsync(
            TestSampleResolver.ResolveSample("vivo.jpg"), null, extractWs,
            profile.MediaRequirement, PreservationPolicy.BestEffort);
        var vivoNeutralFacts = await new SourceInspector().InspectAsync(vivoBundle.PrimaryImage.Path);
        Assert.True(vivoNeutralFacts.GainMap?.IsPresent == true);
        byte[] vivoNeutralBytes = await File.ReadAllBytesAsync(vivoBundle.PrimaryImage.Path);
        byte[] gainMapJpeg = vivoNeutralBytes.AsSpan(
            checked((int)vivoNeutralFacts.GainMap!.ByteOffset),
            checked((int)vivoNeutralFacts.GainMap.ByteLength)).ToArray();

        const string cid = "11223344-5566-7788-99AA-BBCCDDEEFF00";
        byte[] baseJpeg = InjectFormalExifApp1(P9TargetTestInputs.Image, BuildLargeAppleMakerNoteWithSbyteAndCid(cid, entryCount: 4));
        string xmp =
            "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\">" +
            "<rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">" +
            "<rdf:Description rdf:about=\"\" " +
            "xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" " +
            "xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" " +
            "xmlns:hdrgm=\"http://ns.adobe.com/hdr-gain-map/1.0/\" hdrgm:Version=\"1.0\">" +
            "<Container:Directory><rdf:Seq>" +
            "<rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Semantic=\"Primary\" Item:Mime=\"image/jpeg\"/></rdf:li>" +
            $"<rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Semantic=\"GainMap\" Item:Mime=\"image/jpeg\" Item:Length=\"{gainMapJpeg.Length}\"/></rdf:li>" +
            "</rdf:Seq></Container:Directory>" +
            "</rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] primaryWithXmp = P9TargetTestInputs.AddXmp(baseJpeg, xmp);
        byte[] combined = [.. primaryWithXmp, .. gainMapJpeg];
        string inputPath = Path.Combine(ws.RootDirectory, "apple_hdr_gainmap.jpg");
        await File.WriteAllBytesAsync(inputPath, combined);

        // Standalone inspection must preserve both GainMap and PairingIdentifier (not drop CID!).
        var inspected = await new SourceInspector().InspectAsync(inputPath);
        Assert.Equal(SourceProtocol.NonLive, inspected.Protocol);
        Assert.True(inspected.GainMap?.IsPresent == true);
        Assert.Equal(cid, inspected.PairingIdentifier, ignoreCase: true);

        // Composition must strip 0x0011, preserve GainMap, and succeed through TargetWriter.
        using var composeWs = new MediaWorkspace();
        string plainVideo = TestSampleResolver.ResolveSample("vivo双文件.mp4");
        var composed = await new NeutralMediaService().CreateCompositionBundleAsync(
            inputPath, plainVideo, composeWs, profile.MediaRequirement, PreservationPolicy.BestEffort, CancellationToken.None);

        Assert.NotNull(composed.GainMap);
        var neutralFacts = await new SourceInspector().InspectAsync(composed.PrimaryImage.Path);
        Assert.Equal(SourceProtocol.NonLive, neutralFacts.Protocol);
        Assert.True(neutralFacts.GainMap?.IsPresent == true);
        Assert.True(string.IsNullOrEmpty(neutralFacts.PairingIdentifier));

        string outPath = Path.Combine(ws.RootDirectory, "composed_hdr_apple.jpg");
        await StructuredTargetWriterService.WriteAsync(composed, profile, outPath, composeWs.RootDirectory, false, CancellationToken.None);
        var outFacts = await new SourceInspector().InspectAsync(outPath);
        Assert.Equal(SourceProtocol.GoogleMotionPhotoV2, outFacts.Protocol);
        Assert.True(outFacts.GainMap?.IsPresent == true);
    }

    [Fact]
    [Trait("Category", "DerivedRealSamples")]
    public async Task VideoComposition_MovWithTmcdTrackAndTref_CleanlyDropsTmcdAndPassesTargetWriter()
    {
        using var ws = new TestFixtureWorkspace();
        string baseMov = TestSampleResolver.ResolveSample("苹果-双文件.MOV");
        byte[] baseMovBytes = await File.ReadAllBytesAsync(baseMov);
        // Pick an existing benign mdta metadata key from the real iPhone MOV to verify
        // preserve_isobmff_additional_tracks actually returns true instead of falling back to bare Stage A.
        byte[] sentinelKey = "com.apple.quicktime.make"u8.ToArray();
        Assert.True(baseMovBytes.AsSpan().IndexOf(sentinelKey) >= 0, "Expected com.apple.quicktime.make in 苹果-双文件.MOV.");

        byte[] movWithTmcd = InjectTmcdTrackAndVideoTref(baseMovBytes, tmcdTrackId: 99u);
        string movPath = Path.Combine(ws.RootDirectory, "iphone_with_tmcd.mov");
        await File.WriteAllBytesAsync(movPath, movWithTmcd);

        string jpgPath = Path.Combine(ws.RootDirectory, "plain.jpg");
        await File.WriteAllBytesAsync(jpgPath, P9TargetTestInputs.Image);

        using var composeWs = new MediaWorkspace();
        var profile = OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4);
        var composed = await new NeutralMediaService().CreateCompositionBundleAsync(
            jpgPath, movPath, composeWs, profile.MediaRequirement, PreservationPolicy.BestEffort, CancellationToken.None);

        byte[] composedMp4 = await File.ReadAllBytesAsync(composed.MotionVideo!.Path);
        Assert.True(composedMp4.AsSpan().IndexOf("tmcd"u8) < 0, "tmcd track/tref must be removed from composed MP4.");
        Assert.True(composedMp4.AsSpan().IndexOf(sentinelKey) >= 0,
            "Source movie metadata (com.apple.quicktime.make) must be preserved when dropping tmcd (preserve_isobmff_additional_tracks must not silently fail).");

        string outPath = Path.Combine(ws.RootDirectory, "composed_no_tmcd.jpg");
        await StructuredTargetWriterService.WriteAsync(composed, profile, outPath, composeWs.RootDirectory, false, CancellationToken.None);
        var outFacts = await new SourceInspector().InspectAsync(outPath);
        Assert.Equal(SourceProtocol.GoogleMotionPhotoV2, outFacts.Protocol);
    }

    [Fact]
    [Trait("Category", "DerivedRealSamples")]
    public async Task VideoComposition_SameContainerMovWithTmcd_PassthroughNormalizesAndPassesTargetWriter()
    {
        using var ws = new TestFixtureWorkspace();
        string baseMov = TestSampleResolver.ResolveSample("苹果-双文件.MOV");
        byte[] baseMovBytes = await File.ReadAllBytesAsync(baseMov);
        byte[] sentinelKey = "com.apple.quicktime.make"u8.ToArray();
        Assert.True(baseMovBytes.AsSpan().IndexOf(sentinelKey) >= 0);

        byte[] movWithTmcd = InjectTmcdTrackAndVideoTref(baseMovBytes, tmcdTrackId: 99u);
        string movPath = Path.Combine(ws.RootDirectory, "iphone_same_container_tmcd.mov");
        await File.WriteAllBytesAsync(movPath, movWithTmcd);

        string jpgPath = Path.Combine(ws.RootDirectory, "plain.jpg");
        await File.WriteAllBytesAsync(jpgPath, P9TargetTestInputs.Image);

        // Same-container MOV -> AppleLivePhoto[JpegMov] (VideoCodec.Copy, MOV -> MOV) must NOT
        // bypass container normalization when non-allowlisted tmcd tracks are present.
        using var composeWs = new MediaWorkspace();
        var profile = OutputProfile.Create(TargetProtocol.AppleLivePhoto, OutputMediaFormat.JpegMov);
        var composed = await new NeutralMediaService().CreateCompositionBundleAsync(
            jpgPath, movPath, composeWs, profile.MediaRequirement, PreservationPolicy.BestEffort, CancellationToken.None);

        byte[] composedMov = await File.ReadAllBytesAsync(composed.MotionVideo!.Path);
        Assert.True(composedMov.AsSpan().IndexOf("tmcd"u8) < 0, "tmcd track/tref must be stripped on same-container MOV passthrough.");
        Assert.True(composedMov.AsSpan().IndexOf(sentinelKey) >= 0, "Source movie metadata must survive same-container tmcd cleanup.");

        string outJpg = Path.Combine(ws.RootDirectory, "apple_out.JPG");
        await StructuredTargetWriterService.WriteAsync(composed, profile, outJpg, composeWs.RootDirectory, false, CancellationToken.None);
        string outMov = Path.Combine(ws.RootDirectory, "apple_out.MOV");
        Assert.True(File.Exists(outMov));
        var outFacts = await new SourceInspector().InspectAsync(outJpg, outMov);
        Assert.Equal(SourceProtocol.AppleLivePhoto, outFacts.Protocol);
    }

    [Fact]
    [Trait("Category", "Synthetic")]
    public async Task VideoComposition_UnclassifiedMdirManufacturer_NormalizesAndPassesTargetWriter()
    {
        using var ws = new TestFixtureWorkspace();
        byte[] mp4WithBadMdir = InjectMoovMdirMeta(P9TargetTestInputs.Video, "XXXX");
        string mp4Path = Path.Combine(ws.RootDirectory, "bad_mdir_mfr.mp4");
        await File.WriteAllBytesAsync(mp4Path, mp4WithBadMdir);

        string jpgPath = Path.Combine(ws.RootDirectory, "plain.jpg");
        await File.WriteAllBytesAsync(jpgPath, P9TargetTestInputs.Image);

        using var composeWs = new MediaWorkspace();
        var profile = OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4);
        var composed = await new NeutralMediaService().CreateCompositionBundleAsync(
            jpgPath, mp4Path, composeWs, profile.MediaRequirement, PreservationPolicy.BestEffort, CancellationToken.None);

        string outPath = Path.Combine(ws.RootDirectory, "composed_clean_mdir.jpg");
        await StructuredTargetWriterService.WriteAsync(composed, profile, outPath, composeWs.RootDirectory, false, CancellationToken.None);
        var outFacts = await new SourceInspector().InspectAsync(outPath);
        Assert.Equal(SourceProtocol.GoogleMotionPhotoV2, outFacts.Protocol);
    }

    [Fact]
    [Trait("Category", "Synthetic")]
    public async Task ExifRewrite_MainExifSbyteType6InlineAndOutOfLine_PreservedAcrossAppleWriteAndClean()
    {
        using var ws = new TestFixtureWorkspace();
        byte[] expectedOutOfLine = [0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88];
        // Inline value 0x00000038 (= 56) equals the exact out-of-line offset (>= insert_at=52, < tiff_size=64).
        // Before fixing TIFF Type 6 (SBYTE) from 4 bytes to 1 byte in exif_rewrite.cpp, BOTH
        // lpb_tiff_insert_makernote and lpb_tiff_remove_makernotes mistook this inline SBYTE for an offset and corrupted it!
        const uint inlineSbyteRaw = 0x00000038u;
        byte[] jpgWithSbyteExif = InjectMainExifWithSbyteTags(P9TargetTestInputs.Image, inlineSbyteRaw, expectedOutOfLine);
        string srcJpg = Path.Combine(ws.RootDirectory, "main_exif_sbyte.jpg");
        string srcMp4 = Path.Combine(ws.RootDirectory, "src.mp4");
        await File.WriteAllBytesAsync(srcJpg, jpgWithSbyteExif);
        await File.WriteAllBytesAsync(srcMp4, P9TargetTestInputs.Video);

        // Step A: Write AppleLivePhoto -> invokes lpb_tiff_insert_makernote on main EXIF.
        string appleOutDir = Path.Combine(ws.RootDirectory, "apple_out");
        var appleMergeOptions = new LivePhotoMergeRunOptions
        {
            OutputDirectory = appleOutDir,
            OverwriteExisting = true,
            KeyPhotoTimestampUs = 0,
            OutputProfile = OutputProfile.Create(TargetProtocol.AppleLivePhoto, OutputMediaFormat.JpegMov)
        };
        var appleOutcome = await LivePhotoMergeRunnerService.ProcessSinglePairWithOutcomeAsync(
            srcJpg, srcMp4, "written_apple", 1, appleMergeOptions, CancellationToken.None);
        Assert.Equal(ProductOperationStatus.Success, appleOutcome.Status);
        string appleJpg = Assert.Single(appleOutcome.CommittedOutputs, a => a.Role == "PrimaryImage").Path;
        string appleMov = Assert.Single(appleOutcome.CommittedOutputs, a => a.Role == "MotionVideo").Path;
        Assert.True(File.Exists(appleJpg));
        Assert.True(File.Exists(appleMov));

        VerifyMainExifSbyteTags(await File.ReadAllBytesAsync(appleJpg), inlineSbyteRaw, expectedOutOfLine, expectMakerNote: true);

        // Step B: Clean AppleLivePhoto back to Neutral -> strips Apple CID while keeping EXIF valid.
        using var cleanWs = new MediaWorkspace();
        var v2Profile = OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4);
        var cleanBundle = await new NeutralMediaService().CreateNeutralBundleAsync(
            appleJpg, appleMov, cleanWs, v2Profile.MediaRequirement, PreservationPolicy.BestEffort, CancellationToken.None);
        var cleanFacts = await new SourceInspector().InspectAsync(cleanBundle.PrimaryImage.Path);
        Assert.Equal(SourceProtocol.NonLive, cleanFacts.Protocol);
        Assert.True(string.IsNullOrEmpty(cleanFacts.PairingIdentifier));
        VerifyMainExifSbyteTags(await File.ReadAllBytesAsync(cleanBundle.PrimaryImage.Path), inlineSbyteRaw, expectedOutOfLine, expectMakerNote: true);

        // Step C: Re-write AppleLivePhoto onto a JPEG that ALREADY contains 0x927C MakerNote:
        // directly exercises BOTH lpb_tiff_remove_makernotes AND lpb_tiff_insert_makernote in exif_rewrite.cpp!
        string appleOutDir2 = Path.Combine(ws.RootDirectory, "apple_out_2");
        var appleOutcome2 = await LivePhotoMergeRunnerService.ProcessSinglePairWithOutcomeAsync(
            cleanBundle.PrimaryImage.Path, srcMp4, "rewritten_apple", 2,
            new LivePhotoMergeRunOptions
            {
                OutputDirectory = appleOutDir2,
                OverwriteExisting = true,
                KeyPhotoTimestampUs = 0,
                OutputProfile = OutputProfile.Create(TargetProtocol.AppleLivePhoto, OutputMediaFormat.JpegMov)
            },
            CancellationToken.None);
        Assert.Equal(ProductOperationStatus.Success, appleOutcome2.Status);
        string appleJpg2 = Assert.Single(appleOutcome2.CommittedOutputs, a => a.Role == "PrimaryImage").Path;
        VerifyMainExifSbyteTags(await File.ReadAllBytesAsync(appleJpg2), inlineSbyteRaw, expectedOutOfLine, expectMakerNote: true);
    }

    [Fact]
    [Trait("Category", "Synthetic")]
    public async Task VideoConversion_StageB_OrdinarySdrCicp12_13_6FullRange_Libx264Succeeds()
    {
        using var ws = new TestFixtureWorkspace();
        // Patch an 8-bit SDR H.264 MP4 with Display P3 / sRGB / BT.601 full-range CICP=12/13/6;range=full
        // (matching VPS fingerprint c64bcf63bb8a387e) and force software libx264 Stage B validation in BestEffort mode.
        byte[] cicpMp4 = PatchVideoAvc1ColrNclx(P9TargetTestInputs.Video, primaries: 12, transfer: 13, matrix: 6, fullRange: true);
        string srcVideo = Path.Combine(ws.RootDirectory, "sdr_cicp_12_13_6_full.mp4");
        await File.WriteAllBytesAsync(srcVideo, cicpMp4);

        var probe = await NativeMediaService.ProbeVideoAsync(srcVideo, CancellationToken.None);
        Assert.True(probe.IsPresent);
        Assert.Equal(VideoCodec.H264, probe.Codec);

        var converter = new VideoConverter();
        var convResult = await converter.ConvertAsync(new VideoConversionRequest
        {
            SourceArtifact = new MediaArtifact
            {
                Path = srcVideo,
                Kind = MediaArtifactKind.MotionVideo,
                ByteLength = cicpMp4.Length,
                VideoContainer = VideoContainer.Mp4,
                VideoCodec = VideoCodec.H264
            },
            TargetContainer = VideoContainer.Mp4,
            TargetCodec = VideoCodec.H264,
            TargetDirectory = ws.RootDirectory,
            RequireAllIntra = true,
            PreferHardwareAcceleration = false,
            PreservationPolicy = PreservationPolicy.BestEffort
        }, CancellationToken.None);

        Assert.True(convResult.Success, $"Expected libx264 Stage B to accept 8-bit ordinary SDR CICP 12/13/6 full-range normalization, but failed: {convResult.ErrorMessage}");
        Assert.NotNull(convResult.OutputArtifact);
        Assert.True(File.Exists(convResult.OutputArtifact!.Path));
        var outProbe = await NativeMediaService.ProbeVideoAsync(convResult.OutputArtifact.Path, CancellationToken.None);
        Assert.True(outProbe.IsPresent);
        Assert.Equal(VideoCodec.H264, outProbe.Codec);
        Assert.False(outProbe.HasAudio);
        var normCheck = await NativeMediaService.TryCheckVideoNeedsTargetNormalizationAsync(
            convResult.OutputArtifact.Path, requireMp4Ftyp: true, CancellationToken.None);
        Assert.True(normCheck.Succeeded, $"Output video probe failed: {normCheck.Diagnostic}");
        Assert.False(normCheck.NeedsNormalization, "Stage B libx264 SDR output should already satisfy MP4 target compatibility.");
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task BatchIdentityMerge_DiscoveryIncomplete_ConflictingCidFile_FailsClosed()
    {
        using var ws = new TestFixtureWorkspace();
        string inputDir = Path.Combine(ws.RootDirectory, "in");
        string outputDir = Path.Combine(ws.RootDirectory, "out");
        Directory.CreateDirectory(inputDir);

        string image = Path.Combine(inputDir, "IMG_0001.JPG");
        string video = Path.Combine(inputDir, "IMG_0001.MOV");
        File.Copy(TestSampleResolver.ResolveSample("苹果-双文件.JPG"), image);
        File.Copy(TestSampleResolver.ResolveSample("苹果-双文件.MOV"), video);

        // Add a JPEG with two conflicting Apple ContentIdentifier (0x0011) tags:
        // fast discovery reports DiscoveryIncomplete, and full inspection reports Ambiguous/Pairing.
        byte[] conflictingMakerNote = BuildConflictingAppleMakerNote(
            "11111111-2222-3333-4444-555555555555",
            "AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE");
        await File.WriteAllBytesAsync(
            Path.Combine(inputDir, "conflicting_cid.jpg"),
            InjectFormalExifApp1(P9TargetTestInputs.Image, conflictingMakerNote));

        var scope = new MergeScanOptions { InputDirectory = inputDir, Mode = PairingMode.Cid };
        var scan = await LivePhotoMergeScanService.ScanAsync(scope);
        var pair = Assert.Single(scan.Pairs);
        Assert.Contains(scan.Diagnostics, d => d.DiagnosticCode == "DiscoveryIncomplete");

        var task = new MergeTaskStub
        {
            Index = 1,
            ImagePath = pair.ImagePath,
            VideoPath = pair.VideoPath,
            BaseName = pair.BaseName,
            SelectionIntent = pair.SelectionIntent,
            SelectionScope = pair.SelectionScope
        };
        var options = new LivePhotoMergeRunOptions
        {
            InputDirectory = inputDir,
            OutputDirectory = outputDir,
            OutputProfile = OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4)
        };

        var outcomes = new ConcurrentBag<ProductOperationOutcome>();
        using var pause = new ManualResetEventSlim(true);
        await LivePhotoMergeRunnerService.RunWithOutcomesAsync(
            [task], options, pause, CancellationToken.None, null,
            (_, outcome, _) => outcomes.Add(outcome));

        var result = Assert.Single(outcomes);
        Assert.Equal(ProductOperationStatus.Failed, result.Status);
        Assert.Equal("SelectionUnconfirmed", result.Diagnostic?.InsightsFault?.NativeCode);
        Assert.Empty(result.CommittedOutputs);
    }

    [Fact]
    [Trait("Category", "DerivedRealSamples")]
    public async Task BatchIdentityMerge_DiscoveryIncomplete_BudgetExceededDuplicateCidMov_FailsClosed()
    {
        using var ws = new TestFixtureWorkspace();
        string inputDir = Path.Combine(ws.RootDirectory, "in");
        string outputDir = Path.Combine(ws.RootDirectory, "out");
        Directory.CreateDirectory(inputDir);

        string image = Path.Combine(inputDir, "IMG_0001.JPG");
        string video = Path.Combine(inputDir, "IMG_0001.MOV");
        File.Copy(TestSampleResolver.ResolveSample("苹果-双文件.JPG"), image);
        File.Copy(TestSampleResolver.ResolveSample("苹果-双文件.MOV"), video);

        // Create a valid duplicate MOV carrying the SAME Apple CID, with a >4 MiB 'free' box inside moov/meta
        // so fast discovery exceeds its 4 MiB meta-block read budget (DiscoveryIncomplete), while full inspection finds the duplicate CID!
        byte[] paddedDupMov = PadMoovMetaWithFreeBox(await File.ReadAllBytesAsync(video), paddingBytes: 4 * 1024 * 1024 + 65536);
        string dupMovPath = Path.Combine(inputDir, "budget_exceeded_dup.MOV");
        await File.WriteAllBytesAsync(dupMovPath, paddedDupMov);

        var scope = new MergeScanOptions { InputDirectory = inputDir, Mode = PairingMode.Cid };
        var scan = await LivePhotoMergeScanService.ScanAsync(scope);
        var pair = Assert.Single(scan.Pairs);
        Assert.Contains(scan.Diagnostics, d => d.DiagnosticCode == "DiscoveryIncomplete" &&
            string.Equals(d.PrimaryPath, dupMovPath, StringComparison.OrdinalIgnoreCase));

        var task = new MergeTaskStub
        {
            Index = 1,
            ImagePath = pair.ImagePath,
            VideoPath = pair.VideoPath,
            BaseName = pair.BaseName,
            SelectionIntent = pair.SelectionIntent,
            SelectionScope = pair.SelectionScope
        };
        var options = new LivePhotoMergeRunOptions
        {
            InputDirectory = inputDir,
            OutputDirectory = outputDir,
            OutputProfile = OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4)
        };

        var outcomes = new ConcurrentBag<ProductOperationOutcome>();
        using var pause = new ManualResetEventSlim(true);
        await LivePhotoMergeRunnerService.RunWithOutcomesAsync(
            [task], options, pause, CancellationToken.None, null,
            (_, outcome, _) => outcomes.Add(outcome));

        var result = Assert.Single(outcomes);
        Assert.Equal(ProductOperationStatus.Failed, result.Status);
        Assert.Equal("SelectionUnconfirmed", result.Diagnostic?.InsightsFault?.NativeCode);
        Assert.Empty(result.CommittedOutputs);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task ImageConversion_PortraitAppleJpegWithSubjectArea_PreservesExifWithoutSilentWiping()
    {
        using var ws = new TestFixtureWorkspace();
        string sample = TestSampleResolver.ResolveSample("苹果-双文件.JPG");
        var sourceMeta = await NativeMediaService.ReadPhotoMetadataAsync(sample, CancellationToken.None);
        Assert.NotNull(sourceMeta);
        Assert.False(string.IsNullOrWhiteSpace(sourceMeta!.Fields.GetValueOrDefault(PhotoField.CameraMake)));
        Assert.False(string.IsNullOrWhiteSpace(sourceMeta.Fields.GetValueOrDefault(PhotoField.CameraModel)));

        // Clean Apple live binding first, then convert portrait JPEG (which carries 0x9214 SubjectArea) to HEIC.
        // map_best_effort_exif must drop ONLY obsolete pre-rotation SubjectArea coordinates and NEVER wipe EXIF!
        using var neutralWs = new MediaWorkspace();
        var cleanPrep = await new NeutralMediaService().TryCreateStandaloneImageBundleAsync(
            sample, neutralWs,
            new MediaFormatRequirement { ImageContainer = ImageContainer.Jpeg, VideoContainer = VideoContainer.Unknown, VideoCodec = VideoCodec.Copy },
            PreservationPolicy.BestEffort, CancellationToken.None);
        Assert.True(cleanPrep.Succeeded, cleanPrep.Failure?.Message);

        string outDir = Path.Combine(ws.RootDirectory, "heic_out");
        Directory.CreateDirectory(outDir);
        var conv = await new ImageConverter().ConvertAsync(new ImageConversionRequest
        {
            SourceArtifact = cleanPrep.Bundle!.PrimaryImage,
            TargetContainer = ImageContainer.Heic,
            TargetDirectory = outDir,
            Quality = 90,
            PreservationPolicy = PreservationPolicy.BestEffort
        }, CancellationToken.None);

        Assert.True(conv.Success, conv.ErrorMessage);
        Assert.NotNull(conv.OutputArtifact);
        var outMeta = await NativeMediaService.ReadPhotoMetadataAsync(conv.OutputArtifact!.Path, CancellationToken.None);
        Assert.NotNull(outMeta);
        Assert.Equal(sourceMeta.Fields.GetValueOrDefault(PhotoField.CameraMake), outMeta!.Fields.GetValueOrDefault(PhotoField.CameraMake));
        Assert.Equal(sourceMeta.Fields.GetValueOrDefault(PhotoField.CameraModel), outMeta.Fields.GetValueOrDefault(PhotoField.CameraModel));
        if (sourceMeta.CaptureTime.HasValue)
            Assert.Equal(sourceMeta.CaptureTime, outMeta.CaptureTime);
    }

    [Fact]
    [Trait("Category", "Synthetic")]
    public async Task VideoComposition_FreeFormItunesProperty_SameContainerPassthroughNormalizesViaNativeProbe()
    {
        using var ws = new TestFixtureWorkspace();
        // Inject a valid iTunes mdir/appl meta box containing a free-form '----' atom (which observe_target_video rejects).
        byte[] mp4WithFreeForm = InjectMoovMdirFreeFormMeta(P9TargetTestInputs.Video);
        string mp4Path = Path.Combine(ws.RootDirectory, "freeform_itunes.mp4");
        await File.WriteAllBytesAsync(mp4Path, mp4WithFreeForm);

        var probe = await NativeMediaService.TryCheckVideoNeedsTargetNormalizationAsync(mp4Path, requireMp4Ftyp: true, CancellationToken.None);
        Assert.True(probe.Succeeded, probe.Diagnostic);
        Assert.True(probe.NeedsNormalization, "Native observe_target_video probe must detect free-form '----' iTunes property.");

        string jpgPath = Path.Combine(ws.RootDirectory, "plain.jpg");
        await File.WriteAllBytesAsync(jpgPath, P9TargetTestInputs.Image);

        using var composeWs = new MediaWorkspace();
        var profile = OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4);
        var composed = await new NeutralMediaService().CreateCompositionBundleAsync(
            jpgPath, mp4Path, composeWs, profile.MediaRequirement, PreservationPolicy.BestEffort, CancellationToken.None);

        string outPath = Path.Combine(ws.RootDirectory, "composed_no_freeform.jpg");
        await StructuredTargetWriterService.WriteAsync(composed, profile, outPath, composeWs.RootDirectory, false, CancellationToken.None);
        var outFacts = await new SourceInspector().InspectAsync(outPath);
        Assert.Equal(SourceProtocol.GoogleMotionPhotoV2, outFacts.Protocol);
    }

    [Fact]
    [Trait("Category", "Synthetic")]
    public async Task VideoConversion_Mp4WithTopLevelPdinBox_BestEffortTranscodeSucceeds()
    {
        using var ws = new TestFixtureWorkspace();
        // Append a valid top-level 'pdin' box (outside {ftyp, moov, mdat, uuid, free, skip, wide}).
        // Previously display_area_policy aborted at read_metadata_bytes before reaching the BestEffort fallback (VPS FP 59360bc0ba4bb215).
        byte[] pdinBox = MakeBox("pdin", [0, 0, 0, 0, 0, 0, 0x10, 0, 0, 0, 0, 1]);
        byte[] mp4WithPdin = [.. P9TargetTestInputs.Video, .. pdinBox];
        string srcVideo = Path.Combine(ws.RootDirectory, "with_top_pdin.mp4");
        await File.WriteAllBytesAsync(srcVideo, mp4WithPdin);

        var conv = await new VideoConverter().ConvertAsync(new VideoConversionRequest
        {
            SourceArtifact = new MediaArtifact
            {
                Path = srcVideo,
                Kind = MediaArtifactKind.MotionVideo,
                ByteLength = mp4WithPdin.Length,
                VideoContainer = VideoContainer.Mp4,
                VideoCodec = VideoCodec.H264
            },
            TargetContainer = VideoContainer.Mp4,
            TargetCodec = VideoCodec.H264,
            TargetDirectory = ws.RootDirectory,
            RequireAllIntra = true,
            PreferHardwareAcceleration = false,
            PreservationPolicy = PreservationPolicy.BestEffort
        }, CancellationToken.None);

        Assert.True(conv.Success, $"Expected BestEffort transcode to recover MP4 with top-level pdin box, failed: {conv.ErrorMessage}");
        Assert.NotNull(conv.OutputArtifact);
        Assert.True(File.Exists(conv.OutputArtifact!.Path));
    }

    [Fact]
    [Trait("Category", "DerivedRealSamples")]
    public async Task BatchIdentityMerge_DiscoveryIncomplete_MalformedProtocolDuplicateCidMov_FailsClosed()
    {
        using var ws = new TestFixtureWorkspace();
        string inputDir = Path.Combine(ws.RootDirectory, "in");
        string outputDir = Path.Combine(ws.RootDirectory, "out");
        Directory.CreateDirectory(inputDir);

        string image = Path.Combine(inputDir, "IMG_0001.JPG");
        string video = Path.Combine(inputDir, "IMG_0001.MOV");
        File.Copy(TestSampleResolver.ResolveSample("苹果-双文件.JPG"), image);
        File.Copy(TestSampleResolver.ResolveSample("苹果-双文件.MOV"), video);

        // Build a duplicate-CID MOV padded past 4 MiB in moov/meta (guarantees DiscoveryIncomplete)
        // AND corrupt its MEBX still-image-time key_id to 0 so full inspection fails with Malformed/Protocol.
        // Because Malformed/Protocol does NOT prove absence of a duplicate pairing ID, scope MUST fail closed!
        byte[] movBytes = PadMoovMetaWithFreeBox(await File.ReadAllBytesAsync(video), paddingBytes: 4 * 1024 * 1024 + 65536);
        byte[] stillKey = "com.apple.quicktime.still-image-time"u8.ToArray();
        int keyIdx = movBytes.AsSpan().IndexOf(stillKey);
        Assert.True(keyIdx > 20, "Expected com.apple.quicktime.still-image-time in 苹果-双文件.MOV.");
        // Layout inside mebx/keys item: [itemSize(4)][keyId(4)][keydSize(4)]["keyd"(4)]["mdta"(4)]["com.apple.quicktime.still-image-time"]
        int keyIdOffset = keyIdx - 16;
        Assert.Equal("keyd", Encoding.ASCII.GetString(movBytes, keyIdx - 8, 4));
        movBytes[keyIdOffset] = 0; movBytes[keyIdOffset + 1] = 0; movBytes[keyIdOffset + 2] = 0; movBytes[keyIdOffset + 3] = 0;

        string badProtocolMov = Path.Combine(inputDir, "malformed_protocol_dup.MOV");
        await File.WriteAllBytesAsync(badProtocolMov, movBytes);

        var fullCheck = await new SourceInspector().InspectForDiscoveryAsync(badProtocolMov, null, CancellationToken.None);
        Assert.NotNull(fullCheck.Failure);
        Assert.Equal(SourceInspectionFailureCategory.Malformed, fullCheck.Failure!.Category);
        Assert.Equal(SourceInspectionStage.Protocol, fullCheck.Failure.Stage);

        var scope = new MergeScanOptions { InputDirectory = inputDir, Mode = PairingMode.Cid };
        var scan = await LivePhotoMergeScanService.ScanAsync(scope);
        var pair = Assert.Single(scan.Pairs);
        Assert.Contains(scan.Diagnostics, d => d.DiagnosticCode == "DiscoveryIncomplete" &&
            string.Equals(d.PrimaryPath, badProtocolMov, StringComparison.OrdinalIgnoreCase));

        var task = new MergeTaskStub
        {
            Index = 1,
            ImagePath = pair.ImagePath,
            VideoPath = pair.VideoPath,
            BaseName = pair.BaseName,
            SelectionIntent = pair.SelectionIntent,
            SelectionScope = pair.SelectionScope
        };
        var options = new LivePhotoMergeRunOptions
        {
            InputDirectory = inputDir,
            OutputDirectory = outputDir,
            OutputProfile = OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4)
        };
        var outcomes = new ConcurrentBag<ProductOperationOutcome>();
        using var pause = new ManualResetEventSlim(true);
        await LivePhotoMergeRunnerService.RunWithOutcomesAsync(
            [task], options, pause, CancellationToken.None, null,
            (_, outcome, _) => outcomes.Add(outcome));

        var result = Assert.Single(outcomes);
        Assert.Equal(ProductOperationStatus.Failed, result.Status);
        Assert.Equal("SelectionUnconfirmed", result.Diagnostic?.InsightsFault?.NativeCode);
        Assert.Empty(result.CommittedOutputs);
    }

    [Fact]
    [Trait("Category", "DerivedRealSamples")]
    public async Task EditOpenAndSave_OrphanVivoGainMapJpegWithReplacementVideo_OpensAndSavesCleanly()
    {
        using var ws = new TestFixtureWorkspace();
        using var neutralWs = new MediaWorkspace();
        var profile = OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4);

        var baseBundle = await new NeutralMediaService().CreateNeutralBundleAsync(
            TestSampleResolver.ResolveSample("vivo.jpg"), null, neutralWs,
            profile.MediaRequirement, PreservationPolicy.BestEffort);
        byte[] cleanGainMapJpeg = await File.ReadAllBytesAsync(baseBundle.PrimaryImage.Path);
        byte[] vivoJson = Encoding.UTF8.GetBytes("vivo{\"com.android.camera.livephoto\":\"VIVO_EDIT_ORPHAN_01\"}");
        Assert.True(TestVivoLegacyMetadata.TryRewriteImage(cleanGainMapJpeg, vivoJson, false, out byte[] orphanBytes, out string? rewriteErr), rewriteErr);

        string orphanPath = Path.Combine(ws.RootDirectory, "orphan_vivo_edit.jpg");
        await File.WriteAllBytesAsync(orphanPath, orphanBytes);

        // 1. EditOpenPipeline must open the standalone orphan vivo photo as NonLive instead of failing with Ambiguous/Pairing.
        using var openPipeline = new EditOpenPipeline();
        bool opened = await openPipeline.OpenMediaAsync(orphanPath, CancellationToken.None);
        Assert.True(opened, "Expected EditOpenPipeline to open orphan vivo GainMap JPEG as a NonLive still image.");
        Assert.NotNull(openPipeline.CurrentDocument);
        Assert.False(openPipeline.CurrentDocument!.IsLivePhoto);

        // 2. EditSavePipeline composing it with a replacement video must succeed and preserve GainMap!
        string plainVideo = TestSampleResolver.ResolveSample("vivo双文件.mp4");
        string outPath = Path.Combine(ws.RootDirectory, "edit_saved_vivo.jpg");
        var draft = EditDraftState.CreateInitial(openPipeline.CurrentDocument) with
        {
            ReplacedVideoPath = plainVideo,
            TargetProtocol = TargetProtocol.GoogleMotionPhotoV2,
            TargetMediaFormat = OutputMediaFormat.JpegMp4
        };
        var saveResult = await EditSavePipeline.SaveCopyAsync(new EditSaveRequest
        {
            Document = openPipeline.CurrentDocument,
            Draft = draft,
            OutputImagePath = outPath
        }, CancellationToken.None);

        Assert.True(File.Exists(saveResult.OutputImagePath));
        var finalFacts = await new SourceInspector().InspectAsync(saveResult.OutputImagePath);
        Assert.Equal(SourceProtocol.GoogleMotionPhotoV2, finalFacts.Protocol);
        Assert.True(finalFacts.GainMap?.IsPresent == true);
    }

    [Fact]
    public void TargetWriterDiagnostics_NonIoNativeFailure_ReportsTypedCategoryAndCodeWithoutBreakingIOException()
    {
        var ex = new IOException("Native target Writer create: InvalidArgument; [TargetValidation] Apple cover/sample mismatch");
        TargetWriterDiagnostics.Attach(ex, NativeResult.InvalidArgument, "create");

        var diag = ProductOutcomeCompletion.Failure(ex, ProductOperationStage.Writer);
        Assert.Equal(ProductOperationStage.Writer, diag.Stage);
        Assert.Equal(ProductFailureCategory.Inspection, diag.Category);
        Assert.NotNull(diag.InsightsFault);
        Assert.Equal("InvalidArgument", diag.InsightsFault!.Code);
        Assert.Equal("Inspection", diag.InsightsFault.Category);
        Assert.Equal("create", diag.InsightsFault.SubStage);
        Assert.Equal("Writer:TargetValidation:InvalidArgument", diag.InsightsFault.NativeCode);

        var internalEx = new IOException("Native target Writer commit: InternalError; stage error");
        TargetWriterDiagnostics.Attach(internalEx, NativeResult.InternalError, "commit");
        var internalDiag = ProductOutcomeCompletion.Failure(internalEx, ProductOperationStage.Writer);
        Assert.Equal(ProductFailureCategory.Internal, internalDiag.Category);
        Assert.Equal("InternalError", internalDiag.InsightsFault!.Code);
        Assert.Equal("Writer:commit:InternalError", internalDiag.InsightsFault.NativeCode);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Split_DualFileTargetProfileOverwriteExisting_RefusesOverwritingSourceCompanion()
    {
        using var ws = new TestFixtureWorkspace();
        string image = Path.Combine(ws.RootDirectory, "same.JPG");
        string video = Path.Combine(ws.RootDirectory, "same.MOV");
        File.Copy(TestSampleResolver.ResolveSample("苹果-双文件.JPG"), image);
        File.Copy(TestSampleResolver.ResolveSample("苹果-双文件.MOV"), video);
        byte[] originalVideoBytes = await File.ReadAllBytesAsync(video);

        // Primary output is same.HEIC (different from same.JPG), while companion output is same.MOV (matches source!).
        var result = await LivePhotoSplitService.SplitWithOutcomeAsync(
            image, ws.RootDirectory, SplitMediaFormat.AppleHeicMov, CancellationToken.None,
            outputBaseName: "same", overwriteExisting: true, secondaryPath: video);

        Assert.False(result.IsSuccess);
        Assert.Equal(ProductOperationStatus.Failed, result.Status);
        Assert.Equal("CompanionOverwriteRefused", result.Diagnostic?.InsightsFault?.NativeCode);
        Assert.Empty(result.CommittedOutputs);
        Assert.Equal(originalVideoBytes, await File.ReadAllBytesAsync(video));
    }

    private sealed class RecordingGeometryContext : IGeometryContext
    {
        public int FigureCount { get; private set; }
        public int LineCount { get; private set; }
        public void ArcTo(Point point, Size size, double rotationAngle, bool isLargeArc, SweepDirection sweepDirection, bool isStroked = true) { }
        public void BeginFigure(Point startPoint, bool isFilled = true) => FigureCount++;
        public void CubicBezierTo(Point controlPoint1, Point controlPoint2, Point endPoint, bool isStroked = true) { }
        public void QuadraticBezierTo(Point controlPoint, Point endPoint, bool isStroked = true) { }
        public void LineTo(Point point, bool isStroked = true) => LineCount++;
        public void EndFigure(bool isClosed) { }
        public void SetFillRule(FillRule fillRule) { }
        public void Dispose() { }
    }

    private sealed class DeferredUiDispatcher : IUiDispatcher
    {
        public Queue<Action> Pending { get; } = new();
        public int TotalPosted { get; private set; }
        public bool CheckAccess() => false;
        public void Post(Action action)
        {
            TotalPosted++;
            Pending.Enqueue(action);
        }
        public Task InvokeAsync(Action action)
        {
            Post(action);
            return Task.CompletedTask;
        }
        public Task<T> InvokeAsync<T>(Func<T> func) => Task.FromResult(func());
    }

    [Theory]
    [InlineData("ru-RU")]
    [InlineData("de-DE")]
    [InlineData("fr-FR")]
    public void OverlayArrowGeometryFormatter_UnderCommaDecimalCultures_ParsesThroughAvaloniaPathMarkupParser(string cultureName)
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(cultureName);
            foreach (OverlayArrowSide side in Enum.GetValues<OverlayArrowSide>())
            {
                foreach (var (depth, baseLen) in new[] { (6.0, 12.0), (6.5, 13.0) })
                {
                    var (fillPath, strokePath) = OverlayArrowGeometryFormatter.Format(side, depth, baseLen);
                    Assert.DoesNotContain(",5", fillPath, StringComparison.Ordinal);
                    Assert.DoesNotContain(",5", strokePath, StringComparison.Ordinal);

                    using var fillCtx = new RecordingGeometryContext();
                    using (var parser = new PathMarkupParser(fillCtx))
                        parser.Parse(fillPath);
                    Assert.Equal(1, fillCtx.FigureCount);
                    Assert.True(fillCtx.LineCount >= 2);

                    using var strokeCtx = new RecordingGeometryContext();
                    using (var parser = new PathMarkupParser(strokeCtx))
                        parser.Parse(strokePath);
                    Assert.Equal(1, strokeCtx.FigureCount);
                    Assert.True(strokeCtx.LineCount >= 2);
                }
            }

            // Prove Avalonia's PathMarkupParser genuinely rejects comma-decimal syntax from the original bug.
            using var brokenCtx = new RecordingGeometryContext();
            using var brokenParser = new PathMarkupParser(brokenCtx);
            Assert.ThrowsAny<Exception>(() => brokenParser.Parse("M 0,5, 0 L 6,5, 6 L 0,5, 12"));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void EditViewModel_Cleanup_DisposesSafelyAndSuppressesQueuedUiAndEventCallbacks()
    {
        var dispatcher = new DeferredUiDispatcher();
        using var vm = new EditViewModel(dispatcher);
        var notifier = (IEditExportProgressNotifier)vm;

        int postCleanupPropertyChanges = 0;
        bool cleanupDone = false;
        vm.PropertyChanged += (_, _) =>
        {
            if (cleanupDone) postCleanupPropertyChanges++;
        };

        // Queue UI callbacks BEFORE Cleanup() (simulating in-flight background completions).
        notifier.NotifyGuardError("queued-before-cleanup");
        notifier.NotifyFinalize();
        Assert.True(dispatcher.Pending.Count >= 2, "Expected deferred UI callbacks queued before Cleanup().");

        // Cleanup must be safe and idempotent.
        vm.Cleanup();
        cleanupDone = true;
        vm.Cleanup();

        // Drain all pre-cleanup queued UI actions AFTER disposal: must not throw ObjectDisposedException or mutate VM.
        while (dispatcher.Pending.Count > 0)
            dispatcher.Pending.Dequeue().Invoke();
        Assert.Equal(0, postCleanupPropertyChanges);

        // Post-cleanup notifications and global/language events must not enqueue or mutate disposed EditViewModel.
        int postedBefore = dispatcher.TotalPosted;
        notifier.NotifyGuardError("after-cleanup");
        notifier.NotifyFinalize();
        Assert.Equal(postedBefore, dispatcher.TotalPosted);
        Assert.Equal(0, postCleanupPropertyChanges);
    }

    [Fact]
    [Trait("Category", "DerivedRealSamples")]
    public async Task BatchIdentityMerge_DiscoveryIncomplete_TruncatedDuplicateCidMov_FailsClosed()
    {
        using var ws = new TestFixtureWorkspace();
        string inputDir = Path.Combine(ws.RootDirectory, "in");
        string outputDir = Path.Combine(ws.RootDirectory, "out");
        Directory.CreateDirectory(inputDir);

        string image = Path.Combine(inputDir, "IMG_0001.JPG");
        string video = Path.Combine(inputDir, "IMG_0001.MOV");
        File.Copy(TestSampleResolver.ResolveSample("苹果-双文件.JPG"), image);
        File.Copy(TestSampleResolver.ResolveSample("苹果-双文件.MOV"), video);

        // Append a truncated trailing 'free' box (declares 1024 bytes, only 24 bytes present) to a
        // copy of the valid duplicate-CID MOV. Fast discovery emits DiscoveryIncomplete and suppresses
        // the colliding CID; authoritative inspection fails with (Malformed, Container, Capability=0).
        // Because the file still holds a colliding CID before the truncation point, scope MUST fail closed!
        byte[] movBytes = await File.ReadAllBytesAsync(video);
        byte[] truncatedTail = new byte[24];
        BinaryPrimitives.WriteUInt32BigEndian(truncatedTail.AsSpan(0, 4), 1024u);
        Encoding.ASCII.GetBytes("free").CopyTo(truncatedTail, 4);
        string truncatedDupMov = Path.Combine(inputDir, "truncated_dup_cid.MOV");
        await File.WriteAllBytesAsync(truncatedDupMov, [.. movBytes, .. truncatedTail]);

        var fullCheck = await new SourceInspector().InspectForDiscoveryAsync(truncatedDupMov, null, CancellationToken.None);
        Assert.NotNull(fullCheck.Failure);
        Assert.Equal(SourceInspectionFailureCategory.Malformed, fullCheck.Failure!.Category);
        Assert.Equal(SourceInspectionStage.Container, fullCheck.Failure.Stage);
        Assert.Equal(0u, fullCheck.Failure.Capability);

        var scope = new MergeScanOptions { InputDirectory = inputDir, Mode = PairingMode.Cid };
        var scan = await LivePhotoMergeScanService.ScanAsync(scope);
        var pair = Assert.Single(scan.Pairs);
        Assert.Contains(scan.Diagnostics, d => d.DiagnosticCode == "DiscoveryIncomplete" &&
            string.Equals(d.PrimaryPath, truncatedDupMov, StringComparison.OrdinalIgnoreCase));

        var task = new MergeTaskStub
        {
            Index = 1,
            ImagePath = pair.ImagePath,
            VideoPath = pair.VideoPath,
            BaseName = pair.BaseName,
            SelectionIntent = pair.SelectionIntent,
            SelectionScope = pair.SelectionScope
        };
        var options = new LivePhotoMergeRunOptions
        {
            InputDirectory = inputDir,
            OutputDirectory = outputDir,
            OutputProfile = OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4)
        };
        var outcomes = new ConcurrentBag<ProductOperationOutcome>();
        using var pause = new ManualResetEventSlim(true);
        await LivePhotoMergeRunnerService.RunWithOutcomesAsync(
            [task], options, pause, CancellationToken.None, null,
            (_, outcome, _) => outcomes.Add(outcome));

        var result = Assert.Single(outcomes);
        Assert.Equal(ProductOperationStatus.Failed, result.Status);
        Assert.Equal("SelectionUnconfirmed", result.Diagnostic?.InsightsFault?.NativeCode);
        Assert.Empty(result.CommittedOutputs);
    }

    [Fact]
    [Trait("Category", "DerivedRealSamples")]
    public async Task BatchIdentityMerge_DiscoveryIncomplete_TruncatedDuplicateCidJpeg_FailsClosed()
    {
        using var ws = new TestFixtureWorkspace();
        string inputDir = Path.Combine(ws.RootDirectory, "in");
        string outputDir = Path.Combine(ws.RootDirectory, "out");
        Directory.CreateDirectory(inputDir);

        string image = Path.Combine(inputDir, "IMG_0001.JPG");
        string video = Path.Combine(inputDir, "IMG_0001.MOV");
        File.Copy(TestSampleResolver.ResolveSample("苹果-双文件.JPG"), image);
        File.Copy(TestSampleResolver.ResolveSample("苹果-双文件.MOV"), video);

        // Truncate the duplicate-CID JPEG inside its header segments after APP1 Exif CID (before SOS FF DA),
        // so fast discovery hits incomplete=true and suppresses the colliding CID (emitting DiscoveryIncomplete),
        // while full inspection fails with (Malformed, Container, Capability=0). Scope MUST fail closed!
        byte[] jpgBytes = await File.ReadAllBytesAsync(image);
        int p = 2;
        int truncateAt = -1;
        while (p + 4 <= jpgBytes.Length && jpgBytes[p] == 0xFF)
        {
            byte marker = jpgBytes[p + 1];
            if (marker == 0xDA) { truncateAt = p - 2; break; } // truncate inside the segment immediately preceding SOS
            int segLen = (jpgBytes[p + 2] << 8) | jpgBytes[p + 3];
            p += 2 + segLen;
        }
        Assert.True(truncateAt > 64, "Expected SOS marker after JPEG header segments.");
        string truncatedDupJpg = Path.Combine(inputDir, "truncated_dup_cid.JPG");
        await File.WriteAllBytesAsync(truncatedDupJpg, jpgBytes[..truncateAt]);

        var fullCheck = await new SourceInspector().InspectForDiscoveryAsync(truncatedDupJpg, null, CancellationToken.None);
        Assert.NotNull(fullCheck.Failure);
        Assert.Equal(SourceInspectionFailureCategory.Malformed, fullCheck.Failure!.Category);
        Assert.Equal(SourceInspectionStage.Container, fullCheck.Failure.Stage);
        Assert.Equal(0u, fullCheck.Failure.Capability);

        var scope = new MergeScanOptions { InputDirectory = inputDir, Mode = PairingMode.Cid };
        var scan = await LivePhotoMergeScanService.ScanAsync(scope);
        var pair = Assert.Single(scan.Pairs);
        Assert.Contains(scan.Diagnostics, d => d.DiagnosticCode == "DiscoveryIncomplete" &&
            string.Equals(d.PrimaryPath, truncatedDupJpg, StringComparison.OrdinalIgnoreCase));

        var task = new MergeTaskStub
        {
            Index = 1,
            ImagePath = pair.ImagePath,
            VideoPath = pair.VideoPath,
            BaseName = pair.BaseName,
            SelectionIntent = pair.SelectionIntent,
            SelectionScope = pair.SelectionScope
        };
        var options = new LivePhotoMergeRunOptions
        {
            InputDirectory = inputDir,
            OutputDirectory = outputDir,
            OutputProfile = OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4)
        };
        var outcomes = new ConcurrentBag<ProductOperationOutcome>();
        using var pause = new ManualResetEventSlim(true);
        await LivePhotoMergeRunnerService.RunWithOutcomesAsync(
            [task], options, pause, CancellationToken.None, null,
            (_, outcome, _) => outcomes.Add(outcome));

        var result = Assert.Single(outcomes);
        Assert.Equal(ProductOperationStatus.Failed, result.Status);
        Assert.Equal("SelectionUnconfirmed", result.Diagnostic?.InsightsFault?.NativeCode);
        Assert.Empty(result.CommittedOutputs);
    }

    [Fact]
    [Trait("Category", "DerivedRealSamples")]
    public async Task EditVideoFrames_ExternalAudioTailPastEofAndFractionalLastSample_SucceedsWhileInvalidFailsClosed()
    {
        using var ws = new TestFixtureWorkspace();
        // Silent main video causes AudioSpanAssembler to open a 48000 Hz stereo encoder for external audio spans.
        string silentMainVideo = Path.Combine(ws.RootDirectory, "silent_main.mp4");
        await File.WriteAllBytesAsync(silentMainVideo, P9TargetTestInputs.Video);
        string realMovWithAudio = TestSampleResolver.ResolveSample("苹果-双文件.MOV");

        // Deterministic 44100 Hz PCM16 (sowt) MOV with exactly 1000 samples (ratio = 44100/48000 = 0.91875):
        //   StartUs = 22_667 -> first_sample = 1088 -> pos = 1088 * 0.91875 = 999.6 in [cursor-1, cursor) = [999, 1000).
        //   The main linear-interpolation loop yields produced == 0, requiring end-of-stream hold + silence pad.
        //   StartUs = 500_000 -> well past 22.67ms audio EOF -> produced == 0, requiring clean silence pad.
        string shortAudioMov = Path.Combine(ws.RootDirectory, "short_1000samples_44100.mov");
        await File.WriteAllBytesAsync(shortAudioMov, BuildPcm16MonoMov(sampleRate: 44100, sampleCount: 1000, fillValue: 12000));

        string emptyAudioMov = Path.Combine(ws.RootDirectory, "empty_0samples.mov");
        await File.WriteAllBytesAsync(emptyAudioMov, BuildPcm16MonoMov(sampleRate: 44100, sampleCount: 0, fillValue: 0));

        string corruptAudio = Path.Combine(ws.RootDirectory, "corrupt.mov");
        await File.WriteAllTextAsync(corruptAudio, "not valid media bytes");

        var editOptions = new NativeMediaService.EditVideoOptions
        {
            TargetContainer = VideoContainer.Mp4,
            TargetCodec = VideoCodec.H264,
            PreferHardware = false,
            RemoveAudio = false
        };

        // 1. External 44.1kHz PCM16 MOV starting strictly inside the final fractional sample [999, 1000) + tail past EOF.
        // Include TimelineVideoSegment so video_sidecar enters the EDL timeline path and executes AudioSpanAssembler::append_external_audio.
        string pcmTailOut = Path.Combine(ws.RootDirectory, "pcm_tail_ok.mp4");
        var pcmTailAttempt = await NativeMediaService.TryEditVideoFramesAsync(
            silentMainVideo,
            pcmTailOut,
            editOptions,
            [
                new NativeMediaService.EditVideoFrameOp(
                    NativeMediaService.EditVideoFrameOpKind.TimelineVideoSegment,
                    FrameIndex: 0,
                    DurationUs: 500_000,
                    StartUs: 0),
                new NativeMediaService.EditVideoFrameOp(
                    NativeMediaService.EditVideoFrameOpKind.TimelineAudioSegment,
                    FrameIndex: 0,
                    DurationUs: 250_000,
                    ImagePath: shortAudioMov,
                    StartUs: 22_667,
                    VolumePercent: 100,
                    IsSilenceOrMuted: false),
                new NativeMediaService.EditVideoFrameOp(
                    NativeMediaService.EditVideoFrameOpKind.TimelineAudioSegment,
                    FrameIndex: 0,
                    DurationUs: 250_000,
                    ImagePath: shortAudioMov,
                    StartUs: 500_000,
                    VolumePercent: 100,
                    IsSilenceOrMuted: false)
            ]);
        Assert.True(pcmTailAttempt.Succeeded, $"Expected fractional last-sample and past-EOF external audio spans to succeed, failed: {pcmTailAttempt.Diagnostic}");
        Assert.True(pcmTailAttempt.Output!.HasAudio);
        Assert.True(File.Exists(pcmTailOut));

        // 2. Real phone MOV external clip whose audio span begins past the MOV's audio EOF.
        string movTailOut = Path.Combine(ws.RootDirectory, "mov_tail_ok.mp4");
        var movTailAttempt = await NativeMediaService.TryEditVideoFramesAsync(
            silentMainVideo,
            movTailOut,
            editOptions,
            [
                new NativeMediaService.EditVideoFrameOp(
                    NativeMediaService.EditVideoFrameOpKind.TimelineVideoSegment,
                    FrameIndex: 0,
                    DurationUs: 300_000,
                    StartUs: 0),
                new NativeMediaService.EditVideoFrameOp(
                    NativeMediaService.EditVideoFrameOpKind.TimelineAudioSegment,
                    FrameIndex: 0,
                    DurationUs: 300_000,
                    ImagePath: realMovWithAudio,
                    StartUs: 20_000_000,
                    VolumePercent: 100,
                    IsSilenceOrMuted: false)
            ]);
        Assert.True(movTailAttempt.Succeeded, $"Expected real MOV tail-trimmed external audio span past EOF to succeed, failed: {movTailAttempt.Diagnostic}");
        Assert.True(movTailAttempt.Output!.HasAudio);
        Assert.True(File.Exists(movTailOut));

        // 3. Negative fail-closed controls: corrupt file, silent video (no audio stream), and 0-sample MOV MUST still fail!
        foreach (string badSource in new[] { corruptAudio, silentMainVideo, emptyAudioMov })
        {
            string badOut = Path.Combine(ws.RootDirectory, $"bad_{Path.GetFileNameWithoutExtension(badSource)}.mp4");
            var badAttempt = await NativeMediaService.TryEditVideoFramesAsync(
                silentMainVideo,
                badOut,
                editOptions,
                [
                    new NativeMediaService.EditVideoFrameOp(
                        NativeMediaService.EditVideoFrameOpKind.TimelineVideoSegment,
                        FrameIndex: 0,
                        DurationUs: 250_000,
                        StartUs: 0),
                    new NativeMediaService.EditVideoFrameOp(
                        NativeMediaService.EditVideoFrameOpKind.TimelineAudioSegment,
                        FrameIndex: 0,
                        DurationUs: 250_000,
                        ImagePath: badSource,
                        StartUs: 0,
                        VolumePercent: 100,
                        IsSilenceOrMuted: false)
                ]);
            Assert.False(badAttempt.Succeeded, $"Expected invalid/empty external audio source '{Path.GetFileName(badSource)}' to fail closed.");
        }
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Split_DualFileTargetProfileOverwriteExisting_HardlinkToSourceCompanion_RefusesOverwrite()
    {
        using var ws = new TestFixtureWorkspace();
        string srcDir = Path.Combine(ws.RootDirectory, "src");
        string outDir = Path.Combine(ws.RootDirectory, "out");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(outDir);

        string image = Path.Combine(srcDir, "clip.JPG");
        string video = Path.Combine(srcDir, "clip.MOV");
        File.Copy(TestSampleResolver.ResolveSample("苹果-双文件.JPG"), image);
        File.Copy(TestSampleResolver.ResolveSample("苹果-双文件.MOV"), video);
        byte[] originalVideoBytes = await File.ReadAllBytesAsync(video);

        // Create an NTFS hardlink in outDir pointing to the source companion video.
        string hardlinkCompanion = Path.Combine(outDir, "alias.MOV");
        Assert.True(CreateHardLinkW(hardlinkCompanion, video, nint.Zero), "Failed to create NTFS hardlink in test workspace.");

        var result = await LivePhotoSplitService.SplitWithOutcomeAsync(
            image, outDir, SplitMediaFormat.AppleHeicMov, CancellationToken.None,
            outputBaseName: "alias", overwriteExisting: true, secondaryPath: video);

        Assert.False(result.IsSuccess);
        Assert.Equal(ProductOperationStatus.Failed, result.Status);
        Assert.Equal("CompanionOverwriteRefused", result.Diagnostic?.InsightsFault?.NativeCode);
        Assert.Empty(result.CommittedOutputs);
        Assert.Equal(originalVideoBytes, await File.ReadAllBytesAsync(video));
    }

    [Fact]
    [Trait("Category", "DerivedRealSamples")]
    public async Task ImageConversion_Orientation1WithRotatedCorruptIfd1Thumbnail_UnlinksAndStripsIfd1WhilePreservingExif()
    {
        using var ws = new TestFixtureWorkspace();
        // Start from a real JPEG pixel stream and inject EXIF with:
        //   IFD0: Make="TestCam", Orientation=1, ExifIFD(DateTimeOriginal="2026:01:02 03:04:05"), nextIFD -> IFD1
        //   IFD1: Orientation=6 (rotated) + 0x0201/0x0202 -> corrupt non-JPEG bytes DE AD BE EF.
        byte[] cleanJpeg = await File.ReadAllBytesAsync(TestSampleResolver.ResolveSample("苹果-双文件.JPG"));
        byte[] badIfd1Jpeg = InjectExifApp1Bytes(cleanJpeg, BuildExifWithOrientation1AndBadIfd1("TestCam", "2026:01:02 03:04:05"));
        string inputJpg = Path.Combine(ws.RootDirectory, "bad_ifd1_ori1.jpg");
        string outDir = Path.Combine(ws.RootDirectory, "out_heic");
        Directory.CreateDirectory(outDir);
        await File.WriteAllBytesAsync(inputJpg, badIfd1Jpeg);

        string outputHeic = await HeicConverterService.ConvertToHeicAsync(inputJpg, outDir, CancellationToken.None);
        Assert.True(File.Exists(outputHeic));

        byte[] heicBytes = await File.ReadAllBytesAsync(outputHeic);
        // Locate embedded TIFF payload inside HEIC Exif item (ISO 23008-12 stores 4-byte offset 0 + raw TIFF "MM\0*\0\0\0\x08").
        byte[] tiffHeader = [0x4D, 0x4D, 0x00, 0x2A, 0x00, 0x00, 0x00, 0x08];
        int tiffStart = heicBytes.AsSpan().IndexOf(tiffHeader);
        Assert.True(tiffStart >= 0, "Expected preserved EXIF TIFF payload inside published HEIC.");
        uint ifd0Offset = BinaryPrimitives.ReadUInt32BigEndian(heicBytes.AsSpan(tiffStart + 4, 4));
        ushort ifd0Count = BinaryPrimitives.ReadUInt16BigEndian(heicBytes.AsSpan(tiffStart + (int)ifd0Offset, 2));
        int nextIfdPos = tiffStart + (int)ifd0Offset + 2 + ifd0Count * 12;
        uint nextIfd = BinaryPrimitives.ReadUInt32BigEndian(heicBytes.AsSpan(nextIfdPos, 4));

        // IFD1 MUST be unlinked (nextIFD == 0), main EXIF tags preserved, and corrupt DEADBEEF bytes stripped!
        Assert.Equal(0u, nextIfd);
        Assert.True(heicBytes.AsSpan(tiffStart).IndexOf("TestCam\0"u8) >= 0, "Expected IFD0 Make preserved.");
        Assert.True(heicBytes.AsSpan(tiffStart).IndexOf("2026:01:02 03:04:05\0"u8) >= 0, "Expected ExifIFD DateTimeOriginal preserved.");
        Assert.True(heicBytes.AsSpan(tiffStart, Math.Min(256, heicBytes.Length - tiffStart)).IndexOf(new byte[] { 0xDE, 0xAD, 0xBE, 0xEF }) < 0,
            "Corrupt IFD1 thumbnail bytes (DEADBEEF) must be stripped from output EXIF.");
    }

    [Fact]
    [Trait("Category", "DerivedRealSamples")]
    public async Task IsobmffTrackAssembly_StageWithEmptyZeroSampleAudioShell_StripsShellPreservesMetadataAndHandlesIdCollision()
    {
        using var ws = new TestFixtureWorkspace();
        string rawMov = TestSampleResolver.ResolveSample("苹果-双文件.MOV");
        string plainJpg = Path.Combine(ws.RootDirectory, "plain.jpg");
        await File.WriteAllBytesAsync(plainJpg, P9TargetTestInputs.Image);

        // Obtain the real Neutral-cleaned source MOV (contract of preserve_isobmff_additional_tracks:
        // source is the cleaned Neutral movie carrying com.apple.quicktime.make + sibling meta track).
        using var cleanWs = new MediaWorkspace();
        var movProfile = OutputProfile.Create(TargetProtocol.AppleLivePhoto, OutputMediaFormat.JpegMov);
        var cleanBundle = await new NeutralMediaService().CreateCompositionBundleAsync(
            plainJpg, rawMov, cleanWs, movProfile.MediaRequirement, PreservationPolicy.BestEffort, CancellationToken.None);
        string sourceMov = cleanBundle.MotionVideo!.Path;
        byte[] sourceBytes = await File.ReadAllBytesAsync(sourceMov);
        Assert.True(sourceBytes.AsSpan().IndexOf("com.apple.quicktime.make"u8) >= 0, "Expected com.apple.quicktime.make in cleaned source MOV.");

        // Produce a clean 2-track (vide + soun) stage MOV via minimal-libav editor transcode.
        string cleanStagePath = Path.Combine(ws.RootDirectory, "stage_clean.mov");
        var stageEdit = await NativeMediaService.TryEditVideoAsync(
            sourceMov,
            cleanStagePath,
            new NativeMediaService.EditVideoOptions
            {
                TargetContainer = VideoContainer.Mov,
                TargetCodec = VideoCodec.H264,
                PreferHardware = false,
                RemoveAudio = false
            });
        Assert.True(stageEdit.Succeeded, $"Expected clean stage MOV creation to succeed: {stageEdit.Diagnostic}");
        byte[] cleanStageBytes = await File.ReadAllBytesAsync(cleanStagePath);

        // Test BOTH:
        //   Case 1: empty 0-sample soun shell appended with non-colliding track_id=99
        //   Case 2: stage tracks renumbered to (10, 11) and empty 0-sample soun shell prepended FIRST
        //           with track_id=1 (colliding with source sv->track_id=1 when assign_id runs!).
        foreach (var (label, shellTrackId, prependFirst, renumberStageTracks) in new[]
        {
            ("non_colliding_99", 99u, false, false),
            ("colliding_id_1_first", 1u, true, true)
        })
        {
            byte[] baseStage = renumberStageTracks ? OffsetMoovTrackIds(cleanStageBytes, delta: 9u) : cleanStageBytes;
            byte[] stageWithEmptyShell = InjectEmptyZeroSampleAudioTrakIntoMoov(baseStage, shellTrackId, prependFirst);
            byte[] assembled = CallTestPreserveIsobmffAdditionalTracks(sourceBytes, stageWithEmptyShell, rotation: 0u);
            Assert.True(assembled.Length > 0, $"Case {label}: preserve_isobmff_additional_tracks must succeed when stage contains an empty 0-sample soun shell.");

            // Must preserve source movie metadata and sibling meta track.
            Assert.True(assembled.AsSpan().IndexOf("com.apple.quicktime.make"u8) >= 0, $"Case {label}: expected source movie metadata preserved.");
            Assert.True(assembled.AsSpan().IndexOf("meta"u8) >= 0, $"Case {label}: expected sibling meta track preserved.");

            // Verify every trak in assembled output has unique track_id and zero empty 0-sample soun shells remain.
            var (trackIds, emptySounCount) = InspectMoovTracks(assembled);
            Assert.Equal(0, emptySounCount);
            Assert.Equal(trackIds.Count, trackIds.Distinct().Count());
            Assert.True(trackIds.Count >= 2, $"Case {label}: expected vide + soun (plus any kept sibling) tracks.");

            // Verify assembled MOV passes production Native normalization probe AND full SourceInspector validation.
            string assembledPath = Path.Combine(ws.RootDirectory, $"assembled_{label}.mov");
            await File.WriteAllBytesAsync(assembledPath, assembled);
            var normProbe = await NativeMediaService.TryCheckVideoNeedsTargetNormalizationAsync(assembledPath, requireMp4Ftyp: false, CancellationToken.None);
            Assert.True(normProbe.Succeeded, $"Case {label}: probe failed: {normProbe.Diagnostic}");
            Assert.False(normProbe.NeedsNormalization, $"Case {label}: assembled MOV should already be target-compatible (no normalization needed).");
            var inspected = await new SourceInspector().InspectForDiscoveryAsync(assembledPath, null, CancellationToken.None);
            Assert.NotNull(inspected.Facts);
        }

        // Case 3 (fail-closed): corrupt non-empty soun track (media_duration > 0, bad stco) in source OR stage MUST fail closed!
        byte[] sourceWithCorruptSoun = InjectCorruptAudioTrakIntoMoov(sourceBytes, trackId: 98u);
        NativeResult corruptSourceRes = PreserveIsobmffAdditionalTracksTest(
            sourceWithCorruptSoun, (nuint)sourceWithCorruptSoun.Length,
            cleanStageBytes, (nuint)cleanStageBytes.Length,
            0u, null, 0, out nuint corruptSourceOutSize);
        Assert.Equal(NativeResult.InvalidArgument, corruptSourceRes);
        Assert.Equal((nuint)0, corruptSourceOutSize);

        byte[] stageWithCorruptSoun = InjectCorruptAudioTrakIntoMoov(cleanStageBytes, trackId: 98u);
        NativeResult corruptStageRes = PreserveIsobmffAdditionalTracksTest(
            sourceBytes, (nuint)sourceBytes.Length,
            stageWithCorruptSoun, (nuint)stageWithCorruptSoun.Length,
            0u, null, 0, out nuint corruptStageOutSize);
        Assert.Equal(NativeResult.InvalidArgument, corruptStageRes);
        Assert.Equal((nuint)0, corruptStageOutSize);

        // Case 4 (stage pre-existing stale tref): stage vide track carries a dangling tref -> must be stripped cleanly!
        byte[] stageWithStaleTref = InjectStaleTrefIntoVideoTrak(cleanStageBytes, targetTrackId: 99u);
        byte[] assembledNoStaleTref = CallTestPreserveIsobmffAdditionalTracks(sourceBytes, stageWithStaleTref, rotation: 0u);
        Assert.True(assembledNoStaleTref.AsSpan().IndexOf("com.apple.quicktime.make"u8) >= 0);
        string noStaleTrefPath = Path.Combine(ws.RootDirectory, "assembled_no_stale_tref.mov");
        await File.WriteAllBytesAsync(noStaleTrefPath, assembledNoStaleTref);
        var noStaleProbe = await NativeMediaService.TryCheckVideoNeedsTargetNormalizationAsync(noStaleTrefPath, requireMp4Ftyp: false, CancellationToken.None);
        Assert.True(noStaleProbe.Succeeded, $"Stale-tref stage probe failed: {noStaleProbe.Diagnostic}");
        Assert.False(noStaleProbe.NeedsNormalization, "Assembled MOV after stripping stale stage tref must be target-compatible.");
    }

    [Fact]
    [Trait("Category", "DerivedRealSamples")]
    public async Task ImageConversion_ExifWithoutOrientationTagAndBadIfd1_SucceedsAndStripsIfd1WhilePreservingExif()
    {
        using var ws = new TestFixtureWorkspace();
        // Valid EXIF omitting tag 0x0112 (defaults to orientation 1 per EXIF spec) + rotated/corrupt IFD1 thumbnail.
        byte[] cleanJpeg = await File.ReadAllBytesAsync(TestSampleResolver.ResolveSample("苹果-双文件.JPG"));
        byte[] jpegNoOriBadIfd1 = InjectExifApp1Bytes(cleanJpeg, BuildExifWithoutOrientationTagAndBadIfd1("NoOriTagCam", "2026:02:03 04:05:06"));
        string inputJpg = Path.Combine(ws.RootDirectory, "no_ori_tag_bad_ifd1.jpg");
        string outDir = Path.Combine(ws.RootDirectory, "out_heic");
        Directory.CreateDirectory(outDir);
        await File.WriteAllBytesAsync(inputJpg, jpegNoOriBadIfd1);

        string outputHeic = await HeicConverterService.ConvertToHeicAsync(inputJpg, outDir, CancellationToken.None);
        Assert.True(File.Exists(outputHeic));

        byte[] heicBytes = await File.ReadAllBytesAsync(outputHeic);
        byte[] tiffHeader = [0x4D, 0x4D, 0x00, 0x2A, 0x00, 0x00, 0x00, 0x08];
        int tiffStart = heicBytes.AsSpan().IndexOf(tiffHeader);
        Assert.True(tiffStart >= 0, "Expected preserved EXIF TIFF payload inside published HEIC.");
        uint ifd0Offset = BinaryPrimitives.ReadUInt32BigEndian(heicBytes.AsSpan(tiffStart + 4, 4));
        ushort ifd0Count = BinaryPrimitives.ReadUInt16BigEndian(heicBytes.AsSpan(tiffStart + (int)ifd0Offset, 2));
        int nextIfdPos = tiffStart + (int)ifd0Offset + 2 + ifd0Count * 12;
        uint nextIfd = BinaryPrimitives.ReadUInt32BigEndian(heicBytes.AsSpan(nextIfdPos, 4));

        Assert.Equal(0u, nextIfd);
        Assert.True(heicBytes.AsSpan(tiffStart).IndexOf("NoOriTagCam\0"u8) >= 0, "Expected IFD0 Make preserved.");
        Assert.True(heicBytes.AsSpan(tiffStart).IndexOf("2026:02:03 04:05:06\0"u8) >= 0, "Expected ExifIFD DateTimeOriginal preserved.");
        Assert.True(heicBytes.AsSpan(tiffStart, Math.Min(256, heicBytes.Length - tiffStart)).IndexOf(new byte[] { 0xDE, 0xAD, 0xBE, 0xEF }) < 0,
            "Corrupt IFD1 thumbnail bytes (DEADBEEF) must be stripped from output EXIF.");
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task MergeAndSplit_CaptureSourceAction_DefaultsToTrueAndRespectsExplicitFalseOptOut()
    {
        using var ws = new TestFixtureWorkspace();
        string image = Path.Combine(ws.RootDirectory, "pair.JPG");
        string video = Path.Combine(ws.RootDirectory, "pair.MOV");
        File.Copy(TestSampleResolver.ResolveSample("苹果-双文件.JPG"), image);
        File.Copy(TestSampleResolver.ResolveSample("苹果-双文件.MOV"), video);

        string mergeDefaultOut = Path.Combine(ws.RootDirectory, "merge_default");
        var defaultMerge = await LivePhotoMergeRunnerService.ProcessSinglePairWithOutcomeAsync(
            image, video, "out", 1,
            new LivePhotoMergeRunOptions
            {
                OutputDirectory = mergeDefaultOut,
                OutputProfile = OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4)
            },
            CancellationToken.None);
        Assert.Equal(ProductOperationStatus.Success, defaultMerge.Status);
        Assert.NotNull(defaultMerge.SourceActionGuard);

        string mergeOptOut = Path.Combine(ws.RootDirectory, "merge_optout");
        var optOutMerge = await LivePhotoMergeRunnerService.ProcessSinglePairWithOutcomeAsync(
            image, video, "out", 1,
            new LivePhotoMergeRunOptions
            {
                OutputDirectory = mergeOptOut,
                OutputProfile = OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4),
                CaptureSourceAction = false
            },
            CancellationToken.None);
        Assert.Equal(ProductOperationStatus.Success, optOutMerge.Status);
        Assert.Null(optOutMerge.SourceActionGuard);

        string splitDefaultOut = Path.Combine(ws.RootDirectory, "split_default");
        var defaultSplit = await LivePhotoSplitService.SplitWithOutcomeAsync(
            image, splitDefaultOut, SplitMediaFormat.KeepSource, CancellationToken.None, secondaryPath: video);
        Assert.Equal(ProductOperationStatus.Success, defaultSplit.Status);
        Assert.NotNull(defaultSplit.SourceActionGuard);

        string splitOptOut = Path.Combine(ws.RootDirectory, "split_optout");
        var optOutSplit = await LivePhotoSplitService.SplitWithOutcomeAsync(
            image, splitOptOut, SplitMediaFormat.KeepSource, CancellationToken.None, secondaryPath: video, captureSourceAction: false);
        Assert.Equal(ProductOperationStatus.Success, optOutSplit.Status);
        Assert.Null(optOutSplit.SourceActionGuard);
    }

    private static byte[] BuildExifWithoutOrientationTagAndBadIfd1(string make, string dateTimeOriginal)
    {
        byte[] makeBytes = Encoding.ASCII.GetBytes(make + "\0");
        byte[] dtBytes = Encoding.ASCII.GetBytes(dateTimeOriginal + "\0");
        const int ifd0Offset = 8;
        const int exifIfdOffset = 38; // 8 + 2 + 2*12 + 4 (no 0x0112 tag!)
        const int makeOffset = 56;    // 38 + 2 + 1*12 + 4
        int dtOffset = makeOffset + makeBytes.Length;
        int ifd1Offset = dtOffset + dtBytes.Length;
        int thumbOffset = ifd1Offset + 42;
        byte[] tiff = new byte[thumbOffset + 4];
        tiff[0] = (byte)'M'; tiff[1] = (byte)'M';
        BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(2, 2), 42);
        BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(4, 4), ifd0Offset);

        void WriteEntry(int at, ushort tag, ushort type, uint cnt, uint val)
        {
            BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(at, 2), tag);
            BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(at + 2, 2), type);
            BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(at + 4, 4), cnt);
            BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(at + 8, 4), val);
        }

        // IFD0 (2 entries): Make, ExifIFD (NO 0x0112 Orientation tag); nextIFD = ifd1Offset
        BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(ifd0Offset, 2), 2);
        WriteEntry(ifd0Offset + 2, 0x010F, 2, (uint)makeBytes.Length, (uint)makeOffset);
        WriteEntry(ifd0Offset + 14, 0x8769, 4, 1u, (uint)exifIfdOffset);
        BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(ifd0Offset + 26, 4), (uint)ifd1Offset);

        BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(exifIfdOffset, 2), 1);
        WriteEntry(exifIfdOffset + 2, 0x9003, 2, (uint)dtBytes.Length, (uint)dtOffset);

        makeBytes.CopyTo(tiff, makeOffset);
        dtBytes.CopyTo(tiff, dtOffset);

        BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(ifd1Offset, 2), 3);
        WriteEntry(ifd1Offset + 2, 0x0112, 3, 1u, 6u << 16);
        WriteEntry(ifd1Offset + 14, 0x0201, 4, 1u, (uint)thumbOffset);
        WriteEntry(ifd1Offset + 26, 0x0202, 4, 1u, 4u);
        tiff[thumbOffset] = 0xDE; tiff[thumbOffset + 1] = 0xAD; tiff[thumbOffset + 2] = 0xBE; tiff[thumbOffset + 3] = 0xEF;
        return [.. "Exif\0\0"u8, .. tiff];
    }

    private static byte[] InjectCorruptAudioTrakIntoMoov(byte[] movBytes, uint trackId)
    {
        byte[] tkhd = new byte[84];
        tkhd[3] = 3;
        BinaryPrimitives.WriteUInt32BigEndian(tkhd.AsSpan(12, 4), trackId);
        BinaryPrimitives.WriteUInt32BigEndian(tkhd.AsSpan(20, 4), 1000u);
        BinaryPrimitives.WriteUInt16BigEndian(tkhd.AsSpan(36, 2), 0x0100);
        BinaryPrimitives.WriteUInt32BigEndian(tkhd.AsSpan(40, 4), 0x00010000u);
        BinaryPrimitives.WriteUInt32BigEndian(tkhd.AsSpan(56, 4), 0x00010000u);
        BinaryPrimitives.WriteUInt32BigEndian(tkhd.AsSpan(72, 4), 0x40000000u);

        byte[] mdhd = new byte[24];
        BinaryPrimitives.WriteUInt32BigEndian(mdhd.AsSpan(12, 4), 48000u);
        BinaryPrimitives.WriteUInt32BigEndian(mdhd.AsSpan(16, 4), 1000u); // non-zero media_duration
        byte[] hdlr = new byte[25];
        Encoding.ASCII.GetBytes("mhlr").CopyTo(hdlr, 4);
        Encoding.ASCII.GetBytes("soun").CopyTo(hdlr, 8);
        byte[] sowtBody = new byte[28];
        BinaryPrimitives.WriteUInt16BigEndian(sowtBody.AsSpan(6, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(sowtBody.AsSpan(16, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(sowtBody.AsSpan(18, 2), 16);
        BinaryPrimitives.WriteUInt32BigEndian(sowtBody.AsSpan(24, 4), 48000u << 16);
        byte[] stsd = MakeBox("stsd", [0, 0, 0, 0, 0, 0, 0, 1], MakeBox("sowt", sowtBody));
        byte[] stts = MakeBox("stts", [0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 10, 0, 0, 0, 100]);
        byte[] stsc = MakeBox("stsc", [0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 10, 0, 0, 0, 1]);
        byte[] stsz = MakeBox("stsz", [0, 0, 0, 0, 0, 0, 0, 2, 0, 0, 0, 10]); // 10 samples
        byte[] stco = MakeBox("stco", [0, 0, 0, 0, 0, 0, 0, 1, 0x7F, 0xFF, 0x00, 0x00]); // corrupt out-of-bounds offset!
        byte[] dinf = MakeBox("dinf", MakeBox("dref", [0, 0, 0, 0, 0, 0, 0, 1], MakeBox("url ", [0, 0, 0, 1])));
        byte[] stbl = MakeBox("stbl", stsd, stts, stsc, stsz, stco);
        byte[] minf = MakeBox("minf", MakeBox("smhd", new byte[8]), dinf, stbl);
        byte[] mdia = MakeBox("mdia", MakeBox("mdhd", mdhd), MakeBox("hdlr", hdlr), minf);
        byte[] corruptSounTrak = MakeBox("trak", MakeBox("tkhd", tkhd), mdia);

        int pos = 0, moovStart = -1, moovSize = -1, mdatStart = -1;
        while (pos + 8 <= movBytes.Length)
        {
            uint sz32 = BinaryPrimitives.ReadUInt32BigEndian(movBytes.AsSpan(pos, 4));
            long sz = sz32 == 1 ? checked((long)BinaryPrimitives.ReadUInt64BigEndian(movBytes.AsSpan(pos + 8, 8))) : sz32;
            string type = Encoding.ASCII.GetString(movBytes, pos + 4, 4);
            if (type == "moov") { moovStart = pos; moovSize = checked((int)sz); }
            else if (type == "mdat" && mdatStart < 0) mdatStart = pos;
            pos += checked((int)sz);
        }
        Assert.True(moovStart >= 0 && mdatStart >= 0);
        byte[] newMoov = MakeBox("moov", movBytes[(moovStart + 8)..(moovStart + moovSize)], corruptSounTrak);
        if (moovStart < mdatStart)
            ShiftAllChunkOffsetsInMoov(newMoov, 8, newMoov.Length, corruptSounTrak.Length);
        return [.. movBytes[..moovStart], .. newMoov, .. movBytes[(moovStart + moovSize)..]];
    }

    private static byte[] InjectStaleTrefIntoVideoTrak(byte[] movBytes, uint targetTrackId)
    {
        byte[] refId = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(refId, targetTrackId);
        byte[] tref = MakeBox("tref", MakeBox("tmcd", refId));

        int pos = 0, moovStart = -1, moovSize = -1, mdatStart = -1;
        while (pos + 8 <= movBytes.Length)
        {
            uint sz32 = BinaryPrimitives.ReadUInt32BigEndian(movBytes.AsSpan(pos, 4));
            long sz = sz32 == 1 ? checked((long)BinaryPrimitives.ReadUInt64BigEndian(movBytes.AsSpan(pos + 8, 8))) : sz32;
            string type = Encoding.ASCII.GetString(movBytes, pos + 4, 4);
            if (type == "moov") { moovStart = pos; moovSize = checked((int)sz); }
            else if (type == "mdat" && mdatStart < 0) mdatStart = pos;
            pos += checked((int)sz);
        }
        Assert.True(moovStart >= 0 && mdatStart >= 0);
        using var body = new MemoryStream();
        int p = moovStart + 8, moovEnd = moovStart + moovSize;
        bool patched = false;
        while (p + 8 <= moovEnd)
        {
            int csz = checked((int)BinaryPrimitives.ReadUInt32BigEndian(movBytes.AsSpan(p, 4)));
            byte[] child = movBytes[p..(p + csz)];
            if (!patched && Encoding.ASCII.GetString(movBytes, p + 4, 4) == "trak" && child.AsSpan().IndexOf("vide"u8) >= 0)
            {
                byte[] grown = [.. child, .. tref];
                BinaryPrimitives.WriteUInt32BigEndian(grown, checked((uint)grown.Length));
                body.Write(grown);
                patched = true;
            }
            else
            {
                body.Write(child);
            }
            p += csz;
        }
        Assert.True(patched);
        byte[] newMoov = MakeBox("moov", body.ToArray());
        if (moovStart < mdatStart)
            ShiftAllChunkOffsetsInMoov(newMoov, 8, newMoov.Length, tref.Length);
        return [.. movBytes[..moovStart], .. newMoov, .. movBytes[(moovStart + moovSize)..]];
    }

    private static byte[] OffsetMoovTrackIds(byte[] movBytes, uint delta)
    {
        byte[] copy = (byte[])movBytes.Clone();
        int pos = 0, moovStart = -1, moovSize = -1;
        while (pos + 8 <= copy.Length)
        {
            uint sz32 = BinaryPrimitives.ReadUInt32BigEndian(copy.AsSpan(pos, 4));
            long sz = sz32 == 1 ? checked((long)BinaryPrimitives.ReadUInt64BigEndian(copy.AsSpan(pos + 8, 8))) : sz32;
            string type = Encoding.ASCII.GetString(copy, pos + 4, 4);
            if (type == "moov") { moovStart = pos; moovSize = checked((int)sz); break; }
            pos += checked((int)sz);
        }
        Assert.True(moovStart >= 0);
        int p = moovStart + 8, moovEnd = moovStart + moovSize;
        while (p + 8 <= moovEnd)
        {
            int csz = checked((int)BinaryPrimitives.ReadUInt32BigEndian(copy.AsSpan(p, 4)));
            if (Encoding.ASCII.GetString(copy, p + 4, 4) == "trak")
            {
                int q = p + 8, trakEnd = p + csz;
                while (q + 8 <= trakEnd)
                {
                    int bsz = checked((int)BinaryPrimitives.ReadUInt32BigEndian(copy.AsSpan(q, 4)));
                    if (Encoding.ASCII.GetString(copy, q + 4, 4) == "tkhd" && bsz >= 24)
                    {
                        byte ver = copy[q + 8];
                        int idPos = q + 8 + (ver == 0 ? 12 : 20);
                        uint oldId = BinaryPrimitives.ReadUInt32BigEndian(copy.AsSpan(idPos, 4));
                        BinaryPrimitives.WriteUInt32BigEndian(copy.AsSpan(idPos, 4), oldId + delta);
                        break;
                    }
                    q += bsz;
                }
            }
            p += csz;
        }
        return copy;
    }

    [DllImport(TestHarnessNativeMethods.LibraryName, EntryPoint = "lpb_test_preserve_isobmff_additional_tracks_v1", CallingConvention = CallingConvention.Cdecl)]
    private static extern NativeResult PreserveIsobmffAdditionalTracksTest(
        byte[] sourceData,
        nuint sourceSize,
        byte[] stageData,
        nuint stageSize,
        uint rotation,
        byte[]? outBuffer,
        nuint outCapacity,
        out nuint outSize);

    private static byte[] CallTestPreserveIsobmffAdditionalTracks(byte[] sourceBytes, byte[] stageBytes, uint rotation)
    {
        NativeResult probeRes = PreserveIsobmffAdditionalTracksTest(
            sourceBytes, (nuint)sourceBytes.Length,
            stageBytes, (nuint)stageBytes.Length,
            rotation, null, 0, out nuint required);
        Assert.Equal(NativeResult.BufferTooSmall, probeRes);
        Assert.True(required > 0);
        byte[] buffer = new byte[checked((int)required)];
        NativeResult copyRes = PreserveIsobmffAdditionalTracksTest(
            sourceBytes, (nuint)sourceBytes.Length,
            stageBytes, (nuint)stageBytes.Length,
            rotation, buffer, (nuint)buffer.Length, out nuint written);
        Assert.Equal(NativeResult.Ok, copyRes);
        Assert.Equal(required, written);
        return buffer;
    }

    private static byte[] BuildExifWithOrientation1AndBadIfd1(string make, string dateTimeOriginal)
    {
        byte[] makeBytes = Encoding.ASCII.GetBytes(make + "\0");
        byte[] dtBytes = Encoding.ASCII.GetBytes(dateTimeOriginal + "\0");
        const int ifd0Offset = 8;
        const int exifIfdOffset = 50; // 8 + 2 + 3*12 + 4
        const int makeOffset = 68;    // 50 + 2 + 1*12 + 4
        int dtOffset = makeOffset + makeBytes.Length;
        int ifd1Offset = dtOffset + dtBytes.Length;
        int thumbOffset = ifd1Offset + 42; // 2 + 3*12 + 4
        byte[] tiff = new byte[thumbOffset + 4];
        tiff[0] = (byte)'M'; tiff[1] = (byte)'M';
        BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(2, 2), 42);
        BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(4, 4), ifd0Offset);

        // IFD0 (3 entries): Make, Orientation=1, ExifIFD; nextIFD = ifd1Offset
        BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(ifd0Offset, 2), 3);
        void WriteEntry(int at, ushort tag, ushort type, uint cnt, uint val)
        {
            BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(at, 2), tag);
            BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(at + 2, 2), type);
            BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(at + 4, 4), cnt);
            BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(at + 8, 4), val);
        }
        WriteEntry(ifd0Offset + 2, 0x010F, 2, (uint)makeBytes.Length, (uint)makeOffset);
        WriteEntry(ifd0Offset + 14, 0x0112, 3, 1u, 1u << 16); // Orientation = 1
        WriteEntry(ifd0Offset + 26, 0x8769, 4, 1u, (uint)exifIfdOffset);
        BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(ifd0Offset + 38, 4), (uint)ifd1Offset);

        // ExifIFD (1 entry): DateTimeOriginal; nextIFD = 0
        BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(exifIfdOffset, 2), 1);
        WriteEntry(exifIfdOffset + 2, 0x9003, 2, (uint)dtBytes.Length, (uint)dtOffset);

        makeBytes.CopyTo(tiff, makeOffset);
        dtBytes.CopyTo(tiff, dtOffset);

        // IFD1 (3 entries): Orientation=6 (rotated), 0x0201 ThumbOffset, 0x0202 ThumbLen=4; nextIFD = 0
        BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(ifd1Offset, 2), 3);
        WriteEntry(ifd1Offset + 2, 0x0112, 3, 1u, 6u << 16); // Rotated thumbnail!
        WriteEntry(ifd1Offset + 14, 0x0201, 4, 1u, (uint)thumbOffset);
        WriteEntry(ifd1Offset + 26, 0x0202, 4, 1u, 4u);
        tiff[thumbOffset] = 0xDE; tiff[thumbOffset + 1] = 0xAD; tiff[thumbOffset + 2] = 0xBE; tiff[thumbOffset + 3] = 0xEF;
        return [.. "Exif\0\0"u8, .. tiff];
    }

    private static byte[] InjectExifApp1Bytes(byte[] jpeg, byte[] app1Payload)
    {
        int segLen = app1Payload.Length + 2;
        byte[] app1 = [0xFF, 0xE1, (byte)(segLen >> 8), (byte)(segLen & 0xFF), .. app1Payload];
        using var ms = new MemoryStream();
        ms.Write(jpeg, 0, 2); // SOI
        ms.Write(app1, 0, app1.Length);
        int p = 2;
        while (p + 2 <= jpeg.Length)
        {
            if (jpeg[p] != 0xFF) break;
            byte marker = jpeg[p + 1];
            if (marker == 0xDA || marker == 0xD9)
            {
                ms.Write(jpeg, p, jpeg.Length - p);
                return ms.ToArray();
            }
            int len = (jpeg[p + 2] << 8) | jpeg[p + 3];
            bool isExif = marker == 0xE1 && len >= 8 && jpeg.AsSpan(p + 4, 6).SequenceEqual("Exif\0\0"u8);
            if (!isExif) ms.Write(jpeg, p, 2 + len);
            p += 2 + len;
        }
        return ms.ToArray();
    }

    private static byte[] InjectEmptyZeroSampleAudioTrakIntoMoov(byte[] movBytes, uint trackId, bool prependFirst)
    {
        byte[] tkhd = new byte[84];
        tkhd[3] = 3;
        BinaryPrimitives.WriteUInt32BigEndian(tkhd.AsSpan(12, 4), trackId);
        BinaryPrimitives.WriteUInt16BigEndian(tkhd.AsSpan(36, 2), 0x0100);
        BinaryPrimitives.WriteUInt32BigEndian(tkhd.AsSpan(40, 4), 0x00010000u);
        BinaryPrimitives.WriteUInt32BigEndian(tkhd.AsSpan(56, 4), 0x00010000u);
        BinaryPrimitives.WriteUInt32BigEndian(tkhd.AsSpan(72, 4), 0x40000000u);

        byte[] mdhd = new byte[24];
        BinaryPrimitives.WriteUInt32BigEndian(mdhd.AsSpan(12, 4), 48000u);
        byte[] hdlr = new byte[25];
        Encoding.ASCII.GetBytes("mhlr").CopyTo(hdlr, 4);
        Encoding.ASCII.GetBytes("soun").CopyTo(hdlr, 8);
        byte[] sowtBody = new byte[28];
        BinaryPrimitives.WriteUInt16BigEndian(sowtBody.AsSpan(6, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(sowtBody.AsSpan(16, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(sowtBody.AsSpan(18, 2), 16);
        BinaryPrimitives.WriteUInt32BigEndian(sowtBody.AsSpan(24, 4), 48000u << 16);
        byte[] stsd = MakeBox("stsd", [0, 0, 0, 0, 0, 0, 0, 1], MakeBox("sowt", sowtBody));
        byte[] stsz = MakeBox("stsz", new byte[12]); // sample_size=0, sample_count=0
        byte[] dinf = MakeBox("dinf", MakeBox("dref", [0, 0, 0, 0, 0, 0, 0, 1], MakeBox("url ", [0, 0, 0, 1])));
        byte[] stbl = MakeBox("stbl", stsd, MakeBox("stts", new byte[8]), MakeBox("stsc", new byte[8]), stsz, MakeBox("stco", new byte[8]));
        byte[] minf = MakeBox("minf", MakeBox("smhd", new byte[8]), dinf, stbl);
        byte[] mdia = MakeBox("mdia", MakeBox("mdhd", mdhd), MakeBox("hdlr", hdlr), minf);
        byte[] emptySounTrak = MakeBox("trak", MakeBox("tkhd", tkhd), mdia);

        int pos = 0, moovStart = -1, moovSize = -1, mdatStart = -1;
        while (pos + 8 <= movBytes.Length)
        {
            uint sz32 = BinaryPrimitives.ReadUInt32BigEndian(movBytes.AsSpan(pos, 4));
            long sz = sz32 == 1 ? checked((long)BinaryPrimitives.ReadUInt64BigEndian(movBytes.AsSpan(pos + 8, 8))) : sz32;
            string type = Encoding.ASCII.GetString(movBytes, pos + 4, 4);
            if (type == "moov") { moovStart = pos; moovSize = checked((int)sz); }
            else if (type == "mdat" && mdatStart < 0) mdatStart = pos;
            pos += checked((int)sz);
        }
        Assert.True(moovStart >= 0 && mdatStart >= 0);

        byte[] newMoov;
        if (prependFirst)
        {
            // Place empty soun trak right after mvhd (before tv trak) so colliding ID appears first!
            using var body = new MemoryStream();
            int p = moovStart + 8;
            int moovEnd = moovStart + moovSize;
            bool inserted = false;
            while (p + 8 <= moovEnd)
            {
                int csz = checked((int)BinaryPrimitives.ReadUInt32BigEndian(movBytes.AsSpan(p, 4)));
                string ctype = Encoding.ASCII.GetString(movBytes, p + 4, 4);
                if (!inserted && ctype == "trak")
                {
                    body.Write(emptySounTrak);
                    inserted = true;
                }
                body.Write(movBytes, p, csz);
                p += csz;
            }
            Assert.True(inserted);
            newMoov = MakeBox("moov", body.ToArray());
        }
        else
        {
            newMoov = MakeBox("moov", movBytes[(moovStart + 8)..(moovStart + moovSize)], emptySounTrak);
        }

        if (moovStart < mdatStart)
            ShiftAllChunkOffsetsInMoov(newMoov, 8, newMoov.Length, emptySounTrak.Length);
        return [.. movBytes[..moovStart], .. newMoov, .. movBytes[(moovStart + moovSize)..]];
    }

    private static (List<uint> TrackIds, int EmptySounCount) InspectMoovTracks(byte[] movBytes)
    {
        var trackIds = new List<uint>();
        int emptySounCount = 0;
        int pos = 0, moovStart = -1, moovSize = -1;
        while (pos + 8 <= movBytes.Length)
        {
            uint sz32 = BinaryPrimitives.ReadUInt32BigEndian(movBytes.AsSpan(pos, 4));
            long sz = sz32 == 1 ? checked((long)BinaryPrimitives.ReadUInt64BigEndian(movBytes.AsSpan(pos + 8, 8))) : sz32;
            string type = Encoding.ASCII.GetString(movBytes, pos + 4, 4);
            if (type == "moov") { moovStart = pos; moovSize = checked((int)sz); break; }
            pos += checked((int)sz);
        }
        Assert.True(moovStart >= 0);

        int p = moovStart + 8;
        int moovEnd = moovStart + moovSize;
        while (p + 8 <= moovEnd)
        {
            int csz = checked((int)BinaryPrimitives.ReadUInt32BigEndian(movBytes.AsSpan(p, 4)));
            string ctype = Encoding.ASCII.GetString(movBytes, p + 4, 4);
            if (ctype == "trak")
            {
                uint id = 0;
                string handler = string.Empty;
                uint sampleCount = uint.MaxValue;
                void Scan(int start, int end)
                {
                    int q = start;
                    while (q + 8 <= end)
                    {
                        int bsz = checked((int)BinaryPrimitives.ReadUInt32BigEndian(movBytes.AsSpan(q, 4)));
                        if (bsz < 8 || q + bsz > end) break;
                        string btype = Encoding.ASCII.GetString(movBytes, q + 4, 4);
                        if (btype == "tkhd" && bsz >= 24)
                        {
                            byte ver = movBytes[q + 8];
                            id = BinaryPrimitives.ReadUInt32BigEndian(movBytes.AsSpan(q + 8 + (ver == 0 ? 12 : 20), 4));
                        }
                        else if (btype == "hdlr" && bsz >= 20)
                        {
                            handler = Encoding.ASCII.GetString(movBytes, q + 16, 4);
                        }
                        else if (btype == "stsz" && bsz >= 20)
                        {
                            sampleCount = BinaryPrimitives.ReadUInt32BigEndian(movBytes.AsSpan(q + 16, 4));
                        }
                        else if (btype is "mdia" or "minf" or "stbl")
                        {
                            Scan(q + 8, q + bsz);
                        }
                        q += bsz;
                    }
                }
                Scan(p + 8, p + csz);
                trackIds.Add(id);
                if (handler == "soun" && sampleCount == 0u) emptySounCount++;
            }
            p += csz;
        }
        return (trackIds, emptySounCount);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, nint lpSecurityAttributes);

    private static byte[] BuildPcm16MonoMov(int sampleRate, int sampleCount, short fillValue)
    {
        byte[] ftyp = MakeBox("ftyp", Encoding.ASCII.GetBytes("qt  "), [0, 0, 0, 0], Encoding.ASCII.GetBytes("qt  "));
        byte[] pcm = new byte[sampleCount * sizeof(short)];
        for (int i = 0; i < sampleCount; i++)
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2, 2), fillValue);
        byte[] mdat = MakeBox("mdat", pcm);
        uint mdatPayloadOffset = checked((uint)(ftyp.Length + 8));

        byte[] mvhd = new byte[100];
        BinaryPrimitives.WriteUInt32BigEndian(mvhd.AsSpan(12, 4), checked((uint)sampleRate));
        BinaryPrimitives.WriteUInt32BigEndian(mvhd.AsSpan(16, 4), checked((uint)sampleCount));
        BinaryPrimitives.WriteUInt32BigEndian(mvhd.AsSpan(20, 4), 0x00010000u);
        BinaryPrimitives.WriteUInt16BigEndian(mvhd.AsSpan(24, 2), 0x0100);
        BinaryPrimitives.WriteUInt32BigEndian(mvhd.AsSpan(36, 4), 0x00010000u);
        BinaryPrimitives.WriteUInt32BigEndian(mvhd.AsSpan(52, 4), 0x00010000u);
        BinaryPrimitives.WriteUInt32BigEndian(mvhd.AsSpan(68, 4), 0x40000000u);
        BinaryPrimitives.WriteUInt32BigEndian(mvhd.AsSpan(96, 4), 2u);

        byte[] tkhd = new byte[84];
        tkhd[3] = 3;
        BinaryPrimitives.WriteUInt32BigEndian(tkhd.AsSpan(12, 4), 1u);
        BinaryPrimitives.WriteUInt32BigEndian(tkhd.AsSpan(20, 4), checked((uint)sampleCount));
        BinaryPrimitives.WriteUInt16BigEndian(tkhd.AsSpan(36, 2), 0x0100);
        BinaryPrimitives.WriteUInt32BigEndian(tkhd.AsSpan(40, 4), 0x00010000u);
        BinaryPrimitives.WriteUInt32BigEndian(tkhd.AsSpan(56, 4), 0x00010000u);
        BinaryPrimitives.WriteUInt32BigEndian(tkhd.AsSpan(72, 4), 0x40000000u);

        byte[] mdhd = new byte[24];
        BinaryPrimitives.WriteUInt32BigEndian(mdhd.AsSpan(12, 4), checked((uint)sampleRate));
        BinaryPrimitives.WriteUInt32BigEndian(mdhd.AsSpan(16, 4), checked((uint)sampleCount));

        byte[] hdlr = new byte[25];
        Encoding.ASCII.GetBytes("mhlr").CopyTo(hdlr, 4);
        Encoding.ASCII.GetBytes("soun").CopyTo(hdlr, 8);

        byte[] sowtBody = new byte[28];
        BinaryPrimitives.WriteUInt16BigEndian(sowtBody.AsSpan(6, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(sowtBody.AsSpan(16, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(sowtBody.AsSpan(18, 2), 16);
        BinaryPrimitives.WriteUInt32BigEndian(sowtBody.AsSpan(24, 4), checked((uint)sampleRate) << 16);

        byte[] stsd = MakeBox("stsd", [0, 0, 0, 0, 0, 0, 0, 1], MakeBox("sowt", sowtBody));
        byte[] sttsBody = sampleCount > 0 ? new byte[16] : new byte[8];
        if (sampleCount > 0)
        {
            BinaryPrimitives.WriteUInt32BigEndian(sttsBody.AsSpan(4, 4), 1u);
            BinaryPrimitives.WriteUInt32BigEndian(sttsBody.AsSpan(8, 4), checked((uint)sampleCount));
            BinaryPrimitives.WriteUInt32BigEndian(sttsBody.AsSpan(12, 4), 1u);
        }
        byte[] stscBody = sampleCount > 0 ? new byte[20] : new byte[8];
        if (sampleCount > 0)
        {
            BinaryPrimitives.WriteUInt32BigEndian(stscBody.AsSpan(4, 4), 1u);
            BinaryPrimitives.WriteUInt32BigEndian(stscBody.AsSpan(8, 4), 1u);
            BinaryPrimitives.WriteUInt32BigEndian(stscBody.AsSpan(12, 4), checked((uint)sampleCount));
            BinaryPrimitives.WriteUInt32BigEndian(stscBody.AsSpan(16, 4), 1u);
        }
        byte[] stszBody = new byte[12];
        BinaryPrimitives.WriteUInt32BigEndian(stszBody.AsSpan(4, 4), 2u);
        BinaryPrimitives.WriteUInt32BigEndian(stszBody.AsSpan(8, 4), checked((uint)sampleCount));
        byte[] stcoBody = sampleCount > 0 ? new byte[12] : new byte[8];
        if (sampleCount > 0)
        {
            BinaryPrimitives.WriteUInt32BigEndian(stcoBody.AsSpan(4, 4), 1u);
            BinaryPrimitives.WriteUInt32BigEndian(stcoBody.AsSpan(8, 4), mdatPayloadOffset);
        }

        byte[] dinf = MakeBox("dinf", MakeBox("dref", [0, 0, 0, 0, 0, 0, 0, 1], MakeBox("url ", [0, 0, 0, 1])));
        byte[] stbl = MakeBox("stbl", stsd, MakeBox("stts", sttsBody), MakeBox("stsc", stscBody), MakeBox("stsz", stszBody), MakeBox("stco", stcoBody));
        byte[] minf = MakeBox("minf", MakeBox("smhd", new byte[8]), dinf, stbl);
        byte[] mdia = MakeBox("mdia", MakeBox("mdhd", mdhd), MakeBox("hdlr", hdlr), minf);
        byte[] trak = MakeBox("trak", MakeBox("tkhd", tkhd), mdia);
        byte[] moov = MakeBox("moov", MakeBox("mvhd", mvhd), trak);
        return [.. ftyp, .. mdat, .. moov];
    }

    private static byte[] BuildLargeAppleMakerNoteWithSbyteAndCid(string contentId, int entryCount)
    {
        byte[] cidBytes = Encoding.ASCII.GetBytes(contentId + "\0");
        int headerSize = 16 + entryCount * 12 + 4; // 14 header + 2 count + entries + 4 next-IFD=0
        byte[] note = new byte[headerSize + cidBytes.Length];
        Encoding.ASCII.GetBytes("Apple iOS\0").CopyTo(note, 0);
        note[10] = 0; note[11] = 1;
        note[12] = (byte)'M'; note[13] = (byte)'M';
        BinaryPrimitives.WriteUInt16BigEndian(note.AsSpan(14, 2), checked((ushort)entryCount));

        int slot = 0;
        void WriteEntry(ushort tag, ushort type, uint count, uint valueOrOffset)
        {
            int pos = 16 + slot++ * 12;
            BinaryPrimitives.WriteUInt16BigEndian(note.AsSpan(pos, 2), tag);
            BinaryPrimitives.WriteUInt16BigEndian(note.AsSpan(pos + 2, 2), type);
            BinaryPrimitives.WriteUInt32BigEndian(note.AsSpan(pos + 4, 4), count);
            BinaryPrimitives.WriteUInt32BigEndian(note.AsSpan(pos + 8, 4), valueOrOffset);
        }

        // Entry 0: TIFF Type 6 (SBYTE) with count=3 stored inline (value_bytes=3 <= 4).
        // Previously mis-sized as 4*3=12 bytes, causing out-of-range offset failure in Cleaning!
        WriteEntry(0x0003, 6, 3, 0x01020300u);
        // Entry 1: Apple ContentIdentifier (tag 0x0011, ASCII, out-of-line at headerSize).
        WriteEntry(0x0011, 2, (uint)cidBytes.Length, (uint)headerSize);
        // Remaining unique benign tags (skipping live tags 0x0011, 0x0017, 0x0025, 0x002b).
        ushort tagId = 0x0100;
        while (slot < entryCount)
            WriteEntry(tagId++, 9, 1, (uint)slot);

        cidBytes.CopyTo(note, headerSize);
        return note;
    }

    private static byte[] InjectFormalExifApp1(byte[] jpeg, byte[] makerNote)
    {
        // Build APP1 Exif payload using AppleMakerNoteFixture's canonical TIFF structure, then splice after SOI.
        byte[] minimal = AppleMakerNoteFixture.BuildJpegWithFormalExifMakerNote(makerNote);
        // minimal = SOI(2) + APP1(2 + len) + EOI(2)
        int app1Len = (minimal[4] << 8) | minimal[5];
        byte[] app1Segment = minimal[2..(4 + app1Len)];

        // Strip any pre-existing Exif APP1 segments from jpeg before splicing our new Exif APP1.
        using var ms = new MemoryStream();
        ms.Write(jpeg, 0, 2); // SOI
        ms.Write(app1Segment, 0, app1Segment.Length);
        int p = 2;
        while (p + 2 <= jpeg.Length)
        {
            if (jpeg[p] != 0xFF) break;
            byte marker = jpeg[p + 1];
            if (marker == 0xDA || marker == 0xD9)
            {
                ms.Write(jpeg, p, jpeg.Length - p);
                return ms.ToArray();
            }
            int segLen = (jpeg[p + 2] << 8) | jpeg[p + 3];
            bool isExifApp1 = marker == 0xE1 && segLen >= 8 &&
                jpeg.AsSpan(p + 4, 6).SequenceEqual("Exif\0\0"u8);
            if (!isExifApp1)
                ms.Write(jpeg, p, 2 + segLen);
            p += 2 + segLen;
        }
        return ms.ToArray();
    }

    private static byte[] InjectTmcdTrackAndVideoTref(byte[] movBytes, uint tmcdTrackId)
    {
        static byte[] Box(string type, params byte[][] parts)
        {
            int bodyLen = parts.Sum(x => x.Length);
            byte[] buf = new byte[8 + bodyLen];
            BinaryPrimitives.WriteUInt32BigEndian(buf, checked((uint)buf.Length));
            Encoding.ASCII.GetBytes(type).CopyTo(buf, 4);
            int off = 8;
            foreach (var part in parts) { part.CopyTo(buf, off); off += part.Length; }
            return buf;
        }

        // Locate top-level moov and mdat in movBytes.
        int moovStart = -1, moovSize = -1, mdatStart = -1, mdatHeader = 8;
        int pos = 0;
        while (pos + 8 <= movBytes.Length)
        {
            uint sz32 = BinaryPrimitives.ReadUInt32BigEndian(movBytes.AsSpan(pos, 4));
            string type = Encoding.ASCII.GetString(movBytes, pos + 4, 4);
            long sz = sz32 == 1 ? checked((long)BinaryPrimitives.ReadUInt64BigEndian(movBytes.AsSpan(pos + 8, 8))) : sz32;
            if (type == "moov") { moovStart = pos; moovSize = checked((int)sz); }
            else if (type == "mdat" && mdatStart < 0) { mdatStart = pos; mdatHeader = sz32 == 1 ? 16 : 8; }
            pos += checked((int)sz);
        }
        Assert.True(moovStart >= 0 && mdatStart >= 0, "Expected moov and mdat in source MOV.");

        // Build minimal self-contained QuickTime tmcd track pointing at a fresh non-overlapping mdat appended at EOF.
        byte[] extraMdat = Box("mdat", [0, 0, 0, 0]);
        byte[] trefId = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(trefId, tmcdTrackId);
        byte[] trefBox = Box("tref", Box("tmcd", trefId));

        byte[] BuildTmcdTrak(uint sampleOffset)
        {
            byte[] tkhd = new byte[84];
            tkhd[3] = 3; // flags
            BinaryPrimitives.WriteUInt32BigEndian(tkhd.AsSpan(12, 4), tmcdTrackId);
            BinaryPrimitives.WriteUInt32BigEndian(tkhd.AsSpan(20, 4), 600u);
            byte[] mdhd = new byte[24];
            BinaryPrimitives.WriteUInt32BigEndian(mdhd.AsSpan(12, 4), 600u);
            BinaryPrimitives.WriteUInt32BigEndian(mdhd.AsSpan(16, 4), 600u);
            byte[] hdlrBody = new byte[24];
            Encoding.ASCII.GetBytes("mhlr").CopyTo(hdlrBody, 4);
            Encoding.ASCII.GetBytes("tmcd").CopyTo(hdlrBody, 8);
            byte[] gmhd = Box("gmhd", Box("gmin", new byte[16]));
            byte[] urlBox = Box("url ", [0, 0, 0, 1]);
            byte[] dref = Box("dref", [0, 0, 0, 0, 0, 0, 0, 1], urlBox);
            byte[] dinf = Box("dinf", dref);
            byte[] tmcdEntryBody = new byte[26];
            BinaryPrimitives.WriteUInt16BigEndian(tmcdEntryBody.AsSpan(6, 2), 1); // data_reference_index=1
            byte[] stsd = Box("stsd", [0, 0, 0, 0, 0, 0, 0, 1], Box("tmcd", tmcdEntryBody));
            byte[] stts = Box("stts", [0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 2, 0x58]);
            byte[] stsc = Box("stsc", [0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1]);
            byte[] stsz = Box("stsz", [0, 0, 0, 0, 0, 0, 0, 4, 0, 0, 0, 1]);
            byte[] stcoBody = new byte[12];
            BinaryPrimitives.WriteUInt32BigEndian(stcoBody.AsSpan(4, 4), 1u);
            BinaryPrimitives.WriteUInt32BigEndian(stcoBody.AsSpan(8, 4), sampleOffset);
            byte[] stco = Box("stco", stcoBody);
            byte[] stbl = Box("stbl", stsd, stts, stsc, stsz, stco);
            byte[] minf = Box("minf", gmhd, dinf, stbl);
            byte[] mdia = Box("mdia", Box("mdhd", mdhd), Box("hdlr", hdlrBody), minf);
            return Box("trak", Box("tkhd", tkhd), mdia);
        }

        using var baseMoovBody = new MemoryStream();
        int p = moovStart + 8;
        int moovEnd = moovStart + moovSize;
        bool patchedVideoTref = false;
        while (p + 8 <= moovEnd)
        {
            int childSize = checked((int)BinaryPrimitives.ReadUInt32BigEndian(movBytes.AsSpan(p, 4)));
            string childType = Encoding.ASCII.GetString(movBytes, p + 4, 4);
            byte[] childBytes = movBytes[p..(p + childSize)];
            if (!patchedVideoTref && childType == "trak" && childBytes.AsSpan().IndexOf("vide"u8) >= 0)
            {
                byte[] expandedTrak = [.. childBytes, .. trefBox];
                BinaryPrimitives.WriteUInt32BigEndian(expandedTrak, checked((uint)expandedTrak.Length));
                baseMoovBody.Write(expandedTrak, 0, expandedTrak.Length);
                patchedVideoTref = true;
            }
            else
            {
                baseMoovBody.Write(childBytes, 0, childBytes.Length);
            }
            p += childSize;
        }
        Assert.True(patchedVideoTref, "Expected vide track in source MOV.");

        // If moov sits after mdat (Apple MOV standard), existing chunk offsets into mdat stay unchanged.
        Assert.True(moovStart > mdatStart, "Expected moov after mdat in Apple MOV sample.");
        byte[] prefixMoovBody = baseMoovBody.ToArray();
        byte[] dummyTmcd = BuildTmcdTrak(0u);
        uint finalMoovSize = checked((uint)(8 + prefixMoovBody.Length + dummyTmcd.Length));
        uint extraMdatPayloadOffset = checked((uint)(moovStart + finalMoovSize + (movBytes.Length - moovEnd) + 8));
        byte[] tmcdTrak = BuildTmcdTrak(extraMdatPayloadOffset);
        byte[] newMoov = Box("moov", prefixMoovBody, tmcdTrak);
        return [.. movBytes[..moovStart], .. newMoov, .. movBytes[moovEnd..], .. extraMdat];
    }

    private static byte[] BuildConflictingAppleMakerNote(string cid1, string cid2)
    {
        byte[] b1 = Encoding.ASCII.GetBytes(cid1 + "\0");
        byte[] b2 = Encoding.ASCII.GetBytes(cid2 + "\0");
        int headerSize = 16 + 2 * 12 + 4;
        byte[] note = new byte[headerSize + b1.Length + b2.Length];
        Encoding.ASCII.GetBytes("Apple iOS\0").CopyTo(note, 0);
        note[10] = 0; note[11] = 1;
        note[12] = (byte)'M'; note[13] = (byte)'M';
        BinaryPrimitives.WriteUInt16BigEndian(note.AsSpan(14, 2), 2);
        // Entry 0: 0x0011 -> cid1
        BinaryPrimitives.WriteUInt16BigEndian(note.AsSpan(16, 2), 0x0011);
        BinaryPrimitives.WriteUInt16BigEndian(note.AsSpan(18, 2), 2);
        BinaryPrimitives.WriteUInt32BigEndian(note.AsSpan(20, 4), (uint)b1.Length);
        BinaryPrimitives.WriteUInt32BigEndian(note.AsSpan(24, 4), (uint)headerSize);
        // Entry 1: duplicate 0x0011 -> cid2
        BinaryPrimitives.WriteUInt16BigEndian(note.AsSpan(28, 2), 0x0011);
        BinaryPrimitives.WriteUInt16BigEndian(note.AsSpan(30, 2), 2);
        BinaryPrimitives.WriteUInt32BigEndian(note.AsSpan(32, 4), (uint)b2.Length);
        BinaryPrimitives.WriteUInt32BigEndian(note.AsSpan(36, 4), (uint)(headerSize + b1.Length));
        b1.CopyTo(note, headerSize);
        b2.CopyTo(note, headerSize + b1.Length);
        return note;
    }

    private static byte[] InjectMainExifWithSbyteTags(byte[] jpeg, uint inlineSbyteRaw, byte[] outOfLineSbyte)
    {
        // Big-endian TIFF:
        // [0..8):   MM 002A 00000008
        // [8..26):  IFD0 (1 entry: 0x8769 ExifIFD -> offset 26; next=0)
        // [26..56): ExifIFD (2 entries: 0x9001 SBYTE count=3 inline; 0x9002 SBYTE count=8 @ offset 56; next=0)
        // [56..64): outOfLineSbyte (8 bytes)
        byte[] tiff = new byte[56 + outOfLineSbyte.Length];
        tiff[0] = (byte)'M'; tiff[1] = (byte)'M';
        BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(2, 2), 42);
        BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(4, 4), 8u);
        // IFD0 @ 8
        BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(8, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(10, 2), 0x8769);
        BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(12, 2), 4);
        BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(14, 4), 1u);
        BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(18, 4), 26u);
        // ExifIFD @ 26
        BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(26, 2), 2);
        // Tag 0x9001: Type 6 (SBYTE), count 3, inline raw value
        BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(28, 2), 0x9001);
        BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(30, 2), 6);
        BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(32, 4), 3u);
        BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(36, 4), inlineSbyteRaw);
        // Tag 0x9002: Type 6 (SBYTE), count 8, out-of-line offset 56
        BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(40, 2), 0x9002);
        BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(42, 2), 6);
        BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(44, 4), (uint)outOfLineSbyte.Length);
        BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(48, 4), 56u);
        outOfLineSbyte.CopyTo(tiff, 56);

        byte[] app1Payload = [.. "Exif\0\0"u8, .. tiff];
        int segLen = app1Payload.Length + 2;
        byte[] app1 = [0xFF, 0xE1, (byte)(segLen >> 8), (byte)(segLen & 0xFF), .. app1Payload];

        using var ms = new MemoryStream();
        ms.Write(jpeg, 0, 2);
        ms.Write(app1, 0, app1.Length);
        int p = 2;
        while (p + 2 <= jpeg.Length)
        {
            if (jpeg[p] != 0xFF) break;
            byte marker = jpeg[p + 1];
            if (marker == 0xDA || marker == 0xD9)
            {
                ms.Write(jpeg, p, jpeg.Length - p);
                return ms.ToArray();
            }
            int len = (jpeg[p + 2] << 8) | jpeg[p + 3];
            bool isExif = marker == 0xE1 && len >= 8 && jpeg.AsSpan(p + 4, 6).SequenceEqual("Exif\0\0"u8);
            if (!isExif) ms.Write(jpeg, p, 2 + len);
            p += 2 + len;
        }
        return ms.ToArray();
    }

    private static void VerifyMainExifSbyteTags(byte[] jpeg, uint expectedInlineRaw, byte[] expectedOutOfLine, bool expectMakerNote)
    {
        byte[]? tiff = null;
        int p = 2;
        while (p + 4 <= jpeg.Length && jpeg[p] == 0xFF)
        {
            byte marker = jpeg[p + 1];
            if (marker == 0xDA || marker == 0xD9) break;
            int len = (jpeg[p + 2] << 8) | jpeg[p + 3];
            if (marker == 0xE1 && len >= 8 && jpeg.AsSpan(p + 4, 6).SequenceEqual("Exif\0\0"u8))
            {
                tiff = jpeg.AsSpan(p + 10, len - 8).ToArray();
                break;
            }
            p += 2 + len;
        }
        Assert.NotNull(tiff);
        bool bigEndian = tiff![0] == (byte)'M' && tiff[1] == (byte)'M';
        ushort ReadU16(int off) => bigEndian ? BinaryPrimitives.ReadUInt16BigEndian(tiff.AsSpan(off, 2)) : BinaryPrimitives.ReadUInt16LittleEndian(tiff.AsSpan(off, 2));
        uint ReadU32(int off) => bigEndian ? BinaryPrimitives.ReadUInt32BigEndian(tiff.AsSpan(off, 4)) : BinaryPrimitives.ReadUInt32LittleEndian(tiff.AsSpan(off, 4));

        int ifd0 = checked((int)ReadU32(4));
        ushort ifd0Count = ReadU16(ifd0);
        int exifIfd = -1;
        for (int i = 0; i < ifd0Count; i++)
        {
            int e = ifd0 + 2 + i * 12;
            if (ReadU16(e) == 0x8769) exifIfd = checked((int)ReadU32(e + 8));
        }
        Assert.True(exifIfd > 0, "Expected ExifIFD pointer in IFD0.");

        ushort exifCount = ReadU16(exifIfd);
        bool foundInline = false, foundOutOfLine = false, foundMakerNote = false;
        for (int i = 0; i < exifCount; i++)
        {
            int e = exifIfd + 2 + i * 12;
            ushort tag = ReadU16(e);
            ushort type = ReadU16(e + 2);
            uint cnt = ReadU32(e + 4);
            uint val = ReadU32(e + 8);
            if (tag == 0x9001)
            {
                Assert.Equal(6, type);
                Assert.Equal(3u, cnt);
                Assert.Equal(expectedInlineRaw, val);
                foundInline = true;
            }
            else if (tag == 0x9002)
            {
                Assert.Equal(6, type);
                Assert.Equal((uint)expectedOutOfLine.Length, cnt);
                Assert.Equal(expectedOutOfLine, tiff.AsSpan(checked((int)val), expectedOutOfLine.Length).ToArray());
                foundOutOfLine = true;
            }
            else if (tag == 0x927C)
            {
                foundMakerNote = true;
            }
        }
        Assert.True(foundInline, "Inline SBYTE tag 0x9001 missing from ExifIFD.");
        Assert.True(foundOutOfLine, "Out-of-line SBYTE tag 0x9002 missing from ExifIFD.");
        Assert.Equal(expectMakerNote, foundMakerNote);
    }

    private static byte[] MakeBox(string type, params byte[][] parts)
    {
        int bodyLen = parts.Sum(x => x.Length);
        byte[] buf = new byte[8 + bodyLen];
        BinaryPrimitives.WriteUInt32BigEndian(buf, checked((uint)buf.Length));
        Encoding.ASCII.GetBytes(type).CopyTo(buf, 4);
        int off = 8;
        foreach (var part in parts) { part.CopyTo(buf, off); off += part.Length; }
        return buf;
    }

    private static void ShiftAllChunkOffsetsInMoov(byte[] data, int moovBodyStart, int moovEnd, long delta)
    {
        void Walk(int start, int end)
        {
            int p = start;
            while (p + 8 <= end)
            {
                int sz = checked((int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(p, 4)));
                if (sz < 8 || p + sz > end) break;
                string type = Encoding.ASCII.GetString(data, p + 4, 4);
                int body = p + 8;
                int boxEnd = p + sz;
                if (type is "trak" or "mdia" or "minf" or "stbl")
                {
                    Walk(body, boxEnd);
                }
                else if (type == "stco" && sz >= 16)
                {
                    uint count = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(body + 4, 4));
                    for (uint i = 0; i < count; i++)
                    {
                        int offPos = body + 8 + checked((int)(i * 4));
                        uint oldVal = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offPos, 4));
                        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(offPos, 4), checked((uint)(oldVal + delta)));
                    }
                }
                else if (type == "co64" && sz >= 16)
                {
                    uint count = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(body + 4, 4));
                    for (uint i = 0; i < count; i++)
                    {
                        int offPos = body + 8 + checked((int)(i * 8));
                        ulong oldVal = BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(offPos, 8));
                        BinaryPrimitives.WriteUInt64BigEndian(data.AsSpan(offPos, 8), checked((ulong)((long)oldVal + delta)));
                    }
                }
                p = boxEnd;
            }
        }
        Walk(moovBodyStart, moovEnd);
    }

    private static byte[] InjectMoovMdirMeta(byte[] mp4Bytes, string manufacturer4cc)
    {
        byte[] hdlrBody = new byte[25];
        Encoding.ASCII.GetBytes("mdir").CopyTo(hdlrBody, 8);
        Encoding.ASCII.GetBytes(manufacturer4cc).CopyTo(hdlrBody, 12);
        byte[] dataBody = [0, 0, 0, 1, 0, 0, 0, 0, .. Encoding.ASCII.GetBytes("test-encoder")];
        byte[] tooBox = new byte[8 + 8 + dataBody.Length];
        BinaryPrimitives.WriteUInt32BigEndian(tooBox, (uint)tooBox.Length);
        tooBox[4] = 0xA9; tooBox[5] = (byte)'t'; tooBox[6] = (byte)'o'; tooBox[7] = (byte)'o';
        MakeBox("data", dataBody).CopyTo(tooBox, 8);
        byte[] metaBox = MakeBox("meta", [0, 0, 0, 0], MakeBox("hdlr", hdlrBody), MakeBox("ilst", tooBox));

        int pos = 0, moovStart = -1, moovSize = -1, mdatStart = -1;
        while (pos + 8 <= mp4Bytes.Length)
        {
            int sz = checked((int)BinaryPrimitives.ReadUInt32BigEndian(mp4Bytes.AsSpan(pos, 4)));
            string type = Encoding.ASCII.GetString(mp4Bytes, pos + 4, 4);
            if (type == "moov") { moovStart = pos; moovSize = sz; }
            else if (type == "mdat" && mdatStart < 0) mdatStart = pos;
            pos += sz;
        }
        Assert.True(moovStart >= 0 && mdatStart >= 0);

        byte[] newMoov = MakeBox("moov", mp4Bytes[(moovStart + 8)..(moovStart + moovSize)], metaBox);
        if (moovStart < mdatStart)
            ShiftAllChunkOffsetsInMoov(newMoov, 8, newMoov.Length, metaBox.Length);
        return [.. mp4Bytes[..moovStart], .. newMoov, .. mp4Bytes[(moovStart + moovSize)..]];
    }

    private static byte[] InjectMoovMdirFreeFormMeta(byte[] mp4Bytes)
    {
        byte[] hdlrBody = new byte[25];
        Encoding.ASCII.GetBytes("mdir").CopyTo(hdlrBody, 8);
        Encoding.ASCII.GetBytes("appl").CopyTo(hdlrBody, 12);
        byte[] mean = MakeBox("mean", [0, 0, 0, 0, .. Encoding.ASCII.GetBytes("com.apple.iTunes")]);
        byte[] name = MakeBox("name", [0, 0, 0, 0, .. Encoding.ASCII.GetBytes("custom_key")]);
        byte[] data = MakeBox("data", [0, 0, 0, 1, 0, 0, 0, 0, .. Encoding.ASCII.GetBytes("value")]);
        byte[] freeForm = MakeBox("----", mean, name, data);
        byte[] metaBox = MakeBox("meta", [0, 0, 0, 0], MakeBox("hdlr", hdlrBody), MakeBox("ilst", freeForm));

        int pos = 0, moovStart = -1, moovSize = -1, mdatStart = -1;
        while (pos + 8 <= mp4Bytes.Length)
        {
            int sz = checked((int)BinaryPrimitives.ReadUInt32BigEndian(mp4Bytes.AsSpan(pos, 4)));
            string type = Encoding.ASCII.GetString(mp4Bytes, pos + 4, 4);
            if (type == "moov") { moovStart = pos; moovSize = sz; }
            else if (type == "mdat" && mdatStart < 0) mdatStart = pos;
            pos += sz;
        }
        Assert.True(moovStart >= 0 && mdatStart >= 0);

        byte[] newMoov = MakeBox("moov", mp4Bytes[(moovStart + 8)..(moovStart + moovSize)], metaBox);
        if (moovStart < mdatStart)
            ShiftAllChunkOffsetsInMoov(newMoov, 8, newMoov.Length, metaBox.Length);
        return [.. mp4Bytes[..moovStart], .. newMoov, .. mp4Bytes[(moovStart + moovSize)..]];
    }

    private static byte[] PatchVideoAvc1ColrNclx(byte[] mp4Bytes, ushort primaries, ushort transfer, ushort matrix, bool fullRange)
    {
        byte[] colrBody = new byte[11];
        Encoding.ASCII.GetBytes("nclx").CopyTo(colrBody, 0);
        BinaryPrimitives.WriteUInt16BigEndian(colrBody.AsSpan(4, 2), primaries);
        BinaryPrimitives.WriteUInt16BigEndian(colrBody.AsSpan(6, 2), transfer);
        BinaryPrimitives.WriteUInt16BigEndian(colrBody.AsSpan(8, 2), matrix);
        colrBody[10] = fullRange ? (byte)0x80 : (byte)0x00;
        byte[] colrBox = MakeBox("colr", colrBody);

        byte[] RewriteSampleEntry(ReadOnlySpan<byte> entry)
        {
            string entryType = Encoding.ASCII.GetString(entry.Slice(4, 4));
            if (entryType != "avc1" && entryType != "avc3") return entry.ToArray();
            using var body = new MemoryStream();
            body.Write(entry.Slice(8, 78));
            int p = 86;
            bool replaced = false;
            while (p + 8 <= entry.Length)
            {
                int sz = checked((int)BinaryPrimitives.ReadUInt32BigEndian(entry.Slice(p, 4)));
                if (sz < 8 || p + sz > entry.Length) break;
                string ct = Encoding.ASCII.GetString(entry.Slice(p + 4, 4));
                if (ct == "colr")
                {
                    body.Write(colrBox);
                    replaced = true;
                }
                else if (ct == "avcC")
                {
                    byte[] avcc = entry.Slice(p, sz).ToArray();
                    // Patch the matching H.264 SPS VUI (video_full_range_flag + colour_primaries/transfer/matrix)
                    // in P9TargetTestInputs.Video (bframes-silent-cfr.mp4) so container colr and bitstream VUI agree.
                    // In bframes-silent-cfr.mp4's 28-byte SPS, bytes [10..13] = A0 20 20 28 encode:
                    //   top 3 bits of [10]: 1 (video_signal_type bit) + 0 (full_range) + 1 (colour_desc_present)
                    //   next 24 bits: primaries=1, transfer=1, matrix=1; trailing 5 bits of [13]: 01000.
                    int spsStart = 8 + 8; // box header(8) + avcC prefix(8)
                    Assert.True(avcc.Length >= spsStart + 14 && avcc[spsStart + 10] == 0xA0 && avcc[spsStart + 11] == 0x20 && avcc[spsStart + 12] == 0x20 && avcc[spsStart + 13] == 0x28);
                    byte frBit = fullRange ? (byte)0x40 : (byte)0x00;
                    avcc[spsStart + 10] = (byte)(0xA0 | frBit | ((primaries >> 3) & 0x1F));
                    avcc[spsStart + 11] = (byte)(((primaries & 0x07) << 5) | ((transfer >> 3) & 0x1F));
                    avcc[spsStart + 12] = (byte)(((transfer & 0x07) << 5) | ((matrix >> 3) & 0x1F));
                    avcc[spsStart + 13] = (byte)(((matrix & 0x07) << 5) | (avcc[spsStart + 13] & 0x1F));
                    body.Write(avcc);
                }
                else
                {
                    body.Write(entry.Slice(p, sz));
                }
                p += sz;
            }
            if (!replaced) body.Write(colrBox);
            return MakeBox(entryType, body.ToArray());
        }

        byte[] RewriteChildren(ReadOnlySpan<byte> container, string type, int fixedPrefix = 0)
        {
            using var ms = new MemoryStream();
            if (fixedPrefix > 0) ms.Write(container.Slice(8, fixedPrefix));
            int p = 8 + fixedPrefix;
            while (p + 8 <= container.Length)
            {
                int sz = checked((int)BinaryPrimitives.ReadUInt32BigEndian(container.Slice(p, 4)));
                string ct = Encoding.ASCII.GetString(container.Slice(p + 4, 4));
                var slice = container.Slice(p, sz);
                byte[] rewritten = ct switch
                {
                    "trak" or "mdia" or "minf" or "stbl" => RewriteChildren(slice, ct),
                    "stsd" => RewriteChildren(slice, ct, fixedPrefix: 8),
                    "avc1" or "avc3" => RewriteSampleEntry(slice),
                    _ => slice.ToArray()
                };
                ms.Write(rewritten);
                p += sz;
            }
            return MakeBox(type, ms.ToArray());
        }

        int pos = 0, moovStart = -1, moovSize = -1, mdatStart = -1;
        while (pos + 8 <= mp4Bytes.Length)
        {
            int sz = checked((int)BinaryPrimitives.ReadUInt32BigEndian(mp4Bytes.AsSpan(pos, 4)));
            string type = Encoding.ASCII.GetString(mp4Bytes, pos + 4, 4);
            if (type == "moov") { moovStart = pos; moovSize = sz; }
            else if (type == "mdat" && mdatStart < 0) mdatStart = pos;
            pos += sz;
        }
        Assert.True(moovStart >= 0 && mdatStart >= 0);

        byte[] newMoov = RewriteChildren(mp4Bytes.AsSpan(moovStart, moovSize), "moov");
        int delta = newMoov.Length - moovSize;
        if (delta != 0 && moovStart < mdatStart)
            ShiftAllChunkOffsetsInMoov(newMoov, 8, newMoov.Length, delta);
        return [.. mp4Bytes[..moovStart], .. newMoov, .. mp4Bytes[(moovStart + moovSize)..]];
    }

    private static byte[] PadMoovMetaWithFreeBox(byte[] movBytes, int paddingBytes)
    {
        // Append a >4 MiB zero-filled 'free' child inside moov/meta so fast discovery exceeds its
        // 4 MiB read budget on the meta box (emitting DiscoveryIncomplete), while full inspection
        // still parses the valid Apple ContentIdentifier inside moov/meta.
        byte[] freeBox = new byte[8 + paddingBytes];
        BinaryPrimitives.WriteUInt32BigEndian(freeBox, checked((uint)freeBox.Length));
        Encoding.ASCII.GetBytes("free").CopyTo(freeBox, 4);

        int pos = 0, moovStart = -1, moovSize = -1, mdatStart = -1;
        while (pos + 8 <= movBytes.Length)
        {
            uint sz32 = BinaryPrimitives.ReadUInt32BigEndian(movBytes.AsSpan(pos, 4));
            long sz = sz32 == 1 ? checked((long)BinaryPrimitives.ReadUInt64BigEndian(movBytes.AsSpan(pos + 8, 8))) : sz32;
            string type = Encoding.ASCII.GetString(movBytes, pos + 4, 4);
            if (type == "moov") { moovStart = pos; moovSize = checked((int)sz); }
            else if (type == "mdat" && mdatStart < 0) mdatStart = pos;
            pos += checked((int)sz);
        }
        Assert.True(moovStart >= 0 && mdatStart >= 0);

        using var newMoovBody = new MemoryStream();
        int p = moovStart + 8;
        int moovEnd = moovStart + moovSize;
        bool paddedMeta = false;
        while (p + 8 <= moovEnd)
        {
            int sz = checked((int)BinaryPrimitives.ReadUInt32BigEndian(movBytes.AsSpan(p, 4)));
            string type = Encoding.ASCII.GetString(movBytes, p + 4, 4);
            if (!paddedMeta && type == "meta")
            {
                byte[] grownMeta = MakeBox("meta", movBytes[(p + 8)..(p + sz)], freeBox);
                newMoovBody.Write(grownMeta);
                paddedMeta = true;
            }
            else
            {
                newMoovBody.Write(movBytes, p, sz);
            }
            p += sz;
        }
        Assert.True(paddedMeta, "Expected moov/meta in Apple MOV.");

        byte[] newMoov = MakeBox("moov", newMoovBody.ToArray());
        if (moovStart < mdatStart)
            ShiftAllChunkOffsetsInMoov(newMoov, 8, newMoov.Length, freeBox.Length);
        return [.. movBytes[..moovStart], .. newMoov, .. movBytes[moovEnd..]];
    }
}
