using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ImageMagick;
using LivePhotoBox.Core.Tests.Support;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Inspection;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using Xunit;

namespace LivePhotoBox.Core.Tests.Editor;

[Trait("Category", "Editor")]
public sealed class Wave2CoreRefactorTests
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, nint lpSecurityAttributes);

    private static string WriteSolidBmp(string path, int width, int height, byte r, byte g, byte b)
    {
        int rowStride = ((width * 3) + 3) & ~3;
        int pixelDataSize = rowStride * height;
        int fileSize = 54 + pixelDataSize;
        byte[] data = new byte[fileSize];

        data[0] = (byte)'B';
        data[1] = (byte)'M';
        BitConverter.GetBytes(fileSize).CopyTo(data, 2);
        BitConverter.GetBytes(54).CopyTo(data, 10);
        BitConverter.GetBytes(40).CopyTo(data, 14);
        BitConverter.GetBytes(width).CopyTo(data, 18);
        BitConverter.GetBytes(height).CopyTo(data, 22);
        BitConverter.GetBytes((short)1).CopyTo(data, 26);
        BitConverter.GetBytes((short)24).CopyTo(data, 28);
        BitConverter.GetBytes(pixelDataSize).CopyTo(data, 34);

        for (int y = 0; y < height; y++)
        {
            int rowStart = 54 + y * rowStride;
            for (int x = 0; x < width; x++)
            {
                data[rowStart + x * 3 + 0] = b;
                data[rowStart + x * 3 + 1] = g;
                data[rowStart + x * 3 + 2] = r;
            }
        }

        File.WriteAllBytes(path, data);
        return path;
    }

    private static async Task<EditDocument> OpenSampleDocumentAsync(string sampleName, string? companionName = null)
    {
        string primaryPath = TestSampleResolver.ResolveSample(sampleName);
        string? motionPath = companionName is null ? null : TestSampleResolver.ResolveSample(companionName);
        var facts = await new SourceInspector().InspectAsync(primaryPath, motionPath, CancellationToken.None);
        var photo = await NativeMediaService.ReadPhotoMetadataAsync(primaryPath, CancellationToken.None);
        var liveType = motionPath != null
            ? LivePhotoType.DualFile
            : (Path.GetExtension(primaryPath).Equals(".heic", StringComparison.OrdinalIgnoreCase)
                ? LivePhotoType.SingleFileHeic
                : LivePhotoType.SingleFileJpeg);
        var pairState = motionPath != null ? EditPairState.Complete : EditPairState.NotApplicable;
        return EditDocumentMapper.FromInspectedFacts(
            primaryPath, motionPath, liveType, pairState, facts,
            new EditMetadataFacts { DateTaken = photo?.CaptureTime, Photo = photo });
    }

    private static async Task<string> ExtractEmbeddedVideoAsync(string livePhotoPath, string tempDir)
    {
        var facts = await new SourceInspector().InspectAsync(livePhotoPath, null, CancellationToken.None);
        Assert.True(facts.MotionVideo is { IsPresent: true, ByteLength: > 0 });
        var mv = facts.MotionVideo!;
        string ext = mv.Container == VideoContainer.Mov ? ".mov" : ".mp4";
        string tmpVideo = Path.Combine(tempDir, $"probe_{Guid.NewGuid():N}{ext}");
        await using (var src = new FileStream(livePhotoPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        await using (var dst = new FileStream(tmpVideo, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            src.Position = mv.ByteOffset;
            byte[] buffer = new byte[64 * 1024];
            long remaining = mv.ByteLength;
            while (remaining > 0)
            {
                int read = await src.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)));
                if (read <= 0) break;
                await dst.WriteAsync(buffer.AsMemory(0, read));
                remaining -= read;
            }
        }
        return tmpVideo;
    }

    // ══════════════════════════════════════════════════════════════
    //  1. Silent video default clips & AudioTrackExplicitlyCleared
    // ══════════════════════════════════════════════════════════════

    [Fact]
    public void SilentVideoDefaultClips_AreNotMarkedDirtyOrReencode_UntilAudioExplicitlyClearedOrVideoModified()
    {
        var silentDoc = EditDocument.FromLivePhoto(
            primaryPath: "silent.jpg",
            motionPath: null,
            livePhotoType: LivePhotoType.SingleFileJpeg,
            protocol: LivePhotoProtocolType.GoogleV2,
            sourceProtocol: SourceProtocol.GoogleMotionPhotoV2,
            durationSeconds: 2.0,
            hasAudio: false,
            rotationDegrees: 90);
        Assert.Equal(90, silentDoc.RotationDegrees);

        var (v, a) = TimelineProjection.CreateDefaultClips(silentDoc.DurationUs, hasAudio: false);
        Assert.Single(v);
        Assert.Empty(a);

        var defaultDraft = EditDraftState.CreateInitial(silentDoc).WithTimelineClips(v, a);
        Assert.False(defaultDraft.HasModifiedTimelineClips(silentDoc));
        var eval = defaultDraft.Evaluate(silentDoc);
        Assert.False(eval.IsDirty);
        Assert.False(eval.RequiresVideoReencode);

        // Explicitly clearing audio track MUST mark modified/dirty/reencode
        var clearedDraft = defaultDraft with { AudioTrackExplicitlyCleared = true };
        Assert.True(clearedDraft.HasModifiedTimelineClips(silentDoc));
        Assert.True(clearedDraft.Evaluate(silentDoc).IsDirty);
        Assert.True(clearedDraft.Evaluate(silentDoc).RequiresVideoReencode);

        // Splitting a silent video clip MUST still mark modified even without AudioTrackExplicitlyCleared
        var split = TimelineProjection.SplitAt(v, a, 1_000_000L, isAudioLinked: false);
        var splitDraft = EditDraftState.CreateInitial(silentDoc).WithTimelineClips(split.VideoClips, split.AudioClips);
        Assert.True(splitDraft.HasModifiedTimelineClips(silentDoc));
        Assert.True(splitDraft.Evaluate(silentDoc).RequiresVideoReencode);
    }

    // ══════════════════════════════════════════════════════════════
    //  2. Zero-timestamp non-OPPO cover mapping & EditOpenPipeline
    // ══════════════════════════════════════════════════════════════

    [Fact]
    public void EditDocumentMapper_ZeroTimestampNonOppoMotionPhoto_CreatesZeroKeyPhoto()
    {
        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.HuaweiMovingPhoto,
            PrimaryImage = new ImageFacts { IsPresent = true, Container = ImageContainer.Heic, Width = 4000, Height = 3000 },
            MotionVideo = new VideoFacts
            {
                IsPresent = true,
                Container = VideoContainer.Mp4,
                Codec = VideoCodec.Hevc,
                Width = 1920,
                Height = 1080,
                DurationSeconds = 2.0,
                Fps = 30.0,
                RotationDegrees = 270
            },
            Timing = new TimingFacts
            {
                CoverFrameIndex = -1,
                CoverTimestampUs = 0,
                HasPrimaryTimestamp = false,
                PrimaryTimestampUs = 0
            }
        };

        var doc = EditDocumentMapper.FromInspectedFacts(
            "huawei.heic", null, LivePhotoType.SingleFileHeic, EditPairState.NotApplicable, facts);

        Assert.Equal(270, doc.RotationDegrees);
        Assert.NotNull(doc.CurrentKeyPhoto);
        Assert.NotNull(doc.OriginalKeyPhoto);
        Assert.Equal(0L, doc.CurrentKeyPhoto!.TimestampUs);
        Assert.Equal(0L, doc.OriginalKeyPhoto!.TimestampUs);
        Assert.True(doc.CurrentKeyPhoto.IsOriginal);
    }

    [Fact]
    public async Task EditOpenPipeline_ProcessDroppedFiles_ForwardsComposedVideoPathForUnpairedImageAndVideo()
    {
        using var ws = new TestFixtureWorkspace();
        string img = WriteSolidBmp(Path.Combine(ws.RootDirectory, "photo.bmp"), 64, 48, 200, 100, 50);
        string vid = Path.Combine(ws.RootDirectory, "clip.mp4");
        await File.WriteAllBytesAsync(vid, [0x00, 0x00, 0x00, 0x18, (byte)'f', (byte)'t', (byte)'y', (byte)'p']);

        using var pipeline = new EditOpenPipeline();
        var drop = await pipeline.ProcessDroppedFilesAsync([img, vid], CancellationToken.None);

        Assert.True(drop.Succeeded);
        Assert.Single(drop.Candidates);
        Assert.Equal(vid, drop.Candidates[0].ComposedVideoPath);
        Assert.NotNull(drop.OpenedRequest);
        Assert.Equal(img, drop.OpenedRequest!.PrimaryPath);
        Assert.Equal(vid, drop.OpenedRequest.ComposedVideoPath);
    }

    // ══════════════════════════════════════════════════════════════
    //  3. ExternalImage + retained audio -> UsesImageSequence == false & preserves audio
    // ══════════════════════════════════════════════════════════════

    [Fact]
    public void UsesImageSequence_ReturnsFalseWhenActiveUnmutedAudioRemains()
    {
        var doc = EditDocument.FromLivePhoto(
            "live.jpg", null, LivePhotoType.SingleFileJpeg, LivePhotoProtocolType.OPPO,
            SourceProtocol.OppoLivePhoto, durationSeconds: 2.0, hasAudio: true);

        var imgClip = TimelineVideoClip.CreateExternalImage("a.bmp", 1_000_000L);
        var activeAudio = TimelineAudioClip.CreateSource(0L, 1_000_000L, 2_000_000L) with { FixedStartUs = 0L };
        var mutedAudio = activeAudio with { IsMuted = true };
        var spacerAudio = TimelineAudioClip.CreateSilenceSpacer(1_000_000L);

        var withActiveAudio = EditDraftState.CreateInitial(doc).WithTimelineClips([imgClip], [activeAudio]);
        Assert.False(withActiveAudio.UsesImageSequence(doc));

        var withRemovedAudio = withActiveAudio.WithAudio(100, removeAudioTrack: true);
        Assert.True(withRemovedAudio.UsesImageSequence(doc));

        var withOnlyMutedAudio = EditDraftState.CreateInitial(doc).WithTimelineClips([imgClip], [mutedAudio]);
        Assert.True(withOnlyMutedAudio.UsesImageSequence(doc));

        var withOnlySpacer = EditDraftState.CreateInitial(doc).WithTimelineClips([imgClip], [spacerAudio]);
        Assert.True(withOnlySpacer.UsesImageSequence(doc));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task SaveCopyAsync_AllExternalImageClipsWithRetainedAudio_RoutesThroughEdlAndPreservesAudio()
    {
        using var ws = new TestFixtureWorkspace();
        var doc = await OpenSampleDocumentAsync("oppo.jpg");
        string srcHash = await ws.ComputeFileSha256Async(doc.PrimaryPath);

        string img1 = WriteSolidBmp(Path.Combine(ws.RootDirectory, "slide1.bmp"), 320, 240, 220, 40, 40);
        string img2 = WriteSolidBmp(Path.Combine(ws.RootDirectory, "slide2.bmp"), 320, 240, 40, 40, 220);

        var c1 = TimelineVideoClip.CreateExternalImage(img1, 450_000L);
        var c2 = TimelineVideoClip.CreateExternalImage(img2, 450_000L);
        var detachedAudio = TimelineAudioClip.CreateSource(0L, 900_000L, Math.Max(900_000L, doc.DurationUs)) with
        {
            FixedStartUs = 0L
        };

        var draft = EditDraftState.CreateInitial(doc)
            .WithTimelineClips([c1, c2], [detachedAudio]);
        Assert.False(draft.UsesImageSequence(doc));

        string outPath = Path.Combine(ws.RootDirectory, "oppo_images_with_audio.jpg");
        var res = await EditSavePipeline.SaveCopyAsync(new EditSaveRequest
        {
            Document = doc,
            Draft = draft,
            OutputImagePath = outPath
        }, CancellationToken.None);

        Assert.True(File.Exists(res.OutputImagePath));
        string outVideo = await ExtractEmbeddedVideoAsync(res.OutputImagePath, ws.RootDirectory);
        VideoFacts probed = await NativeMediaService.ProbeVideoAsync(outVideo, CancellationToken.None);
        Assert.True(probed.HasAudio, "Detached audio must be preserved when all video clips are replaced with external images.");
        Assert.InRange(probed.DurationSeconds, 0.75, 1.15);

        await ws.AssertSourceUnmodifiedAsync(doc.PrimaryPath, srcHash);
    }

    // ══════════════════════════════════════════════════════════════
    //  4. TimelineProjection & TimelineMath bug fixes
    // ══════════════════════════════════════════════════════════════

    [Fact]
    public void TimelineVideoClip_EqualsAndHashCode_IncludeOccurrenceIdAndExternalFrameStartUs()
    {
        Guid id = Guid.NewGuid();
        Guid occ1 = Guid.NewGuid();
        Guid occ2 = Guid.NewGuid();

        var a = TimelineVideoClip.CreateExternalVideo("a.mp4", 1_000_000L, clipId: id) with
        {
            OccurrenceId = occ1,
            ExternalFrameStartUs = [0L, 33_333L, 66_666L]
        };
        var aCopy = a with
        {
            ExternalFrameStartUs = [0L, 33_333L, 66_666L]
        };
        var diffOcc = a with { OccurrenceId = occ2 };
        var diffFrames = a with { ExternalFrameStartUs = [0L, 40_000L, 80_000L] };

        Assert.Equal(a, aCopy);
        Assert.Equal(a.GetHashCode(), aCopy.GetHashCode());
        Assert.NotEqual(a, diffOcc);
        Assert.NotEqual(a, diffFrames);
    }

    [Fact]
    public void TimelineProjection_Build_DoesNotThrowOnDuplicateClipId()
    {
        Guid dup = Guid.NewGuid();
        var v1 = TimelineVideoClip.CreateSource(0, 500_000, 1_000_000, clipId: dup);
        var v2 = TimelineVideoClip.CreateSource(500_000, 1_000_000, 1_000_000, clipId: dup);

        var proj = TimelineProjection.Build([v1, v2], []);
        Assert.Equal(2, proj.VideoClips.Count);
        Assert.Equal(1_000_000L, proj.EffectiveVideoDurationUs);
    }

    [Fact]
    public void SplitAt_AudioUnlinked_DetachesOwnedAudioAtExactTimelineStartWithoutJumpingToZero()
    {
        var (v, a) = TimelineProjection.CreateDefaultClips(3_000_000L, hasAudio: true);
        var s1 = TimelineProjection.SplitAt(v, a, 1_000_000L, isAudioLinked: true);
        Assert.Equal(2, s1.VideoClips.Count);
        Assert.Equal(2, s1.AudioClips.Count);

        // Split the SECOND video clip [1s..3s] at 2.0s with isAudioLinked: false!
        // Audio clip 1 was linked to s1.VideoClips[1] (which starts at 1.0s).
        var s2 = TimelineProjection.SplitAt(s1.VideoClips, s1.AudioClips, 2_000_000L, isAudioLinked: false);
        Assert.True(s2.Changed);
        Assert.Equal(3, s2.VideoClips.Count);

        var proj = TimelineProjection.Build(s2.VideoClips, s2.AudioClips);
        // Zero dangling LinkedVideoClipId
        foreach (var audio in s2.AudioClips)
        {
            if (audio.LinkedVideoClipId is Guid owner)
                Assert.NotNull(proj.FindVideoClip(owner));
        }

        // Audio clip 1 must remain anchored at 1_000_000L, NEVER jumping back to 0!
        var audio1 = proj.FindAudioClip(s1.AudioClips[1].ClipId);
        Assert.NotNull(audio1);
        Assert.Null(audio1!.Value.Clip.LinkedVideoClipId);
        Assert.Equal(1_000_000L, audio1.Value.Clip.FixedStartUs);
        Assert.Equal(1_000_000L, audio1.Value.TimelineStartUs);
    }

    [Fact]
    public void SplitAt_StaticAndRetimedClips_ProduceDistinctOccurrenceIdAndClearOriginalSpan()
    {
        var img = TimelineVideoClip.CreateExternalImage("pic.png", 1_000_000L);
        var splitStatic = TimelineProjection.SplitAt([img], [], 400_000L, isAudioLinked: false);
        Assert.True(splitStatic.Changed);
        Assert.Equal(2, splitStatic.VideoClips.Count);
        Assert.NotEqual(splitStatic.VideoClips[0].OccurrenceId, splitStatic.VideoClips[1].OccurrenceId);
        Assert.Equal(0L, splitStatic.VideoClips[0].SourceStartUs);
        Assert.Equal(400_000L, splitStatic.VideoClips[0].SourceEndUs);
        Assert.Equal(0L, splitStatic.VideoClips[1].SourceStartUs);
        Assert.Equal(600_000L, splitStatic.VideoClips[1].SourceEndUs);

        // Retimed frame stretched from 40ms to 400ms, then split at 200ms
        var src = TimelineVideoClip.CreateSource(0, 40_000L, 200_000L);
        var retimed = TimelineProjection.WithPictureDuration(src, 400_000L, sourceIndex: 0);
        Assert.True(retimed.HasCustomTime);
        var splitRetimed = TimelineProjection.SplitAt([retimed], [], 200_000L, isAudioLinked: false);
        Assert.True(splitRetimed.Changed);
        Assert.NotEqual(splitRetimed.VideoClips[0].OccurrenceId, splitRetimed.VideoClips[1].OccurrenceId);
        Assert.All(splitRetimed.VideoClips, c => Assert.Null(c.Original));
    }

    [Fact]
    public void RippleDeleteAudioClips_CapturesPlacementBeforeRemoval()
    {
        var (v, a) = TimelineProjection.CreateDefaultClips(3_000_000L, hasAudio: true);
        var s1 = TimelineProjection.SplitAt(v, a, 1_000_000L, isAudioLinked: true);
        var s2 = TimelineProjection.SplitAt(s1.VideoClips, s1.AudioClips, 2_000_000L, isAudioLinked: true);
        // Unlink all audio clips so they can be deleted independently
        var unlinked = TimelineProjection.UnlinkClips(
            s2.VideoClips, s2.AudioClips,
            new HashSet<Guid>(s2.VideoClips.Select(c => c.ClipId)),
            new HashSet<Guid>(), null, null);
        // Re-split detached audio into 3 clips at 1s and 2s
        var aSplit1 = TimelineProjection.SplitAt(unlinked.VideoClips, unlinked.AudioClips, 1_000_000L, false, unlinked.AudioClips[0].ClipId);
        var aSplit2 = TimelineProjection.SplitAt(aSplit1.VideoClips, aSplit1.AudioClips, 2_000_000L, false, aSplit1.AudioClips[1].ClipId);
        // Clear FixedStartUs on clip 2 to verify RippleDeleteAudioClips captures placement before removing clip 0
        var strippedPlacement = aSplit2.AudioClips.SetItem(2, aSplit2.AudioClips[2] with { FixedStartUs = null });

        var deleted = TimelineProjection.RippleDeleteAudioClips(
            aSplit2.VideoClips, strippedPlacement, new HashSet<Guid> { strippedPlacement[0].ClipId });

        Assert.True(deleted.Changed);
        var proj = TimelineProjection.Build(deleted.VideoClips, deleted.AudioClips);
        // Clip 2 must stay anchored at 2_000_000L instead of collapsing leftward!
        var tail = proj.FindAudioClip(aSplit2.AudioClips[2].ClipId);
        Assert.NotNull(tail);
        Assert.Equal(2_000_000L, tail!.Value.TimelineStartUs);
    }

    [Fact]
    public void RetimePictures_ClampsOutOfBoundsFocus_ComputesPostClampPlayhead_AndPreservesStaticSourceStartZero()
    {
        long[] pts = [0L, 40_000L, 80_000L, 120_000L];
        var src = TimelineVideoClip.CreateSource(0L, 160_000L, 160_000L);
        var slices = TimelineProjection.Build([src], []).ComputeEffectiveFrameSlices(pts, 160_000L, 25.0);

        // Out-of-bounds focus (99 -> clamped to 3) + out-of-range target duration (100us -> clamped to MinPictureUs=1_000us)
        var retimed = TimelineProjection.RetimePictures(
            [src], [], slices,
            new Dictionary<int, long> { [0] = 100L, [1] = 20_000_000L },
            focus: 99,
            restore: false);

        Assert.True(retimed.Changed);
        // Slice 0: 40_000 -> 1_000 (delta = -39_000)
        // Slice 1: 40_000 -> 10_000_000 (delta = +9_960_000)
        // Slice 3 original start = 120_000 -> expected focus time = 120_000 - 39_000 + 9_960_000 = 10_041_000
        Assert.Equal(10_041_000L, retimed.NextPlayheadTimelineUs);

        // Restore with a mix of modified slice [0] and unmodified slice [2] -> skipped slice [2] must NOT pollute focus time!
        var retimedSlices = TimelineProjection.Build(retimed.VideoClips, []).ComputeEffectiveFrameSlices(pts, 160_000L, 25.0);
        var restored = TimelineProjection.RetimePictures(
            retimed.VideoClips, [], retimedSlices,
            new Dictionary<int, long> { [0] = 40_000L, [2] = 999_999L },
            focus: 3,
            restore: true);

        Assert.True(restored.Changed);
        // Slice 0 restored: 1_000 -> 40_000 (+39_000). Slice 2 was unmodified so skipped!
        // Slice 3 before restore was at 10_041_000 -> after restore should be 10_080_000!
        Assert.Equal(10_080_000L, restored.NextPlayheadTimelineUs);

        // Static clip sub-slice keeps SourceStartUs == 0 invariant
        var staticClip = TimelineVideoClip.CreateExternalImage("still.png", 400_000L);
        var staticSlices = new (long, long, int, int)[] { (0L, 200_000L, -1, 0), (200_000L, 400_000L, -1, 0) };
        var retimedStatic = TimelineProjection.RetimePictures(
            [staticClip], [], staticSlices, new Dictionary<int, long> { [1] = 300_000L }, focus: 1, restore: false);
        Assert.True(retimedStatic.Changed);
        Assert.All(retimedStatic.VideoClips, c => Assert.Equal(0L, c.SourceStartUs));
    }

    [Fact]
    public void HasConflictingAudioPlacement_IgnoresOverlapsBeyondEffectiveVideoEnd()
    {
        var video = ImmutableList.Create(TimelineVideoClip.CreateSource(0, 1_000_000L, 1_000_000L));
        var a0 = TimelineAudioClip.CreateSource(0, 1_000_000L, 3_000_000L) with { FixedStartUs = 0L };
        var tail1 = TimelineAudioClip.CreateSource(1_000_000L, 2_000_000L, 3_000_000L) with { FixedStartUs = 1_200_000L };
        var tail2 = TimelineAudioClip.CreateSource(1_500_000L, 2_500_000L, 3_000_000L) with { FixedStartUs = 1_500_000L };

        // Overlap strictly past 1_000_000L video end is ignored
        var projTailOverlap = TimelineProjection.Build(video, [a0, tail1, tail2]);
        Assert.False(projTailOverlap.HasConflictingAudioPlacement());

        // Overlap intersecting [0, 1_000_000L) MUST still be detected
        var inRangeOverlap = TimelineAudioClip.CreateSource(0, 800_000L, 3_000_000L) with { FixedStartUs = 500_000L };
        var projInRange = TimelineProjection.Build(video, [a0, inRangeOverlap]);
        Assert.True(projInRange.HasConflictingAudioPlacement());
    }

    [Fact]
    public void TimelineMath_BinarySearchRulerAndScrollHelpers_WorkDeterministically()
    {
        long[] pts = [0L, 33_333L, 66_666L, 100_000L, 150_000L];
        Assert.Equal(-1, TimelineMath.FindNearestFrameIndex(Array.Empty<long>(), 10_000L));
        Assert.Equal(0, TimelineMath.FindNearestFrameIndex(pts, -100L));
        Assert.Equal(2, TimelineMath.FindNearestFrameIndex(pts, 65_000L));
        Assert.Equal(4, TimelineMath.FindNearestFrameIndex(pts, 999_999L));
        // Exact tie favors earlier index
        Assert.Equal(3, TimelineMath.FindNearestFrameIndex(pts, 125_000L));

        Assert.Equal(-1, TimelineMath.FindContainingFrameIndex(Array.Empty<long>(), 0L));
        Assert.Equal(0, TimelineMath.FindContainingFrameIndex(pts, 0L));
        Assert.Equal(1, TimelineMath.FindContainingFrameIndex(pts, 50_000L));
        Assert.Equal(4, TimelineMath.FindContainingFrameIndex(pts, 150_000L));

        Assert.Equal(500_000L, TimelineMath.ComputeRulerMajorStepUs(pixelsPerUs: 0.0002, minLabelGapPx: 76.0));
        Assert.Equal(200_000L, TimelineMath.ComputeRulerMajorStepUs(pixelsPerUs: 0.0005, minLabelGapPx: 76.0));

        Assert.Equal(464.0, TimelineMath.ComputePlaybackPageScrollOffset(0.0, 500.0, 2000.0, 500.0));
        Assert.Equal(276.0, TimelineMath.ComputeMinimalRevealScrollOffset(0.0, 500.0, 300.0, 752.0, 2000.0));
    }

    // ══════════════════════════════════════════════════════════════
    //  5. Asset enumeration, validation, relink, overwrite guard, CLI hardening
    // ══════════════════════════════════════════════════════════════

    [Fact]
    public void EnumerateValidateRelinkAndOverwriteGuard_CoverHeldImageFrameImageAudioAssetAndFreezeClip()
    {
        using var ws = new TestFixtureWorkspace();
        string held = WriteSolidBmp(Path.Combine(ws.RootDirectory, "held.bmp"), 32, 32, 10, 20, 30);
        string heldMoved = WriteSolidBmp(Path.Combine(ws.RootDirectory, "held_moved.bmp"), 32, 32, 10, 20, 30);
        string frameImg = WriteSolidBmp(Path.Combine(ws.RootDirectory, "frame_override.bmp"), 32, 32, 80, 120, 160);
        string extAudio = Path.Combine(ws.RootDirectory, "bgm.mp4");
        File.WriteAllBytes(extAudio, [0x00, 0x00, 0x00, 0x18]);
        string docImg = WriteSolidBmp(Path.Combine(ws.RootDirectory, "doc.bmp"), 32, 32, 40, 50, 60);

        var doc = EditDocument.FromPhoto(docImg, 32, 32, ImageContainer.Unknown);
        var videoClip = TimelineVideoClip.CreateExternalVideo(extAudio, 1_000_000L) with { HeldImagePath = held };
        var frameClip = TimelineVideoClip.CreateSource(0, 33_333L, 1_000_000L) with { FrameImagePath = frameImg };
        var freezeClip = TimelineVideoClip.CreateFreezeFrame(0, 100_000L);
        var audioClip = TimelineAudioClip.CreateSource(0, 1_000_000L, 1_000_000L) with { AssetPath = extAudio };

        var draft = EditDraftState.CreateInitial(doc)
            .WithTimelineClips([videoClip, frameClip, freezeClip], [audioClip]);

        // ValidateAssets MUST succeed with freeze clips (null AssetPath) and real assets
        draft.ValidateAssets(doc);

        // SourceFileOverwriteGuard MUST protect HeldImagePath, FrameImagePath, and AudioClips.AssetPath
        var protectedPaths = SourceFileOverwriteGuard.CollectProtectedSourcePaths(doc, draft);
        Assert.Contains(held, protectedPaths, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(frameImg, protectedPaths, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(extAudio, protectedPaths, StringComparer.OrdinalIgnoreCase);

        // RelinkAsset MUST relink HeldImagePath
        var relinked = draft.RelinkAsset(held, heldMoved);
        Assert.Equal(heldMoved, relinked.VideoClips[0].HeldImagePath);

        // Missing HeldImagePath, FrameImagePath, or AudioClips.AssetPath MUST fail ValidateAssets
        string missing = Path.Combine(ws.RootDirectory, "does_not_exist.png");
        var badHeld = draft.RelinkAsset(held, missing);
        Assert.Throws<FileNotFoundException>(() => badHeld.ValidateAssets(doc));

        var badFrame = draft.RelinkAsset(frameImg, missing);
        Assert.Throws<FileNotFoundException>(() => badFrame.ValidateAssets(doc));

        var badAudio = draft with { AudioClips = [audioClip with { AssetPath = missing }] };
        Assert.Throws<FileNotFoundException>(() => badAudio.ValidateAssets(doc));
    }

    [Fact]
    public async Task CoverInputResolver_RejectsEmptyAndTooManyArguments()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => CoverInputResolver.ResolveAsync([], CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            CoverInputResolver.ResolveAsync(["a.jpg", "b.mp4", "c.jpg"], CancellationToken.None));
    }

    [Fact]
    public void OutputProfileResolver_PreservesHuaweiAndHonorHevcCodec()
    {
        var huaweiHevc = OutputProfileResolver.TryMapKeepOriginal(
            SourceProtocol.HuaweiMovingPhoto, ImageContainer.Heic, VideoContainer.Mp4, VideoCodec.Hevc);
        Assert.NotNull(huaweiHevc);
        Assert.Equal(OutputMediaFormat.HeicMp4Hevc, huaweiHevc!.Value.Profile.Format);

        var honorHevc = OutputProfileResolver.TryMapKeepOriginal(
            SourceProtocol.HonorMovingPhoto, ImageContainer.Heic, VideoContainer.Mp4, VideoCodec.Hevc);
        Assert.NotNull(honorHevc);
        Assert.Equal(OutputMediaFormat.HeicMp4Hevc, honorHevc!.Value.Profile.Format);
        Assert.Equal(HuaweiTargetVariant.HonorV2, honorHevc.Value.Options.HuaweiVariant);
    }

    [Fact]
    public async Task CoverChangeService_BlocksNtfsHardLinkOverwriteOfSource()
    {
        using var ws = new TestFixtureWorkspace();
        string src = Path.Combine(ws.RootDirectory, "src.jpg");
        string hardLink = Path.Combine(ws.RootDirectory, "hardlink_alias.jpg");
        byte[] sentinel = [0xFF, 0xD8, 0xFF, 0xD9];
        await File.WriteAllBytesAsync(src, sentinel);
        Assert.True(CreateHardLinkW(hardLink, src, nint.Zero), "Failed to create NTFS hard link for overwrite test.");

        await Assert.ThrowsAsync<InvalidOperationException>(() => CoverChangeService.ChangeCoverAsync(new CoverChangeRequest
        {
            ImagePath = src,
            LivePhotoType = LivePhotoType.SingleFileJpeg,
            Protocol = LivePhotoProtocolType.OPPO,
            TimestampUs = 0,
            OutputImagePath = hardLink,
            OverwriteExisting = true
        }, CancellationToken.None));

        Assert.Equal(sentinel, await File.ReadAllBytesAsync(src));
    }

    // ══════════════════════════════════════════════════════════════
    //  6. Real-sample End-to-End EDL + Mixed-Timeline CoverCrop + Lossless Privacy + 3-Date Sync
    // ══════════════════════════════════════════════════════════════

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task SaveCopyAsync_MixedTimelineEdl_HonorsCoverCropVsContainLetterbox_SplitDeleteMuteAndFrameImage()
    {
        using var ws = new TestFixtureWorkspace();
        var doc = await OpenSampleDocumentAsync("oppo.jpg");
        string srcHash = await ws.ComputeFileSha256Async(doc.PrimaryPath);

        string origVideoPath = await ExtractEmbeddedVideoAsync(doc.PrimaryPath, ws.RootDirectory);
        VideoFacts origVideo = await NativeMediaService.ProbeVideoAsync(origVideoPath, CancellationToken.None);
        long durUs = (long)Math.Round(origVideo.DurationSeconds * 1_000_000.0);
        Assert.True(durUs >= 1_000_000L);

        // Create a tall portrait bright-red BMP (aspect 1:3) so ContainLetterbox adds black pillars
        // while CoverCrop fills the entire landscape canvas with bright red!
        string tallRed = WriteSolidBmp(Path.Combine(ws.RootDirectory, "tall_red.bmp"), 120, 360, 240, 20, 20);
        string blueReplacement = WriteSolidBmp(Path.Combine(ws.RootDirectory, "blue_frame.bmp"), 320, 240, 20, 40, 240);

        // Build EDL: split, ripple delete middle segment, mute first audio clip, insert tallRed, replace a clip with FrameImagePath
        var (v0, a0) = TimelineProjection.CreateDefaultClips(durUs, hasAudio: true);
        var s1 = TimelineProjection.SplitAt(v0, a0, 300_000L, isAudioLinked: true);
        var s2 = TimelineProjection.SplitAt(s1.VideoClips, s1.AudioClips, 700_000L, isAudioLinked: true);
        var delMid = TimelineProjection.RippleDeleteVideoClip(s2.VideoClips, s2.AudioClips, s2.VideoClips[1].ClipId, isAudioLinked: true);
        var mutedFirst = TimelineProjection.ToggleMuteAudioClip(delMid.AudioClips, delMid.AudioClips[0].ClipId);
        var imgClip = TimelineVideoClip.CreateExternalImage(tallRed, 400_000L);
        var inserted = TimelineProjection.InsertStaticClipAt(delMid.VideoClips, mutedFirst, 0L, imgClip, isAudioLinked: true);
        // Also exercise FrameImagePath on the last video clip (trimmed to a short slice)
        var lastIdx = inserted.VideoClips.Count - 1;
        var withFrameImage = inserted.VideoClips.SetItem(lastIdx, inserted.VideoClips[lastIdx] with
        {
            SourceEndUs = Math.Min(inserted.VideoClips[lastIdx].SourceEndUs, inserted.VideoClips[lastIdx].SourceStartUs + 150_000L),
            FrameImagePath = blueReplacement
        });

        var letterboxDraft = EditDraftState.CreateInitial(doc)
            .WithTimelineClips(withFrameImage, inserted.AudioClips)
            .WithCanvasFitMode(SequenceCanvasFitMode.ContainLetterbox);
        var coverCropDraft = letterboxDraft.WithCanvasFitMode(SequenceCanvasFitMode.CoverCrop);

        // Compile check: clip EDL compiles with zero legacy trim offsets and forwards FitMode!
        var compiledCrop = TimelineEdlCompiler.Compile(
            coverCropDraft,
            VideoContainer.Mp4, VideoCodec.H264, preferHardware: false);
        Assert.Equal(0L, compiledCrop.VideoOptions.TrimStartUs);
        Assert.Equal(0L, compiledCrop.VideoOptions.TrimEndUs);
        Assert.Equal(1u, compiledCrop.VideoOptions.FitMode);

        string outLetterbox = Path.Combine(ws.RootDirectory, "mixed_letterbox.jpg");
        string outCrop = Path.Combine(ws.RootDirectory, "mixed_covercrop.jpg");

        var resLetterbox = await EditSavePipeline.SaveCopyAsync(new EditSaveRequest
        {
            Document = doc, Draft = letterboxDraft, OutputImagePath = outLetterbox
        }, CancellationToken.None);
        var resCrop = await EditSavePipeline.SaveCopyAsync(new EditSaveRequest
        {
            Document = doc, Draft = coverCropDraft, OutputImagePath = outCrop
        }, CancellationToken.None);

        string vidLetterbox = await ExtractEmbeddedVideoAsync(resLetterbox.OutputImagePath, ws.RootDirectory);
        string vidCrop = await ExtractEmbeddedVideoAsync(resCrop.OutputImagePath, ws.RootDirectory);

        // Extract frame 0 (which is the inserted tall_red image!) from both outputs and verify corner pixels differ!
        string frameLetterbox = Path.Combine(ws.RootDirectory, "f0_letterbox.jpg");
        string frameCrop = Path.Combine(ws.RootDirectory, "f0_crop.jpg");
        Assert.True((await NativeMediaService.TryExtractVideoFrameAsync(
            vidLetterbox, frameLetterbox, ImageContainer.Jpeg, 0L, 0, token: CancellationToken.None)).Succeeded);
        Assert.True((await NativeMediaService.TryExtractVideoFrameAsync(
            vidCrop, frameCrop, ImageContainer.Jpeg, 0L, 0, token: CancellationToken.None)).Succeeded);

        using var imgLb = new MagickImage(frameLetterbox);
        using var imgCr = new MagickImage(frameCrop);
        imgLb.AutoOrient();
        imgCr.AutoOrient();

        // Sample far-left edge pixel (x = 8, y = mid) — black pillar in letterbox vs bright red in CoverCrop!
        int sampleX = Math.Min(8, (int)imgLb.Width / 10);
        int sampleY = (int)imgLb.Height / 2;
        var lbPx = imgLb.GetPixels().GetPixel(sampleX, sampleY).ToColor()!;
        var crPx = imgCr.GetPixels().GetPixel(sampleX, sampleY).ToColor()!;
        double lbR = lbPx.R / (double)Quantum.Max;
        double crR = crPx.R / (double)Quantum.Max;

        Assert.True(lbR < 0.15, $"Expected dark letterbox pillar at ({sampleX},{sampleY}), got R={lbR:F3}");
        Assert.True(crR > 0.65, $"Expected bright red CoverCrop fill at ({sampleX},{sampleY}), got R={crR:F3}");

        await ws.AssertSourceUnmodifiedAsync(doc.PrimaryPath, srcHash);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task SaveCopyAsync_LosslessPrivacyStripAndThreeDateSync_PreservesHeicGainMapAndStripsAppleMovCameraKeys()
    {
        using var ws = new TestFixtureWorkspace();
        var doc = await OpenSampleDocumentAsync("苹果双文件.HEIC", "苹果双文件.MOV");
        string srcPhotoHash = await ws.ComputeFileSha256Async(doc.PrimaryPath);
        string srcVideoHash = await ws.ComputeFileSha256Async(doc.MotionPath!);

        var (_, _, srcAux) = W3NativeHeif.Enumerate(await File.ReadAllBytesAsync(doc.PrimaryPath));
        Assert.NotEmpty(srcAux);

        var captureTime = new DateTime(2026, 7, 15, 18, 30, 45, DateTimeKind.Unspecified);
        var draft = EditDraftState.CreateInitial(doc)
            .WithMetadataChanges(captureTime, stripGps: true, stripCamera: true);

        string outHeic = Path.Combine(ws.RootDirectory, "apple_lossless_privacy.heic");
        var saved = await EditSavePipeline.SaveCopyAsync(new EditSaveRequest
        {
            Document = doc,
            Draft = draft,
            OutputImagePath = outHeic
        }, CancellationToken.None);

        Assert.True(File.Exists(saved.OutputImagePath));
        Assert.NotNull(saved.OutputVideoPath);
        Assert.True(File.Exists(saved.OutputVideoPath!));

        // 1. GainMap / auxiliary items MUST be preserved (proving zero lossy pixel re-encoding!)
        var reinspected = await new SourceInspector().InspectAsync(saved.OutputImagePath, saved.OutputVideoPath, CancellationToken.None);
        Assert.Equal(SourceProtocol.AppleLivePhoto, reinspected.Protocol);
        Assert.True(reinspected.GainMap?.IsPresent == true, "Lossless privacy strip on HEIC must preserve GainMap!");
        var (outGraph, outErr, outAux) = W3NativeHeif.Enumerate(await File.ReadAllBytesAsync(saved.OutputImagePath));
        Assert.True(outGraph == NativeResult.Ok, outErr);
        Assert.NotEmpty(outAux);

        // 2. Photo EXIF: zero GPS, zero Make/Model/Lens/Software, AND all 3 EXIF dates synced!
        using (var img = new MagickImage(saved.OutputImagePath))
        {
            IExifProfile exif = Assert.IsAssignableFrom<IExifProfile>(img.GetExifProfile());
            Assert.Null(exif.GetValue(ExifTag.Make));
            Assert.Null(exif.GetValue(ExifTag.Model));
            Assert.Null(exif.GetValue(ExifTag.LensMake));
            Assert.Null(exif.GetValue(ExifTag.LensModel));
            Assert.Null(exif.GetValue(ExifTag.Software));
            Assert.Null(exif.GetValue(ExifTag.HostComputer));
            Assert.Null(exif.GetValue(ExifTag.GPSIFDOffset));
            Assert.Null(exif.GetValue(ExifTag.GPSLatitude));
            Assert.Null(exif.GetValue(ExifTag.GPSLongitude));
            Assert.Null(exif.GetValue(ExifTag.GPSAltitude));
            Assert.Null(exif.GetValue(ExifTag.GPSTimestamp));
            Assert.Null(exif.GetValue(ExifTag.GPSDateStamp));
            Assert.Equal("2026:07:15 18:30:45", exif.GetValue(ExifTag.DateTime)?.Value);
            Assert.Equal("2026:07:15 18:30:45", exif.GetValue(ExifTag.DateTimeOriginal)?.Value);
            Assert.Equal("2026:07:15 18:30:45", exif.GetValue(ExifTag.DateTimeDigitized)?.Value);
        }

        // 3. Verify EditPhotoMetadataService.ApplyMotionAsync directly strips make/model/software from source MOV
        using (var motionWs = LivePhotoBox.Media.Workspace.MediaWorkspace.TryCreate(CancellationToken.None).Workspace!)
        {
            var directMotionEdit = await EditPhotoMetadataService.ApplyMotionAsync(
                doc.MotionPath!, doc.PrimaryPath, doc, draft, motionWs, CancellationToken.None);
            Assert.True(directMotionEdit.CameraModelStripped);
            string directMovAscii = Encoding.Latin1.GetString(await File.ReadAllBytesAsync(directMotionEdit.Path));
            Assert.DoesNotContain("com.apple.quicktime.make", directMovAscii, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("com.apple.quicktime.model", directMovAscii, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("com.apple.quicktime.software", directMovAscii, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("com.apple.quicktime.location.ISO6709", directMovAscii, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("com.apple.quicktime.location.accuracy.horizontal", directMovAscii, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("com.apple.quicktime.camera.lens_model", directMovAscii, StringComparison.OrdinalIgnoreCase);
        }

        // 4. Final rebuilt Apple Live Photo MOV: make/model/lens_model/location stripped,
        //    and capture time synced (Apple target writer emits fixed protocol compat software "17.0.2").
        byte[] movBytes = await File.ReadAllBytesAsync(saved.OutputVideoPath!);
        string movAscii = Encoding.Latin1.GetString(movBytes);
        Assert.DoesNotContain("com.apple.quicktime.make", movAscii, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("com.apple.quicktime.model", movAscii, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("com.apple.quicktime.location.accuracy.horizontal", movAscii, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("com.apple.quicktime.camera.lens_model", movAscii, StringComparison.OrdinalIgnoreCase);

        var videoMeta = await NativeMediaService.ReadEditorVideoAsync(saved.OutputVideoPath!, 0, 0, CancellationToken.None);
        Assert.NotNull(videoMeta);
        Assert.Equal(string.Empty, videoMeta!.Location);
        Assert.NotNull(videoMeta.CaptureTime);
        Assert.Equal(captureTime, videoMeta.CaptureTime!.Value.DateTime);

        await ws.AssertSourceUnmodifiedAsync(doc.PrimaryPath, srcPhotoHash);
        await ws.AssertSourceUnmodifiedAsync(doc.MotionPath!, srcVideoHash);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task SaveCopyAsync_UnifiedPrivacyStripOnJpeg_AndExternallyEditedOrDeletedExternalVideoCover_WorkEndToEnd()
    {
        using var ws = new TestFixtureWorkspace();
        var doc = await OpenSampleDocumentAsync("oppo.jpg");
        string srcHash = await ws.ComputeFileSha256Async(doc.PrimaryPath);

        // 1. Unified PhotoMetadata.WithPrivacyStrip on JPEG (without legacy StripGpsLocation/StripCameraModel flags!)
        string privacyPatch = PhotoMetadata.WithPrivacyStrip("", doc.Metadata.Photo, stripGps: true, stripCamera: true);
        var (strippedGps, strippedCam) = PhotoMetadata.HasPrivacyStripped(privacyPatch, doc.Metadata.Photo);
        Assert.True(strippedGps);
        Assert.True(strippedCam);

        var captureTime = new DateTime(2026, 8, 9, 10, 11, 12, DateTimeKind.Unspecified);
        var privacyDraft = EditDraftState.CreateInitial(doc) with
        {
            PhotoMetadataChanges = privacyPatch,
            CaptureDateTimeOverride = captureTime
        };
        Assert.True(PhotoMetadata.IsGpsStripped(privacyDraft, doc.Metadata.Photo));
        Assert.True(PhotoMetadata.IsCameraStripped(privacyDraft, doc.Metadata.Photo));

        string outPrivacyJpg = Path.Combine(ws.RootDirectory, "oppo_unified_privacy.jpg");
        var savedPrivacy = await EditSavePipeline.SaveCopyAsync(new EditSaveRequest
        {
            Document = doc,
            Draft = privacyDraft,
            OutputImagePath = outPrivacyJpg
        }, CancellationToken.None);

        using (var img = new MagickImage(savedPrivacy.OutputImagePath))
        {
            IExifProfile exif = Assert.IsAssignableFrom<IExifProfile>(img.GetExifProfile());
            Assert.Null(exif.GetValue(ExifTag.Make));
            Assert.Null(exif.GetValue(ExifTag.Model));
            Assert.Null(exif.GetValue(ExifTag.LensMake));
            Assert.Null(exif.GetValue(ExifTag.LensModel));
            Assert.Null(exif.GetValue(ExifTag.Software));
            Assert.Null(exif.GetValue(ExifTag.HostComputer));
            Assert.Null(exif.GetValue(ExifTag.GPSIFDOffset));
            Assert.Null(exif.GetValue(ExifTag.GPSLatitude));
            Assert.Null(exif.GetValue(ExifTag.GPSLongitude));
            Assert.Null(exif.GetValue(ExifTag.GPSAltitude));
            Assert.Null(exif.GetValue(ExifTag.GPSTimestamp));
            Assert.Null(exif.GetValue(ExifTag.GPSDateStamp));
            Assert.Equal("2026:08:09 10:11:12", exif.GetValue(ExifTag.DateTime)?.Value);
            Assert.Equal("2026:08:09 10:11:12", exif.GetValue(ExifTag.DateTimeOriginal)?.Value);
            Assert.Equal("2026:08:09 10:11:12", exif.GetValue(ExifTag.DateTimeDigitized)?.Value);
        }

        // 2. Per-frame EDL FrameImagePath cover: frame #2 replaced with bright-green BMP and chosen as cover via EditCoverSelection
        string brightGreen = WriteSolidBmp(Path.Combine(ws.RootDirectory, "edited_f2.bmp"), 240, 180, 20, 230, 30);
        long totalUs = Math.Max(600_000L, doc.DurationUs);
        var (baseV, baseA) = TimelineProjection.CreateDefaultClips(totalUs, hasAudio: doc.HasAudio);
        var isolatedF2 = TimelineProjection.IsolateFrame(baseV, baseA, 66_666L, 100_000L, isAudioLinked: false);
        int f2Idx = isolatedF2.VideoClips.FindIndex(c => c.ClipId == isolatedF2.NextSelectedVideoClipId);
        Assert.True(f2Idx >= 0);
        var f2Clip = isolatedF2.VideoClips[f2Idx] with { FrameImagePath = brightGreen };
        var editedCoverDraft = EditDraftState.CreateInitial(doc)
            .WithTimelineClips(isolatedF2.VideoClips.SetItem(f2Idx, f2Clip), isolatedF2.AudioClips)
            .WithCoverSelection(new EditCoverSelection
            {
                Kind = EditCoverSourceKind.TimelineFrame,
                ClipId = f2Clip.ClipId,
                OccurrenceId = f2Clip.OccurrenceId,
                ImagePath = brightGreen,
                SourceFrameIndex = 2,
                SourceUs = 66_666L,
                LinkedTimelineUs = 66_666L,
                FollowsClip = true
            });
        string outEditedCover = Path.Combine(ws.RootDirectory, "oppo_ext_edited_cover.jpg");
        var savedEditedCover = await EditSavePipeline.SaveCopyAsync(new EditSaveRequest
        {
            Document = doc,
            Draft = editedCoverDraft,
            OutputImagePath = outEditedCover
        }, CancellationToken.None);

        using (var coverImg = new MagickImage(savedEditedCover.OutputImagePath))
        {
            var center = coverImg.GetPixels().GetPixel((int)coverImg.Width / 2, (int)coverImg.Height / 2).ToColor()!;
            double g = center.G / (double)Quantum.Max;
            double r = center.R / (double)Quantum.Max;
            Assert.True(g > 0.70 && r < 0.25, $"Expected externally edited green cover pixel, got R={r:F2}, G={g:F2}");
        }

        // 3. Deleted ExternalVideo cover via CoverSelection.ExternalVideoPath (clip already removed from VideoClips)
        string extVideoPath = await ExtractEmbeddedVideoAsync(doc.PrimaryPath, ws.RootDirectory);
        string redBmp = WriteSolidBmp(Path.Combine(ws.RootDirectory, "red_seq.bmp"), 240, 180, 220, 30, 30);
        var remainingImgClip = TimelineVideoClip.CreateExternalImage(redBmp, 400_000L);
        var deletedExtCoverDraft = EditDraftState.CreateInitial(doc)
            .WithTimelineClips([remainingImgClip], [])
            .WithCoverSelection(new EditCoverSelection
            {
                Kind = EditCoverSourceKind.TimelineFrame,
                ClipId = Guid.NewGuid(), // deleted clip id no longer in VideoClips
                SourceFrameIndex = 0,
                SourceUs = 0L,
                ExternalVideoPath = extVideoPath,
                LinkedTimelineUs = null,
                FollowsClip = false
            });
        string outDeletedExtCover = Path.Combine(ws.RootDirectory, "oppo_deleted_ext_video_cover.jpg");
        var savedDeletedExt = await EditSavePipeline.SaveCopyAsync(new EditSaveRequest
        {
            Document = doc,
            Draft = deletedExtCoverDraft,
            OutputImagePath = outDeletedExtCover
        }, CancellationToken.None);
        Assert.True(File.Exists(savedDeletedExt.OutputImagePath));

        await ws.AssertSourceUnmodifiedAsync(doc.PrimaryPath, srcHash);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task SaveCopyAsync_ClampsOvershootCoverPosition_AndAllowsExternalImageCoverOnStandaloneVideo()
    {
        using var ws = new TestFixtureWorkspace();
        var oppoDoc = await OpenSampleDocumentAsync("oppo.jpg");
        string standaloneVideo = await ExtractEmbeddedVideoAsync(oppoDoc.PrimaryPath, ws.RootDirectory);
        VideoFacts vf = await NativeMediaService.ProbeVideoAsync(standaloneVideo, CancellationToken.None);
        var videoDoc = EditDocument.FromVideo(
            standaloneVideo, vf.Width, vf.Height, vf.DurationSeconds, vf.Fps, vf.Container, vf.Codec, vf.HasAudio);

        string coverBmp = WriteSolidBmp(Path.Combine(ws.RootDirectory, "cover.bmp"), 240, 180, 30, 200, 80);
        var imgClip = TimelineVideoClip.CreateExternalImage(coverBmp, 400_000L);
        var vidClip = TimelineVideoClip.CreateSource(0, 400_000L, videoDoc.DurationUs);

        // Standalone video using an inserted ExternalImage clip as cover + intentionally overshooting CoverSelection.LinkedTimelineUs
        var draft = EditDraftState.CreateInitial(videoDoc)
            .WithTimelineClips([vidClip, imgClip], [])
            .WithCoverSelection(new EditCoverSelection
            {
                Kind = EditCoverSourceKind.TimelineFrame,
                ClipId = imgClip.ClipId,
                ImagePath = coverBmp,
                LinkedTimelineUs = 99_000_000L,
                FollowsClip = false
            });

        string outPath = Path.Combine(ws.RootDirectory, "standalone_with_img_cover.jpg");
        var res = await EditSavePipeline.SaveCopyAsync(new EditSaveRequest
        {
            Document = videoDoc,
            Draft = draft,
            OutputImagePath = outPath
        }, CancellationToken.None);

        Assert.True(File.Exists(res.OutputImagePath));
        Assert.NotNull(res.AppliedKeyPhotoTimestampUs);
        Assert.True(res.AppliedKeyPhotoTimestampUs!.Value < 1_000_000L,
            $"Overshoot cover timestamp must be clamped within edited video duration, got {res.AppliedKeyPhotoTimestampUs}.");
    }

    // ══════════════════════════════════════════════════════════════
    //  7. Wave 6.4 Acceptance Bug-Fix Regression Tests
    // ══════════════════════════════════════════════════════════════

    [Fact]
    public void EditDocument_DualFile_HasEmbeddedMotionVideoIsFalse_EvenWithPositiveMotionVideoByteLength()
    {
        var dualViaFactory = EditDocument.FromLivePhoto(
            primaryPath: @"C:\LivePhotos\IMG_0001.HEIC",
            motionPath: @"C:\LivePhotos\IMG_0001.MOV",
            livePhotoType: LivePhotoType.DualFile,
            protocol: LivePhotoProtocolType.Apple,
            sourceProtocol: SourceProtocol.AppleLivePhoto,
            pairState: EditPairState.Complete,
            motionVideoByteOffset: 0,
            motionVideoByteLength: 2_782_940);
        Assert.False(dualViaFactory.HasEmbeddedMotionVideo);

        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.AppleLivePhoto,
            PrimaryImage = new ImageFacts { IsPresent = true, Width = 4032, Height = 3024, Container = ImageContainer.Heic },
            MotionVideo = new VideoFacts
            {
                IsPresent = true,
                Width = 1920,
                Height = 1440,
                ByteOffset = 0,
                ByteLength = 2_782_940,
                DurationSeconds = 1.9,
                Container = VideoContainer.Mov,
                Codec = VideoCodec.Hevc
            }
        };
        var dualViaMapper = EditDocumentMapper.FromInspectedFacts(
            @"C:\LivePhotos\IMG_0001.HEIC",
            @"C:\LivePhotos\IMG_0001.MOV",
            LivePhotoType.DualFile,
            EditPairState.Complete,
            facts);
        Assert.False(dualViaMapper.HasEmbeddedMotionVideo);

        var singleFileHeic = EditDocument.FromLivePhoto(
            primaryPath: @"C:\LivePhotos\MVIMG.HEIC",
            motionPath: null,
            livePhotoType: LivePhotoType.SingleFileHeic,
            protocol: LivePhotoProtocolType.GoogleV2,
            sourceProtocol: SourceProtocol.GoogleMotionPhotoV2,
            motionVideoByteOffset: 2_800_000,
            motionVideoByteLength: 1_500_000);
        Assert.True(singleFileHeic.HasEmbeddedMotionVideo);

        var standaloneVideo = EditDocument.FromVideo(
            @"C:\Videos\clip.mov", 1920, 1080, 2.0, 30.0, VideoContainer.Mov, VideoCodec.Hevc) with
        {
            MotionVideoByteLength = 2_782_940
        };
        Assert.False(standaloneVideo.HasEmbeddedMotionVideo);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task SaveCopyAsync_SamsungMotionPhotoHeic_CaptureDateAndLosslessPrivacyStrip_PassesVerificationAndStripsAllLeaks()
    {
        using var ws = new TestFixtureWorkspace();
        var doc = await OpenSampleDocumentAsync("苹果双文件.HEIC", "苹果双文件.MOV");
        Assert.False(doc.HasEmbeddedMotionVideo);
        string srcPhotoHash = await ws.ComputeFileSha256Async(doc.PrimaryPath);
        string srcVideoHash = await ws.ComputeFileSha256Async(doc.MotionPath!);

        // Verify disabled Google V2 HEIC smoothly falls back to JPEG+MP4 for HEIC sources.
        var gv2FallbackProfile = EditSavePipeline.ResolveEffectiveOutputProfile(
            doc, EditDraftState.CreateInitial(doc).WithTargetOutput(TargetProtocol.GoogleMotionPhotoV2, null));
        Assert.Equal(TargetProtocol.GoogleMotionPhotoV2, gv2FallbackProfile.TargetProtocol);
        Assert.Equal(OutputMediaFormat.JpegMp4, gv2FallbackProfile.Format);
        Assert.Equal(".jpg", EditSavePipeline.GetRecommendedOutputExtension(gv2FallbackProfile), ignoreCase: true);

        var captureTime = new DateTime(2024, 6, 15, 12, 34, 56, DateTimeKind.Unspecified);
        string privacyPatch = PhotoMetadata.WithPrivacyStrip("", doc.Metadata.Photo, stripGps: true, stripCamera: true);
        var samsungHeicDraft = (EditDraftState.CreateInitial(doc) with
        {
            PhotoMetadataChanges = privacyPatch,
            CaptureDateTimeOverride = captureTime
        }).WithTargetOutput(TargetProtocol.SamsungMotionPhoto, OutputMediaFormat.HeicMp4);

        var profile = EditSavePipeline.ResolveEffectiveOutputProfile(doc, samsungHeicDraft);
        string ext = EditSavePipeline.GetRecommendedOutputExtension(profile);
        Assert.Equal(".heic", ext, ignoreCase: true);

        string outPath = Path.Combine(ws.RootDirectory, "apple_as_samsung" + ext);
        var saved = await EditSavePipeline.SaveCopyAsync(new EditSaveRequest
        {
            Document = doc,
            Draft = samsungHeicDraft,
            OutputImagePath = outPath
        }, CancellationToken.None);

        Assert.True(File.Exists(saved.OutputImagePath));

        // 1. SourceInspector confirms valid SamsungMotionPhotoHeic with mpvd + sefd
        var inspected = await new SourceInspector().InspectAsync(saved.OutputImagePath, null, CancellationToken.None);
        Assert.Equal(SourceProtocol.SamsungMotionPhotoHeic, inspected.Protocol);

        // 2. Native read_photo_tags cleanly reads back the edited capture time from the mpvd-extended HEIC
        var readBack = await NativeMediaService.ReadPhotoMetadataAsync(saved.OutputImagePath, CancellationToken.None);
        Assert.NotNull(readBack);
        Assert.Equal(captureTime, readBack!.CaptureTime);

        // 3. MagickImage EXIF confirms 3 dates synced and zero Make/Model/Lens/Software/HostComputer/GPS
        using (var img = new MagickImage(saved.OutputImagePath))
        {
            IExifProfile exif = Assert.IsAssignableFrom<IExifProfile>(img.GetExifProfile());
            Assert.Null(exif.GetValue(ExifTag.Make));
            Assert.Null(exif.GetValue(ExifTag.Model));
            Assert.Null(exif.GetValue(ExifTag.LensMake));
            Assert.Null(exif.GetValue(ExifTag.LensModel));
            Assert.Null(exif.GetValue(ExifTag.Software));
            Assert.Null(exif.GetValue(ExifTag.HostComputer));
            Assert.Null(exif.GetValue(ExifTag.GPSIFDOffset));
            Assert.Null(exif.GetValue(ExifTag.GPSLatitude));
            Assert.Null(exif.GetValue(ExifTag.GPSLongitude));
            Assert.Equal("2024:06:15 12:34:56", exif.GetValue(ExifTag.DateTime)?.Value);
            Assert.Equal("2024:06:15 12:34:56", exif.GetValue(ExifTag.DateTimeOriginal)?.Value);
            Assert.Equal("2024:06:15 12:34:56", exif.GetValue(ExifTag.DateTimeDigitized)?.Value);
        }

        // 4. Embedded motion video inside Samsung HEIC has zero LocationAccuracyHorizontal & zero VideoKeys:LensModel
        string embeddedVideoPath = await ExtractEmbeddedVideoAsync(saved.OutputImagePath, ws.RootDirectory);
        string videoAscii = Encoding.Latin1.GetString(await File.ReadAllBytesAsync(embeddedVideoPath));
        Assert.DoesNotContain("com.apple.quicktime.location.ISO6709", videoAscii, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("com.apple.quicktime.location.accuracy.horizontal", videoAscii, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("com.apple.quicktime.camera.lens_model", videoAscii, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("com.apple.quicktime.make", videoAscii, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("com.apple.quicktime.model", videoAscii, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("com.apple.quicktime.software", videoAscii, StringComparison.OrdinalIgnoreCase);

        await ws.AssertSourceUnmodifiedAsync(doc.PrimaryPath, srcPhotoHash);
        await ws.AssertSourceUnmodifiedAsync(doc.MotionPath!, srcVideoHash);
    }

    // ══════════════════════════════════════════════════════════════
    //  8. Polish Wave A1: Core SSOT & Repair Localization Tests
    // ══════════════════════════════════════════════════════════════

    [Fact]
    public void EditDraftState_WithReanchoredCover_AutoReanchorDoesNotFlagHasCoverChange_WhileExplicitOverrideDoes()
    {
        var doc = EditDocument.FromLivePhoto(
            primaryPath: @"C:\Photos\IMG_1001.HEIC",
            motionPath: @"C:\Photos\IMG_1001.MOV",
            livePhotoType: LivePhotoType.DualFile,
            protocol: LivePhotoProtocolType.Apple,
            sourceProtocol: SourceProtocol.AppleLivePhoto,
            pairState: EditPairState.Complete,
            durationSeconds: 2.0,
            hasAudio: true,
            hasGainMap: true,
            originalKeyPhoto: new EditKeyPhotoInfo { FrameIndex = 30, TimestampSeconds = 1.0, TimestampUs = 1_000_000, IsOriginal = true });

        // 1. Auto-reanchoring untouched original still after a trim keeps HasCoverChange == false
        var trimmedClip = TimelineVideoClip.CreateSource(200_000L, 1_800_000L, doc.DurationUs);
        var trimmedAudio = TimelineAudioClip.CreateSource(200_000L, 1_800_000L, doc.DurationUs, linkedVideoClipId: trimmedClip.ClipId);
        var autoReanchored = EditDraftState.CreateInitial(doc)
            .WithTimelineClips([trimmedClip], [trimmedAudio])
            .WithReanchoredCover(800_000L);

        Assert.NotNull(autoReanchored.CoverSelection);
        Assert.Equal(EditCoverSourceKind.OriginalStill, autoReanchored.CoverSelection!.Kind);
        Assert.Equal(800_000L, autoReanchored.CoverSelection.LinkedTimelineUs);
        Assert.False(autoReanchored.CoverSelection.FollowsClip);
        Assert.False(autoReanchored.CoverSelection.IsUserOverride);

        var autoEval = autoReanchored.Evaluate(doc);
        Assert.True(autoEval.IsDirty);
        Assert.True(autoEval.HasTrimChange);
        Assert.False(autoEval.HasCoverChange);
        Assert.False(autoEval.WillDegradeHdrCoverToSdr);
        Assert.DoesNotContain(EditDraftChangeKind.CoverFrame, autoEval.ChangeKinds);
        Assert.DoesNotContain(EditDraftChangeKind.ReplacedCover, autoEval.ChangeKinds);

        // Repeated auto-reanchoring continues to preserve IsUserOverride == false
        var secondAutoReanchor = autoReanchored.WithReanchoredCover(600_000L);
        Assert.False(secondAutoReanchor.CoverSelection!.IsUserOverride);
        Assert.Equal(600_000L, secondAutoReanchor.CoverSelection.LinkedTimelineUs);
        Assert.False(secondAutoReanchor.Evaluate(doc).HasCoverChange);

        // Resetting timeline clips clears the automatic re-anchor cleanly back to non-dirty state
        var resetAfterAuto = autoReanchored.WithResetTimelineClips();
        Assert.Null(resetAfterAuto.CoverSelection);
        Assert.False(resetAfterAuto.Evaluate(doc).IsDirty);

        // 2. Explicit manual re-alignment (IsUserOverride = true) DOES set HasCoverChange == true
        var explicitRealign = EditDraftState.CreateInitial(doc)
            .WithCoverSelection(new EditCoverSelection
            {
                Kind = EditCoverSourceKind.OriginalStill,
                LinkedTimelineUs = 1_381_000L,
                FollowsClip = false,
                IsUserOverride = true
            });
        var explicitEval = explicitRealign.Evaluate(doc);
        Assert.True(explicitEval.HasCoverChange);
        Assert.False(explicitEval.WillDegradeHdrCoverToSdr);
        Assert.Contains(EditDraftChangeKind.CoverFrame, explicitEval.ChangeKinds);

        // Subsequent trim re-anchoring preserves IsUserOverride == true and custom source metadata
        var explicitThenTrimmed = explicitRealign.WithReanchoredCover(1_181_000L);
        Assert.True(explicitThenTrimmed.CoverSelection!.IsUserOverride);
        Assert.Equal(1_181_000L, explicitThenTrimmed.CoverSelection.LinkedTimelineUs);
        Assert.True(explicitThenTrimmed.Evaluate(doc).HasCoverChange);
        Assert.Contains(EditDraftChangeKind.CoverFrame, explicitThenTrimmed.Evaluate(doc).ChangeKinds);

        // 3. Explicit TimelineFrame selection followed by re-anchor retains IsUserOverride == true & TimelineFrame
        var customFrame = EditDraftState.CreateInitial(doc)
            .WithCoverSelection(new EditCoverSelection
            {
                Kind = EditCoverSourceKind.TimelineFrame,
                SourceFrameIndex = 12,
                SourceUs = 400_000L,
                LinkedTimelineUs = 400_000L,
                FollowsClip = true,
                IsUserOverride = true
            });
        var customFrameReanchored = customFrame.WithReanchoredCover(200_000L);
        Assert.True(customFrameReanchored.CoverSelection!.IsUserOverride);
        Assert.Equal(EditCoverSourceKind.TimelineFrame, customFrameReanchored.CoverSelection.Kind);
        Assert.Equal(12, customFrameReanchored.CoverSelection.SourceFrameIndex);
        Assert.Equal(200_000L, customFrameReanchored.CoverSelection.LinkedTimelineUs);
        Assert.True(customFrameReanchored.Evaluate(doc).HasCoverChange);
        Assert.Contains(EditDraftChangeKind.CoverFrame, customFrameReanchored.Evaluate(doc).ChangeKinds);
    }

    [Fact]
    public void EditDraftState_ClipAudioMutations_SetHasAudioChangeAndEmitClipAudio()
    {
        var doc = EditDocument.FromLivePhoto(
            primaryPath: @"C:\Photos\IMG_2002.JPG",
            motionPath: null,
            livePhotoType: LivePhotoType.SingleFileJpeg,
            protocol: LivePhotoProtocolType.OPPO,
            sourceProtocol: SourceProtocol.OppoLivePhoto,
            durationSeconds: 2.0,
            hasAudio: true);

        var v1 = TimelineVideoClip.CreateSource(0L, 1_000_000L, doc.DurationUs);
        var v2 = TimelineVideoClip.CreateSource(1_000_000L, 2_000_000L, doc.DurationUs);
        var a1 = TimelineAudioClip.CreateSource(0L, 1_000_000L, doc.DurationUs, linkedVideoClipId: v1.ClipId);
        var a2 = TimelineAudioClip.CreateSource(1_000_000L, 2_000_000L, doc.DurationUs, linkedVideoClipId: v2.ClipId);

        // 1. Muting a single audio clip sets HasAudioChange == true and emits ClipAudio
        var mutedClipDraft = EditDraftState.CreateInitial(doc)
            .WithTimelineClips([v1, v2], [a1 with { IsMuted = true }, a2]);
        var mutedEval = mutedClipDraft.Evaluate(doc);
        Assert.True(mutedEval.HasAudioChange);
        Assert.True(mutedEval.RequiresVideoReencode);
        Assert.Contains(EditDraftChangeKind.ClipAudio, mutedEval.ChangeKinds);
        Assert.DoesNotContain(EditDraftChangeKind.RemoveAudio, mutedEval.ChangeKinds);

        // 2. Adjusting a single audio clip volume sets HasAudioChange == true and emits ClipAudio
        var adjustedVolDraft = EditDraftState.CreateInitial(doc)
            .WithTimelineClips([v1, v2], [a1 with { VolumePercent = 65 }, a2]);
        var volEval = adjustedVolDraft.Evaluate(doc);
        Assert.True(volEval.HasAudioChange);
        Assert.Contains(EditDraftChangeKind.ClipAudio, volEval.ChangeKinds);

        // 3. Splicing an external audio asset sets HasAudioChange == true and emits ClipAudio
        var extAudioDraft = EditDraftState.CreateInitial(doc)
            .WithTimelineClips([v1], [a1 with { AssetPath = @"C:\Audio\bgm.mp4" }]);
        var extEval = extAudioDraft.Evaluate(doc);
        Assert.True(extEval.HasAudioChange);
        Assert.Contains(EditDraftChangeKind.ClipAudio, extEval.ChangeKinds);

        // 4. Silence spacer alone does NOT falsely flag HasAudioChange or ClipAudio
        var spacerDraft = EditDraftState.CreateInitial(doc)
            .WithTimelineClips([v1], [TimelineAudioClip.CreateSilenceSpacer(500_000L, linkedVideoClipId: v1.ClipId)]);
        var spacerEval = spacerDraft.Evaluate(doc);
        Assert.False(spacerEval.HasAudioChange);
        Assert.DoesNotContain(EditDraftChangeKind.ClipAudio, spacerEval.ChangeKinds);

        // 5. AudioTrackExplicitlyCleared sets HasAudioChange == true and emits RemoveAudio
        var clearedDraft = EditDraftState.CreateInitial(doc)
            .WithTimelineClips([v1], [], audioTrackExplicitlyCleared: true);
        var clearedEval = clearedDraft.Evaluate(doc);
        Assert.True(clearedEval.HasAudioChange);
        Assert.Contains(EditDraftChangeKind.RemoveAudio, clearedEval.ChangeKinds);
    }

    [Fact]
    public async Task EditOpenPipeline_OpenMediaAsync_ProbesExactDimensionsForStandalonePngBmpAndWebP()
    {
        using var ws = new TestFixtureWorkspace();

        // 1. Synthetic PNG (IHDR: 640 x 480)
        string pngPath = Path.Combine(ws.RootDirectory, "sample.png");
        byte[] pngHeader =
        [
            0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
            0x00, 0x00, 0x00, 0x0D,
            (byte)'I', (byte)'H', (byte)'D', (byte)'R',
            0x00, 0x00, 0x02, 0x80, // 640 BE
            0x00, 0x00, 0x01, 0xE0, // 480 BE
            0x08, 0x02, 0x00, 0x00, 0x00
        ];
        await File.WriteAllBytesAsync(pngPath, pngHeader);

        // 2. Synthetic BMP (BITMAPINFOHEADER bottom-up 320 x 240, top-down negative height 192 x 108, and OS/2 BITMAPCOREHEADER 64 x 48)
        string bmpPath = WriteSolidBmp(Path.Combine(ws.RootDirectory, "sample.bmp"), 320, 240, 10, 20, 30);
        string topDownBmpPath = Path.Combine(ws.RootDirectory, "topdown.bmp");
        byte[] topDownBmp = new byte[54];
        topDownBmp[0] = (byte)'B';
        topDownBmp[1] = (byte)'M';
        BitConverter.GetBytes(40).CopyTo(topDownBmp, 14);
        BitConverter.GetBytes(192).CopyTo(topDownBmp, 18);
        BitConverter.GetBytes(-108).CopyTo(topDownBmp, 22);
        await File.WriteAllBytesAsync(topDownBmpPath, topDownBmp);

        string coreHeaderBmpPath = Path.Combine(ws.RootDirectory, "coreheader.bmp");
        byte[] coreHeaderBmp = new byte[26];
        coreHeaderBmp[0] = (byte)'B';
        coreHeaderBmp[1] = (byte)'M';
        BitConverter.GetBytes(12).CopyTo(coreHeaderBmp, 14);
        BitConverter.GetBytes((ushort)64).CopyTo(coreHeaderBmp, 18);
        BitConverter.GetBytes((ushort)48).CopyTo(coreHeaderBmp, 20);
        await File.WriteAllBytesAsync(coreHeaderBmpPath, coreHeaderBmp);

        // 3a. Synthetic WebP VP8X (1280 x 720 -> width-1 = 1279 = 0x0004FF, height-1 = 719 = 0x0002CF)
        string webpVp8xPath = Path.Combine(ws.RootDirectory, "vp8x.webp");
        byte[] vp8x = new byte[30];
        Encoding.ASCII.GetBytes("RIFF").CopyTo(vp8x, 0);
        BitConverter.GetBytes(22).CopyTo(vp8x, 4);
        Encoding.ASCII.GetBytes("WEBP").CopyTo(vp8x, 8);
        Encoding.ASCII.GetBytes("VP8X").CopyTo(vp8x, 12);
        BitConverter.GetBytes(10).CopyTo(vp8x, 16);
        vp8x[24] = 0xFF; vp8x[25] = 0x04; vp8x[26] = 0x00; // 1279 + 1 = 1280
        vp8x[27] = 0xCF; vp8x[28] = 0x02; vp8x[29] = 0x00; // 719 + 1 = 720
        await File.WriteAllBytesAsync(webpVp8xPath, vp8x);

        // 3b. Synthetic WebP VP8L (800 x 600 -> width-1 = 799, height-1 = 599)
        string webpVp8lPath = Path.Combine(ws.RootDirectory, "vp8l.webp");
        byte[] vp8l = new byte[25];
        Encoding.ASCII.GetBytes("RIFF").CopyTo(vp8l, 0);
        BitConverter.GetBytes(17).CopyTo(vp8l, 4);
        Encoding.ASCII.GetBytes("WEBP").CopyTo(vp8l, 8);
        Encoding.ASCII.GetBytes("VP8L").CopyTo(vp8l, 12);
        BitConverter.GetBytes(5).CopyTo(vp8l, 16);
        vp8l[20] = 0x2F;
        uint packed = (799u & 0x3FFFu) | ((599u & 0x3FFFu) << 14);
        BitConverter.GetBytes(packed).CopyTo(vp8l, 21);
        await File.WriteAllBytesAsync(webpVp8lPath, vp8l);

        // 3c. Synthetic WebP VP8 (lossy key frame: 512 x 384)
        string webpVp8Path = Path.Combine(ws.RootDirectory, "vp8.webp");
        byte[] vp8 = new byte[30];
        Encoding.ASCII.GetBytes("RIFF").CopyTo(vp8, 0);
        BitConverter.GetBytes(22).CopyTo(vp8, 4);
        Encoding.ASCII.GetBytes("WEBP").CopyTo(vp8, 8);
        Encoding.ASCII.GetBytes("VP8 ").CopyTo(vp8, 12);
        BitConverter.GetBytes(10).CopyTo(vp8, 16);
        vp8[20] = 0x10; // key frame (bit 0 == 0)
        vp8[23] = 0x9D; vp8[24] = 0x01; vp8[25] = 0x2A;
        BitConverter.GetBytes((ushort)512).CopyTo(vp8, 26);
        BitConverter.GetBytes((ushort)384).CopyTo(vp8, 28);
        await File.WriteAllBytesAsync(webpVp8Path, vp8);

        using var pipeline = new EditOpenPipeline();

        Assert.True(await pipeline.OpenMediaAsync(pngPath, CancellationToken.None));
        Assert.Equal(640u, pipeline.CurrentDocument!.Width);
        Assert.Equal(480u, pipeline.CurrentDocument.Height);

        Assert.True(await pipeline.OpenMediaAsync(bmpPath, CancellationToken.None));
        Assert.Equal(320u, pipeline.CurrentDocument!.Width);
        Assert.Equal(240u, pipeline.CurrentDocument.Height);

        Assert.True(await pipeline.OpenMediaAsync(topDownBmpPath, CancellationToken.None));
        Assert.Equal(192u, pipeline.CurrentDocument!.Width);
        Assert.Equal(108u, pipeline.CurrentDocument.Height);

        Assert.True(await pipeline.OpenMediaAsync(coreHeaderBmpPath, CancellationToken.None));
        Assert.Equal(64u, pipeline.CurrentDocument!.Width);
        Assert.Equal(48u, pipeline.CurrentDocument.Height);

        Assert.True(await pipeline.OpenMediaAsync(webpVp8xPath, CancellationToken.None));
        Assert.Equal(1280u, pipeline.CurrentDocument!.Width);
        Assert.Equal(720u, pipeline.CurrentDocument.Height);

        Assert.True(await pipeline.OpenMediaAsync(webpVp8lPath, CancellationToken.None));
        Assert.Equal(800u, pipeline.CurrentDocument!.Width);
        Assert.Equal(600u, pipeline.CurrentDocument.Height);

        Assert.True(await pipeline.OpenMediaAsync(webpVp8Path, CancellationToken.None));
        Assert.Equal(512u, pipeline.CurrentDocument!.Width);
        Assert.Equal(384u, pipeline.CurrentDocument.Height);

        // 4. ImageSequence with PNGs also populates exact dimensions from first frame
        string pngPath2 = Path.Combine(ws.RootDirectory, "sample2.png");
        await File.WriteAllBytesAsync(pngPath2, pngHeader);
        var seqReq = new EditOpenRequest(pngPath) { SequenceImagePaths = [pngPath, pngPath2] };
        Assert.True(await pipeline.OpenMediaAsync(seqReq, CancellationToken.None));
        Assert.Equal(EditMediaKind.ImageSequence, pipeline.CurrentDocument!.MediaKind);
        Assert.Equal(640u, pipeline.CurrentDocument.Width);
        Assert.Equal(480u, pipeline.CurrentDocument.Height);
    }

    [Fact]
    public async Task LivePhotoRepairService_IssueDescription_IsLocalizedAndContainsNoRawDebugText()
    {
        // 1. Direct formatter check covering all applicable issue clauses
        var syntheticAnalysis = new RepairAnalysisResult
        {
            IssueType = RepairIssueType.NeedsRebuild,
            NeedsImageOrientationRepair = true,
            HasHeicOrientationConflict = true,
            HasThumbnail = true,
            NeedsEmbeddedVideoTransform = true
        };
        string formatted = LivePhotoRepairService.FormatImageIssueDescription(syntheticAnalysis);
        Assert.False(string.IsNullOrWhiteSpace(formatted));
        Assert.DoesNotContain("embedded thumbnail/preview=", formatted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Orientation=", formatted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("HEIF orientation conflict=", formatted, StringComparison.OrdinalIgnoreCase);

        // 2. End-to-end AnalyzeFileAsync on a synthetic rotated JPEG (EXIF Orientation=6)
        using var ws = new TestFixtureWorkspace();
        string rotatedJpg = Path.Combine(ws.RootDirectory, "rotated_exif6.jpg");
        using (var img = new MagickImage(MagickColors.Red, 32, 24))
        {
            var exif = new ExifProfile();
            exif.SetValue(ExifTag.Orientation, (ushort)6);
            img.SetProfile(exif);
            img.Orientation = OrientationType.RightTop;
            img.Write(rotatedJpg, MagickFormat.Jpeg);
        }

        var analysis = await LivePhotoRepairService.AnalyzeFileAsync(rotatedJpg, CancellationToken.None, defaultDevicesOnly: false);
        Assert.Equal(RepairIssueType.NeedsRebuild, analysis.IssueType);
        Assert.True(analysis.NeedsImageOrientationRepair);
        Assert.False(string.IsNullOrWhiteSpace(analysis.IssueDescription));
        Assert.DoesNotContain("embedded thumbnail/preview=", analysis.IssueDescription, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Orientation=", analysis.IssueDescription, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("HEIF orientation conflict=", analysis.IssueDescription, StringComparison.OrdinalIgnoreCase);
    }

    // ══════════════════════════════════════════════════════════════
    //  9. Round 3A: Core Accuracy (Trim / ClipAudio / FormatTranscode) & Privacy Scope
    // ══════════════════════════════════════════════════════════════

    [Fact]
    public void EditDraftState_PlainSingleClipTrim_EmitsTrimNotTimelineClips_AndStillMarksModifiedForEdl()
    {
        var doc = EditDocument.FromLivePhoto(
            primaryPath: @"C:\Photos\IMG_3001.JPG",
            motionPath: null,
            livePhotoType: LivePhotoType.SingleFileJpeg,
            protocol: LivePhotoProtocolType.OPPO,
            sourceProtocol: SourceProtocol.OppoLivePhoto,
            durationSeconds: 2.0,
            imageContainer: ImageContainer.Jpeg,
            videoContainer: VideoContainer.Mp4,
            videoCodec: VideoCodec.H264,
            hasAudio: true);

        var (v0, a0) = TimelineProjection.CreateDefaultClips(doc.DurationUs, hasAudio: true);
        var trimmedRes = TimelineProjection.TrimVideoClipEdge(
            v0, a0, v0[0].ClipId, isStartEdge: true, deltaUs: 250_000L, isAudioLinked: true);
        Assert.True(trimmedRes.Changed);

        var trimmedDraft = EditDraftState.CreateInitial(doc)
            .WithTimelineClips(trimmedRes.VideoClips, trimmedRes.AudioClips);
        var eval = trimmedDraft.Evaluate(doc);

        Assert.True(eval.IsDirty);
        Assert.True(eval.HasTrimChange);
        Assert.False(eval.HasFrameEdits);
        Assert.False(eval.HasAudioChange);
        Assert.True(eval.RequiresVideoReencode);
        Assert.True(trimmedDraft.HasModifiedTimelineClips(doc));
        Assert.Contains(EditDraftChangeKind.Trim, eval.ChangeKinds);
        Assert.DoesNotContain(EditDraftChangeKind.TimelineClips, eval.ChangeKinds);

        // Purely unlinking aligned audio on a single trimmed clip keeps Trim (not TimelineClips);
        // shifting the unlinked audio diverges audio structure -> HasFrameEdits & TimelineClips
        var unlinkedAudio = trimmedRes.AudioClips.SetItem(0, trimmedRes.AudioClips[0] with { LinkedVideoClipId = null, FixedStartUs = 0L });
        var unlinkedDraft = EditDraftState.CreateInitial(doc)
            .WithTimelineClips(trimmedRes.VideoClips, unlinkedAudio);
        var unlinkedEval = unlinkedDraft.Evaluate(doc);
        Assert.False(unlinkedEval.HasFrameEdits);
        Assert.Contains(EditDraftChangeKind.Trim, unlinkedEval.ChangeKinds);
        Assert.DoesNotContain(EditDraftChangeKind.TimelineClips, unlinkedEval.ChangeKinds);

        var shiftedUnlinkedAudio = unlinkedAudio.SetItem(0, unlinkedAudio[0] with { FixedStartUs = 100_000L });
        var shiftedUnlinkedDraft = EditDraftState.CreateInitial(doc)
            .WithTimelineClips(trimmedRes.VideoClips, shiftedUnlinkedAudio);
        var shiftedUnlinkedEval = shiftedUnlinkedDraft.Evaluate(doc);
        Assert.True(shiftedUnlinkedEval.HasFrameEdits);
        Assert.Contains(EditDraftChangeKind.TimelineClips, shiftedUnlinkedEval.ChangeKinds);
        Assert.DoesNotContain(EditDraftChangeKind.Trim, shiftedUnlinkedEval.ChangeKinds);
    }

    [Fact]
    public void EditDraftState_SingleClipUnlink_DoesNotFlagStructuralFrameEdits_UntilShifted()
    {
        var doc = EditDocument.FromLivePhoto(
            primaryPath: @"C:\Photos\IMG_3003.JPG",
            motionPath: null,
            livePhotoType: LivePhotoType.SingleFileJpeg,
            protocol: LivePhotoProtocolType.OPPO,
            sourceProtocol: SourceProtocol.OppoLivePhoto,
            durationSeconds: 2.0,
            imageContainer: ImageContainer.Jpeg,
            videoContainer: VideoContainer.Mp4,
            videoCodec: VideoCodec.H264,
            hasAudio: true);

        var (v0, a0) = TimelineProjection.CreateDefaultClips(doc.DurationUs, hasAudio: true);
        var unlinked = TimelineProjection.UnlinkClip(v0, a0, v0[0].ClipId, null);
        Assert.True(unlinked.Changed);
        Assert.Single(unlinked.AudioClips);
        Assert.Null(unlinked.AudioClips[0].LinkedVideoClipId);
        Assert.Equal(0L, unlinked.AudioClips[0].FixedStartUs);

        // 1. Pure single-clip Ctrl+L unlink with same source bounds and FixedStartUs == 0
        var unlinkedDraft = EditDraftState.CreateInitial(doc)
            .WithTimelineClips(unlinked.VideoClips, unlinked.AudioClips);
        var unlinkedEval = unlinkedDraft.Evaluate(doc);
        Assert.False(unlinkedEval.IsDirty);
        Assert.False(unlinkedEval.HasFrameEdits);
        Assert.False(unlinkedEval.RequiresVideoReencode);
        Assert.Empty(unlinkedEval.ChangeKinds);
        Assert.False(unlinkedDraft.HasModifiedTimelineClips(doc));

        // 2. Unlink + mute -> ClipAudio only (no bogus TimelineClips / frame edits)
        var mutedAudio = TimelineProjection.ToggleMuteAudioClip(unlinked.AudioClips, unlinked.AudioClips[0].ClipId);
        var mutedDraft = EditDraftState.CreateInitial(doc)
            .WithTimelineClips(unlinked.VideoClips, mutedAudio);
        var mutedEval = mutedDraft.Evaluate(doc);
        Assert.True(mutedEval.IsDirty);
        Assert.True(mutedEval.HasAudioChange);
        Assert.False(mutedEval.HasFrameEdits);
        Assert.True(mutedEval.RequiresVideoReencode);
        Assert.Contains(EditDraftChangeKind.ClipAudio, mutedEval.ChangeKinds);
        Assert.DoesNotContain(EditDraftChangeKind.TimelineClips, mutedEval.ChangeKinds);

        // 3. Unlink + shifted FixedStartUs -> structural frame edit (TimelineClips)
        var shiftedAudio = unlinked.AudioClips.SetItem(0, unlinked.AudioClips[0] with { FixedStartUs = 200_000L });
        var shiftedDraft = EditDraftState.CreateInitial(doc)
            .WithTimelineClips(unlinked.VideoClips, shiftedAudio);
        var shiftedEval = shiftedDraft.Evaluate(doc);
        Assert.True(shiftedEval.IsDirty);
        Assert.True(shiftedEval.HasFrameEdits);
        Assert.True(shiftedEval.RequiresVideoReencode);
        Assert.Contains(EditDraftChangeKind.TimelineClips, shiftedEval.ChangeKinds);
    }

    [Fact]
    public void EditDraftState_PlainSingleClipMute_EmitsClipAudioNotTimelineClips_AndStillMarksModifiedForEdl()
    {
        var doc = EditDocument.FromLivePhoto(
            primaryPath: @"C:\Photos\IMG_3002.JPG",
            motionPath: null,
            livePhotoType: LivePhotoType.SingleFileJpeg,
            protocol: LivePhotoProtocolType.OPPO,
            sourceProtocol: SourceProtocol.OppoLivePhoto,
            durationSeconds: 2.0,
            imageContainer: ImageContainer.Jpeg,
            videoContainer: VideoContainer.Mp4,
            videoCodec: VideoCodec.H264,
            hasAudio: true);

        var (v0, a0) = TimelineProjection.CreateDefaultClips(doc.DurationUs, hasAudio: true);
        var mutedA = TimelineProjection.ToggleMuteAudioClip(a0, a0[0].ClipId);

        var mutedDraft = EditDraftState.CreateInitial(doc).WithTimelineClips(v0, mutedA);
        var eval = mutedDraft.Evaluate(doc);

        Assert.True(eval.IsDirty);
        Assert.True(eval.HasAudioChange);
        Assert.False(eval.HasTrimChange);
        Assert.False(eval.HasFrameEdits);
        Assert.True(eval.RequiresVideoReencode);
        Assert.True(mutedDraft.HasModifiedTimelineClips(doc));
        Assert.Contains(EditDraftChangeKind.ClipAudio, eval.ChangeKinds);
        Assert.DoesNotContain(EditDraftChangeKind.TimelineClips, eval.ChangeKinds);
        Assert.DoesNotContain(EditDraftChangeKind.Trim, eval.ChangeKinds);
    }

    [Fact]
    public void EditDraftState_RequiresFormatTranscode_DetectsAppleAllIntraAndCodecMismatch_WhileCopyRemuxStaysFalse()
    {
        var androidH264Doc = EditDocument.FromLivePhoto(
            primaryPath: @"C:\Photos\MVIMG_H264.JPG",
            motionPath: null,
            livePhotoType: LivePhotoType.SingleFileJpeg,
            protocol: LivePhotoProtocolType.GoogleV2,
            sourceProtocol: SourceProtocol.GoogleMotionPhotoV2,
            durationSeconds: 2.0,
            imageContainer: ImageContainer.Jpeg,
            videoContainer: VideoContainer.Mp4,
            videoCodec: VideoCodec.H264,
            hasAudio: true);

        // Android H.264 -> Apple Live Photo requires All-Intra transcoding
        var toAppleDraft = EditDraftState.CreateInitial(androidH264Doc)
            .WithTargetOutput(TargetProtocol.AppleLivePhoto, null);
        var toAppleEval = toAppleDraft.Evaluate(androidH264Doc);
        Assert.True(toAppleEval.HasProtocolOrFormatChange);
        Assert.True(toAppleEval.RequiresFormatTranscode);
        Assert.True(toAppleEval.RequiresVideoReencode);

        // Android H.264 -> OPPO Live Photo (JpegMp4) keeps copy remux without transcoding
        var toOppoDraft = EditDraftState.CreateInitial(androidH264Doc)
            .WithTargetOutput(TargetProtocol.OppoLivePhoto, OutputMediaFormat.JpegMp4);
        var toOppoEval = toOppoDraft.Evaluate(androidH264Doc);
        Assert.True(toOppoEval.HasProtocolOrFormatChange);
        Assert.False(toOppoEval.RequiresFormatTranscode);
        Assert.False(toOppoEval.RequiresVideoReencode);

        // Android H.264 -> Huawei HEIC+MP4(HEVC) requires codec transcoding (H264 -> HEVC)
        var toHuaweiHevcDraft = EditDraftState.CreateInitial(androidH264Doc)
            .WithTargetOutput(TargetProtocol.HuaweiMovingPhoto, OutputMediaFormat.HeicMp4Hevc);
        var toHuaweiHevcEval = toHuaweiHevcDraft.Evaluate(androidH264Doc);
        Assert.True(toHuaweiHevcEval.RequiresFormatTranscode);
        Assert.True(toHuaweiHevcEval.RequiresVideoReencode);
    }

    [Fact]
    public async Task PhotoMetadata_ManualCameraMakeModelClear_PreservesLensModelAndSoftware_WhileExplicitStripClearsAll()
    {
        using var ws = new TestFixtureWorkspace();
        string srcJpg = Path.Combine(ws.RootDirectory, "camera_and_lens.jpg");
        using (var img = new MagickImage(MagickColors.CornflowerBlue, 32, 24))
        {
            var exif = new ExifProfile();
            exif.SetValue(ExifTag.Orientation, (ushort)1);
            exif.SetValue(ExifTag.DateTimeOriginal, "2026:07:15 12:00:00");
            exif.SetValue(ExifTag.Make, "OPPO");
            exif.SetValue(ExifTag.Model, "Find X8");
            exif.SetValue(ExifTag.LensMake, "OPPO");
            exif.SetValue(ExifTag.LensModel, "24mm f/1.8");
            exif.SetValue(ExifTag.Software, "ColorOS 15");
            exif.SetValue(ExifTag.HostComputer, "OPPO-Host");
            img.SetProfile(exif);
            img.Write(srcJpg, MagickFormat.Jpeg);
        }

        string srcHash = await ws.ComputeFileSha256Async(srcJpg);
        var originalPhoto = await NativeMediaService.ReadPhotoMetadataAsync(srcJpg, CancellationToken.None);
        Assert.NotNull(originalPhoto);
        Assert.Equal("OPPO", originalPhoto!.Fields.GetValueOrDefault(PhotoField.CameraMake));
        Assert.Equal("Find X8", originalPhoto.Fields.GetValueOrDefault(PhotoField.CameraModel));
        Assert.Equal("OPPO", originalPhoto.Fields.GetValueOrDefault(PhotoField.LensMake));
        Assert.Equal("24mm f/1.8", originalPhoto.Fields.GetValueOrDefault(PhotoField.LensModel));

        var doc = EditDocument.FromPhoto(
            srcJpg, 32, 24, ImageContainer.Jpeg,
            new EditMetadataFacts { Photo = originalPhoto });

        // 1. Manually clear ONLY CameraMake + CameraModel, leaving LensMake / LensModel untouched
        string manualPatch = PhotoMetadata.WithChange("", PhotoField.CameraMake, null, originalPhoto.Fields[PhotoField.CameraMake]);
        manualPatch = PhotoMetadata.WithChange(manualPatch, PhotoField.CameraModel, null, originalPhoto.Fields[PhotoField.CameraModel]);

        var manualDraft = EditDraftState.CreateInitial(doc) with { PhotoMetadataChanges = manualPatch };
        Assert.False(PhotoMetadata.HasPrivacyStripped(manualPatch, originalPhoto).StripCamera);
        Assert.False(PhotoMetadata.HasPrivacyStripped(manualPatch, null).StripCamera);
        Assert.False(PhotoMetadata.IsCameraStripped(manualDraft, originalPhoto));

        using var mediaWs = LivePhotoBox.Media.Workspace.MediaWorkspace.TryCreate(CancellationToken.None).Workspace!;
        string manualEditedPath = await EditPhotoMetadataService.ApplyAsync(
            srcJpg, doc, manualDraft, mediaWs, CancellationToken.None);

        using (var outImg = new MagickImage(manualEditedPath))
        {
            IExifProfile exif = Assert.IsAssignableFrom<IExifProfile>(outImg.GetExifProfile());
            Assert.Null(exif.GetValue(ExifTag.Make));
            Assert.Null(exif.GetValue(ExifTag.Model));
            Assert.Equal("OPPO", exif.GetValue(ExifTag.LensMake)?.Value);
            Assert.Equal("24mm f/1.8", exif.GetValue(ExifTag.LensModel)?.Value);
            Assert.Equal("ColorOS 15", exif.GetValue(ExifTag.Software)?.Value);
            Assert.Equal("OPPO-Host", exif.GetValue(ExifTag.HostComputer)?.Value);
        }

        // 2. Explicit Privacy Strip (StripCameraModel = true) clears ALL camera, lens, software, and host tags
        var explicitStripDraft = EditDraftState.CreateInitial(doc) with { StripCameraModel = true };
        Assert.True(PhotoMetadata.IsCameraStripped(explicitStripDraft, originalPhoto));

        string strippedPath = await EditPhotoMetadataService.ApplyAsync(
            srcJpg, doc, explicitStripDraft, mediaWs, CancellationToken.None);

        using (var strippedImg = new MagickImage(strippedPath))
        {
            IExifProfile exif = Assert.IsAssignableFrom<IExifProfile>(strippedImg.GetExifProfile());
            Assert.Null(exif.GetValue(ExifTag.Make));
            Assert.Null(exif.GetValue(ExifTag.Model));
            Assert.Null(exif.GetValue(ExifTag.LensMake));
            Assert.Null(exif.GetValue(ExifTag.LensModel));
            Assert.Null(exif.GetValue(ExifTag.Software));
            Assert.Null(exif.GetValue(ExifTag.HostComputer));
        }

        await ws.AssertSourceUnmodifiedAsync(srcJpg, srcHash);
    }
}
