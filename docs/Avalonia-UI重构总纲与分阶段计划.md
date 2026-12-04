# Live Photo Box — Avalonia UI 重构总纲与分阶段执行计划

> **文档状态**：`2026-12-04（技术审查修订终版）`
>
> **跨会话防遗忘协议（Anti-Context-Loss Protocol）**：
> 1. 本文档是 WinUI 3 → Avalonia UI 迁移重构的**唯一权威总纲与进度账本**。
> 2. **严格单阶段推进**：一次只执行一个阶段。每完成一个阶段，必须先更新本文档第 4 节的进度总表与阶段验收记录，然后**停下来向用户汇报实测结果并等待确认**，严禁未经用户明确指令擅自跨入下一阶段。
> 3. **新会话 / 上下文压缩恢复必读**：每次继续本任务前，必须先读取 `.ai/bootstrap.md` 与本文档，核对当前所处激活阶段、实证技术决策与前序边界，严禁偏离阶段边界或私自推翻已锁定方案。

---

## 1. 总体目标与架构红线

### 1.1 迁移目标
解决当前 WinUI 3 前端的核心痛点：
- **性能与响应**：消除 C# ↔ WinRT COM 封送开销与厚重视觉树带来的卡顿，切换为纯 C# + Skia 直接渲染的 Avalonia 12，提升窗口缩放、页面切换、列表滚动与交互响应速度。
- **外观与定制自由度**：基于 `FluentAvaloniaUI` + 自定义 Design Tokens 打造高密度、高对比度的专业桌面工作台体验，摆脱 WinUI 3 原生模板呆板、难定制的限制。
- **体积与内存控制**：移除 `Microsoft.WindowsAppSDK` 自包含运行时带来的包体臃肿与基础内存开销；结合引用计数 + 字节有界的图像资源生命周期管理，显著降低运行内存占用并杜绝泄漏。
- **生态与可维护性**：接入成熟的 Avalonia 12 + .NET 10 LTS 长期支持生态，并借本次换壳将此前耦合严重、逻辑混乱的前端模块彻底重做。

### 1.2 架构红线（核心业务不动 vs 必要构建层解耦）
必须严格区分**核心业务逻辑**与**构建层/测试工程硬耦合**：

- **100% 保持不动的核心资产**：
  - `LivePhotoBox.Core`（`Source → Neutral → Target` 中性媒体重建管线、协议编排、事务日志与安全保护、设置、回收站）业务行为与契约保持不变，禁止降级或改写核心协议路径。
  - `LivePhotoBox.Native`（C++20 容器/协议/媒体引擎、`LivePhotoBox.Video.Libav.dll` 与既有稳定 C ABI）保持不变。
  - `LivePhotoBox.CLI` 命令行行为与现有 Core / CLI / Native 测试断言保持不变。
- **已查实的 6 处隐藏构建/平台耦合（允许经验证的最小构建层解耦）**：
  1. `LivePhotoBox.Core/LivePhotoBox.Core.csproj`（L56）直接将旧目录的 `..\LivePhotoBox\Strings\en-US\Resources.resw` 作为嵌入资源（由 `ResourceService.cs` 读取）。
  2. `LivePhotoBox.Core.csproj`（L82）、`LivePhotoBox.CLI.csproj`（L37）、`scripts/packaging/build-release.ps1`（L92）均硬编码从 `LivePhotoBox/Package.appxmanifest` 抓取版本号。
  3. `LivePhotoBox.Core.csproj`（L70–L72）仅向 `"Live Photo Box"` 开放 `InternalsVisibleTo`，尚未涵盖 `LivePhotoBox.Avalonia`。
  4. `tests/LivePhotoBox.Core.Tests/LivePhotoBox.Core.Tests.csproj`（L15–L48）通过 `<Compile Include="..\..\LivePhotoBox\..." />` 直接链接编译了 **14 个位于旧 WinUI 目录中的 `.cs` 文件**（已实查：其中 13 个为零 WinUI/WinRT 依赖的纯 C#/Core 代码，仅 `MagicScalerHeicThumbnailProvider.cs` 额外引用 `PhotoSauce.MagicScaler` 与 `PhotoSauce.NativeCodecs.Libheif`）。
  5. `scripts/packaging/setup.iss`（L22）硬编码图标路径 `..\..\LivePhotoBox\Assets\Icons\AppIcon.ico`，`build-release.ps1`（L310）直接读取 `LivePhotoBox\LivePhotoBox.csproj` 解析语言目录，且第 4 步专门清理 WinAppSDK / ONNX / AI 残留文件。
  6. `LivePhotoBox/Services/NotificationService.cs` 依赖 WinAppSDK `Microsoft.Windows.AppNotifications`；迁移到 Avalonia 后需改为不依赖 WinAppSDK 的 Windows Toast 方案（如 `Microsoft.Toolkit.Uwp.Notifications`）配合便携版应用内兜底提示。
  - *注：`LivePhotoBox.Core` 内仅 `AppSettingsService.cs`（L6/L88）与 `LogService.cs`（L18/L734/L761）两处使用 `Windows.Storage` / `Windows.ApplicationModel` 做 MSIX 打包态检测，在 `net*-windows10.0.19041.0` TFM 下可原样复用。*
- **并行工程隔离策略**：
  - 新建独立 GUI 工程 **`LivePhotoBox.Avalonia`**，与旧版 `LivePhotoBox`（WinUI 3）并行引用 `LivePhotoBox.Core`。
  - 迁移期间**冻结旧版 `LivePhotoBox` 的新功能开发**（仅保持可编译状态与致命 Bug 应急修复），直到 Phase 6 全面验收签字后再归档下线。

### 1.3 三大前端子系统“推倒重写”硬规范（严禁照抄旧代码）
以下三块旧前端实现存在明显历史技术债，明确**放弃迁移旧实现，直接在 Avalonia 侧推倒重写**：

1. **缩略图与图像预览引擎（彻底重写）**：
   - **废除旧债**：废除无上限静态字典 `ThumbnailService` 与先解码再二次编码为 JPEG 字节的 `MagicScalerHeicThumbnailProvider` 冗余链路。
   - **引用计数租约（`BitmapLease` / Active + Unpinned LRU 双区）**：列表项/画布持有租约期间位图被钉住（Pin），绝不被淘汰释放；控件卸载或虚拟化容器回收释放租约（`refCount == 0`）后才进入可淘汰 LRU 队列，按字节预算（按 `width × height × 4` 估算，如 128–192 MB 上限）安全 `Dispose()` Skia `Bitmap`，彻底避免 `ObjectDisposedException` 与渲染线程崩溃。
   - **零二次编码解码管线**：`MagicScaler` + `Libheif` 直接输出 BGRA32 像素写入 `WriteableBitmap`（JPG/PNG 走 Skia `Bitmap.DecodeToWidth` 一步到位），统一完成 EXIF Orientation 矫正与尺寸分桶（列表 256px / 预览按视口限幅，绝不把 48MP 原图全量塞入列表位图）。
   - **复合缓存键 + Single-Flight + 分级并发**：键为 `(NormalizedPath, LastWriteTimeUtc, FileSize, BucketPx)`，同键并发复用同一 `Task`；静态图并发 `min(4, CPU/2)`、视频首帧独立并发 `2`；切换目录/关闭文件递增 `Generation` 并取消队列中未执行任务；明确采用一致的 SDR Tone-Mapped 预览。
2. **实况照片视频预览播放器（PoC 先行，不锁死实现）**：
   - **已实证现状**：实查 `LivePhotoBox.Native/src/media/video_sidecar_abi.h`（ABI v1.5），当前 `LivePhotoBox.Video.Libav.dll` **仅提供离线批处理能力**（`query` / `probe_hw` / `transcode` / `extract_frames` RGB24 回调 / `edit` / `edit_frames`），**不具备**实时播放会话、音频输出、A/V 时钟同步或硬件解码能力；且 `build/native/video/notices/` 已为 GPLv3（与主项目 GPL v3.0 兼容）。
   - **职责切分**：流畅连续动态播放走统一接口 **`IVideoPreviewPlayer`**；编辑器精确逐帧定格与最终导出封面直接复用已稳定的 **`LivePhotoBox.Native` 单帧提取**，确保画面与导出 100% 像素一致。
   - **Phase 0 PoC 验证顺序**：
     - **第一候选（优先验证）**：**`libmpv` + Avalonia `OpenGlControlBase`**（直接渲染进 Avalonia OpenGL 帧缓冲，无 Airspace 遮挡、内置 D3D11VA 硬解、自动处理 10-bit HDR/HLG/Dolby Vision 色调映射与 Display Matrix 旋转、高精度 A/V 同步与 `frame-step`）。
     - **第二备选（对比预案）**：**Windows Media Foundation (`IMFMediaEngine` / D3D11) + Avalonia `ICompositionImportedGpuImage`**（零第三方体积增量，但需评估缺失系统 HEVC 扩展/精简版 Windows 时的回退风险）。
     - **不优先路线**：不在 Libav 上从零自研实时 A/V 播放器配合 CPU `WriteableBitmap` 每帧拷贝（4K 60fps 内存带宽开销过大且长期 C++ 维护成本高）。
3. **编辑页与时间轴控件（三层解耦 + 三类帧分离）**：
   - **三层解耦**：① 纯 C# 时间轴数学与交互状态机（缩放、像素↔微秒换算、裁剪柄吸附、封面引脚命中测试，零 UI 依赖、全覆盖单测）→ ② 独立有界帧缩略图与音频波形缓存/预取服务 → ③ 轻薄的 Avalonia 控件。
   - **三类帧严格分离**（禁止沿用现行 `NativeTimelineProvider` 打开即抽取最多 300 张 `1280px` JPEG 写盘的重 IO 做法）：
     1. **时间轴胶片缩略图**：小尺寸（如 `160px`）按需/分段抽取并有界缓存；
     2. **画布逐帧拖动预览**：视口级别滑动窗口缓存，松手后精确对齐；
     3. **封面与导出帧**：直接走 `LivePhotoBox.Native` 原画质单帧提取。
   - **绘制策略**：优先使用标准 **`Control.Render(DrawingContext)` + 视口裁剪绘制**，仅在 Phase 5 实测超过 60fps 仍有渲染瓶颈时再下沉 `ICustomDrawOperation` / 裸 `SKCanvas`。

---

## 2. 技术栈与视觉设计基准（NuGet 实查锁定版）

### 2.1 技术选型清单（截至 2026-12-04 实查验证）
| 组件 | 选定版本 | 依据与兼容说明 |
| :--- | :--- | :--- |
| **目标框架（新 GUI）** | **`.NET 10 LTS`**（`net10.0-windows10.0.19041.0`） | `.NET 9` 已于 `2026-11-10` 停止支持（EOL）；`.NET 10 LTS` 支持至 `2028-11-14`，本机已安装 SDK `10.0.404`；与 `LivePhotoBox.Core` 同属 Windows TFM 可直接向后兼容引用，无 `NU1201`，且保留 MSIX 检测与 Windows Toast 互操作。 |
| **UI 核心框架** | **`Avalonia 12.2.1`**（`Avalonia.Desktop` / `Avalonia.Skia`） | 最新稳定主线，提供 GPU Backdrop、C# 13 属性源生成器与性能提升，且为 `FluentAvaloniaUI 3.x` 强制依赖底座。 |
| **主 UI 组件库** | **`FluentAvaloniaUI 3.1.0`** | NuGet 实查原生目标 `net10.0`，要求 `Avalonia >= 12.1.0`；完整提供 `NavigationView`、`ContentDialog`、`InfoBar`、`SettingsExpander` 等 Win11 复合控件。 |
| **图标库** | **`FluentIcons.Avalonia.Fluent 2.1.345`** + `FluentIcons.Avalonia 2.1.345` | NuGet 实查直接适配 `FluentAvaloniaUI >= 3.0.0` 与 `Avalonia >= 12.0.0`，符号名与现有 `FluentIcons.WinUI` 对齐。 |
| **MVVM 与工具库** | `CommunityToolkit.Mvvm 8.4.2`、`Markdig 1.6.0`（原生 `net10.0`）、`PhotoSauce.MagicScaler 0.15.0`、`PhotoSauce.NativeCodecs.Libheif` | 保持成熟栈；`Libheif` 沿用 `1.19.5-preview1` 并在 Phase 2 评估 `1.23.5-preview1`。 |

> **FluentAvalonia 依赖边界控制（应对单人维护 Bus Factor 风险）**：
> `FluentAvaloniaUI` 仅用于应用壳与复合骨架控件（窗口主题、`NavigationView`、`ContentDialog`、`InfoBar`、`SettingsExpander`）；所有页面色板、间距、卡片、紧凑按钮、自定义面板与时间轴全部基于自有 `DesignTokens.axaml` 与 Avalonia 原生控件，避免业务样式深度绑死在第三方私有模板内部实现上。

### 2.2 视觉设计基准（灵感参考 `edit-page-redesign-prototype.html`）
> **原则**：以 `c:\Users\LengxiQwQ\.gemini\antigravity\brain\763590d8-1ead-44f7-9dac-ce3c4fa3e8a9\edit-page-redesign-prototype.html` 为视觉方向参考——**精致、克制、紧凑高对比度的桌面工作台 Fluent / Mica 质感**。不机械逐像素硬复刻 HTML，而是顺应 `FluentAvaloniaUI` 与 Avalonia 布局习惯灵活落地。

- **设计 Token 基准参考**：
  - **浅色模式（Light Mica）**：背景 Mica `#F3F5F8` / Alt `#EAEFF5`，卡片 Surface `#FFFFFF`，次级底色 `#F8FAFC`，控件 `#FBFBFB`，边框 `#E2E6EC` / 控件边框 `#D1D5DB`，主文本 `#1B1B1B` / `#5C5C5C` / `#7A7A7A`，强调色 `#005FB8`，预览画布底色 `#F6F8FB`。
  - **深色模式（Dark Mica）**：背景 Mica `#202020` / Alt `#1A1A1A`，卡片 Surface `#2B2B2B`，次级底色 `#252525`，控件 `#323232`，边框 `#3A3A3A` / 控件边框 `#484848`，主文本 `#F3F3F3` / `#C5C5C5` / `#9A9A9A`，强调色 `#60CDFF`，预览画布底色 `#1C1C1C`。
  - **语义状态色板**：Info（蓝）、Success（绿）、Warning（琥珀黄）、Error（红）四套浅/深双模式横幅与徽标 Token。
- **质感细节**：清晰利落的 `1px` 分割与卡片描边、紧凑小圆角（`5px`–`6px`）、`12px` 工作台紧凑信息密度、底部带强调色指示条的分段切换控件（Segmented）、细窄轻量自定义滚动条。

---

## 3. 开工前 Git 安全门禁与旧版基线采集（阶段 -1：Pre-Flight）

> **阶段 -1 已完成状态（2026-12-04）**：
> 原 `master` 分支上的 30 个未提交修改已通过 `scripts/verify.ps1 -Scope Build -Configuration Debug` 与 `-Scope Fast -NoBuild`（Core `18/18` + CLI `5/5`）验证，随本总纲一并干净提交推送至 `origin/master`，并拉取只读备份分支 `backup/winui3-before-avalonia`（同步推送至 `origin`）。

**基线留存与待按需实测边界**：
1. **静态与分发包体基线**：已记录于 `.ai-tmp/workspace/avalonia-baseline/winui3-baseline.md`（含旧版 GUI 代码体量、Release 四端产物体积基线及 `designs/各个机型测试/` 真机样本清单）。
2. **交互运行时基线（待授权前台实测）**：遵照 `.ai/bootstrap.md` 不抢占用户桌面焦点边界，未擅自拉起前台 GUI 窗体；冷启动耗时、空载/百图滚动内存、视频起播与 Seek 延迟等交互运行时基线，将在后续用户授权前台测量或 Phase 6 对标前从 `backup/winui3-before-avalonia` Release 版同机采集。

> ⚠️ **纪律约束**：未经用户明确指令，AI 严禁擅自执行 `git commit`、`git push`、`git checkout --`、`git reset --hard` 或切换分支。

---

## 4. 分阶段执行计划与实时进度总表

### 4.1 实时进度总表

| 阶段 | 名称 | 核心交付物 | 当前状态 | 完成日期 / 备注 |
| :--- | :--- | :--- | :--- | :--- |
| **准备** | 制定总纲与独立技术审查修订 | `docs/Avalonia-UI重构总纲与分阶段计划.md`（审查修订终版） | ✅ 已完成 | 2026-12-04 已核查 NuGet/源码并落盘 |
| **阶段 -1** | 工作区验证、Git 备份与旧版基线 | 可编译验证 + 工作区干净 + 备份分支 + WinUI 3 基线快照 | ✅ 已完成 | 2026-12-04 Build/Fast 验证通过，已提交推送并建立 `backup/winui3-before-avalonia`；交互运行时基线待按需实测 |
| **Phase 0** | 脚手架、CI/构建解耦与视频 PoC | `.NET 10` `LivePhotoBox.Avalonia` + CI `10.0.x` + 版本/资源解耦 + `IVideoPreviewPlayer` PoC | ⏳ 待启动（下一阶段） | `libmpv`+GL 为首选 PoC，实测拍板播放方案 |
| **Phase 1** | 外壳、UI 服务、简单页 + 编辑布局 Spike | `MainWindow`/Mica/导航 + 4 基础页 + **轻量 EditPage 布局/DPI Spike** | ⬜ 未开始 | 提前暴露紧凑工作台样式与 DPI 风险 |
| **Phase 2** | 缩略图与通用媒体预览重写 | `BitmapLease` 有界 LRU + 零二次编码 + `PhotoViewer`/`LiveMediaPreview`/`LightboxPreview` | ⬜ 未开始 | 彻底取代旧 `ThumbnailService` |
| **Phase 3** | VM 去 WinUI 化 + 测试解耦 + SplitPage | 剥离共享 VM WinUI 依赖 + 14 个链接文件归位 + 批处理底座 + `SplitPage` | ⬜ 未开始 | 首张高频批处理工作台上线 |
| **Phase 4** | MergePage 与 RepairPage | 配对合成页 + 诊断修复页 + 回收站与安全导出反馈闭环 | ⬜ 未开始 | 完成全部批处理核心业务迁移 |
| **Phase 5** | EditPage 与 3 层 Skia 时间轴重写 | 3 层解耦时间轴 + 3 类帧分离 + 外部编辑/对比/导出/安全副本闭环 | ⬜ 未开始 | 对齐原型布局与交互手感 |
| **Phase 6** | 全量对标、Core 升 LTS、发版与旧版退场 | 同机对比报告 + 全仓升 `net10.0` + 打包/MSIX/许可证更新 + 下线旧工程 | ⬜ 未开始 | 更新 `docs/当前进度与上线清单.md` |

---

### 4.2 各阶段详细定义与退出标准

#### Phase 0：工程脚手架、CI/构建层最小解耦与视频播放 PoC
- **目标**：搭起 `.NET 10 LTS + Avalonia 12.2.1 + FluentAvaloniaUI 3.1.0` 骨架，理顺版本/CI 构建基线，并通过真机 PoC 彻底验证实况视频播放方案。
- **具体工作**：
  1. 新建 `LivePhotoBox.Avalonia`（`net10.0-windows10.0.19041.0`）纳入 `Live Photo Box.sln`，引用 `LivePhotoBox.Core`、`Avalonia 12.2.1`、`FluentAvaloniaUI 3.1.0`、`FluentIcons.Avalonia.Fluent 2.1.345`。
  2. 同步升级 `.github/workflows/build.yml` 中 `dotnet-version` 到 `10.0.x`（与 `global.json` `10.0.400` 对齐，保障新工程并入 `.sln` 后 CI 绿灯）。
  3. 执行最小构建层解耦：用根目录 `Directory.Build.props`（或 `Version.props`）统一版本号供 `Core` / `CLI` / `Avalonia` / `build-release.ps1` 共用；`LivePhotoBox.Core.csproj` 增加 `InternalsVisibleTo("LivePhotoBox.Avalonia")`；梳理多语言 `Strings/` 共享机制与 `.resw` → Avalonia i18n 转换脚本；落地 Light/Dark `DesignTokens.axaml`。
  4. 定义 `IVideoPreviewPlayer` 接口，优先构建 **`libmpv` + `OpenGlControlBase`** 播放 PoC（按需实现 Media Foundation D3D11 + `ICompositionImportedGpuImage` 对比）。使用 `designs/各个机型测试/` 中的 Apple / Huawei / Xiaomi 10-bit HDR 与竖屏样本实测。
- **明确不做**：不迁移任何业务页面；不重构 `ViewModels/`；暂不强升 `Core` / `CLI` / `Tests` 的 TFM；不修改任何媒体协议与转换逻辑。
- **退出验收标准**：
  - `scripts/verify.ps1 -Scope Build` 全方案编过；
  - 视频 PoC 实测覆盖起播、循环、Seek、音频同步、10-bit HDR 色彩与竖屏方向正常，且悬浮按钮/圆角/弹窗正常覆盖无 Airspace 遮挡；连续切视频 50 次无明显内存或句柄持续增长；
  - 记录冷启动、空闲内存、包体增量与 PoC 实测结论，向用户汇报并拍板最终视频后端。

#### Phase 1：应用外壳、基础 UI 服务、简单页面 + EditPage 布局 Spike
- **目标**：搭好可日常运行的主窗口外壳与基础设施，迁完 4 个轻量页面，并用一个轻量原型提前验证 `EditPage` 复杂工作区在 `FluentAvalonia` 下的可行性。
- **具体工作**：
  1. 实现 `MainWindow`：自定义标题栏（Win11 拖拽区/最小化最大化关闭/Snap Layouts 适配）、Mica/Acrylic 背景、可折叠 `NavigationView`、单实例唤醒、文件拖拽入口、浅色/深色主题与中/英文切换。
  2. 实现基础 UI 服务：`IUiDispatcher`、`IDialogService`、`IFilePickerService`（Avalonia `StorageProvider`）、`MarkdownRenderService`（`Markdig`）、`InstallChannelDetector`（保持 Store / InnoSetup / Scoop / Portable 四渠道一致）、`INotificationService`（脱离 WinAppSDK，使用轻量 Toast + 便携版应用内兜底）。
  3. 迁移 4 个简单页面及对应 VM：**`HomePage`**、**`HistoryPage`**、**`SettingsPage`**、**`AboutPage`**。
  4. **轻量 `EditPage` 工作台布局 Spike**：用 1 个真机占位样本 + 模拟时间轴条，验证中央预览区 + 可调宽度右侧检视面板 + 折叠目录抽屉 + 底部时间轴布局、紧凑 Token、浅深切换以及 `100%/125%/150%/200%` DPI 表现。
- **明确不做**：不接入批量大列表缩略图引擎；不迁移 `Split`/`Merge`/`Repair` 或真正接通编辑保存管线。
- **退出验收标准**：
  - 4 个页面交互、主题/语言即时切换、设置持久化、窗口位置状态记忆实测正常；
  - `EditPage` 布局 Spike 在不同窗口尺寸与 DPI 下无裁剪错位、无明显风格违和；
  - `LivePhotoBox.Avalonia` 零 `Microsoft.UI.Xaml` / `WinAppSDK` 引用。

#### Phase 2：重写缩略图与通用媒体预览引擎
- **目标**：彻底取代旧版 `ThumbnailService`，建成具备内存安全、高并发与零二次编码的缩略图和灯箱底座。
- **具体工作**：
  1. 按第 1.3 节规范重写缩略图引擎：`BitmapLease` 引用计数租约 + 字节容量有界 LRU 淘汰释放 + `MagicScaler`/`Libheif` 直出 BGRA32（去二次 JPEG 编码）+ Skia `DecodeToWidth` + 复合键 + Single-Flight 去重 + 静/动分级限流与代际取消。
  2. 重写通用预览组件：`PhotoViewer`（缩放、平移、EXIF 方向）、`LiveMediaPreview`（悬停/按键流畅播放实况）、`LightboxPreview`（大图灯箱、静/动切换、左右键快切，接入 Phase 0 定型的 `IVideoPreviewPlayer`）。
- **明确不做**：不修改批处理任务模型与业务逻辑；不开发 `EditPage` 真时间轴交互。
- **退出验收标准**：
  - 使用大批量（数百张）HEIC/JPG/MOV 混合样本测试快速滚动与灯箱连续快切 100 次，UI 无卡死，内存峰值受控并在释放/淘汰后回落，Windows GDI/User/Skia 句柄无泄漏；
  - 验证不同手机样本 EXIF 旋转与 SDR Tone-Mapped 预览观感一致。

#### Phase 3：共享批处理 VM 去 WinUI 化 + 测试链接解耦 + SplitPage
- **目标**：彻底解除共享代码与测试对旧 WinUI 目录的依赖，并交付首个核心批处理工作台。
- **具体工作**：
  1. 将 `Core.Tests` 通过 `<Compile Include>` 链接旧 `LivePhotoBox\` 的 13 个纯 C# 编排文件（及评估 `MagicScalerHeicThumbnailProvider`）归位到共享位置（`LivePhotoBox.Core` 或轻薄共享库），旧工程改为直接引用，彻底消除对旧目录的硬链接依赖。
  2. 清理 `WorkViewModelBase`、`SplitViewModel` 与相关任务 Model 中的 `Microsoft.UI.Xaml` 类型（`Visibility` → `bool`、`Brush` → 语义状态枚举、`DispatcherQueue` → `IUiDispatcher`、`ContentDialog` → `IDialogService`）。
  3. 实现批处理共用组件：`BatchDragOverlay`、虚拟化任务队列列表（接入 `BitmapLease`）、`BatchStatusFooter`、协议配置区、诊断详情弹窗。
  4. 完整迁移并实测 **`SplitPage`**（含灯箱预览、全目标协议重封装与兼容/失败提示）。
- **明确不做**：暂不迁移 `MergePage`、`RepairPage` 和 `EditPage`。
- **退出验收标准**：
  - `SplitPage` 覆盖常见单/双文件真机样本扫描、滚动、拆分导出全链路实测通过；
  - `scripts/verify.ps1 -Scope Fast` 与相关 Core/CLI 定向测试全绿。

#### Phase 4：MergePage 与 RepairPage 迁移
- **目标**：复用 Phase 3 批处理底座，完成剩余两个批处理工作台。
- **具体工作**：
  1. 剥离 `MergeViewModel`、`RepairViewModel` 及对应任务 Model 的 WinUI 依赖。
  2. 迁移 **`MergePage`**（配对状态视图、手动配对调整、设置页实验性双文件协议联动、导出结果反馈）。
  3. 迁移 **`RepairPage`**（诊断分级条目、批量修复、安全移动源文件至回收站等后处理闭环）。
- **明确不做**：暂不动 `EditPage` 核心功能实现。
- **退出验收标准**：
  - `MergePage` 与 `RepairPage` 覆盖真机单/双文件样本实测通过；
  - 绝不覆写原图、删除仅走回收站（且仅导出成功后执行）等安全红线验证通过。

#### Phase 5：EditPage 与 3 层 Skia 时间轴推倒重写
- **目标**：依据 `edit-page-redesign-prototype.html` 方向与 Phase 1 Spike 经验，交付高响应、架构干净的新版实况编辑器。
- **具体工作**：
  1. **三层解耦时间轴 + 三类帧分离**：
     - 纯 C# 时间轴数学与交互状态机（刻度缩放、微秒↔像素换算、裁剪柄吸附、封面引脚命中测试），配套完整单元测试；
     - 独立有界帧/波形缓存与按需预取服务（胶片带用 `160px` 小尺寸按需抽样，画布逐帧拖动用视口滑动窗口预览，封面导出走 Native 原画质单帧提取）；
     - 轻薄 Avalonia 控件（优先 `Control.Render(DrawingContext)` 视口裁剪绘制，必要时再视实测优化）。
  2. **完整 `EditPage` 工作区**：按需折叠目录队列抽屉、中央预览画布（动态播放/按住对比原封面/缩放/旋转镜像实时预览）、右侧紧凑检视面板（编辑 + 信息与属性 Tab）、外部编辑监听回写闭环、OPPO 原始封面基准、音量/移除音轨、目标协议导出与安全副本保存。
  3. 清理重构 `EditViewModel` / `EditViewModel.Draft` 对 WinUI 的依赖。
- **明确不做**：不改动 `LivePhotoBox.Native` 既有导出编码契约。
- **退出验收标准**：
  - 编辑器全部操作（播放/逐帧/改封面/裁剪/旋转/外部编辑回写/导出帧与视频/保存副本/撤销重做）覆盖真机样本实测通畅；
  - 时间轴纯 C# 状态机与数学单元测试全部通过；
  - 连续高频拖动时间轴裁剪柄与切换样本无卡顿与内存持续增长。

#### Phase 6：全量性能对标、Core 升 LTS、发版流水线更新与旧版退场
- **目标**：以阶段 -1 基线做同机量化验真，升级全仓至 `.NET 10 LTS`，完成打包交付与旧版退场。
- **具体工作**：
  1. **同机量化性能对标**：按第 5 节矩阵输出新旧版本完整对比报告。
  2. **全仓统一 `.NET 10 LTS`**：将 `LivePhotoBox.Core`、`LivePhotoBox.CLI`、`LivePhotoBox.Core.Tests`、`LivePhotoBox.CLI.Tests` 统一升级至 `net10.0-windows10.0.19041.0` 并通过回归验证。
  3. **更新发版与安装流水线**：
     - 改造 `scripts/packaging/build-release.ps1`（切向 `LivePhotoBox.Avalonia`，移除 WinAppSDK/AI 残留清理逻辑，统一从共享版本源读取版本号）、`scripts/packaging/setup.iss`（更新图标与文件清单）、CI 工作流与 `winget` 发布流程；
     - **Microsoft Store（MSIX）已确认为必留发布渠道**：需保留现有商店标识（`LengxiQwQ.58702A0DB398F` / `Package.StoreAssociation.xml`），通过独立 MSIX 打包工程（`.wapproj`）或 `makeappx` 工作流与便携版 zip、Inno Setup 安装器并行交付；
     - 核对四安装渠道检测、文件关联、单实例激活、新引入第三方组件许可证归档（如 `FluentAvalonia` MIT / `libmpv` 协议声明）以及无 Media Foundation 精简版 Windows 环境验证。
  4. **旧版退场**：获得用户明确签字批准后，归档/从 `.sln` 移除旧 `LivePhotoBox` WinUI 3 工程，并更新 `docs/当前进度与上线清单.md`。
- **退出验收标准**：
  - Release 打包产物与全量/定向验证门禁通过，同机对标报告满足预期；
  - 用户明确签字完成正式切换。

---

## 5. 性能量化对标体系与测试样本要求

> **原则**：不空口预设 Avalonia 必然更快或更省内存，所有收益必须由同机 Release 实测数据证明；测试媒体须覆盖 `designs/各个机型测试/` 中的 Apple、Samsung、OPPO、vivo、Huawei 真实设备样本（含 HEIC、10-bit HDR/HLG 及双文件配对）。

| 测量维度 | 阶段 -1（旧版基线） | 分阶段过程门禁 | Phase 6（最终全量对标） |
| :--- | :---: | :---: | :---: |
| **冷启动时间**（双击到首帧可交互） | ✅ 必测 | Phase 0 / 1 抽测 | ✅ 同机 5 次取中位数对比 |
| **空闲内存**（Private Working Set） | ✅ 必测 | Phase 0 / 1 抽测 | ✅ 对比 |
| **窗口缩放与页面切换流畅度** | ✅ 必测 | Phase 1 Spike 实操验收 | ✅ 对比 |
| **百图混合 HEIC/JPG 扫描与快速滚动**（峰值/回落内存） | ✅ 必测 | **Phase 2 硬门禁** | ✅ 对比 |
| **视频起播延迟、循环与 Seek 响应**（含 10-bit HDR） | ✅ 必测 | **Phase 0 PoC 硬门禁** | ✅ 对比 |
| **时间轴高频拖拽裁剪 & 缩放响应** | ✅ 必测 | **Phase 5 硬门禁** | ✅ 对比 |
| **长时间/连续切图 100 次内存与句柄稳定性** | ✅ 抽测 | **Phase 0 / 2 / 5 硬门禁** | ✅ 30 分钟混合压测 |
| **CPU / GPU 占用率**（播放与滚动时） | ✅ 抽测 | Phase 0 / 2 / 5 | ✅ 对比 |
| **分发包体积**（便携版 zip / 安装包 exe / MSIX） | ✅ 必测（可参考现有基线） | Phase 0 评估播放器增量 | ✅ 对比 |

---

## 6. 关键决策与待确认项追踪

### 6.1 已锁定决策
- **运行时与 UI 栈**：`.NET 10 LTS` + `Avalonia 12.2.1` + `FluentAvaloniaUI 3.1.0` + `FluentIcons.Avalonia.Fluent 2.1.345`（严格限制 `FluentAvalonia` 仅用于壳与复合控件，样式 Token 收口自有资源）。
- **视觉参考方向**：参照 `edit-page-redesign-prototype.html` 的紧凑 Fluent/Mica 工作台风格，顺应 `FluentAvaloniaUI` 灵活调整。
- **核心边界**：不动媒体协议转换逻辑与 `LivePhotoBox.Native` 既有稳定 C ABI，允许必要构建层/测试链接解耦；新旧工程并行，旧 WinUI 3 冻结新功能。
- **重做范围**：缩略图引擎（`BitmapLease` + 零二次编码）、视频预览播放器（`IVideoPreviewPlayer`）、编辑页与 3 层时间轴（3 类帧分离）推倒重写。
- **分发渠道**：确认继续支持 **Microsoft Store（MSIX）**，与便携版 zip、Inno Setup 安装器及 Scoop/winget 通道并存。
- **交付节奏**：阶段 -1 → Phase 0 ~ 6，每阶段完成更新总表并停下来向用户汇报确认。

### 6.2 待 PoC 实测后拍板项
1. **视频播放器最终后端**（Phase 0）：验证 `libmpv` + `OpenGlControlBase` 在 Avalonia 12.2.1 Windows 下的显卡/远程桌面兼容性、HDR 表现与包体增量，必要时对比 Media Foundation D3D11 + `ICompositionImportedGpuImage`。
2. **时间轴绘制下沉必要性**（Phase 5）：验证普通 `Control.Render(DrawingContext)` 是否已满足 60fps 交互流畅度。
3. **无 Media Foundation 精简版 Windows 表现**（Phase 6）：配合最终选定的播放器方案核验降级行为。

### 6.3 开工前确认门禁状态
- **阶段 -1 前置确认已全部清除**：① 工作区 30 项编辑页改动已验证并提交推送、`backup/winui3-before-avalonia` 备份分支已建立；② Microsoft Store（MSIX）已确认继续作为必留发行渠道。
- **当前门禁状态**：已具备启动 **Phase 0** 的全部条件，等待用户确认后即可进入 Phase 0 实施。
