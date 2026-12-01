using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Threading;
using System;
using LivePhotoBox.Core.Tests.Protocols;
using LivePhotoBox.Core.Tests.Support;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using Xunit.Abstractions;
using Xunit;

namespace LivePhotoBox.Core.Tests.Media;

// ==================== Merged from Media/ScanPerformanceTests.cs ====================

public sealed class ScanPerformanceTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(2)]
    [InlineData(6)]
    [InlineData(12)]
    [Trait("Category", "RealSamples")]
    public async Task RepeatedVivoIdentity_IsIndexedWithoutTryingEveryCombination(int copies)
    {
        using var ws = new TestFixtureWorkspace();
        for (int i = 0; i < copies; i++)
        {
            File.Copy(TestSampleResolver.ResolveSample("vivo双文件.jpg"), Path.Combine(ws.RootDirectory, $"image{i}.jpg"));
            File.Copy(TestSampleResolver.ResolveSample("vivo双文件.mp4"), Path.Combine(ws.RootDirectory, $"video{i}.mp4"));
        }
        using var session = new DiscoveryInspectionSession();
        var watch = Stopwatch.StartNew();
        var result = await LivePhotoMergeScanService.ScanAsync(new MergeScanOptions
        {
            InputDirectory = ws.RootDirectory, Mode = PairingMode.Vivo
        }, CancellationToken.None, null, session);
        output.WriteLine($"files={2 * copies}; single={session.SingleInspections}; candidates={session.CandidateInspections}; hints={session.HintInspections}; pairs={session.PairInspections}; candidateBytes={session.CandidateBytesRead}; elapsedMs={watch.ElapsedMilliseconds}");
        Assert.Equal(ScanOperationStatus.Completed, result.Status);
        Assert.Empty(result.Pairs);
        Assert.Contains(result.Diagnostics, d => d.DiagnosticCode == "ConflictDuplicateIdentity");
        Assert.Equal(0, session.SingleInspections);
        Assert.Equal(2 * copies, session.CandidateInspections);
        Assert.Equal(0, session.HintInspections);
        Assert.Equal(0, session.PairInspections);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task SplitPasses_ShareEachSingleInspection_AndRetainRealPairsAndEmbeddedLive()
    {
        using var ws = new TestFixtureWorkspace();
        foreach (var (sample, name) in new[]
        {
            ("苹果-双文件.JPG", "apple.jpg"), ("苹果-双文件.MOV", "renamed.mov"),
            ("vivo双文件.jpg", "vivo.jpg"), ("vivo双文件.mp4", "other.mp4"), ("oppo.jpg", "embedded.jpg")
        }) File.Copy(TestSampleResolver.ResolveSample(sample), Path.Combine(ws.RootDirectory, name));
        using var session = new DiscoveryInspectionSession();
        var result = await LivePhotoDiscoveryService.ScanFilesAsync(new MergeScanOptions { InputDirectory = ws.RootDirectory },
            DiscoveryScanMode.SplitOnly, session: session);
        Assert.Empty(result.DualFilePairs);
        Assert.Equal(3,result.Items.Count);
        Assert.Equal(LivePhotoType.SingleFileJpeg, result.Items.Single(i => i.FilePath.EndsWith("embedded.jpg")).LivePhotoType);
        Assert.Equal(0, session.SingleInspections);
        Assert.Equal(0, session.PairInspections);
        using var batch = new RepairBatchContext { DiscoverySession = session };
        var apple = await LivePhotoRepairService.AnalyzeFileInBatchAsync(Path.Combine(ws.RootDirectory, "apple.jpg"),
            CancellationToken.None, true, batch);
        Assert.NotEqual(RepairIssueType.Error, apple.IssueType);
        Assert.False(string.IsNullOrEmpty(apple.ContentIdentifier));
        Assert.Equal(1, session.SingleInspections); // only the requested image is deeply diagnosed
        output.WriteLine($"files=5; single={session.SingleInspections}; hints={session.HintInspections}; pairs={session.PairInspections}");
    }

    [Theory]
    [InlineData("苹果-双文件.JPG")]
    [InlineData("苹果-双文件.MOV")]
    [InlineData("vivo双文件.jpg")]
    [InlineData("vivo双文件.mp4")]
    [Trait("Category", "RealSamples")]
    public async Task FastCandidate_AgreesWithEstablishedPairingParser_WithoutClaimingAHash(string sample)
    {
        using var ws = new TestFixtureWorkspace();
        string path = Path.Combine(ws.RootDirectory, "renamed" + Path.GetExtension(sample));
        File.Copy(TestSampleResolver.ResolveSample(sample), path);
        var fast = await NativeMediaCandidate.ReadAsync(path, default, sample.StartsWith("vivo",StringComparison.Ordinal) ? DiscoveryCapability.VivoId : DiscoveryCapability.AppleId);
        var established = await NativePairingHint.ReadAsync(path, default);
        Assert.NotNull(fast?.Pairing);
        Assert.NotNull(established);
        Assert.Equal(established.Identifier, fast.Pairing.Identifier);
        Assert.Equal(established.Protocol, fast.Pairing.Protocol);
        Assert.Equal(established.Role, fast.Pairing.Role);
        Assert.InRange(fast.BytesRead, 1UL, 4UL * 1024 * 1024);
        output.WriteLine($"sample={sample}; bytesRead={fast.BytesRead}; fileBytes={fast.FileSize}");
    }

    [Fact]
    [Trait("Category", "DerivedRealSamples")]
    public async Task DistinctVivoPairs_RequireOnlyOneCombinationCheckPerIdentity()
    {
        using var ws = new TestFixtureWorkspace();
        string imageSource = TestSampleResolver.ResolveSample("vivo双文件.jpg");
        string videoSource = TestSampleResolver.ResolveSample("vivo双文件.mp4");
        var id = (await NativePairingHint.ReadAsync(imageSource, default))!.Identifier;
        byte[] old = System.Text.Encoding.UTF8.GetBytes(id);
        for (int n = 1; n <= 3; n++)
        {
            byte[] replacement = System.Text.Encoding.UTF8.GetBytes(n.ToString().PadLeft(id.Length, '0'));
            Assert.Equal(old.Length, replacement.Length);
            foreach (var (source, name) in new[] { (imageSource, $"photo{n}.jpg"), (videoSource, $"different{n}.mp4") })
            {
                byte[] bytes = File.ReadAllBytes(source);
                int count = 0;
                for (int at = 0; at <= bytes.Length - old.Length; at++)
                    if (bytes.AsSpan(at, old.Length).SequenceEqual(old))
                    {
                        replacement.CopyTo(bytes, at); count++; at += old.Length - 1;
                    }
                Assert.True(count >= 2); // JSON value and length-owned trailing ID
                File.WriteAllBytes(Path.Combine(ws.RootDirectory, name), bytes);
            }
        }
        using var session = new DiscoveryInspectionSession();
        var result = await LivePhotoMergeScanService.ScanAsync(new MergeScanOptions
        { InputDirectory = ws.RootDirectory, Mode = PairingMode.Vivo }, default, null, session);
        Assert.Equal(3, result.Pairs.Count);
        Assert.Equal(0, session.PairInspections);
        Assert.Equal(0, session.SingleInspections);
        Assert.All(result.Pairs, p => Assert.Equal(PairingKind.IdentityCandidate, p.PairingKind));
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == ScanDiagnosticSeverity.Error);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task DiscoveryProgress_IsMonotonicAndCancellationDuringPairingDoesNotReturnCompleted()
    {
        using var ws = new TestFixtureWorkspace();
        File.Copy(TestSampleResolver.ResolveSample("苹果-双文件.JPG"), Path.Combine(ws.RootDirectory, "apple.jpg"));
        File.Copy(TestSampleResolver.ResolveSample("苹果-双文件.MOV"), Path.Combine(ws.RootDirectory, "renamed.mov"));
        var snapshots = new System.Collections.Generic.List<WorkProgressSnapshot>();
        var result = await LivePhotoDiscoveryService.ScanAsync(ws.RootDirectory, DiscoveryScanMode.CidMatch,
            progress: new CallbackProgress<WorkProgressSnapshot>(snapshots.Add));
        Assert.Single(result.DualFilePairs);
        Assert.All(snapshots,s=>Assert.InRange(s.Completed,0,s.Total));
        for(int i=1;i<snapshots.Count;i++)
            if(snapshots[i].Stage==snapshots[i-1].Stage)
                Assert.True(snapshots[i].Completed>=snapshots[i-1].Completed);
        using var cts = new CancellationTokenSource();
        var canceled = await LivePhotoDiscoveryService.ScanAsync(ws.RootDirectory, DiscoveryScanMode.SplitOnly, cts.Token,
            new CallbackProgress<WorkProgressSnapshot>(s => { if (s.Stage == ScanWorkStage.Identifying && s.Completed > 0) cts.Cancel(); }));
        Assert.Equal(ScanOperationStatus.Cancelled, canceled.Status);
        Assert.NotEmpty(canceled.Items);
        Assert.True(canceled.IsPartial);
        Assert.DoesNotContain(canceled.Diagnostics, d => d.Severity == ScanDiagnosticSeverity.Error);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task CachedDiscovery_DoesNotPinSource_AndNewVersionIsObserved()
    {
        using var ws = new TestFixtureWorkspace();
        string path = Path.Combine(ws.RootDirectory, "photo.jpg");
        File.Copy(TestSampleResolver.ResolveSample("oppo.jpg"), path);
        using (var session = new DiscoveryInspectionSession())
        {
            var first = await session.ReadFastCandidateAsync(path, CancellationToken.None, DiscoveryCapability.SingleFileMarker);
            var second = await session.ReadFastCandidateAsync(path, CancellationToken.None, DiscoveryCapability.SingleFileMarker);
            Assert.Same(first, second);
            Assert.Equal(0, session.SingleInspections);
            using (var writer = File.Open(path, FileMode.Open, FileAccess.Write, FileShare.Read)) { }
            File.Move(path,path+".replaced");File.Move(path+".replaced",path);
        }
        File.WriteAllText(path, "broken file after previous session");
        using var next = new DiscoveryInspectionSession();
        Assert.NotNull((await next.InspectForDiscoveryAsync(path, null, CancellationToken.None)).Failure);
    }

    [Fact]
    public void ProgressMailbox_IsBoundedAndOldProducerCannotOverwriteNewSession()
    {
        var old = new LatestValueProgress<int>();
        Parallel.For(0, 10000, i => old.Report(i));
        old.Report(10000);
        Assert.True(old.TryTake(out int last));
        Assert.Equal(10000, last);
        Assert.False(old.TryTake(out _));
        var current = new LatestValueProgress<int>();
        current.Report(1);
        old.Report(20000);
        Assert.True(current.TryTake(out int fresh));
        Assert.Equal(1, fresh);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task FilenameMode_DoesNotDeepInspectUnmatchedCandidates_ButReportsUnreadableInput()
    {
        using var ws = new TestFixtureWorkspace();
        for (int n = 0; n < 8; n++)
            File.Copy(TestSampleResolver.ResolveSample("oppo.jpg"), Path.Combine(ws.RootDirectory, $"orphan{n}.jpg"));
        string broken = Path.Combine(ws.RootDirectory, "broken.jpg");
        File.WriteAllText(broken, "not an image");
        using var session = new DiscoveryInspectionSession();
        var result = await LivePhotoMergeScanService.ScanAsync(new MergeScanOptions { InputDirectory = ws.RootDirectory }, default, null, session);
        Assert.Empty(result.Pairs);
        Assert.Equal(9, result.StandaloneImagesCount);
        Assert.Equal(0, session.SingleInspections);
        Assert.Equal(0,session.CandidateInspections);
        Assert.Contains(broken,result.StandaloneImagePaths);
        Assert.Equal(9, result.Diagnostics.Count(d => d.DiagnosticCode == "UnmatchedImage"));
    }
}

// ==================== Merged from Media/MergeSplitCollisionAvoidanceTests.cs ====================

public sealed class MergeSplitCollisionAvoidanceTests
{
    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task MergeScan_SameBaseName_DifferentExtensions_RequiresExplicitIdentitySelection()
    {
        using var workspace = new TestFixtureWorkspace();

        // Pair 1: photo.heic + photo.mov (Apple Live Photo)
        string imgHeic = Path.Combine(workspace.RootDirectory, "photo.heic");
        string vidMov = Path.Combine(workspace.RootDirectory, "photo.mov");
        File.Copy(TestSampleResolver.ResolveSample("苹果双文件.HEIC"), imgHeic);
        File.Copy(TestSampleResolver.ResolveSample("苹果双文件.MOV"), vidMov);

        // Pair 2: photo.jpg + photo.mp4 (Vivo Live Photo)
        string imgJpg = Path.Combine(workspace.RootDirectory, "photo.jpg");
        string vidMp4 = Path.Combine(workspace.RootDirectory, "photo.mp4");
        // ID discovery reads the actual signed EOF record. The old minimal
        // synthetic string had no length framing and cannot authorize pairing.
        File.Copy(TestSampleResolver.ResolveSample("vivo双文件.jpg"), imgJpg);
        File.Copy(TestSampleResolver.ResolveSample("vivo双文件.mp4"), vidMp4);

        var result = await LivePhotoMergeScanService.ScanAsync(new MergeScanOptions
        {
            InputDirectory = workspace.RootDirectory,
            Mode = PairingMode.Name
        });

        // Pure filename composition cannot choose between two stills and two
        // movies. Explicit identity modes may resolve their independent pairs.
        Assert.Empty(result.Pairs);
        Assert.Contains(result.Diagnostics, d => d.DiagnosticCode == "ConflictMultipleMedia");
        Assert.Equal(ScanOperationStatus.Completed, result.Status);

        var apple = await LivePhotoMergeScanService.ScanAsync(new MergeScanOptions
            { InputDirectory = workspace.RootDirectory, Mode = PairingMode.Cid });
        var vivo = await LivePhotoMergeScanService.ScanAsync(new MergeScanOptions
            { InputDirectory = workspace.RootDirectory, Mode = PairingMode.Vivo });
        Assert.Single(apple.Pairs);
        Assert.Single(vivo.Pairs);
        var resolved = apple.Pairs.Concat(vivo.Pairs).ToArray();

        // Pair 1 should be heic + mov
        var pairHeic = resolved.FirstOrDefault(p => p.ImagePath.EndsWith(".heic", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(pairHeic);
        Assert.Equal(vidMov, pairHeic.VideoPath);

        // Pair 2 should be jpg + mp4
        var pairJpg = resolved.FirstOrDefault(p => p.ImagePath.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(pairJpg);
        Assert.Equal(vidMp4, pairJpg.VideoPath);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task SplitAsync_ExistingTargetFiles_AutoRenamesWithConsistentSuffixNumber()
    {
        using var workspace = new TestFixtureWorkspace();
        string outputDir = Path.Combine(workspace.RootDirectory, "output");
        Directory.CreateDirectory(outputDir);

        string sample = TestSampleResolver.ResolveSample("oppo.jpg");

        // Split 1st time
        var split1 = await LivePhotoSplitService.SplitAsync(
            sample,
            outputDir,
            protocolIndex: ProtocolFormatMatrix.SplitProtocolNone,
            outputFormatIndex: ProtocolFormatMatrix.SplitFormatJpgMov,
            CancellationToken.None);

        Assert.True(File.Exists(split1.ImageOutputPath));
        Assert.True(File.Exists(split1.VideoOutputPath));
        string base1 = Path.GetFileNameWithoutExtension(split1.ImageOutputPath);
        Assert.Equal(base1, Path.GetFileNameWithoutExtension(split1.VideoOutputPath));

        // Split 2nd time into the same directory: must auto-rename with consistent suffix "(2)"
        var split2 = await LivePhotoSplitService.SplitAsync(
            sample,
            outputDir,
            protocolIndex: ProtocolFormatMatrix.SplitProtocolNone,
            outputFormatIndex: ProtocolFormatMatrix.SplitFormatJpgMov,
            CancellationToken.None);

        Assert.True(File.Exists(split2.ImageOutputPath));
        Assert.True(File.Exists(split2.VideoOutputPath));
        string base2 = Path.GetFileNameWithoutExtension(split2.ImageOutputPath);
        Assert.Equal(base2, Path.GetFileNameWithoutExtension(split2.VideoOutputPath));
        Assert.EndsWith("(2)", base2);

        // Split 3rd time: must auto-rename to "(3)"
        var split3 = await LivePhotoSplitService.SplitAsync(
            sample,
            outputDir,
            protocolIndex: ProtocolFormatMatrix.SplitProtocolNone,
            outputFormatIndex: ProtocolFormatMatrix.SplitFormatJpgMov,
            CancellationToken.None);

        Assert.True(File.Exists(split3.ImageOutputPath));
        Assert.True(File.Exists(split3.VideoOutputPath));
        string base3 = Path.GetFileNameWithoutExtension(split3.ImageOutputPath);
        Assert.Equal(base3, Path.GetFileNameWithoutExtension(split3.VideoOutputPath));
        Assert.EndsWith("(3)", base3);
    }

    [Fact]
    [Trait("Category", "Synthetic")]
    public async Task MergeScan_Subdirectories_PreservesHierarchyWithoutCrossDirCollisions()
    {
        using var workspace = new TestFixtureWorkspace();
        string dirA = Path.Combine(workspace.RootDirectory, "SubA");
        string dirB = Path.Combine(workspace.RootDirectory, "SubB");
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);

        string tempDir = Path.Combine(Path.GetTempPath(), $"lpb-test-sub-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            string oppo = TestSampleResolver.ResolveSample("oppo.jpg");
            var split = await LivePhotoSplitService.SplitAsync(
                oppo,
                tempDir,
                protocolIndex: ProtocolFormatMatrix.SplitProtocolNone,
                outputFormatIndex: ProtocolFormatMatrix.SplitFormatJpgMov,
                CancellationToken.None);

            // SubA/same_name.jpg + SubA/same_name.mov
            string imgA = Path.Combine(dirA, "same_name.jpg");
            string vidA = Path.Combine(dirA, "same_name.mov");
            File.WriteAllBytes(imgA, SyntheticProtocolFixtures.CreateMinimalJpeg());
            File.Copy(split.VideoOutputPath, vidA, overwrite: true);

            // SubB/same_name.jpg + SubB/same_name.mov
            string imgB = Path.Combine(dirB, "same_name.jpg");
            string vidB = Path.Combine(dirB, "same_name.mov");
            File.WriteAllBytes(imgB, SyntheticProtocolFixtures.CreateMinimalJpeg());
            File.Copy(split.VideoOutputPath, vidB, overwrite: true);

            var result = await LivePhotoMergeScanService.ScanAsync(new MergeScanOptions
            {
                InputDirectory = workspace.RootDirectory,
                Mode = PairingMode.Name,
                Recursive = true
            });

            // Each subdirectory pairs its own pair without conflict
            Assert.Equal(2, result.Pairs.Count);
            Assert.DoesNotContain(result.Diagnostics, d => d.Severity == ScanDiagnosticSeverity.Error);

            var pairA = result.Pairs.FirstOrDefault(p => p.ImagePath == imgA);
            Assert.NotNull(pairA);
            Assert.Equal(vidA, pairA.VideoPath);

            var pairB = result.Pairs.FirstOrDefault(p => p.ImagePath == imgB);
            Assert.NotNull(pairB);
            Assert.Equal(vidB, pairB.VideoPath);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    [Trait("Category", "FaultTolerance")]
    public async Task MergeScan_CorruptFileInDirectory_DoesNotAbortScanningOfValidPairs()
    {
        using var workspace = new TestFixtureWorkspace();

        // 1. Valid Apple Live Photo pair
        string imgHeic = Path.Combine(workspace.RootDirectory, "valid.heic");
        string vidMov = Path.Combine(workspace.RootDirectory, "valid.mov");
        File.Copy(TestSampleResolver.ResolveSample("苹果双文件.HEIC"), imgHeic);
        File.Copy(TestSampleResolver.ResolveSample("苹果双文件.MOV"), vidMov);

        // 2. Corrupted file with random bytes masquerading as JPG
        string corruptJpg = Path.Combine(workspace.RootDirectory, "corrupt.jpg");
        File.WriteAllBytes(corruptJpg, new byte[] { 0x01, 0x02, 0x03, 0x04, 0x99, 0x88 });

        // 3. Unmatched orphan video
        string orphanMp4 = Path.Combine(workspace.RootDirectory, "orphan.mp4");
        File.WriteAllBytes(orphanMp4, new byte[] { 0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70 });

        var result = await LivePhotoMergeScanService.ScanAsync(new MergeScanOptions
        {
            InputDirectory = workspace.RootDirectory,
            Mode = PairingMode.Name
        });

        // The scan must complete successfully, pairing the valid photo and keeping diagnostic for corrupt file
        Assert.Equal(ScanOperationStatus.Completed, result.Status);
        var pair = Assert.Single(result.Pairs);
        Assert.Equal(imgHeic, pair.ImagePath);
        Assert.Equal(vidMov, pair.VideoPath);

        // Corrupt file must have a diagnostic error, not aborting the scan
        Assert.Contains(result.Diagnostics, d => d.PrimaryPath == corruptJpg);
    }

    [Fact]
    [Trait("Category", "FaultTolerance")]
    public async Task DiscoveryScan_CorruptFileInDirectory_DiscoversValidLivePhotos()
    {
        using var workspace = new TestFixtureWorkspace();

        // 1. Valid Single-file Live Photo
        string validJpg = Path.Combine(workspace.RootDirectory, "valid.jpg");
        File.Copy(TestSampleResolver.ResolveSample("oppo.jpg"), validJpg);

        // 2. Corrupt file
        string corruptJpg = Path.Combine(workspace.RootDirectory, "corrupt.jpg");
        File.WriteAllBytes(corruptJpg, new byte[] { 0xFE, 0xED, 0xFA, 0xCE });

        var result = await LivePhotoDiscoveryService.ScanAsync(workspace.RootDirectory, DiscoveryScanMode.SplitOnly);

        // Valid photo must be discovered without scan failing
        Assert.Equal(ScanOperationStatus.Completed, result.Status);
        var validItem = Assert.Single(result.Items.Where(i => i.IsLivePhoto));
        Assert.Equal(validJpg, validItem.FilePath);
        Assert.Contains(result.Diagnostics, d => d.PrimaryPath == corruptJpg);
    }
}
