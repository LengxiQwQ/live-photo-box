using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using LivePhotoBox.Models;
using LivePhotoBox.ViewModels;

namespace LivePhotoBox.Controls.Editor.Timeline;

internal enum TimelineCoverPinHit
{
    None = 0,
    Current = 1,
    Original = 2
}

/// <summary>
/// Pure geometry constants, coordinate conversions, logical clip group helpers,
/// and hit-testing for the unified clip-first NLE timeline canvas.
/// Uses <see cref="TimelineMath"/> exclusively (zero legacy math references).
/// </summary>
internal static class TimelineLayout
{
    public const double CanvasHeightDip = 120.0;
    public const double BasePixelsPerSecond = 240.0;
    public const double MinZoomFactor = 0.15;
    public const double MaxZoomFactor = 16.0;
    public const double TrackHorizontalPadding = 10.0;
    public const double RulerHeight = 22.0;
    public const double FilmstripTop = 26.0;
    public const double FilmstripHeight = 52.0;
    public const double FilmstripBottom = FilmstripTop + FilmstripHeight;
    public const double WaveformTop = 83.0;
    public const double WaveformHeight = 30.0;
    public const double WaveformBottom = WaveformTop + WaveformHeight;
    public const double CoverPinCenterY = FilmstripTop - 2.0;
    public const double EdgeHitThresholdPx = 7.0;
    public const double SnapThresholdPx = 7.0;
    public const double ReorderDragThresholdPx = 8.0;

    // FrameGrid mode fixed 56x56 square frame card layout (horizontal scroll only; zoom disabled).
    public const double FrameGridCardSize = 56.0;
    public const double FrameGridCardGap = 4.0;
    public const double FrameGridPitch = FrameGridCardSize + FrameGridCardGap;
    public const double FrameGridTop = 16.0;
    public const double FrameGridBottom = FrameGridTop + FrameGridCardSize;

    public static long GetEffectiveTotalUs(EditViewModel? vm)
    {
        if (vm == null) return 0L;
        long eff = vm.EffectiveCanvasDurationUs;
        return eff > 0L ? eff : vm.TotalDurationUs;
    }

    /// <summary>
    /// Continuous-mode absolute scale (100% = 240 px/s, 15%..1600% free zoom).
    /// FrameGrid cards use fixed 56x56 geometry and never zoom.
    /// </summary>
    public static double GetPixelsPerUs(double zoomFactor)
    {
        return (BasePixelsPerSecond * zoomFactor) / 1_000_000.0;
    }

    public static bool TryComputeFitZoomFactor(
        long effectiveTotalUs,
        double viewportWidth,
        TimelineDisplayMode displayMode,
        out double fitZoom)
    {
        fitZoom = 1.0;
        if (displayMode == TimelineDisplayMode.FrameProportional ||
            effectiveTotalUs <= 0L ||
            viewportWidth <= TrackHorizontalPadding * 2.0 + 10.0)
        {
            return false;
        }

        double targetTrackW = Math.Max(40.0, viewportWidth - TrackHorizontalPadding * 2.0);
        double effSec = effectiveTotalUs / 1_000_000.0;
        fitZoom = Math.Clamp((targetTrackW / effSec) / BasePixelsPerSecond, MinZoomFactor, MaxZoomFactor);
        return true;
    }

    public static IReadOnlyList<(long TimelineStartUs, long TimelineEndUs, int SourceFrameIndex, int ClipIndex)> GetFrameGridSlices(EditViewModel vm)
    {
        return vm.CurrentTimelineProjection.ComputeEffectiveFrameSlices(
            vm.GetCachedTimelineFrameStartUs(), vm.TotalDurationUs, vm.EffectiveTimelineFps);
    }

    public static Rect GetFrameGridCardRect(int sliceIndex)
    {
        double x = TrackHorizontalPadding + sliceIndex * FrameGridPitch;
        return new Rect(x, FrameGridTop, FrameGridCardSize, FrameGridCardSize);
    }

    public static double FrameBoundaryX(int boundary, int frameCount) =>
        TrackHorizontalPadding + boundary * FrameGridPitch -
        (boundary == 0 ? 0.0 : boundary == frameCount ? FrameGridCardGap : FrameGridCardGap / 2.0);

    public static int GetFrameInsertionBoundary(double x, int frameCount) =>
        Math.Clamp((int)Math.Floor((x - TrackHorizontalPadding + FrameGridPitch / 2.0) / FrameGridPitch), 0, frameCount);

    public static Rect GetAppendFrameButtonRect(int frameCount) =>
        new(TrackHorizontalPadding + frameCount * FrameGridPitch + 4.0, FrameGridTop + (FrameGridCardSize - 24.0) / 2.0, 24.0, 24.0);

    public static bool HitTestFrameGridCard(Point pos, int sliceCount, out int sliceIndex)
    {
        sliceIndex = -1;
        if (sliceCount <= 0 || pos.Y < FrameGridTop - 4.0 || pos.Y > FrameGridBottom + 24.0)
            return false;

        double relX = pos.X - TrackHorizontalPadding;
        if (relX < -4.0)
            return false;

        int candidate = Math.Clamp((int)Math.Floor(Math.Max(0.0, relX) / FrameGridPitch), 0, sliceCount - 1);
        Rect cardRect = GetFrameGridCardRect(candidate);
        if (pos.X >= cardRect.X - 3.0 && pos.X <= cardRect.Right + 3.0)
        {
            sliceIndex = candidate;
            return true;
        }
        return false;
    }

    public static int GetImageDropFrame(Point point, int frameCount)
    {
        if (point.Y < FrameGridTop || point.Y > FrameGridBottom ||
            !HitTestFrameGridCard(point, frameCount, out int index))
        {
            return -1;
        }
        Rect card = GetFrameGridCardRect(index);
        return point.X >= card.X + 12.0 && point.X <= card.Right - 12.0 ? index : -1;
    }

    public static double GetCanvasWidth(EditViewModel? vm, TimelineDisplayMode mode, double zoomFactor, double viewportWidth)
    {
        if (mode == TimelineDisplayMode.FrameProportional && vm is { HasEffectiveMotionVideo: true })
        {
            int sliceCount = GetFrameGridSlices(vm).Count;
            double gridW = sliceCount > 0
                ? sliceCount * FrameGridCardSize + Math.Max(0, sliceCount - 1) * FrameGridCardGap
                : 0.0;
            return Math.Max(viewportWidth, TrackHorizontalPadding * 2.0 + gridW + 28.0);
        }

        long effUs = GetEffectiveTotalUs(vm);
        double contentW = effUs > 0L ? effUs * GetPixelsPerUs(zoomFactor) : 0.0;
        return Math.Max(viewportWidth, TrackHorizontalPadding * 2.0 + contentW);
    }

    public static double GetTrackWidth(EditViewModel? vm, TimelineDisplayMode mode, double zoomFactor)
    {
        if (mode == TimelineDisplayMode.FrameProportional && vm is { HasEffectiveMotionVideo: true })
        {
            int sliceCount = GetFrameGridSlices(vm).Count;
            return Math.Max(1.0, sliceCount * FrameGridCardSize + Math.Max(0, sliceCount - 1) * FrameGridCardGap);
        }

        long effUs = GetEffectiveTotalUs(vm);
        return Math.Max(1.0, effUs * GetPixelsPerUs(zoomFactor));
    }

    public static double EffectiveUsToCanvasX(long effectiveUs, EditViewModel? vm, TimelineDisplayMode mode, double zoomFactor)
    {
        if (mode == TimelineDisplayMode.FrameProportional && vm is { HasEffectiveMotionVideo: true })
        {
            var slices = GetFrameGridSlices(vm);
            if (slices.Count == 0 || effectiveUs <= 0L)
                return TrackHorizontalPadding;
            for (int i = 0; i < slices.Count; i++)
            {
                var sl = slices[i];
                if (effectiveUs < sl.TimelineEndUs || i == slices.Count - 1)
                {
                    Rect r = GetFrameGridCardRect(i);
                    double dur = Math.Max(1.0, sl.TimelineEndUs - sl.TimelineStartUs);
                    double u = Math.Clamp((effectiveUs - sl.TimelineStartUs) / dur, 0.0, 1.0);
                    return r.X + u * r.Width;
                }
            }
            return TrackHorizontalPadding;
        }

        if (effectiveUs <= 0L) return TrackHorizontalPadding;
        return TrackHorizontalPadding + effectiveUs * GetPixelsPerUs(zoomFactor);
    }

    public static long CanvasXToEffectiveUs(double canvasX, EditViewModel? vm, TimelineDisplayMode mode, double zoomFactor, double viewportWidth)
    {
        if (mode == TimelineDisplayMode.FrameProportional && vm is { HasEffectiveMotionVideo: true })
        {
            var slices = GetFrameGridSlices(vm);
            if (slices.Count == 0) return 0L;
            int idx = Math.Clamp((int)Math.Floor(Math.Max(0.0, canvasX - TrackHorizontalPadding) / FrameGridPitch), 0, slices.Count - 1);
            return slices[idx].TimelineStartUs;
        }

        long totalUs = GetEffectiveTotalUs(vm);
        double ppu = GetPixelsPerUs(zoomFactor);
        if (ppu <= 0.0) return 0L;
        double canvasW = GetCanvasWidth(vm, mode, zoomFactor, viewportWidth);
        long rulerMaxUs = Math.Max(totalUs, (long)Math.Floor(Math.Max(0.0, canvasW - TrackHorizontalPadding) / ppu));
        long raw = (long)Math.Round((canvasX - TrackHorizontalPadding) / ppu);
        return Math.Clamp(raw, 0L, rulerMaxUs);
    }

    public static (int First, int Last) GetVideoGroupBounds(TimelineProjection projection, int index)
    {
        Guid group = projection.VideoClips[index].Clip.LogicalClipId;
        int first = index;
        int last = index;
        while (first > 0 && projection.VideoClips[first - 1].Clip.LogicalClipId == group) first--;
        while (last < projection.VideoClips.Count - 1 && projection.VideoClips[last + 1].Clip.LogicalClipId == group) last++;
        return (first, last);
    }

    public static IReadOnlyList<ProjectedAudioClip> GetJoinedGroupAudio(TimelineProjection projection, int index)
    {
        var (first, last) = GetVideoGroupBounds(projection, index);
        if (first == last) return [];
        var ids = new HashSet<Guid>();
        for (int i = first; i <= last; i++) ids.Add(projection.VideoClips[i].Clip.ClipId);
        var joined = projection.AudioClips
            .Where(audio => audio.Clip.LinkedVideoClipId is Guid id && ids.Contains(id))
            .OrderBy(audio => audio.TimelineStartUs)
            .ToArray();
        long next = projection.VideoClips[first].TimelineStartUs;
        foreach (var audio in joined)
        {
            if (audio.TimelineStartUs != next) return [];
            next = audio.TimelineEndUs;
        }
        return next == projection.VideoClips[last].TimelineEndUs ? joined : [];
    }

    public static bool TryGetAlignedLinkedAudio(TimelineProjection proj, ProjectedVideoClip vc, out ProjectedAudioClip linkedAudio)
    {
        linkedAudio = default;
        for (int i = 0; i < proj.AudioClips.Count; i++)
        {
            var pa = proj.AudioClips[i];
            if (pa.Clip.LinkedVideoClipId == vc.Clip.ClipId)
            {
                if (vc.TimelineStartUs == pa.TimelineStartUs && vc.TimelineEndUs == pa.TimelineEndUs)
                {
                    linkedAudio = pa;
                    return true;
                }
                return false;
            }
        }
        return false;
    }

    public static bool IsAudioAlignedWithLinkedVideo(TimelineProjection proj, ProjectedAudioClip pa)
    {
        if (!pa.Clip.LinkedVideoClipId.HasValue) return false;
        var vc = proj.FindVideoClip(pa.Clip.LinkedVideoClipId.Value);
        if (!vc.HasValue) return false;
        var groupAudio = GetJoinedGroupAudio(proj, vc.Value.Index);
        return groupAudio.Count > 0 || TryGetAlignedLinkedAudio(proj, vc.Value, out _);
    }

    /// <summary>
    /// Returns true when the video clip (or its multi-piece logical group) is rendered as a single
    /// unified video+audio card spanning <see cref="FilmstripTop"/> through <see cref="WaveformBottom"/>.
    /// </summary>
    public static bool IsUnifiedLinkedVideoAt(TimelineProjection proj, int videoIndex)
    {
        if (videoIndex < 0 || videoIndex >= proj.VideoClips.Count)
            return false;

        var (first, last) = GetVideoGroupBounds(proj, videoIndex);
        if (last > first)
        {
            var joined = GetJoinedGroupAudio(proj, first);
            return joined.Count > 0 && joined.Any(a => !a.Clip.IsSilenceSpacer);
        }

        return TryGetAlignedLinkedAudio(proj, proj.VideoClips[videoIndex], out _);
    }

    public static void GetVisualClipHorizontalBounds(
        Guid clipId,
        bool isAudio,
        long baseStartUs,
        long baseEndUs,
        double insetL,
        double insetR,
        EditViewModel vm,
        double zoomFactor,
        out double origL,
        out double origR,
        out double visL,
        out double visR,
        out bool isBeingTrimmed)
    {
        double ppu = GetPixelsPerUs(zoomFactor);
        origL = TrackHorizontalPadding + Math.Max(0L, baseStartUs) * ppu + insetL;
        origR = Math.Max(origL + 4.0, TrackHorizontalPadding + Math.Max(0L, baseEndUs) * ppu - insetR);
        visL = origL;
        visR = origR;
        isBeingTrimmed = false;

        if (vm.LiveEdgeTrimVisual is { } trim)
        {
            bool match = (!isAudio && !trim.IsAudioPrimary && trim.ClipId == clipId) ||
                         (!isAudio && trim.IsAudioPrimary && trim.LinkedCompanionClipId == clipId) ||
                         (isAudio && trim.IsAudioPrimary && trim.ClipId == clipId) ||
                         (isAudio && !trim.IsAudioPrimary && trim.LinkedCompanionClipId == clipId);
            if (match)
            {
                isBeingTrimmed = true;
                double deltaPx = trim.AppliedDeltaUs * ppu;
                if (trim.IsStartEdge)
                {
                    if (trim.AppliedDeltaUs > 0L)
                    {
                        visL = Math.Min(origR - 4.0, origL + deltaPx);
                    }
                    else if (trim.AppliedDeltaUs < 0L)
                    {
                        visL = origL;
                        visR = origR + (-deltaPx);
                    }
                }
                else
                {
                    visR = Math.Max(origL + 4.0, origR + deltaPx);
                }
            }
            else if (trim.ExtendDeltaUs > 0L && baseStartUs >= trim.OrigClipEndUs)
            {
                bool trackAffected = (!isAudio && (!trim.IsAudioPrimary || trim.LinkedCompanionClipId.HasValue)) ||
                                     (isAudio && (trim.IsAudioPrimary || trim.LinkedCompanionClipId.HasValue));
                if (trackAffected)
                {
                    double shiftPx = trim.ExtendDeltaUs * ppu;
                    visL += shiftPx;
                    visR += shiftPx;
                }
            }
        }
    }

    public static void GetVisualGroupHorizontalBounds(
        TimelineProjection proj,
        int first,
        int last,
        double insetL,
        double insetR,
        EditViewModel vm,
        double zoomFactor,
        out double origL,
        out double origR,
        out double visL,
        out double visR,
        out bool isBeingTrimmed)
    {
        long baseStartUs = proj.VideoClips[first].TimelineStartUs;
        long baseEndUs = proj.VideoClips[last].TimelineEndUs;
        double ppu = GetPixelsPerUs(zoomFactor);
        origL = TrackHorizontalPadding + Math.Max(0L, baseStartUs) * ppu + insetL;
        origR = Math.Max(origL + 4.0, TrackHorizontalPadding + Math.Max(0L, baseEndUs) * ppu - insetR);
        visL = origL;
        visR = origR;
        isBeingTrimmed = false;

        if (vm.LiveEdgeTrimVisual is not { } trim)
            return;

        bool match = false;
        for (int m = first; m <= last; m++)
        {
            Guid memberId = proj.VideoClips[m].Clip.ClipId;
            if ((!trim.IsAudioPrimary && trim.ClipId == memberId) ||
                (trim.IsAudioPrimary && trim.LinkedCompanionClipId == memberId))
            {
                match = true;
                break;
            }
        }

        if (match)
        {
            isBeingTrimmed = true;
            double deltaPx = trim.AppliedDeltaUs * ppu;
            if (trim.IsStartEdge)
            {
                if (trim.AppliedDeltaUs > 0L)
                {
                    visL = Math.Min(origR - 4.0, origL + deltaPx);
                }
                else if (trim.AppliedDeltaUs < 0L)
                {
                    visL = origL;
                    visR = origR + (-deltaPx);
                }
            }
            else
            {
                visR = Math.Max(origL + 4.0, origR + deltaPx);
            }
        }
        else if (trim.ExtendDeltaUs > 0L && baseStartUs >= trim.OrigClipEndUs)
        {
            bool trackAffected = !trim.IsAudioPrimary || trim.LinkedCompanionClipId.HasValue;
            if (trackAffected)
            {
                double shiftPx = trim.ExtendDeltaUs * ppu;
                visL += shiftPx;
                visR += shiftPx;
            }
        }
    }

    public static long GetEffectiveVisualSourceStartUs(Guid clipId, bool isAudio, long baseSourceStartUs, EditViewModel vm)
    {
        if (vm.LiveEdgeTrimVisual is { } trim && trim.IsStartEdge)
        {
            bool match = (!isAudio && !trim.IsAudioPrimary && trim.ClipId == clipId) ||
                         (!isAudio && trim.IsAudioPrimary && trim.LinkedCompanionClipId == clipId) ||
                         (isAudio && trim.IsAudioPrimary && trim.ClipId == clipId) ||
                         (isAudio && !trim.IsAudioPrimary && trim.LinkedCompanionClipId == clipId);
            if (match)
                return Math.Max(0L, baseSourceStartUs + trim.AppliedDeltaUs);
        }
        return baseSourceStartUs;
    }

    public static double GetVisualVideoTrackEndX(TimelineProjection proj, EditViewModel vm, double zoomFactor)
    {
        if (proj.VideoClips.Count == 0)
            return TrackHorizontalPadding;
        double maxR = TrackHorizontalPadding;
        for (int i = 0; i < proj.VideoClips.Count; i++)
        {
            var (first, last) = GetVideoGroupBounds(proj, i);
            double insetL = first > 0 ? 1.0 : 0.0;
            double insetR = last < proj.VideoClips.Count - 1 ? 1.0 : 0.0;
            double visR;
            if (last > first)
            {
                GetVisualGroupHorizontalBounds(proj, first, last, insetL, insetR, vm, zoomFactor,
                    out _, out _, out _, out visR, out _);
                i = last;
            }
            else
            {
                var vc = proj.VideoClips[i];
                GetVisualClipHorizontalBounds(
                    vc.Clip.ClipId, isAudio: false, vc.TimelineStartUs, vc.TimelineEndUs, insetL, insetR, vm, zoomFactor,
                    out _, out _, out _, out visR, out _);
            }
            if (visR > maxR) maxR = visR;
        }
        return maxR;
    }

    public static (double? Current, double? Original) GetCoverPinPositions(
        EditViewModel vm,
        TimelineProjection proj,
        TimelineDisplayMode mode,
        double zoomFactor)
    {
        double? currentX = vm.GetEffectiveCoverMapping() is { } current
            ? EffectiveUsToCanvasX(current.TimelineUs, vm, mode, zoomFactor)
            : null;
        if (vm.IsOriginalCoverAvailable && vm.OriginalCoverFrameIndex >= 0 &&
            proj.MapSourceFrameToTimeline(vm.OriginalCoverFrameIndex, vm.GetCachedTimelineFrameStartUs(), vm.TotalDurationUs) is { } original)
        {
            double originalX = EffectiveUsToCanvasX(original.TimelineUs, vm, mode, zoomFactor);
            if (!currentX.HasValue || Math.Abs(originalX - currentX.Value) >= 4.0)
                return (currentX, originalX);
        }
        return (currentX, null);
    }

    public static TimelineCoverPinHit HitTestCoverPin(
        EditViewModel vm,
        TimelineProjection proj,
        Point pos,
        TimelineDisplayMode mode,
        double zoomFactor)
    {
        const double radius = 8.0;
        double dy = pos.Y - CoverPinCenterY;
        if (Math.Abs(dy) > radius) return TimelineCoverPinHit.None;

        var (currentX, originalX) = GetCoverPinPositions(vm, proj, mode, zoomFactor);
        double currentDx = Math.Abs(pos.X - (currentX ?? double.PositiveInfinity));
        double originalDx = Math.Abs(pos.X - (originalX ?? double.PositiveInfinity));
        double dx = Math.Min(currentDx, originalDx);
        if (dx * dx + dy * dy > radius * radius) return TimelineCoverPinHit.None;
        return originalDx < currentDx ? TimelineCoverPinHit.Original : TimelineCoverPinHit.Current;
    }

    public static ProjectedVideoClip? HitTestVideoClip(TimelineProjection proj, double canvasX, double zoomFactor)
    {
        double ppu = GetPixelsPerUs(zoomFactor);
        for (int i = 0; i < proj.VideoClips.Count; i++)
        {
            var pc = proj.VideoClips[i];
            double l = TrackHorizontalPadding + Math.Max(0L, pc.TimelineStartUs) * ppu;
            double r = TrackHorizontalPadding + Math.Max(0L, pc.TimelineEndUs) * ppu;
            if (canvasX >= l - 2.0 && canvasX <= r + 2.0)
                return pc;
        }
        return null;
    }

    public static ProjectedAudioClip? HitTestAudioClip(TimelineProjection proj, double canvasX, double zoomFactor)
    {
        double ppu = GetPixelsPerUs(zoomFactor);
        for (int i = 0; i < proj.AudioClips.Count; i++)
        {
            var pa = proj.AudioClips[i];
            double l = TrackHorizontalPadding + Math.Max(0L, pa.TimelineStartUs) * ppu;
            double r = TrackHorizontalPadding + Math.Max(0L, pa.TimelineEndUs) * ppu;
            if (canvasX >= l - 2.0 && canvasX <= r + 2.0)
                return pa;
        }
        return null;
    }

    public static bool HitTestVideoClipEdge(
        TimelineProjection proj,
        double canvasX,
        double zoomFactor,
        out ProjectedVideoClip clip,
        out bool isStartEdge)
    {
        clip = default;
        isStartEdge = false;
        double ppu = GetPixelsPerUs(zoomFactor);
        double bestDist = EdgeHitThresholdPx + 0.01;
        bool found = false;

        for (int i = 0; i < proj.VideoClips.Count; i++)
        {
            var pc = proj.VideoClips[i];
            double l = TrackHorizontalPadding + Math.Max(0L, pc.TimelineStartUs) * ppu;
            double r = TrackHorizontalPadding + Math.Max(0L, pc.TimelineEndUs) * ppu;
            var (first, last) = GetVideoGroupBounds(proj, i);
            double groupL = TrackHorizontalPadding + Math.Max(0L, proj.VideoClips[first].TimelineStartUs) * ppu;
            double groupR = TrackHorizontalPadding + Math.Max(0L, proj.VideoClips[last].TimelineEndUs) * ppu;
            if (groupR - groupL < 14.0) continue;

            if (i == first && canvasX >= l - EdgeHitThresholdPx && canvasX <= l + EdgeHitThresholdPx)
            {
                bool onLeftSideOfSeam = i > 0 && canvasX < l;
                if (!onLeftSideOfSeam)
                {
                    double d = Math.Abs(canvasX - l);
                    if (d < bestDist) { bestDist = d; clip = pc; isStartEdge = true; found = true; }
                }
            }
            if (i == last && canvasX >= r - EdgeHitThresholdPx && canvasX <= r + EdgeHitThresholdPx)
            {
                bool onRightSideOfSeam = i < proj.VideoClips.Count - 1 && canvasX >= r;
                if (!onRightSideOfSeam)
                {
                    double d = Math.Abs(canvasX - r);
                    if (d < bestDist) { bestDist = d; clip = pc; isStartEdge = false; found = true; }
                }
            }
        }
        return found;
    }

    public static bool HitTestAudioClipEdge(
        TimelineProjection proj,
        double canvasX,
        double zoomFactor,
        out ProjectedAudioClip clip,
        out bool isStartEdge)
    {
        clip = default;
        isStartEdge = false;
        double ppu = GetPixelsPerUs(zoomFactor);
        double bestDist = EdgeHitThresholdPx + 0.01;
        bool found = false;

        for (int i = 0; i < proj.AudioClips.Count; i++)
        {
            var pa = proj.AudioClips[i];
            double l = TrackHorizontalPadding + Math.Max(0L, pa.TimelineStartUs) * ppu;
            double r = TrackHorizontalPadding + Math.Max(0L, pa.TimelineEndUs) * ppu;
            bool nearLeft = Math.Abs(canvasX - l) <= EdgeHitThresholdPx;
            bool nearRight = Math.Abs(canvasX - r) <= EdgeHitThresholdPx;
            if (pa.Clip.IsSilenceSpacer || (!nearLeft && !nearRight)) continue;

            bool showLeft = true;
            bool showRight = true;
            long widthUs = pa.DurationUs;
            if (pa.Clip.LinkedVideoClipId is Guid owner && proj.FindVideoClip(owner) is { } video)
            {
                var (first, last) = GetVideoGroupBounds(proj, video.Index);
                showLeft = pa.TimelineStartUs == proj.VideoClips[first].TimelineStartUs;
                showRight = pa.TimelineEndUs == proj.VideoClips[last].TimelineEndUs;
                widthUs = proj.VideoClips[last].TimelineEndUs - proj.VideoClips[first].TimelineStartUs;
            }
            if (widthUs * ppu < 14.0) continue;

            if (showLeft && nearLeft)
            {
                bool onLeftSideOfSeam = i > 0 && canvasX < l;
                if (!onLeftSideOfSeam)
                {
                    double d = Math.Abs(canvasX - l);
                    if (d < bestDist) { bestDist = d; clip = pa; isStartEdge = true; found = true; }
                }
            }
            if (showRight && nearRight)
            {
                bool onRightSideOfSeam = i < proj.AudioClips.Count - 1 && canvasX >= r;
                if (!onRightSideOfSeam)
                {
                    double d = Math.Abs(canvasX - r);
                    if (d < bestDist) { bestDist = d; clip = pa; isStartEdge = false; found = true; }
                }
            }
        }
        return found;
    }

    /// <summary>
    /// Unified clip-edge hit-test covering:
    ///   - Video lane [FilmstripTop..FilmstripBottom]
    ///   - Full unified linked card height [FilmstripTop..WaveformBottom] (including 5px bridge gap Y=78..83
    ///     and audio sub-lane Y=83..113) so the bottom portion of unified white handles is never a dead zone
    ///   - Unlinked audio lane [WaveformTop..WaveformBottom]
    /// </summary>
    public static bool HitTestClipEdge(
        TimelineProjection proj,
        Point pos,
        double zoomFactor,
        out bool isAudioEdge,
        out ProjectedVideoClip videoEdge,
        out ProjectedAudioClip audioEdge,
        out bool isStartEdge)
    {
        isAudioEdge = false;
        videoEdge = default;
        audioEdge = default;
        isStartEdge = false;

        if (pos.Y < FilmstripTop || pos.Y > WaveformBottom)
            return false;

        if (pos.Y <= FilmstripBottom)
        {
            if (HitTestVideoClipEdge(proj, pos.X, zoomFactor, out videoEdge, out isStartEdge))
                return true;
            return false;
        }

        // Below FilmstripBottom (5px bridge gap 78..83 AND audio lane 83..113):
        // First check unified linked clip handles spanning the full card height.
        if (HitTestVideoClipEdge(proj, pos.X, zoomFactor, out ProjectedVideoClip unifiedV, out bool unifiedStart) &&
            IsUnifiedLinkedVideoAt(proj, unifiedV.Index))
        {
            videoEdge = unifiedV;
            isStartEdge = unifiedStart;
            isAudioEdge = false;
            return true;
        }

        // Otherwise, only independent (unlinked) audio clips expose audio-only edge handles in the audio lane.
        if (pos.Y >= WaveformTop &&
            HitTestAudioClipEdge(proj, pos.X, zoomFactor, out ProjectedAudioClip independentA, out bool audioStart) &&
            !independentA.Clip.LinkedVideoClipId.HasValue)
        {
            audioEdge = independentA;
            isStartEdge = audioStart;
            isAudioEdge = true;
            return true;
        }

        return false;
    }

    public static bool HitTestAnyClipEdge(TimelineProjection proj, Point pos, double zoomFactor)
    {
        return HitTestClipEdge(proj, pos, zoomFactor, out _, out _, out _, out _);
    }

    public static int ComputeReorderInsertIndex(TimelineProjection proj, double canvasX, double zoomFactor)
    {
        double ppu = GetPixelsPerUs(zoomFactor);
        for (int i = 0; i < proj.VideoClips.Count;)
        {
            int last = GetVideoGroupBounds(proj, i).Last;
            double midX = TrackHorizontalPadding +
                (Math.Max(0L, proj.VideoClips[i].TimelineStartUs) + Math.Max(0L, proj.VideoClips[last].TimelineEndUs)) * 0.5 * ppu;
            if (canvasX < midX)
                return i;
            i = last + 1;
        }
        return proj.VideoClips.Count;
    }

    public static int ComputeAudioReorderInsertIndex(TimelineProjection proj, double canvasX, double zoomFactor)
    {
        double ppu = GetPixelsPerUs(zoomFactor);
        for (int i = 0; i < proj.AudioClips.Count; i++)
        {
            var pa = proj.AudioClips[i];
            double midX = TrackHorizontalPadding +
                (Math.Max(0L, pa.TimelineStartUs) + Math.Max(0L, pa.TimelineEndUs)) * 0.5 * ppu;
            if (canvasX < midX)
                return i;
        }
        return proj.AudioClips.Count;
    }
}
