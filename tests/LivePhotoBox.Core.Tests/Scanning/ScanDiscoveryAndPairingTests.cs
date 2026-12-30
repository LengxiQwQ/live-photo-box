namespace LivePhotoBox.Core.Tests.Media
{
    using System.Buffers.Binary;
    using System.IO;
    using System.Linq;
    using System.Text;
    using System.Threading.Tasks;
    using System.Threading;
    using System;
    using LivePhotoBox.Core.Tests.Protocols;
    using LivePhotoBox.Core.Tests.Support;
    using LivePhotoBox.Interop;
    using LivePhotoBox.Media.Inspection;
    using LivePhotoBox.Media.Models;
    using LivePhotoBox.Models;
    using LivePhotoBox.Services;
    using Xunit.Abstractions;
    using Xunit;

    // ==================== Merged from Media/LightweightScanTests.cs ====================

    public sealed class LightweightScanTests(ITestOutputHelper output)
    {
        [Fact]
        public async Task FilenameSelection_DoesNotOpenMedia_EvenWhenUnreadable()
        {
            using var ws = new TestFixtureWorkspace();
            string image = Path.Combine(ws.RootDirectory,"same.jpg"), video = Path.Combine(ws.RootDirectory,"same.mp4");
            File.WriteAllText(image,"not media"); File.WriteAllText(video,"not media");
            using var imageLock = File.Open(image,FileMode.Open,FileAccess.ReadWrite,FileShare.None);
            using var videoLock = File.Open(video,FileMode.Open,FileAccess.ReadWrite,FileShare.None);
            using var session = new DiscoveryInspectionSession();
            var result = await LivePhotoMergeScanService.ScanAsync(new() { InputDirectory = ws.RootDirectory },default,null,session);
            var pair = Assert.Single(result.Pairs);
            Assert.Equal(SelectionIntent.UserComposition,pair.SelectionIntent);
            Assert.Equal(PairingKind.FilenameCompositionRequest,pair.PairingKind);
            Assert.Equal(0,session.SingleInspections + session.PairInspections + session.CandidateInspections + session.HintInspections);
            Assert.Equal(0UL,session.CandidateBytesRead);
            File.WriteAllText(Path.Combine(ws.RootDirectory,"same.heic"),"third member");
            result = await LivePhotoMergeScanService.ScanAsync(new() { InputDirectory = ws.RootDirectory });
            Assert.Empty(result.Pairs);Assert.Contains(result.Diagnostics,d=>d.DiagnosticCode=="ConflictMultipleMedia");
        }

        [Theory]
        [InlineData("苹果-双文件.JPG", DiscoveryCapability.AppleId)]
        [InlineData("苹果-双文件.MOV", DiscoveryCapability.AppleId)]
        [InlineData("苹果双文件.HEIC", DiscoveryCapability.AppleId)]
        [InlineData("vivo双文件.jpg", DiscoveryCapability.VivoId)]
        [InlineData("vivo双文件.mp4", DiscoveryCapability.VivoId)]
        [Trait("Category","RealSamples")]
        internal async Task SelectedIdentity_IsBoundedAndReusable(string sample, DiscoveryCapability capability)
        {
            using var ws = new TestFixtureWorkspace();
            string path = Path.Combine(ws.RootDirectory,"renamed"+Path.GetExtension(sample));
            File.Copy(TestSampleResolver.ResolveSample(sample),path);
            var index = new FileIndexService();
            var facts = await Task.WhenAll(Enumerable.Range(0,8).Select(_=>index.GetAsync(path,capability,default)));
            Assert.NotNull(facts[0]?.Pairing);
            Assert.All(facts,f=>Assert.Same(facts[0],f));
            Assert.Equal(1,index.Reads);
            Assert.Equal(FactState.Found,facts[0]!.State);
            Assert.InRange(facts[0]!.BytesRead,1UL,4UL*1024*1024);
            output.WriteLine($"{sample}: bytes={facts[0]!.BytesRead}; reads={facts[0]!.ReadCount}");
            // No persistent lease: editing invalidates and causes one new capability read.
            File.SetLastWriteTimeUtc(path,File.GetLastWriteTimeUtc(path).AddSeconds(2));
            await index.GetAsync(path,capability,default);
            Assert.Equal(2,index.Reads);
            File.Delete(path);
            var missing = await index.GetAsync(path, capability, default);
            Assert.NotNull(missing);
            Assert.Equal(FactState.ReadFailed, missing!.State);
            Assert.Null(missing.Pairing);
            Assert.False(string.IsNullOrWhiteSpace(missing.Diagnostic));
        }

        [Theory]
        [InlineData("红米老款-GV1.JPG")]
        [InlineData("oppo.jpg")]
        [InlineData("vivo.jpg")]
        [InlineData("三星.jpg")]
        [InlineData("三星.heic")]
        [InlineData("华为-Mate80.jpg")]
        [InlineData("华为Mate80.heic")]
        [InlineData("荣耀.jpg")]
        [Trait("Category","RealSamples")]
        public async Task SingleFileMarkers_SelectWithoutFullInspection(string sample)
        {
            using var session = new DiscoveryInspectionSession();
            var path = TestSampleResolver.ResolveSample(sample);
            var result = await LivePhotoDiscoveryService.ScanFilesAsync(new() { ExplicitFiles = new[]{path} },DiscoveryScanMode.SplitOnly,session:session);
            Assert.True(Assert.Single(result.Items).IsLivePhoto);
            Assert.Equal(0,session.SingleInspections+session.PairInspections+session.HintInspections);
            output.WriteLine($"{sample}: {result.Items[0].Protocol}; bytes={session.CandidateBytesRead}; partial={result.IsPartial}");
        }

        [Theory]
        [InlineData("苹果-双文件.JPG")]
        [InlineData("苹果双文件.HEIC")]
        [InlineData("vivo双文件.jpg")]
        [Trait("Category","RealSamples")]
        public async Task DualFileIdentity_DoesNotMeanSingleFileLive(string sample)
        {
            var result = await LivePhotoDiscoveryService.ScanFilesAsync(new() { ExplicitFiles = new[]{TestSampleResolver.ResolveSample(sample)} },DiscoveryScanMode.SplitOnly);
            Assert.False(Assert.Single(result.Items).IsLivePhoto);
        }

        [Fact]
        public async Task VivoIdCapability_DoesNotMisclassifySyntheticVivoX300SingleFileAsLegacyDual()
        {
            using var ws = new TestFixtureWorkspace();
            string bundleDir = Path.Combine(ws.RootDirectory, "bundle");
            Directory.CreateDirectory(bundleDir);
            var bundle = P9TargetTestInputs.Bundle(bundleDir, cover: 0L);

            string vivoX300Path = Path.Combine(ws.RootDirectory, "vivo_x300_single.jpg");
            await StructuredTargetWriterService.WriteAsync(
                bundle,
                OutputProfile.Create(TargetProtocol.VivoLivePhoto, OutputMediaFormat.JpegMp4),
                vivoX300Path,
                ws.RootDirectory,
                overwriteExisting: false,
                CancellationToken.None);

            var vivoIdCandidate = await NativeMediaCandidate.ReadAsync(vivoX300Path, default, DiscoveryCapability.VivoId);
            Assert.NotNull(vivoIdCandidate);
            Assert.Null(vivoIdCandidate!.Pairing);
            Assert.Equal(FactState.NotFound, vivoIdCandidate.State);

            var singleMarker = await NativeMediaCandidate.ReadAsync(vivoX300Path, default, DiscoveryCapability.SingleFileMarker);
            Assert.NotNull(singleMarker);
            Assert.NotEqual(SourceProtocol.Unknown, singleMarker!.SingleFileProtocol);
            Assert.Null(singleMarker.Pairing);

            var scan = await LivePhotoDiscoveryService.ScanFilesAsync(
                new() { ExplicitFiles = [vivoX300Path] },
                DiscoveryScanMode.VivoMatch);
            Assert.Empty(scan.DualFilePairs);
            var item = Assert.Single(scan.Items);
            Assert.NotEqual(LivePhotoType.DualFile, item.LivePhotoType);
            Assert.NotEqual(SourceProtocol.VivoLegacyDualFile, item.Protocol);
        }

        [Fact]
        [Trait("Category","RealSamples")]
        public async Task VivoIdCapability_DoesNotMisclassifyRealVivoX300SingleFileAsLegacyDual()
        {
            string vivoX300Path = TestSampleResolver.ResolveSample("vivo.jpg");
            var vivoIdCandidate = await NativeMediaCandidate.ReadAsync(vivoX300Path, default, DiscoveryCapability.VivoId);
            Assert.NotNull(vivoIdCandidate);
            Assert.Null(vivoIdCandidate!.Pairing);
            Assert.Equal(FactState.NotFound, vivoIdCandidate.State);

            var mergeScan = await LivePhotoMergeScanService.ScanAsync(new MergeScanOptions
            {
                ExplicitFiles = [vivoX300Path, TestSampleResolver.ResolveSample("vivo双文件.mp4")],
                Mode = PairingMode.Vivo
            });
            Assert.Empty(mergeScan.Pairs);
        }

        [Fact]
        [Trait("Category","RealSamples")]
        public async Task IdentityIndex_CrossDirectoryRenamedAndIncrementalDuplicate()
        {
            using var ws = new TestFixtureWorkspace();
            Directory.CreateDirectory(Path.Combine(ws.RootDirectory,"a"));Directory.CreateDirectory(Path.Combine(ws.RootDirectory,"b"));
            File.Copy(TestSampleResolver.ResolveSample("苹果-双文件.JPG"),Path.Combine(ws.RootDirectory,"a","renamed.jpg"));
            File.Copy(TestSampleResolver.ResolveSample("苹果-双文件.MOV"),Path.Combine(ws.RootDirectory,"b","other.mov"));
            var options = new MergeScanOptions { InputDirectory = ws.RootDirectory, Recursive = true, Mode = PairingMode.Cid };
            using var session = new DiscoveryInspectionSession();
            Assert.Single((await LivePhotoMergeScanService.ScanAsync(options,default,null,session)).Pairs);
            File.Copy(TestSampleResolver.ResolveSample("苹果-双文件.MOV"),Path.Combine(ws.RootDirectory,"a","duplicate.mov"));
            var conflict = await LivePhotoMergeScanService.ScanAsync(options,default,null,session);
            Assert.Empty(conflict.Pairs);Assert.Contains(conflict.Diagnostics,d=>d.DiagnosticCode=="ConflictDuplicateIdentity");
            Assert.Equal(0,session.SingleInspections+session.PairInspections+session.HintInspections);
        }

        [Fact]
        [Trait("Category","DerivedRealSamples")]
        public async Task AppleUuidCase_IsEquivalentAtDiscoveryAndExecution()
        {
            using var ws=new TestFixtureWorkspace();
            string image=Path.Combine(ws.RootDirectory,"image.jpg"),video=Path.Combine(ws.RootDirectory,"other.mov");
            File.Copy(TestSampleResolver.ResolveSample("苹果-双文件.JPG"),image);
            var hint=await NativePairingHint.ReadAsync(image,default);Assert.NotNull(hint);
            byte[] bytes=File.ReadAllBytes(TestSampleResolver.ResolveSample("苹果-双文件.MOV"));
            byte[] original=Encoding.UTF8.GetBytes(hint.Identifier),lower=Encoding.UTF8.GetBytes(hint.Identifier.ToLowerInvariant());
            int replacements=0;
            for(int i=0;i<=bytes.Length-original.Length;i++)
                if(bytes.AsSpan(i,original.Length).SequenceEqual(original)){lower.CopyTo(bytes,i);i+=original.Length-1;replacements++;}
            Assert.True(replacements>0);File.WriteAllBytes(video,bytes);
            var result=await LivePhotoMergeScanService.ScanAsync(new(){InputDirectory=ws.RootDirectory,Mode=PairingMode.Cid});
            Assert.Single(result.Pairs);
            Assert.Null(await ProductInputAssessment.RejectionAsync(image,video,default,SelectionIntent.AppleIdentity));
        }

        [Theory]
        [InlineData(0,0)] [InlineData(1,1)] [InlineData(2,2)] [InlineData(3,0)]
        public void MergeSettingsMigration_PreservesValidChoices(int old,int expected) => Assert.Equal(expected,ScanSettingsMigration.MapMerge(old));
        [Theory]
        [InlineData(0,0)] [InlineData(1,0)] [InlineData(5,5)] [InlineData(8,0)] [InlineData(9,0)]
        public void SplitSettingsMigration_RemovesDualFileChoices(int old,int expected) => Assert.Equal(expected,ScanSettingsMigration.MapSplit(old));

        private static byte[] JpegMarker(string xml)
        {
            var payload = Encoding.UTF8.GetBytes("http://ns.adobe.com/xap/1.0/\0"+xml);
            var result = new byte[payload.Length+8];
            result[0]=255;result[1]=216;result[2]=255;result[3]=225;
            BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(4),checked((ushort)(payload.Length+2)));
            payload.CopyTo(result,6);result[^2]=255;result[^1]=218;
            return result;
        }
        [Theory]
        [InlineData("<r xmlns:g='http://ns.google.com/photos/1.0/camera/' g:MotionPhoto='1'/>",true)]
        [InlineData("<r xmlns:g='http://ns.google.com/photos/1.0/camera/' g:MotionPhoto='0'/>",false)]
        [InlineData("<r xmlns:g='unowned' g:MotionPhoto='1'/>",false)]
        [InlineData("<r xmlns:i='http://ns.google.com/photos/1.0/container/item/'><i:Semantic>GainMap</i:Semantic><i:Mime>image/jpeg</i:Mime></r>",false)]
        public async Task Markers_DoNotRequireVideo_AndOrdinaryHdrIsNotLive(string xml,bool expected)
        {
            using var ws=new TestFixtureWorkspace();string path=Path.Combine(ws.RootDirectory,"marker.jpg");
            File.WriteAllBytes(path,JpegMarker(xml));
            var marker=await NativeMediaCandidate.ReadAsync(path,default,DiscoveryCapability.SingleFileMarker);
            Assert.Equal(expected,marker?.SingleFileProtocol is not (null or SourceProtocol.Unknown));
            Assert.Null(marker?.Pairing);
        }

        [Fact]
        public async Task DisabledFlagAndIndependentVideoDeclaration_RetainCandidateWithConflict()
        {
            using var ws=new TestFixtureWorkspace();string path=Path.Combine(ws.RootDirectory,"conflict.jpg");
            File.WriteAllBytes(path,JpegMarker("<r xmlns:g='http://ns.google.com/photos/1.0/camera/' xmlns:c='http://ns.google.com/photos/1.0/container/' xmlns:i='http://ns.google.com/photos/1.0/container/item/' g:MotionPhoto='0'><c:Directory><c:Item i:Semantic='MotionPhoto' i:Mime='video/mp4'/></c:Directory></r>"));
            var index=new FileIndexService();
            var marker=await index.GetAsync(path,DiscoveryCapability.SingleFileMarker,default);
            Assert.NotEqual(SourceProtocol.Unknown,marker!.SingleFileProtocol);Assert.Equal(FactState.Incomplete,marker.State);
            await index.GetAsync(path,DiscoveryCapability.SingleFileMarker,default);Assert.Equal(1,index.Reads);
            await index.GetAsync(path,DiscoveryCapability.SingleFileMarker,default,retry:true);Assert.Equal(2,index.Reads);
        }

        [Fact]
        public async Task LargeMdatAndOverBudgetMetadata_AreNeverFullRead()
        {
            using var ws=new TestFixtureWorkspace();string path=Path.Combine(ws.RootDirectory,"large.mp4");
            static byte[] Header(uint size,string type) {var bytes=new byte[8];BinaryPrimitives.WriteUInt32BigEndian(bytes,size);Encoding.ASCII.GetBytes(type).CopyTo(bytes,4);return bytes;}
            using(var file=File.Create(path))
            {
                file.Write(Header(16,"ftyp"));file.Write(Encoding.ASCII.GetBytes("isom\0\0\0\0"));
                file.Write(Header(32*1024*1024,"mdat"));file.Seek(32*1024*1024-8,SeekOrigin.Current);
                file.Write(Header(8+5*1024*1024,"moov"));file.Write(Header(5*1024*1024,"meta"));
                file.SetLength(file.Position+5*1024*1024-8);
            }
            var fact=await NativeMediaCandidate.ReadAsync(path,default,DiscoveryCapability.AppleId);
            Assert.NotNull(fact);Assert.Equal(FactState.Incomplete,fact.State);Assert.Null(fact.Pairing);
            Assert.InRange(fact.BytesRead,1UL,256UL);
            using(var file=File.Open(path,FileMode.Open,FileAccess.Write,FileShare.None)) file.SetLength(19);
            fact=await NativeMediaCandidate.ReadAsync(path,default,DiscoveryCapability.AppleId);
            Assert.Equal(FactState.Incomplete,fact!.State);Assert.Null(fact.Pairing);
        }

        [Fact]
        public async Task PartialEnumeration_MustNotClaimCompleteIdentityScope()
        {
            var result=await LivePhotoMergeScanService.ScanAsync(new(){ExplicitFiles=new[]{Path.Combine(Path.GetTempPath(),Guid.NewGuid()+".jpg")},Mode=PairingMode.Cid});
            Assert.True(result.IsPartial);Assert.Empty(result.Pairs);
        }

        [Fact]
        public void RetainedScope_PrunesKnownDeletion_WithoutOpeningSurvivingContent()
        {
            using var ws=new TestFixtureWorkspace();
            string live=Path.Combine(ws.RootDirectory,"live.jpg"),deleted=Path.Combine(ws.RootDirectory,"deleted.jpg");
            File.WriteAllText(live,"not media");File.WriteAllText(deleted,"not media");File.Delete(deleted);
            using var locked=File.Open(live,FileMode.Open,FileAccess.ReadWrite,FileShare.None);
            Assert.Equal(new[]{live},LivePhotoScanSupport.RetainSelections(new[]{live,deleted}).ToArray());
        }

        [Fact]
        public async Task CandidateBatches_AreBoundedAndCancellationRetainsPartialPairs()
        {
            using var ws=new TestFixtureWorkspace();
            for(int i=0;i<256;i++) {File.WriteAllText(Path.Combine(ws.RootDirectory,$"{i}.jpg"),"candidate");File.WriteAllText(Path.Combine(ws.RootDirectory,$"{i}.mp4"),"candidate");}
            using var cancellation=new CancellationTokenSource();int submitted=0;
            var result=await LivePhotoMergeScanService.ScanAsync(new(){InputDirectory=ws.RootDirectory},cancellation.Token,
                candidateBatch:(batch,token)=> {Assert.InRange(batch.Count,1,128);submitted+=batch.Count;cancellation.Cancel();return Task.CompletedTask;});
            Assert.Equal(ScanOperationStatus.Cancelled,result.Status);Assert.True(result.IsPartial);
            Assert.InRange(submitted,1,128);Assert.Equal(submitted,result.Pairs.Count);
            // Remaining enumerated files have not been classified when cancellation stops matching.
            Assert.Equal(0, result.StandaloneImagesCount);
            Assert.Equal(0, result.StandaloneVideosCount);
            Assert.Empty(result.StandaloneImagePaths);
            Assert.Empty(result.StandaloneVideoPaths);
            Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.DiagnosticCode is "UnmatchedImage" or "UnmatchedVideo");
        }

        [Fact]
        [Trait("Category","RealSamples")]
        public async Task RepairDefaultScope_ExcludesOtherProtocolsBeforeDeepInspection()
        {
            using var session=new DiscoveryInspectionSession();
            using var batch=new RepairBatchContext { DiscoverySession=session };
            var analysis=await LivePhotoRepairService.AnalyzeFileInBatchAsync(TestSampleResolver.ResolveSample("oppo.jpg"),default,true,batch);
            Assert.Equal(RepairIssueType.NonApple,analysis.IssueType);
            Assert.Equal(0,session.SingleInspections+session.PairInspections);
        }

        [Fact]
        [Trait("Category","RealSamples")]
        public async Task RepairActionChange_OnlySupplementsMissingChoices()
        {
            using var batch=new RepairBatchContext { DiagnosticOptions=new() {FixImageRotation=true,StripImageThumbnail=false,FixHeicOrientation=false,FixVideoRotation=false} };
            string path=TestSampleResolver.ResolveSample("苹果-双文件.JPG");
            var first=await LivePhotoRepairService.AnalyzeFileInBatchAsync(path,default,true,batch);
            Assert.Equal(1u,first.DiagnosedActionMask);
            var selected=new RepairOptions {FixImageRotation=true,StripImageThumbnail=true,FixHeicOrientation=false,FixVideoRotation=false};
            var supplemented=await LivePhotoRepairService.SupplementAnalysisAsync(path,first,selected,true,default);
            Assert.Equal(3u,supplemented.DiagnosedActionMask);
            Assert.Same(supplemented,await LivePhotoRepairService.SupplementAnalysisAsync(path,supplemented,selected,true,default));
        }

        [Fact]
        public void CoverFallback_UsesFirstValidFrameAndRecordsLoss()
        {
            var changes=new System.Collections.Generic.List<NotCarriedItem>();
            var timestamp=LivePhotoMergeRunnerService.ResolveNeutralCoverTimestamp(new(){EvidenceState=NeutralEvidenceState.Unknown,
                DurationUs=1_000_000,FirstValidFrameTimestampUs=40_000},null,PreservationPolicy.BestEffort,changes);
            Assert.Equal(40_000,timestamp);Assert.Single(changes);
        }

        [Fact]
        [Trait("Category","RealSamples")]
        public async Task Composition_ExistingCompoundPrimaryRetainsImageGraph()
        {
            using var workspace = new LivePhotoBox.Media.Workspace.MediaWorkspace();
            var profile = OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2,OutputMediaFormat.JpegMp4);
            string sample = TestSampleResolver.ResolveSample("vivo.jpg");
            string plain = TestSampleResolver.ResolveSample("vivo双文件.mp4");
            var bundle = await new LivePhotoBox.Media.NeutralMediaService().CreateCompositionBundleAsync(sample,plain,workspace,
                profile.MediaRequirement,PreservationPolicy.BestEffort,default);
            string? capture = Environment.GetEnvironmentVariable("LIVEPHOTOBOX_LIGHTWEIGHT_CAPTURE");
            if (capture != null)
            {
                Directory.CreateDirectory(capture);
                File.Copy(bundle.PrimaryImage.Path,Path.Combine(capture,"neutral.jpg"),true);
                if(bundle.MotionVideo!=null)File.Copy(bundle.MotionVideo.Path,Path.Combine(capture,"neutral.mp4"),true);
            }
            var facts = await new LivePhotoBox.Media.Inspection.SourceInspector().InspectAsync(bundle.PrimaryImage.Path);
            Assert.True(facts.PrimaryImage.IsPresent);
            Assert.Equal(SourceProtocol.NonLive,facts.Protocol);
            Assert.NotNull(bundle.MotionVideo);
            Assert.NotNull(bundle.GainMap);
            Assert.True(facts.GainMap?.IsPresent == true);
            output.WriteLine($"image={bundle.PrimaryImage.ByteLength}; gainmap={bundle.GainMapRepresentation}; auxiliary={bundle.AuxiliaryMedia.Count}");
        }

        [Fact]
        [Trait("Category","RealSamples")]
        public async Task Composition_PreservesSelectedVideoCover_WithoutItsOriginalImage()
        {
            using var workspace=new LivePhotoBox.Media.Workspace.MediaWorkspace();
            string selectedVideo=TestSampleResolver.ResolveSample("苹果-双文件.MOV");
            var original=await new LivePhotoBox.Media.Inspection.SourceInspector().InspectAsync(
                TestSampleResolver.ResolveSample("苹果-双文件.JPG"),selectedVideo);
            var profile=OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2,OutputMediaFormat.JpegMp4);
            var bundle=await new LivePhotoBox.Media.NeutralMediaService().CreateCompositionBundleAsync(
                TestSampleResolver.ResolveSample("oppo.jpg"),selectedVideo,workspace,profile.MediaRequirement,PreservationPolicy.BestEffort,default);
            Assert.True(original.Timing.CoverTimestampUs>=0);
            Assert.Equal(original.Timing.CoverTimestampUs,bundle.Semantics.Timing.CoverTimestampUs);
            Assert.Contains(bundle.Semantics.Timing.EvidenceState,new[]{NeutralEvidenceState.VerifiedPreserved,NeutralEvidenceState.VerifiedConverted,NeutralEvidenceState.Verified});
        }

        [Fact]
        [Trait("Category","RealSamples")]
        public async Task CompositionRerun_AvoidsOccupiedOutput_WithoutOverwriting()
        {
            using var ws=new TestFixtureWorkspace();
            var options=new LivePhotoMergeRunOptions { OutputDirectory=Path.Combine(ws.RootDirectory,"out"), KeyPhotoTimestampUs=10_000_000,
                OutputProfile=OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2,OutputMediaFormat.JpegMp4) };
            string image=TestSampleResolver.ResolveSample("oppo.jpg"),video=TestSampleResolver.ResolveSample("vivo双文件.mp4");
            var first=await LivePhotoMergeRunnerService.ProcessSinglePairWithOutcomeAsync(image,video,"chosen",1,options,default);
            Assert.Equal(ProductOperationStatus.Success,first.Status);
            var before=Assert.Single(first.CommittedOutputs);
            var digest=System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(before.Path));
            var second=await LivePhotoMergeRunnerService.ProcessSinglePairWithOutcomeAsync(image,video,"chosen",1,options,default);
            Assert.Equal(ProductOperationStatus.Success,second.Status);
            Assert.NotEqual(before.Path,Assert.Single(second.CommittedOutputs).Path);
            Assert.Equal(digest,System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(before.Path)));
        }
    }

    // ==================== Merged from Media/LivePhotoDiscoveryRebuiltTests.cs ====================

    public sealed class LivePhotoDiscoveryRebuiltTests
    {
        [Fact]
        public async Task Scan_Rebuilt_UsesNativeMarkersWithoutClaimingExtractionAuthority()
        {
            string root = Path.Combine(Path.GetTempPath(), $"lpb-rebuilt-discovery-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            try
            {
                string livePath = Path.Combine(root, "motion.jpg");
                SyntheticProtocolFixtures.CreateGoogleV2Jpeg(livePath, withGainMap: true);

                using var session = new DiscoveryInspectionSession();
                LivePhotoDiscoveryResult result = await LivePhotoDiscoveryService.ScanFilesAsync(
                    new MergeScanOptions { InputDirectory = root }, DiscoveryScanMode.JpegMarkers, session: session);
                LivePhotoDiscoveryItem item = Assert.Single(result.Items);

                Assert.Equal(LivePhotoType.SingleFileJpeg, item.LivePhotoType);
                Assert.Equal(LivePhotoDetectionMethod.JpegByteMarkers, item.DetectionMethod);
                Assert.Equal(0, session.SingleInspections);
                Assert.True(session.CandidateInspections > 0);
                Assert.Equal(0, item.AppendedVideoLength);
                Assert.Equal(0, item.MotionVideoByteOffset);
                Assert.Equal(0, item.MotionVideoByteLength);
            }
            finally
            {
                try { Directory.Delete(root, recursive: true); } catch { }
            }
        }
    }

    // ==================== Merged from Media/P8DiscoveryTests.cs ====================

    public sealed class P8DiscoveryTests
    {
        [Fact]
        public async Task SplitDiscovery_MalformedMemberIsReportedOnceAcrossPairingPasses()
        {
            using var workspace = new TestFixtureWorkspace();
            string broken = Path.Combine(workspace.RootDirectory, "broken.jpg");
            File.WriteAllText(broken, "not media");
            var (image, video) = CopyVivoPair(workspace);

            var result = await LivePhotoDiscoveryService.ScanAsync(workspace.RootDirectory, DiscoveryScanMode.SplitOnly);

            var error = Assert.Single(result.Diagnostics, d => d.PrimaryPath == broken);
            Assert.Equal("DiscoveryIncomplete",error.DiagnosticCode);
            Assert.True(result.IsPartial);
            Assert.Empty(result.DualFilePairs);
            Assert.Contains(result.Items,item=>item.FilePath==image);
            Assert.DoesNotContain(result.Items,item=>item.FilePath==video);

        }

        [Fact]
        [Trait("Category", "RealSamples")]
        public void MergeScan_RealVivoPair_ReachesNativeConfirmedPair()
        {
            using var workspace = new TestFixtureWorkspace();
            var (image, video) = CopyVivoPair(workspace);
            var result = LivePhotoMergeScanService.Scan(workspace.RootDirectory);
            var pair = Assert.Single(result.Pairs);
            Assert.Equal(image, pair.ImagePath);
            Assert.Equal(video, pair.VideoPath);
            Assert.Equal(LivePhotoProtocolType.Vivo, pair.Protocol);
            Assert.Equal(LivePhotoDetectionMethod.VivoLivePhoto, pair.DetectionMethod);
            Assert.Equal(0, result.StandaloneImagesCount);
            Assert.Equal(0, result.StandaloneVideosCount);
        }

        [Theory]
        [InlineData(DiscoveryScanMode.MergeOnly, true)]
        [InlineData(DiscoveryScanMode.All, true)]
        [InlineData(DiscoveryScanMode.VivoMatch, true)]
        [InlineData(DiscoveryScanMode.CidMatch, false)]
        [Trait("Category", "RealSamples")]
        public async Task Discovery_RealVivoPair_RespectsSelectedMode(DiscoveryScanMode mode, bool expectedPair)
        {
            using var workspace = new TestFixtureWorkspace();
            var (image, video) = CopyVivoPair(workspace);
            var result = await LivePhotoDiscoveryService.ScanAsync(workspace.RootDirectory, mode);
            Assert.Equal(2, result.Items.Count);
            var imageItem = Assert.Single(result.Items.Where(item => item.FilePath == image));
            var videoItem = Assert.Single(result.Items.Where(item => item.FilePath == video));
            Assert.Equal(expectedPair ? LivePhotoType.DualFile : LivePhotoType.None, imageItem.LivePhotoType);
            Assert.Equal(expectedPair ? LivePhotoType.DualFile : LivePhotoType.None, videoItem.LivePhotoType);
            if (expectedPair)
            {
                Assert.Equal(video, imageItem.PairedVideoPath);
                Assert.Equal(SourceProtocol.VivoLegacyDualFile, imageItem.Protocol);
                Assert.Equal(LivePhotoDetectionMethod.VivoLivePhoto, imageItem.DetectionMethod);
            }
        }

        [Fact]
        [Trait("Category", "RealSamples")]
        public async Task GuiSharedMatcher_RealVivoPair_ConfirmsBeforeAppleSoloInspection()
        {
            using var workspace = new TestFixtureWorkspace();
            var (image, video) = CopyVivoPair(workspace);
            var pairs = await LivePhotoMergeScanService.MatchMetadataPairsAsync([image], [video], CancellationToken.None);
            var pair = Assert.Single(pairs);
            Assert.Equal(MatchSource.VivoLivePhoto, pair.Source);
            Assert.Equal(image, pair.ImagePath);
            Assert.Equal(video, pair.VideoPath);
        }

        [Fact]
        [Trait("Category", "RealSamples")]
        public async Task Discovery_DuplicateVivoIdentity_FailsClosed()
        {
            using var workspace = new TestFixtureWorkspace();
            var (image, video) = CopyVivoPair(workspace);
            string duplicate = Path.Combine(workspace.RootDirectory, "duplicate.jpg");
            File.Copy(image, duplicate);

            // 1. 底层 MatchVivo 仍严格抛出 Ambiguous/Pairing 异常（保留严格安全门禁）
            var ex = Assert.Throws<SourceInspectionException>(() =>
                LivePhotoMetadataMatcher.MatchVivo([image, duplicate], [video]));
            Assert.Equal(SourceInspectionFailureCategory.Ambiguous, ex.Category);
            Assert.Equal(SourceInspectionStage.Pairing, ex.Stage);

            string independentImage = Path.Combine(workspace.RootDirectory, "independent.jpg");
            string independentVideo = Path.Combine(workspace.RootDirectory, "independent.mov");
            // Use a complete independent camera pair, so this conflict/isolation
            // test does not depend on the validity of marker-only synthetic media.
            File.Copy(TestSampleResolver.ResolveSample("苹果-双文件.JPG"), independentImage);
            File.Copy(TestSampleResolver.ResolveSample("苹果-双文件.MOV"), independentVideo);
            var result = await LivePhotoDiscoveryService.ScanAsync(workspace.RootDirectory, DiscoveryScanMode.MergeOnly);
            Assert.Equal(LivePhotoType.None, result.Items.Single(i => i.FilePath == image).LivePhotoType);
            Assert.Equal(LivePhotoType.None, result.Items.Single(i => i.FilePath == duplicate).LivePhotoType);
            Assert.Equal(LivePhotoType.None, result.Items.Single(i => i.FilePath == video).LivePhotoType);
            var independent = Assert.Single(result.DualFilePairs);
            Assert.Equal(independentImage, independent.Image.FilePath);
            Assert.Equal(independentVideo, independent.Video.FilePath);
            Assert.Contains(result.Diagnostics, d => d.DiagnosticCode == "ConflictDuplicateIdentity" &&
                d.Severity == ScanDiagnosticSeverity.Error && d.Stage == ScanDiagnosticStage.Pairing &&
                d.RelatedPaths.Contains(image) && d.RelatedPaths.Contains(duplicate) && d.RelatedPaths.Contains(video));
        }

        [Fact]
        [Trait("Category", "Synthetic")]
        public async Task GuiSharedMatcher_MalformedVideo_RemainsObservable()
        {
            using var workspace = new TestFixtureWorkspace();
            var (image, video) = CopyVivoPair(workspace);
            // An orphan vivo image intentionally produces Pairing/Ambiguous before
            // unrelated video-container checks. Use an unbound primary to test the
            // malformed-container propagation path without bypassing that contract.
            string? plainInputs = Environment.GetEnvironmentVariable("LIVEPHOTOBOX_P8_PLAIN_PAIR_ROOT");
            if (plainInputs != null && File.Exists(Path.Combine(plainInputs, "image.jpg")))
                File.Copy(Path.Combine(plainInputs, "image.jpg"), image, overwrite: true);
            else
                File.WriteAllBytes(image, [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01, 0x01, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00, 0xFF, 0xDB, 0x00, 0x43, 0x00, 0x08, 0x06, 0x06, 0x07, 0x06, 0x05, 0x08, 0x07, 0x07, 0x07, 0x09, 0x09, 0x08, 0x0A, 0x0C, 0x14, 0x0D, 0x0C, 0x0B, 0x0B, 0x0C, 0x19, 0x12, 0x13, 0x0F, 0x14, 0x1D, 0x1A, 0x1F, 0x1E, 0x1D, 0x1A, 0x1C, 0x1C, 0x20, 0x24, 0x2E, 0x27, 0x20, 0x22, 0x2C, 0x23, 0x1C, 0x1C, 0x28, 0x37, 0x29, 0x2C, 0x30, 0x31, 0x34, 0x34, 0x34, 0x1F, 0x27, 0x39, 0x3D, 0x38, 0x32, 0x3C, 0x2E, 0x33, 0x34, 0x32, 0xFF, 0xC0, 0x00, 0x0B, 0x08, 0x00, 0x01, 0x00, 0x01, 0x01, 0x01, 0x11, 0x00, 0xFF, 0xC4, 0x00, 0x1F, 0x00, 0x00, 0x01, 0x05, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0A, 0x0B, 0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00, 0x7F, 0xFF, 0xD9]);
            // The established malformed-container fixture has a valid ftyp brand
            // but no movie/media hierarchy. An empty ftyp is merely unsupported.
            File.WriteAllBytes(video, [0, 0, 0, 20, (byte)'f', (byte)'t', (byte)'y', (byte)'p',
                (byte)'i', (byte)'s', (byte)'o', (byte)'m', 0, 0, 0, 0,
                (byte)'i', (byte)'s', (byte)'o', (byte)'m']);
            var standalone = await Assert.ThrowsAsync<SourceInspectionException>(() => new SourceInspector().InspectAsync(video));
            Assert.Equal(SourceInspectionFailureCategory.Malformed, standalone.Category);
            var error = await Assert.ThrowsAsync<SourceInspectionException>(() =>
                LivePhotoMergeScanService.MatchMetadataPairsAsync([image], [video], CancellationToken.None));
            Assert.Equal(SourceInspectionFailureCategory.Malformed, error.Category);
        }

        private static (string Image, string Video) CopyVivoPair(TestFixtureWorkspace workspace)
        {
            string image = Path.Combine(workspace.RootDirectory, "unrelated-image-name.jpg");
            string video = Path.Combine(workspace.RootDirectory, "different-video-name.mp4");
            File.Copy(TestSampleResolver.ResolveSample("vivo双文件.jpg"), image);
            File.Copy(TestSampleResolver.ResolveSample("vivo双文件.mp4"), video);
            return (image, video);
        }

        [Fact]
        [Trait("Category", "Synthetic")]
        public async Task MergeScan_NameMode_PairsOnlySameDirectoryAndBaseName()
        {
            using var workspace = new TestFixtureWorkspace();
            string tempDir = Path.Combine(Path.GetTempPath(), $"lpb-test-neutral-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);

            try
            {
                string matchImg = Path.Combine(workspace.RootDirectory, "sample.jpg");
                string matchVid = Path.Combine(workspace.RootDirectory, "sample.mov");
                await CopyPlainPairAsync(matchImg, matchVid, tempDir);

                // Subdirectory with same base name: should NOT cross-pair across directories
                string subDir = Path.Combine(workspace.RootDirectory, "subdir");
                Directory.CreateDirectory(subDir);
                string crossImg = Path.Combine(subDir, "cross.jpg");
                string crossVid = Path.Combine(workspace.RootDirectory, "cross.mov");
                await CopyPlainPairAsync(crossImg, crossVid, tempDir);

                var result = await LivePhotoMergeScanService.ScanAsync(new MergeScanOptions
                {
                    InputDirectory = workspace.RootDirectory,
                    Mode = PairingMode.Name,
                    Recursive = true
                });

                // Only sample.jpg + sample.mov in the same directory should be paired
                var pair = Assert.Single(result.Pairs);
                Assert.Equal(matchImg, pair.ImagePath);
                Assert.Equal(matchVid, pair.VideoPath);
                Assert.Equal(PairingKind.FilenameCompositionRequest, pair.PairingKind);

                // cross.jpg and cross.mov remain standalone
                Assert.Contains(crossImg, result.StandaloneImagePaths);
                Assert.Contains(crossVid, result.StandaloneVideoPaths);
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        [Trait("Category", "Synthetic")]
        public async Task MergeScan_NameMode_MultipleMediaConflict_ProducesDiagnostic()
        {
            using var workspace = new TestFixtureWorkspace();
            string tempDir = Path.Combine(Path.GetTempPath(), $"lpb-test-neutral-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);

            try
            {
                string img1 = Path.Combine(workspace.RootDirectory, "conflict.jpg");
                string img2 = Path.Combine(workspace.RootDirectory, "conflict.jpeg");
                string vid = Path.Combine(workspace.RootDirectory, "conflict.mov");
                await CopyPlainPairAsync(img1, vid, tempDir);
                File.Copy(img1, img2);

                var result = await LivePhotoMergeScanService.ScanAsync(new MergeScanOptions
                {
                    InputDirectory = workspace.RootDirectory,
                    Mode = PairingMode.Name
                });

                // The page matching change forbids choosing an arbitrary member.
                Assert.Empty(result.Pairs);
                Assert.Empty(result.StandaloneImagePaths);
                Assert.Empty(result.StandaloneVideoPaths);
                var conflict = Assert.Single(result.Diagnostics, d => d.DiagnosticCode == "ConflictMultipleMedia");
                Assert.Contains(img1, conflict.RelatedPaths);
                Assert.Contains(img2, conflict.RelatedPaths);
                Assert.Contains(vid, conflict.RelatedPaths);
                Assert.Equal(ScanOperationStatus.Completed, result.Status);
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        [Trait("Category", "Synthetic")]
        public async Task MergeScan_EmptyDirectory_ReturnsZeroPairsWithoutError()
        {
            using var workspace = new TestFixtureWorkspace();
            var result = await LivePhotoMergeScanService.ScanAsync(new MergeScanOptions
            {
                InputDirectory = workspace.RootDirectory,
                Mode = PairingMode.Name
            });

            Assert.Empty(result.Pairs);
            Assert.Empty(result.Diagnostics);
            Assert.Equal(ScanOperationStatus.Completed, result.Status);
            Assert.False(result.IsPartial);
        }

        private static async Task CopyPlainPairAsync(string imageDst, string videoDst, string tempDir)
        {
            File.WriteAllBytes(imageDst, SyntheticProtocolFixtures.CreateMinimalJpeg());
            string oppo = TestSampleResolver.ResolveSample("oppo.jpg");
            var split = await LivePhotoSplitService.SplitAsync(
                oppo,
                tempDir,
                protocolIndex: ProtocolFormatMatrix.SplitProtocolNone,
                outputFormatIndex: ProtocolFormatMatrix.SplitFormatJpgMov,
                CancellationToken.None);
            File.Copy(split.VideoOutputPath, videoDst, overwrite: true);
        }
    }
}

namespace LivePhotoBox.Core.Tests
{
    using System.IO;
    using System.Text;
    using System;
    using LivePhotoBox.Core.Tests.Protocols;
    using LivePhotoBox.Media.Inspection;
    using LivePhotoBox.Models;
    using LivePhotoBox.Services;
    using Xunit;

    // ==================== Merged from VivoDualFileProtocolDetectionTests.cs ====================

    public sealed class VivoDualFileProtocolDetectionTests
    {
        [Fact]
        [Trait("Category", "RealSamples")]
        public async Task FilterAppleDevices_OrphanVivoBeforeApple_ContinuesWithoutInspectionException()
        {
            string vivo = ResolveSample("vivo双文件.jpg");
            string apple = ResolveSample("苹果双文件.HEIC");
            var filtered = await LivePhotoMetadataMatcher.FilterAppleDevicesAsync([vivo, apple]);

            Assert.Equal(apple, Assert.Single(filtered));
        }

        [Fact]
        [Trait("Category", "RealSamples")]
        public async Task DetectDualFileProtocol_RealVivoPair_ReturnsVivo()
        {
            LivePhotoProtocolType protocol = await LivePhotoMetadataMatcher.DetectDualFileProtocolAsync(
                ResolveSample("vivo双文件.jpg"),
                ResolveSample("vivo双文件.mp4"),
                token: CancellationToken.None);

            Assert.Equal(LivePhotoProtocolType.Vivo, protocol);
        }

        [Fact]
        [Trait("Category", "RealSamples")]
        public async Task DetectDualFileProtocol_RealApplePair_ReturnsApple()
        {
            LivePhotoProtocolType protocol = await LivePhotoMetadataMatcher.DetectDualFileProtocolAsync(
                ResolveSample("苹果双文件.HEIC"),
                ResolveSample("苹果双文件.MOV"),
                token: CancellationToken.None);

            Assert.Equal(LivePhotoProtocolType.Apple, protocol);
        }

        [Fact]
        [Trait("Category", "RealSamples")]
        public async Task DetectDualFileProtocol_MatchingAppleMetadataWithDifferentNames_ReturnsApple()
        {
            string dir = Path.Combine(Path.GetTempPath(), "lpb_dual_name_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            string imagePath = Path.Combine(dir, "image-name.HEIC");
            string videoPath = Path.Combine(dir, "video-name.MOV");

            try
            {
                File.Copy(ResolveSample("苹果双文件.HEIC"), imagePath);
                File.Copy(ResolveSample("苹果双文件.MOV"), videoPath);

                LivePhotoProtocolType protocol = await LivePhotoMetadataMatcher.DetectDualFileProtocolAsync(
                    imagePath,
                    videoPath,
                    token: CancellationToken.None);

                Assert.Equal(LivePhotoProtocolType.Apple, protocol);
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
            }
        }

        [Fact]
        [Trait("Category", "RealSamples")]
        public async Task DetectDualFileProtocol_SameNameFilesWithoutMatchingMetadata_FailsClosed()
        {
            string dir = Path.Combine(Path.GetTempPath(), "lpb_dual_detect_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            string imagePath = Path.Combine(dir, "same-name.HEIC");
            string videoPath = Path.Combine(dir, "same-name.MOV");

            try
            {
                File.Copy(ResolveSample("苹果双文件.HEIC"), imagePath);
                File.Copy(ResolveSample("苹果-双文件.MOV"), videoPath);

                var exception = await Assert.ThrowsAsync<SourceInspectionException>(() =>
                    LivePhotoMetadataMatcher.DetectDualFileProtocolAsync(
                        imagePath,
                        videoPath,
                        token: CancellationToken.None));

                Assert.Equal(SourceInspectionFailureCategory.Ambiguous, exception.Category);
                Assert.Equal(SourceInspectionStage.Pairing, exception.Stage);
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
            }
        }

        [Fact]
        public void MatchVivo_DuplicateCandidateId_RemainsAmbiguous()
        {
            string dir = Path.Combine(Path.GetTempPath(), "lpb_vivo_duplicate_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            string imageA = Path.Combine(dir, "a.jpg");
            string imageB = Path.Combine(dir, "b.jpg");
            string video = Path.Combine(dir, "motion.mp4");
            try
            {
                SyntheticProtocolFixtures.CreateVivoLegacyDualJpeg(imageA);
                File.Copy(imageA, imageB);
                SyntheticProtocolFixtures.CreateVivoLegacyDualMp4(video);

                var error = Assert.Throws<SourceInspectionException>(() =>
                    LivePhotoMetadataMatcher.MatchVivo([imageA, imageB], [video]));
                Assert.Equal(SourceInspectionFailureCategory.Ambiguous, error.Category);
                Assert.Equal(SourceInspectionStage.Pairing, error.Stage);
                Assert.Equal(LivePhotoBox.Interop.NativeRuntime.VivoLegacyCapability, error.Capability);
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void Detect_SingleFileJpeg_WithHdrOnlyContainer_ReturnsUnknown()
        {
            string dir = Path.Combine(Path.GetTempPath(), "lpb_hdr_detect_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "hdr_only.jpg");

            try
            {
                const string xmp =
                    "<x:xmpmeta><rdf:RDF><rdf:Description>" +
                    "<Container:Directory><rdf:Seq>" +
                    "<rdf:li><Container:Item Item:Semantic=\"Primary\" Item:Mime=\"image/jpeg\"/></rdf:li>" +
                    "<rdf:li><Container:Item Item:Semantic=\"GainMap\" Item:Mime=\"image/jpeg\" Item:Length=\"123\"/></rdf:li>" +
                    "</rdf:Seq></Container:Directory>" +
                    "</rdf:Description></rdf:RDF></x:xmpmeta>";
                File.WriteAllBytes(path, [0xFF, 0xD8, 0xFF, 0xD9]);

                LivePhotoProtocolType protocol = LivePhotoProtocolDetector.Detect(
                    path, LivePhotoType.SingleFileJpeg, contentIdentifier: null, xmpText: xmp);

                Assert.Equal(LivePhotoProtocolType.Unknown, protocol);
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
            }
        }

        [Fact]
        public void Detect_DualFileJpeg_WithoutSecondaryCannotConfirmVivo()
        {
            string dir = Path.Combine(Path.GetTempPath(), "lpb_vivo_detect_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "test.jpg");

            try
            {
                // HDR 增益图的 Container:Directory 会让旧的检测逻辑误判成 Google V2，
                // 但只要文件带 vivo 双文件尾标，就必须优先识别为 Vivo。
                const string xmp =
                    "<x:xmpmeta><rdf:RDF><rdf:Description>" +
                    "<Container:Directory><rdf:Seq>" +
                    "<rdf:li><Container:Item Item:Semantic=\"Primary\" Item:Mime=\"image/jpeg\"/></rdf:li>" +
                    "<rdf:li><Container:Item Item:Semantic=\"GainMap\" Item:Mime=\"image/jpeg\" Item:Length=\"123\"/></rdf:li>" +
                    "</rdf:Seq></Container:Directory>" +
                    "</rdf:Description></rdf:RDF></x:xmpmeta>";

                byte[] xmpPayload = Encoding.UTF8.GetBytes(
                    "http://ns.adobe.com/xap/1.0/\0" + xmp);

                using var ms = new MemoryStream();
                ms.Write([0xFF, 0xD8]); // SOI
                ms.Write([0xFF, 0xE1]); // APP1 XMP
                ms.Write(new byte[]
                {
                    (byte)((xmpPayload.Length + 2) >> 8),
                    (byte)((xmpPayload.Length + 2) & 0xFF)
                });
                ms.Write(xmpPayload);
                ms.Write([0xFF, 0xD9]); // EOI
                ms.Write(Encoding.UTF8.GetBytes(
                    "vivo{\"com.android.camera.livephoto\":\"abcd1234abcd1234abcd1234abcd12\"}"));
                File.WriteAllBytes(path, ms.ToArray());

                LivePhotoProtocolType protocol = LivePhotoProtocolDetector.Detect(
                    path, LivePhotoType.DualFile, contentIdentifier: null);

                Assert.Equal(LivePhotoProtocolType.Unknown, protocol);
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
            }
        }

        private static string ResolveSample(params string[] pathParts)
        {
            string filename = Path.Combine(pathParts);
            return TestSampleResolver.ResolveSample(filename);
        }
    }
}
