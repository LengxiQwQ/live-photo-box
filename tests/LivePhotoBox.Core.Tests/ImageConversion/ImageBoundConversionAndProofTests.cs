using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Inspection;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Media.Workspace;
using LivePhotoBox.Media;
using LivePhotoBox.Protocols.Cleaning;
using LivePhotoBox.Services;
using Xunit;

namespace LivePhotoBox.Core.Tests.Media;

// ==================== Merged from Media/P9R8BoundImageConversionTests.cs ====================

public sealed class P9R8BoundImageConversionTests
{
    [Fact]
    public void AdditiveImageConversionLayoutsAreExactAndOldProofLayoutsStaySeparate()
    {
        Assert.Equal(96,Marshal.SizeOf<NativeImageConversionRequestV2>());
        Assert.Equal(24,Marshal.OffsetOf<NativeImageConversionRequestV2>(nameof(NativeImageConversionRequestV2.ExpectedIdentity)).ToInt32());
        Assert.Equal(56,Marshal.OffsetOf<NativeImageConversionRequestV2>(nameof(NativeImageConversionRequestV2.SourceSha256)).ToInt32());
        Assert.Equal(240,Marshal.SizeOf<NativeImageConversionProofV1>());
        Assert.Equal(144,Marshal.OffsetOf<NativeImageConversionProofV1>(nameof(NativeImageConversionProofV1.SourceLength)).ToInt32());
        Assert.Equal(208,Marshal.OffsetOf<NativeImageConversionProofV1>(nameof(NativeImageConversionProofV1.OutputIdentity)).ToInt32());
        Assert.Equal(80,Marshal.SizeOf<NativeHdrMetadataProofV2>());
    }
    [Theory]
    [InlineData("oppo.jpg")]
    [InlineData("vivo双文件.jpg")]
    [InlineData("苹果-双文件.JPG")]
    [Trait("Category","RealSamples")]
    public async Task RealOrdinaryJpegCarriesWholeExifXmpAndIccWithBoundReencodeProof(string name)
    {
        string original=TestSampleResolver.ResolveSample(name);
        string? companion=name=="vivo双文件.jpg"?Path.ChangeExtension(original,"mp4"):name=="苹果-双文件.JPG"?Path.ChangeExtension(original,"MOV"):null;
        var sourceHash=Hash(File.ReadAllBytes(original));using var workspace=new MediaWorkspace();
        var bundle=await new NeutralMediaService().CreateNeutralBundleAsync(original,companion,workspace);
        var primary=bundle.PrimaryImage;using var folder=new P9TargetTestInputs.Folder(nameof(RealOrdinaryJpegCarriesWholeExifXmpAndIccWithBoundReencodeProof)+name);
        string output=Path.Combine(folder.Path,"converted.heic");var proof=Invoke(primary.Path,output);
        Assert.Equal(1U,proof.ProofKind);Assert.Equal(1U,proof.ProofFlags);Assert.Equal(3U,proof.Operation);
        Assert.Equal(1U,proof.SourceOrientation);Assert.Equal(1U,proof.OutputOrientation);Assert.Equal(1U,proof.OrientationStatus);
        Assert.Equal((ulong)new FileInfo(primary.Path).Length,proof.SourceLength);Assert.Equal((ulong)new FileInfo(output).Length,proof.OutputLength);
        Assert.Equal(Hash(File.ReadAllBytes(primary.Path)),ProofHash(proof,0));Assert.Equal(Hash(File.ReadAllBytes(output)),ProofHash(proof,1));
        Assert.Equal(ProofHash(proof,2),ProofHash(proof,3));Assert.NotEqual(new string('0',64),ProofHash(proof,2));
        var identity=WindowsFileIdentity.Capture(output);Assert.Equal(identity.FileIndex,proof.OutputIdentity.FileIndex);Assert.Equal(identity.VolumeSerialNumber,proof.OutputIdentity.VolumeSerial);
        Assert.Equal(1U,proof.OutputIdentity.LinkCount);Assert.Equal(proof.OutputLength,proof.OutputIdentity.FileSize);
        Assert.Equal(output,Assert.Single(Directory.GetFiles(folder.Path)));Assert.Equal(sourceHash,Hash(File.ReadAllBytes(original)));
        P9R8BoundImageFailureTests.Snapshot(name,primary.Path,output,proof);
    }
    private static unsafe NativeImageConversionProofV1 Invoke(string input,string output)
    {
        var identity=WindowsFileIdentity.Capture(input);
        var request=new NativeImageConversionRequestV2{StructSize=96,ApiVersion=2,SourceContainer=1,TargetContainer=2,Quality=95,OrientationPolicy=1,
            ExpectedIdentity=new NativeFileIdentity{VolumeSerial=identity.VolumeSerialNumber,FileIndex=identity.FileIndex,FileSize=(ulong)new FileInfo(input).Length,LinkCount=identity.LinkCount}};
        var hash=SHA256.HashData(File.ReadAllBytes(input));for(int i=0;i<32;i++)request.SourceSha256[i]=hash[i];
        using var context=NativeContext.Create();var proof=new NativeImageConversionProofV1{StructSize=240,ApiVersion=1};
        var result=NativeMethods.ConvertImageV2(context.Handle,input,output,in request,ref proof);context.ThrowIfFailed(result);return proof;
    }
    private static string Hash(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes));
    private static unsafe string ProofHash(NativeImageConversionProofV1 proof,int index)
    {
        byte* p=index switch{0=>proof.SourceSha256,1=>proof.OutputSha256,2=>proof.MappedSourceMetadataSha256,3=>proof.OutputMetadataSha256,_=>throw new ArgumentOutOfRangeException(nameof(index))};
        return Convert.ToHexString(new ReadOnlySpan<byte>(p,32));
    }
}

// ==================== Merged from Media/P9R8BoundImageFailureTests.cs ====================

public sealed class P9R8BoundImageFailureTests
{
    [Theory]
    [InlineData("request-size")][InlineData("request-version")][InlineData("quality")]
    [InlineData("policy")][InlineData("reserved0")][InlineData("reserved1")]
    [InlineData("identity")][InlineData("hash")][InlineData("source-container")][InlineData("target-container")]
    [InlineData("proof-version")][InlineData("proof-small")][InlineData("proof-large")]
    [InlineData("alias")][InlineData("existing")][InlineData("replacement")][InlineData("cancel")]
    [InlineData("apple-binding")][InlineData("other-subject")][InlineData("anonymous-subject")]
    [InlineData("nested-subject")][InlineData("nested-rdf")][InlineData("duplicate-rdf")]
    [InlineData("thumbnail-direction")]
    [InlineData("hdr")][InlineData("compound")]
    [InlineData("subject-location")][InlineData("crop-recipe")]
    [Trait("Category","RealSamplesAndDerived")]
    public async Task ActualImageApiRejectsUnboundOrAmbiguousInputsWithoutProofOrOutput(string defect)
    {
        using var workspace=new MediaWorkspace();
        string name=defect=="thumbnail-direction"?"vivo双文件.jpg":defect=="hdr"?"一加.jpg":defect=="compound"?"荣耀.jpg":"oppo.jpg";
        string original=Cached(name),originalHash=Hash(File.ReadAllBytes(original));
        var bundle=await new NeutralMediaService().CreateNeutralBundleAsync(original,defect=="thumbnail-direction"?Cached("vivo双文件.mp4"):null,workspace);
        using var folder=new P9TargetTestInputs.Folder(nameof(ActualImageApiRejectsUnboundOrAmbiguousInputsWithoutProofOrOutput)+defect);
        string input=Path.Combine(folder.Path,"source.jpg"),output=Path.Combine(folder.Path,"output.heic");
        byte[] source=File.ReadAllBytes(defect=="apple-binding"?Cached("苹果-双文件.JPG"):bundle.PrimaryImage.Path);
        if(defect.EndsWith("subject",StringComparison.Ordinal)||defect.EndsWith("rdf",StringComparison.Ordinal)||defect=="crop-recipe") {
            source=SetOrientation(source,6);
            const string body=" xmlns:t='http://ns.adobe.com/tiff/1.0/' t:Orientation='6'";
            string description=defect switch {
                "other-subject"=>"<r:Description r:about='urn:other'"+body+"/>",
                "anonymous-subject"=>"<r:Description"+body+"/>",
                "nested-subject"=>"<r:Description r:about=''><o:Nested xmlns:o='urn:ordinary'><r:Description r:about=''"+body+"/></o:Nested></r:Description>",
                "nested-rdf"=>"<r:Description r:about=''><o:Nested xmlns:o='urn:ordinary'><r:RDF><r:Description r:about=''"+body+"/></r:RDF></o:Nested></r:Description>",
                "duplicate-rdf"=>"<r:Description r:about=''"+body+"/>",
                "crop-recipe"=>"<r:Description r:about='' xmlns:c='http://ns.adobe.com/camera-raw-settings/1.0/' c:CropTop='0.1'/>",
                _=>throw new ArgumentException(defect)};
            string xml="<x:xmpmeta xmlns:x='adobe:ns:meta/'><r:RDF xmlns:r='http://www.w3.org/1999/02/22-rdf-syntax-ns#'>"+description+"</r:RDF>"+
                (defect=="duplicate-rdf"?"<r:RDF xmlns:r='http://www.w3.org/1999/02/22-rdf-syntax-ns#'><r:Description r:about=''/></r:RDF>":"")+"</x:xmpmeta>";
            source=ReplaceXmp(source,xml);
        }
        if(defect=="thumbnail-direction")source=WithThumbnailOrientation(source,6);
        if(defect=="subject-location")source=WithSubjectLocation(SetOrientation(source,6));
        File.WriteAllBytes(input,source);var request=Request(input);
        if(defect=="request-size")request.StructSize--;
        if(defect=="request-version")request.ApiVersion=1;
        if(defect=="quality")request.Quality=0;
        if(defect=="policy")request.OrientationPolicy=0;
        if(defect=="reserved0")request.Reserved0=1;
        if(defect=="reserved1")request.Reserved1=1;
        if(defect=="identity")request.ExpectedIdentity.FileIndex^=1;
        if(defect=="hash")CorruptHash(ref request);
        if(defect=="source-container")request.SourceContainer=2;
        if(defect=="target-container")request.TargetContainer=0;
        if(defect=="alias")output=input;
        byte[] collision=Encoding.ASCII.GetBytes("existing destination must remain unchanged");
        if(defect=="existing")File.WriteAllBytes(output,collision);
        if(defect=="replacement") {
            string replacement=Path.Combine(folder.Path,"replacement.jpg");File.WriteAllBytes(replacement,source);
            File.Move(input,Path.Combine(folder.Path,"old-object.jpg"));File.Move(replacement,input);
        }
        using var cancel=new CancellationTokenSource();using var context=NativeContext.Create(cancel.Token);
        if(defect=="cancel")cancel.Cancel();
        var proof=new NativeImageConversionProofV1{StructSize=defect=="proof-small"?239U:defect=="proof-large"?241U:240U,
            ApiVersion=defect=="proof-version"?2U:1U,ProofKind=1,ProofFlags=1,MetadataStatus=1,Operation=3};
        var result=NativeMethods.ConvertImageV2(context.Handle,input,output,in request,ref proof);
        Assert.NotEqual(NativeResult.Ok,result);Assert.Equal(0U,proof.ProofKind);Assert.Equal(0U,proof.ProofFlags);Assert.Equal(0U,proof.MetadataStatus);
        Assert.Equal(0UL,proof.SourceLength);Assert.Equal(0UL,proof.OutputLength);Assert.Equal(0U,proof.OrientationStatus);
        if(defect=="identity"||defect=="hash"||defect=="replacement")Assert.Equal(NativeResult.SourceChanged,result);
        if(defect=="cancel")Assert.Equal(NativeResult.Cancelled,result);
        if(defect=="existing")Assert.Equal(collision,File.ReadAllBytes(output));
        else if(defect!="alias")Assert.False(File.Exists(output));
        Assert.Equal(source,File.ReadAllBytes(input));Assert.Equal(originalHash,Hash(File.ReadAllBytes(original)));
        Assert.Equal(defect is "existing" or "replacement"?2:1,Directory.GetFiles(folder.Path).Length);
    }

    [Theory]
    [InlineData(2)][InlineData(3)][InlineData(4)][InlineData(5)][InlineData(6)][InlineData(7)][InlineData(8)]
    [Trait("Category","DerivedRealSamples")]
    public async Task ActualImageApiPhysicallyNormalizesEveryKnownExifDirection(int orientation)
    {
        using var workspace=new MediaWorkspace();var bundle=await new NeutralMediaService().CreateNeutralBundleAsync(Cached("oppo.jpg"),null,workspace);
        using var folder=new P9TargetTestInputs.Folder(nameof(ActualImageApiPhysicallyNormalizesEveryKnownExifDirection)+orientation);
        string input=Path.Combine(folder.Path,"source.jpg"),output=Path.Combine(folder.Path,"output.heic");
        byte[] source=SetOrientation(File.ReadAllBytes(bundle.PrimaryImage.Path),checked((ushort)orientation));File.WriteAllBytes(input,source);
        var request=Request(input);using var context=NativeContext.Create();var proof=new NativeImageConversionProofV1{StructSize=240,ApiVersion=1};
        var result=NativeMethods.ConvertImageV2(context.Handle,input,output,in request,ref proof);context.ThrowIfFailed(result);
        Assert.Equal(1U,proof.ProofKind);Assert.Equal((uint)orientation,proof.SourceOrientation);Assert.Equal(1U,proof.OutputOrientation);Assert.Equal(3U,proof.Operation);
        Assert.Equal(orientation>=5?proof.SourceHeight:proof.SourceWidth,proof.OutputWidth);Assert.Equal(orientation>=5?proof.SourceWidth:proof.SourceHeight,proof.OutputHeight);
        var actual=await NativeMediaService.DecodeHeicPrimaryAsync(output);
        // The final-orientation ABI accounts for the HEIF item graph and Exif.
        // The older preservation TIFF projection is not that geometry contract.
        var direction=await NativeMediaService.ObserveImageOrientationAsync(output,ImageContainer.Heic);
        Assert.Equal(NativeImageOrientationStatus.Verified,direction.Status);
        Assert.Equal(0,direction.ClockwiseRotationDegrees);Assert.Equal(NativeImageOrientationReflection.None,direction.Reflection);
        Assert.Equal(NativeImageOrientationEvidence.Verified,direction.RotationEvidence);
        Assert.Equal(NativeImageOrientationEvidence.Verified,direction.ReflectionEvidence);
        Assert.Equal(proof.OutputWidth,actual.Width);Assert.Equal(proof.OutputHeight,actual.Height);
        Assert.Equal(source,File.ReadAllBytes(input));Snapshot("orientation-"+orientation,input,output,proof);
    }

    internal static string Cached(string name)=>TestSampleResolver.ResolveSample(name);
    internal static unsafe NativeImageConversionRequestV2 Request(string input)
    {
        var id=WindowsFileIdentity.Capture(input);var request=new NativeImageConversionRequestV2{StructSize=96,ApiVersion=2,SourceContainer=1,TargetContainer=2,
            Quality=95,OrientationPolicy=1,ExpectedIdentity=new NativeFileIdentity{VolumeSerial=id.VolumeSerialNumber,FileIndex=id.FileIndex,FileSize=(ulong)new FileInfo(input).Length,LinkCount=id.LinkCount}};
        var hash=SHA256.HashData(File.ReadAllBytes(input));for(int i=0;i<32;i++)request.SourceSha256[i]=hash[i];return request;
    }
    private static unsafe void CorruptHash(ref NativeImageConversionRequestV2 request){fixed(byte* hash=request.SourceSha256)hash[0]^=1;}
    private static string Hash(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes));
    private sealed record Segment(int Payload,int End);
    private static Segment SegmentOf(byte[] b,byte tag,byte[] prefix)
    {
        var rows=new List<Segment>();for(int at=2;at<b.Length;) {
            Assert.Equal(255,b[at++]);byte marker=b[at++];if(marker==0xda)break;
            int length=BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(at));Assert.InRange(length,2,b.Length-at);
            if(marker==tag&&b.AsSpan(at+2,length-2).StartsWith(prefix))rows.Add(new(at+2,at+length));at+=length;
        }
        return Assert.Single(rows);
    }
    private static byte[] ReplaceSegment(byte[] b,Segment s,byte[] data)
    {
        Assert.InRange(data.Length,0,65533);var result=b[..s.Payload].Concat(data).Concat(b[s.End..]).ToArray();
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(s.Payload-2),checked((ushort)(data.Length+2)));return result;
    }
    private static byte[] ReplaceXmp(byte[] b,string xml)
    {
        var head=Encoding.ASCII.GetBytes("http://ns.adobe.com/xap/1.0/\0");var s=SegmentOf(b,0xe1,head);
        return ReplaceSegment(b,s,head.Concat(Encoding.UTF8.GetBytes(xml)).ToArray());
    }
    private static ushort U16(byte[] b,int at,bool little)=>little?BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(at)):BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(at));
    private static uint U32(byte[] b,int at,bool little)=>little?BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(at)):BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(at));
    private static void W16(byte[] b,int at,ushort n,bool little){if(little)BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(at),n);else BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(at),n);}
    private static void W32(byte[] b,int at,uint n,bool little){if(little)BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(at),n);else BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(at),n);}
    private static byte[] SetOrientation(byte[] input,ushort orientation)
    {
        var b=(byte[])input.Clone();var s=SegmentOf(b,0xe1,"Exif\0\0"u8.ToArray());int tiff=s.Payload+6;bool little=b[tiff]==(byte)'I';int root=tiff+checked((int)U32(b,tiff+4,little)),n=U16(b,root,little);int found=0;
        for(int i=0;i<n;i++){int at=root+2+i*12;if(U16(b,at,little)==0x112){Assert.Equal(3,U16(b,at+2,little));Assert.Equal(1U,U32(b,at+4,little));W16(b,at+8,orientation,little);found++;}}
        Assert.Equal(1,found);return b;
    }
    private static byte[] WithThumbnailOrientation(byte[] b,ushort orientation)
    {
        var s=SegmentOf(b,0xe1,"Exif\0\0"u8.ToArray());byte[] exif=b[s.Payload..s.End];int tiff=6;bool little=exif[tiff]==(byte)'I';int root=tiff+checked((int)U32(exif,tiff+4,little)),count=U16(exif,root,little),next=root+2+count*12;
        int thumb=tiff+checked((int)U32(exif,next,little));Assert.True(thumb>tiff);int n=U16(exif,thumb,little);
        for(int i=0;i<n;i++){int at=thumb+2+i*12;if(U16(exif,at,little)==0x112){W16(exif,at+8,orientation,little);return ReplaceSegment(b,s,exif);}}
        int appended=exif.Length;Array.Resize(ref exif,appended+2+(n+1)*12+4);W32(exif,next,checked((uint)(appended-tiff)),little);W16(exif,appended,checked((ushort)(n+1)),little);
        b.AsSpan(s.Payload+thumb+2,n*12).CopyTo(exif.AsSpan(appended+2));int field=appended+2+n*12;
        W16(exif,field,0x112,little);W16(exif,field+2,3,little);W32(exif,field+4,1,little);W16(exif,field+8,orientation,little);
        return ReplaceSegment(b,s,exif);
    }
    private static byte[] WithSubjectLocation(byte[] b)
    {
        var s=SegmentOf(b,0xe1,"Exif\0\0"u8.ToArray());byte[] exif=b[s.Payload..s.End];int tiff=6;bool little=exif[tiff]==(byte)'I';
        int root=tiff+checked((int)U32(exif,tiff+4,little)),count=U16(exif,root,little),pointer=0;
        for(int i=0;i<count;i++){int at=root+2+i*12;if(U16(exif,at,little)==0x8769)pointer=at+8;}Assert.True(pointer>0);
        int old=tiff+checked((int)U32(exif,pointer,little)),n=U16(exif,old,little),appended=exif.Length;
        Assert.DoesNotContain(Enumerable.Range(0,n),i=>U16(exif,old+2+i*12,little)==0xa214);
        Array.Resize(ref exif,appended+2+(n+1)*12+4);W32(exif,pointer,checked((uint)(appended-tiff)),little);W16(exif,appended,checked((ushort)(n+1)),little);
        b.AsSpan(s.Payload+old+2,n*12).CopyTo(exif.AsSpan(appended+2));int field=appended+2+n*12;
        W16(exif,field,0xa214,little);W16(exif,field+2,3,little);W32(exif,field+4,2,little);W16(exif,field+8,10,little);W16(exif,field+10,20,little);
        return ReplaceSegment(b,s,exif);
    }
    internal static unsafe void Snapshot(string name,string input,string output,NativeImageConversionProofV1 proof)
    {
        if(Environment.GetEnvironmentVariable("LIVEPHOTOBOX_P9_IMAGE_V2_SNAPSHOTS") is not { Length: > 0 } root)return;
        string folder=Path.Combine(root,name);Assert.False(Directory.Exists(folder));Directory.CreateDirectory(folder);
        File.Copy(input,Path.Combine(folder,"source.jpg"));File.Copy(output,Path.Combine(folder,"output.heic"));
        File.WriteAllBytes(Path.Combine(folder,"proof.bin"),MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref proof,1)).ToArray());
        var native=Assert.Single(System.Diagnostics.Process.GetCurrentProcess().Modules.Cast<System.Diagnostics.ProcessModule>(),m=>m.ModuleName=="LivePhotoBox.Native.dll");
        File.WriteAllText(Path.Combine(folder,"identity.json"),System.Text.Json.JsonSerializer.Serialize(new{SourceSha256=Hash(File.ReadAllBytes(input)),OutputSha256=Hash(File.ReadAllBytes(output)),NativePath=native.FileName,NativeSha256=Hash(File.ReadAllBytes(native.FileName))}));
    }
}

// ==================== Merged from Media/P9R8BoundImageProofTests.cs ====================

public sealed class P9R8BoundImageProofTests
{
    [Fact]
    public unsafe void InvalidProofCapacitiesNeverWriteOutsideTheirDeclaredKnownRegion()
    {
        using var context=NativeContext.Create();var request=new NativeImageConversionRequestV2{StructSize=96,ApiVersion=2,SourceContainer=1,TargetContainer=2,Quality=95,OrientationPolicy=1};
        foreach(uint capacity in new uint[]{0,4,8,16,239,241,uint.MaxValue}) {
            byte* storage=stackalloc byte[256];new Span<byte>(storage,256).Fill(0xa5);
            var proof=(NativeImageConversionProofV1*)storage;proof->StructSize=capacity;proof->ApiVersion=1;
            byte[] before=new ReadOnlySpan<byte>(storage,256).ToArray();
            var result=NativeMethods.ConvertImageV2(context.Handle,"unused.jpg","unused.heic",in request,ref *proof);
            Assert.Equal(NativeResult.InvalidArgument,result);int limit=(int)Math.Min(capacity,240U);
            for(int i=0;i<256;i++) {
                byte expected=i<limit&&i>=8?(byte)0:before[i];
                Assert.Equal(expected,storage[i]);
            }
        }
    }

    [Fact]
    [Trait("Category","RealSamplesAndDerived")]
    public async Task MalformedOrUnboundNativeProofCannotBecomeCorePreservationSuccess()
    {
        using var workspace=new MediaWorkspace();var bundle=await new NeutralMediaService().CreateNeutralBundleAsync(P9R8BoundImageFailureTests.Cached("oppo.jpg"),null,workspace);
        using var folder=new P9TargetTestInputs.Folder(nameof(MalformedOrUnboundNativeProofCannotBecomeCorePreservationSuccess));
        string output=Path.Combine(folder.Path,"output.heic"),input=bundle.PrimaryImage.Path;
        using var context=NativeContext.Create();var request=P9R8BoundImageFailureTests.Request(input);var proof=new NativeImageConversionProofV1{StructSize=240,ApiVersion=1};
        var result=NativeMethods.ConvertImageV2(context.Handle,input,output,in request,ref proof);context.ThrowIfFailed(result);
        var actual=NativeMediaService.CaptureRegisteredOutputEvidence(context,output,MediaArtifactKind.PrimaryImage);
        string sourceHash=Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(input)));ulong sourceLength=(ulong)new FileInfo(input).Length;
        var accepted=NativeBoundImageConverter.ValidateProof(proof,sourceHash,sourceLength,actual);Assert.Equal(1U,accepted.OutputOrientation);
        foreach(string defect in new[]{"size","version","kind","flags","operation","reserved","source-orientation","output-orientation","orientation-status",
            "source-width","output-width","count","metadata-status","icc-status","source-length","output-length","source-hash","output-hash","metadata-hash","empty-hash","volume","file-id","identity-size","links"}) {
            var changed=Mutate(proof,defect);
            Assert.Throws<InvalidDataException>(()=>NativeBoundImageConverter.ValidateProof(changed,sourceHash,sourceLength,actual));
        }
        Assert.Throws<InvalidDataException>(()=>NativeBoundImageConverter.ValidateProof(proof,new string('0',64),sourceLength,actual));
        Assert.Throws<InvalidDataException>(()=>NativeBoundImageConverter.ValidateProof(proof,sourceHash,sourceLength+1,actual));
        Assert.Equal(sourceHash,Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(input))));
    }

    [Fact]
    [Trait("Category","RealWindowsFilesystem")]
    public async Task BoundWrapperPinsActualOutputAndItsNamespaceUntilHandoffFinishes()
    {
        using var workspace=new MediaWorkspace();var bundle=await new NeutralMediaService().CreateNeutralBundleAsync(P9R8BoundImageFailureTests.Cached("oppo.jpg"),null,workspace);
        using var folder=new P9TargetTestInputs.Folder(nameof(BoundWrapperPinsActualOutputAndItsNamespaceUntilHandoffFinishes));
        string output=Path.Combine(folder.Path,"output.heic");
        using var attempt=await NativeBoundImageConverter.ConvertAsync(bundle.PrimaryImage,output,95,CancellationToken.None);
        Assert.NotNull(attempt.Proof);Assert.NotNull(attempt.Attempt.OutputEvidence);Assert.Null(attempt.Attempt.OutputEvidenceFailure);
        Assert.Throws<IOException>(()=>{using var writer=new FileStream(output,FileMode.Open,FileAccess.Write,FileShare.ReadWrite|FileShare.Delete);});
        Assert.Throws<IOException>(()=>File.Delete(output));Assert.Throws<IOException>(()=>File.Move(output,output+".moved"));
        Assert.Throws<IOException>(()=>Directory.Move(folder.Path,folder.Path+"-moved"));
        attempt.Dispose();attempt.Dispose();
        using(var writer=new FileStream(output,FileMode.Open,FileAccess.Write,FileShare.Read))Assert.True(writer.CanWrite);
        Assert.Equal(attempt.Attempt.OutputEvidence!.Sha256,Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(output))));
    }

    private static unsafe NativeImageConversionProofV1 Mutate(NativeImageConversionProofV1 proof,string defect)
    {
        switch(defect) {
        case "size":proof.StructSize--;break;case "version":proof.ApiVersion++;break;case "kind":proof.ProofKind=0;break;case "flags":proof.ProofFlags=3;break;
        case "operation":proof.Operation=1;break;case "reserved":proof.Reserved=1;break;case "source-orientation":proof.SourceOrientation=0;break;
        case "output-orientation":proof.OutputOrientation=6;break;case "orientation-status":proof.OrientationStatus=0;break;case "source-width":proof.SourceWidth=0;break;
        case "output-width":proof.OutputWidth++;break;case "count":proof.MetadataCount=5;break;case "metadata-status":proof.MetadataStatus=0;break;case "icc-status":proof.IccStatus=0;break;
        case "source-length":proof.SourceLength++;break;case "output-length":proof.OutputLength++;break;case "source-hash":proof.SourceSha256[0]^=1;break;
        case "output-hash":proof.OutputSha256[0]^=1;break;case "metadata-hash":proof.OutputMetadataSha256[0]^=1;break;
        case "empty-hash":for(int i=0;i<32;i++){proof.MappedSourceMetadataSha256[i]=0;proof.OutputMetadataSha256[i]=0;}break;
        case "volume":proof.OutputIdentity.VolumeSerial^=1;break;case "file-id":proof.OutputIdentity.FileIndex^=1;break;case "identity-size":proof.OutputIdentity.FileSize++;break;
        case "links":proof.OutputIdentity.LinkCount=2;break;default:throw new ArgumentException(defect);
        }
        return proof;
    }
}

// ==================== Merged from Media/P9R8ImageMetadataProofTests.cs ====================

public sealed class P9R8ImageMetadataProofTests
{
    [Theory]
    [InlineData(0U)]
    [InlineData(1U)]
    [InlineData(2U)]
    [InlineData(3U)]
    public void UnknownVersionOrStaleTokenCannotIssueMetadataProof(uint version)
    {
        Assert.Equal(80,Marshal.SizeOf<NativeHdrMetadataProofV2>());
        Assert.Equal(16,(int)Marshal.OffsetOf<NativeHdrMetadataProofV2>(nameof(NativeHdrMetadataProofV2.SourceFileSha256)));
        using var context=NativeContext.Create();
        var proof=new NativeHdrMetadataProofV2{StructSize=80,ApiVersion=version,ProofKind=2,ProofFlags=1};
        var result=NativeMethods.GetHdrMetadataProofV2(context.Handle,1234,ref proof);
        Assert.NotEqual(NativeResult.Ok,result);
        Assert.Equal(0U,proof.ProofKind);Assert.Equal(0U,proof.ProofFlags);
    }

    [Fact]
    [Trait("Category","RealSamples")]
    public async Task OrdinaryXmpProofBindsOwnedStageAndCannotBeUsedByAnotherContext()
    {
        string source=TestSampleResolver.ResolveSample("苹果双文件.HEIC");
        string video=Path.ChangeExtension(source,".MOV");
        string hash(string path)
        {
            using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        Assert.True(File.Exists(source));Assert.True(File.Exists(video));
        string before=hash(source);
        using var workspace=new MediaWorkspace();
        var bundle=await new NeutralMediaService().CreateNeutralBundleAsync(source,video,workspace);
        var binding=Assert.IsType<ImageHdrGainMapSourceBinding>(bundle.HdrGainMapBinding);
        using var folder=new P9TargetTestInputs.Folder(nameof(OrdinaryXmpProofBindsOwnedStageAndCannotBeUsedByAnotherContext));
        string output=Path.Combine(folder.Path,"not-published.jpg");
        using(var transaction=await NativeMediaService.StageHeicGainMapToJpegUltraHdrAsync(bundle.PrimaryImage.Path,output,
            binding,bundle.PrimaryImage.ByteLength,92,HdrOutputPolicy.PreserveHdr,CancellationToken.None))
        {
            transaction.Inspect();
            var proof=transaction.GetOrdinaryXmpProof();
            Assert.True(proof.HasValue);
            Assert.Equal(hash(bundle.PrimaryImage.Path),proof.Value.SourceSha256);
            Assert.Equal(hash(transaction.StagingPath),proof.Value.OutputSha256);
            using var other=NativeContext.Create();
            var foreign=new NativeHdrMetadataProofV2{StructSize=80,ApiVersion=2,ProofKind=2,ProofFlags=1};
            Assert.NotEqual(NativeResult.Ok,NativeMethods.GetHdrMetadataProofV2(other.Handle,transaction.Result.TransactionToken,ref foreign));
            Assert.Equal(0U,foreign.ProofKind);Assert.Equal(0U,foreign.ProofFlags);
            Assert.False(File.Exists(output));
        }
        Assert.Empty(Directory.GetFiles(folder.Path));
        Assert.Equal(before,hash(source));
    }
}

// ==================== Merged from Media/P9R8SharedPrimaryBindingTests.cs ====================

public sealed class P9R8SharedPrimaryBindingTests
{
    [Theory]
    [Trait("Category", "RealSamples")]
    [InlineData("vivo.jpg", false, false)]
    [InlineData("vivo.jpg", true, false)]
    [InlineData("vivo.jpg", false, true)]
    [InlineData("vivo.jpg", true, true)]
    [InlineData("一加.jpg", false, false)]
    [InlineData("一加.jpg", true, false)]
    [InlineData("一加.jpg", false, true)]
    [InlineData("一加.jpg", true, true)]
    public async Task EmbeddedHeicGainMapUsesObservedRelationship(string filename, bool honor, bool explicitHevc)
    {
        string source = Cached(filename), before = Hash(source);
        using var folder = new P9TargetTestInputs.Folder(nameof(EmbeddedHeicGainMapUsesObservedRelationship) + filename + honor + explicitHevc);
        using var workspace = new MediaWorkspace();
        var profile = OutputProfile.Create(TargetProtocol.HuaweiMovingPhoto,
            explicitHevc ? OutputMediaFormat.HeicMp4Hevc : OutputMediaFormat.HeicMp4);
        var bundle = await new NeutralMediaService().CreateNeutralBundleAsync(source, null, workspace,
            profile.MediaRequirement, PreservationPolicy.BestEffort);
        var gainMap = Assert.Single(bundle.Manifest, row => row.Semantic == "GainMap");
        Assert.Equal(NeutralAuxiliaryRepresentation.Embedded, gainMap.SemanticRepresentation);
        Assert.StartsWith("urn:", gainMap.Relationship);
        byte[] primary = File.ReadAllBytes(bundle.PrimaryImage.Path);
        string output = Path.Combine(folder.Path, "target.heic");
        await StructuredTargetWriterService.WriteAsync(bundle, profile, output, workspace.RootDirectory, false,
            CancellationToken.None, honor ? HuaweiTargetVariant.HonorV2 : HuaweiTargetVariant.HuaweiV6);
        byte[] actual = File.ReadAllBytes(output);
        Assert.True(actual.Length > primary.Length);
        Assert.Equal(primary, actual[..primary.Length]);
        var expected = new TargetValidationExpectations(6, (uint)profile.Format, (uint)bundle.MotionVideo!.VideoCodec,
            bundle.Semantics.Timing.CoverTimestampUs)
        {
            UseV2 = true, TargetVersion = honor ? 2u : 1u,
            Auxiliaries = [new TargetAuxiliaryExpectation(1, (uint)gainMap.ImageContainer, (ulong)gainMap.ByteLength, gainMap.Sha256)]
        };
        using var reader = File.OpenRead(output);
        NativeTargetValidator.RequirePass(NativeTargetValidator.Observe(reader, expected, CancellationToken.None), expected);
        Assert.Equal(before, Hash(source));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task ConsistentlyForgedHeicRelationshipStillCannotAuthorizeMutation()
    {
        string source = Cached("vivo.jpg"), before = Hash(source);
        using var folder = new P9TargetTestInputs.Folder(nameof(ConsistentlyForgedHeicRelationshipStillCannotAuthorizeMutation));
        using var workspace = new MediaWorkspace();
        var profile = OutputProfile.Create(TargetProtocol.HuaweiMovingPhoto, OutputMediaFormat.HeicMp4Hevc);
        var bundle = await new NeutralMediaService().CreateNeutralBundleAsync(source, null, workspace,
            profile.MediaRequirement, PreservationPolicy.BestEffort);
        Assert.NotNull(bundle.Semantics.GainMap);
        const string forged = "urn:forged:gainmap";
        bundle = bundle with
        {
            Semantics = bundle.Semantics with { GainMap = bundle.Semantics.GainMap with { Relationship = forged } },
            AuxiliaryMedia = bundle.AuxiliaryMedia.Select(row => row.Semantic == "GainMap" ? row with { Relationship = forged } : row).ToArray(),
            Manifest = bundle.Manifest.Select(row => row.Semantic == "GainMap" ? row with { Relationship = forged } : row).ToArray()
        };
        string output = Path.Combine(folder.Path, "rejected.heic");
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => StructuredTargetWriterService.WriteAsync(bundle, profile,
            output, workspace.RootDirectory, false, CancellationToken.None));
        Assert.Contains("selector does not match the observed prepared primary graph", error.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(output));
        Assert.Equal(before, Hash(source));
    }

    [Theory]
    [Trait("Category", "RealSamples")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SingletonMpfSelfSizeIsReconciledForNewTarget(bool honor)
    {
        string source = Cached("oppo.jpg"), before = Hash(source);
        using var folder = new P9TargetTestInputs.Folder(nameof(SingletonMpfSelfSizeIsReconciledForNewTarget) + honor);
        using var workspace = new MediaWorkspace();
        var profile = OutputProfile.Create(TargetProtocol.HuaweiMovingPhoto, OutputMediaFormat.JpegMp4);
        var bundle = await new NeutralMediaService().CreateNeutralBundleAsync(source, null, workspace,
            profile.MediaRequirement, PreservationPolicy.Strict);
        byte[] prepared = File.ReadAllBytes(bundle.PrimaryImage.Path);
        string preparedHash = Hash(bundle.PrimaryImage.Path);
        var (sizeField, little) = SingletonSizeField(prepared);
        byte[] expectedPrimary = (byte[])prepared.Clone();
        uint previous = little ? BinaryPrimitives.ReadUInt32LittleEndian(prepared.AsSpan(sizeField)) : BinaryPrimitives.ReadUInt32BigEndian(prepared.AsSpan(sizeField));
        Assert.NotEqual((uint)prepared.Length, previous);
        if (little) BinaryPrimitives.WriteUInt32LittleEndian(expectedPrimary.AsSpan(sizeField), (uint)prepared.Length);
        else BinaryPrimitives.WriteUInt32BigEndian(expectedPrimary.AsSpan(sizeField), (uint)prepared.Length);
        string output = Path.Combine(folder.Path, "target.jpg");
        await StructuredTargetWriterService.WriteAsync(bundle, profile, output, workspace.RootDirectory, false,
            CancellationToken.None, honor ? HuaweiTargetVariant.HonorV2 : HuaweiTargetVariant.HuaweiV6);
        var expected = new TargetValidationExpectations(6, 0, (uint)bundle.MotionVideo!.VideoCodec,
            bundle.Semantics.Timing.CoverTimestampUs) { UseV2 = true, TargetVersion = honor ? 2u : 1u };
        using var reader = File.OpenRead(output);
        NativeTargetValidator.RequirePass(NativeTargetValidator.Observe(reader, expected, CancellationToken.None), expected);
        Assert.Equal(expectedPrimary, File.ReadAllBytes(output)[..prepared.Length]);
        Assert.Equal(preparedHash, Hash(bundle.PrimaryImage.Path));
        Assert.Equal(before, Hash(source));
    }

    private static (int Field, bool Little) SingletonSizeField(byte[] image)
    {
        Assert.Equal(new byte[] { 255, 216 }, image[..2]);
        for (int p = 2; p + 4 <= image.Length;)
        {
            Assert.Equal(255, image[p++]);
            while (image[p] == 255) p++;
            byte marker = image[p++];
            Assert.NotEqual(218, marker);
            int length = BinaryPrimitives.ReadUInt16BigEndian(image.AsSpan(p));
            Assert.InRange(length, 2, image.Length - p);
            int payload = p + 2;
            if (marker == 226 && image.AsSpan(payload, Math.Min(length - 2, 4)).SequenceEqual(new byte[] { 77, 80, 70, 0 }))
            {
                int tiff = payload + 4;
                bool little = image[tiff] == 73;
                uint U32(int at) => little ? BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(at)) : BinaryPrimitives.ReadUInt32BigEndian(image.AsSpan(at));
                ushort U16(int at) => little ? BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan(at)) : BinaryPrimitives.ReadUInt16BigEndian(image.AsSpan(at));
                Assert.True(little ? image[tiff + 1] == 73 : image[tiff] == 77 && image[tiff + 1] == 77);
                Assert.Equal(42, U16(tiff + 2));
                int ifd = checked(tiff + (int)U32(tiff + 4)), count = U16(ifd);
                int field = -1; bool singleton = false;
                for (int i = 0; i < count; i++)
                {
                    int entry = ifd + 2 + i * 12;
                    if (U16(entry) == 0xb001) singleton = U32(entry + 8) == 1;
                    if (U16(entry) == 0xb002) { Assert.Equal(16u, U32(entry + 4)); field = checked(tiff + (int)U32(entry + 8) + 4); }
                }
                Assert.True(singleton && field > 0 && field + 4 <= p + length);
                return (field, little);
            }
            p += length;
        }
        throw new InvalidDataException("Required singleton MPF index was not observed in JPEG markers.");
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task NativeHeicRelationshipProofIgnoresArtifactOrderAndRejectsForgeries()
    {
        string source = Cached("vivo.jpg"), before = Hash(source);
        using var folder = new P9TargetTestInputs.Folder(nameof(NativeHeicRelationshipProofIgnoresArtifactOrderAndRejectsForgeries));
        using var workspace = new MediaWorkspace();
        var profile = OutputProfile.Create(TargetProtocol.HuaweiMovingPhoto, OutputMediaFormat.HeicMp4Hevc);
        var bundle = await new NeutralMediaService().CreateNeutralBundleAsync(source, null, workspace,
            profile.MediaRequirement, PreservationPolicy.BestEffort);
        var facts = await new SourceInspector().InspectAsync(bundle.PrimaryImage.Path);
        uint item = Assert.Single(facts.AuxiliaryItems, row => row.Semantic == "GainMap").ItemId;
        Assert.True(item > 0);
        string[] initial = Directory.GetFiles(folder.Path);
        foreach (string mode in new[] { "reversed", "relationship", "selector", "range", "hash", "detached-uri", "jpeg-uri" })
            CheckNativeHeicRequest(bundle, item, folder.Path, mode);
        Assert.Equal(initial, Directory.GetFiles(folder.Path));
        Assert.Equal(before, Hash(source));
    }

    private static unsafe void CheckNativeHeicRequest(NeutralMediaBundle bundle, uint selector, string stage, string mode)
    {
        static void Text(string value, byte* output, int size)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(value); Assert.True(bytes.Length < size);
            new Span<byte>(output, size).Clear(); bytes.CopyTo(new Span<byte>(output, size));
        }
        static NativeTargetWriterArtifactV1 Artifact(MediaArtifact artifact, uint role)
        {
            var identity = artifact.FileIdentity!;
            var result = new NativeTargetWriterArtifactV1
            {
                StructSize = (uint)sizeof(NativeTargetWriterArtifactV1), Version = 1, Role = role,
                Container = role == 0 ? (uint)artifact.ImageContainer : (uint)artifact.VideoContainer,
                VideoCodec = role == 0 ? 0 : (uint)artifact.VideoCodec,
                ExpectedIdentity = new NativeFileIdentity
                {
                    VolumeSerial = identity.VolumeSerialNumber, FileIndex = identity.FileIndex,
                    FileSize = (ulong)artifact.ByteLength, LinkCount = identity.LinkCount
                }
            };
            Convert.FromHexString(artifact.Sha256!).CopyTo(new Span<byte>(result.Sha256, 32));
            Text(artifact.Path, result.PathUtf8, 1024); return result;
        }
        using var context = NativeContext.Create(); using var operation = context.AcquireOperationLease();
        NativeTargetWriterArtifactV1* artifacts = stackalloc NativeTargetWriterArtifactV1[2];
        artifacts[0] = Artifact(bundle.MotionVideo!, 1); artifacts[1] = Artifact(bundle.PrimaryImage, 0);
        if (mode == "jpeg-uri") artifacts[1].Container = (uint)ImageContainer.Jpeg;
        var row = Assert.Single(bundle.Manifest, r => r.Semantic == "GainMap");
        var auxiliary = new NativeTargetAuxiliaryV2
        {
            StructSize = (uint)sizeof(NativeTargetAuxiliaryV2), Version = 2, Representation = 1,
            SelectorKind = 2, SelectorId = selector,
            EmbeddedOffset = (ulong)row.OwnerByteOffset!.Value, ByteLength = (ulong)row.ByteLength
        };
        Text(row.StableIdentity, auxiliary.StableIdentity, 128); Text(row.OwnerIdentity, auxiliary.OwnerIdentity, 128);
        Text(row.Semantic, auxiliary.Semantic, 32); Text(mode == "relationship" ? "urn:forged:gainmap" : row.Relationship, auxiliary.Relationship, 96);
        Convert.FromHexString(row.Sha256).CopyTo(new Span<byte>(auxiliary.Sha256, 32));
        if (mode == "selector") auxiliary.SelectorId++;
        if (mode == "range") auxiliary.EmbeddedOffset++;
        if (mode == "hash") auxiliary.Sha256[0] ^= 1;
        if (mode == "detached-uri") { auxiliary.Representation = 2; auxiliary.SelectorKind = auxiliary.SelectorId = 0; auxiliary.EmbeddedOffset = 0; }
        var request = new NativeTargetWriterRequestV2
        {
            StructSize = (uint)sizeof(NativeTargetWriterRequestV2), Version = 2,
            AuxiliaryCount = 1, Auxiliaries = (nint)(&auxiliary),
            Base = new NativeTargetWriterRequestV1
            {
                StructSize = (uint)sizeof(NativeTargetWriterRequestV1), Version = 1,
                TargetProfile = 6, TargetVersion = 1, MediaFormat = (uint)OutputMediaFormat.HeicMp4Hevc,
                ArtifactCount = 2, Artifacts = (nint)artifacts,
                CoverTimestampPresent = 1, CoverTimestampUs = bundle.Semantics.Timing.CoverTimestampUs!.Value
            }
        };
        Text(stage, request.Base.StagingDirectoryUtf8, 1024); Text("primary:0", request.PrimaryIdentity, 128);
        NativeResult result = NativeMethods.TargetWriterPrepareV2(operation.Handle, &request, out nint plan);
        if (mode == "reversed")
        {
            Assert.True(result == NativeResult.Ok, context.GetLastError()); Assert.NotEqual(0, plan);
            Assert.Equal(NativeResult.Ok, NativeMethods.TargetWriterRelease(operation.Handle, plan));
        }
        else
        {
            Assert.Equal(mode == "hash" ? NativeResult.SourceChanged : NativeResult.InvalidArgument, result);
            Assert.Equal(0, plan);
        }
    }

    private static string Cached(string filename)
    {
        string path = TestSampleResolver.ResolveSample(filename);
        Assert.True(File.Exists(path), "Required RealSample is missing: " + path);
        return path;
    }
    private static string Hash(string path) { using var stream = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(stream)); }
}
