using System;
using System.Collections.Generic;
using LivePhotoBox.Models;
using Xunit;

namespace LivePhotoBox.Core.Tests.Editor;

public sealed class TimelineInteractionStateMachineTests
{
    private static long[] BuildUniformPtsUs(int count, long stepUs = 33_333L)
    {
        var pts = new long[count];
        for (int i = 0; i < count; i++)
            pts[i] = i * stepUs;
        return pts;
    }

    private static TimelineInteractionSnapshot CreateSnapshot(
        int frameCount = 30,
        int selectedIndex = 10,
        int currentCoverIndex = 12,
        int originalCoverIndex = 5,
        bool showOriginalMarker = true,
        long? trimStartUs = null,
        long? trimEndUs = null,
        bool canEditTrim = true,
        bool isPlaying = false,
        long playbackPosUs = 0,
        int playheadFrameIndex = -1,
        TimelineAudioRange selectedAudioRange = default,
        IReadOnlyList<TimelineAudioRange>? mutedAudioRanges = null)
    {
        long[] pts = BuildUniformPtsUs(frameCount);
        long totalUs = frameCount * 33_333L;
        return new TimelineInteractionSnapshot(
            FrameCount: frameCount,
            FrameStartUs: pts,
            TotalDurationUs: totalUs,
            SelectedFrameIndex: selectedIndex,
            CurrentCoverFrameIndex: currentCoverIndex,
            OriginalCoverFrameIndex: originalCoverIndex,
            ShowOriginalCoverMarker: showOriginalMarker,
            EffectiveTrimStartUs: trimStartUs ?? 0L,
            EffectiveTrimEndUs: trimEndUs ?? totalUs,
            CanEditTrim: canEditTrim,
            IsPlaying: isPlaying,
            PlaybackPositionUs: playbackPosUs,
            PlayheadFrameIndex: playheadFrameIndex,
            SelectedAudioRange: selectedAudioRange,
            MutedAudioRanges: mutedAudioRanges);
    }

    [Fact]
    public void ZoomAnchored_ClampsRangeAndPreservesAnchorRatio()
    {
        var sm = new TimelineInteractionStateMachine();
        TimelineZoomResult r1 = sm.ApplyZoomAnchored(
            delta: 1.0,
            anchorViewportX: 400.0,
            oldScrollOffset: 0.0,
            viewportWidth: 800.0,
            frameCount: 60);

        Assert.True(r1.Changed);
        Assert.Equal(2.0, r1.ZoomFactor, 4);
        Assert.Equal(1600.0, r1.Layout.CanvasWidth, 4);
        Assert.Equal(400.0, r1.ScrollOffsetX, 4);

        TimelineZoomResult rMax = sm.ApplyZoomAnchored(99.0, 400.0, r1.ScrollOffsetX, 800.0, 60);
        Assert.True(rMax.Changed);
        double expectedMaxZoom = sm.GetMaxZoomFactor(800.0, 60);
        Assert.Equal(expectedMaxZoom, rMax.ZoomFactor, 4);

        TimelineZoomResult rNoop = sm.ApplyZoomAnchored(1.0, 400.0, rMax.ScrollOffsetX, 800.0, 60);
        Assert.False(rNoop.Changed);

        TimelineZoomResult rReset = sm.ResetZoomAnchored(400.0, rMax.ScrollOffsetX, 800.0, 60);
        Assert.True(rReset.Changed);
        Assert.Equal(DesktopTimelineMath.MinZoomFactor, rReset.ZoomFactor, 4);
        Assert.Equal(0.0, rReset.ScrollOffsetX, 4);
    }

    [Fact]
    public void DisplayModeToggle_SwitchesBetweenFitAndProportional()
    {
        var sm = new TimelineInteractionStateMachine();
        Assert.Equal(TimelineDisplayMode.FitToWidth, sm.DisplayMode);

        DesktopTimelineLayout fit = sm.ComputeLayout(viewportWidth: 800, frameCount: 60);
        Assert.Equal(800.0, fit.CanvasWidth, 4);

        Assert.Equal(TimelineDisplayMode.FrameProportional, sm.ToggleDisplayMode());
        DesktopTimelineLayout prop = sm.ComputeLayout(viewportWidth: 800, frameCount: 60);
        Assert.True(prop.CanvasWidth > 3000.0);
        Assert.Equal(52.0, prop.FrameWidth, 4);
    }

    [Fact]
    public void VisibleFrameRangeAndSlidingPreviewWindow_CullAndClampAccurately()
    {
        var sm = new TimelineInteractionStateMachine();
        sm.SetDisplayMode(TimelineDisplayMode.FrameProportional);
        DesktopTimelineLayout layout = sm.ComputeLayout(viewportWidth: 400, frameCount: 100);

        TimelineFrameRange visible = TimelineInteractionStateMachine.ComputeVisibleFrameRange(
            layout, scrollOffsetX: 520.0, viewportWidth: 400.0, frameCount: 100, prefetchMarginFrames: 4);

        Assert.False(visible.IsEmpty);
        Assert.True(visible.FirstFrameIndex >= 4 && visible.FirstFrameIndex <= 8);
        Assert.True(visible.LastFrameIndex >= 18 && visible.LastFrameIndex <= 24);

        TimelineFrameRange windowAtStart = TimelineInteractionStateMachine.ComputeSlidingPreviewWindow(2, 50, radius: 6);
        Assert.Equal(0, windowAtStart.FirstFrameIndex);
        Assert.Equal(8, windowAtStart.LastFrameIndex);

        TimelineFrameRange windowAtEnd = TimelineInteractionStateMachine.ComputeSlidingPreviewWindow(48, 50, radius: 6);
        Assert.Equal(42, windowAtEnd.FirstFrameIndex);
        Assert.Equal(49, windowAtEnd.LastFrameIndex);

        Assert.True(TimelineInteractionStateMachine.ComputeVisibleFrameRange(layout, 0, 400, 0).IsEmpty);
        Assert.True(TimelineInteractionStateMachine.ComputeSlidingPreviewWindow(0, 0).IsEmpty);
    }

    [Fact]
    public void CoverPinHitTest_PrioritizesNearestPinAndSeparatesRulerFilmstripAndAudioLanes()
    {
        var sm = new TimelineInteractionStateMachine();
        TimelineInteractionSnapshot snap = CreateSnapshot(frameCount: 30, currentCoverIndex: 15, originalCoverIndex: 5, showOriginalMarker: true);
        DesktopTimelineLayout layout = sm.ComputeLayout(viewportWidth: 900, frameCount: 30);

        double currX = DesktopTimelineMath.FrameIndexToCenterX(15, 30, layout);
        double origX = DesktopTimelineMath.FrameIndexToCenterX(5, 30, layout);

        TimelinePointerAction currAction = sm.OnPointerPressed(currX + 2.0, 22.0, in snap, layout);
        Assert.Equal(TimelinePointerActionKind.JumpToCurrentCover, currAction.Kind);
        Assert.Equal(15, currAction.FrameIndex);
        Assert.True(currAction.StopPlayback);
        Assert.False(sm.IsDragging);

        TimelinePointerAction origAction = sm.OnPointerPressed(origX - 2.0, 20.0, in snap, layout);
        Assert.Equal(TimelinePointerActionKind.JumpToOriginalCover, origAction.Kind);
        Assert.Equal(5, origAction.FrameIndex);

        // Clicking in the filmstrip lane selects the frame WITHOUT moving Playhead or stopping playback
        TimelinePointerAction selectAction = sm.OnPointerPressed(currX, 50.0, in snap, layout);
        Assert.Equal(TimelinePointerActionKind.SelectSingleFrame, selectAction.Kind);
        Assert.Equal(15, selectAction.FrameIndex);
        Assert.False(selectAction.StopPlayback);
        Assert.True(sm.IsDragging);
        _ = sm.OnPointerReleased(currX, 50.0, in snap, layout, commitTrim: false);

        // Clicking on the top ruler scrubs the Playhead and stops playback
        var smScrub = new TimelineInteractionStateMachine();
        TimelinePointerAction rulerScrub = smScrub.OnPointerPressed(currX, 6.0, in snap, layout);
        Assert.Equal(TimelinePointerActionKind.ScrubFrame, rulerScrub.Kind);
        Assert.Equal(15, rulerScrub.FrameIndex);
        Assert.True(rulerScrub.StopPlayback);
        _ = smScrub.OnPointerReleased(currX, 6.0, in snap, layout, commitTrim: false);

        // Plain click/press on Audio Waveform starts free-form audio selection WITHOUT hijacking Playhead; Alt+Click scrubs!
        TimelinePointerAction waveAudioPress = smScrub.OnPointerPressed(origX, 95.0, in snap, layout);
        Assert.Equal(TimelinePointerActionKind.None, waveAudioPress.Kind);
        Assert.Equal(TimelineDragMode.AudioRangeNew, smScrub.DragMode);
        Assert.False(waveAudioPress.StopPlayback);
        _ = smScrub.OnPointerReleased(origX, 95.0, in snap, layout, commitTrim: false);

        TimelinePointerAction waveAltScrub = smScrub.OnPointerPressed(origX, 95.0, in snap, layout, TimelinePointerModifiers.Alt);
        Assert.Equal(TimelinePointerActionKind.ScrubFrame, waveAltScrub.Kind);
        Assert.Equal(5, waveAltScrub.FrameIndex);
        Assert.True(waveAltScrub.StopPlayback);
    }

    [Fact]
    public void LeftAlignedPlayheadAndDualCursorOrthogonality_ZeroPlayPauseJumpAndRightwardFrameSpanBar()
    {
        var sm = new TimelineInteractionStateMachine();
        long[] pts = BuildUniformPtsUs(40);
        long totalUs = 40 * 33_333L;
        var snap = new TimelineInteractionSnapshot(
            FrameCount: 40,
            FrameStartUs: pts,
            TotalDurationUs: totalUs,
            SelectedFrameIndex: -1,
            CurrentCoverFrameIndex: 10,
            OriginalCoverFrameIndex: -1,
            ShowOriginalCoverMarker: false,
            EffectiveTrimStartUs: 0L,
            EffectiveTrimEndUs: totalUs,
            CanEditTrim: true,
            IsPlaying: true,
            PlaybackPositionUs: 20 * 33_333L,
            PlayheadFrameIndex: 20,
            PlayheadPositionUs: 20 * 33_333L);

        DesktopTimelineLayout layout = sm.ComputeLayout(viewportWidth: 800, frameCount: 40);
        double playheadWhilePlayingX = TimelineInteractionStateMachine.GetPlayheadCanvasX(in snap, layout);

        // Frame 0 left-aligned Playhead sits strictly at TrackLeft (0.00s)!
        var snapFrameZero = snap with { IsPlaying = false, PlayheadFrameIndex = 0, PlayheadPositionUs = 0L };
        Assert.Equal(layout.TrackLeft, TimelineInteractionStateMachine.GetPlayheadCanvasX(in snapFrameZero, layout), 6);

        // 1. Plain filmstrip click on frame 6 -> SelectSingleFrame, StopPlayback = false
        double f6X = DesktopTimelineMath.FrameCenterXByPts(6, 40, pts, totalUs, layout);
        TimelinePointerAction click6 = sm.OnPointerPressed(f6X, 48.0, in snap, layout, TimelinePointerModifiers.None, clickCount: 1);
        Assert.Equal(TimelinePointerActionKind.SelectSingleFrame, click6.Kind);
        Assert.Equal(6, click6.FrameIndex);
        Assert.False(click6.StopPlayback);
        _ = sm.OnPointerReleased(f6X, 48.0, in snap, layout, commitTrim: false);

        // Left-aligned Playhead at frame 20 has 0.0px jump between IsPlaying(20 * step) and Paused(PlayheadFrameIndex = 20)!
        var snapAfterSelect = snap with { IsPlaying = false, SelectedFrameIndex = 6 };
        double pausedPlayheadX = TimelineInteractionStateMachine.GetPlayheadCanvasX(in snapAfterSelect, layout);
        double expectedBoundary20X = DesktopTimelineMath.FrameBoundaryToXByPts(20, 40, pts, totalUs, layout);
        Assert.Equal(expectedBoundary20X, pausedPlayheadX, 5);
        Assert.Equal(playheadWhilePlayingX, pausedPlayheadX, 5);

        // Verify PR-style rightward Frame Span Bar covers [Boundary(20), Boundary(21)] when zoomed in
        sm.SetDisplayMode(TimelineDisplayMode.FrameProportional);
        DesktopTimelineLayout zoomedLayout = sm.ComputeLayout(viewportWidth: 800, frameCount: 40);
        TimelinePlayheadSpan phSpan = TimelineInteractionStateMachine.GetPlayheadFrameSpan(in snapAfterSelect, zoomedLayout);
        Assert.Equal(DesktopTimelineMath.FrameBoundaryToXByPts(20, 40, pts, totalUs, zoomedLayout), phSpan.HeadX, 5);
        Assert.Equal(DesktopTimelineMath.FrameBoundaryToXByPts(21, 40, pts, totalUs, zoomedLayout), phSpan.SpanRightX, 5);
        Assert.True(phSpan.SpanRightX - phSpan.HeadX >= 50.0);

        // Switch back to FitToWidth for remaining selection tests
        sm.SetDisplayMode(TimelineDisplayMode.FitToWidth);

        // 2. Shift+Click on frame 12 -> SelectFrameRange [6..12]
        double f12X = DesktopTimelineMath.FrameCenterXByPts(12, 40, pts, totalUs, layout);
        TimelinePointerAction shiftClick12 = sm.OnPointerPressed(
            f12X, 48.0, in snapAfterSelect, layout, TimelinePointerModifiers.Shift, clickCount: 1);
        Assert.Equal(TimelinePointerActionKind.SelectFrameRange, shiftClick12.Kind);
        Assert.Equal(6, shiftClick12.AnchorFrameIndex);
        Assert.Equal(12, shiftClick12.FrameIndex);
        Assert.False(shiftClick12.StopPlayback);
        _ = sm.OnPointerReleased(f12X, 48.0, in snapAfterSelect, layout, commitTrim: false);

        // 3. Ctrl+Click on frame 9 -> ToggleFrameSelection
        double f9X = DesktopTimelineMath.FrameCenterXByPts(9, 40, pts, totalUs, layout);
        TimelinePointerAction ctrlClick9 = sm.OnPointerPressed(
            f9X, 48.0, in snapAfterSelect, layout, TimelinePointerModifiers.Control, clickCount: 1);
        Assert.Equal(TimelinePointerActionKind.ToggleFrameSelection, ctrlClick9.Kind);
        Assert.Equal(9, ctrlClick9.FrameIndex);
        Assert.False(ctrlClick9.StopPlayback);

        // 4. Drag across filmstrip from frame 3 to frame 8 -> upgrades to SelectFrameRange
        double f3X = DesktopTimelineMath.FrameCenterXByPts(3, 40, pts, totalUs, layout);
        double f8X = DesktopTimelineMath.FrameCenterXByPts(8, 40, pts, totalUs, layout);
        _ = sm.OnPointerPressed(f3X, 48.0, in snapAfterSelect, layout, TimelinePointerModifiers.None, clickCount: 1);
        TimelinePointerAction dragRange = sm.OnPointerMoved(f8X, 48.0, in snapAfterSelect, layout);
        Assert.Equal(TimelinePointerActionKind.SelectFrameRange, dragRange.Kind);
        Assert.Equal(3, dragRange.AnchorFrameIndex);
        Assert.Equal(8, dragRange.FrameIndex);
        _ = sm.OnPointerReleased(f8X, 48.0, in snapAfterSelect, layout, commitTrim: false);

        // 5. Double-click on frame 8 -> AlignPlayheadToFrame
        TimelinePointerAction dblClick8 = sm.OnPointerPressed(
            f8X, 48.0, in snapAfterSelect, layout, TimelinePointerModifiers.None, clickCount: 2);
        Assert.Equal(TimelinePointerActionKind.AlignPlayheadToFrame, dblClick8.Kind);
        Assert.Equal(8, dblClick8.FrameIndex);
        Assert.True(dblClick8.StopPlayback);
    }

    [Fact]
    public void UnifiedTrimHandles_SpanBothVideoAndAudioTracksWithoutBlockingFirstOrLastFrame()
    {
        var sm = new TimelineInteractionStateMachine();
        TimelineInteractionSnapshot snap = CreateSnapshot(frameCount: 20, selectedIndex: -1, currentCoverIndex: 10, originalCoverIndex: -1, showOriginalMarker: false);
        DesktopTimelineLayout layout = sm.ComputeLayout(viewportWidth: 800, frameCount: 20);
        TimelineTrimGeometry trimGeom = TimelineInteractionStateMachine.ResolveFrameSnappedTrimGeometry(in snap, layout);

        // First & last video frames remain 100% clickable at center
        double frame0CenterX = DesktopTimelineMath.FrameCenterXByPts(0, 20, snap.FrameStartUs, snap.TotalDurationUs, layout);
        double lastFrameCenterX = DesktopTimelineMath.FrameCenterXByPts(19, 20, snap.FrameStartUs, snap.TotalDurationUs, layout);

        TimelinePointerAction clickFirst = sm.OnPointerPressed(frame0CenterX, 48.0, in snap, layout);
        Assert.Equal(TimelinePointerActionKind.SelectSingleFrame, clickFirst.Kind);
        Assert.Equal(0, clickFirst.FrameIndex);
        _ = sm.OnPointerReleased(frame0CenterX, 48.0, in snap, layout, commitTrim: false);

        TimelinePointerAction clickLast = sm.OnPointerPressed(lastFrameCenterX, 48.0, in snap, layout);
        Assert.Equal(TimelinePointerActionKind.SelectSingleFrame, clickLast.Kind);
        Assert.Equal(19, clickLast.FrameIndex);
        _ = sm.OnPointerReleased(lastFrameCenterX, 48.0, in snap, layout, commitTrim: false);

        // Grabbing Trim Start on the AUDIO waveform track (Y = 98.0) hits and drags TrimStart cleanly!
        TimelinePointerAction hoverAudioTrim = sm.OnPointerMoved(trimGeom.StartEdgeX - 3.0, 98.0, in snap, layout);
        Assert.Equal(TimelineCursorKind.SizeWestEast, hoverAudioTrim.Cursor);
        Assert.Equal(TimelineTrimHandleHit.Start, sm.HoveredTrimHandle);

        TimelinePointerAction pressAudioTrim = sm.OnPointerPressed(trimGeom.StartEdgeX - 3.0, 98.0, in snap, layout);
        Assert.Equal(TimelinePointerActionKind.PreviewTrim, pressAudioTrim.Kind);
        Assert.Equal(TimelineDragMode.TrimStart, sm.DragMode);

        double b3X = DesktopTimelineMath.FrameBoundaryToX(3, 20, layout);
        TimelinePointerAction moveAudioTrim = sm.OnPointerMoved(b3X, 98.0, in snap, layout);
        Assert.Equal(3 * 33_333L, moveAudioTrim.TrimStartUs);

        TimelinePointerAction releaseAudioTrim = sm.OnPointerReleased(b3X, 98.0, in snap, layout, commitTrim: true);
        Assert.Equal(TimelinePointerActionKind.CommitTrim, releaseAudioTrim.Kind);
        Assert.Equal(3 * 33_333L, releaseAudioTrim.TrimStartUs);
    }

    [Fact]
    public void AudioWaveformFreeFormSelection_SelectsSubFrameMicrosecondsResizesEdgesAndClicksMutedSpans()
    {
        var sm = new TimelineInteractionStateMachine();
        var mutedSpan = new TimelineAudioRange(150_000L, 280_000L);
        TimelineInteractionSnapshot snap = CreateSnapshot(
            frameCount: 30,
            currentCoverIndex: -1,
            originalCoverIndex: -1,
            showOriginalMarker: false,
            playheadFrameIndex: 18,
            mutedAudioRanges: [mutedSpan]);
        DesktopTimelineLayout layout = sm.ComputeLayout(viewportWidth: 1000, frameCount: 30);

        // 1. Sweep an arbitrary sub-frame microsecond interval [412_000us .. 678_000us] (not aligned to 33_333us frames!)
        double xStart = DesktopTimelineMath.TimeUsToX(412_000L, snap.TotalDurationUs, layout);
        double xEnd = DesktopTimelineMath.TimeUsToX(678_000L, snap.TotalDurationUs, layout);

        _ = sm.OnPointerPressed(xStart, 95.0, in snap, layout);
        TimelinePointerAction dragAudio = sm.OnPointerMoved(xEnd, 95.0, in snap, layout, TimelinePointerModifiers.Shift);
        Assert.Equal(TimelinePointerActionKind.SelectAudioRange, dragAudio.Kind);
        Assert.InRange(Math.Abs(dragAudio.AudioRange.StartUs - 412_000L), 0L, 2_000L);
        Assert.InRange(Math.Abs(dragAudio.AudioRange.EndUs - 678_000L), 0L, 2_000L);
        _ = sm.OnPointerReleased(xEnd, 95.0, in snap, layout);

        // 2. Dragging right edge of existing SelectedAudioRange resizes cleanly with SizeWestEast cursor
        var snapWithSel = snap with { SelectedAudioRange = dragAudio.AudioRange };
        TimelinePointerAction hoverRightEdge = sm.OnPointerMoved(xEnd + 2.0, 95.0, in snapWithSel, layout);
        Assert.Equal(TimelineCursorKind.SizeWestEast, hoverRightEdge.Cursor);

        double xExpanded = DesktopTimelineMath.TimeUsToX(815_000L, snap.TotalDurationUs, layout);
        _ = sm.OnPointerPressed(xEnd + 2.0, 95.0, in snapWithSel, layout);
        TimelinePointerAction resizeMove = sm.OnPointerMoved(xExpanded, 95.0, in snapWithSel, layout, TimelinePointerModifiers.Shift);
        Assert.Equal(TimelinePointerActionKind.SelectAudioRange, resizeMove.Kind);
        Assert.InRange(Math.Abs(resizeMove.AudioRange.StartUs - 412_000L), 0L, 2_000L);
        Assert.InRange(Math.Abs(resizeMove.AudioRange.EndUs - 815_000L), 0L, 2_000L);
        _ = sm.OnPointerReleased(xExpanded, 95.0, in snapWithSel, layout);

        // 3. Single click inside an already-muted span selects that muted span for instant restore!
        double mutedMidX = DesktopTimelineMath.TimeUsToX(200_000L, snap.TotalDurationUs, layout);
        _ = sm.OnPointerPressed(mutedMidX, 95.0, in snap, layout);
        TimelinePointerAction clickMutedRelease = sm.OnPointerReleased(mutedMidX, 95.0, in snap, layout);
        Assert.Equal(TimelinePointerActionKind.SelectAudioRange, clickMutedRelease.Kind);
        Assert.Equal(mutedSpan, clickMutedRelease.AudioRange);

        // 4. Single click on unmuted empty area clears active audio selection
        double emptyAudioX = DesktopTimelineMath.TimeUsToX(50_000L, snap.TotalDurationUs, layout);
        _ = sm.OnPointerPressed(emptyAudioX, 95.0, in snapWithSel, layout);
        TimelinePointerAction clickEmptyRelease = sm.OnPointerReleased(emptyAudioX, 95.0, in snapWithSel, layout);
        Assert.Equal(TimelinePointerActionKind.ClearAudioSelection, clickEmptyRelease.Kind);
    }

    [Fact]
    public void MagneticSnappingAndPlaybackPageScroll_SnapToPlayheadUnlessShiftAndAdvancePagesCleanly()
    {
        var sm = new TimelineInteractionStateMachine();
        TimelineInteractionSnapshot snap = CreateSnapshot(
            frameCount: 30,
            currentCoverIndex: -1,
            originalCoverIndex: -1,
            showOriginalMarker: false,
            playheadFrameIndex: 12);
        sm.SetDisplayMode(TimelineDisplayMode.FrameProportional);
        DesktopTimelineLayout layout = sm.ComputeLayout(viewportWidth: 600, frameCount: 30);
        TimelineTrimGeometry trim = TimelineInteractionStateMachine.ResolveFrameSnappedTrimGeometry(in snap, layout);

        double playheadX = TimelineInteractionStateMachine.GetPlayheadCanvasX(in snap, layout);

        // Grab TrimStart and drag within 5px of Playhead -> snaps to Playhead frame boundary (12) and exposes ActiveSnapGuideX!
        _ = sm.OnPointerPressed(trim.StartEdgeX, 48.0, in snap, layout);
        TimelinePointerAction snappedMove = sm.OnPointerMoved(playheadX + 4.5, 48.0, in snap, layout, TimelinePointerModifiers.None);
        Assert.Equal(TimelinePointerActionKind.PreviewTrim, snappedMove.Kind);
        Assert.Equal(12, sm.TrimDragStartBoundary);
        Assert.NotNull(sm.ActiveSnapGuideX);
        Assert.Equal(playheadX, sm.ActiveSnapGuideX!.Value, 4);

        // Holding Shift bypasses magnetic snap guide!
        _ = sm.OnPointerMoved(playheadX + 4.5, 48.0, in snap, layout, TimelinePointerModifiers.Shift);
        Assert.Null(sm.ActiveSnapGuideX);
        _ = sm.OnPointerReleased(playheadX, 48.0, in snap, layout, commitTrim: false);

        // Playback Page Auto-Scroll: stays put inside viewport, flips page cleanly when crossing right margin
        Assert.Equal(100.0, TimelineInteractionStateMachine.ComputePlaybackPageScrollOffset(
            currentScrollOffset: 100.0, viewportWidth: 500.0, canvasWidth: 2000.0, playheadCanvasX: 450.0), 5);

        double flippedOffset = TimelineInteractionStateMachine.ComputePlaybackPageScrollOffset(
            currentScrollOffset: 100.0, viewportWidth: 500.0, canvasWidth: 2000.0, playheadCanvasX: 590.0, rightTriggerMarginPx: 24.0, leftLeadPaddingPx: 36.0);
        Assert.Equal(590.0 - 36.0, flippedOffset, 5);
    }

    [Fact]
    public void BatchDeleteSkipPlaybackAndMinimalRevealScroll_EnforceInvariants()
    {
        var allIndices = new[] { 0, 1, 2, 3 };
        var (shouldDel, targets) = TimelineInteractionStateMachine.ResolveBatchDeleteOrRestore(allIndices, 4, new HashSet<int>());
        Assert.True(shouldDel);
        Assert.Equal(3, targets.Count);

        var deletedSet = new HashSet<int>(targets);
        var (shouldRestore, restoreTargets) = TimelineInteractionStateMachine.ResolveBatchDeleteOrRestore(targets, 4, deletedSet);
        Assert.False(shouldRestore);
        Assert.Equal(3, restoreTargets.Count);

        long[] pts = BuildUniformPtsUs(10, stepUs: 100_000L);
        var delRun = new HashSet<int> { 2, 3, 4 };
        bool skipped = TimelineInteractionStateMachine.TryResolveDeletedPlaybackSkipUs(
            currentPlaybackUs: 215_000L,
            frameStartUs: pts,
            totalDurationUs: 1_000_000L,
            effectiveEndUs: 1_000_000L,
            deletedFrameIndices: delRun,
            out long skipTargetUs);
        Assert.True(skipped);
        Assert.Equal(500_000L, skipTargetUs);

        Assert.False(TimelineInteractionStateMachine.TryResolveDeletedPlaybackSkipUs(
            120_000L, pts, 1_000_000L, 1_000_000L, delRun, out _));

        double unchanged = TimelineInteractionStateMachine.ComputeMinimalRevealScrollOffset(
            currentScrollOffset: 200.0,
            viewportWidth: 600.0,
            targetLeftX: 350.0,
            targetRightX: 400.0,
            canvasWidth: 2400.0);
        Assert.Equal(200.0, unchanged, 6);

        double revealRight = TimelineInteractionStateMachine.ComputeMinimalRevealScrollOffset(
            currentScrollOffset: 200.0,
            viewportWidth: 600.0,
            targetLeftX: 810.0,
            targetRightX: 850.0,
            canvasWidth: 2400.0,
            edgePaddingPx: 24.0);
        Assert.Equal(850.0 + 24.0 - 600.0, revealRight, 6);
    }

    [Fact]
    public void TrimHandleDrag_SnapsToFrameBoundariesEnforcesMinOneFrameAndCommitsOnRelease()
    {
        var sm = new TimelineInteractionStateMachine();
        TimelineInteractionSnapshot snap = CreateSnapshot(
            frameCount: 20, currentCoverIndex: -1, originalCoverIndex: -1, showOriginalMarker: false, trimStartUs: 0, trimEndUs: 20 * 33_333L);
        DesktopTimelineLayout layout = sm.ComputeLayout(viewportWidth: 800, frameCount: 20);
        TimelineTrimGeometry trimGeom = TimelineInteractionStateMachine.ResolveFrameSnappedTrimGeometry(in snap, layout);

        TimelinePointerAction press = sm.OnPointerPressed(trimGeom.StartEdgeX, 45.0, in snap, layout);
        Assert.Equal(TimelinePointerActionKind.PreviewTrim, press.Kind);
        Assert.Equal(TimelineDragMode.TrimStart, sm.DragMode);
        Assert.Equal(TimelineCursorKind.SizeWestEast, press.Cursor);
        Assert.True(press.CapturePointer);

        double pastEndX = DesktopTimelineMath.FrameBoundaryToX(20, 20, layout) + 40.0;
        TimelinePointerAction moveClamped = sm.OnPointerMoved(pastEndX, 45.0, in snap, layout);
        Assert.Equal(TimelinePointerActionKind.PreviewTrim, moveClamped.Kind);
        Assert.Equal(19, sm.TrimDragStartBoundary);
        Assert.Equal(20, sm.TrimDragEndBoundary);
        Assert.True(moveClamped.TrimEndUs > moveClamped.TrimStartUs);

        double b4X = DesktopTimelineMath.FrameBoundaryToX(4, 20, layout);
        TimelinePointerAction moveB4 = sm.OnPointerMoved(b4X, 45.0, in snap, layout);
        Assert.Equal(4, sm.TrimDragStartBoundary);
        Assert.Equal(4 * 33_333L, moveB4.TrimStartUs);

        TimelinePointerAction release = sm.OnPointerReleased(b4X, 45.0, in snap, layout, commitTrim: true);
        Assert.Equal(TimelinePointerActionKind.CommitTrim, release.Kind);
        Assert.Equal(4 * 33_333L, release.TrimStartUs);
        Assert.Equal(20 * 33_333L, release.TrimEndUs);
        Assert.True(release.ReleasePointer);
        Assert.False(sm.IsDragging);
    }

    [Fact]
    public void DeletedSegmentsAndLastFrameGuard_ComputeCorrectIntervals()
    {
        var deleted = new HashSet<int> { 2, 3, 4, 9, 11, 12, -1, 999 };
        IReadOnlyList<TimelineDeletedSegment> segments = TimelineInteractionStateMachine.ComputeDeletedSegments(15, deleted);

        Assert.Equal(3, segments.Count);
        Assert.Equal(new TimelineDeletedSegment(2, 4), segments[0]);
        Assert.Equal(3, segments[0].Count);
        Assert.Equal(new TimelineDeletedSegment(9, 9), segments[1]);
        Assert.Equal(new TimelineDeletedSegment(11, 12), segments[2]);

        var almostAll = new HashSet<int> { 1, 2 };
        Assert.False(TimelineInteractionStateMachine.CanToggleDeleteFrame(0, 3, almostAll));
        Assert.True(TimelineInteractionStateMachine.CanToggleDeleteFrame(1, 3, almostAll));
    }

    [Fact]
    public void HoverAndExit_UpdatesCursorsAndClearsCleanly()
    {
        var sm = new TimelineInteractionStateMachine();
        TimelineInteractionSnapshot snap = CreateSnapshot(frameCount: 20, currentCoverIndex: 10, showOriginalMarker: false);
        DesktopTimelineLayout layout = sm.ComputeLayout(viewportWidth: 800, frameCount: 20);

        double coverX = DesktopTimelineMath.FrameIndexToCenterX(10, 20, layout);
        TimelinePointerAction hoverPin = sm.OnPointerMoved(coverX, 22.0, in snap, layout);
        Assert.Equal(TimelineCursorKind.Hand, hoverPin.Cursor);
        Assert.Equal(TimelineCoverPinKind.Current, sm.HoveredCoverPin);

        TimelineTrimGeometry trim = TimelineInteractionStateMachine.ResolveFrameSnappedTrimGeometry(in snap, layout);
        TimelinePointerAction hoverTrim = sm.OnPointerMoved(trim.EndEdgeX, 48.0, in snap, layout);
        Assert.Equal(TimelineCursorKind.SizeWestEast, hoverTrim.Cursor);
        Assert.Equal(TimelineTrimHandleHit.End, sm.HoveredTrimHandle);

        Assert.True(sm.OnPointerExited());
        Assert.Null(sm.HoverCanvasX);
        Assert.Equal(TimelineTrimHandleHit.None, sm.HoveredTrimHandle);
        Assert.Equal(TimelineCoverPinKind.None, sm.HoveredCoverPin);
        Assert.False(sm.OnPointerExited());
    }

    [Fact]
    public void EdgeAutoScrollVelocity_ClassifiesSlowMediumFastTiersAndAdvancesEvenWhenStationary()
    {
        const double vw = 800.0;
        const double canvasW = 2400.0;

        // 1. Safe interior returns None / 0 velocity
        Assert.Equal((TimelineAutoScrollTier.None, 0.0),
            TimelineInteractionStateMachine.ComputeEdgeAutoScrollVelocity(pointerViewportX: 400.0, viewportWidth: vw));

        // 2. Right side stepped speed tiers (Slow -> Medium -> Fast), independent of hand delta!
        var (rSlowTier, rSlowVel) = TimelineInteractionStateMachine.ComputeEdgeAutoScrollVelocity(795.0, vw, innerEdgeZonePx: 20.0);
        var (rMedTier, rMedVel) = TimelineInteractionStateMachine.ComputeEdgeAutoScrollVelocity(850.0, vw, innerEdgeZonePx: 20.0);
        var (rFastTier, rFastVel) = TimelineInteractionStateMachine.ComputeEdgeAutoScrollVelocity(950.0, vw, innerEdgeZonePx: 20.0);

        Assert.Equal(TimelineAutoScrollTier.Slow, rSlowTier);
        Assert.Equal(TimelineInteractionStateMachine.AutoScrollSlowSpeedPxPerSec, rSlowVel, 5);
        Assert.Equal(TimelineAutoScrollTier.Medium, rMedTier);
        Assert.Equal(TimelineInteractionStateMachine.AutoScrollMediumSpeedPxPerSec, rMedVel, 5);
        Assert.Equal(TimelineAutoScrollTier.Fast, rFastTier);
        Assert.Equal(TimelineInteractionStateMachine.AutoScrollFastSpeedPxPerSec, rFastVel, 5);

        // 3. Left side symmetric negative velocity tiers
        var (lSlowTier, lSlowVel) = TimelineInteractionStateMachine.ComputeEdgeAutoScrollVelocity(5.0, vw, innerEdgeZonePx: 20.0);
        var (lMedTier, lMedVel) = TimelineInteractionStateMachine.ComputeEdgeAutoScrollVelocity(-50.0, vw, innerEdgeZonePx: 20.0);
        var (lFastTier, lFastVel) = TimelineInteractionStateMachine.ComputeEdgeAutoScrollVelocity(-150.0, vw, innerEdgeZonePx: 20.0);

        Assert.Equal(TimelineAutoScrollTier.Slow, lSlowTier);
        Assert.Equal(-rSlowVel, lSlowVel, 5);
        Assert.Equal(TimelineAutoScrollTier.Medium, lMedTier);
        Assert.Equal(-rMedVel, lMedVel, 5);
        Assert.Equal(TimelineAutoScrollTier.Fast, lFastTier);
        Assert.Equal(-rFastVel, lFastVel, 5);

        // 4. AdvanceAutoScrollOffset advances continuously on timer ticks even when mouse is held completely stationary outside!
        double cur = 300.0;
        double next1 = TimelineInteractionStateMachine.AdvanceAutoScrollOffset(cur, vw, canvasW, rMedVel, dtSeconds: 0.016);
        double next2 = TimelineInteractionStateMachine.AdvanceAutoScrollOffset(next1, vw, canvasW, rMedVel, dtSeconds: 0.016);
        Assert.True(next1 > cur);
        Assert.Equal(next1 - cur, next2 - next1, 5);

        // Clamps cleanly at [0, maxScroll]
        Assert.Equal(canvasW - vw, TimelineInteractionStateMachine.AdvanceAutoScrollOffset(1598.0, vw, canvasW, rFastVel, dtSeconds: 0.016), 5);
        Assert.Equal(0.0, TimelineInteractionStateMachine.AdvanceAutoScrollOffset(2.0, vw, canvasW, lFastVel, dtSeconds: 0.016), 5);
    }
}
