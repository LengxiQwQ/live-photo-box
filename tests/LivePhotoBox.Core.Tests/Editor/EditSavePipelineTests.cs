using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ImageMagick;
using LivePhotoBox.Core.Tests.Media;
using LivePhotoBox.Media.Inspection;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using Xunit;

namespace LivePhotoBox.Core.Tests.Editor;

[Trait("Category", "EditSavePipeline")]
public sealed class EditSavePipelineTests
{
    [Theory]
    [InlineData(SourceProtocol.GoogleMicroVideoV1, ImageContainer.Jpeg, VideoContainer.Mp4, TargetProtocol.GoogleMicroVideoV1, OutputMediaFormat.JpegMp4)]
    [InlineData(SourceProtocol.GoogleMotionPhotoV2, ImageContainer.Jpeg, VideoContainer.Mp4, TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4)]
    [InlineData(SourceProtocol.GoogleMotionPhotoV2, ImageContainer.Heic, VideoContainer.Mov, TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4)]
    [InlineData(SourceProtocol.OppoLivePhoto, ImageContainer.Jpeg, VideoContainer.Mp4, TargetProtocol.OppoLivePhoto, OutputMediaFormat.JpegMp4)]
    [InlineData(SourceProtocol.VivoLivePhoto, ImageContainer.Jpeg, VideoContainer.Mp4, TargetProtocol.VivoLivePhoto, OutputMediaFormat.JpegMp4)]
    [InlineData(SourceProtocol.VivoLegacyDualFile, ImageContainer.Jpeg, VideoContainer.Mp4, TargetProtocol.VivoLegacyDualFile, OutputMediaFormat.JpegMp4)]
    [InlineData(SourceProtocol.SamsungMotionPhotoJpeg, ImageContainer.Jpeg, VideoContainer.Mp4, TargetProtocol.SamsungMotionPhoto, OutputMediaFormat.JpegMp4)]
    [InlineData(SourceProtocol.SamsungMotionPhotoHeic, ImageContainer.Heic, VideoContainer.Mp4, TargetProtocol.SamsungMotionPhoto, OutputMediaFormat.HeicMp4)]
    [InlineData(SourceProtocol.HuaweiMovingPhoto, ImageContainer.Jpeg, VideoContainer.Mp4, TargetProtocol.HuaweiMovingPhoto, OutputMediaFormat.JpegMp4)]
    [InlineData(SourceProtocol.HonorMovingPhoto, ImageContainer.Heic, VideoContainer.Mp4, TargetProtocol.HuaweiMovingPhoto, OutputMediaFormat.HeicMp4)]
    [InlineData(SourceProtocol.AppleLivePhoto, ImageContainer.Heic, VideoContainer.Mov, TargetProtocol.AppleLivePhoto, OutputMediaFormat.HeicMov)]
    public void ResolveOutputProfile_KeepOriginal_MapsAllKnownSourceProtocols(
        SourceProtocol sourceProtocol,
        ImageContainer img,
        VideoContainer vid,
        TargetProtocol expectedTarget,
        OutputMediaFormat expectedFormat)
    {
        OutputProfile profile = EditSavePipeline.ResolveOutputProfile(
            sourceProtocol, img, vid, requestedProtocol: null, requestedFormat: null);

        Assert.Equal(expectedTarget, profile.TargetProtocol);
        Assert.Equal(expectedFormat, profile.Format);
    }

    [Fact]
    public void ResolveOutputProfile_ExplicitTargetProtocol_RespectsValidFormatAndFallsBackSafely()
    {
        OutputProfile appleHeic = EditSavePipeline.ResolveOutputProfile(
            SourceProtocol.OppoLivePhoto,
            ImageContainer.Jpeg,
            VideoContainer.Mp4,
            TargetProtocol.AppleLivePhoto,
            OutputMediaFormat.HeicMov);
        Assert.Equal(TargetProtocol.AppleLivePhoto, appleHeic.TargetProtocol);
        Assert.Equal(OutputMediaFormat.HeicMov, appleHeic.Format);
        Assert.Equal(".heic", EditSavePipeline.GetRecommendedOutputExtension(appleHeic));

        // Incompatible format for OPPO (HeicMov is unsupported) -> safely falls back to JpegMp4.
        OutputProfile oppoFallback = EditSavePipeline.ResolveOutputProfile(
            SourceProtocol.AppleLivePhoto,
            ImageContainer.Heic,
            VideoContainer.Mov,
            TargetProtocol.OppoLivePhoto,
            OutputMediaFormat.HeicMov);
        Assert.Equal(TargetProtocol.OppoLivePhoto, oppoFallback.TargetProtocol);
        Assert.Equal(OutputMediaFormat.JpegMp4, oppoFallback.Format);
        Assert.Equal(".jpg", EditSavePipeline.GetRecommendedOutputExtension(oppoFallback));

        // Disabled Google V2 HEIC+MOV target falls back smoothly to JPEG+MP4 for both explicit and default format requests.
        OutputProfile gv2ExplicitFallback = EditSavePipeline.ResolveOutputProfile(
            SourceProtocol.GoogleMotionPhotoV2,
            ImageContainer.Heic,
            VideoContainer.Mov,
            TargetProtocol.GoogleMotionPhotoV2,
            OutputMediaFormat.HeicMov);
        Assert.Equal(TargetProtocol.GoogleMotionPhotoV2, gv2ExplicitFallback.TargetProtocol);
        Assert.Equal(OutputMediaFormat.JpegMp4, gv2ExplicitFallback.Format);
        Assert.Equal(".jpg", EditSavePipeline.GetRecommendedOutputExtension(gv2ExplicitFallback));

        OutputProfile gv2DefaultFallback = EditSavePipeline.ResolveOutputProfile(
            SourceProtocol.AppleLivePhoto,
            ImageContainer.Heic,
            VideoContainer.Mov,
            TargetProtocol.GoogleMotionPhotoV2,
            requestedFormat: null);
        Assert.Equal(TargetProtocol.GoogleMotionPhotoV2, gv2DefaultFallback.TargetProtocol);
        Assert.Equal(OutputMediaFormat.JpegMp4, gv2DefaultFallback.Format);
        Assert.Equal(".jpg", EditSavePipeline.GetRecommendedOutputExtension(gv2DefaultFallback));
    }

    [Fact]
    public async Task SaveCopyAsync_RejectsInPlaceOverwriteOfSourceOrReplacedAssets()
    {
        using var ws = new TestFixtureWorkspace();
        string srcImg = Path.Combine(ws.RootDirectory, "src.jpg");
        string srcVid = Path.Combine(ws.RootDirectory, "src.mov");
        string repCover = Path.Combine(ws.RootDirectory, "rep_cover.jpg");
        string repVid = Path.Combine(ws.RootDirectory, "rep_vid.mp4");
        byte[] sentinel = [0xFF, 0xD8, 0xFF, 0xD9];

        await File.WriteAllBytesAsync(srcImg, sentinel);
        await File.WriteAllBytesAsync(srcVid, [0x00, 0x00, 0x00, 0x18]);
        await File.WriteAllBytesAsync(repCover, sentinel);
        await File.WriteAllBytesAsync(repVid, [0x00, 0x00, 0x00, 0x18]);

        var doc = EditDocument.FromLivePhoto(
            srcImg, srcVid, LivePhotoType.DualFile, LivePhotoProtocolType.Apple, SourceProtocol.AppleLivePhoto, EditPairState.Complete);
        var draft = EditDraftState.CreateInitial(doc)
            .WithReplacedCover(repCover)
            .WithReplacedVideo(repVid);

        foreach (string forbiddenTarget in new[] { srcImg, srcVid, repCover, repVid })
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => EditSavePipeline.SaveCopyAsync(new EditSaveRequest
            {
                Document = doc,
                Draft = draft,
                OutputImagePath = forbiddenTarget,
                OverwriteExisting = true
            }, CancellationToken.None));
        }
    }

    [Fact]
    public async Task SaveCopyAsync_UnsupportedStaticPhotoWithoutVideo_ThrowsInvalidData()
    {
        using var ws = new TestFixtureWorkspace();
        string staticJpg = Path.Combine(ws.RootDirectory, "static_only.jpg");
        await File.WriteAllBytesAsync(staticJpg, P9TargetTestInputs.Image);
        var doc = EditDocument.FromPhoto(staticJpg, 64, 64, ImageContainer.Jpeg);

        await Assert.ThrowsAsync<InvalidDataException>(() => EditSavePipeline.SaveCopyAsync(new EditSaveRequest
        {
            Document = doc,
            Draft = EditDraftState.CreateInitial(doc),
            OutputImagePath = Path.Combine(ws.RootDirectory, "out.jpg"),
            OverwriteExisting = false
        }, CancellationToken.None));
    }

    [Fact]
    public async Task SaveCopyAsync_StaticPhotoWithReplacedVideo_SynthesizesLivePhotoCopy()
    {
        using var ws = new TestFixtureWorkspace();
        string staticJpg = Path.Combine(ws.RootDirectory, "static.jpg");
        string repVideo = Path.Combine(ws.RootDirectory, "motion.mp4");
        await File.WriteAllBytesAsync(staticJpg, P9TargetTestInputs.Image);
        await File.WriteAllBytesAsync(repVideo, P9TargetTestInputs.Video);

        var doc = EditDocument.FromPhoto(staticJpg, 64, 64, ImageContainer.Jpeg);
        var draft = EditDraftState.CreateInitial(doc)
            .WithReplacedVideo(repVideo)
            .WithTargetOutput(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4);

        string outPath = Path.Combine(ws.RootDirectory, "static_plus_video.jpg");
        var result = await EditSavePipeline.SaveCopyAsync(new EditSaveRequest
        {
            Document = doc,
            Draft = draft,
            OutputImagePath = outPath,
            OverwriteExisting = false
        }, CancellationToken.None);

        Assert.True(File.Exists(result.OutputImagePath));
        Assert.Equal(TargetProtocol.GoogleMotionPhotoV2, result.AppliedProfile.TargetProtocol);

        var reinspected = await new SourceInspector().InspectAsync(result.OutputImagePath, null, CancellationToken.None);
        Assert.Equal(SourceProtocol.GoogleMotionPhotoV2, reinspected.Protocol);
        Assert.True(reinspected.PrimaryImage.IsPresent);
        Assert.True(reinspected.MotionVideo is { IsPresent: true });
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task SaveCopyAsync_RealSample_ChangeCoverAndConvertProtocol_ProducesValidLivePhotoCopy()
    {
        using var ws = new TestFixtureWorkspace();
        string oppoPath = TestSampleResolver.ResolveSample("oppo.jpg");
        string srcHashBefore = await ws.ComputeFileSha256Async(oppoPath);

        var facts = await new SourceInspector().InspectAsync(oppoPath, null, CancellationToken.None);
        var doc = EditDocumentMapper.FromInspectedFacts(
            oppoPath, null, LivePhotoType.SingleFileJpeg, EditPairState.NotApplicable, facts);

        var draft = EditDraftState.CreateInitial(doc)
            .WithCoverFrame(10, 500_000)
            .WithTargetOutput(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4);

        string outPath = Path.Combine(ws.RootDirectory, "oppo_to_gv2_cover500ms.jpg");
        var result = await EditSavePipeline.SaveCopyAsync(new EditSaveRequest
        {
            Document = doc,
            Draft = draft,
            OutputImagePath = outPath,
            OverwriteExisting = false
        }, CancellationToken.None);

        Assert.True(File.Exists(result.OutputImagePath));
        Assert.Equal(TargetProtocol.GoogleMotionPhotoV2, result.AppliedProfile.TargetProtocol);
        Assert.NotNull(result.AppliedKeyPhotoTimestampUs);
        Assert.True(result.AppliedKeyPhotoTimestampUs > 0);

        var reinspected = await new SourceInspector().InspectAsync(result.OutputImagePath, null, CancellationToken.None);
        Assert.Equal(SourceProtocol.GoogleMotionPhotoV2, reinspected.Protocol);
        Assert.True(reinspected.PrimaryImage.IsPresent);
        Assert.True(reinspected.MotionVideo is { IsPresent: true });
        Assert.InRange(
            Math.Abs(reinspected.Timing.CoverTimestampUs - result.AppliedKeyPhotoTimestampUs!.Value),
            0L,
            50L);

        await ws.AssertSourceUnmodifiedAsync(oppoPath, srcHashBefore);
    }

    [Fact]
    public void ResolveUnmodifiedSourceCoverTimestampUs_PreservesValidZeroAndRejectsAbsentOrDefault()
    {
        // Verified neutral cover at 0 us (e.g. vivo X500 Gallery-edited to frame 0) must be preserved.
        Assert.Equal(0L, EditSavePipeline.ResolveUnmodifiedSourceCoverTimestampUs(
            new NeutralTimingSemantics { CoverTimestampUs = 0L, DurationUs = 3_000_000L, EvidenceState = NeutralEvidenceState.VerifiedPreserved },
            new TimingFacts { CoverTimestampUs = 0L, CoverFrameIndex = 0, TotalFrames = 75, HasPrimaryTimestamp = true, PrimaryTimestampUs = 1_560_000L }));

        // Fallback to TimingFacts when neutral timing is unavailable still preserves explicit frame-0 vivo cover.
        Assert.Equal(0L, EditSavePipeline.ResolveUnmodifiedSourceCoverTimestampUs(
            null,
            new TimingFacts { CoverTimestampUs = 0L, CoverFrameIndex = 0, TotalFrames = 75, HasPrimaryTimestamp = true, PrimaryTimestampUs = 1_560_000L }));
        Assert.Equal(0L, EditSavePipeline.ResolveUnmodifiedSourceCoverTimestampUs(
            null,
            new TimingFacts { CoverTimestampUs = 0L, CoverFrameIndex = 0, TotalFrames = 75, HasPrimaryTimestamp = false }));

        // Unset (-1), default zero-initialized NonLive, unknown cover index (-1 at 0 us), and out-of-range cover stay null.
        Assert.Null(EditSavePipeline.ResolveUnmodifiedSourceCoverTimestampUs(
            null,
            new TimingFacts { CoverTimestampUs = -1L, CoverFrameIndex = 0, TotalFrames = 0 }));
        Assert.Null(EditSavePipeline.ResolveUnmodifiedSourceCoverTimestampUs(null, new TimingFacts()));
        Assert.Null(EditSavePipeline.ResolveUnmodifiedSourceCoverTimestampUs(
            null,
            new TimingFacts { CoverTimestampUs = 0L, CoverFrameIndex = -1, TotalFrames = 75 }));
        Assert.Null(EditSavePipeline.ResolveUnmodifiedSourceCoverTimestampUs(
            new NeutralTimingSemantics { CoverTimestampUs = null, DurationUs = 2_689_478L, EvidenceState = NeutralEvidenceState.Unknown },
            new TimingFacts { CoverTimestampUs = 4_251_628L, CoverFrameIndex = -1, TotalFrames = 72 }));
    }

    [Fact]
    public void ResolveFinalKeyPhotoTimestampUs_PrefersExtractedCoverPtsOnUnmodifiedTimeline_AndHonorsDecoupledOrEditedAnchors()
    {
        var guiFrameSelection = new EditCoverSelection
        {
            Kind = EditCoverSourceKind.TimelineFrame,
            ClipId = Guid.NewGuid(),
            SourceFrameIndex = 72,
            SourceUs = 2_966_666L,
            LinkedTimelineUs = 2_966_666L,
            FollowsClip = true,
            IsUserOverride = true
        };
        var guiDraft = EditDraftState.CreateInitial().WithCoverSelection(guiFrameSelection);

        // Unmodified timeline + extracted frame cover keeps Native AV_ROUND_UP SelectedPtsUs over stale LinkedTimelineUs.
        Assert.Equal(2_966_667L, EditSavePipeline.ResolveFinalKeyPhotoTimestampUs(
            guiDraft,
            guiDraft.ResolveEffectiveCoverSelection(),
            keyPhotoTimestampUs: 2_966_667L,
            coverExtractedFromCleanVideo: true,
            videoTimelineEdited: false,
            imageCoverUs: null,
            hasReplacedCover: false,
            finalEditedVideoDurationUs: null));

        // Explicit decoupled anchor (FollowsClip = false) must still honor LinkedTimelineUs (or unlink to null).
        var decoupledDraft = EditDraftState.CreateInitial().WithCoverSelection(guiFrameSelection with
        {
            ClipId = null,
            LinkedTimelineUs = 1_200_000L,
            FollowsClip = false
        });
        Assert.Equal(1_200_000L, EditSavePipeline.ResolveFinalKeyPhotoTimestampUs(
            decoupledDraft,
            decoupledDraft.ResolveEffectiveCoverSelection(),
            keyPhotoTimestampUs: 2_966_667L,
            coverExtractedFromCleanVideo: true,
            videoTimelineEdited: false,
            imageCoverUs: null,
            hasReplacedCover: false,
            finalEditedVideoDurationUs: null));

        var unlinkedDraft = EditDraftState.CreateInitial().WithCoverSelection(guiFrameSelection with
        {
            ClipId = null,
            LinkedTimelineUs = null,
            FollowsClip = false
        });
        Assert.Null(EditSavePipeline.ResolveFinalKeyPhotoTimestampUs(
            unlinkedDraft,
            unlinkedDraft.ResolveEffectiveCoverSelection(),
            keyPhotoTimestampUs: 2_966_667L,
            coverExtractedFromCleanVideo: true,
            videoTimelineEdited: false,
            imageCoverUs: null,
            hasReplacedCover: false,
            finalEditedVideoDurationUs: null));

        // Edited/trimmed timeline must use the remapped LinkedTimelineUs rather than raw untrimmed source PTS.
        var trimmedDraft = EditDraftState.CreateInitial().WithCoverSelection(guiFrameSelection with
        {
            LinkedTimelineUs = 2_466_666L
        });
        Assert.Equal(2_466_666L, EditSavePipeline.ResolveFinalKeyPhotoTimestampUs(
            trimmedDraft,
            trimmedDraft.ResolveEffectiveCoverSelection(),
            keyPhotoTimestampUs: 2_966_667L,
            coverExtractedFromCleanVideo: true,
            videoTimelineEdited: true,
            imageCoverUs: null,
            hasReplacedCover: false,
            finalEditedVideoDurationUs: 2_500_000L));
    }

    [Fact]
    public async Task SaveCopyAsync_UnmodifiedVivoZeroCoverPhoto_PreservesZeroKeyPhotoTimestamp()
    {
        using var ws = new TestFixtureWorkspace();
        string bundleDir = Path.Combine(ws.RootDirectory, "bundle");
        Directory.CreateDirectory(bundleDir);
        var bundle = P9TargetTestInputs.Bundle(bundleDir, cover: 0L);

        string sourceVivo = Path.Combine(ws.RootDirectory, "vivo_zero_cover.jpg");
        await StructuredTargetWriterService.WriteAsync(
            bundle,
            OutputProfile.Create(TargetProtocol.VivoLivePhoto, OutputMediaFormat.JpegMp4),
            sourceVivo,
            ws.RootDirectory,
            overwriteExisting: false,
            CancellationToken.None);

        var facts = await new SourceInspector().InspectAsync(sourceVivo, null, CancellationToken.None);
        Assert.Equal(SourceProtocol.VivoLivePhoto, facts.Protocol);
        Assert.Equal(0L, facts.Timing.CoverTimestampUs);
        Assert.Equal(0, facts.Timing.CoverFrameIndex);

        var doc = EditDocumentMapper.FromInspectedFacts(
            sourceVivo, null, LivePhotoType.SingleFileJpeg, EditPairState.NotApplicable, facts);
        Assert.Equal(0L, doc.CurrentKeyPhoto?.TimestampUs);
        Assert.Equal(0, doc.CurrentKeyPhoto?.FrameIndex);

        string outPath = Path.Combine(ws.RootDirectory, "vivo_zero_copy.jpg");
        var result = await EditSavePipeline.SaveCopyAsync(new EditSaveRequest
        {
            Document = doc,
            Draft = EditDraftState.CreateInitial(doc),
            OutputImagePath = outPath,
            OverwriteExisting = false
        }, CancellationToken.None);

        Assert.True(File.Exists(result.OutputImagePath));
        Assert.Equal(0L, result.AppliedKeyPhotoTimestampUs);

        var reinspected = await new SourceInspector().InspectAsync(result.OutputImagePath, null, CancellationToken.None);
        Assert.Equal(SourceProtocol.VivoLivePhoto, reinspected.Protocol);
        Assert.Equal(0L, reinspected.Timing.CoverTimestampUs);
        Assert.Equal(0, reinspected.Timing.CoverFrameIndex);
    }

    [Fact]
    public async Task SaveCopyAsync_FrameExtractedCover_PrefersExtractedSelectedPtsUsOverStaleLinkedTimelineUs()
    {
        using var ws = new TestFixtureWorkspace();
        string bundleDir = Path.Combine(ws.RootDirectory, "bundle");
        Directory.CreateDirectory(bundleDir);
        var bundle = P9TargetTestInputs.Bundle(bundleDir, cover: 0L);

        string sourceVivo = Path.Combine(ws.RootDirectory, "vivo_src.jpg");
        await StructuredTargetWriterService.WriteAsync(
            bundle,
            OutputProfile.Create(TargetProtocol.VivoLivePhoto, OutputMediaFormat.JpegMp4),
            sourceVivo,
            ws.RootDirectory,
            overwriteExisting: false,
            CancellationToken.None);

        var facts = await new SourceInspector().InspectAsync(sourceVivo, null, CancellationToken.None);
        Assert.Equal(16, facts.Timing.TotalFrames);
        var doc = EditDocumentMapper.FromInspectedFacts(
            sourceVivo, null, LivePhotoType.SingleFileJpeg, EditPairState.NotApplicable, facts);

        // Simulate Desktop Editor GUI picking the last frame (#15, real PTS = 1_500_000 us) with a
        // stale/floored D3D11 timeline cache timestamp (1_499_999 us, 1 us inside frame #14).
        const long staleCachedUs = 1_499_999L;
        var draft = EditDraftState.CreateInitial(doc).WithCoverSelection(new EditCoverSelection
        {
            Kind = EditCoverSourceKind.TimelineFrame,
            ClipId = Guid.NewGuid(),
            SourceFrameIndex = 15,
            SourceUs = staleCachedUs,
            LinkedTimelineUs = staleCachedUs,
            FollowsClip = true,
            IsUserOverride = true
        });

        string outPath = Path.Combine(ws.RootDirectory, "vivo_last_frame_copy.jpg");
        var result = await EditSavePipeline.SaveCopyAsync(new EditSaveRequest
        {
            Document = doc,
            Draft = draft,
            OutputImagePath = outPath,
            OverwriteExisting = false
        }, CancellationToken.None);

        Assert.True(File.Exists(result.OutputImagePath));
        Assert.NotNull(result.AppliedKeyPhotoTimestampUs);
        Assert.NotEqual(staleCachedUs, result.AppliedKeyPhotoTimestampUs!.Value);
        Assert.Equal(1_500_000L, result.AppliedKeyPhotoTimestampUs.Value);

        var reinspected = await new SourceInspector().InspectAsync(result.OutputImagePath, null, CancellationToken.None);
        Assert.Equal(SourceProtocol.VivoLivePhoto, reinspected.Protocol);
        Assert.Equal(15, reinspected.Timing.CoverFrameIndex);
        Assert.Equal(1_500_000L, reinspected.Timing.CoverTimestampUs);
    }

    [Fact]
    public void SniffImageContainer_DistinguishesRealJpegHeicFromDisguisedContainers()
    {
        // Real JPEG
        Assert.Equal(EditSavePipeline.SniffedImageKind.Jpeg,
            EditSavePipeline.SniffImageContainer(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10 }));
        Assert.Equal(EditSavePipeline.SniffedImageKind.Jpeg,
            EditSavePipeline.SniffImageContainer(new byte[] { 0xFF, 0xD8, 0xFF, 0xE1, 0x00, 0x10 }));

        // Real HEIC / HEIF (major brand or compatible brand)
        Assert.Equal(EditSavePipeline.SniffedImageKind.Heic,
            EditSavePipeline.SniffImageContainer(BuildFtypHeader("heic", "mif1", "heic")));
        Assert.Equal(EditSavePipeline.SniffedImageKind.Heic,
            EditSavePipeline.SniffImageContainer(BuildFtypHeader("mif1", "mif1", "heic")));
        Assert.Equal(EditSavePipeline.SniffedImageKind.Heic,
            EditSavePipeline.SniffImageContainer(BuildFtypHeader("miaf", "miaf", "heix")));
        Assert.Equal(EditSavePipeline.SniffedImageKind.Heic,
            EditSavePipeline.SniffImageContainer(BuildFtypHeader("msf1", "hevc")));

        // Non-JPEG / non-HEIC containers (PNG, WebP, BMP, GIF, AVIF, MP4)
        Assert.Equal(EditSavePipeline.SniffedImageKind.Other,
            EditSavePipeline.SniffImageContainer(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }));
        Assert.Equal(EditSavePipeline.SniffedImageKind.Other,
            EditSavePipeline.SniffImageContainer(Encoding.ASCII.GetBytes("RIFF\x24\x00\x00\x00WEBP")));
        Assert.Equal(EditSavePipeline.SniffedImageKind.Other,
            EditSavePipeline.SniffImageContainer(new byte[] { (byte)'B', (byte)'M', 0x36, 0x00 }));
        Assert.Equal(EditSavePipeline.SniffedImageKind.Other,
            EditSavePipeline.SniffImageContainer(Encoding.ASCII.GetBytes("GIF89a\x01\x00")));
        Assert.Equal(EditSavePipeline.SniffedImageKind.Other,
            EditSavePipeline.SniffImageContainer(BuildFtypHeader("avif", "avif", "mif1")));
        Assert.Equal(EditSavePipeline.SniffedImageKind.Other,
            EditSavePipeline.SniffImageContainer(BuildFtypHeader("isom", "iso2", "mp41")));

        // Too short / empty
        Assert.Equal(EditSavePipeline.SniffedImageKind.Unknown, EditSavePipeline.SniffImageContainer(ReadOnlySpan<byte>.Empty));
        Assert.Equal(EditSavePipeline.SniffedImageKind.Unknown, EditSavePipeline.SniffImageContainer(new byte[] { 0xFF }));
    }

    [Fact]
    public void SniffVideoContainer_DistinguishesIsoBmffFromNonIsoBmff()
    {
        // Real ISOBMFF (MP4 / MOV box headers)
        Assert.Equal(EditSavePipeline.SniffedVideoKind.IsoBmff,
            EditSavePipeline.SniffVideoContainer(BuildFtypHeader("isom", "mp42")));
        Assert.Equal(EditSavePipeline.SniffedVideoKind.IsoBmff,
            EditSavePipeline.SniffVideoContainer(BuildFtypHeader("qt  ", "qt  ")));
        Assert.Equal(EditSavePipeline.SniffedVideoKind.IsoBmff,
            EditSavePipeline.SniffVideoContainer(new byte[] { 0x00, 0x00, 0x00, 0x08, (byte)'w', (byte)'i', (byte)'d', (byte)'e' }));
        Assert.Equal(EditSavePipeline.SniffedVideoKind.IsoBmff,
            EditSavePipeline.SniffVideoContainer(new byte[] { 0x00, 0x00, 0x00, 0x20, (byte)'m', (byte)'o', (byte)'o', (byte)'v' }));
        Assert.Equal(EditSavePipeline.SniffedVideoKind.IsoBmff,
            EditSavePipeline.SniffVideoContainer(new byte[] { 0x00, 0x00, 0x00, 0x01, (byte)'m', (byte)'d', (byte)'a', (byte)'t', 0, 0, 0, 0, 0, 0, 0x10, 0x00 }));
        Assert.Equal(EditSavePipeline.SniffedVideoKind.IsoBmff,
            EditSavePipeline.SniffVideoContainer(new byte[] { 0x00, 0x00, 0x00, 0x10, (byte)'f', (byte)'r', (byte)'e', (byte)'e' }));
        Assert.Equal(EditSavePipeline.SniffedVideoKind.IsoBmff,
            EditSavePipeline.SniffVideoContainer(new byte[] { 0x00, 0x00, 0x00, 0x10, (byte)'s', (byte)'k', (byte)'i', (byte)'p' }));
        Assert.Equal(EditSavePipeline.SniffedVideoKind.IsoBmff,
            EditSavePipeline.SniffVideoContainer(new byte[] { 0x00, 0x00, 0x00, 0x10, (byte)'p', (byte)'d', (byte)'i', (byte)'n' }));

        // Non-ISOBMFF video containers (WebM/EBML, RIFF/AVI, MPEG-TS, FLV, Ogg, ASF/WMV)
        Assert.Equal(EditSavePipeline.SniffedVideoKind.NonIsoBmff,
            EditSavePipeline.SniffVideoContainer(new byte[] { 0x1A, 0x45, 0xDF, 0xA3, 0x9F, 0x42, 0x86, 0x81 }));
        Assert.Equal(EditSavePipeline.SniffedVideoKind.NonIsoBmff,
            EditSavePipeline.SniffVideoContainer(Encoding.ASCII.GetBytes("RIFF\x00\x10\x00\x00AVI ")));
        Assert.Equal(EditSavePipeline.SniffedVideoKind.NonIsoBmff,
            EditSavePipeline.SniffVideoContainer(new byte[] { 0x47, 0x40, 0x00, 0x10, 0x00, 0x00, 0xB0, 0x0D }));
        Assert.Equal(EditSavePipeline.SniffedVideoKind.NonIsoBmff,
            EditSavePipeline.SniffVideoContainer(new byte[] { (byte)'F', (byte)'L', (byte)'V', 0x01, 0x05, 0x00, 0x00, 0x00 }));
        Assert.Equal(EditSavePipeline.SniffedVideoKind.NonIsoBmff,
            EditSavePipeline.SniffVideoContainer(Encoding.ASCII.GetBytes("OggS\x00\x02\x00\x00")));
        Assert.Equal(EditSavePipeline.SniffedVideoKind.NonIsoBmff,
            EditSavePipeline.SniffVideoContainer(new byte[] { 0x30, 0x26, 0xB2, 0x75, 0x8E, 0x66, 0xCF, 0x11 }));

        // Too short / empty
        Assert.Equal(EditSavePipeline.SniffedVideoKind.Unknown, EditSavePipeline.SniffVideoContainer(ReadOnlySpan<byte>.Empty));
        Assert.Equal(EditSavePipeline.SniffedVideoKind.Unknown, EditSavePipeline.SniffVideoContainer(new byte[] { 0x1A, 0x45 }));
    }

    [Theory]
    [InlineData("png")]
    [InlineData("webp")]
    [InlineData("bmp")]
    public async Task SaveCopyAsync_DisguisedImageWithJpgExtension_NormalizesViaMagicBytes(string actualFormat)
    {
        using var ws = new TestFixtureWorkspace();
        string disguisedSourceJpg = Path.Combine(ws.RootDirectory, $"wechat_{actualFormat}.jpg");
        string disguisedCoverJpg = Path.Combine(ws.RootDirectory, $"replaced_{actualFormat}.jpg");
        string motionMp4 = Path.Combine(ws.RootDirectory, "motion.mp4");

        WriteDisguisedImage(disguisedSourceJpg, actualFormat, MagickColors.SteelBlue);
        WriteDisguisedImage(disguisedCoverJpg, actualFormat, MagickColors.Coral);
        await File.WriteAllBytesAsync(motionMp4, P9TargetTestInputs.Video);

        Assert.Equal(EditSavePipeline.SniffedImageKind.Other, EditSavePipeline.SniffImageContainer(disguisedSourceJpg));
        Assert.Equal(EditSavePipeline.SniffedImageKind.Other, EditSavePipeline.SniffImageContainer(disguisedCoverJpg));

        // 1. Disguised PNG/WebP saved as .jpg used as primary static source + replaced video
        var doc = EditDocument.FromPhoto(disguisedSourceJpg, 64, 64, ImageContainer.Jpeg);
        var draft = EditDraftState.CreateInitial(doc)
            .WithReplacedVideo(motionMp4)
            .WithTargetOutput(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4);

        string outFromSource = Path.Combine(ws.RootDirectory, $"out_source_{actualFormat}.jpg");
        var resSource = await EditSavePipeline.SaveCopyAsync(new EditSaveRequest
        {
            Document = doc,
            Draft = draft,
            OutputImagePath = outFromSource,
            OverwriteExisting = false
        }, CancellationToken.None);

        Assert.True(File.Exists(resSource.OutputImagePath));
        var reinspectedSource = await new SourceInspector().InspectAsync(resSource.OutputImagePath, null, CancellationToken.None);
        Assert.Equal(SourceProtocol.GoogleMotionPhotoV2, reinspectedSource.Protocol);
        Assert.Equal(ImageContainer.Jpeg, reinspectedSource.PrimaryImage.Container);
        Assert.True(reinspectedSource.MotionVideo is { IsPresent: true });

        // 2. Disguised PNG/WebP saved as .jpg used as replaced cover on an existing Live Photo
        var liveDoc = EditDocumentMapper.FromInspectedFacts(
            resSource.OutputImagePath, null, LivePhotoType.SingleFileJpeg, EditPairState.NotApplicable, reinspectedSource);
        var replaceCoverDraft = EditDraftState.CreateInitial(liveDoc)
            .WithReplacedCover(disguisedCoverJpg)
            .WithTargetOutput(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4);

        string outFromReplacedCover = Path.Combine(ws.RootDirectory, $"out_replaced_{actualFormat}.jpg");
        var resReplaced = await EditSavePipeline.SaveCopyAsync(new EditSaveRequest
        {
            Document = liveDoc,
            Draft = replaceCoverDraft,
            OutputImagePath = outFromReplacedCover,
            OverwriteExisting = false
        }, CancellationToken.None);

        Assert.True(File.Exists(resReplaced.OutputImagePath));
        var reinspectedReplaced = await new SourceInspector().InspectAsync(resReplaced.OutputImagePath, null, CancellationToken.None);
        Assert.Equal(SourceProtocol.GoogleMotionPhotoV2, reinspectedReplaced.Protocol);
        Assert.Equal(ImageContainer.Jpeg, reinspectedReplaced.PrimaryImage.Container);
        Assert.True(reinspectedReplaced.MotionVideo is { IsPresent: true });
    }

    [Fact]
    public async Task SaveCopyAsync_DisguisedAviVideoWithMp4Extension_RoutesIntoNativeVideoEditBeforeMerge()
    {
        using var ws = new TestFixtureWorkspace();
        string staticJpg = Path.Combine(ws.RootDirectory, "cover.jpg");
        string disguisedAviAsMp4 = Path.Combine(ws.RootDirectory, "disguised_avi.mp4");
        await File.WriteAllBytesAsync(staticJpg, P9TargetTestInputs.Image);
        await File.WriteAllBytesAsync(disguisedAviAsMp4, BuildMinimalMjpegAvi(P9TargetTestInputs.Image, frameCount: 4, fps: 10));

        Assert.Equal(EditSavePipeline.SniffedVideoKind.NonIsoBmff, EditSavePipeline.SniffVideoContainer(disguisedAviAsMp4));

        var doc = EditDocument.FromPhoto(staticJpg, 64, 64, ImageContainer.Jpeg);
        var draft = EditDraftState.CreateInitial(doc)
            .WithReplacedVideo(disguisedAviAsMp4)
            .WithTargetOutput(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4);

        string outPath = Path.Combine(ws.RootDirectory, "out_from_disguised_avi.jpg");

        // With no timeline/trim/transform edits, magic-byte sniffing must still route the disguised
        // non-ISOBMFF video into Native TryEditVideoAsync instead of bypassing straight to SourceInspector.
        // Note: the pinned minimal-libav sidecar currently compiles with --enable-demuxer=mov only,
        // so TryEditVideoAsync rejects AVI here rather than producing Inspect:Container:Unsupported later.
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => EditSavePipeline.SaveCopyAsync(new EditSaveRequest
        {
            Document = doc,
            Draft = draft,
            OutputImagePath = outPath,
            OverwriteExisting = false
        }, CancellationToken.None));

        Assert.IsNotType<SourceInspectionException>(ex);
        Assert.Contains("video edit", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(outPath));
    }

    [Fact]
    public void BuildLiveSourcePrepRequirement_DiscardedCoverUsesUnknownImageContainerAndPreservesVideoRequirement()
    {
        var appleHeicReq = OutputProfile.Create(TargetProtocol.AppleLivePhoto, OutputMediaFormat.HeicMov).MediaRequirement;

        var whenDiscarded = EditSavePipeline.BuildLiveSourcePrepRequirement(
            appleHeicReq,
            keepVideoStabilizationEdges: true,
            preferHardwareAcceleration: false,
            discardSourceCoverImage: true);
        Assert.Equal(ImageContainer.Unknown, whenDiscarded.ImageContainer);
        Assert.Equal(appleHeicReq.VideoContainer, whenDiscarded.VideoContainer);
        Assert.Equal(appleHeicReq.VideoCodec, whenDiscarded.VideoCodec);
        Assert.Equal(appleHeicReq.RequireAllIntra, whenDiscarded.RequireAllIntra);
        Assert.True(whenDiscarded.KeepVideoStabilizationEdges);
        Assert.Equal(UnspecifiedImageOrientationHandling.UseStoredPixels, whenDiscarded.UnspecifiedImageOrientationHandling);

        var whenRetained = EditSavePipeline.BuildLiveSourcePrepRequirement(
            appleHeicReq,
            keepVideoStabilizationEdges: false,
            preferHardwareAcceleration: true,
            discardSourceCoverImage: false);
        Assert.Equal(ImageContainer.Heic, whenRetained.ImageContainer);
        Assert.Equal(appleHeicReq.VideoContainer, whenRetained.VideoContainer);
        Assert.True(whenRetained.PreferHardwareAcceleration);
    }

    [Fact]
    public async Task SaveCopyAsync_LivePhotoWithReplacedCover_CrossFormatTargetSucceedsWithoutCrossConvertingOriginalCover()
    {
        using var ws = new TestFixtureWorkspace();
        string bundleDir = Path.Combine(ws.RootDirectory, "bundle");
        Directory.CreateDirectory(bundleDir);
        var bundle = P9TargetTestInputs.Bundle(bundleDir, cover: 0L);

        // Source is a JPEG+MP4 Live Photo; target requests Samsung HEIC+MP4 with a replaced HEIC cover.
        // Because the original JPEG cover is discarded, NeutralMediaService receives ImageContainer.Unknown
        // and never cross-converts the discarded JPEG source cover to HEIC.
        string sourceLive = Path.Combine(ws.RootDirectory, "source_gv2.jpg");
        await StructuredTargetWriterService.WriteAsync(
            bundle,
            OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4),
            sourceLive,
            ws.RootDirectory,
            overwriteExisting: false,
            CancellationToken.None);

        string replacedHeicCover = Path.Combine(AppContext.BaseDirectory, "synthetic", "tenbit-main10-sdr.heic");
        Assert.True(File.Exists(replacedHeicCover), $"Synthetic HEIC fixture missing: {replacedHeicCover}");

        var facts = await new SourceInspector().InspectAsync(sourceLive, null, CancellationToken.None);
        var doc = EditDocumentMapper.FromInspectedFacts(
            sourceLive, null, LivePhotoType.SingleFileJpeg, EditPairState.NotApplicable, facts);

        var draft = EditDraftState.CreateInitial(doc)
            .WithReplacedCover(replacedHeicCover)
            .WithTargetOutput(TargetProtocol.SamsungMotionPhoto, OutputMediaFormat.HeicMp4);

        string outHeic = Path.Combine(ws.RootDirectory, "replaced_heic_live.heic");
        var result = await EditSavePipeline.SaveCopyAsync(new EditSaveRequest
        {
            Document = doc,
            Draft = draft,
            OutputImagePath = outHeic,
            OverwriteExisting = false
        }, CancellationToken.None);

        Assert.True(File.Exists(result.OutputImagePath));
        Assert.Equal(OutputMediaFormat.HeicMp4, result.AppliedProfile.Format);
        Assert.False(result.PreTranscodeHdrDegraded);

        var reinspected = await new SourceInspector().InspectAsync(result.OutputImagePath, null, CancellationToken.None);
        Assert.Equal(SourceProtocol.SamsungMotionPhotoHeic, reinspected.Protocol);
        Assert.Equal(ImageContainer.Heic, reinspected.PrimaryImage.Container);
        Assert.True(reinspected.MotionVideo is { IsPresent: true, Container: VideoContainer.Mp4 });
    }

    private static byte[] BuildFtypHeader(string majorBrand, params string[] compatibleBrands)
    {
        int size = 16 + compatibleBrands.Length * 4;
        byte[] buf = new byte[size];
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(0, 4), (uint)size);
        Encoding.ASCII.GetBytes("ftyp").CopyTo(buf, 4);
        Encoding.ASCII.GetBytes(majorBrand).CopyTo(buf, 8);
        for (int i = 0; i < compatibleBrands.Length; i++)
            Encoding.ASCII.GetBytes(compatibleBrands[i]).CopyTo(buf, 16 + i * 4);
        return buf;
    }

    private static void WriteDisguisedImage(string path, string format, IMagickColor<ushort> color)
    {
        using var img = new MagickImage(color, 64, 64);
        img.Format = format.ToLowerInvariant() switch
        {
            "webp" => MagickFormat.WebP,
            "bmp" => MagickFormat.Bmp3,
            _ => MagickFormat.Png
        };
        img.Write(path);
    }

    private static byte[] BuildMinimalMjpegAvi(byte[] jpegFrame, int frameCount, int fps)
    {
        int width = 64;
        int height = 64;
        int paddedFrameLen = jpegFrame.Length + (jpegFrame.Length & 1);

        using var movi = new MemoryStream();
        using (var bw = new BinaryWriter(movi, Encoding.ASCII, leaveOpen: true))
        {
            bw.Write(Encoding.ASCII.GetBytes("movi"));
            for (int i = 0; i < frameCount; i++)
            {
                bw.Write(Encoding.ASCII.GetBytes("00dc"));
                bw.Write((uint)jpegFrame.Length);
                bw.Write(jpegFrame);
                if ((jpegFrame.Length & 1) != 0)
                    bw.Write((byte)0);
            }
        }
        byte[] moviBytes = movi.ToArray();

        using var strl = new MemoryStream();
        using (var bw = new BinaryWriter(strl, Encoding.ASCII, leaveOpen: true))
        {
            bw.Write(Encoding.ASCII.GetBytes("strl"));
            // strh (56 bytes)
            bw.Write(Encoding.ASCII.GetBytes("strh"));
            bw.Write(56u);
            bw.Write(Encoding.ASCII.GetBytes("vids"));
            bw.Write(Encoding.ASCII.GetBytes("MJPG"));
            bw.Write(0u); // flags
            bw.Write((ushort)0); // priority
            bw.Write((ushort)0); // language
            bw.Write(0u); // initial frames
            bw.Write(1u); // scale
            bw.Write((uint)fps); // rate
            bw.Write(0u); // start
            bw.Write((uint)frameCount); // length
            bw.Write((uint)jpegFrame.Length); // suggested buffer size
            bw.Write(0u); // quality
            bw.Write(0u); // sample size
            bw.Write((short)0); bw.Write((short)0); bw.Write((short)width); bw.Write((short)height);

            // strf BITMAPINFOHEADER (40 bytes)
            bw.Write(Encoding.ASCII.GetBytes("strf"));
            bw.Write(40u);
            bw.Write(40u); // biSize
            bw.Write(width);
            bw.Write(height);
            bw.Write((ushort)1); // planes
            bw.Write((ushort)24); // bitCount
            bw.Write(Encoding.ASCII.GetBytes("MJPG"));
            bw.Write((uint)(width * height * 3));
            bw.Write(0); bw.Write(0); bw.Write(0u); bw.Write(0u);
        }
        byte[] strlBytes = strl.ToArray();

        using var hdrl = new MemoryStream();
        using (var bw = new BinaryWriter(hdrl, Encoding.ASCII, leaveOpen: true))
        {
            bw.Write(Encoding.ASCII.GetBytes("hdrl"));
            // avih (56 bytes)
            bw.Write(Encoding.ASCII.GetBytes("avih"));
            bw.Write(56u);
            bw.Write((uint)(1_000_000 / fps)); // microSecPerFrame
            bw.Write((uint)(jpegFrame.Length * fps)); // maxBytesPerSec
            bw.Write(0u); // paddingGranularity
            bw.Write(0x10u); // flags (AVIF_HASINDEX)
            bw.Write((uint)frameCount); // totalFrames
            bw.Write(0u); // initialFrames
            bw.Write(1u); // streams
            bw.Write((uint)jpegFrame.Length); // suggestedBufferSize
            bw.Write((uint)width);
            bw.Write((uint)height);
            bw.Write(0u); bw.Write(0u); bw.Write(0u); bw.Write(0u);

            bw.Write(Encoding.ASCII.GetBytes("LIST"));
            bw.Write((uint)strlBytes.Length);
            bw.Write(strlBytes);
        }
        byte[] hdrlBytes = hdrl.ToArray();

        using var idx1 = new MemoryStream();
        using (var bw = new BinaryWriter(idx1, Encoding.ASCII, leaveOpen: true))
        {
            uint offset = 4; // relative to 'movi'
            for (int i = 0; i < frameCount; i++)
            {
                bw.Write(Encoding.ASCII.GetBytes("00dc"));
                bw.Write(0x10u); // AVIIF_KEYFRAME
                bw.Write(offset);
                bw.Write((uint)jpegFrame.Length);
                offset += (uint)(8 + paddedFrameLen);
            }
        }
        byte[] idx1Bytes = idx1.ToArray();

        using var avi = new MemoryStream();
        using (var bw = new BinaryWriter(avi, Encoding.ASCII, leaveOpen: true))
        {
            uint riffPayloadSize = (uint)(4 + 8 + hdrlBytes.Length + 8 + moviBytes.Length + 8 + idx1Bytes.Length);
            bw.Write(Encoding.ASCII.GetBytes("RIFF"));
            bw.Write(riffPayloadSize);
            bw.Write(Encoding.ASCII.GetBytes("AVI "));
            bw.Write(Encoding.ASCII.GetBytes("LIST"));
            bw.Write((uint)hdrlBytes.Length);
            bw.Write(hdrlBytes);
            bw.Write(Encoding.ASCII.GetBytes("LIST"));
            bw.Write((uint)moviBytes.Length);
            bw.Write(moviBytes);
            bw.Write(Encoding.ASCII.GetBytes("idx1"));
            bw.Write((uint)idx1Bytes.Length);
            bw.Write(idx1Bytes);
        }
        return avi.ToArray();
    }
}
