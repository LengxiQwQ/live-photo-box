using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using LivePhotoBox.Core.Tests.Support;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Media.Workspace;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using Xunit;

namespace LivePhotoBox.Core.Tests.Media;

// ==================== Merged from Media/RepairThumbnailTests.cs ====================

public sealed class RepairThumbnailTests
{
    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task LegacyDualJpeg_DiagnosesAndExportsWithRenamedConfirmedCompanion()
    {
        using var folder = new P9TargetTestInputs.Folder(nameof(LegacyDualJpeg_DiagnosesAndExportsWithRenamedConfirmedCompanion));
        string source = Path.Combine(folder.Path, "photo.jpg"), video = Path.Combine(folder.Path, "renamed-video.mp4");
        File.Copy(TestSampleResolver.ResolveSample("vivo双文件.jpg"), source);
        File.Copy(TestSampleResolver.ResolveSample("vivo双文件.mp4"), video);
        byte[] imageBytes = File.ReadAllBytes(source), videoBytes = File.ReadAllBytes(video);
        var diagnosis = await LivePhotoBox.Services.LivePhotoRepairService.AnalyzeFileAsync(source);
        Assert.NotEqual(LivePhotoBox.Models.RepairIssueType.Error, diagnosis.IssueType);
        Assert.NotEqual(LivePhotoBox.Models.RepairIssueType.Limited, diagnosis.IssueType);
        var repair = await LivePhotoBox.Services.LivePhotoRepairService.RepairImageFileAsync(
            source, folder.Path, true, false, new LivePhotoBox.Models.RepairOptions(), default, copyPerfect: true);
        Assert.True(repair.Status is "success" or "copied", repair.Message);
        Assert.NotNull(repair.Image);
        Assert.NotNull(repair.Video);
        Assert.Equal(videoBytes, File.ReadAllBytes(repair.Video!));
        var confirmed = await NativeMediaService.InspectMediaForDiscoveryAsync(repair.Image!, repair.Video, default);
        Assert.Equal(LivePhotoBox.Media.Models.SourceProtocol.VivoLegacyDualFile, confirmed.Facts?.Protocol);
        Assert.Equal(imageBytes, File.ReadAllBytes(source));
        Assert.Equal(videoBytes, File.ReadAllBytes(video));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task LegacyDualJpeg_MissingOrDuplicateCompanionIsNotAnImageReadFailure()
    {
        using var folder = new P9TargetTestInputs.Folder(nameof(LegacyDualJpeg_MissingOrDuplicateCompanionIsNotAnImageReadFailure));
        string source = Path.Combine(folder.Path, "photo.jpg");
        File.Copy(TestSampleResolver.ResolveSample("vivo双文件.jpg"), source);
        Assert.Equal(LivePhotoBox.Models.RepairIssueType.Limited,
            (await LivePhotoBox.Services.LivePhotoRepairService.AnalyzeFileAsync(source)).IssueType);
        File.Copy(TestSampleResolver.ResolveSample("vivo双文件.mp4"), Path.Combine(folder.Path, "first.mp4"));
        File.Copy(TestSampleResolver.ResolveSample("vivo双文件.mp4"), Path.Combine(folder.Path, "second.mp4"));
        Assert.Equal(LivePhotoBox.Models.RepairIssueType.Limited,
            (await LivePhotoBox.Services.LivePhotoRepairService.AnalyzeFileAsync(source)).IssueType);
        var repair = await LivePhotoBox.Services.LivePhotoRepairService.RepairImageFileAsync(
            source, folder.Path, true, false, new LivePhotoBox.Models.RepairOptions(), default);
        Assert.Equal("failed", repair.Status);
        Assert.Null(repair.Image);
        Assert.Null(repair.Video);
        Assert.Equal(3, Directory.GetFiles(folder.Path).Length);
    }
    [Fact]
    public async Task AppendedMedia_PreviewCleanupPreservesEveryOffsetAndTailByte()
    {
        using var folder = new P9TargetTestInputs.Folder(nameof(AppendedMedia_PreviewCleanupPreservesEveryOffsetAndTailByte));
        byte[] primary = P9TargetTestInputs.Image;
        byte[] payload = Encoding.ASCII.GetBytes("QVGA\0").Concat(primary).ToArray();
        int size = payload.Length + 2;
        byte[] tail = P9TargetTestInputs.Video;
        byte[] bytes = primary[..2].Concat(new byte[] {255,226,(byte)(size >> 8),(byte)size})
            .Concat(payload).Concat(primary[2..]).Concat(tail).ToArray();
        string source = Path.Combine(folder.Path, "source.jpg"), output = Path.Combine(folder.Path, "output.jpg");
        File.WriteAllBytes(source, bytes);
        Assert.True((await NativeMediaService.ProbeImageExifRepairAsync(source, 1, default)).Supported);
        Assert.Equal(1u, (await NativeMediaService.RepairImageExifAsync(source, output, 1, default)).Changes);
        byte[] actual = File.ReadAllBytes(output);
        byte[] expected = bytes.ToArray();
        expected[3] = 0xfe;
        Array.Clear(expected, 6, payload.Length);
        Assert.Equal(expected, actual);
        Assert.Equal(tail, actual[^tail.Length..]);
        Assert.Equal(0u, (await NativeMediaService.ProbeImageExifRepairAsync(output, 1, default)).Changes);
        Assert.Equal(bytes, File.ReadAllBytes(source));
    }

    [Theory]
    [InlineData("vivo.jpg")]
    [InlineData("小米.jpg")]
    [InlineData("OPPO.jpg")]
    [InlineData("一加.jpg")]
    [InlineData("红米老款-GV1.JPG")]
    [InlineData("华为-Mate80.jpg")]
    [InlineData("荣耀.jpg")]
    [Trait("Category", "RealSamples")]
    public async Task AllDevicesScan_DoesNotRejectCompositeJpegAsStandalone(string name)
    {
        string source = TestSampleResolver.ResolveSample(name);
        byte[] hash = SHA256.HashData(File.ReadAllBytes(source));
        var analysis = await LivePhotoBox.Services.LivePhotoRepairService.AnalyzeFileAsync(source);
        Assert.NotEqual(LivePhotoBox.Models.RepairIssueType.Error, analysis.IssueType);
        Assert.NotEqual(LivePhotoBox.Models.RepairIssueType.NonApple, analysis.IssueType);
        Assert.DoesNotContain("standalone", analysis.IssueDescription);
        Assert.Equal(hash, SHA256.HashData(File.ReadAllBytes(source)));
    }

    [Fact]
    public async Task UnsupportedPreview_IsAProbeResultRatherThanAnException()
    {
        using var folder = new P9TargetTestInputs.Folder(nameof(UnsupportedPreview_IsAProbeResultRatherThanAnException));
        byte[] primary = P9TargetTestInputs.Image;
        byte[] bytes = primary[..2].Concat(new byte[] {255,226,0,7,255,216,255,219,0}).Concat(primary[2..]).ToArray();
        string source = Path.Combine(folder.Path, "source.jpg");
        File.WriteAllBytes(source, bytes);
        var probe = await NativeMediaService.ProbeImageExifRepairAsync(source, 1, default);
        Assert.False(probe.Supported);
        Assert.NotEmpty(probe.Diagnostic!);
        var analysis = await LivePhotoBox.Services.LivePhotoRepairService.AnalyzeFileAsync(source);
        Assert.Equal(LivePhotoBox.Models.RepairIssueType.Limited, analysis.IssueType);
        Assert.Equal(bytes, File.ReadAllBytes(source));
    }
    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task AppleHeif_RemovesThumbnailGraphButRetainsEveryOtherItemByte()
    {
        using var folder = new P9TargetTestInputs.Folder(nameof(AppleHeif_RemovesThumbnailGraphButRetainsEveryOtherItemByte));
        string source = Path.Combine(folder.Path, "source.heic"), output = Path.Combine(folder.Path, "output.heic");
        byte[] bytes = File.ReadAllBytes(TestSampleResolver.ResolveSample("苹果双文件.HEIC"));
        File.WriteAllBytes(source, bytes);
        var before = W3IndependentHeifParser.Parse(bytes);
        uint thumbnail = Assert.Single(before.References, r => r.Type == "thmb" && r.Targets.Contains(before.PrimaryItemId)).From;
        Assert.Equal(1u, (await NativeMediaService.RepairImageExifAsync(source, null, 1, default)).Changes);
        Assert.False(File.Exists(output));
        var result = await NativeMediaService.RepairImageExifAsync(source, output, 1, default);
        Assert.Equal(1u, result.Changes);
        byte[] repaired = File.ReadAllBytes(output);
        var after = W3IndependentHeifParser.Parse(repaired);
        Assert.Equal(before.PrimaryItemId, after.PrimaryItemId);
        Assert.Equal(bytes.Length, repaired.Length);
        Assert.DoesNotContain(after.Items, i => i.ItemId == thumbnail);
        Assert.DoesNotContain(after.References, r => r.Type == "thmb" && r.Targets.Contains(before.PrimaryItemId));
        foreach (var item in before.Items.Where(i => i.ItemId != thumbnail))
        {
            var retained = Assert.Single(after.Items, i => i.ItemId == item.ItemId);
            Assert.Equal(item.ItemType, retained.ItemType);
            Assert.Equal(item.Ranges.Count, retained.Ranges.Count);
            for (int i = 0; i < item.Ranges.Count; ++i)
            {
                var a = item.Ranges[i]; var b = retained.Ranges[i];
                Assert.Equal(a.Length, b.Length);
                Assert.Equal(bytes.AsSpan((int)a.Offset, (int)a.Length).ToArray(),
                    repaired.AsSpan((int)b.Offset, (int)b.Length).ToArray());
            }
        }
        Assert.Equal(0u, (await NativeMediaService.RepairImageExifAsync(output, null, 1, default)).Changes);
        Assert.Equal(bytes, File.ReadAllBytes(source));
    }

    [Theory]
    [InlineData("", 0xe2)]
    [InlineData("QVGA\0", 0xe2)]
    [InlineData("BGTH", 0xe2)]
    [InlineData("XMTH12345", 0xe2)]
    [InlineData("JFXX\0\u0010", 0xe0)]
    public async Task JpegPreview_IsRemovedWithoutChangingPrimaryOrOrdinaryMarkers(string prefix, int marker)
    {
        using var folder = new P9TargetTestInputs.Folder(nameof(JpegPreview_IsRemovedWithoutChangingPrimaryOrOrdinaryMarkers) + marker + Convert.ToHexString(Encoding.ASCII.GetBytes(prefix)));
        byte[] primary = P9TargetTestInputs.Image;
        byte[] payload = Encoding.ASCII.GetBytes(prefix).Concat(primary).ToArray();
        int size = payload.Length + 2;
        Assert.InRange(size, 2, 65535);
        byte[] bytes = primary[..2].Concat(new byte[] {255, (byte)marker, (byte)(size >> 8), (byte)size})
            .Concat(payload).Concat(primary[2..]).ToArray();
        string source = Path.Combine(folder.Path, "source.jpg"), output = Path.Combine(folder.Path, "output.jpg");
        File.WriteAllBytes(source, bytes);
        Assert.Equal(1u, (await NativeMediaService.RepairImageExifAsync(source, null, 1, default)).Changes);
        Assert.Equal(1u, (await NativeMediaService.RepairImageExifAsync(source, output, 1, default)).Changes);
        Assert.Equal(primary, File.ReadAllBytes(output));
        Assert.Equal(bytes, File.ReadAllBytes(source));
        Assert.Equal(0u, (await NativeMediaService.RepairImageExifAsync(output, null, 1, default)).Changes);
    }

    [Fact]
    public async Task MalformedPreview_DoesNotPublishOrAlterSource()
    {
        using var folder = new P9TargetTestInputs.Folder(nameof(MalformedPreview_DoesNotPublishOrAlterSource));
        byte[] primary = P9TargetTestInputs.Image;
        byte[] bytes = primary[..2].Concat(new byte[] {255,226,0,7,255,216,255,219,0}).Concat(primary[2..]).ToArray();
        string source = Path.Combine(folder.Path, "source.jpg"), output = Path.Combine(folder.Path, "output.jpg");
        File.WriteAllBytes(source, bytes);
        await Assert.ThrowsAsync<InvalidOperationException>(() => NativeMediaService.RepairImageExifAsync(source, output, 1, default));
        Assert.False(File.Exists(output));
        Assert.Equal(SHA256.HashData(bytes), SHA256.HashData(File.ReadAllBytes(source)));
    }
    [Theory]
    [InlineData("auxl")]
    [InlineData("dimg")]
    public async Task HeifSharedOrAuxiliaryThumbnail_RefusesWithoutPublishing(string extraRelation)
    {
        using var folder = new P9TargetTestInputs.Folder(nameof(HeifSharedOrAuxiliaryThumbnail_RefusesWithoutPublishing) + extraRelation);
        byte[] bytes = W3HeifSyntheticBuilder.Build(
            [new(1,extraRelation == "dimg" ? "grid" : "hvc1",0,8), new(2,"hvc1",8,8)],
            [new("thmb",2,[1]), new(extraRelation, extraRelation == "auxl" ? (ushort)2 : (ushort)1,
                extraRelation == "auxl" ? [(ushort)1] : [(ushort)2])], primaryDimensions: true);
        string source = Path.Combine(folder.Path,"source.heic"), output = Path.Combine(folder.Path,"output.heic");
        File.WriteAllBytes(source,bytes);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => NativeMediaService.RepairImageExifAsync(source,output,1,default));
        Assert.Contains("relationship",failure.Message);
        Assert.False(File.Exists(output)); Assert.Equal(bytes,File.ReadAllBytes(source));
    }

    [Fact]
    public async Task HeifThumbnailCleanup_RetainsUnrelatedGainMapRelationshipAndPayload()
    {
        using var folder = new P9TargetTestInputs.Folder(nameof(HeifThumbnailCleanup_RetainsUnrelatedGainMapRelationshipAndPayload));
        byte[] bytes = W3HeifSyntheticBuilder.Build(
            [new(1,"hvc1",0,8),new(2,"hvc1",8,8),new(3,"hvc1",16,8,"urn:com:apple:photo:2020:aux:hdrgainmap")],
            [new("thmb",2,[1]),new("auxl",3,[1])], primaryDimensions: true);
        string source = Path.Combine(folder.Path,"source.heic"), output = Path.Combine(folder.Path,"output.heic");
        File.WriteAllBytes(source,bytes);
        var before = W3IndependentHeifParser.Parse(bytes);
        Assert.Equal(1u,(await NativeMediaService.RepairImageExifAsync(source,output,1,default)).Changes);
        byte[] repaired = File.ReadAllBytes(output);var after = W3IndependentHeifParser.Parse(repaired);
        Assert.DoesNotContain(after.Items,i=>i.ItemId==2);
        var aux = Assert.Single(after.Auxiliaries); Assert.Equal(3u,aux.ItemId); Assert.Equal(1u,aux.OwnerItemId);
        var oldItem=Assert.Single(before.Items,i=>i.ItemId==3);var item=Assert.Single(after.Items,i=>i.ItemId==3);
        var a=Assert.Single(oldItem.Ranges);var b=Assert.Single(item.Ranges);
        Assert.Equal(bytes.AsSpan((int)a.Offset,(int)a.Length).ToArray(),repaired.AsSpan((int)b.Offset,(int)b.Length).ToArray());
        Assert.Equal(bytes,File.ReadAllBytes(source));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task JfifRgbThumbnailAndUnrelatedAppSegment_AreHandledPrecisely(bool strip)
    {
        using var folder = new P9TargetTestInputs.Folder(nameof(JfifRgbThumbnailAndUnrelatedAppSegment_AreHandledPrecisely)+strip);
        byte[] primary=P9TargetTestInputs.Image;
        byte[] jfif=[255,224,0,19,74,70,73,70,0,1,1,0,0,1,0,1,1,1,11,22,33];
        byte[] unrelated=[255,226,0,10,85,78,75,78,79,87,78,0];
        // The neutral fixture may already contain JFIF; remove its existing APP0.
        int pos=2;
        while(pos<primary.Length && primary[pos]==255 && primary[pos+1]==224)
            pos+=2+(primary[pos+2]<<8)+primary[pos+3];
        byte[] bytes=primary[..2].Concat(jfif).Concat(unrelated).Concat(primary[pos..]).ToArray();
        string source=Path.Combine(folder.Path,"source.jpg"),output=Path.Combine(folder.Path,"output.jpg");File.WriteAllBytes(source,bytes);
        uint actions=strip?1u:2u;var result=await NativeMediaService.RepairImageExifAsync(source,output,actions,default);
        Assert.Equal(strip?1u:0u,result.Changes);
        if(strip){byte[] expected=bytes[..20].Concat(bytes[23..]).ToArray();expected[5]=16;expected[18]=expected[19]=0;Assert.Equal(expected,File.ReadAllBytes(output));}
        else Assert.False(File.Exists(output));
        Assert.Equal(bytes,File.ReadAllBytes(source));
    }

}

// ==================== Merged from Media/HuaweiRepairTests.cs ====================

public sealed class HuaweiRepairTests
{
    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task CancelAfterMovieStaging_CleansOwnedIntermediatesAndRetainsSource()
    {
        string source = TestSampleResolver.ResolveSample("华为Mate80.heic");
        byte[] hash = SHA256.HashData(File.ReadAllBytes(source));
        string root;
        using (var workspace = new MediaWorkspace())
        using (var cancellation = new CancellationTokenSource())
        {
            root = workspace.RootDirectory;
            string output = workspace.AllocateFilePath("huawei", ".heic");
            Task<HuaweiRepairObservation> repair = NativeHuaweiRepair.RunAsync(source, output, 8, cancellation.Token);
            string movie = Path.Combine(root, "huawei-source.mp4");
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (!File.Exists(movie) && !repair.IsCompleted && DateTime.UtcNow < deadline)
                await Task.Delay(10);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await repair.WaitAsync(TimeSpan.FromSeconds(20)));
            Assert.True(File.Exists(movie), "Cancellation must exercise a registered intermediate, not just pre-start cancellation.");
            Assert.False(File.Exists(output));
        }
        Assert.False(Directory.Exists(root));
        Assert.Equal(hash, SHA256.HashData(File.ReadAllBytes(source)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "DerivedRealSamples")]
    public async Task IndependentPreviewRepairRetainsUnknownMetadataAndEntireHuaweiMovie(bool selectVideo)
    {
        using var workspace = new TestFixtureWorkspace();
        string sample = TestSampleResolver.ResolveSample("华为Mate80.heic");
        var facts = await NativeMediaService.InspectMediaAsync(sample, null, default);
        byte[] real = File.ReadAllBytes(sample);
        byte[] jpeg = P9TargetTestInputs.Image;
        byte[] opaque = System.Text.Encoding.UTF8.GetBytes("Unfamiliar vendor note: retain these exact bytes.");
        static byte[] Segment(byte marker, byte[] value) => new byte[] {255, marker,
            (byte)((value.Length + 2) >> 8), (byte)(value.Length + 2)}.Concat(value).ToArray();
        byte[] exif = {69,120,105,102,0,0,73,73,42,0,8,0,0,0,1,0,18,1,3,0,1,0,0,0,2,0,0,0,0,0,0,0};
        byte[] input = jpeg[..2].Concat(Segment(0xef, opaque)).Concat(Segment(0xe1, exif)).Concat(Segment(0xe2, jpeg))
            .Concat(jpeg[2..]).Concat(real.AsSpan((int)facts.MotionVideo!.ByteOffset).ToArray()).ToArray();
        string path = Path.Combine(workspace.RootDirectory, "huawei-preview.jpg");
        File.WriteAllBytes(path, input);
        var result = await LivePhotoRepairService.RepairImageFileAsync(path, Path.Combine(workspace.RootDirectory, "out"),
            true, false, new RepairOptions { FixVideoRotation = selectVideo }, default);
        Assert.Equal("success", result.Status);
        Assert.NotNull(result.Image);
        Assert.DoesNotContain("_isolated", result.Image!);
        byte[] output = File.ReadAllBytes(result.Image!);
        Assert.True(output.AsSpan().IndexOf(opaque) >= 0);
        var after = await NativeMediaService.InspectMediaAsync(result.Image!, null, default);
        if (!selectVideo) Assert.Equal(SHA256.HashData(real.AsSpan((int)facts.MotionVideo.ByteOffset)),
            SHA256.HashData(output.AsSpan((int)after.MotionVideo!.ByteOffset)));
        else Assert.Equal(0u, (await NativeHuaweiRepair.RunAsync(result.Image!, null, 8, default)).Changed);
        var checkedImage = await NativeHuaweiRepair.RunAsync(result.Image!, null, 3, default);
        Assert.Equal(1u, checkedImage.ImageOrientation);
        Assert.Equal(0u, checkedImage.Changed);
        Assert.Equal(input, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData("华为Mate80.heic")]
    [InlineData("华为-Mate80.jpg")]
    [Trait("Category", "RealSamples")]
    public async Task HuaweiRecognizedOutsideDefaultScope_OriginalAndEmbeddedMovieRetained(string name)
    {
        using var workspace = new TestFixtureWorkspace();
        string path = Path.Combine(workspace.RootDirectory, name);
        File.Copy(TestSampleResolver.ResolveSample(name), path);
        byte[] original = File.ReadAllBytes(path);
        var skipped = await LivePhotoRepairService.AnalyzeFileAsync(path, default, defaultDevicesOnly: true);
        // Default lightweight discovery may leave a HEIF Apple-ID capability
        // incomplete; that is an honest limited diagnosis, not deep inspection.
        Assert.Contains(skipped.IssueType, new[] { RepairIssueType.NonApple, RepairIssueType.Limited });
        Assert.False(skipped.NeedsRepair);
        var analysis = await LivePhotoRepairService.AnalyzeFileAsync(path);
        Assert.Equal(RepairIssueType.NeedsRebuild, analysis.IssueType);
        Assert.Equal(90, analysis.VideoRotationAngle);
        Assert.DoesNotContain("codestream cannot be verified", analysis.IssueDescription);
        string output = Path.Combine(workspace.RootDirectory, "out");
        var defaultResult = await LivePhotoRepairService.RepairImageFileAsync(path, output, false, false, new(), default);
        Assert.Equal("skipped", defaultResult.Status);
        Assert.False(Directory.Exists(output));
        var limited = await LivePhotoRepairService.RepairImageFileAsync(path, output, true, false, new(), default);
        Assert.Equal("success", limited.Status);
        Assert.NotNull(limited.Image);
        var fixedVideo = await NativeHuaweiRepair.RunAsync(limited.Image!, null, 15, default);
        Assert.True(fixedVideo.Supported, fixedVideo.Details);
        Assert.Equal(0u, fixedVideo.Changed);
        Assert.Equal(0u, fixedVideo.Pending);
        var repeat = await LivePhotoRepairService.RepairImageFileAsync(limited.Image!, output, true, false, new(), default);
        Assert.Equal("healthy", repeat.Status);
        // Photo-only selection is explicit: no video repair or HDR conversion.
        var result = await LivePhotoRepairService.RepairImageFileAsync(path, output, true, false,
            new RepairOptions { FixVideoRotation = false }, default, copyPerfect: true);
        Assert.Equal("copied", result.Status);
        Assert.NotNull(result.Image);
        var before = await NativeMediaService.InspectMediaAsync(path, null, default);
        var after = await NativeMediaService.InspectMediaAsync(result.Image!, null, default);
        Assert.Equal(before.Protocol, after.Protocol);
        Assert.Equal(before.Timing.CoverTimestampUs, after.Timing.CoverTimestampUs);
        Assert.Equal(before.MotionVideo!.ByteLength, after.MotionVideo!.ByteLength);
        byte[] repaired = File.ReadAllBytes(result.Image!);
        Assert.Equal(SHA256.HashData(original.AsSpan((int)before.MotionVideo.ByteOffset)),
            SHA256.HashData(repaired.AsSpan((int)after.MotionVideo.ByteOffset)));
        Assert.Equal(original, File.ReadAllBytes(path));
        var again = await NativeHuaweiRepair.RunAsync(result.Image!, null, 6, default);
        Assert.True(again.Supported, again.Details);
        Assert.Equal(0u, again.Changed);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task DamagedHuaweiTrailerIsAnItemResult_NotAnUnhandledException()
    {
        using var workspace = new TestFixtureWorkspace();
        string path = Path.Combine(workspace.RootDirectory, "broken.heic");
        byte[] bytes = File.ReadAllBytes(TestSampleResolver.ResolveSample("华为Mate80.heic"));
        bytes[^15] = (byte)'X';
        File.WriteAllBytes(path, bytes);
        var analysis = await LivePhotoRepairService.AnalyzeFileAsync(path);
        Assert.Equal(RepairIssueType.Error, analysis.IssueType);
        Assert.Equal(bytes, File.ReadAllBytes(path));
    }
}

// ==================== Merged from Media/SamsungRepairTests.cs ====================

public sealed class SamsungRepairTests
{
    [Fact]
    public void VersionedRequestAndResult_HaveStableLayouts()
    {
        Assert.Equal(80,Marshal.SizeOf<NativeSamsungRepairRequest>());
        Assert.Equal(2080,Marshal.SizeOf<NativeSamsungRepairResult>());
    }

    [Fact]
    [Trait("Category","RealSamples")]
    public unsafe void ChangedSourceFingerprint_IsRejectedBeforeStaging()
    {
        using var folder=new P9TargetTestInputs.Folder(nameof(ChangedSourceFingerprint_IsRejectedBeforeStaging));
        using var workspace=new MediaWorkspace();
        string source=Path.Combine(folder.Path,"source.jpg"),output=Path.Combine(folder.Path,"output.jpg");
        File.Copy(TestSampleResolver.ResolveSample("三星.jpg"),source);
        var identity=WindowsFileIdentity.Capture(source);
        var request=new NativeSamsungRepairRequest {StructSize=80,ApiVersion=1,Actions=15,
            ExpectedIdentity=new NativeFileIdentity {VolumeSerial=identity.VolumeSerialNumber,FileIndex=identity.FileIndex,
                FileSize=(ulong)new FileInfo(source).Length,LinkCount=identity.LinkCount}};
        byte[] hash=SHA256.HashData(File.ReadAllBytes(source));for(int i=0;i<32;++i)request.SourceSha256[i]=hash[i];
        // Replay against a different same-length source, without touching originals.
        byte[] changed=File.ReadAllBytes(source);changed[100]^=1;File.WriteAllBytes(source,changed);
        var result=new NativeSamsungRepairResult {StructSize=2080,ApiVersion=1};
        using var context=NativeContext.Create(default);
        Assert.Equal(NativeResult.SourceChanged,NativeMethods.RepairSamsung(context.Handle,source,workspace.RootDirectory,output,ref request,ref result));
        Assert.Empty(Directory.GetFiles(workspace.RootDirectory));Assert.False(File.Exists(output));Assert.Equal(changed,File.ReadAllBytes(source));
    }

    [Theory]
    [InlineData("三星.jpg")]
    [InlineData("三星.heic")]
    [Trait("Category","RealSamples")]
    public async Task DefaultDeviceFilter_DiagnosesSamsung(string name)
    {
        using var folder=new P9TargetTestInputs.Folder(nameof(DefaultDeviceFilter_DiagnosesSamsung)+Path.GetExtension(name));
        string source=TestSampleResolver.ResolveSample(name);
        string hash=Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(source)));
        var result=await LivePhotoRepairService.RepairImageFileAsync(source,folder.Path,false,true,new RepairOptions(),default);
        Assert.Equal("planned",result.Status);Assert.Empty(Directory.GetFiles(folder.Path));
        Assert.Equal(hash,Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(source))));
    }
    [Theory]
    [InlineData("vivo.jpg")]
    [InlineData("vivo双文件.jpg")]
    [Trait("Category","RealSamples")]
    public async Task DefaultDeviceFilter_SkipsOtherMotionPhotoVendors(string name)
    {
        using var folder=new P9TargetTestInputs.Folder(nameof(DefaultDeviceFilter_SkipsOtherMotionPhotoVendors));
        string source=TestSampleResolver.ResolveSample(name);
        string hash=Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(source)));
        var result=await LivePhotoRepairService.RepairImageFileAsync(source,folder.Path,false,false,new RepairOptions(),default);
        Assert.Equal("skipped",result.Status);Assert.Empty(Directory.GetFiles(folder.Path));
        var analysis=await LivePhotoRepairService.AnalyzeFileAsync(source,default,defaultDevicesOnly:true);
        Assert.Equal(RepairIssueType.NonApple,analysis.IssueType);
        Assert.False(analysis.NeedsRepair);
        Assert.Equal(hash,Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(source))));
    }

    [Fact]
    public async Task DefaultDeviceFilter_DoesNotTreatMalformedJpegAsOutOfScope()
    {
        using var folder=new P9TargetTestInputs.Folder(nameof(DefaultDeviceFilter_DoesNotTreatMalformedJpegAsOutOfScope));
        string source=Path.Combine(folder.Path,"broken.jpg");
        File.WriteAllBytes(source,[0xff,0xd8,0xff]);
        var analysis=await LivePhotoRepairService.AnalyzeFileAsync(source,default,defaultDevicesOnly:true);
        Assert.Equal(RepairIssueType.Limited,analysis.IssueType);
        Assert.False(analysis.NeedsRepair);
        Assert.Contains("incomplete", analysis.IssueDescription, StringComparison.OrdinalIgnoreCase);
    }

}
