<div align="center">
<h1>
  <img src="https://raw.githubusercontent.com/lengxiqwq/live-photo-box/master/LivePhotoBox/Assets/Icons/AppIcon-full.png" width="130" align="left" hspace="16" />
  Live Photo Box（实况照片工具箱）
</h1>
<p><em>Unifying all live photo protocols for seamless cross-device viewing & migration</em></p>

<p align="center">
  <a href="https://github.com/lengxiqwq/live-photo-box/releases"><img src="https://img.shields.io/github/v/release/lengxiqwq/live-photo-box?style=flat-square&color=0078D7&label=latest%20release" alt="Latest release"></a>
  <img src="https://img.shields.io/badge/Platform-Windows%2010%20%7C%2011-0078D7?style=flat-square" alt="Platform">
  <img src="https://img.shields.io/badge/C%23-13.0-239120?style=flat-square" alt="C# 13" />
  <img src="https://img.shields.io/badge/C%2B%2B-20-00599C?style=flat-square" alt="C++20" />
  <img src="https://img.shields.io/badge/.NET-10.0-512BD4?style=flat-square" alt=".NET 10" />
  <img src="https://img.shields.io/badge/Avalonia%20UI-12.2-8B44AC?style=flat-square" alt="Avalonia UI" />
</p>

---

<p align="center">
  📖 Language / 语言: &nbsp;<strong>English</strong> &nbsp;·&nbsp; <a href="README.md">简体中文</a>
</p>
</div>

## 🚀 Download

<div align="center">
  <a href="https://apps.microsoft.com/detail/9n3d1qnrtvch?referrer=appbadge&mode=full" target="_blank" rel="noopener noreferrer"><img src="https://get.microsoft.com/images/en-us%20dark.svg" alt="Get it from Microsoft" height="52" width="190" hspace="35" /></a><a href="https://github.com/lengxiqwq/live-photo-box/releases"><img src="https://raw.githubusercontent.com/lengxiqwq/live-photo-box/master/screenshots/GitHub.svg" alt="GitHub Releases" height="52" width="190" hspace="35" /></a>
</div>
<p align="center">
</p>
<p align="center">
  Or install the <b>CLI</b> via <b>winget</b>: <code>winget install LengxiQwQ.LivePhotoBox</code>
</p>

---

> 📌 **The rebuilt Live Photo Box 3.0 is in public beta** · [Go to the Beta 2 release page](https://github.com/LengxiQwQ/live-photo-box/releases/tag/v3.0.0-beta.2)

---

## 💡 Cross-Device Live Photos

Although Live Photos from different brands all combine a still image with a short video, they use different file structures and data formats. When moving across devices or platforms, this can lead to playback issues, incorrect orientation, lost motion, or missing metadata.

**Live Photo Box** provides a unified way to merge, split, convert, repair, and edit Live Photos, making it easy to move them between different brands and devices.

It also preserves as much of the original detail and information as possible, including HDR, EXIF data, camera settings, capture information, and original media content — keeping every conversion as close as possible to the original photo.

---

## 📸 Screenshots

<p align="center"><b>🖼️ Live Photo Edit</b><br><img src="screenshots/%E7%BC%96%E8%BE%91%E9%A1%B5.png" alt="Edit" width="80%" /></p>

<p align="center"><b>✂️ Split and Convert Live Photos</b><br><img src="screenshots/%E6%8B%86%E5%88%86%E9%A1%B5.png" alt="Split and Convert" width="80%" /></p>

---

## 🌿 Branch Enhancement: Batch Video to Live Photo

> This branch builds on upstream [lengxiqwq/live-photo-box](https://github.com/lengxiqwq/live-photo-box) and adds a dedicated **Video to Live Photo** page that turns one long video into multiple independent Live Photos by extracting user-defined segments (each segment becomes its own Live Photo; segments are never concatenated).

- **Batch slicing from one long video**: add multiple segments to a single source video, each with its own `Start / End / Cover` time (`SS.fff` / `MM:SS.fff` / `HH:MM:SS.fff`); segments are validated for a 1–5 second duration, source bounds, and cover position
- **Visual picking and preview**: live cover preview, 12 timeline thumbnails, and start/cover sliders; click a thumbnail to set the cover to that moment
- **Protocol + output-format selection**: reuses the merge-page compatibility matrix with Google V1 / Google V2 / OPPO / vivo / Samsung / HUAWEI / Apple Live Photo, defaulting to `Apple Live Photo + JPG + MOV`; available formats update automatically for the selected protocol
- **Real target-protocol output**: Apple targets produce dual-file Live Photos (`JPG/HEIC + MOV`), while other targets produce embedded single-file Live Photos (e.g. `JPG+MP4`, `HEIC+MP4`)
- **Safe output and task status**: each segment is written to its own `SourceName_片段NN` folder with collision-free allocation; failed or cancelled segments leave no partial output folder while completed segments are kept, with progress, status, and cancellation support
- **Bilingual UI and layout**: live English/Chinese switching preserves the selected protocol and format; the page sits last in the main sidebar navigation, with the left column ordered `Source video → Segments → Output settings`

**Technical Highlights**

- **Reusable Core pipeline**: new `VideoSegmentLivePhotoService` / `VideoSegmentOutputNaming` carry a typed `OutputProfile` and reuse `LivePhotoMergeRunnerService` / `StructuredTargetWriterService` for real target writing instead of duplicating protocol logic
- **Profile-driven output shape**: `OutputProfile.MediaRequirement` determines image/video container extensions and single- vs dual-file shape; single-file targets expose a `null` `VideoPath`, while Apple dual-file targets require the companion `.MOV`
- **Single source of truth**: the UI reads protocols, formats, and defaults from `ProtocolFormatMatrix` / `ProductSelectionAdapter`, keeping the current format when still supported and otherwise falling back to the protocol default
- **Temporary-workspace pipeline**: each segment is trimmed, cover-extracted, merged, and atomically published in its own temporary workspace so mid-way failures leave no partial output directory

<p align="center"><b>📹 Video to Live Photo</b><br><img src="screenshots/video-to-live-photo.png" alt="Video to Live Photo" width="90%" /></p>

---

## ✨ Core Features

### 🖼️ Live Photo Edit

Change the key photo / cover frame of a Live Photo, picking the perfect moment from the video timeline.

- Filmstrip video timeline with frame-by-frame preview
- One-click cover replacement, export single frames or all video frames, or export as video / GIF animation
- Quick live photo protocol conversion
- View basic file attributes and live photo protocol information

### 🔗 Merge Live Photo (Combo)

Convert a **dual-file Live Photo** (or any image + video pair) into a **single-file Live Photo**, viewable on Windows and Android devices.

- **Merge anything in one click**: drag & drop or pick an image (`JPG` / `HEIC`) + a video (`MP4` / `MOV`), or scan a whole folder and auto-pair everything into a batch queue
- **Smart pairing**: auto-match image + video by filename, Apple `ContentIdentifier` UUID, or vivo camera ID; or merge ready-made dual-file pairs directly
- **Brand switching**: switch target protocols in one click, paired with `JPEG+MP4` / `JPEG+MOV` / `HEIC+MP4` / `HEIC+MOV` / `HEIC+MP4(H.265)` output formats (automatically filters supported options)
- **Batch file naming**: compose filenames from template segments (original name / protocol / date / time / EXIF date-time / counter / custom text) with drag-to-reorder, presets, separators, and live preview — no regex needed
- **Post-processing**: automatically move source files to a specified folder or Recycle Bin on completion
- **Parallel batch merging**: queue with search, multi-dimension sorting, and status filters; multi-task parallel processing with real-time progress, success/failure counts, and elapsed time

| Merge Protocol | Target Devices | Status |
|---|---|---|
| Google - Micro Video (v1) | Windows / Xiaomi (legacy MIUI) / Pixel | ✅ Supported |
| Google - Motion Photo (v2) | Windows / Xiaomi / Pixel | ✅ Supported |
| OPPO - O-Live Photo | Windows / Xiaomi / OPPO | ✅ Supported |
| HUAWEI - Moving Photo | Huawei / Honor | ✅ Supported |
| Samsung - Motion Photo | Windows / Samsung | ✅ Supported |
| vivo - Live Photo | Windows / vivo (≥ x300) | 🟡 In Testing |

### 📸 Split Live Photo

Split a **Live Photo** (single-file format) into a **dual-file Live Photo**, or into an independent still image (`JPG` / `HEIC`) and video (`MP4` / `MOV`).

- **Batch split**: scan a folder, auto-detect and queue all Live Photos; filter by protocol (Google / OPPO / vivo / Samsung / Huawei) to split specific brands
- **Protocol output**: convert to Apple / vivo dual-file Live Photos (writing pairing metadata), or remux to `HEIC+MOV` / `JPG+MOV` / `JPG+MP4` formats
- **Strip live photo metadata**: prevents extracted still images from being falsely recognized as live photos again; preserves all other metadata including `EXIF` / `ICC` / `GPS` / capture settings
- **Naming templates**: segment-based naming consistent with the merge page, supporting drag-and-drop reordering and live preview

> ⚠️ **About iPhone / iPad**: Due to iOS system limitations, Live Photos cannot be imported directly into iOS devices. This software generates standard Live Photo data; import requires third-party tools like i4Tools.

| Split Protocol | Target Devices | Status |
|---|---|---|
| Apple - Live Photo | iPhone / iPad | ✅ Supported |
| vivo - Live Photo | vivo (≤ x200) | ✅ Supported |

### 🛠️ Repair Live Photo

Repair display anomalies from exported Apple Live Photos. View **diagnostic details** for each photo after scanning, and filter by file type or repair status.

- **Excess thumbnail & horizontal stretching** (before iOS 17.3): Apple embedded low-resolution thumbnails with orientation tags, causing Windows to treat them as horizontal photos and stretch or compress them. Clears orientation anomalies and strips excess thumbnails
- **Front camera video rotation**: iPhone front cameras store vertical pixels horizontally and rely on orientation tags, which Windows ignores. Clears the rotation matrix so videos play in the correct orientation
- **HEIC orientation errors**: Corrects erroneous `Orientation` tags if present

### 📂 Photo Organize (In Development)

Automatically scan, categorize, and archive photos by device, date, and Live Photo type based on metadata. Starting with iPhone photos, expanding to more brands.

---

## 💻 Command Line (CLI)

Live Photo Box ships a **command-line interface** — `livephotobox` — that shares 100% of its core logic with the GUI, ideal for scripting and AI agents.

- **Commands**: `merge` (single-pair or batch merge), `split` (split into photo + video), `repair` (repair Apple live photo display issues), `cover` (inspect/modify cover timestamp), `protocols` (protocol & format compatibility query), `update` / `update-check` (check & install updates)
- **Four executable aliases**: `livephotobox` / `livephoto` / `livebox` / `lpb`
- **Batch pairing & naming**: auto-pair by filename, Apple `ContentIdentifier` UUID, or vivo camera ID; rename outputs with templates like `-n custom:{name}_{date}`; `--after` moves sources to a folder / recycle bin on completion
- **Script-friendly**: `--json` outputs structured results that scripts and AI agents can consume directly; `--dry-run` previews operations without touching files
- **Sane output defaults**: single-pair merges write next to the source photo (protocol-suffixed name); batch merges write into a `{folder}_<protocol>` subfolder — never the terminal’s current directory. `-w` overwrites existing outputs instead of auto-renaming
- **Distribution**: bundled with the installer / portable build (optional “Add to PATH”), or a standalone single-file `-x64-cli.zip` (no install needed; ships `add-to-path.cmd` / `remove-from-path.cmd` helpers to add/remove PATH in one click); install the CLI-only edition via `winget install LengxiQwQ.LivePhotoBox`

📖 **CLI User Guide**: [English](docs/CLI-User-Guide.en.md) · [简体中文](docs/CLI-User-Guide.zh-CN.md)

---

## 🛠️ Tech Stack

| Technology                | Version      | Role                                                                 |
| ------------------------- | ------------ | -------------------------------------------------------------------- |
| C#                        | 13.0         | GUI, CLI, application workflows and orchestration                    |
| C++                       | C++20        | Low-level media containers, metadata and Live/Motion Photo protocols |
| .NET                      | 10.0         | Application runtime                                                  |
| Avalonia UI / FluentAvaloniaUI | 12.2.1 / 3.1.0 | Desktop UI and Fluent Design system                              |
| CommunityToolkit.Mvvm     | 8.4.2        | MVVM and state management                                            |
| LivePhotoBox.Native       | Stable C ABI | Bridge between C# and the Native C++ core                            |
| WIC                       | Windows      | Image decoding, encoding and conversion                              |
| Windows Media Foundation  | Windows      | Video probing, remuxing and transcoding                              |
| PhotoSauce.MagicScaler    | 0.15.0       | Image scaling and processing                                         |
| System.CommandLine        | 2.0.11       | CLI framework                                                        |
| MSIX / Self-contained     | —            | GUI and CLI distribution                                             |
> Note: Some currently published releases still use the previous external-tool-based media pipeline. The development branch is moving these responsibilities into LivePhotoBox.Native, and the new Native architecture will replace that implementation in a future release.

---

## 💻 Build & Development

### Prerequisites

- [Visual Studio 2022](https://visualstudio.microsoft.com/) or later
- In VS Installer, select: **.NET desktop development** + **Desktop development with C++** (MSVC x64 toolchain)
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)

### Build

```bash
# Clone the repository
git clone https://github.com/lengxiqwq/live-photo-box.git
cd live-photo-box
```

The repo ships ready-made PowerShell build scripts (`scripts/`) for both GUI and CLI — no need to run `dotnet` commands by hand:

| Script | Produces |
|--------|----------|
| `scripts/packaging/build-dev.ps1` | Unpackaged dev build (GUI + CLI) into `publish/` |
| `scripts/packaging/build-cli-release.ps1` | Standalone single-file CLI zip (`publish/Live-Photo-Box-v{version}-x64-cli.zip`) |
| `scripts/packaging/build-release.ps1` | Full release trio: portable zip + CLI zip + installer |

> Packaging builds Native and checks the generated files. The Native smoke test runs separately on demand. Scripts accept `-CI` for GitHub Actions and other CI environments (no `pause` prompt).

For local verification, run the Native smoke test and the solution/CLI test suites from the repository root:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/native/test-native-smoke.ps1
dotnet test
python scripts/testing/run-cli-integration-test.py
```

All three commands must pass before creating a release tag. `scripts/packaging/build-release.ps1` also invokes the Native build and checks that `LivePhotoBox.Native.dll` is present in GUI and CLI outputs.

---

## 📋 Changelog

📋 CHANGELOG: &nbsp;<strong><a href="changelogs/CHANGELOG.en.md">English</a> &nbsp;·&nbsp; <a href="changelogs/CHANGELOG.zh-CN.md">简体中文</a></strong>

---

## 🌍 Localization

| Language | Status |
|----------|:------:|
| 中文（简体）(zh-Hans) | ✅ Complete |
| English (en) | ✅ Complete |

Follows system language automatically; can also be switched manually in Settings.

---

## 🤝 Contributing

Issues and Pull Requests are welcome!

- 🐛 **Bug reports** and 💡 **Feature requests** → [GitHub Issues](https://github.com/lengxiqwq/live-photo-box/issues)
- 🔧 **Code contributions** → Fork → Feature Branch → Pull Request

---

## 📄 License

This project is open-source under the **GNU General Public License v3.0 (GPL 3.0)**. See the [LICENSE](LICENSE) file for details.

---

## 🙏 Credits

| Tool / Library | Purpose | License |
|---------------|---------|---------|
| [FFmpeg](https://ffmpeg.org/) | Video transcoding, remuxing & color conversion engine (integrated x264/x265) | LGPL-2.1+ / GPL-3.0 |
| [libheif](https://github.com/strukturag/libheif) | HEIF/HEIC image encoding and decoding engine | LGPL-3.0 |
| [libjpeg-turbo](https://github.com/libjpeg-turbo/libjpeg-turbo) | High-speed SIMD-accelerated JPEG codec & lossless transforms | IJG / BSD / zlib |
| [Magick.NET](https://github.com/dlemstra/Magick.NET) | HEIC image decoding & image processing | Apache-2.0 |
| [PhotoSauce.MagicScaler](https://github.com/saucecontrol/PhotoSauce) | High-performance image scaling and processing | MIT |
| [CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet) | MVVM framework and application patterns | MIT |
| [FluentIcons](https://github.com/davidxuang/FluentIcons) | Fluent System Icons collection for .NET | MIT |
| [Markdig](https://github.com/xoofx/markdig) | Fast Markdown processor and HTML renderer | BSD-2-Clause |

---

## ⭐️ Star History

<a href="https://www.star-history.com/?repos=lengxiqwq%2Flive-photo-box&type=date&legend=top-left">
 <picture>
   <source media="(prefers-color-scheme: dark)" srcset="https://api.star-history.com/chart?repos=lengxiqwq/live-photo-box&type=date&theme=dark&legend=top-left&sealed_token=OaKwkWC2X0kmrzy16Wj7Qef0e-M9T5jTHXDQh3JN1hdjg3twCmEZxCJ3vmpH8ZMlK6jjI7F_ntJENcAl11D2S64ym_jrGAnMVVtAtYVCtgUGBaYy9T5JPQ" />
   <source media="(prefers-color-scheme: light)" srcset="https://api.star-history.com/chart?repos=lengxiqwq/live-photo-box&type=date&legend=top-left&sealed_token=OaKwkWC2X0kmrzy16Wj7Qef0e-M9T5jTHXDQh3JN1hdjg3twCmEZxCJ3vmpH8ZMlK6jjI7F_ntJENcAl11D2S64ym_jrGAnMVVtAtYVCtgUGBaYy9T5JPQ" />
   <img alt="Star History Chart" src="https://api.star-history.com/chart?repos=lengxiqwq/live-photo-box&type=date&legend=top-left&sealed_token=OaKwkWC2X0kmrzy16Wj7Qef0e-M9T5jTHXDQh3JN1hdjg3twCmEZxCJ3vmpH8ZMlK6jjI7F_ntJENcAl11D2S64ym_jrGAnMVVtAtYVCtgUGBaYy9T5JPQ" />
 </picture>
</a>

<!-- INSIGHTS:START -->
**📊 Repository Traffic**

Views: **6,922** ｜ Uniques: **236** (14-day) ｜ Clones: **9,925** ｜ Cloners: **258** (14-day)

**Top referrers (14-day):** github.com · Google · Bing · lengxiqwq.com · wx.mail.qq.com · chatgpt.com  
**Top content (14-day):** releases · releases/tag/v2.2.1 · issues · releases/tag/v3.0.0-beta.1

> Data since 2026-08-02 · Last updated: 2026-12-19 (UTC+8)
<!-- INSIGHTS:END -->

---

<p align="center">
  <sub>Made with ❤️ by <a href="https://github.com/lengxiqwq">LengxiQwQ</a></sub>
</p>

<p align="center">
  <a href="https://github.com/lengxiqwq/live-photo-box/stargazers"><img src="https://img.shields.io/github/stars/lengxiqwq/live-photo-box?style=social" alt="Stars"></a>
  <a href="https://github.com/lengxiqwq/live-photo-box/network/members"><img src="https://img.shields.io/github/forks/lengxiqwq/live-photo-box?style=social" alt="Forks"></a>
  <a href="https://github.com/lengxiqwq/live-photo-box/releases"><img src="https://img.shields.io/github/downloads/lengxiqwq/live-photo-box/total?style=social" alt="Downloads"></a>
</p>
