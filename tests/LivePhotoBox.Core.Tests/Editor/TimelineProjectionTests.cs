using System;
using System.Collections.Immutable;
using System.Linq;
using LivePhotoBox.Interop;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using Xunit;

namespace LivePhotoBox.Core.Tests.Editor;

public sealed class TimelineProjectionTests
{
    [Fact]
    public void HoldOnePicture_PreservesFrameCountCoverAndContinuousAudio_ThenRestores()
    {
        const long duration = 2_000_000;
        var (video, audio) = TimelineProjection.CreateDefaultClips(duration, hasAudio: true);
        var pts = Enumerable.Range(0, 60).Select(i => (long)Math.Round(i * 1e6 / 30)).ToArray();
        var slices = TimelineProjection.Build(video, audio).ComputeEffectiveFrameSlices(pts, duration, 30);
        var hold = TimelineProjection.FinishFrameEdit(video, audio, TimelineProjection.RetimePictures(
            video, audio, slices, new Dictionary<int, long> { [15] = 50_000 }, 15, false));
        Assert.Single(hold.VideoClips.Select(c => c.LogicalClipId).Distinct());
        var after = TimelineProjection.Build(hold.VideoClips, hold.AudioClips);
        var frames = after.ComputeEffectiveFrameSlices(pts, duration, 30);
        Assert.Equal(60, frames.Count);
        Assert.Equal(550_000, frames[16].TimelineStartUs);
        Assert.Equal(2_016_667, after.EffectiveVideoDurationUs);
        var cover = after.MapSourceFrameToTimeline(15, pts, duration, null);
        Assert.Equal(500_000, cover?.TimelineUs);
        Assert.Equal(16, after.GetCoverFrameOrdinal(cover!.Value, pts, duration, 30));
        var sound = Assert.Single(hold.AudioClips);
        Assert.Null(sound.LinkedVideoClipId);
        Assert.Equal(duration, sound.DurationUs);
        var restore = TimelineProjection.FinishFrameEdit(hold.VideoClips, hold.AudioClips,
            TimelineProjection.RetimePictures(hold.VideoClips, hold.AudioClips, frames,
                new Dictionary<int, long> { [15] = 33_333 }, 15, true));
        Assert.Single(restore.VideoClips.Select(c => c.LogicalClipId).Distinct());
        Assert.Equal(duration, restore.VideoClips.Sum(c => c.DurationUs));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RetimeAllPictures_KeepsSourceTogetherAndPreservesManualCuts(bool external)
    {
        long[] pts = [0, 40_000, 80_000, 120_000];
        var source = external
            ? TimelineVideoClip.CreateExternalVideo("clip.mp4", 160_000) with { ExternalFrameStartUs = [.. pts] }
            : TimelineVideoClip.CreateSource(0, 160_000, 160_000);
        var slices = TimelineProjection.Build([source], []).ComputeEffectiveFrameSlices(pts, 160_000, 25);
        var targets = Enumerable.Range(0, 4).ToDictionary(i => i, _ => 50_000L);
        var snapshots = external ? targets.Keys.ToDictionary(i => i, i => $"frame-{i}.jpg") : null;
        var timed = TimelineProjection.FinishFrameEdit([source], [], TimelineProjection.RetimePictures(
            [source], [], slices, targets, 2, false, snapshots)).VideoClips;
        Assert.Equal(4, timed.Count);
        Assert.Single(timed.Select(c => c.LogicalClipId).Distinct());

        var cut = TimelineProjection.SplitAt(timed, [], 100_000, false);
        Assert.True(cut.Changed);
        var frames = TimelineProjection.Build(cut.VideoClips, []).ComputeEffectiveFrameSlices(pts, 160_000, 25);
        var restored = TimelineProjection.FinishFrameEdit(cut.VideoClips, [], TimelineProjection.RetimePictures(
            cut.VideoClips, [], frames, targets.Keys.ToDictionary(i => i, _ => 40_000L), 2, true));
        Assert.Equal(new[] { 2, 2 }, restored.VideoClips.GroupBy(c => c.LogicalClipId).Select(g => g.Count()));
        Assert.All(restored.VideoClips, c => Assert.Equal(source.Kind, c.Kind));
    }

    [Fact]
    public void RetimedPictures_KeepCutsForReorderingGapsDuplicatesAndReplacements()
    {
        long[] pts = [0, 40_000, 80_000, 120_000];
        var source = TimelineVideoClip.CreateSource(0, 160_000, 160_000);
        var slices = TimelineProjection.Build([source], []).ComputeEffectiveFrameSlices(pts, 160_000, 25);
        var timed = TimelineProjection.FinishFrameEdit([source], [], TimelineProjection.RetimePictures(
            [source], [], slices, Enumerable.Range(0, 4).ToDictionary(i => i, _ => 50_000L), 1, false)).VideoClips;

        int[] Groups(TimelineEditResult edit) => TimelineProjection.FinishFrameEdit(timed, [], edit)
            .VideoClips.GroupBy(c => c.LogicalClipId).Select(g => g.Count()).ToArray();

        Assert.Equal(new[] { 1, 1, 1, 1 }, Groups(TimelineProjection.MovePictures(
            timed, [], [(50_000, 100_000)], 150_000, 0)));
        var copy = timed[1] with { ClipId = Guid.NewGuid(), OccurrenceId = Guid.NewGuid() };
        Assert.Equal(new[] { 2, 1, 2 }, Groups(TimelineProjection.InsertFrameClip(timed, [], 100_000, copy, false)));
        var replaced = timed.SetItem(1, timed[1] with { FrameImagePath = "replacement.png" });
        Assert.Equal(new[] { 1, 1, 2 }, Groups(new(replaced, [], null, null, 0, true)));
        Assert.Equal(new[] { 1, 2 }, Groups(new(timed.RemoveAt(1), [], null, null, 0, true)));
    }

    [Theory]
    [InlineData(24)]
    [InlineData(60)]
    public void PictureRate_AccumulatesExactly_AndKeepsOverridesUntilReset(int fps)
    {
        var clips = Enumerable.Range(0, fps).Select(i => TimelineVideoClip.CreateExternalImage($"{i}.jpg"))
            .ToImmutableList();
        var ids = clips.Select(c => c.ClipId).ToHashSet();
        var sequence = TimelineProjection.SetSequencePeriod(clips, ids, 1e6 / fps, false);
        Assert.Equal(1_000_000, sequence.Sum(c => c.DurationUs));
        var gif = TimelineProjection.GifTiming(sequence.Select(c => c.DurationUs));
        Assert.Equal(Math.Min(50, fps), gif.Count);
        Assert.Equal(1_000_000, gif.Sum(g => g.DelayUs));
        Assert.All(gif, g => Assert.True(g.DelayUs >= 20_000 && g.DelayUs % 10_000 == 0));

        sequence = sequence.SetItem(2, TimelineProjection.WithPictureDuration(sequence[2], 300_000, -1));
        sequence = TimelineProjection.SetSequencePeriod(sequence, ids, 50_000, false);
        Assert.Equal(300_000, sequence[2].DurationUs);
        Assert.Equal((fps - 1) * 50_000 + 300_000, sequence.Sum(c => c.DurationUs));
        sequence = TimelineProjection.SetSequencePeriod(sequence, ids, 50_000, true);
        Assert.All(sequence, c => Assert.True(c.DurationUs == 50_000 && !c.HasCustomTime));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RemovingReplacement_AfterChangingDuration_RevealsSameSourcePicture(bool dragEdge)
    {
        long[] pts = [0, 40_000, 80_000, 120_000];
        var clip = TimelineVideoClip.CreateSource(80_000, 120_000, 160_000) with { FrameImagePath = "new.png" };
        var slices = TimelineProjection.Build([clip], []).ComputeEffectiveFrameSlices(pts, 160_000);
        Assert.Equal(2, Assert.Single(slices).SourceFrameIndex);
        var edit = dragEdge
            ? TimelineProjection.TrimVideoClipEdge([clip], [], clip.ClipId, false, 10_000, false, sourceFrameStartUs: pts)
            : TimelineProjection.RetimePictures([clip], [], slices, new Dictionary<int, long> { [0] = 50_000 }, 0, false);
        var restored = Assert.Single(edit.VideoClips) with { FrameImagePath = null };
        Assert.Equal(50_000, restored.DurationUs);
        var mapped = TimelineProjection.Build([restored], []).MapTimelineToSource(49_999, pts, 160_000);
        Assert.Equal(2, mapped?.SourceFrameIndex);
        Assert.Equal(80_000, mapped?.SourceUs);
    }

    [Fact]
    public void ProportionalTiming_PreservesRhythmAndHonorsMinimum()
    {
        Assert.Equal(new long[] { 20_000, 60_000 }, TimelineProjection.ScaleDurations([10_000, 30_000], .08));
        Assert.Equal(new long[] { 1_000, 4_000 }, TimelineProjection.ScaleDurations([1_000, 30_000], .005));
    }

    [Fact]
    public void CoverPosition_CanMoveWithoutChangingStill_AndSupportsUndo()
    {
        var history = new EditHistoryStack();
        var original = EditDraftState.CreateInitial().WithCoverFrame(2, 80_000) with
            { Position = new(80_000, true) };
        history.Commit(original);
        var photo = original.WithReplacedCover("clean.jpg");
        history.Commit(photo);
        Assert.False(photo.Position?.FollowsFrame);
        Assert.Equal(80_000, photo.Position?.TimelineUs);
        Assert.Null(photo.SelectedCoverFrameIndex);
        var moved = photo with { Position = new(120_000, false) };
        Assert.True(history.Commit(moved));
        Assert.Equal("clean.jpg", history.Current.ReplacedCoverPath);
        Assert.True(history.Undo());
        Assert.Equal(photo, history.Current);
        Assert.True(history.Redo());
        Assert.Equal(moved, history.Current);
        var changedVideo = moved.WithReplacedVideo("other.mp4");
        Assert.Null(changedVideo.Position);
        Assert.Equal("clean.jpg", changedVideo.ReplacedCoverPath);
        Assert.Null(photo.WithOriginalCover().Position);
        Assert.Null(photo.WithOriginalCover().ReplacedCoverPath);
    }

    [Fact]
    public void CoverPosition_FollowsChosenOccurrenceThroughCutsAndHolds_ButNeverAnIdenticalCopy()
    {
        long[] pts = [0, 40_000, 80_000, 120_000];
        var video = TimelineVideoClip.CreateSource(0, 160_000, 160_000);
        var first = TimelineProjection.Build([video], []);
        var picture = first.PictureAt(83_000, pts, 160_000, 25)!.Value;
        var cut = TimelineProjection.SplitAt([video], [], 80_000, false);
        var split = TimelineProjection.Build(cut.VideoClips, []);
        var located = split.FollowPicture(first.VideoClips[0], picture, pts, 160_000, 25)!.Value;
        Assert.Equal(1, located.ClipIndex);
        var changed = TimelineProjection.RetimePictures(cut.VideoClips, [],
            split.ComputeEffectiveFrameSlices(pts, 160_000, 25),
            new Dictionary<int, long> { [0] = 30_000, [2] = 100_000 }, 2, false);
        var longer = TimelineProjection.Build(changed.VideoClips, []);
        var held = longer.FollowPicture(split.VideoClips[1], located, pts, 160_000, 25)!.Value;
        Assert.Equal(70_000, held.TimelineUs);
        var duplicate = video with { ClipId = Guid.NewGuid(), OccurrenceId = Guid.NewGuid() };
        var removed = TimelineProjection.Build([duplicate], []);
        Assert.Null(removed.FollowPicture(longer.VideoClips[held.ClipIndex], held, pts, 160_000, 25));
    }

    [Fact]
    public void CoverPosition_ResolvesExternalVideoAndImageWithoutMainVideoFrames()
    {
        var clip = TimelineVideoClip.CreateExternalVideo("external.mp4", 120_000) with
            { ExternalFrameStartUs = [0, 40_000, 80_000] };
        var image = TimelineVideoClip.CreateExternalImage("picture.jpg", 100_000);
        var first = TimelineProjection.Build([clip, image], []);
        var selected = first.PictureAt(41_000, [], 0, 25)!.Value;
        Assert.Equal(40_000, selected.SourceUs);
        Assert.Equal(2, first.GetCoverFrameOrdinal(selected, [], 0, 25));
        var next = TimelineProjection.Build([image, clip], []);
        var after = next.FollowPicture(first.VideoClips[0], selected, [], 0, 25)!.Value;
        Assert.Equal(140_000, after.TimelineUs);
        Assert.Equal(3, next.GetCoverFrameOrdinal(after, [], 0, 25));
        Assert.Equal(1, next.GetCoverFrameOrdinal(next.PictureAt(99_999, [], 0, 25)!.Value, [], 0, 25));
    }

    [Fact]
    public void CoverOrdinal_UsesProjectedClipOrderAndSelectedDuplicate()
    {
        var pts = new long[] { 0, 10_000, 20_000, 30_000, 40_000 };
        var trimmed = TimelineVideoClip.CreateSource(10_000, 40_000, 50_000);
        var repeated = TimelineVideoClip.CreateSource(20_000, 40_000, 50_000);
        var projection = TimelineProjection.Build([trimmed, repeated], []);
        var cover = projection.MapSourceFrameToTimeline(2, pts, 50_000, repeated.ClipId);
        Assert.True(cover.HasValue);
        Assert.Equal(4, projection.GetCoverFrameOrdinal(cover.Value, pts, 50_000, 100));

        var reordered = TimelineProjection.Build([repeated, trimmed], []);
        var moved = reordered.MapSourceFrameToTimeline(2, pts, 50_000, repeated.ClipId);
        Assert.True(moved.HasValue);
        Assert.Equal(1, reordered.GetCoverFrameOrdinal(moved.Value, pts, 50_000, 100));
    }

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
    public void MovePictures_ShowsRealCutsAndKeepsOneContinuousSoundtrack()
    {
        var (video, audio) = TimelineProjection.CreateDefaultClips(800_000, true);
        var moved = TimelineProjection.FinishFrameEdit(video, audio,
            TimelineProjection.MovePictures(video, audio, [(200_000, 300_000)], 600_000, 0));
        Assert.Equal(new long[] { 0, 300_000, 200_000, 600_000 }, moved.VideoClips.Select(c => c.SourceStartUs));
        Assert.Equal(4, moved.VideoClips.Select(c => c.LogicalClipId).Distinct().Count());
        var sound = Assert.Single(moved.AudioClips);
        Assert.Null(sound.LinkedVideoClipId);
        Assert.Equal(0L, sound.FixedStartUs);
        Assert.Equal(800_000L, sound.DurationUs);
        var restored = TimelineProjection.FinishFrameEdit(moved.VideoClips, moved.AudioClips,
            TimelineProjection.MovePictures(moved.VideoClips, moved.AudioClips, [(500_000, 600_000)], 200_000, 0));
        Assert.Single(restored.VideoClips.Select(c => c.LogicalClipId).Distinct());
        Assert.Equal(sound, Assert.Single(restored.AudioClips));
        Assert.NotNull(audio[0].LinkedVideoClipId);
    }

    [Fact]
    public void MovePictures_MultiSelectionPreservesManualCutAndUntouchedLinkedSound()
    {
        var (video, audio) = TimelineProjection.CreateDefaultClips(1_200_000, true);
        var cut = TimelineProjection.SplitAt(video, audio, 800_000, true);
        var result = TimelineProjection.FinishFrameEdit(cut.VideoClips, cut.AudioClips,
            TimelineProjection.MovePictures(cut.VideoClips, cut.AudioClips,
                [(100_000, 200_000), (300_000, 400_000)], 600_000, 1));
        Assert.Equal(new long[] { 0, 200_000, 400_000, 100_000, 300_000, 600_000, 800_000 },
            result.VideoClips.Select(c => c.SourceStartUs));
        Assert.Equal(500_000L, result.NextPlayheadTimelineUs);
        Assert.NotEqual(result.VideoClips[^1].LogicalClipId, result.VideoClips[^2].LogicalClipId);
        Assert.Null(result.AudioClips[0].LinkedVideoClipId);
        Assert.Equal(cut.VideoClips[^1].ClipId, result.AudioClips[^1].LinkedVideoClipId);
    }

    [Fact]
    public void DeleteAndExtendPictures_KeepOriginalAudioAndLimitOutputToVideo()
    {
        var (video, audio) = TimelineProjection.CreateDefaultClips(800_000, true);
        var shorter = TimelineProjection.FinishFrameEdit(video, audio,
            TimelineProjection.RippleDeleteFrameSpans(video, audio, [(200_000, 300_000)], false));
        Assert.Equal(800_000, Assert.Single(shorter.AudioClips).DurationUs);
        Assert.NotEqual(shorter.VideoClips[0].LogicalClipId, shorter.VideoClips[1].LogicalClipId);
        var draft = EditDraftState.CreateInitial(EditDocument.FromVideo("source.mp4"))
            .WithTimelineClips(shorter.VideoClips, shorter.AudioClips);
        var op = Assert.Single(EditSavePipeline.BuildFrameEditOps(draft),
            o => o.Kind == NativeMediaService.EditVideoFrameOpKind.TimelineAudioSegment);
        Assert.Equal(700_000, op.DurationUs);
        var longer = TimelineProjection.FinishFrameEdit(shorter.VideoClips, shorter.AudioClips,
            TimelineProjection.InsertFrameClip(shorter.VideoClips, shorter.AudioClips, 200_000,
                TimelineVideoClip.CreateFreezeFrame(0, 300_000), false));
        var ops = EditSavePipeline.BuildFrameEditOps(draft.WithTimelineClips(longer.VideoClips, longer.AudioClips))
            .Where(o => o.Kind == NativeMediaService.EditVideoFrameOpKind.TimelineAudioSegment).ToArray();
        Assert.Equal(new long[] { 800_000, 200_000 }, ops.Select(o => o.DurationUs));
        Assert.True(ops[1].IsSilenceOrMuted);
    }

    [Fact]
    public void ExplicitLinkedMove_CarriesItsBoundAudioToTheNewPosition()
    {
        long[] frames = [0, 12_000, 30_000, 45_000];
        var (video, audio) = TimelineProjection.CreateDefaultClips(60_000, hasAudio: true);

        var edit = TimelineProjection.MoveFrame(video, audio, 30_000, 45_000, 0, isAudioLinked: true);
        var projection = TimelineProjection.Build(edit.VideoClips, edit.AudioClips);

        Assert.True(edit.Changed);
        Assert.Equal(0L, edit.NextPlayheadTimelineUs);
        Assert.Equal(new[] { 2, 0, 1, 3 },
            projection.ComputeEffectiveFrameSlices(frames, 60_000, 60).Select(frame => frame.SourceFrameIndex));
        Assert.Equal(60_000, projection.EffectiveAudioDurationUs);
        Assert.Equal(new long[] { 30_000, 0, 45_000 },
            projection.AudioClips.Select(piece => piece.Clip.SourceStartUs));
        Assert.All(projection.AudioClips, piece =>
            Assert.Equal(piece.TimelineStartUs, projection.FindVideoClip(piece.Clip.LinkedVideoClipId!.Value)!.Value.TimelineStartUs));

        var draft = EditDraftState.CreateInitial(EditDocument.FromVideo("source.mp4"))
            .WithTimelineClips(edit.VideoClips, edit.AudioClips);
        var audioOps = EditSavePipeline.BuildFrameEditOps(draft)
            .Where(op => op.Kind == NativeMediaService.EditVideoFrameOpKind.TimelineAudioSegment);
        Assert.Equal(new long[] { 30_000, 0, 45_000 }, audioOps.Select(op => op.StartUs));
        Assert.Equal(60_000, audioOps.Sum(op => op.DurationUs));
    }

    [Fact]
    public void InternalFrameCuts_KeepLogicalClipAndDeleteAllItsSoundAfterMovingAnotherFrame()
    {
        var (video, audio) = TimelineProjection.CreateDefaultClips(1_200_000, true);
        var isolated = TimelineProjection.IsolateFrame(video, audio, 400_000, 420_000, true);
        Assert.Single(isolated.VideoClips.Select(clip => clip.LogicalClipId).Distinct());
        Assert.True(TimelineProjection.CanSplitAt(isolated.VideoClips, isolated.AudioClips, 410_000, true));
        var explicitCut = TimelineProjection.SplitAt(isolated.VideoClips, isolated.AudioClips, 410_000, true);
        Assert.Equal(2, explicitCut.VideoClips.Select(clip => clip.LogicalClipId).Distinct().Count());

        var moved = TimelineProjection.MoveFrame(isolated.VideoClips, isolated.AudioClips, 400_000, 420_000, 0, true);
        var remaining = moved.VideoClips[1].ClipId;
        var deleted = TimelineProjection.RippleDeleteVideoClip(moved.VideoClips, moved.AudioClips, remaining, true);
        var timeline = TimelineProjection.Build(deleted.VideoClips, deleted.AudioClips);

        Assert.True(deleted.Changed);
        Assert.Equal(20_000, timeline.EffectiveVideoDurationUs);
        Assert.Equal(20_000, timeline.EffectiveAudioDurationUs);
        Assert.All(timeline.AudioClips, span => Assert.NotNull(timeline.FindVideoClip(span.Clip.LinkedVideoClipId!.Value)));
    }

    [Fact]
    public void DetachedSound_KeepsItsPositionAndReportsConflictWhenVideoMovesOverIt()
    {
        var (video, audio) = TimelineProjection.CreateDefaultClips(1_200_000, true);
        var first = TimelineProjection.SplitAt(video, audio, 400_000, true);
        var second = TimelineProjection.SplitAt(first.VideoClips, first.AudioClips, 800_000, true);
        Guid detachedId = second.AudioClips[1].ClipId;
        var detached = TimelineProjection.UnlinkClip(second.VideoClips, second.AudioClips, null, detachedId);

        var reordered = TimelineProjection.ReorderVideoClip(detached.VideoClips, detached.AudioClips,
            detached.VideoClips[2].ClipId, 1, true);
        var timeline = TimelineProjection.Build(reordered.VideoClips, reordered.AudioClips);

        Assert.Equal(400_000, timeline.FindAudioClip(detachedId)!.Value.TimelineStartUs);
        Assert.True(timeline.HasConflictingAudioPlacement());
        Assert.False(TimelineProjection.LinkVideoAndAudioClip(detached.VideoClips, detached.AudioClips,
            detached.VideoClips[2].ClipId, detachedId).Changed);
    }

    [Fact]
    public void UnlinkAndRelink_AppliesToTheWholeLogicalClipAtItsCurrentPosition()
    {
        var (video, audio) = TimelineProjection.CreateDefaultClips(1_200_000, true);
        var split = TimelineProjection.SplitAt(video, audio, 300_000, true);
        var isolated = TimelineProjection.IsolateFrame(split.VideoClips, split.AudioClips, 400_000, 420_000, true);
        Guid groupId = isolated.VideoClips[1].ClipId;
        var detached = TimelineProjection.UnlinkClip(isolated.VideoClips, isolated.AudioClips, groupId, null);
        var sound = Assert.Single(TimelineProjection.Build(detached.VideoClips, detached.AudioClips).AudioClips,
            clip => clip.Clip.LinkedVideoClipId is null);
        Assert.Equal(300_000, sound.TimelineStartUs);
        Assert.Equal(1_200_000, sound.TimelineEndUs);

        var linked = TimelineProjection.LinkVideoAndAudioClip(detached.VideoClips, detached.AudioClips, groupId, sound.Clip.ClipId);
        Assert.True(linked.Changed);
        var projected = TimelineProjection.Build(linked.VideoClips, linked.AudioClips);
        Assert.Equal(projected.VideoClips.Count, projected.AudioClips.Count);
        Assert.All(projected.AudioClips, clip =>
        {
            var owner = projected.FindVideoClip(clip.Clip.LinkedVideoClipId!.Value)!.Value;
            Assert.Equal(owner.TimelineStartUs, clip.TimelineStartUs);
            Assert.Equal(owner.TimelineEndUs, clip.TimelineEndUs);
        });

        var moved = TimelineProjection.ReorderVideoClip(linked.VideoClips, linked.AudioClips, groupId, 0, true);
        Assert.Equal(300_000, TimelineProjection.Build(moved.VideoClips, moved.AudioClips).AudioClips[0].Clip.SourceStartUs);
    }

    [Fact]
    public void DeletingAllAudio_EmitsSilenceInsteadOfRestoringTheSourceTrack()
    {
        var (video, _) = TimelineProjection.CreateDefaultClips(1_200_000, true);
        var silentDoc = EditDocument.FromVideo("source.mp4", durationSeconds: 1.2, hasAudio: false);
        var unmodifiedSilentDraft = EditDraftState.CreateInitial(silentDoc).WithTimelineClips(video, []);
        Assert.False(unmodifiedSilentDraft.HasModifiedTimelineClips(silentDoc));
        Assert.False(unmodifiedSilentDraft.Evaluate(silentDoc).RequiresVideoReencode);

        var explicitlyClearedDraft = EditDraftState.CreateInitial(silentDoc)
            .WithTimelineClips(video, [], audioTrackExplicitlyCleared: true);
        Assert.True(explicitlyClearedDraft.HasModifiedTimelineClips(silentDoc));
        Assert.True(explicitlyClearedDraft.Evaluate(silentDoc).RequiresVideoReencode);

        var audioDoc = EditDocument.FromVideo("source.mp4", durationSeconds: 1.2, hasAudio: true);
        var deletedAudioDraft = EditDraftState.CreateInitial(audioDoc).WithTimelineClips(video, []);
        Assert.True(deletedAudioDraft.HasModifiedTimelineClips(audioDoc));
        Assert.True(deletedAudioDraft.Evaluate(audioDoc).RequiresVideoReencode);

        var audio = Assert.Single(EditSavePipeline.BuildFrameEditOps(deletedAudioDraft),
            op => op.Kind == NativeMediaService.EditVideoFrameOpKind.TimelineAudioSegment);
        Assert.True(audio.IsSilenceOrMuted);
        Assert.Equal(1_200_000, audio.DurationUs);
    }

    [Fact]
    public void TrimmingAShortFrameClipInward_DoesNotExtendIt()
    {
        var (video, audio) = TimelineProjection.CreateDefaultClips(1_200_000, true);
        var edit = TimelineProjection.MoveFrame(video, audio, 400_000, 420_000, 0, true);
        var clip = edit.VideoClips[0];
        Assert.Equal(20_000, clip.DurationUs);
        Assert.False(TimelineProjection.TrimVideoClipEdge(edit.VideoClips, edit.AudioClips, clip.ClipId,
            isStartEdge: true, deltaUs: 5_000, isAudioLinked: true).Changed);
        Assert.False(TimelineProjection.TrimVideoClipEdge(edit.VideoClips, edit.AudioClips, clip.ClipId,
            isStartEdge: false, deltaUs: -5_000, isAudioLinked: true).Changed);
    }

    [Fact]
    public void SetAudioClipVolume_RestoresPreviouslyMutedClipAtItsStoredVolume()
    {
        var (_, audio) = TimelineProjection.CreateDefaultClips(60_000, hasAudio: true);
        Guid id = audio[0].ClipId;
        var muted = TimelineProjection.ToggleMuteAudioClip(audio, id);
        Assert.True(muted[0].IsMuted);
        Assert.Equal(100, muted[0].VolumePercent);

        var restored = TimelineProjection.SetAudioClipVolume(muted, id, 100);
        Assert.False(restored[0].IsMuted);
        Assert.Equal(100, restored[0].VolumePercent);
    }

    [Fact]
    public void SwapFrames_MovesTheSelectedOccurrencesAndKeepsEditedImageLocal()
    {
        var (video, audio) = TimelineProjection.CreateDefaultClips(40_000, hasAudio: false);
        var duplicate = TimelineVideoClip.CreateSource(0, 10_000, 40_000);
        var appended = TimelineProjection.InsertFrameClip(video, audio, 40_000, duplicate, isAudioLinked: false);
        var edited = appended.VideoClips.SetItem(1, duplicate with { FrameImagePath = "replacement.png" });

        var swapped = TimelineProjection.MoveFrame(edited, audio, 40_000, 50_000, 0, isAudioLinked: false, swapEndUs: 10_000);

        Assert.True(swapped.Changed);
        Assert.Equal(duplicate.ClipId, swapped.VideoClips[0].ClipId);
        Assert.Equal("replacement.png", swapped.VideoClips[0].DisplayImagePath);
        Assert.Null(swapped.VideoClips[^1].DisplayImagePath);
        Assert.Equal(0, swapped.VideoClips[^1].SourceStartUs);
    }

    [Fact]
    public void InsertAndDeleteSingleImageAtHighFrameRate_PreservesExactDurationAndAudioAlignment()
    {
        var (video, audio) = TimelineProjection.CreateDefaultClips(50_000, hasAudio: true);
        var image = TimelineVideoClip.CreateExternalImage("picture.png") with { SourceEndUs = 8_333 };
        var inserted = TimelineProjection.InsertFrameClip(video, audio, 8_333, image, isAudioLinked: true);
        var projection = TimelineProjection.Build(inserted.VideoClips, inserted.AudioClips);

        Assert.Equal(8_333, projection.FindVideoClip(image.ClipId)!.Value.TimelineStartUs);
        var silence = Assert.Single(inserted.AudioClips, piece => piece.IsSilenceSpacer);
        Assert.Equal(8_333, silence.DurationUs);
        var deleted = TimelineProjection.RippleDeleteFrameSpans(inserted.VideoClips, inserted.AudioClips,
            [(8_333, 16_666)], isAudioLinked: true);
        Assert.Equal(50_000, TimelineProjection.Build(deleted.VideoClips, deleted.AudioClips).EffectiveVideoDurationUs);
        Assert.Equal(50_000, TimelineProjection.Build(deleted.VideoClips, deleted.AudioClips).EffectiveAudioDurationUs);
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

        // Re-link after explicitly aligning both ends.
        Guid newV0 = splitVOnly.VideoClips[0].ClipId;
        Assert.False(TimelineProjection.LinkVideoAndAudioClip(splitVOnly.VideoClips, splitVOnly.AudioClips, newV0, a0).Changed);
        var splitAudio = TimelineProjection.SplitAt(splitVOnly.VideoClips, splitVOnly.AudioClips,
            750_000L, isAudioLinked: true, selectedAudioClipId: a0);
        var relinked = TimelineProjection.LinkVideoAndAudioClip(splitAudio.VideoClips, splitAudio.AudioClips,
            newV0, splitAudio.AudioClips[0].ClipId);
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

    [Fact]
    public void TrimVideoClipEdge_RightEdge_PlayheadMapsToTrimmedClipLastFrameNotNextClip()
    {
        var frames = Enumerable.Range(0, 60).Select(i => i * 50_000L).ToArray();
        long totalDurUs = 3_000_000L;
        var (v0, a0) = TimelineProjection.CreateDefaultClips(totalDurUs, hasAudio: true);
        var split = TimelineProjection.SplitAt(v0, a0, 1_500_000L, isAudioLinked: true);
        Assert.True(split.Changed);
        Assert.Equal(2, split.VideoClips.Count);

        Guid firstClipId = split.VideoClips[0].ClipId;
        var trimmed = TimelineProjection.TrimVideoClipEdge(
            split.VideoClips, split.AudioClips, firstClipId,
            isStartEdge: false, deltaUs: -300_000L, isAudioLinked: true);

        Assert.True(trimmed.Changed);
        var proj = TimelineProjection.Build(trimmed.VideoClips, trimmed.AudioClips);
        var firstProj = proj.FindVideoClip(firstClipId);
        Assert.NotNull(firstProj);
        Assert.Equal(1_200_000L, firstProj.Value.TimelineEndUs);
        Assert.Equal(firstProj.Value.TimelineEndUs - 1L, trimmed.NextPlayheadTimelineUs);

        // Must map strictly inside the first clip (last frame), NEVER spilling into the second clip's first frame!
        var mapped = proj.MapTimelineToSource(trimmed.NextPlayheadTimelineUs, frames, totalDurUs);
        Assert.NotNull(mapped);
        Assert.Equal(firstClipId, mapped.Value.Clip.ClipId);
        Assert.Equal(0, mapped.Value.ClipIndex);
        Assert.True(mapped.Value.SourceUs < 1_200_000L);
    }

    [Fact]
    public void TrimClipToPlayhead_LeftAndRightBoundaries_RespectsMinDurationAndSyncsLinkedAudio()
    {
        long totalDurUs = 3_000_000L;
        var (v0, a0) = TimelineProjection.CreateDefaultClips(totalDurUs, hasAudio: true);

        // At 0us: cannot trim start (nothing to trim on left), cannot trim end (0 < minClipDurationUs)
        Assert.False(TimelineProjection.CanTrimClipToPlayhead(v0, a0, 0L, trimStartToPlayhead: true, isAudioLinked: true));
        Assert.False(TimelineProjection.CanTrimClipToPlayhead(v0, a0, 0L, trimStartToPlayhead: false, isAudioLinked: true));

        // Trim start to 1.0s ([ / I)
        Assert.True(TimelineProjection.CanTrimClipToPlayhead(v0, a0, 1_000_000L, trimStartToPlayhead: true, isAudioLinked: true));
        var trimIn = TimelineProjection.TrimClipToPlayhead(v0, a0, 1_000_000L, trimStartToPlayhead: true, isAudioLinked: true);
        Assert.True(trimIn.Changed);
        Assert.Equal(1_000_000L, trimIn.VideoClips[0].SourceStartUs);
        Assert.Equal(3_000_000L, trimIn.VideoClips[0].SourceEndUs);
        Assert.Equal(1_000_000L, trimIn.AudioClips[0].SourceStartUs);
        Assert.Equal(3_000_000L, trimIn.AudioClips[0].SourceEndUs);
        Assert.Equal(0L, trimIn.NextPlayheadTimelineUs);

        // Trim end to 1.2s on effective timeline (source 2.2s) (] / O)
        Assert.True(TimelineProjection.CanTrimClipToPlayhead(trimIn.VideoClips, trimIn.AudioClips, 1_200_000L, trimStartToPlayhead: false, isAudioLinked: true));
        var trimOut = TimelineProjection.TrimClipToPlayhead(trimIn.VideoClips, trimIn.AudioClips, 1_200_000L, trimStartToPlayhead: false, isAudioLinked: true);
        Assert.True(trimOut.Changed);
        Assert.Equal(1_000_000L, trimOut.VideoClips[0].SourceStartUs);
        Assert.Equal(2_200_000L, trimOut.VideoClips[0].SourceEndUs);
        Assert.Equal(1_000_000L, trimOut.AudioClips[0].SourceStartUs);
        Assert.Equal(2_200_000L, trimOut.AudioClips[0].SourceEndUs);
        Assert.Equal(1_199_999L, trimOut.NextPlayheadTimelineUs);

        // Min duration protection: remaining < DefaultMinClipDurationUs is rejected
        Assert.False(TimelineProjection.CanTrimClipToPlayhead(
            trimOut.VideoClips, trimOut.AudioClips, 1_180_000L, trimStartToPlayhead: true, isAudioLinked: true));
        Assert.False(TimelineProjection.CanTrimClipToPlayhead(
            trimOut.VideoClips, trimOut.AudioClips, 20_000L, trimStartToPlayhead: false, isAudioLinked: true));
    }

    [Fact]
    public void InsertExternalVideoClipAt_WithAudioOnSilentMainVideo_BackfillsSilenceSpacersAndLinksAudio()
    {
        long mainDurUs = 2_000_000L;
        var (v0, a0) = TimelineProjection.CreateDefaultClips(mainDurUs, hasAudio: false);
        Assert.Empty(a0);

        var extClip = TimelineVideoClip.CreateExternalVideo(@"C:\temp\ext_clip.mp4", 1_000_000L);
        var res = TimelineProjection.InsertExternalVideoClipAt(
            v0, a0, timelineUs: 1_000_000L, extClip, extHasAudio: true, isAudioLinked: true);

        Assert.True(res.Changed);
        Assert.Equal(3, res.VideoClips.Count);
        Assert.Equal(TimelineClipKind.ExternalVideo, res.VideoClips[1].Kind);
        Assert.Equal(3, res.AudioClips.Count);

        // Left & right main video clips get silence spacers; middle external video gets linked real audio with AssetPath
        Assert.True(res.AudioClips[0].IsSilenceSpacer);
        Assert.Equal(res.VideoClips[0].ClipId, res.AudioClips[0].LinkedVideoClipId);
        Assert.Equal(1_000_000L, res.AudioClips[0].DurationUs);

        Assert.False(res.AudioClips[1].IsSilenceSpacer);
        Assert.Equal(extClip.ClipId, res.AudioClips[1].LinkedVideoClipId);
        Assert.Equal(@"C:\temp\ext_clip.mp4", res.AudioClips[1].AssetPath);
        Assert.Equal(1_000_000L, res.AudioClips[1].DurationUs);

        Assert.True(res.AudioClips[2].IsSilenceSpacer);
        Assert.Equal(res.VideoClips[2].ClipId, res.AudioClips[2].LinkedVideoClipId);
        Assert.Equal(1_000_000L, res.AudioClips[2].DurationUs);

        // MapTimelineToSource on ExternalVideo returns SourceFrameIndex == -1 and exact external SourceUs
        var proj = TimelineProjection.Build(res.VideoClips, res.AudioClips);
        var mapped = proj.MapTimelineToSource(1_400_000L, [0L, 500_000L, 1_000_000L, 1_500_000L], mainDurUs);
        Assert.NotNull(mapped);
        Assert.Equal(TimelineClipKind.ExternalVideo, mapped.Value.Clip.Kind);
        Assert.Equal(-1, mapped.Value.SourceFrameIndex);
        Assert.Equal(400_000L, mapped.Value.SourceUs);
    }

    [Fact]
    public void RippleDeleteVideoClips_MultiSelect_DeletesSelectedAndProtectsLastClip()
    {
        long totalDurUs = 3_000_000L;
        var (v0, a0) = TimelineProjection.CreateDefaultClips(totalDurUs, hasAudio: true);
        var s1 = TimelineProjection.SplitAt(v0, a0, 1_000_000L, isAudioLinked: true);
        var s2 = TimelineProjection.SplitAt(s1.VideoClips, s1.AudioClips, 2_000_000L, isAudioLinked: true);
        Assert.Equal(3, s2.VideoClips.Count);
        Assert.Equal(3, s2.AudioClips.Count);

        // Selecting all 3 clips must be rejected (must keep at least 1 clip)
        var allIds = new HashSet<Guid>(s2.VideoClips.Select(c => c.ClipId));
        var rejected = TimelineProjection.RippleDeleteVideoClips(s2.VideoClips, s2.AudioClips, allIds, isAudioLinked: true);
        Assert.False(rejected.Changed);

        // Selecting 2 clips (clip 0 and clip 2) deletes both and their linked audio clips, keeping clip 1
        var twoIds = new HashSet<Guid> { s2.VideoClips[0].ClipId, s2.VideoClips[2].ClipId };
        var deleted = TimelineProjection.RippleDeleteVideoClips(s2.VideoClips, s2.AudioClips, twoIds, isAudioLinked: true);
        Assert.True(deleted.Changed);
        Assert.Single(deleted.VideoClips);
        Assert.Single(deleted.AudioClips);
        Assert.Equal(s2.VideoClips[1].ClipId, deleted.VideoClips[0].ClipId);
        Assert.Equal(s2.VideoClips[1].ClipId, deleted.AudioClips[0].LinkedVideoClipId);
    }

    [Fact]
    public void ComputeEffectiveFrameSlices_StaticImageClips_EmitOneCardPerImageRegardlessOfDuration()
    {
        var img1 = TimelineVideoClip.CreateExternalImage(@"C:\seq\01.png", durationUs: 500_000L);
        var img2 = TimelineVideoClip.CreateExternalImage(@"C:\seq\02.png", durationUs: 1_200_000L);
        var img3 = TimelineVideoClip.CreateExternalImage(@"C:\seq\03.png", durationUs: 100_000L);
        var videos = ImmutableList.Create(img1, img2, img3);
        var proj = TimelineProjection.Build(videos, ImmutableList<TimelineAudioClip>.Empty);

        var slices = proj.ComputeEffectiveFrameSlices(Array.Empty<long>(), 0L, fallbackFps: 30.0);
        Assert.Equal(3, slices.Count);
        Assert.Equal((0L, 500_000L), (slices[0].TimelineStartUs, slices[0].TimelineEndUs));
        Assert.Equal((500_000L, 1_700_000L), (slices[1].TimelineStartUs, slices[1].TimelineEndUs));
        Assert.Equal((1_700_000L, 1_800_000L), (slices[2].TimelineStartUs, slices[2].TimelineEndUs));

        var resized = TimelineProjection.SetStaticClipsDuration(
            videos,
            ImmutableList<TimelineAudioClip>.Empty,
            new HashSet<Guid> { img1.ClipId, img3.ClipId },
            250_000L);
        Assert.True(resized.Changed);
        var projAfter = TimelineProjection.Build(resized.VideoClips, resized.AudioClips);
        Assert.Equal(1_700_000L, projAfter.EffectiveVideoDurationUs);
        Assert.Equal(250_000L, resized.VideoClips[0].DurationUs);
        Assert.Equal(1_200_000L, resized.VideoClips[1].DurationUs);
        Assert.Equal(250_000L, resized.VideoClips[2].DurationUs);
    }
}
