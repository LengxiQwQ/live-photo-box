using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Avalonia;
using Avalonia.Input;
using Avalonia.Threading;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using LivePhotoBox.ViewModels;

namespace LivePhotoBox.Controls.Editor.Timeline;

/// <summary>
/// Encapsulates all timeline canvas pointer gestures, hover state, magnetic snap,
/// 3-tier edge auto-scroll, multi-select FrameGrid reorder, and hover loupe emission.
/// </summary>
internal sealed class TimelinePointerController
{
    private enum AutoScrollTier
    {
        None = 0,
        Slow = 1,
        Medium = 2,
        Fast = 3
    }

    private readonly EditTimelineCanvas _owner;
    private IPointer? _capturedPointer;

    // 16ms 3-tier boundary auto-scroll
    private DispatcherTimer? _autoScrollTimer;
    private long _lastAutoScrollTimestamp;
    private bool _hasLastPointerViewportX;
    private double _lastPointerViewportX;

    // Drag state machine
    private TimelineDragKind _dragKind = TimelineDragKind.None;
    private Guid _dragClipId;
    private int _dragOrigClipIndex = -1;
    private double _dragStartCanvasX;
    private double _dragCurrentCanvasX;
    private double _dragGrabOffsetX;
    private double _dragStartViewportX;
    private double _dragStartScrollOffsetX;
    private double _dragStartPixelsPerUs;
    private long _dragTrimInitialPlayheadUs;
    private long _dragTrimInitialEdgeTimelineUs;
    private bool _reorderDraggingActive;
    private int _reorderTargetIndex = -1;
    private HashSet<int>? _draggedFrameSliceIndices;

    // Hover & snap state
    private double? _hoverCanvasX;
    private Guid? _hoveredVideoClipId;
    private Guid? _hoveredAudioClipId;
    private Guid? _hoveredEdgeClipId;
    private bool _hoveredEdgeIsStart;
    private bool _hoveredEdgeIsAudio;
    private double? _activeSnapGuideX;
    private int _hoveredFrameSliceIndex = -1;

    public TimelinePointerController(EditTimelineCanvas owner)
    {
        _owner = owner ?? throw new ArgumentNullException(nameof(owner));
    }

    public bool IsPointerDragging => _dragKind != TimelineDragKind.None;
    public TimelineDragKind DragKind => _dragKind;
    public Guid DragClipId => _dragClipId;
    public int DragOrigClipIndex => _dragOrigClipIndex;
    public double DragCurrentCanvasX => _dragCurrentCanvasX;
    public double DragGrabOffsetX => _dragGrabOffsetX;
    public bool ReorderDraggingActive => _reorderDraggingActive;
    public int ReorderTargetIndex => _reorderTargetIndex;
    public IReadOnlySet<int>? DraggedFrameSliceIndices => _draggedFrameSliceIndices;
    public double? HoverCanvasX => _hoverCanvasX;
    public Guid? HoveredVideoClipId => _hoveredVideoClipId;
    public Guid? HoveredAudioClipId => _hoveredAudioClipId;
    public Guid? HoveredEdgeClipId => _hoveredEdgeClipId;
    public bool HoveredEdgeIsStart => _hoveredEdgeIsStart;
    public bool HoveredEdgeIsAudio => _hoveredEdgeIsAudio;
    public double? ActiveSnapGuideX => _activeSnapGuideX;
    public int HoveredFrameSliceIndex => _hoveredFrameSliceIndex;

    public void OnPointerPressed(PointerPressedEventArgs e)
    {
        var vm = _owner.ViewModel;
        if (vm == null || !vm.HasEffectiveMotionVideo || vm.TimelineFrames.Count == 0)
            return;

        Point pos = e.GetPosition(_owner);
        var props = e.GetCurrentPoint(_owner).Properties;
        var proj = vm.CurrentTimelineProjection;

        if (props.IsMiddleButtonPressed)
        {
            _dragKind = TimelineDragKind.MiddlePan;
            _dragStartViewportX = GetViewportX(e);
            _dragStartScrollOffsetX = _owner.ViewportLeft;
            CapturePointerSafe(e.Pointer);
            _owner.Cursor = TimelinePalette.SizeAllCursor;
            e.Handled = true;
            return;
        }

        if (_owner.DisplayMode == TimelineDisplayMode.FrameProportional)
        {
            HandleFrameGridPointerPressed(e, vm, pos, props);
            return;
        }

        double zoom = _owner.ZoomFactor;

        // Right-click: select clicked clip for context menu WITHOUT unexpectedly moving playhead (FIX 9).
        // Also bridges the 5px video-audio gap Y=78..83 for unified linked clips (FIX 2).
        if (props.IsRightButtonPressed)
        {
            long clickUs = _owner.CanvasXToEffectiveUs(pos.X);
            if (pos.Y >= TimelineLayout.FilmstripTop && pos.Y <= TimelineLayout.FilmstripBottom)
            {
                var hitV = TimelineLayout.HitTestVideoClip(proj, pos.X, zoom);
                if (hitV.HasValue)
                {
                    if (!vm.IsVideoClipSelected(hitV.Value.Clip.ClipId))
                        vm.SelectVideoClip(hitV.Value.Clip.ClipId);
                    _owner.RaiseVideoClipContextMenuRequested(hitV.Value, clickUs, pos);
                }
            }
            else if (pos.Y > TimelineLayout.FilmstripBottom && pos.Y <= TimelineLayout.WaveformBottom)
            {
                bool inBridgeGap = pos.Y < TimelineLayout.WaveformTop;
                var hitA = TimelineLayout.HitTestAudioClip(proj, pos.X, zoom);
                if (hitA.HasValue && (!inBridgeGap || TimelineLayout.IsAudioAlignedWithLinkedVideo(proj, hitA.Value)))
                {
                    if (!vm.IsAudioClipSelected(hitA.Value.Clip.ClipId))
                        vm.SelectAudioClip(hitA.Value.Clip.ClipId);
                    _owner.RaiseAudioClipContextMenuRequested(hitA.Value, clickUs, pos);
                }
                else if (inBridgeGap)
                {
                    var hitUnifiedV = TimelineLayout.HitTestVideoClip(proj, pos.X, zoom);
                    if (hitUnifiedV.HasValue && TimelineLayout.IsUnifiedLinkedVideoAt(proj, hitUnifiedV.Value.Index))
                    {
                        if (!vm.IsVideoClipSelected(hitUnifiedV.Value.Clip.ClipId))
                            vm.SelectVideoClip(hitUnifiedV.Value.Clip.ClipId);
                        _owner.RaiseVideoClipContextMenuRequested(hitUnifiedV.Value, clickUs, pos);
                    }
                }
            }
            e.Handled = true;
            return;
        }

        if (!props.IsLeftButtonPressed)
            return;

        _owner.Focus();
        KeyModifiers mods = EditTimelineControl.ResolveRealtimeModifiers(e.KeyModifiers);
        bool bypassSnap = mods.HasFlag(KeyModifiers.Shift);
        bool ctrlMod = mods.HasFlag(KeyModifiers.Control);
        bool shiftMod = mods.HasFlag(KeyModifiers.Shift);

        // 1. Cover pin / Ruler / Playhead scrub (yielding to clip edge handles across full unified height).
        var pin = TimelineLayout.HitTestCoverPin(vm, proj, pos, _owner.DisplayMode, zoom);
        double playheadX = _owner.EffectiveUsToCanvasX(vm.PlayheadEffectiveUs);
        if (pin != TimelineCoverPinHit.None || pos.Y < TimelineLayout.FilmstripTop ||
            (Math.Abs(pos.X - playheadX) <= 6.0 && !TimelineLayout.HitTestAnyClipEdge(proj, pos, zoom)))
        {
            _owner.RaiseUserSeekStarted();
            vm.MarkPlayheadMovedByUser();
            _dragKind = TimelineDragKind.ScrubPlayhead;
            if (pin == TimelineCoverPinHit.Current)
                vm.GoToKeyPhoto();
            else if (pin == TimelineCoverPinHit.Original)
                vm.GoToOriginalPhoto();
            else
            {
                long snappedUs = ApplyMagneticSnap(_owner.CanvasXToEffectiveUs(pos.X), proj, vm, out double? snapX, bypassSnap);
                _activeSnapGuideX = snapX;
                vm.SeekEffectiveTimelineUs(snappedUs, emitPreview: true);
            }
            _lastPointerViewportX = GetViewportX(e);
            _hasLastPointerViewportX = true;
            CapturePointerSafe(e.Pointer);
            e.Handled = true;
            return;
        }

        // 2. Unified edge trim hit-test (FIX 1 + FIX 2: full unified height 26..113 for linked clips,
        //    plus unlinked audio edges in 83..113).
        if (TimelineLayout.HitTestClipEdge(
                proj, pos, zoom,
                out bool isAudioEdge, out ProjectedVideoClip edgeV, out ProjectedAudioClip edgeA, out bool isStartEdge))
        {
            if (!isAudioEdge)
            {
                _owner.RaiseUserSeekStarted();
                if (!vm.IsVideoClipSelected(edgeV.Clip.ClipId))
                    vm.SelectVideoClip(edgeV.Clip.ClipId);
                _dragKind = isStartEdge ? TimelineDragKind.TrimVideoStart : TimelineDragKind.TrimVideoEnd;
                _dragClipId = edgeV.Clip.ClipId;
                _dragStartCanvasX = pos.X;
                _dragStartPixelsPerUs = TimelineLayout.GetPixelsPerUs(zoom);
                _dragTrimInitialPlayheadUs = vm.PlayheadEffectiveUs;
                _dragTrimInitialEdgeTimelineUs = isStartEdge ? edgeV.TimelineStartUs : edgeV.TimelineEndUs;
                _lastPointerViewportX = GetViewportX(e);
                _hasLastPointerViewportX = true;
                vm.BeginClipEdgeTrim();
                CapturePointerSafe(e.Pointer);
                _owner.Cursor = TimelinePalette.GetDirectionalTrimCursor(isStartEdge, _owner.GetRenderScaling());
                e.Handled = true;
                return;
            }
            else if (!ctrlMod && !shiftMod)
            {
                _owner.RaiseUserSeekStarted();
                vm.SelectAudioClip(edgeA.Clip.ClipId);
                _dragKind = isStartEdge ? TimelineDragKind.TrimAudioStart : TimelineDragKind.TrimAudioEnd;
                _dragClipId = edgeA.Clip.ClipId;
                _dragStartCanvasX = pos.X;
                _dragStartPixelsPerUs = TimelineLayout.GetPixelsPerUs(zoom);
                _dragTrimInitialPlayheadUs = vm.PlayheadEffectiveUs;
                _dragTrimInitialEdgeTimelineUs = isStartEdge ? edgeA.TimelineStartUs : edgeA.TimelineEndUs;
                _lastPointerViewportX = GetViewportX(e);
                _hasLastPointerViewportX = true;
                vm.BeginClipEdgeTrim();
                CapturePointerSafe(e.Pointer);
                _owner.Cursor = TimelinePalette.GetDirectionalTrimCursor(isStartEdge, _owner.GetRenderScaling());
                e.Handled = true;
                return;
            }
        }

        // 3. Video lane body hit-test.
        if (pos.Y >= TimelineLayout.FilmstripTop && pos.Y <= TimelineLayout.FilmstripBottom)
        {
            var hitV = TimelineLayout.HitTestVideoClip(proj, pos.X, zoom);
            if (hitV.HasValue)
            {
                vm.SelectVideoClip(hitV.Value.Clip.ClipId, additive: ctrlMod, range: shiftMod);

                if (!ctrlMod && !shiftMod)
                {
                    _owner.RaiseUserSeekStarted();
                    vm.MarkPlayheadMovedByUser();
                    long snappedUs = ApplyMagneticSnap(_owner.CanvasXToEffectiveUs(pos.X), proj, vm, out double? snapX, bypassSnap);
                    _activeSnapGuideX = snapX;
                    vm.SeekEffectiveTimelineUs(snappedUs, emitPreview: true);

                    if (proj.VideoClips[0].Clip.LogicalClipId != proj.VideoClips[^1].Clip.LogicalClipId)
                    {
                        _dragKind = TimelineDragKind.ReorderVideoClip;
                        _dragClipId = hitV.Value.Clip.ClipId;
                        _dragOrigClipIndex = hitV.Value.Index;
                        _dragStartCanvasX = pos.X;
                        _dragCurrentCanvasX = pos.X;
                        _dragGrabOffsetX = pos.X - _owner.EffectiveUsToCanvasX(hitV.Value.TimelineStartUs);
                        _lastPointerViewportX = GetViewportX(e);
                        _hasLastPointerViewportX = true;
                        _reorderDraggingActive = false;
                        _reorderTargetIndex = hitV.Value.Index;
                        CapturePointerSafe(e.Pointer);
                    }
                    else
                    {
                        _dragKind = TimelineDragKind.ScrubPlayhead;
                        _lastPointerViewportX = GetViewportX(e);
                        _hasLastPointerViewportX = true;
                        CapturePointerSafe(e.Pointer);
                    }
                }
                e.Handled = true;
                return;
            }
        }

        // 4. Unified 5px bridge gap + Audio lane body hit-test.
        bool inUnifiedBridge = pos.Y > TimelineLayout.FilmstripBottom && pos.Y < TimelineLayout.WaveformTop &&
                               TimelineLayout.HitTestAudioClip(proj, pos.X, zoom) is { } bridgeA &&
                               TimelineLayout.IsAudioAlignedWithLinkedVideo(proj, bridgeA);
        if ((pos.Y >= TimelineLayout.WaveformTop && pos.Y <= TimelineLayout.WaveformBottom) || inUnifiedBridge)
        {
            var hitA = TimelineLayout.HitTestAudioClip(proj, pos.X, zoom);
            if (hitA.HasValue)
            {
                vm.SelectAudioClip(hitA.Value.Clip.ClipId, additive: ctrlMod, range: shiftMod);
                if (!ctrlMod && !shiftMod)
                {
                    _owner.RaiseUserSeekStarted();
                    vm.MarkPlayheadMovedByUser();
                    long snappedUs = ApplyMagneticSnap(_owner.CanvasXToEffectiveUs(pos.X), proj, vm, out double? snapX, bypassSnap);
                    _activeSnapGuideX = snapX;
                    _dragKind = TimelineDragKind.ScrubPlayhead;
                    if (!hitA.Value.Clip.LinkedVideoClipId.HasValue && !hitA.Value.Clip.IsSilenceSpacer)
                    {
                        _dragKind = TimelineDragKind.ReorderAudioClip;
                        _dragClipId = hitA.Value.Clip.ClipId;
                        _dragOrigClipIndex = _reorderTargetIndex = hitA.Value.Index;
                        _dragStartCanvasX = _dragCurrentCanvasX = pos.X;
                        _dragGrabOffsetX = pos.X - _owner.EffectiveUsToCanvasX(hitA.Value.TimelineStartUs);
                        _reorderDraggingActive = false;
                    }
                    _lastPointerViewportX = GetViewportX(e);
                    _hasLastPointerViewportX = true;
                    vm.SeekEffectiveTimelineUs(snappedUs, emitPreview: true);
                    CapturePointerSafe(e.Pointer);
                }
                e.Handled = true;
                return;
            }
        }

        vm.ClearClipSelection();
        e.Handled = true;
    }

    public void OnPointerMoved(PointerEventArgs e)
    {
        var vm = _owner.ViewModel;
        if (vm == null || !vm.HasEffectiveMotionVideo || vm.TimelineFrames.Count == 0)
            return;

        Point pos = e.GetPosition(_owner);
        _hoverCanvasX = pos.X;
        var proj = vm.CurrentTimelineProjection;

        if (_dragKind == TimelineDragKind.MiddlePan)
        {
            double deltaVp = GetViewportX(e) - _dragStartViewportX;
            _owner.RaiseScrollOffsetRequested(_dragStartScrollOffsetX - deltaVp);
            e.Handled = true;
            return;
        }

        bool bypassSnap = EditTimelineControl.ResolveRealtimeModifiers(e.KeyModifiers).HasFlag(KeyModifiers.Shift);

        if (_dragKind is TimelineDragKind.ScrubPlayhead
            or TimelineDragKind.TrimVideoStart or TimelineDragKind.TrimVideoEnd
            or TimelineDragKind.TrimAudioStart or TimelineDragKind.TrimAudioEnd
            or TimelineDragKind.ReorderVideoClip or TimelineDragKind.ReorderAudioClip or TimelineDragKind.ReorderFrame)
        {
            _lastPointerViewportX = GetViewportX(e);
            _hasLastPointerViewportX = true;
            UpdateAutoScrollTimerState();
            ApplyDragStepAtCanvasX(pos.X, vm, proj, bypassSnap);
            e.Handled = true;
            return;
        }

        if (_owner.DisplayMode == TimelineDisplayMode.FrameProportional)
            UpdateFrameGridHoverState(vm, proj, pos);
        else
            UpdateHoverState(vm, proj, pos);

        _owner.InvalidateVisual();
    }

    public void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (_dragKind == TimelineDragKind.None) return;

        StopAutoScrollTimer();
        _hasLastPointerViewportX = false;
        var kind = _dragKind;
        _dragKind = TimelineDragKind.None;
        _activeSnapGuideX = null;
        ReleaseCaptureSafe();
        _owner.Cursor = Cursor.Default;

        var vm = _owner.ViewModel;
        if (kind is TimelineDragKind.TrimVideoStart or TimelineDragKind.TrimVideoEnd
            or TimelineDragKind.TrimAudioStart or TimelineDragKind.TrimAudioEnd)
        {
            vm?.CommitClipEdgeTrim();
        }
        else if (kind == TimelineDragKind.ReorderFrame && _reorderDraggingActive && _reorderTargetIndex >= 0)
        {
            vm?.MoveFrameSlice(_dragOrigClipIndex, _reorderTargetIndex);
        }
        else if (kind == TimelineDragKind.ReorderFrame && !_reorderDraggingActive && vm?.HasMultiFrameSliceSelection == true)
        {
            vm.SelectFrameSlice(_dragOrigClipIndex, additive: false, range: false);
        }
        else if (kind == TimelineDragKind.ReorderAudioClip && _reorderDraggingActive && _reorderTargetIndex >= 0)
        {
            vm?.CommitReorderAudioClip(
                _dragClipId,
                _reorderTargetIndex > _dragOrigClipIndex ? _reorderTargetIndex - 1 : _reorderTargetIndex,
                _owner.CanvasXToEffectiveUs(_dragCurrentCanvasX - _dragGrabOffsetX));
        }
        else if (kind == TimelineDragKind.ReorderVideoClip && _reorderDraggingActive && _reorderTargetIndex >= 0)
        {
            int targetIdx = _reorderTargetIndex > _dragOrigClipIndex
                ? _reorderTargetIndex - 1
                : _reorderTargetIndex;
            vm?.CommitReorderVideoClip(_dragClipId, targetIdx);
        }

        _reorderDraggingActive = false;
        _reorderTargetIndex = -1;
        _draggedFrameSliceIndices = null;
        _owner.InvalidateVisual();
        e.Handled = true;
    }

    public void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        if (_dragKind != TimelineDragKind.None)
            CancelActiveDrag();
    }

    public void OnPointerExited(PointerEventArgs e)
    {
        if (_dragKind != TimelineDragKind.None) return;
        _hoverCanvasX = null;
        _hoveredVideoClipId = null;
        _hoveredAudioClipId = null;
        _hoveredEdgeClipId = null;
        _hoveredFrameSliceIndex = -1;
        _owner.Cursor = Cursor.Default;
        _owner.RaiseHoverReadoutChanged(null);
        _owner.RaiseHoverLoupeChanged(null);
        _owner.InvalidateVisual();
    }

    public void CancelActiveDrag()
    {
        StopAutoScrollTimer();
        _hasLastPointerViewportX = false;
        if (_dragKind is TimelineDragKind.TrimVideoStart or TimelineDragKind.TrimVideoEnd
            or TimelineDragKind.TrimAudioStart or TimelineDragKind.TrimAudioEnd)
        {
            _owner.ViewModel?.CancelClipEdgeTrim();
        }

        _dragKind = TimelineDragKind.None;
        _reorderDraggingActive = false;
        _reorderTargetIndex = -1;
        _draggedFrameSliceIndices = null;
        _activeSnapGuideX = null;
        ReleaseCaptureSafe();
        _owner.Cursor = Cursor.Default;
        _owner.InvalidateVisual();
    }

    public void StopAutoScrollTimer()
    {
        if (_autoScrollTimer != null)
        {
            _autoScrollTimer.Stop();
            _autoScrollTimer = null;
        }
    }

    private void HandleFrameGridPointerPressed(
        PointerPressedEventArgs e,
        EditViewModel vm,
        Point pos,
        PointerPointProperties props)
    {
        var slices = TimelineLayout.GetFrameGridSlices(vm);
        if (slices.Count == 0)
            return;

        if (props.IsRightButtonPressed)
        {
            if (TimelineLayout.HitTestFrameGridCard(pos, slices.Count, out int hitIdx))
            {
                if (!vm.SelectedFrameSliceIndices.Contains(hitIdx))
                    vm.SelectFrameSlice(hitIdx, additive: false, range: false);
                _owner.RaiseFrameGridContextMenuRequested(hitIdx, pos);
            }
            e.Handled = true;
            return;
        }

        if (!props.IsLeftButtonPressed)
            return;

        if (!vm.IsExportInProgress && TimelineLayout.GetAppendFrameButtonRect(slices.Count).Contains(pos))
        {
            vm.AppendImageFramesCommand.Execute(null);
            e.Handled = true;
            return;
        }

        _owner.Focus();
        if (!TimelineLayout.HitTestFrameGridCard(pos, slices.Count, out int sliceIdx))
        {
            vm.ClearFrameSliceSelection();
            e.Handled = true;
            return;
        }

        KeyModifiers mods = EditTimelineControl.ResolveRealtimeModifiers(e.KeyModifiers);
        bool ctrlMod = mods.HasFlag(KeyModifiers.Control);
        bool shiftMod = mods.HasFlag(KeyModifiers.Shift);

        _owner.RaiseUserSeekStarted();
        // Preserve multi-selection when pressing an already-selected frame so dragging moves the whole block (FIX 10).
        if (ctrlMod || shiftMod || !vm.HasMultiFrameSliceSelection || !vm.SelectedFrameSliceIndices.Contains(sliceIdx))
            vm.SelectFrameSlice(sliceIdx, additive: ctrlMod, range: shiftMod);

        if (!ctrlMod && !shiftMod && e.ClickCount == 2 && pos.Y >= TimelineLayout.FrameGridBottom - 16.0 && !vm.IsExportInProgress)
        {
            _owner.RaiseFrameDurationRequested();
            e.Handled = true;
            return;
        }

        if (!ctrlMod && !shiftMod && pos.Y <= TimelineLayout.FrameGridBottom && !vm.IsExportInProgress)
        {
            Rect cardRect = TimelineLayout.GetFrameGridCardRect(sliceIdx);
            _dragKind = TimelineDragKind.ReorderFrame;
            _dragOrigClipIndex = sliceIdx;
            _dragStartCanvasX = pos.X;
            _dragCurrentCanvasX = pos.X;
            _dragGrabOffsetX = Math.Clamp(pos.X - cardRect.X, 0.0, cardRect.Width);
            _lastPointerViewportX = GetViewportX(e);
            _hasLastPointerViewportX = true;
            _reorderDraggingActive = false;
            _reorderTargetIndex = -1;
            _draggedFrameSliceIndices = vm.SelectedFrameSliceIndices.Contains(sliceIdx) && vm.SelectedFrameSliceIndices.Count > 1
                ? new HashSet<int>(vm.SelectedFrameSliceIndices.Where(i => i >= 0 && i < slices.Count))
                : new HashSet<int> { sliceIdx };
            CapturePointerSafe(e.Pointer);
        }
        e.Handled = true;
    }

    private void UpdateFrameGridHoverState(EditViewModel vm, TimelineProjection proj, Point pos)
    {
        var slices = TimelineLayout.GetFrameGridSlices(vm);
        if (TimelineLayout.GetAppendFrameButtonRect(slices.Count).Contains(pos))
        {
            _hoveredFrameSliceIndex = -1;
            _owner.Cursor = TimelinePalette.HandCursor;
            _owner.RaiseHoverLoupeChanged(null);
            _owner.RaiseHoverReadoutChanged(ResourceService.GetString("EditTimeline_CanvasAppendImageFrames"));
            return;
        }

        if (!TimelineLayout.HitTestFrameGridCard(pos, slices.Count, out int sliceIdx))
        {
            _hoveredFrameSliceIndex = -1;
            _owner.Cursor = Cursor.Default;
            _owner.RaiseHoverReadoutChanged(null);
            _owner.RaiseHoverLoupeChanged(null);
            return;
        }

        _hoveredFrameSliceIndex = sliceIdx;
        _owner.Cursor = TimelinePalette.HandCursor;
        var sl = slices[sliceIdx];
        string timeStr = EditViewModel.FormatTabularSeconds(sl.TimelineStartUs / 1_000_000.0);
        _owner.RaiseHoverReadoutChanged(ResourceService.Format("EditTimeline_HoverFrameGridReadoutFmt", sliceIdx + 1, timeStr));

        var clip = proj.VideoClips[sl.ClipIndex].Clip;
        string? overridePath = clip.DisplayImagePath;
        if (sl.SourceFrameIndex < 0 && overridePath == null)
        {
            _owner.RaiseHoverLoupeChanged(null);
            return;
        }

        int previewSrcIdx = sl.SourceFrameIndex >= 0 ? sl.SourceFrameIndex : Math.Max(0, vm.PlayheadFrameIndex);
        string? badge = (vm.GetEffectiveCoverMapping()?.TimelineUs == sl.TimelineStartUs)
            ? ResourceService.GetString("EditTimeline_LoupeBadgeCover")
            : (!string.IsNullOrEmpty(overridePath) ? ResourceService.GetString("EditTimeline_LoupeBadgeReplaced") : null);

        string caption = $"#{sliceIdx + 1} · {timeStr}";
        _owner.RaiseHoverLoupeChanged(new TimelineHoverLoupeInfo(
            previewSrcIdx, pos.X - _owner.ViewportLeft, caption, badge, false, overridePath));
    }

    private void UpdateHoverState(EditViewModel vm, TimelineProjection proj, Point pos)
    {
        _hoveredVideoClipId = null;
        _hoveredAudioClipId = null;
        _hoveredEdgeClipId = null;

        double zoom = _owner.ZoomFactor;
        long hoverUs = _owner.CanvasXToEffectiveUs(pos.X);

        var pin = TimelineLayout.HitTestCoverPin(vm, proj, pos, _owner.DisplayMode, zoom);
        if (pin != TimelineCoverPinHit.None)
        {
            _owner.Cursor = TimelinePalette.HandCursor;
            string label = pin == TimelineCoverPinHit.Original
                ? ResourceService.GetString("EditTimeline_HoverPinOriginalCover")
                : vm.CoverFollowsFrame
                    ? ResourceService.GetString("EditTimeline_HoverPinCurrentCover")
                    : ResourceService.GetString("EditTimeline_HoverPinPhotoPosition");
            _owner.RaiseHoverReadoutChanged(label + ResourceService.GetString("EditTimeline_HoverPinHintSuffix"));
            _owner.RaiseHoverLoupeChanged(null);
            return;
        }

        // Unified clip edge hover (FIX 1 + FIX 2 + FIX 5: full unified height 26..113 + DPI-aware bracket cursor).
        if (TimelineLayout.HitTestClipEdge(
                proj, pos, zoom,
                out bool isAudioEdge, out ProjectedVideoClip edgeV, out ProjectedAudioClip edgeA, out bool isStartEdge))
        {
            if (!isAudioEdge)
            {
                _hoveredVideoClipId = edgeV.Clip.ClipId;
                _hoveredEdgeClipId = edgeV.Clip.ClipId;
                _hoveredEdgeIsStart = isStartEdge;
                _hoveredEdgeIsAudio = false;
                _owner.Cursor = TimelinePalette.GetDirectionalTrimCursor(isStartEdge, _owner.GetRenderScaling());
                _owner.RaiseHoverReadoutChanged(ResourceService.Format(
                    isStartEdge ? "EditTimeline_HoverTrimInClipFmt" : "EditTimeline_HoverTrimOutClipFmt",
                    edgeV.Index + 1));
                _owner.RaiseHoverLoupeChanged(null);
                return;
            }
            else
            {
                _hoveredAudioClipId = edgeA.Clip.ClipId;
                _hoveredEdgeClipId = edgeA.Clip.ClipId;
                _hoveredEdgeIsStart = isStartEdge;
                _hoveredEdgeIsAudio = true;
                _owner.Cursor = TimelinePalette.GetDirectionalTrimCursor(isStartEdge, _owner.GetRenderScaling());
                string timeStr = EditViewModel.FormatTabularSeconds(hoverUs / 1_000_000.0);
                _owner.RaiseHoverReadoutChanged(ResourceService.Format(
                    isStartEdge ? "EditTimeline_HoverTrimAudioInFmt" : "EditTimeline_HoverTrimAudioOutFmt",
                    timeStr));
                _owner.RaiseHoverLoupeChanged(null);
                return;
            }
        }

        if (pos.Y >= TimelineLayout.FilmstripTop && pos.Y <= TimelineLayout.FilmstripBottom)
        {
            var hitV = TimelineLayout.HitTestVideoClip(proj, pos.X, zoom);
            if (hitV.HasValue)
            {
                _hoveredVideoClipId = hitV.Value.Clip.ClipId;
                _owner.Cursor = TimelinePalette.HandCursor;

                string timeStr = EditViewModel.FormatTabularSeconds(hoverUs / 1_000_000.0);
                string caption = proj.VideoClips.Count > 1
                    ? ResourceService.Format("EditTimeline_HoverClipTimeFmt", hitV.Value.Index + 1, timeStr)
                    : timeStr;
                _owner.RaiseHoverReadoutChanged(caption);

                var mapped = proj.MapTimelineToSource(hoverUs, vm.GetCachedTimelineFrameStartUs(), vm.TotalDurationUs);
                if (mapped.HasValue && mapped.Value.SourceFrameIndex >= 0 && mapped.Value.SourceFrameIndex < vm.TimelineFrames.Count)
                {
                    string? badge = vm.GetEffectiveCoverMapping() is { } cover &&
                        proj.PictureAt(hoverUs, vm.GetCachedTimelineFrameStartUs(), vm.TotalDurationUs, vm.EffectiveTimelineFps)?.TimelineUs == cover.TimelineUs
                        ? ResourceService.GetString("EditTimeline_LoupeBadgeCover")
                        : null;
                    string? overridePath = mapped.Value.Clip.DisplayImagePath;
                    _owner.RaiseHoverLoupeChanged(new TimelineHoverLoupeInfo(
                        mapped.Value.SourceFrameIndex, pos.X - _owner.ViewportLeft, caption, badge, false, overridePath));
                }
                else
                {
                    _owner.RaiseHoverLoupeChanged(null);
                }
                return;
            }
        }
        else if ((pos.Y >= TimelineLayout.WaveformTop && pos.Y <= TimelineLayout.WaveformBottom) ||
                 (pos.Y > TimelineLayout.FilmstripBottom && pos.Y < TimelineLayout.WaveformTop &&
                  TimelineLayout.HitTestAudioClip(proj, pos.X, zoom) is { } hoverBridgeA &&
                  TimelineLayout.IsAudioAlignedWithLinkedVideo(proj, hoverBridgeA)))
        {
            var hitA = TimelineLayout.HitTestAudioClip(proj, pos.X, zoom);
            if (hitA.HasValue)
            {
                _hoveredAudioClipId = hitA.Value.Clip.ClipId;
                _owner.Cursor = TimelinePalette.HandCursor;
                double vidEndX = TimelineLayout.GetVisualVideoTrackEndX(proj, vm, zoom);
                string timeStr = EditViewModel.FormatTabularSeconds(hoverUs / 1_000_000.0);
                if (pos.X > vidEndX + 1.0)
                    _owner.RaiseHoverReadoutChanged(ResourceService.Format("EditTimeline_HoverAudioPastVideoFmt", timeStr));
                else
                    _owner.RaiseHoverReadoutChanged(ResourceService.Format("EditTimeline_HoverAudioTimeFmt", timeStr));
                _owner.RaiseHoverLoupeChanged(null);
                return;
            }
        }

        _owner.Cursor = pos.Y < TimelineLayout.FilmstripTop ? TimelinePalette.HandCursor : Cursor.Default;
        _owner.RaiseHoverReadoutChanged(EditViewModel.FormatTabularSeconds(hoverUs / 1_000_000.0));
        _owner.RaiseHoverLoupeChanged(null);
    }

    private void ApplyDragStepAtCanvasX(double canvasX, EditViewModel vm, TimelineProjection proj, bool bypassSnap)
    {
        double zoom = _owner.ZoomFactor;

        if (_dragKind == TimelineDragKind.ScrubPlayhead)
        {
            long snappedUs = ApplyMagneticSnap(_owner.CanvasXToEffectiveUs(canvasX), proj, vm, out double? snapX, bypassSnap);
            _activeSnapGuideX = snapX;
            vm.SeekEffectiveTimelineUs(snappedUs, emitPreview: true);
            _owner.RaiseHoverReadoutChanged(EditViewModel.FormatTabularSeconds(snappedUs / 1_000_000.0));
            _owner.RaiseHoverLoupeChanged(null);
            _owner.InvalidateVisual();
            return;
        }

        if (_dragKind is TimelineDragKind.TrimVideoStart or TimelineDragKind.TrimVideoEnd)
        {
            double ppu = _dragStartPixelsPerUs > 0.0 ? _dragStartPixelsPerUs : TimelineLayout.GetPixelsPerUs(zoom);
            long rawDeltaUs = ppu > 0.0 ? (long)Math.Round((canvasX - _dragStartCanvasX) / ppu) : 0L;
            long deltaUs = ApplyEdgeTrimMagneticSnap(
                rawDeltaUs, _dragTrimInitialEdgeTimelineUs, ppu, proj, vm,
                isAudioTrack: false, bypassSnap, out double? snapX);
            _activeSnapGuideX = snapX;
            vm.PreviewVideoClipEdgeTrim(_dragClipId, isStartEdge: _dragKind == TimelineDragKind.TrimVideoStart, deltaUs);
            long displayUs = vm.LiveEdgeTrimVisual?.PreviewEdgeTimelineUs ?? vm.PlayheadEffectiveUs;
            _owner.RaiseHoverReadoutChanged(EditViewModel.FormatTabularSeconds(Math.Max(0L, displayUs) / 1_000_000.0));
            _owner.RaiseHoverLoupeChanged(null);
            _owner.InvalidateVisual();
            return;
        }

        if (_dragKind is TimelineDragKind.TrimAudioStart or TimelineDragKind.TrimAudioEnd)
        {
            double ppu = _dragStartPixelsPerUs > 0.0 ? _dragStartPixelsPerUs : TimelineLayout.GetPixelsPerUs(zoom);
            long rawDeltaUs = ppu > 0.0 ? (long)Math.Round((canvasX - _dragStartCanvasX) / ppu) : 0L;
            long deltaUs = ApplyEdgeTrimMagneticSnap(
                rawDeltaUs, _dragTrimInitialEdgeTimelineUs, ppu, proj, vm,
                isAudioTrack: true, bypassSnap, out double? snapX);
            _activeSnapGuideX = snapX;
            vm.PreviewAudioClipEdgeTrim(_dragClipId, isStartEdge: _dragKind == TimelineDragKind.TrimAudioStart, deltaUs);
            long displayUs = vm.LiveEdgeTrimVisual?.PreviewEdgeTimelineUs ?? vm.PlayheadEffectiveUs;
            _owner.RaiseHoverReadoutChanged(EditViewModel.FormatTabularSeconds(Math.Max(0L, displayUs) / 1_000_000.0));
            _owner.RaiseHoverLoupeChanged(null);
            _owner.InvalidateVisual();
            return;
        }

        if (_dragKind is TimelineDragKind.ReorderVideoClip or TimelineDragKind.ReorderAudioClip or TimelineDragKind.ReorderFrame)
        {
            _dragCurrentCanvasX = canvasX;
            if (!_reorderDraggingActive && Math.Abs(canvasX - _dragStartCanvasX) >= TimelineLayout.ReorderDragThresholdPx)
            {
                _reorderDraggingActive = true;
                _owner.Cursor = TimelinePalette.HandCursor;
            }

            if (_reorderDraggingActive)
            {
                _reorderTargetIndex = _dragKind switch
                {
                    TimelineDragKind.ReorderFrame => TimelineLayout.GetFrameInsertionBoundary(canvasX, TimelineLayout.GetFrameGridSlices(vm).Count),
                    TimelineDragKind.ReorderAudioClip => TimelineLayout.ComputeAudioReorderInsertIndex(proj, canvasX, zoom),
                    _ => TimelineLayout.ComputeReorderInsertIndex(proj, canvasX, zoom)
                };
                _owner.RaiseHoverLoupeChanged(null);
                _owner.InvalidateVisual();
            }
        }
    }

    private void UpdateAutoScrollTimerState()
    {
        if (_dragKind == TimelineDragKind.None || _dragKind == TimelineDragKind.MiddlePan || !_hasLastPointerViewportX)
        {
            StopAutoScrollTimer();
            return;
        }

        double maxScroll = Math.Max(0.0, _owner.GetCanvasWidth() - _owner.ViewportWidth);
        if (maxScroll <= 1.0)
        {
            StopAutoScrollTimer();
            return;
        }

        var (tier, dir) = ComputeThreeTierAutoScroll(_lastPointerViewportX, _owner.ViewportWidth);
        if (tier == AutoScrollTier.None || dir == 0)
        {
            StopAutoScrollTimer();
            return;
        }

        if (_autoScrollTimer == null)
        {
            _lastAutoScrollTimestamp = Stopwatch.GetTimestamp();
            _autoScrollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            _autoScrollTimer.Tick += OnAutoScrollTick;
            _autoScrollTimer.Start();
        }
    }

    private void OnAutoScrollTick(object? sender, EventArgs e)
    {
        var vm = _owner.ViewModel;
        if (vm == null || _dragKind == TimelineDragKind.None || _dragKind == TimelineDragKind.MiddlePan || !_hasLastPointerViewportX)
        {
            StopAutoScrollTimer();
            return;
        }

        var (tier, dir) = ComputeThreeTierAutoScroll(_lastPointerViewportX, _owner.ViewportWidth);
        if (tier == AutoScrollTier.None || dir == 0)
        {
            StopAutoScrollTimer();
            return;
        }

        long now = Stopwatch.GetTimestamp();
        double dtSec = Math.Clamp((now - _lastAutoScrollTimestamp) / (double)Stopwatch.Frequency, 0.005, 0.05);
        _lastAutoScrollTimestamp = now;

        double speedPxPerSec = tier switch
        {
            AutoScrollTier.Slow => 180.0,
            AutoScrollTier.Medium => 420.0,
            AutoScrollTier.Fast => 820.0,
            _ => 0.0
        };

        double maxScroll = Math.Max(0.0, _owner.GetCanvasWidth() - _owner.ViewportWidth);
        double nextScroll = Math.Clamp(_owner.ViewportLeft + dir * speedPxPerSec * dtSec, 0.0, maxScroll);
        if (Math.Abs(nextScroll - _owner.ViewportLeft) > 0.1)
        {
            _owner.RaiseScrollOffsetRequested(nextScroll);
            double clampedVpX = Math.Clamp(_lastPointerViewportX, 0.0, _owner.ViewportWidth);
            bool bypassSnap = EditTimelineControl.ResolveRealtimeModifiers(KeyModifiers.None).HasFlag(KeyModifiers.Shift);
            ApplyDragStepAtCanvasX(nextScroll + clampedVpX, vm, vm.CurrentTimelineProjection, bypassSnap);
        }
    }

    private static (AutoScrollTier Tier, int Direction) ComputeThreeTierAutoScroll(double vpX, double vpW)
    {
        const double innerZone = 26.0;
        if (vpX < innerZone)
        {
            double beyond = innerZone - vpX;
            if (beyond > 72.0) return (AutoScrollTier.Fast, -1);
            if (beyond > 26.0) return (AutoScrollTier.Medium, -1);
            return (AutoScrollTier.Slow, -1);
        }
        if (vpX > vpW - innerZone)
        {
            double beyond = vpX - (vpW - innerZone);
            if (beyond > 72.0) return (AutoScrollTier.Fast, 1);
            if (beyond > 26.0) return (AutoScrollTier.Medium, 1);
            return (AutoScrollTier.Slow, 1);
        }
        return (AutoScrollTier.None, 0);
    }

    private long ApplyMagneticSnap(long rawUs, TimelineProjection proj, EditViewModel vm, out double? snapGuideX, bool bypassSnap = false)
    {
        snapGuideX = null;
        if (bypassSnap)
            return rawUs;

        double rawX = _owner.EffectiveUsToCanvasX(rawUs);
        double bestDist = TimelineLayout.SnapThresholdPx + 0.01;
        long bestUs = rawUs;
        double? bestX = null;

        var snaps = proj.CollectSnapPointsUs();
        for (int i = 0; i < snaps.Count; i++)
        {
            double sx = _owner.EffectiveUsToCanvasX(snaps[i]);
            double d = Math.Abs(rawX - sx);
            if (d < bestDist)
            {
                bestDist = d;
                bestUs = snaps[i];
                bestX = sx;
            }
        }

        var cov = vm.GetEffectiveCoverMapping();
        if (cov.HasValue)
        {
            double cx = _owner.EffectiveUsToCanvasX(cov.Value.TimelineUs);
            double d = Math.Abs(rawX - cx);
            if (d < bestDist)
            {
                bestDist = d;
                bestUs = cov.Value.TimelineUs;
                bestX = cx;
            }
        }

        if (vm.IsOriginalCoverAvailable && vm.OriginalCoverFrameIndex >= 0)
        {
            var origCov = proj.MapSourceFrameToTimeline(vm.OriginalCoverFrameIndex, vm.GetCachedTimelineFrameStartUs(), vm.TotalDurationUs);
            if (origCov.HasValue)
            {
                double ox = _owner.EffectiveUsToCanvasX(origCov.Value.TimelineUs);
                double d = Math.Abs(rawX - ox);
                if (d < bestDist)
                {
                    bestDist = d;
                    bestUs = origCov.Value.TimelineUs;
                    bestX = ox;
                }
            }
        }

        snapGuideX = bestX;
        return bestUs;
    }

    private long ApplyEdgeTrimMagneticSnap(
        long rawDeltaUs,
        long initialEdgeTimelineUs,
        double ppu,
        TimelineProjection proj,
        EditViewModel vm,
        bool isAudioTrack,
        bool bypassSnap,
        out double? snapGuideX)
    {
        snapGuideX = null;
        if (bypassSnap || ppu <= 0.0)
            return rawDeltaUs;

        long candidateTimelineUs = initialEdgeTimelineUs + rawDeltaUs;
        double candidateX = TimelineLayout.TrackHorizontalPadding + candidateTimelineUs * ppu;
        double bestDist = TimelineLayout.SnapThresholdPx + 0.01;
        long bestAnchorUs = candidateTimelineUs;
        double? bestX = null;

        void TryAnchor(long anchorUs)
        {
            double ax = TimelineLayout.TrackHorizontalPadding + anchorUs * ppu;
            double d = Math.Abs(candidateX - ax);
            if (d < bestDist)
            {
                bestDist = d;
                bestAnchorUs = anchorUs;
                bestX = ax;
            }
        }

        TryAnchor(_dragTrimInitialPlayheadUs);

        var cov = vm.GetEffectiveCoverMapping();
        if (cov.HasValue)
            TryAnchor(cov.Value.TimelineUs);

        if (vm.IsOriginalCoverAvailable && vm.OriginalCoverFrameIndex >= 0)
        {
            var origCov = proj.MapSourceFrameToTimeline(vm.OriginalCoverFrameIndex, vm.GetCachedTimelineFrameStartUs(), vm.TotalDurationUs);
            if (origCov.HasValue)
                TryAnchor(origCov.Value.TimelineUs);
        }

        if (!isAudioTrack)
        {
            for (int i = 0; i < proj.AudioClips.Count; i++)
            {
                var pa = proj.AudioClips[i];
                if (pa.Clip.LinkedVideoClipId == _dragClipId)
                    continue;
                TryAnchor(pa.TimelineStartUs);
                TryAnchor(pa.TimelineEndUs);
            }
        }
        else
        {
            for (int i = 0; i < proj.VideoClips.Count; i++)
            {
                var pv = proj.VideoClips[i];
                TryAnchor(pv.TimelineStartUs);
                TryAnchor(pv.TimelineEndUs);
            }
        }

        if (bestX.HasValue)
        {
            snapGuideX = bestX;
            return bestAnchorUs - initialEdgeTimelineUs;
        }
        return rawDeltaUs;
    }

    private double GetViewportX(PointerEventArgs e)
    {
        if (_owner.ViewportReference != null)
            return e.GetPosition(_owner.ViewportReference).X;
        return e.GetPosition(_owner).X - _owner.ViewportLeft;
    }

    private void CapturePointerSafe(IPointer pointer)
    {
        try
        {
            _capturedPointer = pointer;
            pointer.Capture(_owner);
        }
        catch
        {
        }
    }

    private void ReleaseCaptureSafe()
    {
        if (_capturedPointer != null)
        {
            try { _capturedPointer.Capture(null); }
            catch { }
            _capturedPointer = null;
        }
    }
}
