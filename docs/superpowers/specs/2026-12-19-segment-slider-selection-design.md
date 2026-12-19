# Segment Slider Selection Design

Date: 2026-12-19
Status: Approved with user (both recommendations)

## Goal

Add drag-to-select controls for the selected segment's **start position** and
**cover position** on `SegmentPage`, modeled on the original project's start
and cover sliders, with multi-segment constraints.

## UX

Place a compact adjustment area in the right preview card, below the thumbnail
strip. It is visible only when a segment is selected (`HasSelectedSegment`).
It contains:

- A **start** slider labeled "Drag to set start" / "拖动选择开始位置" and a
  formatted current time value.
- A **cover** slider labeled "Drag to set cover" / "拖动选择封面位置" and a
  formatted current time value.

Both sliders are disabled while processing/probing or when their range cannot
be computed (invalid selected segment, or no room after the previous segment).

### Start slider

- Keeps the selected segment's duration constant and translates the whole
  segment: `Start`, `End` and `Cover` move together. The cover keeps its
  relative offset from the start and is clamped to `[newStart, newEnd)`.
- Range is `[previous segment's end (0 for the first segment), source duration
  - segment duration]`. Dragging therefore cannot move the segment before the
  previous segment's end or past the source video's end.
- The slider works in whole milliseconds (matching the text box display
  precision). If the range is empty, the slider is disabled.
- Existing Core validation rules are unchanged: manually typed overlap is
  still accepted by the core rules; the slider itself simply cannot drag into
  overlap.

### Cover slider

- Range is `[segment start, segment end)`, with the maximum whole millisecond
  strictly less than the segment end, matching the half-open validation rule.
- Moving the slider updates only `Cover`; the text box and cover preview
  refresh through the same VM change path as text edits.
- If the current cover is outside the slider range, the slider displays the
  clamped position; dragging sets a valid value.

Changing text boxes, clicking a thumbnail, adding/removing segments, selecting
another segment, or loading another video refreshes the slider positions and
enabled states. Slider changes update the same segment text boxes and trigger
the existing validation and cover preview refresh.

## Implementation

- `LivePhotoBox.Core/Media/Models/VideoSegmentSpec.cs`:
  - `VideoSegmentRules.TryGetStartRange(sourceDurationUs, previousEndUs, durationUs, out minStartUs, out maxStartUs)`
  - `VideoSegmentRules.TryGetCoverRange(startUs, endUs, out minCoverUs, out maxCoverUs)`
  - `VideoSegmentRules.ShiftStart(segment, newStartUs)`
- `LivePhotoBox/ViewModels/SegmentViewModel.cs`: slider state properties,
  `SetSelectedStartValueMs`, `SetSelectedCoverValueMs`, refresh notification
  guard (`_refreshingSliderState`) that ignores `ValueChanged` events caused
  by range coercion while VM-driven updates are applied.
- `LivePhotoBox/Views/SegmentPage.axaml(.cs)`: sliders bound one-way to VM
  values; `ValueChanged` handlers forward user changes to the VM and ignore
  source-driven updates.
- `LivePhotoBox/Assets/Strings/en-US.json` and `zh-Hans.json`: three new
  `SegmentPage_*` keys for the adjustment area.

## Non-Goals

- No full timeline playback, no draggable handles on the thumbnail strip, and
  no video scrubbing.
- No overlap validation change in Core, no CLI changes, no protocol changes.
