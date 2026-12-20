# Segment Output Settings Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [x]`) syntax for tracking.

**Goal:** Add protocol + output-format selection to the Video to Live Photo page, move output settings after segment definitions, and move the sidebar entry to the end.

**Architecture:** Core `VideoSegmentLivePhotoRequest` carries a typed `OutputProfile`; naming derives extensions/single-vs-dual outputs from it, and the existing merge runner writes the selected target. `SegmentViewModel` owns protocol/format option lists backed by `ProtocolFormatMatrix` and localized strings. `SegmentPage.axaml` reorganizes the left column; `MainWindow.axaml` reorders navigation.

**Tech Stack:** .NET 10, Avalonia 12, CommunityToolkit.Mvvm, xUnit.

**Spec:** `docs/superpowers/specs/2026-12-20-segment-output-settings-design.md`

## Global Constraints

- Do not change segment validation, time formatting, slider rules, thumbnail sampling, CLI, or protocol writers.
- Preserve existing JSON formatting/duplicate-key layout; add only new keys/values in both `en-US.json` and `zh-Hans.json`.
- Apple Live Photo is always available and selected by default with JPG+MOV.
- Selected protocol/format must drive real generation; single-file embedded targets must not require a companion video.
- Do not push or merge branches.

## Review Focus

- Apple outputs stay dual-file (`.jpg`/`.heic` + `.MOV`) and all non-Apple supported targets are single-file embedded outputs.
- Format list updates on protocol change, keeps compatible format, otherwise uses matrix default.
- Localization refresh preserves selected ids; no null SelectedOutputFormat after rebuild.
- Output settings controls disable with `CanEditInputs`; left column order has output settings after segments.
- Segment sidebar item is visible last after Repair; About remains footer.

---

### Task 1: Carry OutputProfile through segment naming and generation

**Files:**
- Modify: `LivePhotoBox.Core/Services/VideoSegmentOutputNaming.cs`
- Modify: `LivePhotoBox.Core/Services/VideoSegmentLivePhotoService.cs`
- Test: `tests/LivePhotoBox.Core.Tests/Segments/VideoSegmentOutputNamingTests.cs`
- Test: `tests/LivePhotoBox.Core.Tests/Segments/VideoSegmentLivePhotoServiceTests.cs`

**Interfaces:**
- Produces:
  - `(string ImagePath, string? VideoPath) VideoSegmentOutputNaming.BuildSegmentFilePaths(string segmentDirectory, OutputProfile profile)`
  - `VideoSegmentLivePhotoRequest.OutputProfile` required init property
  - `CommittedVideoSegmentLivePhoto.VideoPath` nullable companion path
- Consumes: existing `OutputProfile`, `LivePhotoMergeRunnerService`, `StructuredTargetWriterService`.

- [x] Write failing tests for profile-based output paths (JPEG/HEIC, Apple MOV companion, embedded single-file null companion) and selected non-Apple/HEIC generation; run targeted tests and observe failure.
- [x] Implement output-profile naming and pass/validate the selected profile in the segment service, handling single-file vs dual-file committed outputs.
- [x] Update existing segment service tests to pass the default Apple JPG+MOV profile; re-run segment tests until green.
- [x] Commit Task 1.

### Task 2: Add protocol/format state and strings to SegmentViewModel

**Files:**
- Modify: `LivePhotoBox/ViewModels/SegmentViewModel.cs`
- Modify: `LivePhotoBox/Assets/Strings/en-US.json`
- Modify: `LivePhotoBox/Assets/Strings/zh-Hans.json`

**Interfaces:**
- Produces:
  - `ProtocolOptions`, `AvailableOutputFormats`
  - `SelectedProtocolOption`, `SelectedOutputFormat`
  - Default Apple protocol (index 7) and JPG+MOV (index 1)
  - `ToggleProcessingAsync` passes resolved `OutputProfile` in the request
- Consumes: Task 1 request profile, `ProtocolFormatMatrix.GetAvailableFormats/GetDefaultFormat`, `ProductSelectionAdapter.Merge`.

- [x] Add protocol and format collections rebuilt from existing resource keys, with protocol-change availability filtering and language-change preservation.
- [x] Add all new SegmentPage localization keys to both JSON files and neutralize the subtitle.
- [x] Pass the selected profile to `VideoSegmentLivePhotoRequest`; reset defaults in `OnClearState`.
- [x] Build solution and run segment tests.
- [x] Commit Task 2.

### Task 3: Reorder Segment page and sidebar, update docs, verify

**Files:**
- Modify: `LivePhotoBox/Views/SegmentPage.axaml`
- Modify: `LivePhotoBox/Views/MainWindow.axaml`
- Modify: `docs/superpowers/specs/2026-12-17-video-segment-live-photo-design.md`
- Test: build, Core segment tests, `--smoke-ui`

**Interfaces:**
- Consumes Task 2 bindings: `ProtocolOptions`, `SelectedProtocolOption`, `AvailableOutputFormats`, `SelectedOutputFormat`, `CanEditInputs`.
- Produces left-column order Source → Segments → Output settings (protocol, format, hint, output folder), with Segment nav item after Repair.

- [x] Move output folder UI into a new output settings section after segment list; add protocol and format ComboBoxes and format hint.
- [x] Move `NavSegmentItem` after `NavRepairItem` in `MainWindow.axaml`.
- [x] Add a superseding-change note to the original segment design spec.
- [x] Build full solution, run Core tests (at least segment + affected naming/service suites), and run GUI `--smoke-ui`.
- [x] Commit Task 3.
