## 🚀 Live Photo Box 3.0.0 Beta 1 · 公开测试版

距离上次正式发布已经过去近四个月。这一次，我们不只是增加功能，而是**从底层到界面重新打造了 Live Photo Box**。

最大的变化是全新的 **C++ Native 媒体核心**：告别过去依赖 ExifTool 等外部命令行工具的处理方式，自主重写实况照片协议解析、元数据处理与核心媒体文件操作，并统一合成、拆分、修复和编辑流程。重构的目的，是**提高跨品牌兼容性、处理稳定性和效率**，也为未来支持更多设备与编辑功能打好基础。

由于改动范围很大，先推出 **v3.0.0-beta.1 预览版**，邀请大家一起体验和测试！

## ✨ 新增功能 / New Features

- **🎞️ 全新实况照片编辑器** — 新增多轨时间轴，支持逐帧编辑、裁剪拼接、音频调整、封面修改及更多导出方式。

  > A new multi-track timeline supports frame-level editing, trimming, clip composition, audio adjustments, cover changes, and more export options.

- **📊 个人统计与使用洞察** — 首页可离线查看近期任务、导出数量和使用趋势；新增使用统计与错误诊断，帮助持续改进软件。

  > View recent tasks, export counts, and trends offline on Home. Usage reporting and optional diagnostics help guide improvements.

- **💻 CLI 功能增强** — 新增 `convert` 图片与视频转换命令，并优化批量处理及全变体导出。

  > The new `convert` command handles standalone image and video conversions, alongside improved batch processing and all-variants export.

- **📱 实验性双文件协议** — 合成页新增 Apple 与旧版 vivo 双文件输出选项，可在设置中开启测试。

  > Optional Apple and legacy vivo dual-file outputs are now available on the Merge page for testing.

## ⚡ 优化 / Optimizations

- **⚙️ 全新 C++ Native 媒体引擎** — 重写核心协议与元数据处理，替代旧版 ExifTool 外部工具工作流，让各项功能使用更统一的媒体处理流程。

  > Rebuilt core protocol and metadata handling, replacing the previous ExifTool-based external-tool workflow and unifying media processing across the app.

- **🎨 桌面界面全面重构** — 从 WinUI 3 迁移至 Avalonia UI，重新设计主要页面和交互布局。

  > Migrated from WinUI 3 to Avalonia UI, with refreshed major pages, layouts, and interactions.

- **🚀 预览与转换性能优化** — 重写视频播放器、缩略图加载与缓存，加入 GPU 硬件加速，改善浏览、播放和转换体验。

  > Rebuilt video playback, thumbnail loading, and caching, with GPU acceleration for supported hardware.

- **🔄 跨品牌兼容性增强** — 完善 Apple、Google、小米、OPPO、vivo、Samsung、Huawei / HONOR 等协议的转换，以及 HDR 和元数据处理。

  > Improved conversion for Apple, Google, Xiaomi, OPPO, vivo, Samsung, and Huawei / HONOR formats, including HDR and metadata handling.

- **📦 安装包体积缩小近 40%** — 改用自研 C++ 媒体引擎处理实况照片，安装包无需再附带独立媒体工具。

  > **📦 Nearly 40% smaller installer** — Our in-house C++ media engine now handles Live Photo processing, so the installer no longer needs to bundle standalone media tools.

- **📋 批量处理体验优化** — 重新整理合成、拆分与修复页面，改进队列、扫描、预览及任务反馈。

  > Refined Merge, Split, and Repair pages with clearer queues, scanning, previews, and task feedback.

## 🐛 修复 / Bug Fixes

- **🛠️ 稳定性与兼容性修复** — 修复部分 HEIC、MOV 和品牌协议的处理问题，并改善编辑器、视频预览与批量任务稳定性。

  > Improved processing of some HEIC, MOV, and vendor-specific files, alongside editor, video preview, and batch task reliability.

> 🧪 **预览版提示：** 这是 3.0 重构后的首个 Beta，部分设备与协议可能仍存在兼容性问题。欢迎通过 [GitHub Issues](https://github.com/LengxiQwQ/live-photo-box/issues) 反馈，处理重要照片前建议保留备份。
>
> 📊 使用统计默认开启，可通过 `lpb insights disable usage` 关闭；照片、视频及文件路径不会上传。[查看统计与隐私说明](https://github.com/LengxiQwQ/live-photo-box/blob/v3.0.0-beta.1/docs/Insights-Privacy.md)。

---

## 📥 下载 / Download

> **x64** 架构（Windows 11 / 10 64 位）

### ⭐ 推荐 / Recommended

| 版本 / Version | 下载 / Download |
| --- | --- |
| **⚙️ 安装版 / Installer（GUI + CLI）** | ⬇️ [**Live-Photo-Box-v3.0.0-beta.1-x64-setup.exe**](https://github.com/LengxiQwQ/live-photo-box/releases/download/v3.0.0-beta.1/Live-Photo-Box-v3.0.0-beta.1-x64-setup.exe) |
| **🪟 WinGet（CLI-only）** | `winget install LengxiQwQ.LivePhotoBox`（仅正式版） |

> 📖 CLI 使用指南 / CLI User Guide: [English](https://github.com/LengxiQwQ/live-photo-box/blob/v3.0.0-beta.1/docs/CLI-User-Guide.en.md) · [中文](https://github.com/LengxiQwQ/live-photo-box/blob/v3.0.0-beta.1/docs/CLI-User-Guide.zh-CN.md)

#### 📁 其他版本 / Other Versions

| 版本 / Version | 下载 / Download |
| --- | --- |
| **📦 便携版 / Portable（GUI + CLI）** | ⬇️ [Live-Photo-Box-v3.0.0-beta.1-x64-portable.zip](https://github.com/LengxiQwQ/live-photo-box/releases/download/v3.0.0-beta.1/Live-Photo-Box-v3.0.0-beta.1-x64-portable.zip) |
| **💻 命令行便携版 / CLI Portable** | ⬇️ [Live-Photo-Box-v3.0.0-beta.1-x64-cli.zip](https://github.com/LengxiQwQ/live-photo-box/releases/download/v3.0.0-beta.1/Live-Photo-Box-v3.0.0-beta.1-x64-cli.zip) |

> 🐛 反馈问题 → [Issues](https://github.com/LengxiQwQ/live-photo-box/issues)
>
> ⭐ 如果喜欢这个项目，欢迎点个 Star！
