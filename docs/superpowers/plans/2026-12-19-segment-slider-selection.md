# Segment Slider Selection Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Let users drag sliders for the selected segment's start and cover positions with previous-segment/duration constraints.

**Architecture:** Pure range/shift calculations live in `VideoSegmentRules` and are covered by Core unit tests. `SegmentViewModel` exposes slider ranges/values and applies slider changes through the existing segment text/validation/preview path. `SegmentPage` adds two sliders in the right preview card and localizes their labels.

**Tech Stack:** .NET 10, Avalonia 12, CommunityToolkit.Mvvm, xUnit.

**Spec:** `docs/superpowers/specs/2026-12-19-segment-slider-selection-design.md`

## Global Constraints

- Start slider keeps segment duration constant and translates Start/End/Cover; cover keeps relative offset and clamps into `[newStart, newEnd)`.
- Start range is `[previous segment end or 0, sourceDurationUs - durationUs]`.
- Cover range is `[start, end)` with whole-millisecond maximum strictly below end.
- Do not change Core validation rules, CLI, or protocol code.
- Keep en-US/zh-Hans JSON encoding UTF-8 and do not reformat existing keys.
- All text boxes and slider changes go through the existing validation/preview paths.

## Review Focus

- Previous segment end invalid or slide range empty: slider is disabled and does not corrupt texts.
- Overlapping typed segment or out-of-range cover: slider displays clamped value without mutating texts until the user actually drags.
- Slider source-driven value updates must not feed back into VM mutations; only user value changes apply.
- Segment duration is preserved when shifting start even near source end.
- Cover cannot be set to the segment end via slider.
- Process/probe/closing states disable sliders.

---

### Task 1: Core range and shift helpers

**Files:**
- Modify: `LivePhotoBox.Core/Media/Models/VideoSegmentSpec.cs`
- Test: `tests/LivePhotoBox.Core.Tests/Segments/VideoSegmentSliderRulesTests.cs`

**Interfaces:**
- Produces:
  - `bool VideoSegmentRules.TryGetStartRange(long sourceDurationUs, long previousSegmentEndUs, long segmentDurationUs, out long minStartUs, out long maxStartUs)`
  - `bool VideoSegmentRules.TryGetCoverRange(long startUs, long endUs, out long minCoverUs, out long maxCoverUs)`
  - `VideoSegmentSpec VideoSegmentRules.ShiftStart(VideoSegmentSpec segment, long newStartUs)`

- [x] Write failing tests for start range, cover range, and shift behavior.
- [x] Run targeted tests and observe failure due to missing helpers.
- [x] Implement the three helpers in `VideoSegmentRules`.
- [x] Re-run targeted tests and confirm pass.
- [x] Commit Task 1.

### Task 2: Segment page sliders and localization

**Files:**
- Modify: `LivePhotoBox/ViewModels/SegmentViewModel.cs`
- Modify: `LivePhotoBox/Views/SegmentPage.axaml`
- Modify: `LivePhotoBox/Views/SegmentPage.axaml.cs`
- Modify: `LivePhotoBox/Assets/Strings/en-US.json`
- Modify: `LivePhotoBox/Assets/Strings/zh-Hans.json`

**Interfaces:**
- Consumes: Task 1 helpers.
- Produces VM properties `HasSelectedSegment`, `CanAdjustSelectedStart`, `CanAdjustSelectedCover`, `SelectedStartMinimumMs`, `SelectedStartMaximumMs`, `SelectedStartValueMs`, `SelectedCoverMinimumMs`, `SelectedCoverMaximumMs`, `SelectedCoverValueMs`, `SelectedStartDisplay`, `SelectedCoverDisplay`; methods `SetSelectedStartValueMs(double)`, `SetSelectedCoverValueMs(double)`.

- [x] Add VM slider state/commands and notifications (with source-refresh guard so range coercion cannot feed back into edits).
- [x] Add sliders and labels to the preview card below thumbnails.
- [x] Add `ValueChanged` handlers in code-behind.
- [x] Add the three localization keys to both JSON files.
- [x] Build full solution; run `VideoSegment` tests.
- [x] Commit Task 2.
