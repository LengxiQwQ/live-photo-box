using System;
using System.Collections.Immutable;
using LivePhotoBox.Models;
using Xunit;

namespace LivePhotoBox.Core.Tests.Editor;

public sealed class TimelineProjectionTests
{
    private static long[] BuildUniformFrames(int count, long stepUs = 33_333L)
    {
        var arr = new long[count];
        for (int i = 0; i < count; i++)
            arr[i] = i * stepUs;
        return arr;
    }

    [Fact]
    public void CreateDefaultClips_UnmodifiedSingleSource_RemainsRemuxClean()
    {
        long dur = 3_000_000L;
        var (v, a) = TimelineProjection.CreateDefaultClips(dur, hasAudio: true);

        Assert.Single(v);
        Assert.Single(a);
        Assert.Equal(v[0].ClipId, a[0].LinkedVideoClipId);
        Assert.True(TimelineProjection.IsUnmodifiedSingleSource(v, a, dur, sourceHasAudio: true));

        var doc = EditDocument.FromLivePhoto("a.jpg", "a.mp4", LivePhotoType.DualFile, LivePhotoProtocolType.Apple, durationSeconds: 3.0, hasAudio: true);
        var draft = EditDraftState.CreateInitial(doc).WithTimelineClips(v, a);
        var eval = draft.Evaluate(doc);
        Assert.False(eval.IsDirty);
        Assert.False(eval.RequiresVideoReencode);
    }

    [Fact]
    public void SplitAndRippleDelete_LinkedAudio_ShortensDurationAndRipplesBothTracks()
    {
        long dur = 3_000_000L;
        var (v, a) = TimelineProjection.CreateDefaultClips(dur, hasAudio: true);

        // Split at 1.0s and 2.0s -> [0..1s] [1..2s] [2..3s]
        var s1 = TimelineProjection.SplitAt(v, a, 1_000_000L, isAudioLinked: true);
        Assert.True(s1.Changed);
        Assert.Equal(2, s1.VideoClips.Count);
        Assert.Equal(2, s1.AudioClips.Count);

        var s2 = TimelineProjection.SplitAt(s1.VideoClips, s1.AudioClips, 2_000_000L, isAudioLinked: true);
        Assert.True(s2.Changed);
        Assert.Equal(3, s2.VideoClips.Count);
        Assert.Equal(3, s2.AudioClips.Count);

        // Ripple delete middle clip [1..2s]
        Guid midId = s2.VideoClips[1].ClipId;
        var del = TimelineProjection.RippleDeleteVideoClip(s2.VideoClips, s2.AudioClips, midId, isAudioLinked: true);
        Assert.True(del.Changed);
        Assert.Equal(2, del.VideoClips.Count);
        Assert.Equal(2, del.AudioClips.Count);

        var proj = TimelineProjection.Build(del.VideoClips, del.AudioClips);
        Assert.Equal(2_000_000L, proj.EffectiveVideoDurationUs);
        Assert.Equal(2_000_000L, proj.EffectiveAudioDurationUs);
        // Second surviving clip should start at 1.0s on effective timeline, mapping to 2.0s in source
        Assert.Equal(1_000_000L, proj.VideoClips[1].TimelineStartUs);
        Assert.Equal(2_000_000L, proj.VideoClips[1].Clip.SourceStartUs);
        Assert.Equal(3_000_000L, proj.VideoClips[1].Clip.SourceEndUs);
    }

    [Fact]
    public void RippleDelete_LastRemainingVideoClip_IsBlockedByGuardrail()
    {
        var (v, a) = TimelineProjection.CreateDefaultClips(2_000_000L, hasAudio: true);
        var res = TimelineProjection.RippleDeleteVideoClip(v, a, v[0].ClipId, isAudioLinked: true);
        Assert.False(res.Changed);
        Assert.Single(res.VideoClips);
    }

    [Fact]
    public void SplitAt_TooCloseToEdge_IsBlocked()
    {
        var (v, a) = TimelineProjection.CreateDefaultClips(2_000_000L, hasAudio: true);
        Assert.False(TimelineProjection.CanSplitAt(v, a, 10_000L, isAudioLinked: true));
        Assert.False(TimelineProjection.CanSplitAt(v, a, 1_990_000L, isAudioLinked: true));
        Assert.True(TimelineProjection.CanSplitAt(v, a, 500_000L, isAudioLinked: true));
    }

    [Fact]
    public void TrimVideoClipEdge_NonDestructive_CanTrimInAndPullBackOut()
    {
        var (v, a) = TimelineProjection.CreateDefaultClips(3_000_000L, hasAudio: true);
        Guid id = v[0].ClipId;

        // Trim start inward by +0.5s
        var t1 = TimelineProjection.TrimVideoClipEdge(v, a, id, isStartEdge: true, deltaUs: 500_000L, isAudioLinked: true);
        Assert.True(t1.Changed);
        Assert.Equal(500_000L, t1.VideoClips[0].SourceStartUs);
        Assert.Equal(500_000L, t1.AudioClips[0].SourceStartUs);
        Assert.Equal(2_500_000L, t1.VideoClips[0].DurationUs);

        // Pull start back outward by -0.3s (non-destructive recovery!)
        var t2 = TimelineProjection.TrimVideoClipEdge(t1.VideoClips, t1.AudioClips, id, isStartEdge: true, deltaUs: -300_000L, isAudioLinked: true);
        Assert.True(t2.Changed);
        Assert.Equal(200_000L, t2.VideoClips[0].SourceStartUs);
        Assert.Equal(200_000L, t2.AudioClips[0].SourceStartUs);
    }

    [Fact]
    public void ReorderVideoClip_SwapsOrderAndKeepsLinkedAudioSynced()
    {
        var (v, a) = TimelineProjection.CreateDefaultClips(3_000_000L, hasAudio: true);
        var s1 = TimelineProjection.SplitAt(v, a, 1_000_000L, isAudioLinked: true);
        Guid firstId = s1.VideoClips[0].ClipId;
        Guid secondId = s1.VideoClips[1].ClipId;

        var moved = TimelineProjection.ReorderVideoClip(s1.VideoClips, s1.AudioClips, secondId, targetIndex: 0, isAudioLinked: true);
        Assert.True(moved.Changed);
        Assert.Equal(secondId, moved.VideoClips[0].ClipId);
        Assert.Equal(firstId, moved.VideoClips[1].ClipId);
        Assert.Equal(secondId, moved.AudioClips[0].LinkedVideoClipId);
        Assert.Equal(firstId, moved.AudioClips[1].LinkedVideoClipId);
    }

    [Fact]
    public void InsertFreezeFrameClip_SplitsAndInsertsSilenceSpacerForLinkedAudio()
    {
        var (v, a) = TimelineProjection.CreateDefaultClips(2_000_000L, hasAudio: true);
        var freeze = TimelineVideoClip.CreateFreezeFrame(sourceFrameIndex: 30, durationUs: 500_000L);
        var res = TimelineProjection.InsertStaticClipAt(v, a, 1_000_000L, freeze, isAudioLinked: true);

        Assert.True(res.Changed);
        Assert.Equal(3, res.VideoClips.Count);
        Assert.Equal(TimelineClipKind.FreezeFrame, res.VideoClips[1].Kind);
        Assert.Equal(3, res.AudioClips.Count);
        Assert.True(res.AudioClips[1].IsSilenceSpacer);
        Assert.Equal(500_000L, res.AudioClips[1].DurationUs);

        var proj = TimelineProjection.Build(res.VideoClips, res.AudioClips);
        Assert.Equal(2_500_000L, proj.EffectiveVideoDurationUs);
        Assert.Equal(2_500_000L, proj.EffectiveAudioDurationUs);
    }

    [Fact]
    public void CoverFrameGuard_FollowsReorderAndFallbackWhenDeleted()
    {
        long[] frames = BuildUniformFrames(90, 33_333L); // ~3s
        long dur = 3_000_000L;
        var (v, a) = TimelineProjection.CreateDefaultClips(dur, hasAudio: false);
        var s1 = TimelineProjection.SplitAt(v, a, 1_500_000L, isAudioLinked: false);

        // Cover frame #60 is in second clip (~2.0s)
        var projBefore = TimelineProjection.Build(s1.VideoClips, s1.AudioClips);
        var cov1 = projBefore.MapSourceFrameToTimeline(60, frames, dur);
        Assert.NotNull(cov1);
        Assert.Equal(1, cov1!.Value.ClipIndex);

        // Reorder second clip to front -> cover frame #60 moves to first clip (~0.5s)
        var reordered = TimelineProjection.ReorderVideoClip(s1.VideoClips, s1.AudioClips, s1.VideoClips[1].ClipId, 0, isAudioLinked: false);
        var projReordered = TimelineProjection.Build(reordered.VideoClips, reordered.AudioClips);
        var cov2 = projReordered.MapSourceFrameToTimeline(60, frames, dur, preferredClipId: cov1.Value.ClipId);
        Assert.NotNull(cov2);
        Assert.Equal(0, cov2!.Value.ClipIndex);
        Assert.True(cov2.Value.TimelineUs < 1_000_000L);

        // Delete clip containing cover frame #60 -> MapSourceFrameToTimeline returns null, fallback finds surviving frame
        var deleted = TimelineProjection.RippleDeleteVideoClip(reordered.VideoClips, reordered.AudioClips, reordered.VideoClips[0].ClipId, isAudioLinked: false);
        var projDel = TimelineProjection.Build(deleted.VideoClips, deleted.AudioClips);
        Assert.Null(projDel.MapSourceFrameToTimeline(60, frames, dur));
        var fallback = projDel.FindNearestSurvivingCoverFrame(cov2.Value.TimelineUs, frames, dur);
        Assert.NotNull(fallback);
        Assert.InRange(fallback!.Value.SourceFrameIndex, 0, 46);
    }

    [Fact]
    public void RippleDeleteSingleFrameAt_RemovesOneFrameAndRipples()
    {
        long[] frames = BuildUniformFrames(30, 33_333L); // ~1s
        long dur = 1_000_000L;
        var (v, a) = TimelineProjection.CreateDefaultClips(dur, hasAudio: true);

        // Delete frame #15 (~500ms)
        var res = TimelineProjection.RippleDeleteSingleFrameAt(v, a, 500_000L, frames, dur, isAudioLinked: true);
        Assert.True(res.Changed);
        Assert.Equal(2, res.VideoClips.Count);
        var proj = TimelineProjection.Build(res.VideoClips, res.AudioClips);
        Assert.InRange(proj.EffectiveVideoDurationUs, dur - 35_000L, dur - 32_000L);
    }

    [Fact]
    public void PerClip_UnlinkAndRelink_AllowsIndependentSplitAndReorder()
    {
        var (v, a) = TimelineProjection.CreateDefaultClips(3_000_000L, hasAudio: true);
        var s1 = TimelineProjection.SplitAt(v, a, 1_500_000L, isAudioLinked: true);
        Guid v0 = s1.VideoClips[0].ClipId;
        Guid a0 = s1.AudioClips[0].ClipId;

        // Unlink only clip 0
        var unlinked = TimelineProjection.UnlinkClip(s1.VideoClips, s1.AudioClips, v0, a0);
        Assert.True(unlinked.Changed);
        Assert.Null(unlinked.AudioClips[0].LinkedVideoClipId);
        Assert.Equal(s1.VideoClips[1].ClipId, unlinked.AudioClips[1].LinkedVideoClipId);

        // Splitting unlinked video clip 0 should NOT split audio clip 0
        var splitVOnly = TimelineProjection.SplitAt(unlinked.VideoClips, unlinked.AudioClips, 750_000L, isAudioLinked: true);
        Assert.Equal(3, splitVOnly.VideoClips.Count);
        Assert.Equal(2, splitVOnly.AudioClips.Count);

        // Re-link audio clip 0 to the new first video clip
        Guid newV0 = splitVOnly.VideoClips[0].ClipId;
        var relinked = TimelineProjection.LinkVideoAndAudioClip(splitVOnly.VideoClips, splitVOnly.AudioClips, newV0, a0);
        Assert.True(relinked.Changed);
        Assert.Equal(newV0, relinked.AudioClips[0].LinkedVideoClipId);
    }

    [Fact]
    public void TrySnapEffectiveUsToFrameSpan_SnapsDiscretelyToFrameLeftBoundary()
    {
        long[] frames = BuildUniformFrames(30, 33_333L); // ~1s
        var (v, a) = TimelineProjection.CreateDefaultClips(1_000_000L, hasAudio: false);
        var proj = TimelineProjection.Build(v, a);

        // Mid-frame time inside frame #10 (333_330 .. 366_663)
        bool ok = proj.TrySnapEffectiveUsToFrameSpan(350_000L, frames, 1_000_000L, 30.0, out long fStart, out long fEnd, out int srcIdx);
        Assert.True(ok);
        Assert.Equal(10, srcIdx);
        Assert.Equal(frames[10], fStart);
        Assert.Equal(frames[11], fEnd);
    }

    [Fact]
    public void LinkedAudio_BidirectionalTrimAndDelete_AffectsLinkedVideoTogether()
    {
        var (v, a) = TimelineProjection.CreateDefaultClips(3_000_000L, hasAudio: true);
        var s1 = TimelineProjection.SplitAt(v, a, 1_500_000L, isAudioLinked: true);

        // Trim linked audio clip 0 start edge -> linked video clip 0 MUST trim by the exact same delta!
        var trimmed = TimelineProjection.TrimAudioClipEdge(
            s1.VideoClips, s1.AudioClips, s1.AudioClips[0].ClipId, isStartEdge: true, deltaUs: 300_000L);
        Assert.True(trimmed.Changed);
        Assert.Equal(300_000L, trimmed.AudioClips[0].SourceStartUs);
        Assert.Equal(300_000L, trimmed.VideoClips[0].SourceStartUs);

        // Ripple delete linked audio clip 1 -> linked video clip 1 MUST delete together!
        var deleted = TimelineProjection.RippleDeleteAudioClip(
            trimmed.VideoClips, trimmed.AudioClips, trimmed.AudioClips[1].ClipId);
        Assert.True(deleted.Changed);
        Assert.Single(deleted.VideoClips);
        Assert.Single(deleted.AudioClips);
    }

    [Fact]
    public void TrySnapEffectiveUsToFrameSpan_NearestFrameStart_DoesNotStepBackOnSubMillisecondRounding()
    {
        var frames = Enumerable.Range(0, 61).Select(i => (long)Math.Round(i * 33_311.0)).ToArray();
        long totalDurUs = frames[^1] + 33_311L;
        var (v, a) = TimelineProjection.CreateDefaultClips(totalDurUs, hasAudio: true);
        var proj = TimelineProjection.Build(v, a);

        long lastFrameStartUs = frames[^1];

        // 1us earlier than final frame start (e.g. 1/90000 container rounding across multiple clips):
        // nearest-start mode MUST stay on the final frame instead of stepping backwards to frame 59!
        bool okNearest = proj.TrySnapEffectiveUsToFrameSpan(
            lastFrameStartUs - 1L, frames, totalDurUs, 30.0,
            out long nearestStart, out long nearestEnd, out int nearestIdx,
            snapToNearestFrameStart: true);
        Assert.True(okNearest);
        Assert.Equal(60, nearestIdx);
        Assert.Equal(lastFrameStartUs, nearestStart);
        Assert.Equal(totalDurUs, nearestEnd);

        // Pointer box hit-test mode (default) still selects frame 59 when clicking inside frame 59's box.
        bool okBox = proj.TrySnapEffectiveUsToFrameSpan(
            lastFrameStartUs - 1L, frames, totalDurUs, 30.0,
            out long boxStart, out _, out int boxIdx,
            snapToNearestFrameStart: false);
        Assert.True(okBox);
        Assert.Equal(59, boxIdx);
        Assert.Equal(frames[59], boxStart);
    }
}
