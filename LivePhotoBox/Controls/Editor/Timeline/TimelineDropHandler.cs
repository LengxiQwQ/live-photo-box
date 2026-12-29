using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using LivePhotoBox.ViewModels;

namespace LivePhotoBox.Controls.Editor.Timeline;

/// <summary>
/// Handles DragEnter / DragOver / DragLeave / Drop on <see cref="EditTimelineCanvas"/>.
/// Always consumes events over the timeline canvas (preventing MainWindow hijack/document wipe),
/// displays localized status feedback, drives visual insertion indicators in both modes,
/// and observes async drop operations safely.
/// </summary>
internal sealed class TimelineDropHandler
{
    private readonly EditTimelineCanvas _owner;
    private object? _cachedTransfer;
    private string[] _cachedPaths = [];

    private int _imageDropBoundary = -1;
    private int _dragDropHoverSliceIndex = -1;
    private double? _continuousDropCanvasX;

    public TimelineDropHandler(EditTimelineCanvas owner)
    {
        _owner = owner ?? throw new ArgumentNullException(nameof(owner));
    }

    public int ImageDropBoundary => _imageDropBoundary;
    public int DragDropHoverSliceIndex => _dragDropHoverSliceIndex;
    public double? ContinuousDropCanvasX => _continuousDropCanvasX;

    public void OnDragOver(DragEventArgs e)
    {
        // FIX 11: Always mark Handled over the timeline canvas so invalid/wrong-mode drags never
        // bubble up to MainWindow and unexpectedly replace the active document.
        e.Handled = true;
        HandleDragOrDrop(e, commit: false);
    }

    public void OnDragLeave(DragEventArgs e)
    {
        ClearPreview();
    }

    public void OnDrop(DragEventArgs e)
    {
        e.Handled = true;
        HandleDragOrDrop(e, commit: true);
    }

    public void ClearPreview()
    {
        _cachedTransfer = null;
        _cachedPaths = [];
        bool changed = _dragDropHoverSliceIndex != -1 || _imageDropBoundary != -1 || _continuousDropCanvasX.HasValue;
        _dragDropHoverSliceIndex = -1;
        _imageDropBoundary = -1;
        _continuousDropCanvasX = null;
        _owner.RaiseHoverReadoutChanged(null);
        if (changed)
            _owner.InvalidateVisual();
    }

    private void HandleDragOrDrop(DragEventArgs e, bool commit)
    {
        var vm = _owner.ViewModel;
        if (vm == null || !vm.HasEffectiveMotionVideo)
        {
            RejectDrop(e, commit, "EditPage_DropZone_Unsupported");
            return;
        }

        if (vm.IsExportInProgress || vm.IsOpeningMedia)
        {
            RejectDrop(e, commit, "EditPage_DropZone_Busy");
            return;
        }

        string[] paths = GetDroppedPaths(e);
        if (paths.Length == 0)
        {
            RejectDrop(e, commit, "EditPage_DropZone_Unsupported");
            return;
        }

        bool isSingleVideo = paths.Length == 1 && EditViewModel.IsSupportedVideoExtension(Path.GetExtension(paths[0]));
        bool allImages = paths.All(path => EditViewModel.IsSupportedImageExtension(Path.GetExtension(path)));
        if (!isSingleVideo && !allImages)
        {
            RejectDrop(e, commit, "EditPage_DropZone_Unsupported");
            return;
        }

        Point pos = e.GetPosition(_owner);

        if (_owner.DisplayMode == TimelineDisplayMode.FrameProportional)
        {
            var slices = TimelineLayout.GetFrameGridSlices(vm);
            if (slices.Count == 0)
            {
                RejectDrop(e, commit, "EditPage_DropZone_Unsupported");
                return;
            }

            if (isSingleVideo)
            {
                // FIX 8: Set FrameProportional boundary indicator for video drops too.
                int boundary = TimelineLayout.GetFrameInsertionBoundary(pos.X, slices.Count);
                long insertUs = boundary == slices.Count ? slices[^1].TimelineEndUs : slices[boundary].TimelineStartUs;

                e.DragEffects = DragDropEffects.Copy;
                if (commit)
                {
                    ClearPreview();
                    ObserveDropAsync(vm.InsertVideoAtAsync(paths[0], insertUs), nameof(vm.InsertVideoAtAsync));
                }
                else
                {
                    UpdateVisualIndicators(replacementSlice: -1, frameBoundary: boundary, continuousX: null);
                    _owner.RaiseHoverReadoutChanged(ResourceService.Format("EditTimeline_DropInsertVideoAtFmt", insertUs / 1e6));
                }
                return;
            }

            // Images in FrameGrid mode: center of card replaces that single frame, edge inserts at boundary.
            int replacement = paths.Length == 1 ? TimelineLayout.GetImageDropFrame(pos, slices.Count) : -1;
            int imgBoundary = replacement < 0 ? TimelineLayout.GetFrameInsertionBoundary(pos.X, slices.Count) : -1;

            e.DragEffects = DragDropEffects.Copy;
            if (commit)
            {
                ClearPreview();
                if (replacement >= 0)
                    ObserveDropAsync(vm.ReplaceFrameSliceWithImageAsync(replacement, paths[0]), nameof(vm.ReplaceFrameSliceWithImageAsync));
                else
                    vm.InsertImagesAtFrameBoundary(paths, imgBoundary);
            }
            else
            {
                UpdateVisualIndicators(replacementSlice: replacement, frameBoundary: imgBoundary, continuousX: null);
                string readout = replacement >= 0
                    ? ResourceService.Format("EditTimeline_DropReplaceFrameFmt", replacement + 1)
                    : paths.Length == 1
                        ? ResourceService.GetString("EditTimeline_DropInsertOneFrame")
                        : ResourceService.Format("EditTimeline_DropInsertFramesOrderFmt", paths.Length);
                _owner.RaiseHoverReadoutChanged(readout);
            }
            return;
        }

        // Continuous (FitToWidth) mode: insert video or images at cursor effective time.
        long timeUs = Math.Clamp(_owner.CanvasXToEffectiveUs(pos.X), 0L, vm.EffectiveTimelineDurationUs);
        double dropCanvasX = _owner.EffectiveUsToCanvasX(timeUs);

        e.DragEffects = DragDropEffects.Copy;
        if (commit)
        {
            ClearPreview();
            if (isSingleVideo)
                ObserveDropAsync(vm.InsertVideoAtAsync(paths[0], timeUs), nameof(vm.InsertVideoAtAsync));
            else
                vm.InsertImagesAtTime(paths, timeUs);
        }
        else
        {
            UpdateVisualIndicators(replacementSlice: -1, frameBoundary: -1, continuousX: dropCanvasX);
            string readout = isSingleVideo
                ? ResourceService.Format("EditTimeline_DropInsertVideoAtFmt", timeUs / 1e6)
                : ResourceService.Format("EditTimeline_DropInsertImagesAtFmt", timeUs / 1e6);
            _owner.RaiseHoverReadoutChanged(readout);
        }
    }

    private void RejectDrop(DragEventArgs e, bool commit, string reasonResourceKey)
    {
        e.DragEffects = DragDropEffects.None;
        if (commit)
        {
            ClearPreview();
            return;
        }

        UpdateVisualIndicators(replacementSlice: -1, frameBoundary: -1, continuousX: null);
        _owner.RaiseHoverReadoutChanged(ResourceService.GetString(reasonResourceKey));
    }

    private void UpdateVisualIndicators(int replacementSlice, int frameBoundary, double? continuousX)
    {
        bool changed = _dragDropHoverSliceIndex != replacementSlice ||
                       _imageDropBoundary != frameBoundary ||
                       _continuousDropCanvasX != continuousX;
        _dragDropHoverSliceIndex = replacementSlice;
        _imageDropBoundary = frameBoundary;
        _continuousDropCanvasX = continuousX;
        if (changed)
            _owner.InvalidateVisual();
    }

    private string[] GetDroppedPaths(DragEventArgs e)
    {
        if (ReferenceEquals(_cachedTransfer, e.DataTransfer))
            return _cachedPaths;

        _cachedTransfer = e.DataTransfer;
        _cachedPaths = e.DataTransfer.TryGetFiles()?
            .Select(item => item.TryGetLocalPath())
            .OfType<string>()
            .ToArray() ?? [];
        return _cachedPaths;
    }

    private static async void ObserveDropAsync(Task task, string operationName)
    {
        try
        {
            await task;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            LogService.Warn($"Timeline drop {operationName} failed: {ex.Message}", source: LogSource.UI);
        }
    }
}
