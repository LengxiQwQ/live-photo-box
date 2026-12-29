using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using LivePhotoBox.Media;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using LivePhotoBox.ViewModels;

namespace LivePhotoBox.Controls.Editor.Timeline;

internal enum TimelineDragKind
{
    None = 0,
    ScrubPlayhead = 1,
    TrimVideoStart = 2,
    TrimVideoEnd = 3,
    TrimAudioStart = 4,
    TrimAudioEnd = 5,
    ReorderVideoClip = 6,
    ReorderAudioClip = 7,
    ReorderFrame = 20,
    MiddlePan = 8
}

internal readonly record struct TimelineRenderState(
    double CanvasWidth,
    double ViewportLeft,
    double ViewportWidth,
    double ZoomFactor,
    TimelineDisplayMode DisplayMode,
    bool IsDark,
    TimeSpan? LivePlaybackPosition,
    TimelineDragKind DragKind,
    Guid DragClipId,
    int DragOrigClipIndex,
    double DragCurrentCanvasX,
    double DragGrabOffsetX,
    bool ReorderDraggingActive,
    int ReorderTargetIndex,
    IReadOnlySet<int>? DraggedFrameSliceIndices,
    double? HoverCanvasX,
    Guid? HoveredVideoClipId,
    Guid? HoveredAudioClipId,
    Guid? HoveredEdgeClipId,
    bool HoveredEdgeIsStart,
    bool HoveredEdgeIsAudio,
    double? ActiveSnapGuideX,
    int HoveredFrameSliceIndex,
    int ImageDropBoundary,
    int DragDropHoverSliceIndex,
    double? ContinuousDropCanvasX);

/// <summary>
/// Skia DrawingContext renderer for both Continuous (FitToWidth) and FrameGrid (FrameProportional)
/// timeline modes. Zero per-frame brush/pen allocations, 100% localized badges, and full support
/// for logical clip groups, floating FrameGrid ghosts, and drop indicators.
/// </summary>
internal sealed class TimelineRenderer
{
    private readonly TimelineThumbnailStore _thumbnails;

    public TimelineRenderer(TimelineThumbnailStore thumbnails)
    {
        _thumbnails = thumbnails ?? throw new ArgumentNullException(nameof(thumbnails));
    }

    public void Render(DrawingContext context, EditViewModel? vm, in TimelineRenderState state)
    {
        _thumbnails.AdvanceRenderPass();
        if (state.CanvasWidth <= 1.0)
            return;

        TimelinePalette p = TimelinePalette.Get(state.IsDark);
        context.FillRectangle(p.TrackBg, new Rect(0, 0, state.CanvasWidth, TimelineLayout.CanvasHeightDip));

        if (vm == null || !vm.HasEffectiveMotionVideo || vm.TimelineFrames.Count == 0)
            return;

        var proj = vm.CurrentTimelineProjection;
        long effectiveTotalUs = TimelineLayout.GetEffectiveTotalUs(vm);
        if (effectiveTotalUs <= 0L)
            return;

        if (state.DisplayMode == TimelineDisplayMode.FrameProportional)
        {
            RenderFrameGridMode(context, vm, proj, p, in state);
            return;
        }

        RenderContinuousMode(context, vm, proj, effectiveTotalUs, p, in state);
    }

    private void RenderContinuousMode(
        DrawingContext ctx,
        EditViewModel vm,
        TimelineProjection proj,
        long effectiveTotalUs,
        TimelinePalette p,
        in TimelineRenderState state)
    {
        DrawRulerLane(ctx, vm, effectiveTotalUs, p, in state);
        DrawVideoClipsLane(ctx, vm, proj, p, in state);
        DrawAudioClipsLane(ctx, vm, proj, p, in state);

        if (vm.HasTransferredFrames)
        {
            var slices = proj.ComputeEffectiveFrameSlices(
                vm.GetCachedTimelineFrameStartUs(), vm.TotalDurationUs, vm.EffectiveTimelineFps);
            foreach (int i in vm.SelectedFrameSliceIndices)
            {
                if (i < 0 || i >= slices.Count) continue;
                double left = TimelineLayout.EffectiveUsToCanvasX(slices[i].TimelineStartUs, vm, state.DisplayMode, state.ZoomFactor);
                double right = TimelineLayout.EffectiveUsToCanvasX(slices[i].TimelineEndUs, vm, state.DisplayMode, state.ZoomFactor);
                ctx.DrawRectangle(
                    null,
                    p.ClipSelectedBorderPen,
                    new Rect(left, TimelineLayout.FilmstripTop, Math.Max(1.0, right - left), TimelineLayout.FilmstripHeight));
            }
        }

        DrawFloatingReorderClip(ctx, vm, proj, p, in state);
        DrawContinuousDropIndicator(ctx, p, in state);
        DrawHoverGhostCursor(ctx, p, in state);
        DrawMagneticSnapGuide(ctx, p, in state);
        DrawCoverMarker(ctx, vm, proj, p, in state);
        DrawPlayhead(ctx, vm, p, in state);
    }

    private void RenderFrameGridMode(
        DrawingContext ctx,
        EditViewModel vm,
        TimelineProjection proj,
        TimelinePalette p,
        in TimelineRenderState state)
    {
        var slices = TimelineLayout.GetFrameGridSlices(vm);
        if (slices.Count == 0)
            return;

        int count = vm.TimelineFrames.Count;
        int nearestFallbackDist = Math.Max(10, count / 4);
        long playheadUs = (vm.IsTimelinePlaying && state.LivePlaybackPosition.HasValue)
            ? Math.Max(0L, state.LivePlaybackPosition.Value.Ticks / 10L)
            : vm.PlayheadEffectiveUs;

        int playheadSliceIdx = 0;
        for (int i = 0; i < slices.Count; i++)
        {
            if (playheadUs < slices[i].TimelineEndUs || i == slices.Count - 1)
            {
                playheadSliceIdx = i;
                break;
            }
        }

        var covMap = vm.GetEffectiveCoverMapping();
        bool isReorderDragging = state.DragKind == TimelineDragKind.ReorderFrame && state.ReorderDraggingActive;
        var draggedSet = isReorderDragging ? state.DraggedFrameSliceIndices : null;

        int firstVisible = Math.Max(0, (int)Math.Floor((state.ViewportLeft - TimelineLayout.TrackHorizontalPadding) / TimelineLayout.FrameGridPitch) - 1);
        int lastVisible = Math.Min(slices.Count - 1, (int)Math.Ceiling((state.ViewportLeft + state.ViewportWidth - TimelineLayout.TrackHorizontalPadding) / TimelineLayout.FrameGridPitch) + 1);

        bool hasRealAudioClip = false;
        for (int i = 0; i < proj.AudioClips.Count; i++)
        {
            if (!proj.AudioClips[i].Clip.IsSilenceSpacer)
            {
                hasRealAudioClip = true;
                break;
            }
        }
        bool isAudioRemoved = vm.Timeline.DraftRemoveAudio ||
                              (!hasRealAudioClip && (vm.HasAudioTrack || vm.DraftStore.CurrentDraft.AudioTrackExplicitlyCleared));
        bool isAudioMuted = !isAudioRemoved && hasRealAudioClip && vm.Timeline.IsEffectiveTimelineAudioMuted;

        for (int s = firstVisible; s <= lastVisible; s++)
        {
            var sl = slices[s];
            Rect cardRect = TimelineLayout.GetFrameGridCardRect(s);
            ProjectedVideoClip? pc = (sl.ClipIndex >= 0 && sl.ClipIndex < proj.VideoClips.Count)
                ? proj.VideoClips[sl.ClipIndex]
                : null;

            bool isSelected = vm.SelectedFrameSliceIndices.Contains(s);
            bool isPlayhead = s == playheadSliceIdx;
            bool isHovered = state.HoveredFrameSliceIndex == s;
            bool isDropTarget = state.DragDropHoverSliceIndex == s;
            bool isDraggedCard = isReorderDragging &&
                                 ((draggedSet != null && draggedSet.Contains(s)) ||
                                  (draggedSet == null && s == state.DragOrigClipIndex));

            if (pc.HasValue && vm.IsFrameContext(pc.Value.Clip))
                ctx.FillRectangle(p.PlayheadSpanBarBrush, new Rect(cardRect.X, 12.0, cardRect.Width, 1.0));

            if (isPlayhead)
            {
                var topBar = new Rect(cardRect.X + (cardRect.Width - 24.0) * 0.5, 7.0, 24.0, 3.0);
                ctx.FillRectangle(p.PlayheadSpanBarBrush, topBar, 1.5f);
            }

            using (isDraggedCard ? ctx.PushOpacity(0.32) : default)
            {
                DrawFrameGridCardVisual(
                    ctx, vm, sl, pc, s, cardRect, count, nearestFallbackDist,
                    isSelected, isPlayhead, isHovered, isDropTarget, covMap, p, state.IsDark,
                    drawOverlayBadges: true);
            }

            string frameLabel = $"#{s + 1}";
            FormattedText ftNum = _thumbnails.GetOrCreateRulerText(
                frameLabel,
                state.IsDark,
                (isSelected || isPlayhead) ? p.PlayheadSpanBarBrush : p.RulerTextBrush);
            double labelX = cardRect.X + (cardRect.Width - ftNum.Width) * 0.5;
            double labelY = TimelineLayout.FrameGridBottom + 4.0;
            ctx.DrawText(ftNum, new Point(labelX, labelY));

            DrawFrameAudioPreview(ctx, vm, proj, cardRect.X, sl.TimelineStartUs, sl.TimelineEndUs, isAudioRemoved, p);
        }

        if (isAudioRemoved || isAudioMuted)
        {
            double stripLeft = TimelineLayout.TrackHorizontalPadding;
            double stripRight = stripLeft + slices.Count * TimelineLayout.FrameGridPitch - TimelineLayout.FrameGridCardGap;
            DrawFrameAudioStatusPill(ctx, in state, stripLeft, stripRight, isAudioRemoved, p);
        }

        Rect append = TimelineLayout.GetAppendFrameButtonRect(slices.Count);
        if (state.ViewportLeft < append.Right && state.ViewportLeft + state.ViewportWidth > append.X)
        {
            ctx.DrawRectangle(p.RulerBg, p.ClipIdleBorderPen, append, 4.0, 4.0);
            Point center = append.Center;
            ctx.DrawLine(p.PlayheadLinePen, new Point(center.X - 4.0, center.Y), new Point(center.X + 4.0, center.Y));
            ctx.DrawLine(p.PlayheadLinePen, new Point(center.X, center.Y - 4.0), new Point(center.X, center.Y + 4.0));
        }

        // Insertion indicator (works for image drops, video drops in FrameProportional, and frame reorder).
        int boundary = state.ImageDropBoundary >= 0
            ? state.ImageDropBoundary
            : (isReorderDragging ? state.ReorderTargetIndex : -1);
        if (boundary >= 0)
        {
            double x = Math.Floor(TimelineLayout.FrameBoundaryX(boundary, slices.Count)) + 0.5;
            ctx.DrawLine(p.ReorderInsertPen, new Point(x, TimelineLayout.FrameGridTop - 3.0), new Point(x, TimelineLayout.FrameGridBottom + 3.0));
        }

        // Floating semi-transparent drag ghost following cursor during FrameGrid reorder (with multi-select count badge).
        if (isReorderDragging && state.DragOrigClipIndex >= 0 && state.DragOrigClipIndex < slices.Count)
        {
            DrawFloatingFrameGridGhost(ctx, vm, proj, slices, count, nearestFallbackDist, p, in state);
        }
    }

    private void DrawFrameGridCardVisual(
        DrawingContext ctx,
        EditViewModel vm,
        (long TimelineStartUs, long TimelineEndUs, int SourceFrameIndex, int ClipIndex) sl,
        ProjectedVideoClip? pc,
        int sliceIndex,
        Rect cardRect,
        int frameCount,
        int nearestFallbackDist,
        bool isSelected,
        bool isPlayhead,
        bool isHovered,
        bool isDropTarget,
        TimelineCoverMapping? covMap,
        TimelinePalette p,
        bool isDark,
        bool drawOverlayBadges)
    {
        bool isReplaced = false;
        string? tagText = null;
        using (ctx.PushClip(new RoundedRect(cardRect, 6.0)))
        {
            Bitmap? customBmp = null;
            if (pc?.Clip.FrameImagePath is { Length: > 0 } frameImagePath)
            {
                customBmp = _thumbnails.TryGetExternalImageThumb(frameImagePath);
                isReplaced = true;
                tagText = ResourceService.GetString("EditTimeline_CanvasTagReplaced");
            }
            else if (pc is { Clip.Kind: TimelineClipKind.ExternalImage })
            {
                customBmp = _thumbnails.TryGetExternalImageThumb(pc.Value.Clip.AssetPath);
                tagText = ResourceService.GetString("EditTimeline_CanvasTagImage");
            }
            else if (pc is { Clip.Kind: TimelineClipKind.ExternalVideo })
            {
                long localUs = Math.Max(0L, sl.TimelineStartUs - pc.Value.TimelineStartUs);
                customBmp = _thumbnails.TryGetOrRequestExternalVideoThumb(
                    pc.Value.Clip.AssetPath, pc.Value.Clip.SourceStartUs + localUs, pc.Value.Clip.SourceDurationUs);
                tagText = ResourceService.GetString("EditTimeline_CanvasTagVideo");
            }

            if (customBmp != null)
            {
                Rect srcRect = TimelineThumbnailStore.ComputeAspectFillSourceRect(customBmp, cardRect.Width, cardRect.Height);
                ctx.DrawImage(customBmp, srcRect, cardRect);
            }
            else if (!isReplaced && pc?.Clip.Kind != TimelineClipKind.ExternalImage && pc?.Clip.Kind != TimelineClipKind.ExternalVideo)
            {
                int srcIdx = pc is { Clip.Kind: TimelineClipKind.FreezeFrame }
                    ? Math.Clamp(pc.Value.Clip.FreezeSourceFrameIndex, 0, Math.Max(0, frameCount - 1))
                    : sl.SourceFrameIndex;
                if (pc is { Clip.Kind: TimelineClipKind.FreezeFrame })
                    tagText = ResourceService.GetString("EditTimeline_CanvasTagFreeze");

                using var lease = srcIdx >= 0
                    ? vm.FrameCache.TryAcquireFilmstripBitmapOrNearest(srcIdx, out _, nearestFallbackDist)
                    : null;
                if (lease != null)
                {
                    Rect srcRect = TimelineThumbnailStore.ComputeAspectFillSourceRect(lease.Bitmap, cardRect.Width, cardRect.Height);
                    ctx.DrawImage(lease.Bitmap, srcRect, cardRect);
                }
                else
                {
                    ctx.FillRectangle((sliceIndex & 1) == 0 ? p.PlaceholderEven : p.PlaceholderOdd, cardRect);
                }
            }
            else
            {
                ctx.FillRectangle((sliceIndex & 1) == 0 ? p.PlaceholderEven : p.PlaceholderOdd, cardRect);
            }

            if (isDropTarget)
            {
                ctx.FillRectangle(p.FrameDropTintBrush, cardRect);
            }
            else if (isSelected && !isPlayhead)
            {
                ctx.FillRectangle(p.FrameSelectedTintBrush, cardRect);
            }
        }

        IPen cardBorder = isDropTarget
            ? p.DropInsertPen
            : (isSelected || isPlayhead)
                ? p.ClipSelectedBorderPen
                : (isHovered ? p.ClipHoverBorderPen : p.ClipIdleBorderPen);
        double inset = (isSelected || isPlayhead || isDropTarget) ? 1.0 : 0.5;
        ctx.DrawRectangle(
            null,
            cardBorder,
            new Rect(cardRect.X + inset, cardRect.Y + inset, cardRect.Width - inset * 2.0, cardRect.Height - inset * 2.0),
            6.0f,
            6.0f);

        if (!drawOverlayBadges)
            return;

        if (!string.IsNullOrEmpty(tagText))
        {
            FormattedText ftTag = _thumbnails.GetOrCreateBadgeText(tagText, isDark, isReplaced ? p.ReplacedBadgeFg : p.StaticClipBadgeFg);
            var tagRect = new Rect(cardRect.X + 4.0, cardRect.Y + 4.0, ftTag.Width + 8.0, 14.0);
            ctx.FillRectangle(isReplaced ? p.ReplacedBadgeBg : p.StaticClipBadgeBg, tagRect, 3.0f);
            ctx.DrawText(ftTag, new Point(tagRect.X + 4.0, tagRect.Y + (tagRect.Height - ftTag.Height) * 0.5));
        }

        bool isCoverSlice = covMap is { } cover && cover.ClipIndex == sl.ClipIndex &&
            sl.TimelineStartUs <= cover.TimelineUs && cover.TimelineUs < sl.TimelineEndUs;
        if (isCoverSlice)
        {
            Point starCenter = new(cardRect.Right - 9.0, cardRect.Y + 9.0);
            ctx.DrawEllipse(p.CurrentPinFill, p.PinStrokePen, starCenter, 5.5, 5.5);
            using (ctx.PushTransform(Matrix.CreateScale(3.4, 3.4) * Matrix.CreateTranslation(starCenter.X, starCenter.Y)))
            {
                ctx.DrawGeometry(
                    vm.CoverFollowsFrame ? p.StarFill : null,
                    vm.CoverFollowsFrame ? null : p.StarOutlinePen,
                    TimelinePalette.UnitFivePointStarGeometry);
            }
        }

        string durLabel = EditViewModel.FormatHold(sl.TimelineEndUs - sl.TimelineStartUs);
        bool hasCustomTime = pc?.Clip.HasCustomTime == true;
        var ftDur = _thumbnails.GetOrCreateBadgeText(durLabel, isDark, hasCustomTime ? p.ReplacedBadgeFg : p.StaticClipBadgeFg);
        double badgeW = ftDur.Width + 6.0;
        var durRect = new Rect(cardRect.Center.X - badgeW * 0.5, cardRect.Bottom - 15.0, badgeW, 14.0);
        ctx.FillRectangle(hasCustomTime ? p.ReplacedBadgeBg : p.StaticClipBadgeBg, durRect, 3.0f);
        ctx.DrawText(ftDur, new Point(durRect.X + 3.0, durRect.Y + (14.0 - ftDur.Height) * 0.5));
    }

    private void DrawFloatingFrameGridGhost(
        DrawingContext ctx,
        EditViewModel vm,
        TimelineProjection proj,
        IReadOnlyList<(long TimelineStartUs, long TimelineEndUs, int SourceFrameIndex, int ClipIndex)> slices,
        int frameCount,
        int nearestFallbackDist,
        TimelinePalette p,
        in TimelineRenderState state)
    {
        int origIdx = state.DragOrigClipIndex;
        var sl = slices[origIdx];
        ProjectedVideoClip? pc = (sl.ClipIndex >= 0 && sl.ClipIndex < proj.VideoClips.Count)
            ? proj.VideoClips[sl.ClipIndex]
            : null;
        int dragCount = state.DraggedFrameSliceIndices is { Count: > 1 } set ? set.Count : 1;

        double ghostX = state.DragCurrentCanvasX - state.DragGrabOffsetX;
        double ghostY = TimelineLayout.FrameGridTop - 3.0;
        var ghostRect = new Rect(ghostX, ghostY, TimelineLayout.FrameGridCardSize, TimelineLayout.FrameGridCardSize);

        using (ctx.PushOpacity(0.90))
        {
            if (dragCount > 1)
            {
                // Subtle stacked back-card silhouette for multi-selected frame blocks.
                var stackRect = new Rect(ghostRect.X + 4.0, ghostRect.Y + 4.0, ghostRect.Width, ghostRect.Height);
                ctx.FillRectangle(p.FloatingShadowBrush, new Rect(stackRect.X + 2.0, stackRect.Y + 2.0, stackRect.Width, stackRect.Height), 6.0f);
                ctx.FillRectangle(p.FrameGhostStackBrush, stackRect, 6.0f);
                ctx.DrawRectangle(null, p.ClipHoverBorderPen, stackRect, 6.0f, 6.0f);
            }
            else
            {
                ctx.FillRectangle(p.FloatingShadowBrush, new Rect(ghostRect.X + 2.0, ghostRect.Y + 3.0, ghostRect.Width, ghostRect.Height), 6.0f);
            }

            DrawFrameGridCardVisual(
                ctx, vm, sl, pc, origIdx, ghostRect, frameCount, nearestFallbackDist,
                isSelected: true, isPlayhead: true, isHovered: false, isDropTarget: false,
                covMap: null, p, state.IsDark, drawOverlayBadges: false);

            if (dragCount > 1)
            {
                string countText = $"×{dragCount}";
                FormattedText ftCount = _thumbnails.GetOrCreateBadgeText(countText, state.IsDark, p.ReplacedBadgeFg);
                double pillW = Math.Max(20.0, ftCount.Width + 8.0);
                var pillRect = new Rect(ghostRect.Right - pillW - 3.0, ghostRect.Y + 3.0, pillW, 15.0);
                ctx.FillRectangle(p.ReplacedBadgeBg, pillRect, 4.0f);
                ctx.DrawText(ftCount, new Point(pillRect.X + (pillW - ftCount.Width) * 0.5, pillRect.Y + (pillRect.Height - ftCount.Height) * 0.5));
            }
        }
    }

    private static void DrawFrameAudioPreview(
        DrawingContext ctx,
        EditViewModel vm,
        TimelineProjection projection,
        double x,
        long startUs,
        long endUs,
        bool isAudioRemoved,
        TimelinePalette palette)
    {
        if (projection.AudioClips.Count == 0 && !isAudioRemoved) return;
        var peaks = vm.AudioWaveformPeaks;
        const double centerY = 101.0;
        ctx.DrawLine(palette.WaveformBaselinePen, new Point(x, centerY), new Point(x + TimelineLayout.FrameGridPitch, centerY));
        if (projection.AudioClips.Count == 0) return;

        bool overallMuted = isAudioRemoved || vm.Timeline.DraftVolumePercent == 0;
        for (int pixel = 1; pixel < TimelineLayout.FrameGridPitch; pixel += 4)
        {
            long timelineUs = startUs + (long)((endUs - startUs) * pixel / TimelineLayout.FrameGridPitch);
            var audio = projection.FindAudioClipAt(timelineUs);
            if (audio is not { } segment || segment.Clip.IsSilenceSpacer) continue;
            bool muted = overallMuted || segment.Clip.IsMuted || segment.Clip.VolumePercent == 0;
            double height = 1.5;
            if (string.IsNullOrEmpty(segment.Clip.AssetPath) && peaks.Count > 0)
            {
                long sourceUs = segment.Clip.SourceStartUs + timelineUs - segment.TimelineStartUs;
                int index = Math.Clamp((int)((double)sourceUs / Math.Max(1L, vm.TotalDurationUs) * peaks.Count), 0, peaks.Count - 1);
                height = Math.Max(height, Math.Clamp(peaks[index], 0f, 1f) * 16.0);
            }
            ctx.FillRectangle(
                muted ? palette.WaveformDimmed : palette.WaveformActive,
                new Rect(x + pixel, centerY - height / 2.0, 2.0, height));
        }
    }

    private void DrawFrameAudioStatusPill(
        DrawingContext ctx,
        in TimelineRenderState state,
        double stripLeft,
        double stripRight,
        bool isAudioRemoved,
        TimelinePalette p)
    {
        const double centerY = 101.0;
        const double pillH = 16.0;
        string label = ResourceService.GetString(
            isAudioRemoved ? "EditTimeline_FrameAudioRemoved" : "EditTimeline_FrameAudioMuted");
        FormattedText ft = _thumbnails.GetOrCreateBadgeText(label, state.IsDark, p.FrameAudioPillFg);
        double pillW = ft.Width + 14.0;
        if (state.ViewportWidth < pillW + 8.0)
            return;

        double vpLeft = state.ViewportLeft + 8.0;
        double vpRight = state.ViewportLeft + state.ViewportWidth - 8.0;
        double visLeft = Math.Max(stripLeft, vpLeft);
        double visRight = Math.Min(stripRight, vpRight);

        double centerX = visRight - visLeft >= pillW
            ? (visLeft + visRight) * 0.5
            : Math.Clamp((stripLeft + stripRight) * 0.5, vpLeft + pillW * 0.5, vpRight - pillW * 0.5);

        var pillRect = new Rect(centerX - pillW * 0.5, centerY - pillH * 0.5, pillW, pillH);
        ctx.FillRectangle(p.FrameAudioPillBg, pillRect, 3.5f);
        ctx.DrawRectangle(null, p.ClipIdleBorderPen, pillRect, 3.5f, 3.5f);
        ctx.DrawText(ft, new Point(pillRect.X + (pillW - ft.Width) * 0.5, pillRect.Y + (pillH - ft.Height) * 0.5));
    }

    private void DrawRulerLane(
        DrawingContext ctx,
        EditViewModel vm,
        long effectiveTotalUs,
        TimelinePalette p,
        in TimelineRenderState state)
    {
        double canvasW = TimelineLayout.GetCanvasWidth(vm, state.DisplayMode, state.ZoomFactor, state.ViewportWidth);
        double ppu = TimelineLayout.GetPixelsPerUs(state.ZoomFactor);
        ctx.FillRectangle(p.RulerBg, new Rect(0, 0, canvasW, TimelineLayout.RulerHeight));
        ctx.DrawLine(p.RulerBorderPen, new Point(0, TimelineLayout.RulerHeight - 0.5), new Point(canvasW, TimelineLayout.RulerHeight - 0.5));

        if (ppu <= 0.0) return;
        long rulerMaxUs = Math.Max(effectiveTotalUs, (long)Math.Ceiling((canvasW - TimelineLayout.TrackHorizontalPadding) / ppu));
        long majorStepUs = TimelineMath.ComputeRulerMajorStepUs(Math.Max(1L, effectiveTotalUs), Math.Max(1.0, effectiveTotalUs * ppu));
        long minorStepUs = Math.Max(1L, majorStepUs / 4L);
        double visLeft = Math.Max(0.0, state.ViewportLeft - 60.0);
        double visRight = state.ViewportLeft + state.ViewportWidth + 60.0;

        long startStepIdx = Math.Max(0L, (long)Math.Floor((visLeft - TimelineLayout.TrackHorizontalPadding) / (ppu * minorStepUs)));
        for (long stepIdx = startStepIdx; ; stepIdx++)
        {
            long t = stepIdx * minorStepUs;
            if (t > rulerMaxUs) break;

            double x = Math.Floor(TimelineLayout.TrackHorizontalPadding + t * ppu) + 0.5;
            if (x < visLeft) continue;
            if (x > visRight) break;

            if (stepIdx % 4 == 0)
            {
                ctx.DrawLine(p.RulerMajorTickPen, new Point(x, 14.0), new Point(x, TimelineLayout.RulerHeight - 1.0));
                double sec = t / 1_000_000.0;
                string label = majorStepUs < 100_000L
                    ? $"{sec.ToString("F2", CultureInfo.InvariantCulture)}s"
                    : $"{sec.ToString("F1", CultureInfo.InvariantCulture)}s";
                FormattedText ft = _thumbnails.GetOrCreateRulerText(label, state.IsDark, p.RulerTextBrush);
                double textX = Math.Min(canvasW - 34.0, x + 3.0);
                ctx.DrawText(ft, new Point(textX, 1.0));
            }
            else
            {
                ctx.DrawLine(p.RulerMinorTickPen, new Point(x, 18.0), new Point(x, TimelineLayout.RulerHeight - 1.0));
            }
        }
    }

    private void DrawVideoClipsLane(
        DrawingContext ctx,
        EditViewModel vm,
        TimelineProjection proj,
        TimelinePalette p,
        in TimelineRenderState state)
    {
        long[] pts = vm.GetCachedTimelineFrameStartUs();
        int count = vm.TimelineFrames.Count;
        double tileAspect = Math.Clamp(vm.EffectiveVideoAspectRatio, 0.55, 2.2);
        double tileW = Math.Max(28.0, TimelineLayout.FilmstripHeight * tileAspect);
        int nearestFallbackDist = Math.Max(10, count / 4);
        double fps = vm.EffectiveTimelineFps;
        var effectiveSlices = proj.ComputeEffectiveFrameSlices(pts, vm.TotalDurationUs, fps);
        double avgFrameWidthPx = effectiveSlices.Count > 0
            ? TimelineLayout.GetTrackWidth(vm, state.DisplayMode, state.ZoomFactor) / effectiveSlices.Count
            : 0.0;
        bool usePerFrameTileGrid = avgFrameWidthPx >= 30.0;
        double ppu = TimelineLayout.GetPixelsPerUs(state.ZoomFactor);

        for (int i = 0; i < proj.VideoClips.Count; i++)
        {
            var pc = proj.VideoClips[i];
            var (first, last) = TimelineLayout.GetVideoGroupBounds(proj, i);

            // Multi-piece logical clip group (FIX 6: full trimmed gap, directional bracket, reorder dim opacity).
            if (last > first)
            {
                DrawGroupedVideoClip(
                    ctx, vm, proj, first, last, pts, count, tileW, nearestFallbackDist,
                    usePerFrameTileGrid, effectiveSlices, ppu, p, in state);
                i = last;
                continue;
            }

            double insetL = i > 0 ? 1.0 : 0.0;
            double insetR = i < proj.VideoClips.Count - 1 ? 1.0 : 0.0;
            TimelineLayout.GetVisualClipHorizontalBounds(
                pc.Clip.ClipId, isAudio: false, pc.TimelineStartUs, pc.TimelineEndUs, insetL, insetR, vm, state.ZoomFactor,
                out double origL, out double origR, out double clipL, out double clipR, out bool isBeingTrimmed);

            if (Math.Max(origR, clipR) < state.ViewportLeft - 40.0 || Math.Min(origL, clipL) > state.ViewportLeft + state.ViewportWidth + 40.0)
                continue;

            bool hasUnifiedLinkedAudio = TimelineLayout.TryGetAlignedLinkedAudio(proj, pc, out ProjectedAudioClip linkedAudio);
            if (hasUnifiedLinkedAudio)
            {
                if (isBeingTrimmed)
                    DrawTrimmedGapOverlay(ctx, origL, origR, clipL, clipR, TimelineLayout.FilmstripTop, TimelineLayout.WaveformBottom - TimelineLayout.FilmstripTop, p);

                var unifiedRect = new Rect(clipL, TimelineLayout.FilmstripTop, Math.Max(4.0, clipR - clipL), TimelineLayout.WaveformBottom - TimelineLayout.FilmstripTop);
                var videoSubRect = new Rect(clipL, TimelineLayout.FilmstripTop, unifiedRect.Width, TimelineLayout.FilmstripHeight);
                var audioSubRect = new Rect(clipL, TimelineLayout.FilmstripBottom, unifiedRect.Width, TimelineLayout.WaveformBottom - TimelineLayout.FilmstripBottom);

                bool isSelected = vm.IsVideoClipSelected(pc.Clip.ClipId) || vm.IsAudioClipSelected(linkedAudio.Clip.ClipId);
                bool isHovered = state.HoveredVideoClipId == pc.Clip.ClipId || state.HoveredAudioClipId == linkedAudio.Clip.ClipId;
                bool isBeingReordered = state.DragKind == TimelineDragKind.ReorderVideoClip && state.ReorderDraggingActive && state.DragClipId == pc.Clip.ClipId;

                using (isBeingReordered ? ctx.PushOpacity(0.28) : default)
                using (ctx.PushClip(new RoundedRect(unifiedRect, 5.0)))
                {
                    DrawVideoClipCardContent(
                        ctx, vm, pc, videoSubRect, pts, count, tileW, nearestFallbackDist,
                        p, usePerFrameTileGrid && !isBeingTrimmed, effectiveSlices, in state,
                        applyRoundedClip: false);
                    DrawAudioClipCardContent(
                        ctx, vm, linkedAudio, audioSubRect, vm.AudioWaveformPeaks, Math.Max(1L, vm.TotalDurationUs),
                        p, in state, applyRoundedClip: false);

                    double splitY = Math.Floor(TimelineLayout.FilmstripBottom) + 0.5;
                    ctx.DrawLine(p.ClipIdleBorderPen, new Point(unifiedRect.X, splitY), new Point(unifiedRect.Right, splitY));

                    if (unifiedRect.Width >= 24.0)
                        DrawChainLinkBadge(ctx, unifiedRect.X + 4.0, TimelineLayout.FilmstripBottom + 3.0, p);
                }

                IPen unifiedBorder = isSelected ? p.ClipSelectedBorderPen : (isHovered ? p.ClipHoverBorderPen : p.ClipIdleBorderPen);
                ctx.DrawRectangle(
                    null,
                    unifiedBorder,
                    new Rect(unifiedRect.X + 0.75, unifiedRect.Y + 0.75, Math.Max(2.0, unifiedRect.Width - 1.5), unifiedRect.Height - 1.5),
                    5.0f,
                    5.0f);

                if ((isSelected || isHovered) && unifiedRect.Width >= 22.0)
                    DrawUnifiedLinkedEdgeHandles(ctx, unifiedRect, isSelected, p);

                bool activeStart =
                    (state.DragKind == TimelineDragKind.TrimVideoStart && state.DragClipId == pc.Clip.ClipId) ||
                    (state.DragKind == TimelineDragKind.TrimAudioStart && state.DragClipId == linkedAudio.Clip.ClipId) ||
                    (state.DragKind == TimelineDragKind.None && state.HoveredEdgeIsStart &&
                     ((!state.HoveredEdgeIsAudio && state.HoveredEdgeClipId == pc.Clip.ClipId) ||
                      (state.HoveredEdgeIsAudio && state.HoveredEdgeClipId == linkedAudio.Clip.ClipId)));
                bool activeEnd =
                    (state.DragKind == TimelineDragKind.TrimVideoEnd && state.DragClipId == pc.Clip.ClipId) ||
                    (state.DragKind == TimelineDragKind.TrimAudioEnd && state.DragClipId == linkedAudio.Clip.ClipId) ||
                    (state.DragKind == TimelineDragKind.None && !state.HoveredEdgeIsStart &&
                     ((!state.HoveredEdgeIsAudio && state.HoveredEdgeClipId == pc.Clip.ClipId) ||
                      (state.HoveredEdgeIsAudio && state.HoveredEdgeClipId == linkedAudio.Clip.ClipId)));
                if (activeStart) DrawDirectionalTrimBracket(ctx, unifiedRect, isStartEdge: true, p);
                if (activeEnd) DrawDirectionalTrimBracket(ctx, unifiedRect, isStartEdge: false, p);
                continue;
            }

            if (isBeingTrimmed)
                DrawTrimmedGapOverlay(ctx, origL, origR, clipL, clipR, TimelineLayout.FilmstripTop, TimelineLayout.FilmstripHeight, p);

            var clipRect = new Rect(clipL, TimelineLayout.FilmstripTop, Math.Max(4.0, clipR - clipL), TimelineLayout.FilmstripHeight);
            bool isSelectedSolo = vm.IsVideoClipSelected(pc.Clip.ClipId);
            bool isHoveredSolo = state.HoveredVideoClipId == pc.Clip.ClipId;
            bool isBeingReorderedSolo = state.DragKind == TimelineDragKind.ReorderVideoClip && state.ReorderDraggingActive && state.DragClipId == pc.Clip.ClipId;

            using (isBeingReorderedSolo ? ctx.PushOpacity(0.28) : default)
            {
                DrawVideoClipCardContent(
                    ctx, vm, pc, clipRect, pts, count, tileW, nearestFallbackDist,
                    p, usePerFrameTileGrid && !isBeingTrimmed, effectiveSlices, in state);
            }

            IPen borderPen = isSelectedSolo ? p.ClipSelectedBorderPen : (isHoveredSolo ? p.ClipHoverBorderPen : p.ClipIdleBorderPen);
            ctx.DrawRectangle(
                null,
                borderPen,
                new Rect(clipRect.X + 0.75, clipRect.Y + 0.75, Math.Max(2.0, clipRect.Width - 1.5), clipRect.Height - 1.5),
                5.0f,
                5.0f);

            if ((isSelectedSolo || isHoveredSolo) && clipRect.Width >= 22.0)
                DrawClipEdgeHandles(ctx, clipRect, isSelectedSolo, p);

            bool activeEdgeStart = (state.DragKind == TimelineDragKind.TrimVideoStart && state.DragClipId == pc.Clip.ClipId) ||
                                   (state.DragKind == TimelineDragKind.None && !state.HoveredEdgeIsAudio && state.HoveredEdgeClipId == pc.Clip.ClipId && state.HoveredEdgeIsStart);
            bool activeEdgeEnd = (state.DragKind == TimelineDragKind.TrimVideoEnd && state.DragClipId == pc.Clip.ClipId) ||
                                 (state.DragKind == TimelineDragKind.None && !state.HoveredEdgeIsAudio && state.HoveredEdgeClipId == pc.Clip.ClipId && !state.HoveredEdgeIsStart);
            if (activeEdgeStart) DrawDirectionalTrimBracket(ctx, clipRect, isStartEdge: true, p);
            if (activeEdgeEnd) DrawDirectionalTrimBracket(ctx, clipRect, isStartEdge: false, p);
        }
    }

    private void DrawGroupedVideoClip(
        DrawingContext ctx,
        EditViewModel vm,
        TimelineProjection proj,
        int first,
        int last,
        long[] pts,
        int count,
        double tileW,
        int nearestFallbackDist,
        bool usePerFrameTileGrid,
        IReadOnlyList<(long TimelineStartUs, long TimelineEndUs, int SourceFrameIndex, int ClipIndex)> effectiveSlices,
        double ppu,
        TimelinePalette p,
        in TimelineRenderState state)
    {
        var head = proj.VideoClips[first];
        var tail = proj.VideoClips[last];
        double insetL = first > 0 ? 1.0 : 0.0;
        double insetR = last < proj.VideoClips.Count - 1 ? 1.0 : 0.0;

        TimelineLayout.GetVisualGroupHorizontalBounds(
            proj, first, last, insetL, insetR, vm, state.ZoomFactor,
            out double origL, out double origR, out double visL, out double visR, out bool isBeingTrimmed);

        if (Math.Max(origR, visR) < state.ViewportLeft - 40.0 || Math.Min(origL, visL) > state.ViewportLeft + state.ViewportWidth + 40.0)
            return;

        var linkedGroup = TimelineLayout.GetJoinedGroupAudio(proj, first);
        bool hasSoundLane = linkedGroup.Count > 0 && linkedGroup.Any(audio => !audio.Clip.IsSilenceSpacer);
        double groupH = hasSoundLane ? TimelineLayout.WaveformBottom - TimelineLayout.FilmstripTop : TimelineLayout.FilmstripHeight;

        if (isBeingTrimmed)
            DrawTrimmedGapOverlay(ctx, origL, origR, visL, visR, TimelineLayout.FilmstripTop, groupH, p);

        var groupRect = new Rect(visL, TimelineLayout.FilmstripTop, Math.Max(4.0, visR - visL), groupH);
        bool selected = vm.IsVideoClipSelected(head.Clip.ClipId) ||
                        (hasSoundLane && linkedGroup.Any(a => vm.IsAudioClipSelected(a.Clip.ClipId)));
        bool hovered = (state.HoveredVideoClipId is Guid hvId && proj.FindVideoClip(hvId) is { } hvc && hvc.Index >= first && hvc.Index <= last) ||
                       (hasSoundLane && state.HoveredAudioClipId is Guid haId && linkedGroup.Any(a => a.Clip.ClipId == haId));
        bool isBeingReordered = state.DragKind == TimelineDragKind.ReorderVideoClip &&
                                state.ReorderDraggingActive &&
                                proj.FindVideoClip(state.DragClipId) is { } dvc &&
                                dvc.Index >= first && dvc.Index <= last;

        double baseShiftPx = !isBeingTrimmed ? (visL - origL) : 0.0;
        double leftExtendPx = isBeingTrimmed && vm.LiveEdgeTrimVisual is { IsStartEdge: true, AppliedDeltaUs: < 0L } lTrim
            ? (-lTrim.AppliedDeltaUs * ppu)
            : 0.0;

        using (isBeingReordered ? ctx.PushOpacity(0.28) : default)
        using (ctx.PushClip(new RoundedRect(groupRect, 5.0)))
        {
            for (int member = first; member <= last; member++)
            {
                var piece = proj.VideoClips[member];
                double start = TimelineLayout.EffectiveUsToCanvasX(piece.TimelineStartUs, vm, state.DisplayMode, state.ZoomFactor) + baseShiftPx;
                double end = TimelineLayout.EffectiveUsToCanvasX(piece.TimelineEndUs, vm, state.DisplayMode, state.ZoomFactor) + baseShiftPx;
                if (leftExtendPx > 0.0)
                {
                    if (member == first) end += leftExtendPx;
                    else { start += leftExtendPx; end += leftExtendPx; }
                }
                else if (isBeingTrimmed && member == last && visR > origR)
                {
                    end = visR;
                }

                if (end <= Math.Max(visL, state.ViewportLeft) || start >= Math.Min(visR, state.ViewportLeft + state.ViewportWidth))
                    continue;

                DrawVideoClipCardContent(
                    ctx, vm, piece,
                    new Rect(start, TimelineLayout.FilmstripTop, Math.Max(1.0, end - start), TimelineLayout.FilmstripHeight),
                    pts, count, tileW, nearestFallbackDist, p,
                    usePerFrameTileGrid && !isBeingTrimmed, effectiveSlices, in state,
                    applyRoundedClip: false, showBadge: false);
            }

            bool isImageBatch = !hasSoundLane && Enumerable.Range(first, last - first + 1)
                .All(index => proj.VideoClips[index].Clip.Kind == TimelineClipKind.ExternalImage);
            if (isImageBatch)
            {
                DrawStaticClipBadge(
                    ctx, groupRect, ResourceService.GetString("EditTimeline_CanvasBadgeSilentImages"), state.IsDark, p);
            }

            if (hasSoundLane)
            {
                foreach (var audio in linkedGroup)
                {
                    double start = TimelineLayout.EffectiveUsToCanvasX(audio.TimelineStartUs, vm, state.DisplayMode, state.ZoomFactor) + baseShiftPx;
                    double end = TimelineLayout.EffectiveUsToCanvasX(audio.TimelineEndUs, vm, state.DisplayMode, state.ZoomFactor) + baseShiftPx;
                    if (leftExtendPx > 0.0)
                    {
                        if (audio.TimelineStartUs == head.TimelineStartUs) end += leftExtendPx;
                        else { start += leftExtendPx; end += leftExtendPx; }
                    }
                    else if (isBeingTrimmed && audio.TimelineEndUs == tail.TimelineEndUs && visR > origR)
                    {
                        end = visR;
                    }

                    if (end <= state.ViewportLeft || start >= state.ViewportLeft + state.ViewportWidth) continue;
                    DrawAudioClipCardContent(
                        ctx, vm, audio,
                        new Rect(start, TimelineLayout.FilmstripBottom, Math.Max(1.0, end - start), TimelineLayout.WaveformBottom - TimelineLayout.FilmstripBottom),
                        vm.AudioWaveformPeaks, Math.Max(1L, vm.TotalDurationUs), p, in state, applyRoundedClip: false);
                }

                double splitY = Math.Floor(TimelineLayout.FilmstripBottom) + 0.5;
                ctx.DrawLine(p.ClipIdleBorderPen, new Point(groupRect.X, splitY), new Point(groupRect.Right, splitY));

                if (groupRect.Width >= 24.0)
                    DrawChainLinkBadge(ctx, groupRect.X + 4.0, TimelineLayout.FilmstripBottom + 3.0, p);
            }
        }

        ctx.DrawRectangle(
            null,
            selected ? p.ClipSelectedBorderPen : (hovered ? p.ClipHoverBorderPen : p.ClipIdleBorderPen),
            new Rect(groupRect.X + 0.75, groupRect.Y + 0.75, Math.Max(2.0, groupRect.Width - 1.5), groupRect.Height - 1.5),
            5.0f,
            5.0f);

        if ((selected || hovered) && groupRect.Width >= 22.0)
        {
            if (hasSoundLane) DrawUnifiedLinkedEdgeHandles(ctx, groupRect, selected, p);
            else DrawClipEdgeHandles(ctx, groupRect, selected, p);
        }

        bool activeStart =
            (state.DragKind == TimelineDragKind.TrimVideoStart && state.DragClipId == head.Clip.ClipId) ||
            (state.DragKind == TimelineDragKind.None && state.HoveredEdgeIsStart &&
             !state.HoveredEdgeIsAudio && state.HoveredEdgeClipId == head.Clip.ClipId);
        bool activeEnd =
            (state.DragKind == TimelineDragKind.TrimVideoEnd && state.DragClipId == tail.Clip.ClipId) ||
            (state.DragKind == TimelineDragKind.None && !state.HoveredEdgeIsStart &&
             !state.HoveredEdgeIsAudio && state.HoveredEdgeClipId == tail.Clip.ClipId);
        if (activeStart) DrawDirectionalTrimBracket(ctx, groupRect, isStartEdge: true, p);
        if (activeEnd) DrawDirectionalTrimBracket(ctx, groupRect, isStartEdge: false, p);
    }

    private void DrawVideoClipCardContent(
        DrawingContext ctx,
        EditViewModel vm,
        ProjectedVideoClip pc,
        Rect clipRect,
        long[] pts,
        int count,
        double tileW,
        int nearestFallbackDist,
        TimelinePalette p,
        bool usePerFrameTileGrid,
        IReadOnlyList<(long TimelineStartUs, long TimelineEndUs, int SourceFrameIndex, int ClipIndex)> effectiveSlices,
        in TimelineRenderState state,
        double clipOffsetX = 0.0,
        bool applyRoundedClip = true,
        bool showBadge = true)
    {
        using (applyRoundedClip ? ctx.PushClip(new RoundedRect(clipRect, 5.0)) : ctx.PushClip(clipRect))
        {
            if (pc.Clip.DisplayImagePath is { Length: > 0 } imagePath)
            {
                Bitmap? extBmp = _thumbnails.TryGetExternalImageThumb(imagePath);
                DrawRepeatedThumbTiles(ctx, extBmp, clipRect, tileW, p);
                if (showBadge)
                {
                    DrawStaticClipBadge(
                        ctx,
                        clipRect,
                        ResourceService.Format("EditTimeline_CanvasBadgeImageDurFmt", pc.DurationUs / 1_000_000.0),
                        state.IsDark,
                        p);
                }
            }
            else if (pc.Clip.Kind == TimelineClipKind.ExternalVideo)
            {
                double ppu = TimelineLayout.GetPixelsPerUs(state.ZoomFactor);
                long effSrcStartUs = TimelineLayout.GetEffectiveVisualSourceStartUs(pc.Clip.ClipId, isAudio: false, pc.Clip.SourceStartUs, vm);
                double mediaOriginX = ppu > 0.0 ? clipRect.X - effSrcStartUs * ppu : clipRect.X;
                int tStart = (int)Math.Floor((clipRect.X - mediaOriginX) / tileW);
                int tEnd = (int)Math.Ceiling((clipRect.Right - mediaOriginX) / tileW);
                for (int t = tStart; t < tEnd; t++)
                {
                    double tx = mediaOriginX + t * tileW;
                    if (tx + tileW < state.ViewportLeft - 20.0 || tx > state.ViewportLeft + state.ViewportWidth + 20.0)
                        continue;
                    long srcUs = ppu > 0.0
                        ? Math.Clamp((long)Math.Round(((t + 0.5) * tileW) / ppu), 0L, Math.Max(0L, pc.Clip.SourceDurationUs))
                        : pc.Clip.SourceStartUs;
                    var dest = new Rect(tx, clipRect.Y, tileW + 0.5, clipRect.Height);
                    Bitmap? extThumb = _thumbnails.TryGetOrRequestExternalVideoThumb(pc.Clip.AssetPath, srcUs, pc.Clip.SourceDurationUs);
                    if (extThumb != null)
                    {
                        Rect srcRect = TimelineThumbnailStore.ComputeAspectFillSourceRect(extThumb, dest.Width, dest.Height);
                        ctx.DrawImage(extThumb, srcRect, dest);
                    }
                    else
                    {
                        ctx.FillRectangle((t & 1) == 0 ? p.PlaceholderEven : p.PlaceholderOdd, dest);
                    }
                }

                string name = !string.IsNullOrWhiteSpace(pc.Clip.AssetPath)
                    ? Path.GetFileNameWithoutExtension(pc.Clip.AssetPath)
                    : ResourceService.GetString("EditTimeline_CanvasBadgeExtVideoDefault");
                if (name.Length > 14) name = name[..14] + "…";
                if (showBadge)
                    DrawStaticClipBadge(ctx, clipRect, $"{name} · {pc.DurationUs / 1_000_000.0:F1}s", state.IsDark, p);
            }
            else if (pc.Clip.Kind == TimelineClipKind.FreezeFrame)
            {
                int fIdx = Math.Clamp(pc.Clip.FreezeSourceFrameIndex, 0, Math.Max(0, count - 1));
                using var lease = vm.FrameCache.TryAcquireFilmstripBitmapOrNearest(fIdx, out _, nearestFallbackDist);
                DrawRepeatedThumbTiles(ctx, lease?.Bitmap, clipRect, tileW, p);
                if (showBadge)
                {
                    DrawStaticClipBadge(
                        ctx,
                        clipRect,
                        ResourceService.Format("EditTimeline_CanvasBadgeFreezeDurFmt", pc.DurationUs / 1_000_000.0),
                        state.IsDark,
                        p);
                }
            }
            else if (usePerFrameTileGrid && Math.Abs(clipOffsetX) < 0.01)
            {
                for (int s = 0; s < effectiveSlices.Count; s++)
                {
                    var sl = effectiveSlices[s];
                    if (sl.ClipIndex != pc.Index) continue;
                    double fl = TimelineLayout.EffectiveUsToCanvasX(sl.TimelineStartUs, vm, state.DisplayMode, state.ZoomFactor);
                    double fr = TimelineLayout.EffectiveUsToCanvasX(sl.TimelineEndUs, vm, state.DisplayMode, state.ZoomFactor);
                    if (fr < state.ViewportLeft - 24.0 || fl > state.ViewportLeft + state.ViewportWidth + 24.0)
                        continue;

                    double fw = Math.Max(1.0, fr - fl);
                    var dest = new Rect(fl, clipRect.Y, fw + 0.5, clipRect.Height);
                    using var lease = sl.SourceFrameIndex >= 0
                        ? vm.FrameCache.TryAcquireFilmstripBitmapOrNearest(sl.SourceFrameIndex, out _, nearestFallbackDist)
                        : null;
                    if (lease != null)
                    {
                        Rect srcRect = TimelineThumbnailStore.ComputeAspectFillSourceRect(lease.Bitmap, dest.Width, dest.Height);
                        ctx.DrawImage(lease.Bitmap, srcRect, dest);
                    }
                    else
                    {
                        ctx.FillRectangle((s & 1) == 0 ? p.PlaceholderEven : p.PlaceholderOdd, dest);
                    }

                    if (fl > clipRect.X + 1.0)
                    {
                        double sepX = Math.Floor(fl) + 0.5;
                        ctx.DrawLine(p.ClipIdleBorderPen, new Point(sepX, clipRect.Y), new Point(sepX, clipRect.Bottom));
                    }

                    if (fw >= 36.0 && sl.SourceFrameIndex >= 0)
                    {
                        string numText = $"#{sl.SourceFrameIndex + 1}";
                        FormattedText ft = _thumbnails.GetOrCreateBadgeText(numText, state.IsDark, p.StaticClipBadgeFg);
                        var badgeRect = new Rect(fl + 3.0, clipRect.Bottom - 15.0, ft.Width + 6.0, 12.0);
                        ctx.FillRectangle(p.StaticClipBadgeBg, badgeRect, 3.0f);
                        ctx.DrawText(ft, new Point(badgeRect.X + 3.0, badgeRect.Y + (badgeRect.Height - ft.Height) * 0.5));
                    }
                }
            }
            else
            {
                double ppu = TimelineLayout.GetPixelsPerUs(state.ZoomFactor);
                long effSrcStartUs = TimelineLayout.GetEffectiveVisualSourceStartUs(pc.Clip.ClipId, isAudio: false, pc.Clip.SourceStartUs, vm);
                double mediaOriginX = ppu > 0.0 ? clipRect.X - effSrcStartUs * ppu : clipRect.X;
                int tStart = (int)Math.Floor((clipRect.X - mediaOriginX) / tileW);
                int tEnd = (int)Math.Ceiling((clipRect.Right - mediaOriginX) / tileW);
                for (int t = tStart; t < tEnd; t++)
                {
                    double tx = mediaOriginX + t * tileW;
                    if (tx + tileW < state.ViewportLeft - 20.0 || tx > state.ViewportLeft + state.ViewportWidth + 20.0)
                        continue;

                    long srcUs = ppu > 0.0
                        ? Math.Clamp((long)Math.Round(((t + 0.5) * tileW) / ppu), 0L, Math.Max(0L, pc.Clip.SourceDurationUs))
                        : pc.Clip.SourceStartUs;
                    int repIdx = TimelineMath.FindNearestFrameIndex(pts, srcUs);
                    var dest = new Rect(tx, clipRect.Y, tileW + 0.5, clipRect.Height);
                    using var lease = repIdx >= 0
                        ? vm.FrameCache.TryAcquireFilmstripBitmapOrNearest(repIdx, out _, nearestFallbackDist)
                        : null;
                    if (lease != null)
                    {
                        Rect srcRect = TimelineThumbnailStore.ComputeAspectFillSourceRect(lease.Bitmap, dest.Width, dest.Height);
                        ctx.DrawImage(lease.Bitmap, srcRect, dest);
                    }
                    else
                    {
                        ctx.FillRectangle((t & 1) == 0 ? p.PlaceholderEven : p.PlaceholderOdd, dest);
                    }
                }
            }
        }
    }

    private void DrawAudioClipCardContent(
        DrawingContext ctx,
        EditViewModel vm,
        ProjectedAudioClip pa,
        Rect aRect,
        IReadOnlyList<float> peaks,
        long srcTotalUs,
        TimelinePalette p,
        in TimelineRenderState state,
        bool applyRoundedClip = true)
    {
        double aL = aRect.X;
        double aR = aRect.Right;
        double baseY = aRect.Bottom - 3.5;
        double maxBarH = aRect.Height - 7.5;
        const double barW = 2.5;
        const double barPitch = 4.0;
        bool clipMuted = vm.Timeline.DraftRemoveAudio || vm.Timeline.DraftVolumePercent == 0 ||
                         pa.Clip.IsMuted || pa.Clip.VolumePercent == 0 || pa.Clip.IsSilenceSpacer;

        using (applyRoundedClip ? ctx.PushClip(new RoundedRect(aRect, 4.0)) : ctx.PushClip(aRect))
        {
            ctx.FillRectangle(clipMuted ? p.AudioMutedBg : p.AudioTrackBg, aRect);
            double midY = Math.Floor(aRect.Y + aRect.Height * 0.5) + 0.5;
            ctx.DrawLine(p.AudioGridLinePen, new Point(aL, midY), new Point(aR, midY));
            ctx.DrawLine(p.WaveformBaselinePen, new Point(aL, Math.Floor(baseY) + 0.5), new Point(aR, Math.Floor(baseY) + 0.5));

            if (clipMuted || peaks.Count == 0)
            {
                if (aRect.Width >= 34.0)
                {
                    string tag = ResourceService.GetString(
                        pa.Clip.IsSilenceSpacer ? "EditTimeline_CanvasAudioSilent" : "EditTimeline_CanvasAudioMuted");
                    FormattedText ft = _thumbnails.GetOrCreateBadgeText(tag, state.IsDark, p.AudioEmptyTextBrush);
                    ctx.DrawText(ft, new Point(aRect.X + (aRect.Width - ft.Width) * 0.5, aRect.Y + (aRect.Height - ft.Height) * 0.5));
                }
            }
            else
            {
                double ppu = TimelineLayout.GetPixelsPerUs(state.ZoomFactor);
                double volMult = Math.Clamp((vm.DraftVolumePercent / 100.0) * (pa.Clip.VolumePercent / 100.0), 0.0, 2.0);
                long effSrcStartUs = TimelineLayout.GetEffectiveVisualSourceStartUs(pa.Clip.ClipId, isAudio: true, pa.Clip.SourceStartUs, vm);
                double mediaOriginX = ppu > 0.0 ? aRect.X - effSrcStartUs * ppu : aRect.X;
                double innerL = aL + 1.5;
                double innerR = aR - 1.5;
                if (ppu > 0.0 && innerR > innerL)
                {
                    int colStart = (int)Math.Floor((innerL - mediaOriginX) / barPitch);
                    int colEnd = (int)Math.Ceiling((innerR - mediaOriginX) / barPitch);
                    for (int col = colStart; col < colEnd; col++)
                    {
                        double bx = mediaOriginX + col * barPitch;
                        if (bx + barW < innerL || bx > innerR) continue;
                        if (bx + barW < state.ViewportLeft - 8.0 || bx > state.ViewportLeft + state.ViewportWidth + 8.0)
                            continue;

                        double t0Us = (col * barPitch) / ppu;
                        double t1Us = ((col + 1) * barPitch) / ppu;
                        double u0 = Math.Clamp(t0Us / srcTotalUs, 0.0, 1.0);
                        double u1 = Math.Clamp(t1Us / srcTotalUs, u0, 1.0);
                        double peak = TimelineThumbnailStore.SampleSpectrumPeak(peaks, u0, u1);
                        double level = Math.Clamp(peak * volMult, 0.0, 1.0);
                        double barH = Math.Clamp(2.0 + level * (maxBarH - 2.0), 2.0, maxBarH);
                        double barTop = baseY - barH;
                        ctx.FillRectangle(p.WaveformActive, new Rect(bx, barTop, barW, barH), 1.0f);
                        if (barH >= 6.0)
                        {
                            IBrush capBrush = level >= 0.92 ? p.WaveformClipAccent : p.WaveformPeakCap;
                            ctx.FillRectangle(capBrush, new Rect(bx, barTop, barW, 1.5), 0.75f);
                        }
                    }
                }
            }
        }
    }

    private void DrawAudioClipsLane(
        DrawingContext ctx,
        EditViewModel vm,
        TimelineProjection proj,
        TimelinePalette p,
        in TimelineRenderState state)
    {
        double trackW = TimelineLayout.GetTrackWidth(vm, state.DisplayMode, state.ZoomFactor);
        var fullAudioRect = new Rect(TimelineLayout.TrackHorizontalPadding, TimelineLayout.WaveformTop, trackW, TimelineLayout.WaveformHeight);

        if (proj.AudioClips.Count == 0)
        {
            ctx.FillRectangle(p.AudioTrackBg, fullAudioRect, 4.0f);
            string emptyLabel = ResourceService.GetString(
                !vm.HasAudioTrack ? "EditTimeline_CanvasAudioNone" : "EditTimeline_CanvasAudioRemoved");
            FormattedText ft = _thumbnails.GetOrCreateRulerText(emptyLabel, state.IsDark, p.AudioEmptyTextBrush);
            double visCenterX = Math.Clamp(
                state.ViewportLeft + state.ViewportWidth * 0.5,
                TimelineLayout.TrackHorizontalPadding + 24.0,
                Math.Max(TimelineLayout.TrackHorizontalPadding + 24.0, TimelineLayout.TrackHorizontalPadding + trackW - 24.0));
            ctx.DrawText(ft, new Point(visCenterX - ft.Width * 0.5, TimelineLayout.WaveformTop + (TimelineLayout.WaveformHeight - ft.Height) * 0.5));
            return;
        }

        IReadOnlyList<float> peaks = vm.AudioWaveformPeaks;
        long srcTotalUs = Math.Max(1L, vm.TotalDurationUs);
        double visualVideoEndX = TimelineLayout.GetVisualVideoTrackEndX(proj, vm, state.ZoomFactor);

        for (int i = 0; i < proj.AudioClips.Count; i++)
        {
            var pa = proj.AudioClips[i];
            if (TimelineLayout.IsAudioAlignedWithLinkedVideo(proj, pa))
                continue;

            double insetL = i > 0 ? 1.0 : 0.0;
            double insetR = i < proj.AudioClips.Count - 1 ? 1.0 : 0.0;
            TimelineLayout.GetVisualClipHorizontalBounds(
                pa.Clip.ClipId, isAudio: true, pa.TimelineStartUs, pa.TimelineEndUs, insetL, insetR, vm, state.ZoomFactor,
                out double origL, out double origR, out double aL, out double aR, out bool isBeingTrimmed);

            if (Math.Max(origR, aR) < state.ViewportLeft - 40.0 || Math.Min(origL, aL) > state.ViewportLeft + state.ViewportWidth + 40.0)
                continue;

            if (isBeingTrimmed)
                DrawTrimmedGapOverlay(ctx, origL, origR, aL, aR, TimelineLayout.WaveformTop, TimelineLayout.WaveformHeight, p);

            var aRect = new Rect(aL, TimelineLayout.WaveformTop, Math.Max(4.0, aR - aL), TimelineLayout.WaveformHeight);
            bool isSelected = vm.IsAudioClipSelected(pa.Clip.ClipId);
            bool isLinkedHighlight = !isSelected && vm.IsAudioLinked && pa.Clip.LinkedVideoClipId.HasValue &&
                                     vm.IsVideoClipSelected(pa.Clip.LinkedVideoClipId.Value);
            bool isHovered = state.HoveredAudioClipId == pa.Clip.ClipId;
            bool isBeingReordered =
                (state.DragKind == TimelineDragKind.ReorderAudioClip && state.ReorderDraggingActive && state.DragClipId == pa.Clip.ClipId) ||
                (state.DragKind == TimelineDragKind.ReorderVideoClip && state.ReorderDraggingActive && vm.IsAudioLinked && pa.Clip.LinkedVideoClipId == state.DragClipId);

            using (isBeingReordered ? ctx.PushOpacity(0.28) : default)
            {
                DrawAudioClipCardContent(ctx, vm, pa, aRect, peaks, srcTotalUs, p, in state);
                if (aRect.Right > visualVideoEndX + 1.0)
                    DrawUnplayedAudioTailOverlay(ctx, aRect, visualVideoEndX, state.IsDark, p);
            }

            IPen borderPen = isSelected
                ? p.ClipSelectedBorderPen
                : (isLinkedHighlight ? p.LinkedAudioBorderPen : (isHovered ? p.ClipHoverBorderPen : p.ClipIdleBorderPen));
            ctx.DrawRectangle(
                null,
                borderPen,
                new Rect(aRect.X + 0.75, aRect.Y + 0.75, Math.Max(2.0, aRect.Width - 1.5), aRect.Height - 1.5),
                4.0f,
                4.0f);

            if ((isSelected || isHovered) && aRect.Width >= 20.0)
                DrawClipEdgeHandles(ctx, aRect, isSelected, p);

            bool activeAudioStart = (state.DragKind == TimelineDragKind.TrimAudioStart && state.DragClipId == pa.Clip.ClipId) ||
                                    (state.DragKind == TimelineDragKind.None && state.HoveredEdgeIsAudio && state.HoveredEdgeClipId == pa.Clip.ClipId && state.HoveredEdgeIsStart);
            bool activeAudioEnd = (state.DragKind == TimelineDragKind.TrimAudioEnd && state.DragClipId == pa.Clip.ClipId) ||
                                  (state.DragKind == TimelineDragKind.None && state.HoveredEdgeIsAudio && state.HoveredEdgeClipId == pa.Clip.ClipId && !state.HoveredEdgeIsStart);
            if (activeAudioStart) DrawDirectionalTrimBracket(ctx, aRect, isStartEdge: true, p);
            if (activeAudioEnd) DrawDirectionalTrimBracket(ctx, aRect, isStartEdge: false, p);

            if (pa.Clip.LinkedVideoClipId.HasValue && aRect.Width >= 24.0)
                DrawChainLinkBadge(ctx, aRect.X + 4.0, aRect.Y + 3.0, p);
        }
    }

    private void DrawUnplayedAudioTailOverlay(DrawingContext ctx, Rect aRect, double videoEndX, bool isDark, TimelinePalette p)
    {
        double tailL = Math.Max(aRect.X, videoEndX);
        double tailW = aRect.Right - tailL;
        if (tailW <= 1.0) return;

        var tailRect = new Rect(tailL, aRect.Y, tailW, aRect.Height);
        using (ctx.PushClip(new RoundedRect(aRect, 4.0)))
        using (ctx.PushClip(tailRect))
        {
            ctx.FillRectangle(p.UnplayedTailVeilBrush, tailRect);

            const double spacing = 7.0;
            double h = tailRect.Height;
            for (double x = tailRect.X - h; x < tailRect.Right + h; x += spacing)
                ctx.DrawLine(p.UnplayedTailHatchPen, new Point(x, tailRect.Bottom), new Point(x + h, tailRect.Y));

            if (videoEndX > aRect.X + 1.0 && videoEndX < aRect.Right - 1.0)
            {
                double cutX = Math.Floor(videoEndX) + 0.5;
                ctx.DrawLine(p.UnplayedTailCutPen, new Point(cutX, aRect.Y), new Point(cutX, aRect.Bottom));
            }

            if (tailW >= 54.0)
            {
                string label = ResourceService.GetString("EditTimeline_CanvasAudioPastVideo");
                FormattedText ft = _thumbnails.GetOrCreateBadgeText(label, isDark, p.AudioEmptyTextBrush);
                double pillW = ft.Width + 10.0;
                const double pillH = 14.0;
                var pill = new Rect(
                    tailRect.X + (tailW - pillW) * 0.5,
                    tailRect.Y + (tailRect.Height - pillH) * 0.5,
                    pillW,
                    pillH);
                ctx.FillRectangle(p.UnplayedTailPillBg, pill, 3.0f);
                ctx.DrawText(ft, new Point(pill.X + 5.0, pill.Y + (pillH - ft.Height) * 0.5));
            }
        }
    }

    private void DrawFloatingReorderClip(
        DrawingContext ctx,
        EditViewModel vm,
        TimelineProjection proj,
        TimelinePalette p,
        in TimelineRenderState state)
    {
        if (!state.ReorderDraggingActive || state.ReorderTargetIndex < 0)
            return;

        if (state.DragKind == TimelineDragKind.ReorderVideoClip)
        {
            var dragVc = proj.FindVideoClip(state.DragClipId);
            if (!dragVc.HasValue) return;

            var (first, last) = TimelineLayout.GetVideoGroupBounds(proj, dragVc.Value.Index);
            if (last > first)
            {
                long groupStart = proj.VideoClips[first].TimelineStartUs;
                double originalX = TimelineLayout.EffectiveUsToCanvasX(groupStart, vm, state.DisplayMode, state.ZoomFactor);
                double shift = state.DragCurrentCanvasX - state.DragGrabOffsetX -
                               TimelineLayout.EffectiveUsToCanvasX(dragVc.Value.TimelineStartUs, vm, state.DisplayMode, state.ZoomFactor);
                double left = originalX + shift;
                double right = TimelineLayout.EffectiveUsToCanvasX(proj.VideoClips[last].TimelineEndUs, vm, state.DisplayMode, state.ZoomFactor) + shift;
                var audios = TimelineLayout.GetJoinedGroupAudio(proj, first);
                bool drawAudio = audios.Any(audio => !audio.Clip.IsSilenceSpacer);
                var ghost = new Rect(left, TimelineLayout.FilmstripTop - 2.0, Math.Max(1.0, right - left),
                    drawAudio ? TimelineLayout.WaveformBottom - TimelineLayout.FilmstripTop : TimelineLayout.FilmstripHeight);
                long[] nativePts = vm.GetCachedTimelineFrameStartUs();
                int frameCount = vm.TimelineFrames.Count;
                double tile = Math.Max(28.0, TimelineLayout.FilmstripHeight * Math.Clamp(vm.EffectiveVideoAspectRatio, 0.55, 2.2));
                var emptySlicesGroup = Array.Empty<(long TimelineStartUs, long TimelineEndUs, int SourceFrameIndex, int ClipIndex)>();

                using (ctx.PushOpacity(0.94))
                {
                    ctx.FillRectangle(p.FloatingShadowBrush, new Rect(ghost.X + 2.0, ghost.Y + 3.0, ghost.Width, ghost.Height), 5.0f);
                    using (ctx.PushClip(new RoundedRect(ghost, 5.0)))
                    {
                        for (int i = first; i <= last; i++)
                        {
                            var piece = proj.VideoClips[i];
                            double l = TimelineLayout.EffectiveUsToCanvasX(piece.TimelineStartUs, vm, state.DisplayMode, state.ZoomFactor);
                            double r = TimelineLayout.EffectiveUsToCanvasX(piece.TimelineEndUs, vm, state.DisplayMode, state.ZoomFactor);
                            DrawVideoClipCardContent(
                                ctx, vm, piece, new Rect(l + shift, ghost.Y, Math.Max(1.0, r - l), TimelineLayout.FilmstripHeight),
                                nativePts, frameCount, tile, Math.Max(10, frameCount / 4), p,
                                usePerFrameTileGrid: false, emptySlicesGroup, in state,
                                clipOffsetX: shift, applyRoundedClip: false, showBadge: false);
                        }
                        if (drawAudio)
                        {
                            foreach (var audio in audios)
                            {
                                double l = TimelineLayout.EffectiveUsToCanvasX(audio.TimelineStartUs, vm, state.DisplayMode, state.ZoomFactor);
                                double r = TimelineLayout.EffectiveUsToCanvasX(audio.TimelineEndUs, vm, state.DisplayMode, state.ZoomFactor);
                                DrawAudioClipCardContent(
                                    ctx, vm, audio,
                                    new Rect(l + shift, TimelineLayout.FilmstripBottom - 2.0, Math.Max(1.0, r - l), TimelineLayout.WaveformBottom - TimelineLayout.FilmstripBottom),
                                    vm.AudioWaveformPeaks, Math.Max(1L, vm.TotalDurationUs), p, in state, applyRoundedClip: false);
                            }
                        }
                    }
                    ctx.DrawRectangle(null, p.ClipSelectedBorderPen, ghost, 5.0f, 5.0f);
                }

                long boundaryUs = state.ReorderTargetIndex >= proj.VideoClips.Count
                    ? proj.EffectiveVideoDurationUs
                    : proj.VideoClips[state.ReorderTargetIndex].TimelineStartUs;
                double x = Math.Floor(TimelineLayout.EffectiveUsToCanvasX(boundaryUs, vm, state.DisplayMode, state.ZoomFactor)) + 0.5;
                ctx.DrawLine(
                    p.ReorderInsertPen,
                    new Point(x, TimelineLayout.FilmstripTop - 4.0),
                    new Point(x, (drawAudio ? TimelineLayout.WaveformBottom : TimelineLayout.FilmstripBottom) + 4.0));
                return;
            }

            double origL = TimelineLayout.EffectiveUsToCanvasX(dragVc.Value.TimelineStartUs, vm, state.DisplayMode, state.ZoomFactor);
            double origR = TimelineLayout.EffectiveUsToCanvasX(dragVc.Value.TimelineEndUs, vm, state.DisplayMode, state.ZoomFactor);
            double fullW = Math.Max(16.0, origR - origL);
            double floatL = state.DragCurrentCanvasX - state.DragGrabOffsetX;

            long[] pts = vm.GetCachedTimelineFrameStartUs();
            int count = vm.TimelineFrames.Count;
            double tileAspect = Math.Clamp(vm.EffectiveVideoAspectRatio, 0.55, 2.2);
            double tileW = Math.Max(28.0, TimelineLayout.FilmstripHeight * tileAspect);
            int nearestFallbackDist = Math.Max(10, count / 4);
            var emptySlices = Array.Empty<(long TimelineStartUs, long TimelineEndUs, int SourceFrameIndex, int ClipIndex)>();

            ProjectedAudioClip linkedA = default;
            bool hasLinkedAudio = vm.IsAudioLinked &&
                                  vm.HasAudioTrack &&
                                  vm.FrameCache.WaveformState != TimelineWaveformState.NoAudio &&
                                  TimelineLayout.TryGetAlignedLinkedAudio(proj, dragVc.Value, out linkedA);

            if (hasLinkedAudio)
            {
                var floatUnifiedRect = new Rect(floatL, TimelineLayout.FilmstripTop - 2.0, fullW, TimelineLayout.WaveformBottom - TimelineLayout.FilmstripTop);
                var floatVSub = new Rect(floatL, TimelineLayout.FilmstripTop - 2.0, fullW, TimelineLayout.FilmstripHeight);
                var floatASub = new Rect(floatL, TimelineLayout.FilmstripBottom - 2.0, fullW, TimelineLayout.WaveformBottom - TimelineLayout.FilmstripBottom);

                using (ctx.PushOpacity(0.94))
                {
                    ctx.FillRectangle(
                        p.FloatingShadowBrush,
                        new Rect(floatUnifiedRect.X + 2.0, floatUnifiedRect.Y + 3.0, floatUnifiedRect.Width, floatUnifiedRect.Height),
                        5.0f);
                    using (ctx.PushClip(new RoundedRect(floatUnifiedRect, 5.0)))
                    {
                        DrawVideoClipCardContent(
                            ctx, vm, dragVc.Value, floatVSub, pts, count, tileW, nearestFallbackDist,
                            p, usePerFrameTileGrid: false, emptySlices, in state,
                            clipOffsetX: floatL - origL, applyRoundedClip: false);
                        DrawAudioClipCardContent(
                            ctx, vm, linkedA, floatASub, vm.AudioWaveformPeaks, Math.Max(1L, vm.TotalDurationUs),
                            p, in state, applyRoundedClip: false);
                        double splitY = Math.Floor(TimelineLayout.FilmstripBottom - 2.0) + 0.5;
                        ctx.DrawLine(p.ClipIdleBorderPen, new Point(floatUnifiedRect.X, splitY), new Point(floatUnifiedRect.Right, splitY));
                    }
                    ctx.DrawRectangle(null, p.ClipSelectedBorderPen, floatUnifiedRect, 5.0f, 5.0f);
                }
            }
            else
            {
                var floatVRect = new Rect(floatL, TimelineLayout.FilmstripTop - 2.0, fullW, TimelineLayout.FilmstripHeight);
                using (ctx.PushOpacity(0.94))
                {
                    ctx.FillRectangle(
                        p.FloatingShadowBrush,
                        new Rect(floatVRect.X + 2.0, floatVRect.Y + 3.0, floatVRect.Width, floatVRect.Height),
                        5.0f);
                    DrawVideoClipCardContent(
                        ctx, vm, dragVc.Value, floatVRect, pts, count, tileW, nearestFallbackDist,
                        p, usePerFrameTileGrid: false, emptySlices, in state,
                        clipOffsetX: floatL - origL);
                    ctx.DrawRectangle(null, p.ClipSelectedBorderPen, floatVRect, 5.0f, 5.0f);
                }
            }

            double insertX = state.ReorderTargetIndex >= proj.VideoClips.Count
                ? TimelineLayout.EffectiveUsToCanvasX(proj.EffectiveVideoDurationUs, vm, state.DisplayMode, state.ZoomFactor)
                : TimelineLayout.EffectiveUsToCanvasX(proj.VideoClips[state.ReorderTargetIndex].TimelineStartUs, vm, state.DisplayMode, state.ZoomFactor);
            insertX = Math.Floor(insertX) + 0.5;
            double insertBottom = hasLinkedAudio ? TimelineLayout.WaveformBottom + 4.0 : TimelineLayout.FilmstripBottom + 4.0;
            ctx.DrawLine(p.ReorderInsertPen, new Point(insertX, TimelineLayout.FilmstripTop - 4.0), new Point(insertX, insertBottom));
        }
        else if (state.DragKind == TimelineDragKind.ReorderAudioClip)
        {
            var dragAc = proj.FindAudioClip(state.DragClipId);
            if (!dragAc.HasValue) return;

            double origL = TimelineLayout.EffectiveUsToCanvasX(dragAc.Value.TimelineStartUs, vm, state.DisplayMode, state.ZoomFactor);
            double origR = TimelineLayout.EffectiveUsToCanvasX(dragAc.Value.TimelineEndUs, vm, state.DisplayMode, state.ZoomFactor);
            double fullW = Math.Max(16.0, origR - origL);
            double floatL = state.DragCurrentCanvasX - state.DragGrabOffsetX;

            var floatARect = new Rect(floatL, TimelineLayout.WaveformTop - 2.0, fullW, TimelineLayout.WaveformHeight);
            using (ctx.PushOpacity(0.92))
            {
                ctx.FillRectangle(
                    p.FloatingAudioShadowBrush,
                    new Rect(floatARect.X + 2.0, floatARect.Y + 3.0, floatARect.Width, floatARect.Height),
                    4.0f);
                DrawAudioClipCardContent(ctx, vm, dragAc.Value, floatARect, vm.AudioWaveformPeaks, Math.Max(1L, vm.TotalDurationUs), p, in state);
                ctx.DrawRectangle(null, p.ClipSelectedBorderPen, floatARect, 4.0f, 4.0f);
            }

            double insertX = state.ReorderTargetIndex == state.DragOrigClipIndex || state.ReorderTargetIndex == state.DragOrigClipIndex + 1
                ? Math.Max(TimelineLayout.TrackHorizontalPadding, floatL)
                : state.ReorderTargetIndex >= proj.AudioClips.Count
                    ? TimelineLayout.EffectiveUsToCanvasX(proj.EffectiveAudioDurationUs, vm, state.DisplayMode, state.ZoomFactor)
                    : TimelineLayout.EffectiveUsToCanvasX(proj.AudioClips[state.ReorderTargetIndex].TimelineStartUs, vm, state.DisplayMode, state.ZoomFactor);
            insertX = Math.Floor(insertX) + 0.5;
            ctx.DrawLine(p.ReorderInsertPen, new Point(insertX, TimelineLayout.WaveformTop - 3.0), new Point(insertX, TimelineLayout.WaveformBottom + 3.0));
        }
    }

    private static void DrawContinuousDropIndicator(DrawingContext ctx, TimelinePalette p, in TimelineRenderState state)
    {
        if (state.ContinuousDropCanvasX is not double dropX)
            return;
        double x = Math.Floor(dropX) + 0.5;
        ctx.DrawLine(p.DropInsertPen, new Point(x, TimelineLayout.FilmstripTop - 4.0), new Point(x, TimelineLayout.WaveformBottom + 4.0));
    }

    private static void DrawTrimmedGapOverlay(
        DrawingContext ctx,
        double origL,
        double origR,
        double visL,
        double visR,
        double top,
        double height,
        TimelinePalette p)
    {
        if (visL > origL + 1.0)
        {
            var gap = new Rect(origL, top, visL - origL, height);
            ctx.FillRectangle(p.AudioMutedBg, gap, 4.0f);
            ctx.DrawRectangle(null, p.ClipIdleBorderPen, gap, 4.0f, 4.0f);
        }
        if (visR < origR - 1.0)
        {
            var gap = new Rect(visR, top, origR - visR, height);
            ctx.FillRectangle(p.AudioMutedBg, gap, 4.0f);
            ctx.DrawRectangle(null, p.ClipIdleBorderPen, gap, 4.0f, 4.0f);
        }
    }

    private static void DrawUnifiedLinkedEdgeHandles(DrawingContext ctx, Rect unifiedRect, bool isSelected, TimelinePalette p)
    {
        double hW = isSelected ? 5.5 : 3.5;
        double hH = Math.Max(18.0, unifiedRect.Height - 12.0);
        double hy = unifiedRect.Y + (unifiedRect.Height - hH) * 0.5;

        var leftRect = new Rect(unifiedRect.X + 1.5, hy, hW, hH);
        var rightRect = new Rect(unifiedRect.Right - 1.5 - hW, hy, hW, hH);
        ctx.FillRectangle(p.ClipHandleBrush, leftRect, 2.5f);
        ctx.FillRectangle(p.ClipHandleBrush, rightRect, 2.5f);

        if (isSelected)
        {
            double gxL = leftRect.X + leftRect.Width * 0.5;
            double gxR = rightRect.X + rightRect.Width * 0.5;
            ctx.DrawLine(p.ClipHandleGripPen, new Point(gxL, hy + 12.0), new Point(gxL, hy + hH - 12.0));
            ctx.DrawLine(p.ClipHandleGripPen, new Point(gxR, hy + 12.0), new Point(gxR, hy + hH - 12.0));
        }
    }

    private static void DrawDirectionalTrimBracket(DrawingContext ctx, Rect rect, bool isStartEdge, TimelinePalette p)
    {
        const double armW = 7.0;
        const double thick = 2.5;
        IBrush brush = p.PlayheadSpanBarBrush;
        if (isStartEdge)
        {
            ctx.FillRectangle(brush, new Rect(rect.X, rect.Y, thick, rect.Height), 1.0f);
            ctx.FillRectangle(brush, new Rect(rect.X, rect.Y, armW, thick), 1.0f);
            ctx.FillRectangle(brush, new Rect(rect.X, rect.Bottom - thick, armW, thick), 1.0f);
        }
        else
        {
            ctx.FillRectangle(brush, new Rect(rect.Right - thick, rect.Y, thick, rect.Height), 1.0f);
            ctx.FillRectangle(brush, new Rect(rect.Right - armW, rect.Y, armW, thick), 1.0f);
            ctx.FillRectangle(brush, new Rect(rect.Right - armW, rect.Bottom - thick, armW, thick), 1.0f);
        }
    }

    private static void DrawChainLinkBadge(DrawingContext ctx, double x, double y, TimelinePalette p)
    {
        var bg = new Rect(x, y, 14.0, 12.0);
        ctx.FillRectangle(p.StaticClipBadgeBg, bg, 3.0f);
        ctx.DrawRectangle(null, p.ChainLinkPen, new Rect(x + 2.5, y + 3.8, 5.2, 4.4), 2.0f, 2.0f);
        ctx.DrawRectangle(null, p.ChainLinkPen, new Rect(x + 6.3, y + 3.8, 5.2, 4.4), 2.0f, 2.0f);
    }

    private static void DrawClipEdgeHandles(DrawingContext ctx, Rect rect, bool isSelected, TimelinePalette p)
    {
        double hW = isSelected ? 5.5 : 3.5;
        double hH = Math.Min(rect.Height - 8.0, 26.0);
        if (hH < 8.0) return;
        double hy = rect.Y + (rect.Height - hH) * 0.5;

        var leftRect = new Rect(rect.X + 1.5, hy, hW, hH);
        var rightRect = new Rect(rect.Right - 1.5 - hW, hy, hW, hH);
        ctx.FillRectangle(p.ClipHandleBrush, leftRect, 2.0f);
        ctx.FillRectangle(p.ClipHandleBrush, rightRect, 2.0f);

        if (isSelected)
        {
            double gxL = leftRect.X + leftRect.Width * 0.5;
            double gxR = rightRect.X + rightRect.Width * 0.5;
            ctx.DrawLine(p.ClipHandleGripPen, new Point(gxL, hy + 5.0), new Point(gxL, hy + hH - 5.0));
            ctx.DrawLine(p.ClipHandleGripPen, new Point(gxR, hy + 5.0), new Point(gxR, hy + hH - 5.0));
        }
    }

    private static void DrawRepeatedThumbTiles(DrawingContext ctx, Bitmap? bmp, Rect clipRect, double tileW, TimelinePalette p)
    {
        int tileCount = Math.Max(1, (int)Math.Ceiling(clipRect.Width / tileW));
        double actualW = clipRect.Width / tileCount;
        for (int t = 0; t < tileCount; t++)
        {
            var dest = new Rect(clipRect.X + t * actualW, clipRect.Y, actualW + 0.5, clipRect.Height);
            if (bmp != null)
            {
                Rect srcRect = TimelineThumbnailStore.ComputeAspectFillSourceRect(bmp, dest.Width, dest.Height);
                ctx.DrawImage(bmp, srcRect, dest);
            }
            else
            {
                ctx.FillRectangle((t & 1) == 0 ? p.PlaceholderEven : p.PlaceholderOdd, dest);
            }
        }
    }

    private void DrawStaticClipBadge(DrawingContext ctx, Rect clipRect, string text, bool isDark, TimelinePalette p)
    {
        if (clipRect.Width < 36.0) return;
        FormattedText ft = _thumbnails.GetOrCreateBadgeText(text, isDark, p.StaticClipBadgeFg);
        double pillW = Math.Min(clipRect.Width - 10.0, ft.Width + 8.0);
        var pill = new Rect(clipRect.X + 5.0, clipRect.Y + 4.0, pillW, 14.0);
        ctx.FillRectangle(p.StaticClipBadgeBg, pill, 3.0f);
        ctx.DrawText(ft, new Point(pill.X + 4.0, pill.Y + (pill.Height - ft.Height) * 0.5));
    }

    private static void DrawCoverMarker(
        DrawingContext ctx,
        EditViewModel vm,
        TimelineProjection proj,
        TimelinePalette p,
        in TimelineRenderState state)
    {
        var (covX, originalX) = TimelineLayout.GetCoverPinPositions(vm, proj, state.DisplayMode, state.ZoomFactor);
        if (originalX is double ox)
        {
            const double rOrig = 5.5;
            ctx.DrawEllipse(p.OriginalPinFill, p.OriginalPinStrokePen, new Point(ox, TimelineLayout.CoverPinCenterY), rOrig, rOrig);
            using (ctx.PushTransform(Matrix.CreateScale(3.0, 3.0) * Matrix.CreateTranslation(ox, TimelineLayout.CoverPinCenterY)))
            {
                ctx.DrawGeometry(p.OriginalPinStarFill, null, TimelinePalette.UnitFivePointStarGeometry);
            }
        }

        if (!covX.HasValue) return;
        double cx = covX.Value;
        const double r = 6.5;
        ctx.DrawEllipse(p.CurrentPinFill, p.PinStrokePen, new Point(cx, TimelineLayout.CoverPinCenterY), r, r);
        using (ctx.PushTransform(Matrix.CreateScale(4.0, 4.0) * Matrix.CreateTranslation(cx, TimelineLayout.CoverPinCenterY)))
        {
            ctx.DrawGeometry(
                vm.CoverFollowsFrame ? p.StarFill : null,
                vm.CoverFollowsFrame ? null : p.StarOutlinePen,
                TimelinePalette.UnitFivePointStarGeometry);
        }
    }

    private static void DrawHoverGhostCursor(DrawingContext ctx, TimelinePalette p, in TimelineRenderState state)
    {
        if (state.HoverCanvasX is not double hx || state.DragKind != TimelineDragKind.None)
            return;
        double x = Math.Floor(hx) + 0.5;
        ctx.DrawLine(p.HoverGhostPen, new Point(x, TimelineLayout.RulerHeight), new Point(x, TimelineLayout.WaveformBottom));
    }

    private static void DrawMagneticSnapGuide(DrawingContext ctx, TimelinePalette p, in TimelineRenderState state)
    {
        if (state.ActiveSnapGuideX is not double gx)
            return;
        double x = Math.Floor(gx) + 0.5;
        ctx.DrawLine(p.SnapGuidePen, new Point(x, 0.0), new Point(x, TimelineLayout.WaveformBottom + 2.0));
    }

    private static void DrawPlayhead(DrawingContext ctx, EditViewModel vm, TimelinePalette p, in TimelineRenderState state)
    {
        bool isPlaying = vm.IsTimelinePlaying && state.LivePlaybackPosition.HasValue;
        long posUs = isPlaying
            ? Math.Max(0L, state.LivePlaybackPosition!.Value.Ticks / 10L)
            : vm.PlayheadEffectiveUs;
        double x = Math.Floor(TimelineLayout.EffectiveUsToCanvasX(posUs, vm, state.DisplayMode, state.ZoomFactor)) + 0.5;

        long frameEndUs = isPlaying
            ? posUs + (long)Math.Round(1_000_000.0 / vm.EffectiveTimelineFps)
            : (vm.PlayheadEffectiveFrameEndUs > posUs
                ? vm.PlayheadEffectiveFrameEndUs
                : posUs + (long)Math.Round(1_000_000.0 / vm.EffectiveTimelineFps));
        double rightX = Math.Max(
            x + 6.0,
            Math.Floor(TimelineLayout.EffectiveUsToCanvasX(frameEndUs, vm, state.DisplayMode, state.ZoomFactor)) + 0.5);
        double spanW = Math.Max(6.0, rightX - x);

        ctx.FillRectangle(p.PlayheadSpanTint, new Rect(x, 12.5, spanW, TimelineLayout.RulerHeight - 12.5));
        if (!isPlaying && spanW >= 10.0)
            ctx.FillRectangle(p.PlayheadSpanTint, new Rect(x, TimelineLayout.FilmstripTop, spanW, TimelineLayout.FilmstripHeight));

        ctx.FillRectangle(p.PlayheadSpanBarBrush, new Rect(x, TimelineLayout.RulerHeight - 3.0, spanW, 2.5), 0.75f);
        if (spanW >= 8.5)
            ctx.FillRectangle(p.PlayheadSpanBarBrush, new Rect(rightX - 1.5, TimelineLayout.RulerHeight - 5.5, 1.5, 5.0), 0.5f);

        ctx.DrawLine(p.PlayheadHaloPen, new Point(x, TimelineLayout.RulerHeight), new Point(x, TimelineLayout.WaveformBottom + 2.0));
        ctx.DrawLine(p.PlayheadLinePen, new Point(x, TimelineLayout.RulerHeight), new Point(x, TimelineLayout.WaveformBottom + 2.0));
        using (ctx.PushTransform(Matrix.CreateTranslation(x, 0.0)))
        {
            ctx.DrawGeometry(p.PlayheadFill, p.PlayheadCapStrokePen, TimelinePalette.UnitPlayheadCapGeometry);
        }
    }
}
