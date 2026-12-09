namespace LivePhotoBox.Core.Tests.Media
{
    using System.Buffers.Binary;
    using System.Security.Cryptography;
    using System.Text.Json;
    using System.Text;
    using System.Xml.Linq;
    using LivePhotoBox.Core.Tests.Support;
    using LivePhotoBox.Interop;
    using LivePhotoBox.Media.Extraction;
    using LivePhotoBox.Media.Inspection;
    using LivePhotoBox.Media.Models;
    using LivePhotoBox.Media.Workspace;
    using LivePhotoBox.Media;
    using LivePhotoBox.Protocols.Cleaning;
    using LivePhotoBox.Services;
    using Xunit;

    // ==================== Merged from Media/P9R7StructuredVivoTests.cs ====================

    public sealed class P9R7StructuredVivoTests
    {
        [Theory]
        [InlineData(0L)]
        [InlineData(599999L)]
        [InlineData(null)]
        public async Task ExperimentalSdrHasRawCommentFreshValidationAndNoInventedCameraHistory(long? cover)
        {
            using var folder = new P9TargetTestInputs.Folder(nameof(ExperimentalSdrHasRawCommentFreshValidationAndNoInventedCameraHistory) + cover);
            var bundle = P9TargetTestInputs.Bundle(folder.Path, cover);
            var profile = OutputProfile.Create(TargetProtocol.VivoLivePhoto, OutputMediaFormat.JpegMp4);
            string final = Path.Combine(folder.Path, "target.jpg");
            await StructuredTargetWriterService.WriteAsync(bundle, profile, final, folder.Path, false, CancellationToken.None);
            var expected = new TargetValidationExpectations(4, 0, 2, cover) { UseV2 = true };
            using (var reader = File.OpenRead(final))
                NativeTargetValidator.RequirePass(NativeTargetValidator.Observe(reader, expected, CancellationToken.None), expected);
            byte[] original = File.ReadAllBytes(final);
            byte[] issueBox = Convert.FromHexString(
                "0000005C757569647669766F4D65646961457874496E666F" +
                "7669766F7B7D0000000263616D6572616C62756D210000002F" +
                "6D6F74696F6E70686F746F3030303130303030303030303030303030" +
                "FFFFFFFF1B2A39485766758493A2B3");
            Assert.Equal(issueBox, original[^issueBox.Length..]);
            string bytes = Encoding.UTF8.GetString(original);
            Assert.Contains("VMotionPhotoVersion", bytes);
            Assert.Contains("multi-frame: 1;\nispap:1;\nmodule: photo;\0", bytes);
            Assert.DoesNotContain("VMotionPhotoSource", bytes);
            Assert.DoesNotContain("VMediaKitVersion", bytes);
            Assert.DoesNotContain("papproctime", bytes);
            Assert.DoesNotContain("GainMap", bytes);
            string evidence = Environment.GetEnvironmentVariable("LIVEPHOTOBOX_P9_R7_OUTPUTS")
                ?? Path.Combine(Path.GetTempPath(), "LivePhotoBox", "test-workspaces", "p9-r7-outputs", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(evidence);
            File.Copy(final, Path.Combine(evidence, "synthetic-sdr-" + (cover?.ToString() ?? "unknown") + ".jpg"), true);

            if(cover==0) {
                var comment=CommentRange(original);
                int line=Array.IndexOf(original,(byte)'\n',comment.At,comment.Length);
                var cases=new (string Name,Action<byte[]> Change,uint Rule)[] {
                    ("comment-ascii-prefix",b=>"ASCII\0\0\0"u8.CopyTo(b.AsSpan(comment.At)),162),
                    ("comment-crlf",b=>b[line]=(byte)'\r',162),
                    ("comment-no-terminator",b=>b[comment.At+comment.Length-1]=(byte)' ',162),
                    ("comment-invalid-utf8",b=>b[comment.At]=255,162),
                    ("comment-wrong-key",b=>b[comment.At]=(byte)'X',163),
                    ("comment-wrong-flag",b=>b[comment.At+13]=(byte)'0',163)
                };
                var results=new List<object>();
                foreach(var item in cases) {
                    byte[] changed=original.ToArray();item.Change(changed);
                    string path=Path.Combine(evidence,item.Name+".jpg");File.WriteAllBytes(path,changed);
                    using var reader=File.OpenRead(path);var rejected=NativeTargetValidator.Observe(reader,expected,CancellationToken.None);
                    Assert.False(rejected.CanPublish);Assert.Equal(item.Rule,rejected.Observed.RuleId);
                    results.Add(new{item.Name,rejected.InvocationResult,rejected.Observed.RuleId,rejected.Observed.FailureStage});
                }
                File.WriteAllText(Path.Combine(evidence,"comment-negatives.json"),JsonSerializer.Serialize(results,new JsonSerializerOptions{WriteIndented=true}));

                XNamespace itemNamespace = "http://ns.google.com/photos/1.0/container/item/";
                byte[] withoutBox = RewritePacket(original[..^issueBox.Length], document =>
                {
                    var motion = document.Descendants().Single(node => node.Attribute(itemNamespace + "Semantic")?.Value == "MotionPhoto");
                    var length = motion.Attribute(itemNamespace + "Length")!;
                    length.SetValue((long)length - issueBox.Length);
                });
                string missingPath = Path.Combine(evidence, "missing-vivo-compatibility.jpg");
                File.WriteAllBytes(missingPath, withoutBox);
                using var missing = File.OpenRead(missingPath);
                var rejectedMissing = NativeTargetValidator.Observe(missing, expected, CancellationToken.None);
                Assert.False(rejectedMissing.CanPublish);
                Assert.Equal(126u, rejectedMissing.Observed.RuleId);
            }

            // A generic V2 claim cannot silently approve a private vivo owner.
            using (var reader = File.OpenRead(final))
                Assert.False(NativeTargetValidator.Observe(reader, expected with { TargetProfile = 2 }, CancellationToken.None).CanPublish);
        }
        [Theory]
        [InlineData("version",160u)] [InlineData("source",160u)]
        [InlineData("mediakit-empty",107u)] [InlineData("flags-empty",107u)]
        [InlineData("primary-length",161u)] [InlineData("primary-padding",161u)]
        [InlineData("video-padding-absent",161u)] [InlineData("wrong-mime",119u)]
        [InlineData("cover",120u)] [InlineData("duplicate-version",107u)]
        public async Task FinalArtifactXmlCannotBypassIndependentVivoRules(string mutation,uint rule) {
            using var folder=new P9TargetTestInputs.Folder(nameof(FinalArtifactXmlCannotBypassIndependentVivoRules)+mutation);
            var bundle=P9TargetTestInputs.Bundle(folder.Path);string final=Path.Combine(folder.Path,"target.jpg");
            await StructuredTargetWriterService.WriteAsync(bundle,OutputProfile.Create(TargetProtocol.VivoLivePhoto,OutputMediaFormat.JpegMp4),final,folder.Path,false,CancellationToken.None);
            byte[] original=File.ReadAllBytes(final),changed=RewritePacket(original,doc=> {
                XNamespace vivo="http://ns.vivo.com/photos/1.0/camera/",item="http://ns.google.com/photos/1.0/container/item/",container="http://ns.google.com/photos/1.0/container/",camera="http://ns.google.com/photos/1.0/camera/",rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#";
                var description=doc.Descendants(rdf+"Description").First(d=>d.Attribute(vivo+"VMotionPhotoVersion")!=null||d.Element(vivo+"VMotionPhotoVersion")!=null);
                var versionAttr=description.Attribute(vivo+"VMotionPhotoVersion");
                var versionElem=description.Element(vivo+"VMotionPhotoVersion");
                var assets=doc.Descendants(container+"Item").ToArray();
                switch(mutation) {
                    case "version":
                        if(versionAttr!=null)versionAttr.Value="2"; else versionElem!.Value="2";
                        break;
                    case "source":description.Add(new XElement(vivo+"VMotionPhotoSource","1"));break;
                    case "mediakit-empty":description.Add(new XElement(vivo+"VMediaKitVersion",""));break;
                    case "flags-empty":description.Add(new XElement(vivo+"VMotionPhotoFlags",""));break;
                    case "primary-length":assets[0].SetAttributeValue(item+"Length","0");break;
                    case "primary-padding":assets[0].SetAttributeValue(item+"Padding","0");break;
                    case "video-padding-absent":assets[^1].Attribute(item+"Padding")!.Remove();break;
                    case "wrong-mime":assets[^1].SetAttributeValue(item+"Mime","video/quicktime");break;
                    case "cover":
                        var coverAttr=description.Attribute(camera+"MotionPhotoPresentationTimestampUs");
                        if(coverAttr!=null)coverAttr.Value="1"; else doc.Descendants(camera+"MotionPhotoPresentationTimestampUs").Single().Value="1";
                        break;
                    case "duplicate-version":
                        description.Add(new XElement(vivo+"VMotionPhotoVersion",versionAttr?.Value??versionElem!.Value));
                        break;
                }
            });
            File.WriteAllBytes(final,changed);var expected=new TargetValidationExpectations(4,0,2,0){UseV2=true};
            using var reader=File.OpenRead(final);var observed=NativeTargetValidator.Observe(reader,expected,CancellationToken.None);
            Assert.False(observed.CanPublish);Assert.Equal(rule,observed.Observed.RuleId);
            string root=Environment.GetEnvironmentVariable("LIVEPHOTOBOX_P9_R7_OUTPUTS")??Path.Combine(Path.GetTempPath(),"LivePhotoBox","test-workspaces","p9-r7-outputs",Guid.NewGuid().ToString("N"));
            string negative=Path.Combine(root,"xml-negatives");Directory.CreateDirectory(negative);File.Copy(final,Path.Combine(negative,mutation+".jpg"),true);
            File.WriteAllText(Path.Combine(negative,mutation+".json"),JsonSerializer.Serialize(new{mutation,rule,observed.InvocationResult,observed.Observed.RuleId,observed.Observed.FailureStage}));
        }

        private static byte[] RewritePacket(byte[] bytes,Action<XDocument> change) {
            for(int at=2;at<bytes.Length;) {
                int marker=bytes[at+1];if(marker==0xda)break;int n=BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(at+2));
                byte[] prefix="http://ns.adobe.com/xap/1.0/\0"u8.ToArray();
                if(marker==0xe1&&bytes.AsSpan(at+4,prefix.Length).SequenceEqual(prefix)) {
                    var document=XDocument.Parse(Encoding.UTF8.GetString(bytes,at+4+prefix.Length,n-2-prefix.Length));change(document);
                    byte[] payload=prefix.Concat(Encoding.UTF8.GetBytes(document.ToString(SaveOptions.DisableFormatting))).ToArray();
                    Assert.True(payload.Length<=65533);int size=payload.Length+2;
                    return bytes.AsSpan(0,at).ToArray().Concat(new byte[]{255,225,(byte)(size>>8),(byte)size}).Concat(payload).Concat(bytes.AsSpan(at+n+2).ToArray()).ToArray();
                }
                at+=n+2;
            }
            throw new InvalidDataException("No structured standard packet");
        }

        [Theory]
        [InlineData("source-share-lock")]
        [InlineData("cancelled")]
        [InlineData("output-conflict")]
        public async Task RealFailureConditionsLeaveInputsAndForeignOutputIntact(string condition) {
            using var folder=new P9TargetTestInputs.Folder(nameof(RealFailureConditionsLeaveInputsAndForeignOutputIntact)+condition);
            var bundle=P9TargetTestInputs.Bundle(folder.Path);string final=Path.Combine(folder.Path,"foreign.jpg");
            byte[] foreign="foreign-owner-must-stay"u8.ToArray();
            if(condition=="output-conflict")File.WriteAllBytes(final,foreign);
            using var cancellation=new CancellationTokenSource();if(condition=="cancelled")cancellation.Cancel();
            FileStream? lease=condition=="source-share-lock"?new FileStream(bundle.PrimaryImage.Path,FileMode.Open,FileAccess.ReadWrite,FileShare.None):null;
            try {
                Task Write()=>StructuredTargetWriterService.WriteAsync(bundle,OutputProfile.Create(TargetProtocol.VivoLivePhoto,OutputMediaFormat.JpegMp4),final,folder.Path,false,cancellation.Token);
                if(condition=="cancelled")await Assert.ThrowsAnyAsync<OperationCanceledException>(Write);
                else await Assert.ThrowsAnyAsync<IOException>(Write);
            }finally{lease?.Dispose();}
            Assert.Equal(P9TargetTestInputs.Image,File.ReadAllBytes(bundle.PrimaryImage.Path));
            Assert.Equal(P9TargetTestInputs.Video,File.ReadAllBytes(bundle.MotionVideo!.Path));
            if(condition=="output-conflict")Assert.Equal(foreign,File.ReadAllBytes(final));else Assert.False(File.Exists(final));
            Assert.Empty(Directory.EnumerateFiles(folder.Path,"*.stage",SearchOption.AllDirectories));
        }

        private static (int At,int Length) CommentRange(byte[] data) {
            for(int marker=2;marker<data.Length;) {
                Assert.Equal(255,data[marker]);int code=data[marker+1];if(code==0xda)break;
                int length=BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(marker+2));int start=marker+4;
                if(code==0xe1&&data.AsSpan(start,6).SequenceEqual("Exif\0\0"u8)) {
                    int tiff=start+6;bool big=data[tiff]==(byte)'M';
                    uint U32(int p)=>big?BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(p)):BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(p));
                    ushort U16(int p)=>big?BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(p)):BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(p));
                    int directory=tiff+checked((int)U32(tiff+4));int exif=0;
                    for(int i=0;i<U16(directory);++i){int p=directory+2+12*i;if(U16(p)==0x8769)exif=tiff+checked((int)U32(p+8));}
                    Assert.True(exif>tiff);
                    for(int i=0;i<U16(exif);++i){int p=exif+2+12*i;if(U16(p)==0x9286){int n=checked((int)U32(p+4));return(n<=4?p+8:tiff+checked((int)U32(p+8)),n);}}
                }
                marker+=2+length;
            }
            throw new InvalidDataException("No unique structured UserComment was found.");
        }

    }

    // ==================== Merged from Media/P9R7VivoAuthorityTests.cs ====================

    public sealed class P9R7VivoAuthorityTests
    {
        [Theory]
        [Trait("Category", "RealSamples")]
        [InlineData("missing-binding")] [InlineData("missing-empty")]
        [InlineData("owner")] [InlineData("role")] [InlineData("selector")]
        [InlineData("semantic")] [InlineData("mode")] [InlineData("coordinates")]
        [InlineData("fingerprint")] [InlineData("stale-video")]
        public async Task ActualModernSourceMutationRequiresEveryIdentityAtNativeSite(string mutation)
        {
            string source=Path.Combine(W2EvidencePaths.CacheRoot,"vivo.jpg");Assert.True(File.Exists(source));
            string sourceHash=Hash(source);
            using var workspace=new MediaWorkspace();
            using var inspected=await new SourceInspector().InspectWithPlanAsync(source);
            var extracted=await new SourceExtractor().ExtractAsync(inspected.ExtractionPlan,source,null,workspace);
            using var actualProductionPlan=extracted.CleanupPlan;
            Assert.NotNull(actualProductionPlan);
            string imageHash=Hash(extracted.PrimaryImage.Path),videoHash=Hash(extracted.MotionVideo!.Path);
            var actions=inspected.Facts.ConfirmedResidues.Select(r=>new PlannedCleanupAction {
                ResidueId=r.Id,OwnerProtocol=r.OwnerProtocol,ArtifactRole=r.ArtifactRole,StructureKind=r.StructureKind,
                Selector=r.Selector,ExpectedSemantic=r.ExpectedSemantic,ExpectedFingerprint=r.ExpectedFingerprint,
                CoordinateSpace=r.CoordinateSpace,RemovalMode=r.RemovalMode,IsMandatory=r.RequiredAfterExtraction
            }).ToList();
            if(mutation.StartsWith("missing",StringComparison.Ordinal))actions.RemoveAll(r=>r.ResidueId==(mutation=="missing-empty"?"vivo-modern-empty-audio":"vivo-modern-vid-binding"));
            else if(mutation!="stale-video") {
                int index=actions.FindIndex(r=>r.ResidueId=="vivo-modern-vid-binding");Assert.True(index>=0);
                var row=actions[index];actions[index]=mutation switch {
                    "owner"=>row with{OwnerProtocol=SourceProtocol.VivoLegacyDualFile},
                    "role"=>row with{ArtifactRole=MediaArtifactKind.PrimaryImage},
                    "selector"=>row with{Selector="vivoMediaEStream"},
                    "semantic"=>row with{ExpectedSemantic="whole-UUID"},
                    "mode"=>row with{RemovalMode=ResidueRemovalMode.Delete},
                    "coordinates"=>row with{CoordinateSpace=(CoordinateSpace)99},
                    "fingerprint"=>row with{ExpectedFingerprint=new string('0',32)},
                    _=>throw new InvalidOperationException()
                };
            }
            // The harness supplies hostile plan actions to the same Native
            // mutation code. The successful lifecycle uses the actual P2 plan;
            // this test does not pretend forged actions are a production API.
            using var context=TestNativeContext.Create();
            using var hostile=await TestCleanerPlans.IssueFromActionsAsync(context,inspected.Facts,actions,
                extracted.PrimaryImage.Path,extracted.MotionVideo.Path,extracted.CleanupSource?.Path);
            if(mutation=="stale-video")File.AppendAllText(extracted.MotionVideo.Path,"stale");
            string expectedVideo=Hash(extracted.MotionVideo.Path);
            var failure=await new SourceProtocolCleaner().CleanAsync(new ProtocolCleanRequest {
                ExtractedBundle=extracted with{CleanupPlan=hostile},PreservationPolicy=PreservationPolicy.Strict
            },workspace);
            Assert.False(failure.Success);Assert.Null(failure.CleanedImage);Assert.Null(failure.CleanedVideo);
            Assert.Empty(Directory.EnumerateDirectories(workspace.RootDirectory,"staging_*"));
            Assert.Equal(imageHash,Hash(extracted.PrimaryImage.Path));Assert.Equal(expectedVideo,Hash(extracted.MotionVideo.Path));
            Assert.Equal(sourceHash,Hash(source));
            if(mutation!="stale-video")Assert.Equal(videoHash,expectedVideo);
            string root=Environment.GetEnvironmentVariable("LIVEPHOTOBOX_P9_R7_OUTPUTS")??Path.Combine(Path.GetTempPath(),"LivePhotoBox","test-workspaces","p9-r7-outputs",Guid.NewGuid().ToString("N"));
            string path=Path.Combine(root,"authority");Directory.CreateDirectory(path);
            File.WriteAllText(Path.Combine(path,mutation+".json"),JsonSerializer.Serialize(new {
                mutation,classification="Real original extraction + hostile harness plan actions; shared production mutation site and rollback",
                failure.Success,failure.FailureCategory,failure.FailureStage,failure.ErrorMessage,sourceUnchanged=Hash(source)==sourceHash,
                extractedImageUnchanged=Hash(extracted.PrimaryImage.Path)==imageHash,extractedVideoUnchanged=Hash(extracted.MotionVideo.Path)==expectedVideo
            },new JsonSerializerOptions{WriteIndented=true}));
        }

        private static string Hash(string path){using var input=File.OpenRead(path);return Convert.ToHexString(SHA256.HashData(input));}
    }

    // ==================== Merged from Media/P9R7VivoBoundaryTests.cs ====================

    public sealed class P9R7VivoBoundaryTests
    {
        [Theory]
        [InlineData("vivo.jpg")]
        [InlineData("小米.jpg")]
        [Trait("Category", "RealSamples")]
        public async Task OriginalModernVivoCompletesNeutralStructuredTargetAndFreshValidation(string filename)
        {
            string source = Path.Combine(W2EvidencePaths.CacheRoot, filename);
            Assert.True(File.Exists(source), "Required original vivo X300 sample is missing.");
            string hash = Hash(source);
            string evidence = Environment.GetEnvironmentVariable("LIVEPHOTOBOX_P9_R7_OUTPUTS")
                ?? Path.Combine(Path.GetTempPath(), "LivePhotoBox", "test-workspaces", "p9-r7-outputs", Guid.NewGuid().ToString("N"));
            evidence=Path.Combine(evidence,filename.Replace('.', '_'));
            Directory.CreateDirectory(evidence);
            var profile = OutputProfile.Create(TargetProtocol.VivoLivePhoto, OutputMediaFormat.JpegMp4);
            string? secondary=null;
            string? secondaryHash=secondary is null?null:Hash(secondary);
            using var workspace = new MediaWorkspace();
            try
            {
                var sourceFacts = await new SourceInspector().InspectAsync(source,secondary);
                Assert.Equal(filename=="vivo.jpg"?SourceProtocol.VivoLivePhoto:SourceProtocol.GoogleMotionPhotoV2, sourceFacts.Protocol);
                var bundle = await new NeutralMediaService().CreateNeutralBundleAsync(source, secondary, workspace,
                    profile.MediaRequirement, PreservationPolicy.Strict);
                File.Copy(bundle.PrimaryImage.Path, Path.Combine(evidence, "neutral.jpg"), true);
                File.Copy(bundle.MotionVideo!.Path, Path.Combine(evidence, "neutral.mp4"), true);
                File.WriteAllText(Path.Combine(evidence, "neutral.json"), JsonSerializer.Serialize(new
                { bundle.Manifest, bundle.Semantics, bundle.PreservationCarriers }, new JsonSerializerOptions { WriteIndented = true }));
                Assert.Equal(SourceProtocol.NonLive, (await new SourceInspector().InspectAsync(bundle.PrimaryImage.Path)).Protocol);
                string target = Path.Combine(evidence, "target.jpg");
                if(filename=="vivo.jpg") {
                    Assert.Contains(sourceFacts.ConfirmedResidues, row => row.Id == "vivo-modern-vid-binding");
                    Assert.Contains(sourceFacts.ConfirmedResidues, row => row.Id == "vivo-modern-empty-audio");
                }
                await StructuredTargetWriterService.WriteAsync(bundle, profile, target, workspace.RootDirectory, true, CancellationToken.None);
                var expected = new TargetValidationExpectations(4,0,(uint)bundle.MotionVideo.VideoCodec,bundle.Semantics.Timing.CoverTimestampUs)
                {
                    UseV2=true,
                    Auxiliaries=bundle.Manifest.Where(row=>row.Role=="GainMap").Select(row=>new TargetAuxiliaryExpectation(1,1,(ulong)row.ByteLength,row.Sha256)).ToArray()
                };
                using(var reader=File.OpenRead(target))NativeTargetValidator.RequirePass(NativeTargetValidator.Observe(reader,expected,CancellationToken.None),expected);
                Assert.True(File.Exists(target));
                Assert.Empty(Directory.EnumerateFiles(evidence, "*.stage", SearchOption.AllDirectories));
            }
            finally { Assert.Equal(hash, Hash(source)); if(secondary is not null)Assert.Equal(secondaryHash,Hash(secondary)); }
        }

        [Fact]
        [Trait("Category", "RealSamples")]
        public async Task OriginalModernVivoBestEffortToLegacyDualFileKeepsTrailingUuidAtEofAndSucceeds()
        {
            string source = Path.Combine(W2EvidencePaths.CacheRoot, "vivo.jpg");
            Assert.True(File.Exists(source), "Required original vivo X300 sample is missing.");
            string hash = Hash(source);
            using var workspace = new TestFixtureWorkspace();
            string outDir = Path.Combine(workspace.RootDirectory, "vivo_legacy_out");
            Directory.CreateDirectory(outDir);
            try
            {
                var outcome = await LivePhotoMergeRunnerService.ProcessSinglePairWithOutcomeAsync(
                    source,
                    null,
                    "vivo_legacy",
                    1,
                    new LivePhotoMergeRunOptions
                    {
                        OutputDirectory = outDir,
                        OutputProfile = OutputProfile.Create(TargetProtocol.VivoLegacyDualFile, OutputMediaFormat.JpegMp4)
                    },
                    CancellationToken.None);

                Assert.Equal(ProductOperationStatus.Success, outcome.Status);
                Assert.True(outcome.IsSuccess, outcome.Details);
                var imageOut = Assert.Single(outcome.CommittedOutputs, x => x.Role == "PrimaryImage");
                var videoOut = Assert.Single(outcome.CommittedOutputs, x => x.Role == "MotionVideo");
                Assert.True(File.Exists(imageOut.Path) && new FileInfo(imageOut.Path).Length > 0);
                Assert.True(File.Exists(videoOut.Path) && new FileInfo(videoOut.Path).Length > 0);

                // Verify top-level MP4 box layout: final box must be vivoMediaExtInfo uuid at EOF (no mdat after uuid).
                byte[] mp4 = File.ReadAllBytes(videoOut.Path);
                int pos = 0;
                string lastType = "";
                string lastUserType = "";
                while (pos + 8 <= mp4.Length)
                {
                    uint sz32 = BinaryPrimitives.ReadUInt32BigEndian(mp4.AsSpan(pos, 4));
                    string typ = Encoding.ASCII.GetString(mp4, pos + 4, 4);
                    long sz = sz32 == 1 ? (long)BinaryPrimitives.ReadUInt64BigEndian(mp4.AsSpan(pos + 8, 8)) : (sz32 == 0 ? mp4.Length - pos : sz32);
                    int hdr = sz32 == 1 ? 16 : 8;
                    Assert.True(sz >= hdr && pos + sz <= mp4.Length);
                    lastType = typ;
                    lastUserType = (typ == "uuid" && sz >= hdr + 16) ? Encoding.ASCII.GetString(mp4, pos + hdr, 16) : "";
                    pos += (int)sz;
                }
                Assert.Equal(mp4.Length, pos);
                Assert.Equal("uuid", lastType);
                Assert.Equal("vivoMediaExtInfo", lastUserType);
            }
            finally
            {
                Assert.Equal(hash, Hash(source));
            }
        }

        [Theory]
        [Trait("Category","RealSamples")]
        [InlineData("红米老款-GV1.JPG",null,"target-padding")]
        [InlineData("vivo双文件.jpg","vivo双文件.mp4","target-audio-profile")]
        [InlineData("苹果-双文件.JPG","苹果-双文件.MOV","neutral-conversion")]
        [InlineData("oppo.jpg",null,"target-comment-conflict")]
        public async Task UnrepresentableRealSourceKeepsMetadataAndCannotPublish(string filename,string? companion,string boundary) {
            string source=Path.Combine(W2EvidencePaths.CacheRoot,filename);Assert.True(File.Exists(source));string before=Hash(source);
            string? secondary=companion is null?null:Path.Combine(W2EvidencePaths.CacheRoot,companion);string? secondaryBefore=secondary is null?null:Hash(secondary);
            string root=Environment.GetEnvironmentVariable("LIVEPHOTOBOX_P9_R7_OUTPUTS")??Path.Combine(Path.GetTempPath(),"LivePhotoBox","test-workspaces","p9-r7-outputs",Guid.NewGuid().ToString("N"));
            string evidence=Path.Combine(root,"rejected-real",boundary);Directory.CreateDirectory(evidence);string final=Path.Combine(evidence,"must-not-publish.jpg");
            using var workspace=new MediaWorkspace();var profile=OutputProfile.Create(TargetProtocol.VivoLivePhoto,OutputMediaFormat.JpegMp4);
            Exception failure;
            try {
                if(boundary=="target-padding") {
                    // Explicit Strict required because StructuredTargetWriterService.cs:59 defaults to BestEffort.
                    var bundle=await new NeutralMediaService().CreateNeutralBundleAsync(source,secondary,workspace,profile.MediaRequirement,PreservationPolicy.Strict);
                    string imageHash=Hash(bundle.PrimaryImage.Path),videoHash=Hash(bundle.MotionVideo!.Path);
                    File.Copy(bundle.PrimaryImage.Path,Path.Combine(evidence,"neutral.jpg"),true);
                    failure=await Assert.ThrowsAsync<NotSupportedException>(()=>StructuredTargetWriterService.WriteAsync(bundle,profile,final,workspace.RootDirectory,false,CancellationToken.None,preservationPolicy:PreservationPolicy.Strict));
                    Assert.Contains("preserved primary-padding",failure.Message);
                    Assert.Equal(imageHash,Hash(bundle.PrimaryImage.Path));Assert.Equal(videoHash,Hash(bundle.MotionVideo.Path));
                    Assert.False(File.Exists(final));Assert.Empty(Directory.EnumerateFiles(evidence,"*.stage",SearchOption.AllDirectories));
                    File.WriteAllText(Path.Combine(evidence,"rejection.json"),JsonSerializer.Serialize(new{filename,companion,boundary,stage="Native structured target prepare/stage",exception=failure.GetType().FullName,failure.Message,sourceHash=before,secondaryHash=secondaryBefore},new JsonSerializerOptions{WriteIndented=true}));
                }else {
                    // Aligned with d47e1b0c (google_v2_writer.cpp:285-333 reversible XMP UserComment mapping),
                    // 6ad6f0da (target_video_observation.cpp:74-118 ordinary iTunes data/handler admission), and
                    // BUG-5B-1 fix (NeutralMediaService.cs:511 lossless Strict MOV->MP4 remux for 苹果-双文件.MOV):
                    // these real sources are now formally representable under Strict Vivo target publication.
                    var bundle=await new NeutralMediaService().CreateNeutralBundleAsync(source,secondary,workspace,profile.MediaRequirement,PreservationPolicy.Strict);
                    string imageHash=Hash(bundle.PrimaryImage.Path),videoHash=Hash(bundle.MotionVideo!.Path);
                    File.Copy(bundle.PrimaryImage.Path,Path.Combine(evidence,"neutral.jpg"),true);
                    var receipt=await StructuredTargetWriterService.WriteAsync(bundle,profile,final,workspace.RootDirectory,true,CancellationToken.None,preservationPolicy:PreservationPolicy.Strict);
                    Assert.True(File.Exists(receipt.FinalPath));
                    var expected=new TargetValidationExpectations(4,0,(uint)bundle.MotionVideo.VideoCodec,bundle.Semantics.Timing.CoverTimestampUs)
                    {
                        UseV2=true,
                        Auxiliaries=bundle.Manifest.Where(row=>row.Role=="GainMap").Select(row=>new TargetAuxiliaryExpectation(1,1,(ulong)row.ByteLength,row.Sha256)).ToArray()
                    };
                    using(var reader=File.OpenRead(final))NativeTargetValidator.RequirePass(NativeTargetValidator.Observe(reader,expected,CancellationToken.None),expected);
                    if(boundary=="target-comment-conflict") {
                        string text=Encoding.Latin1.GetString(File.ReadAllBytes(final));
                        Assert.Contains("urn:livephotobox:preserved-exif:1",text,StringComparison.Ordinal);
                        Assert.Contains("ExifUserComment",text,StringComparison.Ordinal);
                    }
                    Assert.Equal(imageHash,Hash(bundle.PrimaryImage.Path));Assert.Equal(videoHash,Hash(bundle.MotionVideo.Path));
                    Assert.Empty(Directory.EnumerateFiles(evidence,"*.stage",SearchOption.AllDirectories));
                }
            }finally{Assert.Equal(before,Hash(source));if(secondary is not null)Assert.Equal(secondaryBefore,Hash(secondary));}
        }

        private static string Hash(string path)
        {
            using var input = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(input));
        }
    }

    // ==================== Merged from Media/P9R8CommentMappingTests.cs ====================

    public sealed class P9R8CommentMappingTests
    {
        private sealed record Comment(ushort Type, uint Count, byte[] Raw);
        private static readonly XNamespace P = "urn:livephotobox:preserved-exif:1";
        private static readonly XNamespace Rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";

        [Theory]
        [Trait("Category", "RealSamples")]
        [InlineData(TargetProtocol.OppoLivePhoto)]
        [InlineData(TargetProtocol.VivoLivePhoto)]
        public async Task OrdinaryCommentIsMappedWithExactOriginalTuple(TargetProtocol target)
        {
            string primary = Cached("vivo双文件.jpg"), video = Cached("vivo双文件.mp4");
            string sourceHash = Hash(primary), videoHash = Hash(video);
            using var folder = new P9TargetTestInputs.Folder(nameof(OrdinaryCommentIsMappedWithExactOriginalTuple) + target);
            using var workspace = new MediaWorkspace();
            var profile = OutputProfile.Create(target, OutputMediaFormat.JpegMp4);
            var service = new NeutralMediaService();
            var bundle = await service.CreateNeutralBundleAsync(primary, video, workspace, profile.MediaRequirement, PreservationPolicy.Strict);
            var original = ReadComment(File.ReadAllBytes(bundle.PrimaryImage.Path));
            string neutralHash = Hash(bundle.PrimaryImage.Path);
            string output = Path.Combine(folder.Path, "mapped.jpg");
            await StructuredTargetWriterService.WriteAsync(bundle, profile, output, workspace.RootDirectory, false, CancellationToken.None,
                oppoInitialCoverPolicy: target == TargetProtocol.OppoLivePhoto ? OppoInitialCoverPolicy.InitializeNewTargetAtCurrentCover : OppoInitialCoverPolicy.RequireKnownOriginal);
            byte[] generated = File.ReadAllBytes(output);
            AssertMapping(generated, original);
            var marker = ReadComment(generated);
            Assert.Equal((ushort)7, marker.Type);
            byte[] required = target == TargetProtocol.OppoLivePhoto ? Encoding.ASCII.GetBytes("ASCII\0\0\0oplus_10485792") : Encoding.ASCII.GetBytes("multi-frame: 1;\nispap:1;\nmodule: photo;\0");
            Assert.Equal(required, marker.Raw);
            Assert.Equal((uint)required.Length, marker.Count);
            Assert.Equal(neutralHash, Hash(bundle.PrimaryImage.Path));
            Assert.Equal(sourceHash, Hash(primary)); Assert.Equal(videoHash, Hash(video));
        }

        [Theory]
        [Trait("Category", "RealSamples")]
        [InlineData(TargetProtocol.OppoLivePhoto)]
        [InlineData(TargetProtocol.VivoLivePhoto)]
        public async Task MappedCommentSurvivesTargetBackToNeutral(TargetProtocol target)
        {
            using var folder = new P9TargetTestInputs.Folder(nameof(MappedCommentSurvivesTargetBackToNeutral) + target);
            using var workspace = new MediaWorkspace();
            var profile = OutputProfile.Create(target, OutputMediaFormat.JpegMp4);
            var service = new NeutralMediaService();
            var bundle = await service.CreateNeutralBundleAsync(Cached("vivo双文件.jpg"), Cached("vivo双文件.mp4"), workspace, profile.MediaRequirement, PreservationPolicy.Strict);
            var original = ReadComment(File.ReadAllBytes(bundle.PrimaryImage.Path));
            string output = Path.Combine(folder.Path, "mapped.jpg");
            await StructuredTargetWriterService.WriteAsync(bundle, profile, output, workspace.RootDirectory, false, CancellationToken.None,
                oppoInitialCoverPolicy: target == TargetProtocol.OppoLivePhoto ? OppoInitialCoverPolicy.InitializeNewTargetAtCurrentCover : OppoInitialCoverPolicy.RequireKnownOriginal);
            using var secondWorkspace = new MediaWorkspace();
            var neutral = await service.CreateNeutralBundleAsync(output, null, secondWorkspace, null, PreservationPolicy.Strict);
            AssertMapping(File.ReadAllBytes(neutral.PrimaryImage.Path), original);
            string otherTarget = Path.Combine(folder.Path, "mapped-v2.jpg");
            await StructuredTargetWriterService.WriteAsync(neutral, OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4),
                otherTarget, secondWorkspace.RootDirectory, false, CancellationToken.None);
            AssertMapping(File.ReadAllBytes(otherTarget), original);
        }

        private static void AssertMapping(byte[] image, Comment original)
        {
            byte[] packet = Assert.Single(App1(image).Where(p => p.AsSpan().StartsWith("http://ns.adobe.com/xap/1.0/\0"u8)));
            var document = XDocument.Parse(Encoding.UTF8.GetString(packet, 29, packet.Length - 29));
            var record = Assert.Single(document.Descendants(P + "ExifUserComment"));
            Assert.Equal(Rdf + "Description", record.Parent!.Name);
            Assert.Equal("", record.Parent.Attribute(Rdf + "about")!.Value);
            Assert.Equal("Resource", record.Attribute(Rdf + "parseType")!.Value);
            Assert.Equal(8, record.Elements().Count());
            string Field(string name) => Assert.Single(record.Elements(P + name)).Value;
            Assert.Equal("1", Field("schemaVersion")); Assert.Equal("ExifIFD", Field("owner")); Assert.Equal("37510", Field("tag"));
            Assert.Equal(original.Type.ToString(), Field("tiffType")); Assert.Equal(original.Count.ToString(), Field("count"));
            Assert.Equal(original.Raw.Length.ToString(), Field("byteLength"));
            Assert.Equal(Convert.ToHexString(SHA256.HashData(original.Raw)), Field("rawSha256"));
            Assert.Equal(Convert.ToHexString(original.Raw), Field("rawHex"));
        }
        // Test-only independent formal APP1/TIFF traversal; production keeps all
        // media parsing and writing in Native.
        private static Comment ReadComment(byte[] image)
        {
            byte[] exif = Assert.Single(App1(image).Where(p => p.AsSpan().StartsWith("Exif\0\0"u8)));
            bool big = exif[6] == 'M';
            ushort U16(int at) => big ? (ushort)((exif[at] << 8) | exif[at + 1]) : (ushort)(exif[at] | (exif[at + 1] << 8));
            uint U32(int at) => big ? ((uint)exif[at] << 24) | ((uint)exif[at + 1] << 16) | ((uint)exif[at + 2] << 8) | exif[at + 3] : exif[at] | ((uint)exif[at + 1] << 8) | ((uint)exif[at + 2] << 16) | ((uint)exif[at + 3] << 24);
            int Entry(int directory, ushort tag)
            {
                int count = U16(directory); var matches = Enumerable.Range(0, count).Select(i => directory + 2 + i * 12).Where(at => U16(at) == tag).ToArray();
                return Assert.Single(matches);
            }
            int root = checked(6 + (int)U32(10)), pointer = Entry(root, 0x8769);
            Assert.Equal((ushort)4, U16(pointer + 2)); Assert.Equal(1u, U32(pointer + 4));
            int entry = Entry(checked(6 + (int)U32(pointer + 8)), 0x9286);
            ushort type = U16(entry + 2); uint size = U32(entry + 4); Assert.Contains(type, new ushort[] { 2, 7 });
            int start = size <= 4 ? entry + 8 : checked(6 + (int)U32(entry + 8));
            return new(type, size, exif.AsSpan(start, checked((int)size)).ToArray());
        }
        private static List<byte[]> App1(byte[] image)
        {
            Assert.Equal(0xff, image[0]); Assert.Equal(0xd8, image[1]); var result = new List<byte[]>(); int at = 2;
            while (at < image.Length)
            {
                Assert.Equal(0xff, image[at++]); while (image[at] == 0xff) at++;
                byte marker = image[at++]; if (marker is 0xda or 0xd9) break;
                if (marker == 1) continue;
                int length = (image[at] << 8) | image[at + 1]; Assert.InRange(length, 2, image.Length - at);
                if (marker == 0xe1) result.Add(image.AsSpan(at + 2, length - 2).ToArray()); at += length;
            }
            return result;
        }
        private static string Cached(string name)
        {
            string path = TestSampleResolver.ResolveSample(name);
            Assert.True(File.Exists(path), "Required RealSample is missing: " + path); return path;
        }
        private static string Hash(string path) { using var stream = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(stream)); }
    }

    // ==================== Merged from Media/DualFileTargetTests.cs ====================

    public sealed class DualFileTargetTests
    {
        [Theory]
        [InlineData(0L)]
        [InlineData(200000L)]
        public async Task MinimumApplePairPublishesValidMovieAndCleansItsOnlyCid(long cover)
        {
            using var folder = new P9TargetTestInputs.Folder(nameof(MinimumApplePairPublishesValidMovieAndCleansItsOnlyCid));
            var bundle = P9TargetTestInputs.Bundle(folder.Path, cover: cover, mov: true);
            string image = Path.Combine(folder.Path, "target.jpg");
            var receipt = await StructuredTargetWriterService.WriteAsync(bundle,
                OutputProfile.Create(TargetProtocol.AppleLivePhoto, OutputMediaFormat.JpegMov), image,
                folder.Path, false, CancellationToken.None);
            Assert.NotNull(receipt.VideoPath);
            var facts = await new SourceInspector().InspectAsync(image, receipt.VideoPath);
            Assert.Equal(SourceProtocol.AppleLivePhoto, facts.Protocol);
            Assert.Equal(cover, facts.Timing.CoverTimestampUs);
            var videoFacts = await new SourceInspector().InspectAsync(receipt.VideoPath!);
            Assert.Equal(facts.PairingIdentifier, videoFacts.PairingIdentifier);
            Assert.Equal(cover, videoFacts.Timing.CoverTimestampUs);
            using var workspace = new MediaWorkspace();
            var neutral = await new NeutralMediaService().CreateNeutralBundleAsync(image, receipt.VideoPath, workspace,
                SplitMediaRequirements.Get(SplitMediaFormat.KeepSource), PreservationPolicy.BestEffort);
            Assert.Equal(SourceProtocol.NonLive, (await new SourceInspector().InspectAsync(neutral.PrimaryImage.Path)).Protocol);
        }

        [Theory]
        [Trait("Category", "RealSamples")]
        [InlineData(TargetProtocol.AppleLivePhoto, OutputMediaFormat.JpegMov)]
        [InlineData(TargetProtocol.AppleLivePhoto, OutputMediaFormat.HeicMov)]
        [InlineData(TargetProtocol.VivoLegacyDualFile, OutputMediaFormat.JpegMp4)]
        public async Task CompletePairIsPublishedAndCanReturnToNeutral(TargetProtocol target, OutputMediaFormat format)
        {
            string source = TestSampleResolver.ResolveSample("红米老款-GV1.JPG");
            string hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(source)));
            using var folder = new P9TargetTestInputs.Folder(nameof(CompletePairIsPublishedAndCanReturnToNeutral) + format + target);
            var profile = OutputProfile.Create(target, format);
            var outcome = await LivePhotoMergeRunnerService.ProcessSinglePairWithOutcomeAsync(source, "", "pair", 1,
                new LivePhotoMergeRunOptions { OutputProfile = profile, OutputDirectory = folder.Path }, CancellationToken.None);
            Assert.True(outcome.IsSuccess, outcome.Details);
            Assert.Equal(2, outcome.CommittedOutputs.Count);
            string image = Assert.Single(outcome.CommittedOutputs, x => x.Role == "PrimaryImage").Path;
            string video = Assert.Single(outcome.CommittedOutputs, x => x.Role == "MotionVideo").Path;
            var facts = await new SourceInspector().InspectAsync(image, video);
            Assert.Equal(target == TargetProtocol.AppleLivePhoto ? SourceProtocol.AppleLivePhoto : SourceProtocol.VivoLegacyDualFile, facts.Protocol);
            Assert.False(string.IsNullOrWhiteSpace(facts.PairingIdentifier));
            if (target == TargetProtocol.AppleLivePhoto)
            {
                // CoCreateGuid emits version 4; raw Windows memory hex swaps this nibble.
                Assert.True(Guid.TryParseExact(facts.PairingIdentifier, "D", out _));
                Assert.Equal('4', facts.PairingIdentifier![14]);
                Assert.Contains(char.ToLowerInvariant(facts.PairingIdentifier[19]), "89ab");
            }

            using var workspace = new MediaWorkspace();
            var neutral = await new NeutralMediaService().CreateNeutralBundleAsync(image, video, workspace,
                SplitMediaRequirements.Get(SplitMediaFormat.KeepSource), PreservationPolicy.BestEffort);
            Assert.Equal(SourceProtocol.NonLive, (await new SourceInspector().InspectAsync(neutral.PrimaryImage.Path)).Protocol);
            Assert.Equal(hash, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(source))));
        }

        [Fact]
        public void MissingNativePlanCannotForgePairValidation()
        {
            using var context = NativeContext.Create(CancellationToken.None);
            using var operation = context.AcquireOperationLease();
            // Aligned with DualFileTargetValidator.cs:42: missing native plan raises the specific
            // TargetTransportMismatchException subclass of TargetValidationException.
            Assert.Throws<TargetTransportMismatchException>(() => NativeTargetPairProof.Observe(operation.Handle, 0));
        }

        [Fact]
        public async Task SecondMemberRealCollisionRollsBackFirstAndKeepsForeignFile()
        {
            using var folder = new P9TargetTestInputs.Folder(nameof(SecondMemberRealCollisionRollsBackFirstAndKeepsForeignFile));
            var bundle = P9TargetTestInputs.Bundle(folder.Path);
            string image = Path.Combine(folder.Path, "target.jpg"), video = Path.Combine(folder.Path, "target.MP4");
            var previous = WindowsSplitOutputPublisher.TestHook.Value;
            bool triggered = false;
            WindowsSplitOutputPublisher.TestHook.Value = (trace, _) =>
            {
                if (!triggered && trace.Boundary == SplitPublicationBoundary.BeforeMissingTargetPublication &&
                    string.Equals(trace.FinalPath, video, StringComparison.OrdinalIgnoreCase))
                { File.WriteAllText(video, "foreign companion"); triggered = true; }
                return Task.CompletedTask;
            };
            try
            {
                await Assert.ThrowsAnyAsync<IOException>(() => StructuredTargetWriterService.WriteAsync(bundle,
                    OutputProfile.Create(TargetProtocol.VivoLegacyDualFile, OutputMediaFormat.JpegMp4), image,
                    folder.Path, false, CancellationToken.None));
                Assert.True(triggered);
                Assert.False(File.Exists(image));
                Assert.Equal("foreign companion", File.ReadAllText(video));
                Assert.Empty(Directory.GetFiles(folder.Path, "*.stage"));
            }
            finally { WindowsSplitOutputPublisher.TestHook.Value = previous; }
        }

        [Fact]
        public async Task LockedCompanionDoesNotChangeEitherExistingTarget()
        {
            using var folder = new P9TargetTestInputs.Folder(nameof(LockedCompanionDoesNotChangeEitherExistingTarget));
            var bundle = P9TargetTestInputs.Bundle(folder.Path);
            string image = Path.Combine(folder.Path, "target.jpg"), video = Path.Combine(folder.Path, "target.MP4");
            File.WriteAllText(image, "existing image"); File.WriteAllText(video, "existing video");
            using var locked = File.Open(video, FileMode.Open, FileAccess.Read, FileShare.None);
            var failure = await Record.ExceptionAsync(() => StructuredTargetWriterService.WriteAsync(bundle,
                OutputProfile.Create(TargetProtocol.VivoLegacyDualFile, OutputMediaFormat.JpegMp4), image,
                folder.Path, true, CancellationToken.None));
            var lockedFailure = Assert.IsType<System.ComponentModel.Win32Exception>(failure);
            Assert.Contains(lockedFailure.NativeErrorCode, new[] { 32, 33 });
            Assert.Equal("existing image", File.ReadAllText(image));
            locked.Dispose();
            Assert.Equal("existing video", File.ReadAllText(video));
        }
    }
}

namespace LivePhotoBox.Core.Tests
{
    using System.Buffers.Binary;
    using System.Text;
    using LivePhotoBox.Models;
    using LivePhotoBox.Services.Protocols;
    using LivePhotoBox.Services;
    using Xunit;

    // ==================== Merged from VivoDualFileCoverMetadataTests.cs ====================

    public sealed class VivoDualFileCoverMetadataTests
    {
        [Fact]
        [Trait("Category", "RealSamples")]
        public async Task ChangeCover_RealVivoPair_PreservesTheSourceTailOnOutputJpeg()
        {
            string directory = CreateTempDirectory("lpb_vivo_cover_real");
            string? previousSettingsPath = Environment.GetEnvironmentVariable("LIVEPHOTOBOX_BACKEND_SETTINGS_PATH");
            try
            {
                string sourceImage = Path.Combine(directory, "source.jpg");
                string sourceVideo = Path.Combine(directory, "source.mp4");
                string outputImage = Path.Combine(directory, "output.jpg");
                string outputVideo = Path.Combine(directory, "output.mp4");
                File.Copy(ResolveSample("vivo双文件.jpg"), sourceImage);
                File.Copy(ResolveSample("vivo双文件.mp4"), sourceVideo);
                byte[] sourceTail = ReadVivoTail(await File.ReadAllBytesAsync(sourceImage));
                Assert.NotEmpty(sourceTail);

                var result = await CoverChangeService.ChangeCoverAsync(new CoverChangeRequest
                {
                    ImagePath = sourceImage,
                    VideoPath = sourceVideo,
                    LivePhotoType = LivePhotoType.DualFile,
                    Protocol = LivePhotoProtocolType.Vivo,
                    TimestampUs = 200_000,
                    OutputImagePath = outputImage,
                    OutputVideoPath = outputVideo
                }, CancellationToken.None);

                Assert.True(File.Exists(result.OutputImagePath));
                var reinspected = await new LivePhotoBox.Media.Inspection.SourceInspector()
                    .InspectAsync(result.OutputImagePath, result.OutputVideoPath, CancellationToken.None);
                Assert.Equal(LivePhotoBox.Media.Models.SourceProtocol.VivoLegacyDualFile, reinspected.Protocol);
                Assert.NotEmpty(ReadVivoTail(await File.ReadAllBytesAsync(result.OutputImagePath)));
            }
            finally
            {
                Environment.SetEnvironmentVariable("LIVEPHOTOBOX_BACKEND_SETTINGS_PATH", previousSettingsPath);
                try { Directory.Delete(directory, recursive: true); } catch { /* best effort */ }
            }
        }

        [Fact]
        public async Task Writer_UsesTheV221ImageAndVideoContracts()
        {
            string directory = CreateTempDirectory("lpb_vivo_contract");
            try
            {
                string imagePath = Path.Combine(directory, "pair.jpg");
                string videoPath = Path.Combine(directory, "pair.mp4");
                await File.WriteAllBytesAsync(imagePath, [0xFF, 0xD8, 0xFF, 0xD9]);
                await File.WriteAllBytesAsync(videoPath, Ftyp());

                await LegacyVivoDualFileMetadataWriter.WritePairMetadataAsync(
                    imagePath, videoPath, CancellationToken.None);

                string imageText = Encoding.UTF8.GetString(await File.ReadAllBytesAsync(imagePath));
                string videoText = Encoding.UTF8.GetString(await File.ReadAllBytesAsync(videoPath));
                Assert.Contains("\"version\":2200", imageText);
                Assert.Contains("\"version\":2016", videoText);
                Assert.Contains("\"com.vivo.gallery.livePhoto.newCoverTime\":0", videoText);
                Assert.DoesNotContain("com.android.camera.imageTime", videoText);
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        [Fact]
        public async Task Writer_CreatesOneStandardUuidBoxAndSharedId()
        {
            string directory = CreateTempDirectory("lpb_vivo_pair");
            try
            {
                string imagePath = Path.Combine(directory, "pair.jpg");
                string videoPath = Path.Combine(directory, "pair.mp4");
                await File.WriteAllBytesAsync(imagePath, [0xFF, 0xD8, 0xFF, 0xD9]);
                await File.WriteAllBytesAsync(videoPath, Ftyp());

                await LegacyVivoDualFileMetadataWriter.WritePairMetadataAsync(
                    imagePath, videoPath, CancellationToken.None);

                byte[] image = await File.ReadAllBytesAsync(imagePath);
                byte[] video = await File.ReadAllBytesAsync(videoPath);
                Assert.Equal(1, CountOccurrences(video, "vivoMediaExtInfo"u8));
                string imageId = ExtractId(image);
                string videoId = ExtractId(video);
                Assert.False(string.IsNullOrWhiteSpace(imageId));
                Assert.Equal(imageId, videoId);
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        [Fact]
        public async Task Writer_RemovesAnExistingStandardUuidBoxBeforeAppending()
        {
            string directory = CreateTempDirectory("lpb_vivo_existing");
            try
            {
                string imagePath = Path.Combine(directory, "pair.jpg");
                string videoPath = Path.Combine(directory, "pair.mp4");
                await File.WriteAllBytesAsync(imagePath, [0xFF, 0xD8, 0xFF, 0xD9]);

                byte[] oldUuid = BuildUuidBox(Encoding.UTF8.GetBytes(
                    "vivo{\"com.android.camera.livephoto\":\"old\"}"));
                await File.WriteAllBytesAsync(videoPath,
                [
                    .. Ftyp(),
                    .. oldUuid
                ]);

                await LegacyVivoDualFileMetadataWriter.WritePairMetadataAsync(
                    imagePath, videoPath, CancellationToken.None);

                byte[] result = await File.ReadAllBytesAsync(videoPath);
                Assert.Equal(1, CountOccurrences(result, "vivoMediaExtInfo"u8));
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        [Fact]
        public async Task Writer_DoesNotInventEditedCoverMetadata()
        {
            string directory = CreateTempDirectory("lpb_vivo_unedited");
            try
            {
                string imagePath = Path.Combine(directory, "pair.jpg");
                string videoPath = Path.Combine(directory, "pair.mp4");
                await File.WriteAllBytesAsync(imagePath, [0xFF, 0xD8, 0xFF, 0xD9]);
                await File.WriteAllBytesAsync(videoPath, Ftyp());

                await LegacyVivoDualFileMetadataWriter.WritePairMetadataAsync(
                    imagePath, videoPath, CancellationToken.None);

                string videoText = Encoding.UTF8.GetString(await File.ReadAllBytesAsync(videoPath));
                Assert.DoesNotContain("com.vivo.gallery.livePhoto.bestTime", videoText);
                Assert.Contains("com.vivo.gallery.livePhoto.newCoverTime\":0", videoText);
                Assert.DoesNotContain("com.android.camera.imageTime", videoText);
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        private static string CreateTempDirectory(string prefix)
        {
            string directory = Path.Combine(Path.GetTempPath(), $"{prefix}_{Guid.NewGuid():N}");
            Directory.CreateDirectory(directory);
            return directory;
        }

        private static string ResolveSample(string filename) => TestSampleResolver.ResolveSample(filename);

        private static byte[] ReadVivoTail(byte[] image)
        {
            int start = -1;
            for (int i = image.Length - 6; i >= 0; i--)
            {
                if (image[i] == 'v' && image[i + 1] == 'i' && image[i + 2] == 'v' &&
                    image[i + 3] == 'o' && image[i + 4] == '{')
                {
                    start = i;
                    break;
                }
            }

            Assert.True(start >= 0, "The copied vivo sample must contain a vivo tail.");
            byte[] marker = "cameralbum!"u8.ToArray();
            Assert.True(IndexOf(image, marker, start) >= 0, "The copied vivo sample must contain the tail end marker.");
            return image[start..];
        }

        private static int IndexOf(byte[] haystack, byte[] needle, int start)
        {
            for (int i = start; i <= haystack.Length - needle.Length; i++)
            {
                if (haystack.AsSpan(i, needle.Length).SequenceEqual(needle))
                    return i;
            }
            return -1;
        }

        private static byte[] Ftyp()
            => [0, 0, 0, 8, (byte)'f', (byte)'t', (byte)'y', (byte)'p'];

        private static string ExtractId(byte[] data)
        {
            byte[] marker = Encoding.UTF8.GetBytes("com.android.camera.livephoto\":\"");
            int start = IndexOf(data, marker);
            Assert.True(start >= 0);
            start += marker.Length;
            int end = Array.IndexOf(data, (byte)'\"', start);
            Assert.True(end > start);
            return Encoding.UTF8.GetString(data, start, end - start);
        }

        private static byte[] BuildUuidBox(byte[] payload)
        {
            byte[] userType = Encoding.ASCII.GetBytes("vivoMediaExtInfo");
            int size = 8 + userType.Length + payload.Length;
            byte[] result = new byte[size];
            BinaryPrimitives.WriteUInt32BigEndian(result, (uint)size);
            Encoding.ASCII.GetBytes("uuid").CopyTo(result, 4);
            userType.CopyTo(result, 8);
            payload.CopyTo(result, 8 + userType.Length);
            return result;
        }

        private static int CountOccurrences(byte[] haystack, ReadOnlySpan<byte> needle)
        {
            int count = 0;
            for (int i = 0; i <= haystack.Length - needle.Length; i++)
            {
                if (haystack.AsSpan(i, needle.Length).SequenceEqual(needle))
                    count++;
            }
            return count;
        }

        private static int IndexOf(byte[] haystack, byte[] needle)
        {
            for (int i = 0; i <= haystack.Length - needle.Length; i++)
            {
                if (haystack.AsSpan(i, needle.Length).SequenceEqual(needle))
                    return i;
            }
            return -1;
        }
    }
}
