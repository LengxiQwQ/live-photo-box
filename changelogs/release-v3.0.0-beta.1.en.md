🌐 [**简体中文 / Chinese Version**](https://github.com/LengxiQwQ/live-photo-box/blob/v3.0.0-beta.1/changelogs/release-v3.0.0-beta.1.md)

## 🚀 Live Photo Box 3.0 — Rebuilt from the Ground Up

Nearly four months have passed since the last stable release. This isn't just another feature update: **we've rebuilt Live Photo Box from its media core to its desktop interface.**

The biggest change is the new **C++ Native media core**. We've moved away from the old workflow based on external command-line tools such as ExifTool, rebuilding core Live Photo protocol parsing, metadata handling, and media file operations ourselves. Merge, Split, Repair, and Edit now share a more consistent processing pipeline. The goal is **better cross-brand compatibility, stability, and efficiency**, and a stronger foundation for supporting more devices and editing features.

Because these changes are extensive, we're releasing **v3.0.0-beta.1** as a public preview and welcome your feedback!

## ✨ New Features

- **🎞️ Rebuilt Live Photo editor** — A new multi-track timeline supports frame-level editing, trimming, clip composition, audio adjustments, cover changes, and more export options.

- **📊 Personal statistics and insights** — View recent tasks, export counts, and trends offline on Home. Usage reporting and optional diagnostics help guide improvements.

- **💻 Enhanced CLI** — The new `convert` command handles standalone image and video conversions, alongside improved batch processing and all-variants export.

- **📱 Experimental dual-file support** — Optional Apple and legacy vivo dual-file outputs are now available on the Merge page for testing.

## ⚡ Optimizations

- **⚙️ New C++ Native media engine** — Rebuilt core protocol and metadata handling, replacing the previous ExifTool-based external-tool workflow and unifying media processing across the app.

- **🎨 Redesigned desktop UI** — Migrated from WinUI 3 to Avalonia UI, with refreshed major pages, layouts, and interactions.

- **🚀 Faster preview and conversion** — Rebuilt video playback, thumbnail loading, and caching, with GPU acceleration for supported hardware.

- **🔄 Better cross-brand compatibility** — Improved conversion for Apple, Google, Xiaomi, OPPO, vivo, Samsung, and Huawei / HONOR formats, including HDR and metadata handling.

- **📋 Better batch workflows** — Refined Merge, Split, and Repair pages with clearer queues, scanning, previews, and task feedback.

## 🐛 Bug Fixes

- **🛠️ Stability and compatibility fixes** — Improved processing of some HEIC, MOV, and vendor-specific files, alongside editor, video preview, and batch task reliability.

> 🧪 **Beta notice:** This is the first preview of the rebuilt 3.0 release. Compatibility issues may remain on certain devices. Please [report issues](https://github.com/LengxiQwQ/live-photo-box/issues) and keep backups of important media.
>
> 📊 Usage reporting is initially enabled and can be disabled with `lpb insights disable usage`. Photos, videos, and file paths are not uploaded. [Read the privacy details](https://github.com/LengxiQwQ/live-photo-box/blob/v3.0.0-beta.1/docs/Insights-Privacy.md).

---

## 📥 Download

> **x64** (Windows 11 / 10, 64-bit)

### ⭐ Recommended

| Version | Download |
| --- | --- |
| **⚙️ Installer (GUI + CLI)** | ⬇️ [**Live-Photo-Box-v3.0.0-beta.1-x64-setup.exe**](https://github.com/LengxiQwQ/live-photo-box/releases/download/v3.0.0-beta.1/Live-Photo-Box-v3.0.0-beta.1-x64-setup.exe) |
| **🪟 WinGet (CLI-only)** | `winget install LengxiQwQ.LivePhotoBox` (stable release only) |

> 📖 CLI User Guide: [English](https://github.com/LengxiQwQ/live-photo-box/blob/v3.0.0-beta.1/docs/CLI-User-Guide.en.md) · [中文](https://github.com/LengxiQwQ/live-photo-box/blob/v3.0.0-beta.1/docs/CLI-User-Guide.zh-CN.md)

#### 📁 Other Versions

| Version | Download |
| --- | --- |
| **📦 Portable (GUI + CLI)** | ⬇️ [Live-Photo-Box-v3.0.0-beta.1-x64-portable.zip](https://github.com/LengxiQwQ/live-photo-box/releases/download/v3.0.0-beta.1/Live-Photo-Box-v3.0.0-beta.1-x64-portable.zip) |
| **💻 CLI Portable** | ⬇️ [Live-Photo-Box-v3.0.0-beta.1-x64-cli.zip](https://github.com/LengxiQwQ/live-photo-box/releases/download/v3.0.0-beta.1/Live-Photo-Box-v3.0.0-beta.1-x64-cli.zip) |

> 🐛 Report issues → [GitHub Issues](https://github.com/LengxiQwQ/live-photo-box/issues)
>
> ⭐ Enjoying Live Photo Box? Consider giving the project a Star!
