# Video Segment to Apple Live Photo — Design Spec

Date: 2026-12-17
Status: Confirmed with user (GUI first; originally Apple-only)

> **Superseded in part (2026-12-20):** The page now supports selectable target
> protocols and output formats, output settings follow the segment definitions,
> and the sidebar entry is last after Repair. See
> `2026-12-20-segment-output-settings-design.md`. Segment validation, time
> formatting, sliders, thumbnails, overwrite protection, and failure/cancel
> semantics below remain in effect.

## Goal

Add a feature that takes **one long video** and generates **multiple independent Apple Live Photos** (one JPG + MOV pair per selected segment) from user-chosen segments of that video. Each segment becomes its own Live Photo; segments are never concatenated into one Live Photo.

The output protocol must be identical to the project's existing Apple Live Photo output: reuse the existing native target writer, protocol validation, atomic publication, and overwrite protection. Do **not** copy Apple protocol implementation ideas from `yangzhen-23/video-to-live-photo` (Apache-2.0); only its UX ideas (segment list, shared intermediate assets, per-target packaging, temp-dir atomic publication) are borrowed.

## Scope

In scope:
- Core service for multi-segment generation.
- New standalone GUI page with sidebar navigation.
- English and Simplified Chinese UI strings.
- Core unit/integration tests.

Out of scope (this iteration):
- CLI support.
- Other target protocols/devices (vivo, Google, OPPO, Samsung, Huawei). Apple only.
- Full timeline playback, draggable timeline trim/range handles, or video scrubbing (the selected-segment start and cover sliders described under UX are in scope).
- Stitching segments into one Live Photo.

## UX

New sidebar entry: **Video to Live Photo** / **视频转实况照片** (`Nav_Segment.Content`), tag `Segment`, page `SegmentPage`.

Page content:
- Source video picker (text box + Browse). On selection the video is probed; show duration / resolution / fps.
- Output folder picker (text box + Browse). If empty when a source is loaded, default to `<source folder>\LivePhotoSegments`.
- Segment list:
  - "Add segment" creates a default 3-second segment (clamped to the video duration); a 1-second minimum is required. If the video is shorter than 1 second, no segment can be added.
  - Each row edits Start / End / Cover times as text, shows a localized validation error when invalid, and a per-segment status (Pending / Processing / Done / Failed).
  - Overlap between segments is allowed when entered as text (Core validation is unchanged).
  - Segments can be removed.
- Cover preview: selecting a segment shows the frame at its Cover time. Editing a valid Cover time refreshes the preview.
- Thumbnail strip: up to 12 evenly spaced frames within the currently selected segment's half-open `[StartUs, EndUs)` range (reloaded when selection or the selected segment's Start/End changes; stale frames are cleared immediately). Clicking a thumbnail sets the selected segment's Cover time to that frame timestamp.
- Selected-segment adjustment sliders (in the preview card, below the thumbnail strip, visible when a segment is selected):
  - Start slider: keeps the selected segment's duration constant and translates Start/End/Cover together; Cover keeps its relative offset from Start and is clamped into `[StartUs, EndUs)`. Its range is `[previous segment's end (0 for the first segment), source duration - segment duration]` at whole-millisecond precision. Dragging therefore cannot move the segment before the previous segment's end or past the source video's end, and cannot create overlap with the previous segment.
  - Cover slider: sets only Cover within `[StartUs, EndUs)` at whole-millisecond precision (maximum strictly below End), updating the text box and cover preview.
  - Both sliders stay synchronized with text edits, thumbnail clicks, selection changes, and video loads. They are disabled while processing/probing or when a valid range is unavailable.
- Action button: "Generate Live Photos" / "生成实况照片"; while running it becomes Stop / 停止.
- Footer: status text, progress bar, `done/total` text.
- "Open output folder" action once output directory exists.
- Cancel keeps completed segments; failure of any segment stops immediately and keeps completed segments. Both outcomes are reported with failed segment number/message where applicable.

Time input:
- Accept `SS[.fff]`, `MM:SS[.fff]`, `HH:MM:SS[.fff]`, or plain seconds (e.g. `12.5`), invariant decimal point; display as `MM:SS.fff`, or `HH:MM:SS.fff` when at least one hour.
- Seconds component must be `< 60` when minutes/hours are present; minutes `< 60` when hours are present; negative values and garbage are invalid.

## Core model and validation

`VideoSegmentSpec(StartUs, EndUs, CoverUs)` (microseconds, source-absolute).

Rules:
- At least one segment.
- `StartUs >= 0`, `EndUs > StartUs`.
- `1000000 <= EndUs - StartUs <= 5000000` (1–5 seconds inclusive).
- `EndUs <= sourceDurationUs`.
- `CoverUs` in `[StartUs, EndUs)` (half-open, because Apple's still-image-time must fall inside a video sample interval).
- All segments are validated before processing starts; invalid request throws `ArgumentException`.

Default segment: duration = min(3 s, remaining source duration), start clamped into valid range, cover = midpoint.

Slider range helpers (GUI-only constraints; they do not tighten `Validate`):
- `TryGetStartRange`: `[max(0, previous end), source duration - segment duration]` when non-empty and segment duration is in `[1 s, 5 s]`.
- `TryGetCoverRange`: `[start, end - 1]` microseconds.
- `ShiftStart`: translates Start/End together and moves Cover by its clamped relative offset.
- `SelectSampleFrameIndices` (thumbnail sampling): picks up to 12 evenly spaced probed frame indices whose PTS lies in the selected segment's half-open `[StartUs, EndUs)` range; invalid/empty ranges yield no indices.

## Output layout and naming

For each segment index (0-based, formatted as 2+ digits `01`, `02`, ...):
- Folder: `<outputRoot>\<sourceBase>_片段<NN>\`
- Files inside: `<folderName>.jpg` and `<folderName>.MOV` (Windows paths are case-insensitive; writer emits `.MOV`).
- If the folder already exists (directory or file), append `_2`, `_3`, ... until free (fallback GUID suffix).
- Never overwrite existing outputs or modify the source video.

## Processing pipeline (per segment, sequential)

Reuse existing Core/native components only:
1. Probe source video with `NativeMediaService.TryProbeVideoAsync` to obtain source duration.
2. Create a per-segment `MediaWorkspace`.
3. Trim: `NativeMediaService.TryEditVideoAsync` from source into workspace `.mov` with `TrimStartUs = StartUs`, `TrimEndUs = EndUs`, `TargetContainer = VideoContainer.Mov`, `TargetCodec = VideoCodec.Unknown`, `PreferHardware = HardwareService.ShouldPreferHardwareAcceleration()`.
4. Cover JPEG: `NativeMediaService.TryExtractVideoFrameAsync` from the **source** video at source-absolute `CoverUs`, target `ImageContainer.Jpeg`, default/max dimension 0 (full resolution), quality 95.
5. Key photo timestamp: extracted frame's actual `SelectedPtsUs - StartUs`, clamped to `[0, max(0, segmentDurationUs - 1)]`.
6. Merge/package: `LivePhotoMergeRunnerService.ProcessSinglePairWithOutcomeAsync` with:
   - `OutputProfile = OutputProfile.Create(TargetProtocol.AppleLivePhoto, OutputMediaFormat.JpegMov)`
   - `StructuredOptions = new StructuredMergeOptions { PreservationPolicy = PreservationPolicy.BestEffort }` (Strict rejects non-all-intra prepared input; BestEffort invokes neutral preparation to get all-intra MOV, matching `EditSavePipeline`)
   - `OutputFilePath = <segment folder>\<folderName>.jpg`, `OutputDirectory = <segment folder>`, `OverwriteExisting = false`, `KeyPhotoTimestampUs = relative cover`
   - baseName = folder name.
7. On success, capture committed image/video paths from `outcome.CommittedOutputs` (roles `TargetLivePhoto`/`PrimaryImage` and `MotionVideo`, falling back to expected paths), verify both files exist, report progress, move to next segment.

Failure/cancellation:
- A failed attempt during a segment stops the run immediately, returning `IsSuccess = false`, the failed segment index, error message, and all previously completed segments. The failed segment must not leave a partially published folder.
- Cancellation throws `OperationCanceledException`; already-published segments remain on disk. Progress reports committed segments so callers can still present them.
- Token/source-change/all-intra preparation behavior is delegated to existing native/pipeline code.

## Reference basis

`TargetProtocol.AppleLivePhoto` (native target id 7), `OutputMediaFormat.JpegMov`: MEBX metadata, all-intra H.264/HEVC movie, content identifier UUID and still-image-time track are produced by the existing native writer/validator. No new protocol writing logic is added.
