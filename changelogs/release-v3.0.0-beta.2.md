## 🚀 Live Photo Box 3.0.0 Beta 2 · 公开测试版

距离 Beta 1 发布过去几天，感谢这段时间参与体验和反馈的大家！在 **v3.0.0-beta.2** 中，我们重点补齐了编辑页面的**多图制作实况与 GIF 导出**、**帧序列编辑**能力，同时也把桌面端各页面的排版、动画细节，以及程序和命令行名称等已知问题一起理顺了。

> 🧪 **预览版提示：** 这是 3.0 重构后的第二个 Beta，部分设备与协议可能仍存在兼容性问题。欢迎通过 [GitHub Issues](https://github.com/LengxiQwQ/live-photo-box/issues) 反馈，处理重要照片前建议保留备份。

## ✨ 新增功能 / New Features

- **🖼️ 多图制作实况与 GIF 导出** — 编辑页支持直接拖入或选择多张图片制作实况照片，并可导出为 GIF 动图；支持设置等比留黑边或居中铺满裁切，也能用多图序列替换现有视频。

  > Support dragging in or selecting multiple images on the Edit page to create Live Photos or export GIFs, with contain/cover canvas fit options and image-sequence video replacement.

- **🎞️ 帧序列编辑与批量导出** — 编辑页支持在时间轴与帧序列视图间切换，可按文件名排序、倒序、调整单帧停留时长或统一帧率，并支持导出所选帧或批量导出帧。

  > Switch between Timeline and Frames views on the Edit page to sort or reverse frames, adjust per-frame hold duration or uniform frame rate, and export selected or all frames.

## ⚡ 优化 / Optimizations

- **⏱️ 编辑预览与封面体验优化** — 独立区分封面照片与当前播放头帧，预览封面时不再丢失时间轴位置；同时优化撤销重做、剪辑操作与导出后的封面及时间一致性，并新增「显示时间轴按钮文字」开关。

  > Separated cover photo preview from playhead frames while preserving timeline position, kept covers and sequence timing consistent across edits and exports, and added an option to show timeline button labels.

- **🎨 界面排版与交互动画精修** — 统一首页、批处理、历史、设置与关于页面的文字层级、控件样式与文件夹快捷入口，加入更顺滑的导航指示器与下拉菜单交互，并消除启动窗口位置跳动。

  > Unified typography, controls, and quick folder actions across pages, refined navigation indicator and dropdown animations, and eliminated startup window position jumps.

- **📊 统计与诊断简化** — 将使用统计与错误诊断合并为设置页中的单个开关，并完善首页任务统计对编辑、换封面与导出记录的展示。

  > Consolidated usage statistics and error diagnostics into a single toggle in Settings, and improved Home statistics for edit, cover, and export tasks.

---

## 📥 下载 / Download

> **x64** 架构（Windows 11 / 10 64 位）

### ⭐ 推荐 / Recommended

| 版本 / Version | 下载 / Download |
| --- | --- |
| **⚙️ 安装版 / Installer（GUI + CLI）** | ⬇️ [**Live-Photo-Box-v3.0.0-beta.2-x64-setup.exe**](https://github.com/LengxiQwQ/live-photo-box/releases/download/v3.0.0-beta.2/Live-Photo-Box-v3.0.0-beta.2-x64-setup.exe) |
| **🪟 WinGet（CLI-only）** | `winget install LengxiQwQ.LivePhotoBox`（仅正式版） |

> 📖 CLI 使用指南 / CLI User Guide: [English](https://github.com/LengxiQwQ/live-photo-box/blob/v3.0.0-beta.2/docs/CLI-User-Guide.en.md) · [中文](https://github.com/LengxiQwQ/live-photo-box/blob/v3.0.0-beta.2/docs/CLI-User-Guide.zh-CN.md)

#### 📁 其他版本 / Other Versions

| 版本 / Version | 下载 / Download |
| --- | --- |
| **📦 便携版 / Portable（GUI + CLI）** | ⬇️ [Live-Photo-Box-v3.0.0-beta.2-x64-portable.zip](https://github.com/LengxiQwQ/live-photo-box/releases/download/v3.0.0-beta.2/Live-Photo-Box-v3.0.0-beta.2-x64-portable.zip) |
| **💻 命令行便携版 / CLI Portable** | ⬇️ [Live-Photo-Box-v3.0.0-beta.2-x64-cli.zip](https://github.com/LengxiQwQ/live-photo-box/releases/download/v3.0.0-beta.2/Live-Photo-Box-v3.0.0-beta.2-x64-cli.zip) |

> 🐛 反馈问题 → [Issues](https://github.com/LengxiQwQ/live-photo-box/issues)
>
> ⭐ 如果喜欢这个项目，欢迎点个 Star！
