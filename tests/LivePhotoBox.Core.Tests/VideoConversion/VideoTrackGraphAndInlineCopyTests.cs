using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Media.Workspace;
using LivePhotoBox.Media;
using LivePhotoBox.Protocols.Cleaning;
using LivePhotoBox.Services;
using Xunit;

namespace LivePhotoBox.Core.Tests.Media;

// ==================== Merged from Media/P9R8TrackGraphPassthroughTests.cs ====================

public sealed class P9R8TrackGraphPassthroughTests
{
    [Theory]
    [Trait("Category", "RealSamples")]
    [InlineData("苹果-双文件.JPG", "苹果-双文件.MOV", TargetProtocol.GoogleMicroVideoV1, OutputMediaFormat.JpegMov, 1u)]
    [InlineData("苹果-双文件.JPG", "苹果-双文件.MOV", TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMov, 2u)]
    [InlineData("苹果双文件.HEIC", "苹果双文件.MOV", TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.HeicMov, 2u)]
    public async Task OrdinaryMetadataAuxiliaryTracksAndPcmRemainInTargetMovie(string primaryName, string companionName,
        TargetProtocol target, OutputMediaFormat format, uint nativeTarget)
    {
        string primary = Cached(primaryName), companion = Cached(companionName);
        string primaryHash = Hash(primary), companionHash = Hash(companion);
        using var folder = new P9TargetTestInputs.Folder(nameof(OrdinaryMetadataAuxiliaryTracksAndPcmRemainInTargetMovie) + primaryName + target);
        using var workspace = new MediaWorkspace();
        var profile = OutputProfile.Create(target, format);
        var bundle = await new NeutralMediaService().CreateNeutralBundleAsync(primary, companion, workspace,
            profile.MediaRequirement, PreservationPolicy.BestEffort);
        Assert.NotNull(bundle.MotionVideo);
        Assert.Equal(VideoContainer.Mov, bundle.MotionVideo.VideoContainer);
        byte[] prepared = File.ReadAllBytes(bundle.MotionVideo.Path);
        string output = Path.Combine(folder.Path, format == OutputMediaFormat.HeicMov ? "target.heic" : "target.jpg");
        var auxiliaries = bundle.Manifest.Where(m => m.Role is "GainMap" or "Auxiliary").Select(m =>
            new TargetAuxiliaryExpectation(m.Semantic switch { "GainMap" => 1u, "Original" => 2u, _ => throw new InvalidDataException("Unexpected test asset") },
                (uint)m.ImageContainer, checked((ulong)m.ByteLength), m.Sha256)).ToArray();
        await StructuredTargetWriterService.WriteAsync(bundle, profile, output, workspace.RootDirectory, false, CancellationToken.None);
        var expected = new TargetValidationExpectations(nativeTarget, (uint)format, (uint)bundle.MotionVideo.VideoCodec, bundle.Semantics.Timing.CoverTimestampUs)
        { UseV2 = true, Auxiliaries = auxiliaries };
        using var reader = File.OpenRead(output);
        var observed = NativeTargetValidator.Observe(reader, expected, CancellationToken.None);
        NativeTargetValidator.RequirePass(observed, expected);
        byte[] actual = File.ReadAllBytes(output);
        Assert.Equal(prepared, actual.AsSpan(checked((int)observed.Observed.VideoOffset), checked((int)observed.Observed.VideoLength)).ToArray());
        Assert.Equal(primaryHash, Hash(primary)); Assert.Equal(companionHash, Hash(companion));
        string? root = Environment.GetEnvironmentVariable("LPB_P9R8_TRACK_OUTPUT_ROOT");
        if (!string.IsNullOrEmpty(root))
        {
            string destination = Path.Combine(root, primaryName + "-" + target + "-" + format);
            if (Directory.Exists(destination)) throw new IOException("Snapshot is create-only: " + destination);
            Directory.CreateDirectory(destination);
            File.Copy(output, Path.Combine(destination, Path.GetFileName(output)), false);
            File.Copy(bundle.PrimaryImage.Path, Path.Combine(destination, "prepared" + Path.GetExtension(bundle.PrimaryImage.Path)), false);
            File.WriteAllBytes(Path.Combine(destination, "prepared.mov"), prepared);
            var modules = Process.GetCurrentProcess().Modules.Cast<ProcessModule>()
                .Where(m => m.ModuleName.Equals("LivePhotoBox.Native.dll", StringComparison.OrdinalIgnoreCase))
                .Select(m => new { name = m.ModuleName, path = m.FileName, sha256 = Hash(m.FileName) }).ToArray();
            Assert.Single(modules);
            File.WriteAllText(Path.Combine(destination, "identity.json"), JsonSerializer.Serialize(new
            {
                primary, primaryHash, companion, companionHash, target, format, targetName = target.ToString(), formatName = format.ToString(),
                preparedImageSha256 = Hash(bundle.PrimaryImage.Path), bundle.Semantics, bundle.Manifest,
                outputSha256 = Hash(output), preparedSha256 = Convert.ToHexString(SHA256.HashData(prepared)),
                observed.Observed.VideoOffset, observed.Observed.VideoLength, modules
            }, new JsonSerializerOptions { WriteIndented = true }));
        }
    }
    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task KeepSourceKeepsTheSameNeutralAppleMovieAsProtocolCleaningAlone()
    {
        string primary = Cached("苹果-双文件.JPG"), companion = Cached("苹果-双文件.MOV");
        using var cleanedWorkspace = new MediaWorkspace();
        using var keptWorkspace = new MediaWorkspace();
        var service = new NeutralMediaService();
        var cleaned = await service.CreateNeutralBundleAsync(primary, companion, cleanedWorkspace);
        var kept = await service.CreateNeutralBundleAsync(primary, companion, keptWorkspace,
            SplitMediaRequirements.Get(SplitMediaFormat.KeepSource));
        Assert.Equal(Hash(cleaned.MotionVideo!.Path), Hash(kept.MotionVideo!.Path));
    }

    private static string Cached(string name)
    {
        string path = TestSampleResolver.ResolveSample(name);
        Assert.True(File.Exists(path), "Required RealSample is missing: " + path); return path;
    }
    private static string Hash(string path) { using var stream = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(stream)); }
}

// ==================== Merged from Media/P9R8NativeAuxiliaryCopyTests.cs ====================

public sealed class P9R8NativeAuxiliaryCopyTests
{
    [Theory]
    [InlineData("codec")]
    [InlineData("width")]
    [InlineData("height")]
    [InlineData("matrix")]
    [InlineData("timebase")]
    [InlineData("media-flags")]
    [InlineData("table-flags")]
    [Trait("Category","DerivedRealSamples")]
    public void PublicNativeCopyRejectsMalformedAuxiliarySourceWithoutSuccessProofOrOutput(string defect)
    {
        string original=TestSampleResolver.ResolveSample("苹果-双文件.MOV");
        Assert.True(File.Exists(original));
        byte[] bytes=File.ReadAllBytes(original);string originalHash=Convert.ToHexString(SHA256.HashData(bytes));
        var movie=One(Children(bytes,0,bytes.Length),"moov");
        Box auxiliary=Children(bytes,movie.Body,movie.End).Where(x=>x.Kind=="trak").First(x=>
        {
            var md=One(Children(bytes,x.Body,x.End),"mdia");
            var hd=One(Children(bytes,md.Body,md.End),"hdlr");
            return bytes.AsSpan(hd.Body+8,4).SequenceEqual("auxv"u8);
        });
        var track=Children(bytes,auxiliary.Body,auxiliary.End);var mdia=One(track,"mdia");var media=Children(bytes,mdia.Body,mdia.End);
        var minf=One(media,"minf");var stbl=One(Children(bytes,minf.Body,minf.End),"stbl");var table=Children(bytes,stbl.Body,stbl.End);
        var stsd=One(table,"stsd");var entry=Assert.Single(Children(bytes,stsd.Body+8,stsd.End));
        var tkhd=One(track,"tkhd");var mdhd=One(media,"mdhd");
        switch(defect)
        {
            case "codec":bytes[One(Children(bytes,entry.Body+78,entry.End-4),"hvcC").Body]=0;break;
            case "width":bytes[entry.Body+24]=bytes[entry.Body+25]=0;break;
            case "height":bytes[entry.Body+26]=bytes[entry.Body+27]=0;break;
            case "matrix":BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(tkhd.Body+(bytes[tkhd.Body]==0?40:52)),123);break;
            case "timebase":BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(mdhd.Body+(bytes[mdhd.Body]==0?12:20)),0);break;
            case "media-flags":bytes[mdhd.Body+1]=1;break;
            case "table-flags":bytes[One(table,"stts").Body+1]=1;break;
            default:throw new ArgumentOutOfRangeException(nameof(defect));
        }
        using var folder=new P9TargetTestInputs.Folder(nameof(PublicNativeCopyRejectsMalformedAuxiliarySourceWithoutSuccessProofOrOutput)+defect);
        string input=Path.Combine(folder.Path,"derived.mov"),output=Path.Combine(folder.Path,"must-not-publish.mp4");File.WriteAllBytes(input,bytes);
        using var context=NativeContext.Create();
        var request=new NativeVideoPreservationRequestV1{StructSize=16,ApiVersion=1,Policy=1};
        var diagnostics=new NativeVideoBackendDiagnostics{StructSize=208};
        var proof=new NativeVideoPreservationResultV2{StructSize=192,ApiVersion=2,ProofKind=1,ProofFlags=1};
        var result=NativeMethods.TranscodeVideoV4(context.Handle,input,output,1,1,23,in request,ref diagnostics,ref proof);
        Assert.NotEqual(NativeResult.Ok,result);Assert.Equal(0U,proof.ProofKind);Assert.Equal(0U,proof.ProofFlags);Assert.Equal(0U,proof.Metadata.Status);
        Assert.False(File.Exists(output));Assert.Equal(input,Assert.Single(Directory.GetFiles(folder.Path)));
        Assert.Equal(bytes,File.ReadAllBytes(input));Assert.Equal(originalHash,Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(original))));
    }

    private sealed record Box(int Body,int End,string Kind);
    private static Box One(IReadOnlyList<Box> rows,string kind)=>Assert.Single(rows,x=>x.Kind==kind);
    private static IReadOnlyList<Box> Children(byte[] bytes,int start,int end)
    {
        var rows=new List<Box>();
        while(start<end)
        {
            Assert.InRange(end-start,8,int.MaxValue);uint size=BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(start));int header=8;
            if(size==1){size=checked((uint)BinaryPrimitives.ReadUInt64BigEndian(bytes.AsSpan(start+8)));header=16;}
            Assert.InRange(size,(uint)header,(uint)(end-start));int next=checked(start+(int)size);
            rows.Add(new(start+header,next,System.Text.Encoding.ASCII.GetString(bytes,start+4,4)));start=next;
        }
        Assert.Equal(end,start);return rows;
    }
}

// ==================== Merged from Media/P9R8NativeInlineMetadataTests.cs ====================

public sealed class P9R8NativeInlineMetadataTests
{
    [Theory]
    [InlineData("valid")]
    [InlineData("playback-literal")]
    [InlineData("camera-literal")]
    [InlineData("model-flags")]
    [InlineData("model-terminator")]
    [InlineData("reference-child")]
    [InlineData("duplicate-field")]
    [InlineData("implicit-container")]
    [InlineData("implicit-model")]
    [Trait("Category","DerivedRealSamples")]
    public async Task PublicNativeCopyValidatesInlineMetadataBeforeAuthorizingProof(string defect)
    {
        string original=TestSampleResolver.ResolveSample("三星.jpg");
        string sourceHash=Hash(File.ReadAllBytes(original));
        using var workspace=new MediaWorkspace();
        var bundle=await new NeutralMediaService().CreateNeutralBundleAsync(original,null,workspace);
        byte[] b=File.ReadAllBytes(Assert.IsType<LivePhotoBox.Media.Models.MediaArtifact>(bundle.MotionVideo).Path);
        var movie=One(Children(b,0,b.Length),"moov");var user=One(Children(b,movie.Body,movie.End),"udta");var fields=Children(b,user.Body,user.End);
        Box play=One(fields,"SDLN"),camera=One(fields,"smrd"),modelContainer=One(fields,"smta");
        var model=One(Children(b,modelContainer.Body+4,modelContainer.End),"mdln");
        switch(defect)
        {
            case "valid":break;
            case "playback-literal":b[play.Body]^=1;break;
            case "camera-literal":b[camera.Body]^=1;break;
            case "model-flags":b[modelContainer.Body+1]=1;break;
            case "model-terminator":b[model.Body]=0;break;
            case "reference-child":"iloc"u8.CopyTo(b.AsSpan(model.Body-4));break;
            case "duplicate-field":"SDLN"u8.CopyTo(b.AsSpan(camera.Body-4));"SEQ_PLAY"u8.CopyTo(b.AsSpan(camera.Body));break;
            case "implicit-container":b.AsSpan(modelContainer.Body-8,4).Clear();break;
            case "implicit-model":b.AsSpan(model.Body-8,4).Clear();break;
            default:throw new ArgumentOutOfRangeException(nameof(defect));
        }
        using var folder=new P9TargetTestInputs.Folder(nameof(PublicNativeCopyValidatesInlineMetadataBeforeAuthorizingProof)+defect);
        string input=Path.Combine(folder.Path,"derived.mp4"),output=Path.Combine(folder.Path,"must-not-publish.mov");File.WriteAllBytes(input,b);
        using var context=NativeContext.Create();
        var request=new NativeVideoPreservationRequestV1{StructSize=16,ApiVersion=1,Policy=1};
        var diagnostics=new NativeVideoBackendDiagnostics{StructSize=208};
        var proof=new NativeVideoPreservationResultV2{StructSize=192,ApiVersion=2,ProofKind=1,ProofFlags=1};
        // C ABI order is container then codec: MOV=2, explicit Copy=1.
        var result=NativeMethods.TranscodeVideoV4(context.Handle,input,output,targetContainer:2,targetCodec:1,crf:23,in request,ref diagnostics,ref proof);
        if(defect=="valid")
        {
            Assert.Equal(NativeResult.Ok,result);Assert.Equal(1U,proof.ProofKind);Assert.Equal(1U,proof.ProofFlags);
            Assert.True(File.Exists(output));Assert.Equal(2,Directory.GetFiles(folder.Path).Length);
            Assert.Equal((ulong)b.Length,proof.SourceLength);Assert.Equal((ulong)new FileInfo(output).Length,proof.OutputLength);
            Assert.Equal(Hash(b),ProofHash(proof,true));Assert.Equal(Hash(File.ReadAllBytes(output)),ProofHash(proof,false));
            Assert.Equal(b,File.ReadAllBytes(input));Assert.Equal(sourceHash,Hash(File.ReadAllBytes(original)));return;
        }
        Assert.NotEqual(NativeResult.Ok,result);Assert.Equal(0U,proof.ProofKind);Assert.Equal(0U,proof.ProofFlags);Assert.Equal(0U,proof.Metadata.Status);
        var failure=Record.Exception(()=>context.ThrowIfFailed(result));Assert.NotNull(failure);Assert.Contains("movie static metadata",failure.Message);
        Assert.False(File.Exists(output));Assert.Equal(input,Assert.Single(Directory.GetFiles(folder.Path)));
        Assert.Equal(b,File.ReadAllBytes(input));Assert.Equal(sourceHash,Hash(File.ReadAllBytes(original)));
    }
    private static string Hash(byte[] b)=>Convert.ToHexString(SHA256.HashData(b));
    private static unsafe string ProofHash(NativeVideoPreservationResultV2 proof,bool source)
    {
        byte* bytes=source?proof.SourceFileSha256:proof.OutputFileSha256;return Convert.ToHexString(new ReadOnlySpan<byte>(bytes,32));
    }
    private sealed record Box(int Body,int End,string Kind);
    private static Box One(IReadOnlyList<Box> rows,string kind)=>Assert.Single(rows,x=>x.Kind==kind);
    private static List<Box> Children(byte[] b,int at,int end)
    {
        var result=new List<Box>();
        while(at<end)
        {
            int n=checked((int)BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(at))),header=8;
            if(n==1){n=checked((int)BinaryPrimitives.ReadUInt64BigEndian(b.AsSpan(at+8)));header=16;}
            Assert.InRange(n,header,end-at);result.Add(new(at+header,at+n,System.Text.Encoding.ASCII.GetString(b,at+4,4)));at+=n;
        }
        Assert.Equal(end,at);return result;
    }
}

// ==================== Merged from Media/P9R8NativeInlineSceneCopyTests.cs ====================

public sealed class P9R8NativeInlineSceneCopyTests
{
    [Theory]
    [InlineData("valid")]
    [InlineData("non-copy")]
    [InlineData("duplicate")]
    [InlineData("unknown")]
    [InlineData("missing")]
    [InlineData("overflow")]
    [InlineData("scene-slices")]
    [InlineData("nested-reference")]
    [InlineData("timestamp-order")]
    [InlineData("escaped-string")]
    [InlineData("prefix")]
    [InlineData("suffix")]
    [InlineData("implicit")]
    [InlineData("oversized")]
    [Trait("Category","RealSamplesAndDerived")]
    public async Task ActualCopyRequiresClosedInlineSceneGrammarAndClearsFailureProof(string defect)
    {
        string original=TestSampleResolver.ResolveSample("荣耀.jpg");
        string originalHash=Hash(File.ReadAllBytes(original));using var workspace=new MediaWorkspace();
        var bundle=await new NeutralMediaService().CreateNeutralBundleAsync(original,null,workspace);
        byte[] b=File.ReadAllBytes(Assert.IsType<MediaArtifact>(bundle.MotionVideo).Path);
        var movie=One(Children(b,0,b.Length),"moov");var scene=One(Children(b,movie.Body,movie.End),"gnre");
        foreach(var mdat in Children(b,0,b.Length).Where(x=>x.Kind=="mdat"))Assert.True(mdat.End<=movie.Body-8);
        string text=Encoding.UTF8.GetString(b,scene.Body,scene.End-scene.Body),changed=text;
        (string Before,string After) edit=defect switch
        {
            "valid" or "non-copy" or "prefix" or "suffix" or "implicit" or "oversized"=>("",""),
            "duplicate"=>("\"effect\":1","\"effect\":1,\"effect\":1"),
            "unknown"=>("\"effect\":1","\"offset\":1"),
            "missing"=>("\"effect\":1,",""),
            "overflow"=>("\"score\":22.755201","\"score\":1e999"),
            "scene-slices"=>("\"sceneSlices\":[]","\"sceneSlices\":[{}]"),
            "nested-reference"=>("\"sceneSlices\":[]","\"sceneSlices\":[],\"offset\":0"),
            "timestamp-order"=>("\"endTime\":1784956304054","\"endTime\":0"),
            "escaped-string"=>("\"scene\":\"122\"","\"scene\":\"\\u0031\""),
            _=>throw new ArgumentOutOfRangeException(nameof(defect))
        };
        if(edit.Before.Length>0)
        {
            Assert.Contains(edit.Before,text);changed=text.Replace(edit.Before,edit.After,StringComparison.Ordinal);Assert.NotEqual(text,changed);
        }
        else if(defect=="oversized")changed=text.Insert(6,new string(' ',16384));
        if(changed!=text)
        {
            byte[] payload=Encoding.UTF8.GetBytes(changed);int delta=payload.Length-(scene.End-scene.Body);
            b=b[..scene.Body].Concat(payload).Concat(b[scene.End..]).ToArray();
            BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(scene.Body-8),checked((uint)(payload.Length+8)));
            BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(movie.Body-8),checked((uint)(movie.End-movie.Body+8+delta)));
        }
        if(defect=="prefix")b[scene.Body]=1;
        if(defect=="suffix")b[scene.End-1]=1;
        if(defect=="implicit")b.AsSpan(scene.Body-8,4).Clear();
        using var folder=new P9TargetTestInputs.Folder(nameof(ActualCopyRequiresClosedInlineSceneGrammarAndClearsFailureProof)+defect);
        string input=Path.Combine(folder.Path,"source.mp4"),output=Path.Combine(folder.Path,"target.mov");File.WriteAllBytes(input,b);
        using var context=NativeContext.Create();
        var diagnostic=new NativeVideoBackendDiagnostics{StructSize=208};var proof=new NativeVideoPreservationResultV2{StructSize=192,ApiVersion=2,ProofKind=1,ProofFlags=1};
        if(defect=="non-copy")
        {
            // 094f410a (video_transcode_dispatch.cpp:90,123-135): Strict (Policy=0) rejects non-copy omission
            // of copy-only gnre scene metadata; BestEffort (Policy=1) permits transcoding with ProofKind==0.
            var strictRequest=new NativeVideoPreservationRequestV1{StructSize=16,ApiVersion=1,Policy=0};
            var strictResult=NativeMethods.TranscodeVideoV4(context.Handle,input,output,targetContainer:2,targetCodec:2,crf:23,in strictRequest,ref diagnostic,ref proof);
            Assert.NotEqual(NativeResult.Ok,strictResult);Assert.Equal(0U,proof.ProofKind);Assert.Equal(0U,proof.ProofFlags);Assert.Equal(0U,proof.Metadata.Status);
            Assert.False(File.Exists(output));Assert.Equal(input,Assert.Single(Directory.GetFiles(folder.Path)));

            var bestEffortRequest=new NativeVideoPreservationRequestV1{StructSize=16,ApiVersion=1,Policy=1};
            var bestEffortProof=new NativeVideoPreservationResultV2{StructSize=192,ApiVersion=2,ProofKind=1,ProofFlags=1};
            var bestEffortResult=NativeMethods.TranscodeVideoV4(context.Handle,input,output,targetContainer:2,targetCodec:2,crf:23,in bestEffortRequest,ref diagnostic,ref bestEffortProof);
            Assert.Equal(NativeResult.Ok,bestEffortResult);Assert.Equal(0U,bestEffortProof.ProofKind);Assert.Equal(0U,bestEffortProof.ProofFlags);
            Assert.True(File.Exists(output) && new FileInfo(output).Length > 0);
        }
        else if(defect=="valid")
        {
            var request=new NativeVideoPreservationRequestV1{StructSize=16,ApiVersion=1,Policy=1};
            var result=NativeMethods.TranscodeVideoV4(context.Handle,input,output,targetContainer:2,targetCodec:1,crf:23,in request,ref diagnostic,ref proof);
            Assert.Equal(NativeResult.Ok,result);Assert.Equal(1U,proof.ProofKind);Assert.Equal(1U,proof.ProofFlags);
            Assert.Equal((ulong)b.Length,proof.SourceLength);Assert.Equal((ulong)new FileInfo(output).Length,proof.OutputLength);
            Assert.Equal(Hash(b),ProofHash(proof,true));Assert.Equal(Hash(File.ReadAllBytes(output)),ProofHash(proof,false));
            var target=File.ReadAllBytes(output);var tm=One(Children(target,0,target.Length),"moov");var ts=One(Children(target,tm.Body,tm.End),"gnre");
            Assert.Equal(b[(scene.Body-8)..scene.End],target[(ts.Body-8)..ts.End]);Assert.Equal(2,Directory.GetFiles(folder.Path).Length);
            if(Environment.GetEnvironmentVariable("LIVEPHOTOBOX_P9_SCENE_PROOF_SNAPSHOT") is { Length: > 0 } snapshot)
            {
                Assert.False(Directory.Exists(snapshot));Directory.CreateDirectory(snapshot);
                File.Copy(input,Path.Combine(snapshot,"source.mp4"));File.Copy(output,Path.Combine(snapshot,"copy.mov"));
                var native=Assert.Single(System.Diagnostics.Process.GetCurrentProcess().Modules.Cast<System.Diagnostics.ProcessModule>(),m=>m.ModuleName=="LivePhotoBox.Native.dll");
                File.WriteAllText(Path.Combine(snapshot,"proof.json"),System.Text.Json.JsonSerializer.Serialize(new
                {
                    Original=original,OriginalSha256=originalHash,SourceSha256=ProofHash(proof,true),OutputSha256=ProofHash(proof,false),
                    proof.SourceLength,proof.OutputLength,proof.ProofKind,proof.ProofFlags,MetadataStatus=proof.Metadata.Status,
                    NativePath=native.FileName,NativeSha256=Hash(File.ReadAllBytes(native.FileName))
                },new System.Text.Json.JsonSerializerOptions{WriteIndented=true}));
            }
        }
        else
        {
            // Strict (Policy=0) rejects malformed inline scene metadata; BestEffort (Policy=1) falls back to transcode with ProofKind==0.
            var strictRequest=new NativeVideoPreservationRequestV1{StructSize=16,ApiVersion=1,Policy=0};
            var result=NativeMethods.TranscodeVideoV4(context.Handle,input,output,targetContainer:2,targetCodec:1,crf:23,in strictRequest,ref diagnostic,ref proof);
            Assert.NotEqual(NativeResult.Ok,result);Assert.Equal(0U,proof.ProofKind);Assert.Equal(0U,proof.ProofFlags);Assert.Equal(0U,proof.Metadata.Status);
            Assert.False(File.Exists(output));Assert.Equal(input,Assert.Single(Directory.GetFiles(folder.Path)));

            var bestEffortRequest=new NativeVideoPreservationRequestV1{StructSize=16,ApiVersion=1,Policy=1};
            var bestEffortProof=new NativeVideoPreservationResultV2{StructSize=192,ApiVersion=2,ProofKind=1,ProofFlags=1};
            var bestEffortResult=NativeMethods.TranscodeVideoV4(context.Handle,input,output,targetContainer:2,targetCodec:1,crf:23,in bestEffortRequest,ref diagnostic,ref bestEffortProof);
            if(defect=="implicit")
            {
                // 盒长度 size=0 破坏了内部 ISOBMFF 盒边界导致解封装失败，BestEffort 同样应诚实报错。
                Assert.NotEqual(NativeResult.Ok,bestEffortResult);Assert.Equal(0U,bestEffortProof.ProofKind);Assert.Equal(0U,bestEffortProof.ProofFlags);
                Assert.False(File.Exists(output));
            }
            else
            {
                Assert.Equal(NativeResult.Ok,bestEffortResult);Assert.Equal(0U,bestEffortProof.ProofKind);Assert.Equal(0U,bestEffortProof.ProofFlags);
                Assert.True(File.Exists(output) && new FileInfo(output).Length > 0);
            }
        }
        Assert.Equal(b,File.ReadAllBytes(input));Assert.Equal(originalHash,Hash(File.ReadAllBytes(original)));
    }
    private static string Hash(byte[] b)=>Convert.ToHexString(SHA256.HashData(b));
    private static unsafe string ProofHash(NativeVideoPreservationResultV2 proof,bool source){byte* b=source?proof.SourceFileSha256:proof.OutputFileSha256;return Convert.ToHexString(new ReadOnlySpan<byte>(b,32));}
    private sealed record Box(int Body,int End,string Kind);
    private static Box One(IReadOnlyList<Box> rows,string kind)=>Assert.Single(rows,x=>x.Kind==kind);
    private static List<Box> Children(byte[] b,int at,int end)
    {
        var rows=new List<Box>();while(at<end){int n=checked((int)BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(at))),header=8;if(n==1){n=checked((int)BinaryPrimitives.ReadUInt64BigEndian(b.AsSpan(at+8)));header=16;}Assert.InRange(n,header,end-at);rows.Add(new(at+header,at+n,Encoding.ASCII.GetString(b,at+4,4)));at+=n;}Assert.Equal(end,at);return rows;
    }
}

// ==================== Merged from Media/P9R8NativeInlineTransformCopyTests.cs ====================

public sealed class P9R8NativeInlineTransformCopyTests
{
    [Theory]
    [InlineData("valid")]
    [InlineData("non-copy")]
    [InlineData("version")]
    [InlineData("matrix-count")]
    [InlineData("orientation")]
    [InlineData("size")]
    [InlineData("crop-scale")]
    [InlineData("matrix")]
    [InlineData("duplicate")]
    [InlineData("unknown")]
    [InlineData("missing")]
    [InlineData("overflow")]
    [InlineData("array-size")]
    [InlineData("escaped-string")]
    [InlineData("oversized")]
    [InlineData("implicit")]
    [Trait("Category","RealSamplesAndDerived")]
    public async Task InlineTransformValuesAreCarriedOnlyByCompleteCopyWithClosedGrammar(string defect)
    {
        string original=TestSampleResolver.ResolveSample("一加.jpg");
        string sourceHash=Hash(File.ReadAllBytes(original));using var workspace=new MediaWorkspace();
        var bundle=await new NeutralMediaService().CreateNeutralBundleAsync(original,null,workspace);
        byte[] b=File.ReadAllBytes(Assert.IsType<MediaArtifact>(bundle.MotionVideo).Path);
        var movie=One(Children(b,0,b.Length),"moov");var extension=One(Children(b,movie.Body,movie.End),"lpex");
        Assert.Equal(b.Length,movie.End);Assert.Equal(movie.End,extension.End);
        string text=Encoding.UTF8.GetString(b,extension.Body,extension.End-extension.Body),changed=text;
        (string Before,string After) edit=defect switch
        {
            "valid" or "non-copy" or "oversized" or "implicit"=>("",""),
            "version"=>("\"version\":1","\"version\":2"),
            "matrix-count"=>("\"matrixCount\":0","\"matrixCount\":1"),
            "orientation"=>("\"videoOrientation\":90","\"videoOrientation\":91"),
            "size"=>("\"videoSize\":[1728,1296]","\"videoSize\":[0,1296]"),
            "crop-scale"=>("[1.11,1.11]","[0,1.11]"),
            "matrix"=>("[1.0,0.0,-3.0E-6","[0.0,0.0,-3.0E-6"),
            "duplicate"=>("\"version\":1","\"version\":1,\"version\":1"),
            "unknown"=>("\"version\":1","\"version\":1,\"offset\":1"),
            "missing"=>("\"version\":1,",""),
            "overflow"=>("\"photoCropFactor\":0.0","\"photoCropFactor\":1e999"),
            "array-size"=>("[0,0,0,0]","[0,0,0]"),
            "escaped-string"=>("OppoMotionVideoExt","Oppo\\u004dotionVideoExt"),
            _=>throw new ArgumentOutOfRangeException(nameof(defect))
        };
        if(edit.Before.Length>0)
        {
            Assert.Contains(edit.Before,text);changed=text.Replace(edit.Before,edit.After,StringComparison.Ordinal);Assert.NotEqual(text,changed);
        }
        else if(defect=="oversized")changed=text+new string(' ',16384);
        if(changed!=text)
        {
            byte[] payload=Encoding.UTF8.GetBytes(changed);int delta=payload.Length-(extension.End-extension.Body);
            b=b[..extension.Body].Concat(payload).ToArray();
            BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(extension.Body-8),checked((uint)(payload.Length+8)));
            BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(movie.Body-8),checked((uint)(movie.End-movie.Body+8+delta)));
        }
        if(defect=="implicit")b.AsSpan(extension.Body-8,4).Clear();
        using var folder=new P9TargetTestInputs.Folder(nameof(InlineTransformValuesAreCarriedOnlyByCompleteCopyWithClosedGrammar)+defect);
        string input=Path.Combine(folder.Path,"source.mp4"),output=Path.Combine(folder.Path,"target.mov");File.WriteAllBytes(input,b);
        using var context=NativeContext.Create();
        var diagnostic=new NativeVideoBackendDiagnostics{StructSize=208};var proof=new NativeVideoPreservationResultV2{StructSize=192,ApiVersion=2,ProofKind=1,ProofFlags=1};
        if(defect=="non-copy")
        {
            // 094f410a (video_transcode_dispatch.cpp:90,123-135): Strict (Policy=0) rejects non-copy omission
            // of copy-only lpex transform metadata; BestEffort (Policy=1) permits transcoding with ProofKind==0.
            var strictRequest=new NativeVideoPreservationRequestV1{StructSize=16,ApiVersion=1,Policy=0};
            var strictResult=NativeMethods.TranscodeVideoV4(context.Handle,input,output,targetContainer:2,targetCodec:2,crf:23,in strictRequest,ref diagnostic,ref proof);
            Assert.NotEqual(NativeResult.Ok,strictResult);Assert.Equal(0U,proof.ProofKind);Assert.Equal(0U,proof.ProofFlags);Assert.Equal(0U,proof.Metadata.Status);
            var error=Record.Exception(()=>context.ThrowIfFailed(strictResult));Assert.NotNull(error);Assert.Contains("movie static metadata",error.Message);
            Assert.False(File.Exists(output));Assert.Equal(input,Assert.Single(Directory.GetFiles(folder.Path)));

            var bestEffortRequest=new NativeVideoPreservationRequestV1{StructSize=16,ApiVersion=1,Policy=1};
            var bestEffortProof=new NativeVideoPreservationResultV2{StructSize=192,ApiVersion=2,ProofKind=1,ProofFlags=1};
            var bestEffortResult=NativeMethods.TranscodeVideoV4(context.Handle,input,output,targetContainer:2,targetCodec:2,crf:23,in bestEffortRequest,ref diagnostic,ref bestEffortProof);
            Assert.Equal(NativeResult.Ok,bestEffortResult);Assert.Equal(0U,bestEffortProof.ProofKind);Assert.Equal(0U,bestEffortProof.ProofFlags);
            Assert.True(File.Exists(output) && new FileInfo(output).Length > 0);
        }
        else if(defect=="valid")
        {
            var request=new NativeVideoPreservationRequestV1{StructSize=16,ApiVersion=1,Policy=1};
            var result=NativeMethods.TranscodeVideoV4(context.Handle,input,output,targetContainer:2,targetCodec:1,crf:23,in request,ref diagnostic,ref proof);
            Assert.Equal(NativeResult.Ok,result);Assert.Equal(1U,proof.ProofKind);Assert.Equal(1U,proof.ProofFlags);
            Assert.Equal((ulong)b.Length,proof.SourceLength);Assert.Equal((ulong)new FileInfo(output).Length,proof.OutputLength);
            Assert.Equal(Hash(b),ProofHash(proof,true));Assert.Equal(Hash(File.ReadAllBytes(output)),ProofHash(proof,false));
            Assert.Equal(2,Directory.GetFiles(folder.Path).Length);
        }
        else
        {
            // Strict (Policy=0) rejects malformed inline transform metadata; BestEffort (Policy=1) falls back to transcode with ProofKind==0.
            var strictRequest=new NativeVideoPreservationRequestV1{StructSize=16,ApiVersion=1,Policy=0};
            var result=NativeMethods.TranscodeVideoV4(context.Handle,input,output,targetContainer:2,targetCodec:1,crf:23,in strictRequest,ref diagnostic,ref proof);
            Assert.NotEqual(NativeResult.Ok,result);Assert.Equal(0U,proof.ProofKind);Assert.Equal(0U,proof.ProofFlags);Assert.Equal(0U,proof.Metadata.Status);
            var error=Record.Exception(()=>context.ThrowIfFailed(result));Assert.NotNull(error);Assert.Contains("movie static metadata",error.Message);
            Assert.False(File.Exists(output));Assert.Equal(input,Assert.Single(Directory.GetFiles(folder.Path)));

            var bestEffortRequest=new NativeVideoPreservationRequestV1{StructSize=16,ApiVersion=1,Policy=1};
            var bestEffortProof=new NativeVideoPreservationResultV2{StructSize=192,ApiVersion=2,ProofKind=1,ProofFlags=1};
            var bestEffortResult=NativeMethods.TranscodeVideoV4(context.Handle,input,output,targetContainer:2,targetCodec:1,crf:23,in bestEffortRequest,ref diagnostic,ref bestEffortProof);
            if(defect is "implicit-url" or "implicit-mett")
            {
                // 盒长度 size=0 破坏了内部 ISOBMFF 盒边界导致解封装失败，BestEffort 同样应诚实报错。
                Assert.NotEqual(NativeResult.Ok,bestEffortResult);Assert.Equal(0U,bestEffortProof.ProofKind);Assert.Equal(0U,bestEffortProof.ProofFlags);
                Assert.False(File.Exists(output));
            }
            else
            {
                Assert.Equal(NativeResult.Ok,bestEffortResult);Assert.Equal(0U,bestEffortProof.ProofKind);Assert.Equal(0U,bestEffortProof.ProofFlags);
                Assert.True(File.Exists(output) && new FileInfo(output).Length > 0);
            }
        }
        Assert.Equal(b,File.ReadAllBytes(input));Assert.Equal(sourceHash,Hash(File.ReadAllBytes(original)));
    }
    private static string Hash(byte[] b)=>Convert.ToHexString(SHA256.HashData(b));
    private static unsafe string ProofHash(NativeVideoPreservationResultV2 proof,bool source){byte* b=source?proof.SourceFileSha256:proof.OutputFileSha256;return Convert.ToHexString(new ReadOnlySpan<byte>(b,32));}
    private sealed record Box(int Body,int End,string Kind);
    private static Box One(IReadOnlyList<Box> rows,string kind)=>Assert.Single(rows,x=>x.Kind==kind);
    private static List<Box> Children(byte[] b,int at,int end)
    {
        var rows=new List<Box>();while(at<end){int n=checked((int)BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(at))),header=8;if(n==1){n=checked((int)BinaryPrimitives.ReadUInt64BigEndian(b.AsSpan(at+8)));header=16;}Assert.InRange(n,header,end-at);rows.Add(new(at+header,at+n,System.Text.Encoding.ASCII.GetString(b,at+4,4)));at+=n;}Assert.Equal(end,at);return rows;
    }
}

// ==================== Merged from Media/P9R8NativeTimedOpaqueCopyTests.cs ====================

public sealed class P9R8NativeTimedOpaqueCopyTests
{
    [Theory]
    [InlineData("valid")]
    [InlineData("non-copy")]
    [InlineData("first-mime")]
    [InlineData("second-mime")]
    [InlineData("description-count")]
    [InlineData("external-reference")]
    [InlineData("media-flags")]
    [InlineData("timebase")]
    [InlineData("duration")]
    [InlineData("null-header-flags")]
    [InlineData("track-matrix")]
    [InlineData("track-size")]
    [InlineData("implicit-mett")]
    [InlineData("implicit-mdia")]
    [InlineData("implicit-minf")]
    [InlineData("implicit-stbl")]
    [InlineData("implicit-co64")]
    [InlineData("implicit-dinf")]
    [InlineData("implicit-dref")]
    [InlineData("implicit-url")]
    [InlineData("implicit-nmhd-last")]
    [InlineData("table-flags")]
    [InlineData("chunk-outside-owner")]
    [Trait("Category","RealSamplesAndDerived")]
    public async Task OpaqueTimedMetadataRequiresActualCopyAndACompleteLocalGraph(string defect)
    {
        string original=TestSampleResolver.ResolveSample("vivo.jpg");
        string sourceHash=Hash(File.ReadAllBytes(original));using var workspace=new MediaWorkspace();
        var bundle=await new NeutralMediaService().CreateNeutralBundleAsync(original,null,workspace);
        byte[] b=File.ReadAllBytes(Assert.IsType<MediaArtifact>(bundle.MotionVideo).Path);
        var movie=One(Children(b,0,b.Length),"moov");
        var track=Assert.Single(Children(b,movie.Body,movie.End).Where(x=>x.Kind=="trak"),x=>
        {
            var md=One(Children(b,x.Body,x.End),"mdia");var hd=One(Children(b,md.Body,md.End),"hdlr");return b.AsSpan(hd.Body+8,4).SequenceEqual("meta"u8);
        });
        var tc=Children(b,track.Body,track.End);var tkhd=One(tc,"tkhd");var mdia=One(tc,"mdia");var media=Children(b,mdia.Body,mdia.End);var mdhd=One(media,"mdhd");
        var minf=One(media,"minf");var mc=Children(b,minf.Body,minf.End);var nmhd=One(mc,"nmhd");var dinf=One(mc,"dinf");var dref=One(Children(b,dinf.Body,dinf.End),"dref");var url=Assert.Single(Children(b,dref.Body+8,dref.End));
        var stbl=One(mc,"stbl");var tables=Children(b,stbl.Body,stbl.End);var stsd=One(tables,"stsd");var entry=One(Children(b,stsd.Body+8,stsd.End),"mett");
        int mimeLength="application/livePhoto-meta".Length+1;
        switch(defect)
        {
            case "valid":case "non-copy":break;
            case "first-mime":b[entry.Body]^=1;break;
            case "second-mime":b[entry.Body+mimeLength]^=1;break;
            case "description-count":BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(stsd.Body+4),2);break;
            case "external-reference":b[url.Body+3]=0;break;
            case "media-flags":b[mdhd.Body+1]=1;break;
            case "timebase":BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(mdhd.Body+(b[mdhd.Body]==0?12:20)),0);break;
            case "duration":b.AsSpan(mdhd.Body+(b[mdhd.Body]==0?16:24),b[mdhd.Body]==0?4:8).Clear();break;
            case "null-header-flags":b[nmhd.Body+1]=1;break;
            case "track-matrix":BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(tkhd.Body+(b[tkhd.Body]==0?40:52)),123);break;
            case "track-size":BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(tkhd.End-8),65536);break;
            case "implicit-mett":b.AsSpan(entry.Body-8,4).Clear();break;
            case "implicit-mdia":b.AsSpan(mdia.Body-8,4).Clear();break;
            case "implicit-minf":b.AsSpan(minf.Body-8,4).Clear();break;
            case "implicit-stbl":b.AsSpan(stbl.Body-8,4).Clear();break;
            case "implicit-co64":b.AsSpan(One(tables,"co64").Body-8,4).Clear();break;
            case "implicit-dinf":b.AsSpan(dinf.Body-8,4).Clear();break;
            case "implicit-dref":b.AsSpan(dref.Body-8,4).Clear();break;
            case "implicit-url":b.AsSpan(url.Body-8,4).Clear();break;
            case "implicit-nmhd-last":
                byte[] reordered=mc.Where(x=>x!=nmhd).SelectMany(x=>b[(x.Body-8)..x.End]).Concat(b[(nmhd.Body-8)..nmhd.End]).ToArray();
                Assert.Equal(minf.End-minf.Body,reordered.Length);reordered.CopyTo(b,minf.Body);b.AsSpan(minf.End-12,4).Clear();break;
            case "table-flags":b[One(tables,"stts").Body+1]=1;break;
            case "chunk-outside-owner":BinaryPrimitives.WriteUInt64BigEndian(b.AsSpan(One(tables,"co64").Body+8),ulong.MaxValue);break;
            default:throw new ArgumentOutOfRangeException(nameof(defect));
        }
        using var folder=new P9TargetTestInputs.Folder(nameof(OpaqueTimedMetadataRequiresActualCopyAndACompleteLocalGraph)+defect);
        string input=Path.Combine(folder.Path,"source.mp4"),output=Path.Combine(folder.Path,"target.mov");File.WriteAllBytes(input,b);
        using var context=NativeContext.Create();
        var diagnostic=new NativeVideoBackendDiagnostics{StructSize=208};var proof=new NativeVideoPreservationResultV2{StructSize=192,ApiVersion=2,ProofKind=1,ProofFlags=1};
        if(defect=="non-copy")
        {
            // 094f410a (video_transcode_dispatch.cpp:90,123-135): Strict (Policy=0) rejects non-copy omission
            // of copy-only mett timed metadata; BestEffort (Policy=1) permits transcoding with ProofKind==0.
            var strictRequest=new NativeVideoPreservationRequestV1{StructSize=16,ApiVersion=1,Policy=0};
            var strictResult=NativeMethods.TranscodeVideoV4(context.Handle,input,output,targetContainer:2,targetCodec:2,crf:23,in strictRequest,ref diagnostic,ref proof);
            Assert.NotEqual(NativeResult.Ok,strictResult);Assert.Equal(0U,proof.ProofKind);Assert.Equal(0U,proof.ProofFlags);Assert.Equal(0U,proof.Metadata.Status);
            Assert.False(File.Exists(output));Assert.Equal(input,Assert.Single(Directory.GetFiles(folder.Path)));

            var bestEffortRequest=new NativeVideoPreservationRequestV1{StructSize=16,ApiVersion=1,Policy=1};
            var bestEffortProof=new NativeVideoPreservationResultV2{StructSize=192,ApiVersion=2,ProofKind=1,ProofFlags=1};
            var bestEffortResult=NativeMethods.TranscodeVideoV4(context.Handle,input,output,targetContainer:2,targetCodec:2,crf:23,in bestEffortRequest,ref diagnostic,ref bestEffortProof);
            Assert.Equal(NativeResult.Ok,bestEffortResult);Assert.Equal(0U,bestEffortProof.ProofKind);Assert.Equal(0U,bestEffortProof.ProofFlags);
            Assert.True(File.Exists(output) && new FileInfo(output).Length > 0);
        }
        else if(defect=="valid")
        {
            var request=new NativeVideoPreservationRequestV1{StructSize=16,ApiVersion=1,Policy=1};
            var result=NativeMethods.TranscodeVideoV4(context.Handle,input,output,targetContainer:2,targetCodec:1,crf:23,in request,ref diagnostic,ref proof);
            Assert.Equal(NativeResult.Ok,result);Assert.Equal(1U,proof.ProofKind);Assert.Equal(1U,proof.ProofFlags);
            Assert.Equal((ulong)b.Length,proof.SourceLength);Assert.Equal((ulong)new FileInfo(output).Length,proof.OutputLength);
            Assert.Equal(Hash(b),ProofHash(proof,true));Assert.Equal(Hash(File.ReadAllBytes(output)),ProofHash(proof,false));
            Assert.Equal(2,Directory.GetFiles(folder.Path).Length);
        }
        else
        {
            // Strict (Policy=0) rejects incomplete timed metadata track graph; BestEffort (Policy=1) falls back to transcode with ProofKind==0.
            var strictRequest=new NativeVideoPreservationRequestV1{StructSize=16,ApiVersion=1,Policy=0};
            var result=NativeMethods.TranscodeVideoV4(context.Handle,input,output,targetContainer:2,targetCodec:1,crf:23,in strictRequest,ref diagnostic,ref proof);
            Assert.NotEqual(NativeResult.Ok,result);Assert.Equal(0U,proof.ProofKind);Assert.Equal(0U,proof.ProofFlags);Assert.Equal(0U,proof.Metadata.Status);
            Assert.False(File.Exists(output));Assert.Equal(input,Assert.Single(Directory.GetFiles(folder.Path)));

            var bestEffortRequest=new NativeVideoPreservationRequestV1{StructSize=16,ApiVersion=1,Policy=1};
            var bestEffortProof=new NativeVideoPreservationResultV2{StructSize=192,ApiVersion=2,ProofKind=1,ProofFlags=1};
            var bestEffortResult=NativeMethods.TranscodeVideoV4(context.Handle,input,output,targetContainer:2,targetCodec:1,crf:23,in bestEffortRequest,ref diagnostic,ref bestEffortProof);
            if(defect is "implicit-url" or "implicit-mett")
            {
                // 盒长度 size=0 破坏了内部 ISOBMFF 盒边界导致解封装失败，BestEffort 同样应诚实报错。
                Assert.NotEqual(NativeResult.Ok,bestEffortResult);Assert.Equal(0U,bestEffortProof.ProofKind);Assert.Equal(0U,bestEffortProof.ProofFlags);
                Assert.False(File.Exists(output));
            }
            else
            {
                Assert.Equal(NativeResult.Ok,bestEffortResult);Assert.Equal(0U,bestEffortProof.ProofKind);Assert.Equal(0U,bestEffortProof.ProofFlags);
                Assert.True(File.Exists(output) && new FileInfo(output).Length > 0);
            }
        }
        Assert.Equal(b,File.ReadAllBytes(input));Assert.Equal(sourceHash,Hash(File.ReadAllBytes(original)));
    }
    private static string Hash(byte[] b)=>Convert.ToHexString(SHA256.HashData(b));
    private static unsafe string ProofHash(NativeVideoPreservationResultV2 proof,bool source){byte* b=source?proof.SourceFileSha256:proof.OutputFileSha256;return Convert.ToHexString(new ReadOnlySpan<byte>(b,32));}
    private sealed record Box(int Body,int End,string Kind);
    private static Box One(IReadOnlyList<Box> rows,string kind)=>Assert.Single(rows,x=>x.Kind==kind);
    private static List<Box> Children(byte[] b,int at,int end)
    {
        var rows=new List<Box>();while(at<end){int n=checked((int)BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(at))),header=8;if(n==1){n=checked((int)BinaryPrimitives.ReadUInt64BigEndian(b.AsSpan(at+8)));header=16;}Assert.InRange(n,header,end-at);rows.Add(new(at+header,at+n,System.Text.Encoding.ASCII.GetString(b,at+4,4)));at+=n;}Assert.Equal(end,at);return rows;
    }
}
