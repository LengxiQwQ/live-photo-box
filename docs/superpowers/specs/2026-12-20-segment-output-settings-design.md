# Segment Page Output Settings — Design Spec

Date: 2026-12-20
Status: Confirmed with user (Plan B: protocol + output format)

## Goal

1. Move the **Video to Live Photo** / **视频转实况照片** sidebar item to the last visible menu position (after **Repair**; About stays in the footer).
2. Reorder the Segment page's left column to: **Source video → Segments → Output settings**.
3. Add a two-level output selector (Protocol + Output format) inside the output settings section alongside the output folder.
4. Keep **Apple Live Photo** always available in the protocol list, selected by default, with **JPG + MOV** as its default format.
5. Make the selected protocol/format drive actual generation, not just UI labels.

This supersedes the Apple-only / Apple-fixed output parts of
`docs/superpowers/specs/2026-12-17-video-segment-live-photo-design.md`.
Segment validation, time formatting, sliders, thumbnails, overwrite protection,
and atomic publication behavior remain unchanged.

## UI behavior

### Sidebar

Visible menu order becomes: Home → Edit Live Photo → Merge & Convert → Split & Convert → Repair Live Photo → **Video to Live Photo**. Hidden History remains hidden; About remains in the footer.

### Segment page left column

```text
Source video
──────────────────────────────
Segments                    [Add segment]
Time format hint
Segment list / validation
──────────────────────────────
Output settings
  Protocol   [ Apple Live Photo ▾ ]
  Output format [ JPG + MOV (H.265) ▾ ]
  Format hint (when available)
  Output folder [ path ............ ] [Browse...] [Open output folder]
```

- The old output-folder section above the segment list is removed.
- Output settings are disabled while processing/probing, matching other inputs (`CanEditInputs`).
- The page subtitle becomes protocol/format-neutral in both languages.
- All new visible strings are added to both `en-US.json` and `zh-Hans.json`.

### Protocol and format selection

Protocols use the existing stable Merge protocol indices and localized resource keys, plus Apple always present:

| Protocol option | Index | Notes |
|---|---:|---|
| Google - Micro Video (V1) | 1 | |
| Google - Motion Photo (V2) | 2 | |
| OPPO/OnePlus - O Live Photo | 3 | |
| vivo - Live Photo | 4 | |
| Samsung - Motion Photo | 5 | |
| HUAWEI - Moving Photo | 6 | |
| Apple Live Photo | 7 | Always present; default |

Fusion is not offered because it has no supported output profiles.
Experimental vivo legacy is not exposed by this page.

Output formats come from `ProtocolFormatMatrix.GetAvailableFormats(protocolIndex)` via the typed `OutputProfile` catalog. Changing protocol rebuilds the format list, keeps the current format when still supported, otherwise selects the protocol's default (first supported format).

- Default state: Apple Live Photo + `JPG + MOV (H.265)`.
- Format option display names and hints are Segment-specific so Apple `HEIC + MOV` is not marked as a Google-only warning.
- Language changes rebuild option text while preserving the selected protocol and format by id.
- Clear-state resets selection to the defaults. The selection is page state, not persisted app settings.

## Core generation behavior

`VideoSegmentLivePhotoRequest` gains a required `OutputProfile OutputProfile { get; init; }`.

`VideoSegmentLivePhotoService` uses that profile end-to-end:

- `VideoSegmentOutputNaming` computes expected output paths from the profile:
  - Image container HEIC → `.heic`; JPEG → `.jpg`.
  - Dual-file targets (`TargetProtocol.AppleLivePhoto` → `.MOV`, `TargetProtocol.VivoLegacyDualFile` → `.MP4`) have a companion video path.
  - Embedded single-file targets (Google V1/V2, OPPO, vivo, Samsung, HUAWEI) have no companion path; their single output file is the image path.
- `LivePhotoMergeRunnerService` receives the selected profile and performs existing neutral conversion/writing/publication.
- `CommittedVideoSegmentLivePhoto.VideoPath` is nullable: it is set only when a companion video is actually committed. Single-file targets expose their one output through `ImagePath`.
- Validation requires the companion video only for dual-file profiles. Error messages refer to the selected target/profile rather than hard-coded Apple.
- Existing overwrite protection, unique segment-folder allocation, failure cleanup, cancellation behavior, and source immutability stay as-is.

## Tests

- Naming tests cover all output container/extension shapes (Apple JPG+MOV, Apple HEIC+MOV, embedded JPG/HEIC single-file targets) and null profile rejection.
- Service integration tests generate both Apple (JPG+MOV default and HEIC+MOV) and a representative non-Apple embedded target (Samsung JPG+MP4), asserting extensions, file count, committed paths, and inspected source protocol.
- Existing segment tests pass with the explicit default Apple JPG+MOV profile.
- Full solution build and `--smoke-ui` pass.
