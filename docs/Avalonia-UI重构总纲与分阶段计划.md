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
2. **实况照片视频预览播放器（已锁定纯 DirectX 11 零拷贝方案）**：
   - **架构定型（方案 1，经用户拍板 + Phase 0 实测验证）**：彻底移除 OpenGL（`OpenGlControlBase`）与 `111.63 MB` 第三方 `libmpv-2.dll`，采用 **纯 Direct3D 11 共享纹理零拷贝（Avalonia `ICompositionGpuInterop` + `CompositionDrawingSurface`） + 复用现有 `LivePhotoBox.Video.Libav.dll`（新增独立 `video_d3d11_player.cpp` / `video_player_abi.h`，`D3D11VA` 免费 GPU 硬解 + 自动 CPU 软解回退 + WASAPI 音频主时钟）**。
   - **依赖与合规**：动态加载系统 `d3d11.dll` / `dxgi.dll`（100% 通过 `generate-p5-r5-video-sidecar-identity.ps1` PE 导入白名单校验），零新增第三方付费扩展依赖（不依赖微软付费 HEVC 扩展），零新增包体体积。
   - **职责切分**：流畅连续动态播放走统一接口 **`IVideoPreviewPlayer`**（`NativeD3D11VideoPlayer`）；编辑器精确逐帧定格与最终导出封面继续复用已稳定的 **`LivePhotoBox.Native` 单帧提取**，确保画面与导出 100% 像素一致。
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
| **主 UI 组件库** | **`FluentAvaloniaUI 3.1.0`** | NuGet 实查原生目标 `net10.0`，要求 `Avalonia >= 12.1.0`；完整提供 `FANavigationView`、`FAContentDialog`、`FAInfoBar`、`FASettingsExpander` 等 Win11 复合控件（注意 3.x 版公开控件类已统一加 `FA` 前缀）。 |
| **图标库** | **`FluentIcons.Avalonia.Fluent 2.1.345`** + `FluentIcons.Avalonia 2.1.345` | NuGet 实查直接适配 `FluentAvaloniaUI >= 3.0.0` 与 `Avalonia >= 12.0.0`，符号名与现有 `FluentIcons.WinUI` 对齐。 |
| **MVVM 与工具库** | `CommunityToolkit.Mvvm 8.4.2`、`Markdig 1.6.0`（原生 `net10.0`）、`PhotoSauce.MagicScaler 0.15.0`、`PhotoSauce.NativeCodecs.Libheif` | 保持成熟栈；`Libheif` 沿用 `1.19.5-preview1` 并在 Phase 2 评估 `1.23.5-preview1`。 |

> **FluentAvalonia 依赖边界控制（应对单人维护 Bus Factor 风险）**：
> `FluentAvaloniaUI` 仅用于应用壳与复合骨架控件（窗口主题、`FANavigationView`、`FAContentDialog`、`FAInfoBar`、`FASettingsExpander`）；所有页面色板、间距、卡片、紧凑按钮、自定义面板与时间轴全部基于自有 `DesignTokens.axaml` 与 Avalonia 原生控件，避免业务样式深度绑死在第三方私有模板内部实现上。

### 2.2 视觉设计基准（灵感参考 `edit-page-redesign-prototype.html`）
> **原则**：`edit-page-redesign-prototype.html` **仅作为色板/圆角/紧凑高对比度 Fluent-Mica 视觉质感参考**（该 HTML 为早期草案，包含已废弃的目录队列、2 Tab 面板及胶片/经典模式）；**实际页面信息架构、三栏检查器（编辑 / 信息 / 输出）与交互布局必须以 `master` 最新 `LivePhotoBox/Controls/Editor/` 源码为唯一基准**，并顺应 `FluentAvaloniaUI` 与 Avalonia 布局习惯灵活落地。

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
| **Phase 0** | 脚手架、CI/构建解耦与纯 DX11 视频 PoC | `.NET 10` `LivePhotoBox.Avalonia` + CI `10.0.x` + 版本/资源解耦 + 纯 D3D11 `NativeD3D11VideoPlayer` PoC | ✅ 已验收 | 2026-12-04 纯 D3D11 + Libav `D3D11VA` + WASAPI 泵线程方案经用户实机体验确认通过 |
| **Phase 1** | 外壳、UI 服务、简单页 + 编辑布局 Spike | `MainWindow`/Mica/导航 + 基础 UI 服务 + 4 基础页 + **轻量 EditPage 布局/DPI Spike** | ✅ 已验收 | 2026-12-05 已完成并对齐最新 3-Tab `Controls/Editor/` 布局，用户验收通过进入 Phase 2 |
| **Phase 2** | 缩略图与通用媒体预览重写 | `BitmapLease` 有界 LRU + 零二次编码 + `PhotoViewer`/`LiveMediaPreview`/`LightboxPreview` | ✅ 已验收 | 2026-12-05 已完成 4 轮 `--ui-audit` 视觉审查整改、测试页独立迁至「预览测试」、根治切页自动播放及 BGR24 步长问题，经用户实机验收通过 |
| **Phase 3** | VM 去 WinUI 化 + 测试解耦 + SplitPage | 剥离共享 VM WinUI 依赖 + 14 个链接文件归位 + 批处理底座 + `SplitPage` | ✅ 已验收 | 2026-12-05 17 个纯 C# 共享文件归位 Core、`Core.Tests` 13 条旧链接清零、零 WinUI 批处理底座与完整 `SplitPage` 经用户验收通过 |
| **Phase 4** | MergePage 与 RepairPage | 配对合成页 + 诊断修复页 + 回收站与安全导出反馈闭环 | ✅ 已验收 | 2026-12-05 完成零 WinUI `MergeViewModel`/`RepairViewModel`、`MergePage`/`RepairPage` 全功能迁移，修复 Avalonia 12 自定义标题栏 `WindowDecorationProperties.ElementRole` 拖拽命中并通过实机验收 |
| **Phase 5** | EditPage 与 3 层 Skia 时间轴重写 | 3 层解耦时间轴 + 3 类帧分离 + 外部编辑/对比/导出/安全副本闭环 | ✅ 已验收 | 2026-12-05 完成完整 `EditPage` 工作台、3 层解耦时间轴与 `<100ms` 纯视频首帧早退，用户确认通过进入 Phase 6 |
| **Phase 6** | 全量对标、UI/UX 精修与旧版退场 | 同机对比报告 + 全仓升 `net10.0` + 打包/MSIX + **全站四阶段 UI/UX 精修终验** | ✅ 待整体终测 | 2026-12-05 完成 `.NET 10 LTS` 与四端打包；2026-12-06 完成全站四阶段桌面级 UI/UX 精修、窗口布局记忆、`100%/125%/150%` 多 DPI 审计与全工作台真机回归（磁盘 `LivePhotoBox/` 暂留待最终签字清理） |

---

### 4.2 各阶段详细定义与退出标准

#### Phase 0：工程脚手架、CI/构建层最小解耦与视频播放 PoC
- **目标**：搭起 `.NET 10 LTS + Avalonia 12.2.1 + FluentAvaloniaUI 3.1.0` 骨架，理顺版本/CI 构建基线，并通过真机 PoC 彻底验证实况视频播放方案。
- **具体工作**：
  1. 新建 `LivePhotoBox.Avalonia`（`net10.0-windows10.0.19041.0`）纳入 `Live Photo Box.sln`，引用 `LivePhotoBox.Core`、`Avalonia 12.2.1`、`FluentAvaloniaUI 3.1.0`、`FluentIcons.Avalonia.Fluent 2.1.345`。
  2. 同步升级 `.github/workflows/build.yml` 中 `dotnet-version` 到 `10.0.x`（与 `global.json` `10.0.400` 对齐，保障新工程并入 `.sln` 后 CI 绿灯）。
  3. 执行最小构建层解耦：用根目录 `Directory.Build.props`（或 `Version.props`）统一版本号供 `Core` / `CLI` / `Avalonia` / `build-release.ps1` 共用；`LivePhotoBox.Core.csproj` 增加 `InternalsVisibleTo("LivePhotoBox.Avalonia")`；梳理多语言 `Strings/` 共享机制与 `.resw` → Avalonia i18n 转换脚本；落地 Light/Dark `DesignTokens.axaml`。
  4. 定义 `IVideoPreviewPlayer` 接口，基于现有 `LivePhotoBox.Video.Libav.dll`（新增 `video_player_abi.h` / `video_d3d11_player.cpp`）+ Avalonia `ICompositionGpuInterop`（`CompositionDrawingSurface` + `D3D11TextureNtHandle`）实现纯 Direct3D 11 零拷贝播放 PoC（零 OpenGL、零 `libmpv`），使用 `designs/各个机型测试/` 中的 Apple / Huawei / Xiaomi 10-bit HDR 与竖屏样本实测。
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
  4. **轻量 `EditPage` 工作台布局 Spike**：以当前 `master` 最新 `LivePhotoBox/Controls/Editor/` 单张精修工作台为准（无目录队列抽屉、无胶片/经典模式切换）：40px 三列命令栏 + 暗房预览画布（挂载 Phase 0 `D3D11VideoControl`）+ 可调宽 **3 Tab 检查器（编辑 / 信息 / 输出）** + 底部一体化单坐标系时间轴，验证紧凑 Token、浅深切换与 DPI 表现。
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
- **目标**：以 `master` 最新 `LivePhotoBox/Controls/Editor/` 信息架构为基准、结合 `DesignTokens.axaml` 视觉质感与 Phase 1 Spike 经验，交付高响应、架构干净的新版实况编辑器。
- **具体工作**：
  1. **三层解耦时间轴 + 三类帧分离**：
     - 纯 C# 时间轴数学与交互状态机（刻度缩放、微秒↔像素换算、裁剪柄吸附、封面引脚命中测试），配套完整单元测试；
     - 独立有界帧/波形缓存与按需预取服务（胶片带用 `160px` 小尺寸按需抽样，画布逐帧拖动用视口滑动窗口预览，封面导出走 Native 原画质单帧提取）；
     - 轻薄 Avalonia 控件（优先 `Control.Render(DrawingContext)` 视口裁剪绘制，必要时再视实测优化）。
  2. **完整 `EditPage` 工作区**：严格对齐 `master` 最新 `Controls/Editor/` 单张精修工作台（无目录队列抽屉、无胶片/经典模式切换）：40px 三列命令栏（含静默诊断徽标与 Flyout）+ 中央暗房预览画布（动态播放/按住对比原图/缩放/旋转镜像实时预览）+ 可调宽 **3 Tab 右侧检查器（编辑 / 信息 / 输出）** + 底部一体化单坐标系时间轴（顶格/方格切换、外部编辑监听回写、OPPO 原始封面基准、音量/移除音轨、目标协议导出与安全副本保存）。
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
     - 核对四安装渠道检测、文件关联、单实例激活、新引入第三方组件许可证归档（如 `FluentAvalonia` MIT 等）以及无 Media Foundation 精简版 Windows 环境验证（验证 `D3D11VA` / 软解回退播放无系统扩展依赖）。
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
- **重做范围**：缩略图引擎（`BitmapLease` + 零二次编码）、纯 Direct3D 11 零拷贝视频预览播放器（`NativeD3D11VideoPlayer` + `LivePhotoBox.Video.Libav.dll` `D3D11VA`/软解兜底 + WASAPI 时钟，已锁定移除 OpenGL 与 `libmpv`）、编辑页与 3 层时间轴（3 类帧分离）推倒重写。
- **分发渠道**：确认继续支持 **Microsoft Store（MSIX）**，与便携版 zip、Inno Setup 安装器及 Scoop/winget 通道并存。
- **交付节奏**：阶段 -1 → Phase 0 ~ 6，每阶段完成更新总表并停下来向用户汇报确认。

### 6.2 待实测微调与后续验证项
1. **纯 Direct3D 11 `R8G8B8A8` + Ping-Pong `IDXGIKeyedMutex(0→0)` + GPU `VideoProcessor` + 音频 FIFO/预读 PoC（全部验证通过）**：
   - 修复内容：
     - 视频端：`DXGI_FORMAT_R8G8B8A8_UNORM + SHARED_KEYEDMUTEX(0→0)` Ping-Pong 双缓冲 + `vp_intermediate` `CopyResource` + `await imported.ImportCompleted`，视频呈现按单调 QPC 时钟推进。
     - 音频端：重构 `WasapiAudioSink` 为独立 COM 泵线程（8ms 节拍 + 60ms 预缓冲起播 + 相位连续线性重采样 + 10 秒软件 PCM FIFO），并在 `DecodeNextVideoFrameLocked` 加入压缩视频包预读队列（`pending_video_packets_`，确保音频队列始终超前 `>= 300ms` 且正确刷出 `adec_ctx` EOS 尾帧），消除粗粒度 MP4/MOV 分块引起的音频断续与欠载。
   - 最新实测（`run-107` Core `18/18`、CLI `5/5`；`--poc-headless` 6 真机全部 PASS，Open `69~1168 ms`，Exact Seek `46~166 ms`，50 次压测 Handles 稳定 `276` / PrivateMem `129.4 MB`；`--poc-d3d11-bench` 非静音真机 D3D11 离屏基准）：
     - `Apple MOV` (`1920x1440`, HEVC)：`PASS`，`GPU Blit = True`，跨设备独立 `ID3D11Device` 回读 `True (1024 px)`，音频 FIFO `sub 182398 / drop 0 / under 0`，非静音双时段连续播放 `27.8 / 28.4 fps`，`GetSharedSurface()` 500 次均值 `0.0029 ms`（最大 `0.8117 ms`），`pause 0 ms`；
     - `Huawei Mate80 HEIC` (`1440x1920`, 10-bit HDR, rot `90°`)：`PASS`，`GPU Blit = True`，跨设备独立 `ID3D11Device` 回读 `True (1024 px)`，音频 FIFO `sub 196606 / drop 0 / under 0`，非静音双时段连续播放 `29.1 / 29.3 fps`，`GetSharedSurface()` 500 次均值 `0.0007 ms`（最大 `0.0445 ms`），`pause 0 ms`。
   - 待用户启动新版 `LivePhotoBox.Avalonia.exe` 窗口目视与听觉复测确认音画顺滑后，即可启动 Phase 1。
2. **时间轴绘制下沉必要性**（Phase 5）：验证普通 `Control.Render(DrawingContext)` 是否已满足 60fps 交互流畅度。
3. **无 Media Foundation 精简版 Windows 表现**（Phase 6）：配合已内置的 `Libav` 软解回退核验播放与转码稳定性。

### 6.3 阶段门禁状态
- **阶段 -1、Phase 0、Phase 1 均已验收通过**：`backup/winui3-before-avalonia` 备份分支已建立；纯 DirectX 11 Ping-Pong + GPU `VideoProcessor` + WASAPI 泵线程播放方案已确认；`MainWindow`/Mica/导航、基础 UI 服务、4 基础页与对齐最新 3-Tab `Controls/Editor/` 的轻量 `EditPage` 布局 Spike 均已验收通过。
- **Phase 2 实现与门控已就绪（2026-12-05）**：
  - 缩略图与图像预览引擎彻底重写：`ThumbnailCacheKey`（复合键）、`BitmapLease`（引用计数 Active/Unpinned 双区）、`MediaImageDecoder`（标准 sRGB 无旋转图走 Skia `DecodeToWidth`，HEIC/旋转/广色域走 `MagicScaler + Libheif` 直出 BGRA32 → `WriteableBitmap` 零二次 JPEG 编码，视频首帧走 `NativeMediaService.TryExtractVideoFrameAsync`）、`ThumbnailCacheService`（160 MB 字节有界 LRU + 无竞态 Single-Flight + 静态 `4` / 视频 `2` 分级信号量 + `Generation` 代际取消）及 `LiveMediaSourceResolver`；
  - 三大通用预览组件全部重写并挂载：`PhotoViewer`（双缓冲无闪切、光标锚定滚轮缩放、边界夹持平移、双击 Fit↔100%）、`LiveMediaPreview`（`BitmapLease` 虚拟化安全复用 + 220ms 悬停/点击触发 Phase 0 D3D11 流畅播放实况）、`LightboxPreview`（挂载于 `MainWindow` 顶层，全屏暗房、静/动切换、纯视频 D3D11 播控、相邻预取、底部虚拟化胶片条与全套键盘/滚轮快切）；
  - 实测验证结果：`scripts/verify.ps1 -Scope Build -Configuration Debug`（6 工程 0 警告 0 错误）、`scripts/verify.ps1 -Scope Fast -Configuration Debug -NoBuild`（`run-113`：Core `18/18`、CLI `5/5`）、零 WinUI/WinAppSDK 审计（Source `0` / `project.assets.json` `0`）、`--smoke-ui` PASS、`--ui-audit` 4 轮全页离屏视觉审查与修复循环 PASS（`DeadButtons=0 / Overlaps=0 / Clipped=0`，覆盖浅/深色、900×600 窄屏及全屏灯箱实图）、`--bench-phase2` PASS（详见 `.ai-tmp/workspace/avalonia-phase2/phase2-bench-report.md`：43/43 真机样本 EXIF 方向一致且无花屏，Single-Flight 16× 去重 1 miss / 15 coalesced，300 项虚拟化滚动 `1 ms`，100 次 1920px 灯箱快切 `19.7 s`，内存 `84.8 → 198.5 → 118.8 MB` 受控回落，GDI `22 → 22` / USER `22 → 23` 无泄漏，Active 租约归零）。
  - *后续优化备注*：纯视频（`.mov/.mp4`）首帧当前复用 `ExtractVideoFrameV1` 会统计整段总帧数（单次约 4–8 秒）；Phase 5 实现 3 层时间轴按需抽帧服务时将补充单帧早退（early-exit）路径，把纯视频首帧缩略图加速至 `<100 ms`。
- **Phase 3 实现与门控已就绪（2026-12-05）**：
  - **测试链接解耦与纯 C# 归位**：将 `LivePhotoBox.Core.Tests` 原通过 `<Compile Include="..\..\LivePhotoBox\...">` 链接的 **13 个纯 C# 编排文件**（`BulkObservableCollection`、`CollectionViewUpdater`、`ScanCompletionSequence`、`ScanRequestQueue`、`UiBatchProcessor`、`FileNameFitCache`、`ScanFollowPolicy`、`RepairQueuePolicy`、`EditPreviewCoordinator`、`ImageFormatService`、`ExportSourcePreparation`、`EditExportMetadataPolicy`、`IThumbnailProvider`）以及 `ProgressBarState`、`DirectoryHelper`、`FileSizeFormatter`、`ProductOutcomePresentation` 共 **17 个零 WinUI 文件**直接归位到 `LivePhotoBox.Core`，彻底消除测试与新前端对旧 WinUI 目录的硬链接；仅对旧版 WinUI 遗留的 `MagicScalerHeicThumbnailProvider.cs` 保留单条显式回归测试链接（避免向 `Core`/`CLI` 污染 MagicScaler 依赖，Avalonia 侧已由 Phase 2 零二次编码 `MediaImageDecoder` 取代）；
  - **零 WinUI 批处理底座**：构建 `BatchWorkCoordinator`、`BatchWorkViewModelBase`、`BatchModels`（`BatchVisualSemantics`、`BatchSelectOption`、`ScanDiagnosticItem`、`SplitTaskItem`）及可复用控件 `BatchDragOverlay`、`BatchStatusFooter`、`BatchDiagnosticDialog`（供 Phase 4 `MergePage`/`RepairPage` 直接复用）；
  - **完整 `SplitPage` 业务迁移**：对齐最新 `master` `SplitPage` 全部功能（顶栏命令/帮助分步教程弹窗、左侧目录选择与匹配协议/输出协议/输出格式/自定义命名模板编辑与实时预览/覆盖与完成后移动或回收站配置、可拖拽 `GridSplitter`、右侧虚拟化队列接入 Phase 2 `LiveMediaPreview` + `BitmapLease` + 点击打开 `GlobalLightbox`、搜索/排序/升降序/状态筛选、可折叠扫描诊断面板、左替换/右追加拖拽、完整键盘快捷键、并发拆分与安全后处理管线）；
  - **实测验证结果**：`scripts/verify.ps1 -Scope Build -Configuration Debug`（6 工程全绿，`LivePhotoBox.Avalonia` `0 警告 0 错误`）、`scripts/verify.ps1 -Scope Fast -Configuration Debug -NoBuild`（`run-115`：Core `18/18`、CLI `5/5`）、零 WinUI/WinAppSDK 审计（Source `0` / `project.assets.json` `0`）、`--smoke-ui` PASS、`--verify-phase3` PASS（OPPO/vivo/Samsung HEIC/Huawei Mate80 HEIC/Xiaomi `5/5` 真实单文件样本全部成功拆出非空图片与视频，源文件 SHA-256 零修改）、`--ui-audit` 2 轮视觉自检闭环 PASS（`DeadButtons=0 / Overlaps=0 / Clipped=0`，覆盖空态、填充态、诊断展开态、深色模式与 900×600 窄屏）。
- **Phase 4 实现与门控已就绪（2026-12-05）**：
  - **零 WinUI 合成与修复模型及 VM**：新建 `MergeRepairModels.cs`（`MergeTaskItem`、`RepairFileEntryItem`、`RepairTaskItem`），实现零 WinUI 依赖的 `MergeViewModel` 与 `RepairViewModel`（完整复用 Phase 3 `BatchWorkViewModelBase` / `BatchWorkCoordinator` 互斥与生命周期管理）；
  - **完整 `MergePage` 迁移**：支持文件名 / Apple CID / vivo ID 自动配对扫描、目标协议选择与 `SettingsViewModel.IsExperimentalMergeDualFileEnabled` 实验性双文件协议实时联动、三星（`mpv2`/`mpv3`）与华为/荣耀（`Huawei v6`/`Honor v2`）子版本切换、`ProtocolFormatMatrix` 输出格式与提示、含 `{protocol}` 与 4 套预设的自定义命名模板及实时预览、5 维排序/搜索/状态筛选、双文件任务行（52×52 `LiveMediaPreview` + 照片/视频双文件名与大小 + 详情弹窗 + 独立定位/预览/删除）、可折叠诊断区、左替换/右追加拖拽、帮助分步教程弹窗、并发合成与仅在导出成功后执行的源文件移动/回收站安全后处理；
  - **完整 `RepairPage` 迁移**：支持可折叠目录配置卡片（源目录安全副本 vs 独立输出目录模式切换，绝不覆写原图）、6 项实时统计栏（总照片数/正常/异常/实况照片/单独照片/单独视频）、类型×状态复合筛选工具栏与重置、虚拟化配对/独立任务队列（跨行 48×48 `LiveMediaPreview` + File1/File2 独立定位/详情/打开输出/槽位删除）、修复前 `FAContentDialog` 选项确认弹窗（统计需重编码 JPEG 旋转 / HEIC / 缩略图 / 视频旋转数量）、并发图片/视频修复管线与事务日志登记、文件夹拖拽；
  - **实测验证结果**：`scripts/verify.ps1 -Scope Build -Configuration Debug`（全 6 工程全绿，`LivePhotoBox.Avalonia` `0 警告 0 错误`）、`scripts/verify.ps1 -Scope Fast -Configuration Debug -NoBuild`（`run-116`：Core `18/18`、CLI `5/5`）、零 WinUI/WinAppSDK 审计（Source `0` / `project.assets.json` `0`）、`--smoke-ui` PASS、`--verify-phase3` PASS（`5/5` 真机拆分回归全绿）、`--verify-phase4` PASS（实验性双文件开关联动 `off=6 / on=8`、苹果双文件合成经 Native `SourceInspector` 验真 `GoogleMotionPhotoV2` + `MotionVideoLen=4612537`、修复扫描/筛选/执行 `FailedEntries=0` 且副本与样本库 SHA-256 零覆写）、`--ui-audit` 2 轮视觉自检闭环 PASS（修正了 `MergePage_Status_Ready` 原始键、`RepairPage` 底栏未处理计数及 `900×600` 窄屏文件名列挤压问题，并新增 `<12px` 坍塌控件自动拦截；全页面含浅/深/填充/窄屏 `DeadButtons=0 / Overlaps=0 / Clipped=0`）。
- **Phase 5 实现与门控已就绪（2026-12-05）**：
  - **纯内存 Native 抽帧与 `<100 ms` 首帧早退**：在 `LivePhotoBox.Video.Libav.dll` 新增 3 个零写盘纯内存 C ABI（`lpb_video_probe_frame_timestamps`、`lpb_video_extract_frame_bgra32`、`lpb_video_extract_frame_batch_bgra32`，不触碰 `LivePhotoBox.Native.dll` 既有稳定 ABI、PE 导入白名单维持 `advapi32/kernel32/ncrypt/ole32`），直读 `moov` 流头、丢弃非视频轨并使用 Slice 多线程 + 32 字节行对齐/64 字节 SIMD 越界防护；`MediaImageDecoder.DecodeVideoFirstFrameAsync` 接入早退路径后，Apple `.MOV` 首帧缩略图从 4–8 秒压降至 **热解码 `74 ms`（冷启动 `278 ms`）**；同步在 `MediaImageDecoder` 为 `PhotoSauce.NativeCodecs.Libheif` 增加串行解码锁并补充 `TryProbeImageDimensions`（根治并发 HEIC 多桶解码堆破坏与信息页 HEIC 分辨率显示缺失）；
  - **3 层解耦时间轴 + 3 类帧分离**：
    - 第 1 层（纯 C# 状态机 `LivePhotoBox.Core/Models/TimelineInteractionStateMachine.cs`）：零 UI 依赖，覆盖锚点缩放、顶格/等比切换、视口裁剪与预取范围、滑动预览窗口、删帧合并与末帧保护、封面引脚命中测试、帧吸附裁剪区间及完整指针状态机，配套 `TimelineInteractionStateMachineTests`（`7/7` 通过）；
    - 第 2 层（`TimelineFrameCacheService`）：严格执行 3 类帧分离——160px 胶片带按需分段批抽（`32 MB` 有界 LRU，零临时 JPEG 写盘）、960px 画布逐帧拖动滑动窗口预览（`48 MB` 有界 LRU + 当前展示帧钉住防提前释放）、封面/导出帧直走 `LivePhotoBox.Native` 原画质单帧提取，并异步加载音频波形；
    - 第 3 层（`EditTimelineCanvas` + `EditTimelineControl`）：`Control.Render(DrawingContext)` 视口裁剪绘制标尺、胶片带、删帧红线/封面金星/原始封面引脚、`[ ]` 裁剪柄、波形条、幽灵光标与播放头，支持右键帧菜单及 `<760px` 窄屏自动紧凑工具栏；
  - **完整 `EditPage` 单张精修工作台与业务接通**：严格对齐 `master` 最新 `LivePhotoBox/Controls/Editor/` 布局（40px 三列命令栏 + 暗房双层 `PhotoViewer`/`D3D11VideoControl` 预览画布 + 可调宽 3 Tab 检查器「编辑/信息/输出」 + 底部时间轴）；彻底移除旧 `EditSpikeViewModel`；接通打开/双文件拖放/快捷真机样本、零自动播放（仅用户点击播放或按 Space 才启动播放）、切页返回自动恢复画布预览、按住对比原图、旋转 90°/水平镜像实时预览、裁剪起止点、删帧/定格/插帧/单帧及封面视频外部应用编辑监听自动回写、OPPO 原始封面基准、音频音量/移除音轨、拍摄时间与 GPS/相机型号隐私抹除、目标协议/格式矩阵、安全保存副本/另存为、导出当前帧/全部帧/视频、50 步撤销/重做及全套窗口快捷键；顺带修复 `MergeViewModel` 非三星协议误传 `SamsungTargetVariant.Mpv2` 的回归边界；
  - **实测验证结果**：`scripts/verify.ps1 -Scope Build -Configuration Debug`（全 6 工程全绿，`LivePhotoBox.Avalonia` `0 警告 0 错误`）、`scripts/verify.ps1 -Scope Fast -Configuration Debug -NoBuild`（`run-117`：Core `18/18`、CLI `5/5`）、`TimelineInteractionStateMachineTests`（`7/7` 通过）、零 WinUI/WinAppSDK 审计（Source `0` / `project.assets.json` `0`）、`--smoke-ui` PASS（含真实 Win32 `WM_NCHITTEST`）、`--verify-phase3` PASS（`5/5` 真机拆分）、`--verify-phase4` PASS（Merge + Repair + Native 验真）、`--verify-phase5` PASS（详见 `.ai-tmp/workspace/avalonia-phase5/phase5-verify-report.md`：纯视频首帧早退 `74 ms < 100 ms`，OPPO/华为 Mate80 HEIC/苹果双文件/独立视频 4 类样本打开零自动播放且 3 层缓存受控，OPPO 换封面副本与华为裁剪+旋转+镜像+删帧+静音+隐私抹除副本均通过 Native `SourceInspector` 验真，导出单帧/视频通过，15 次切样 + 124 次拖动耗时 `17.85 s`、内存 `390.7 → 峰值 438.9 → 关闭回落 175.0 MB` 且缓存清零，样本库 SHA-256 零修改）、`--ui-audit` 多轮肉眼审图闭环 PASS（覆盖 `EditPage` 空态、真实样本 3 Tab、裁剪+删帧叠加态、深色模式与 `900×600` 窄屏，`DeadButtons=0 / Overlaps=0 / Clipped=0`）。
- **Phase 6 实现、全仓 `.NET 10 LTS` 升级与 Release 量化对标已完成（2026-12-05）**：
  - **临时入口清理与资产/资源彻底独立**：移除临时「预览测试」（`NavPreviewLabItem` / `Phase2PreviewGalleryPage`），将图标/横幅/教程/致谢/赞助图迁入 `LivePhotoBox.Avalonia/Assets/`（并设置 `<ApplicationIcon>`）、将英文默认资源迁入 `LivePhotoBox.Core/Strings/en-US/Resources.resw`，所有工程版本号统一由根目录 `Directory.Build.props`（`<LivePhotoBoxVersion>2.2.2.0</LivePhotoBoxVersion>`）单一驱动；
  - **全仓统一 `.NET 10 LTS` & 解决方案退场旧 WinUI 3**：`LivePhotoBox.Core`、`LivePhotoBox.CLI`、`LivePhotoBox.Core.Tests`、`LivePhotoBox.CLI.Tests` 与 `LivePhotoBox.Avalonia` 全部统一至 `net10.0-windows10.0.19041.0`；旧版 WinUI 3 `LivePhotoBox` 已从 `Live Photo Box.sln`、CodeQL CI 与打包链路中移除（磁盘 `LivePhotoBox/` 目录与只读分支 `backup/winui3-before-avalonia` 暂留作最终签字前安全兜底）；
  - **四端发版流水线、MSIX 与许可证归档**：重写 `scripts/packaging/build-release.ps1`、`build-dev.ps1`、`build-cli-release.ps1`、`setup.iss`、`codeql.yml`、`build.yml`，新增 `THIRD-PARTY-NOTICES.md`、`packaging/msix/AppxManifest.xml` + `Package.StoreAssociation.xml` 与 `scripts/packaging/build-msix.ps1`（完整保留 Microsoft Store 商店标识 `LengxiQwQ.58702A0DB398F` 与 `AppId`）；
  - **Release 四端包体实测对标（`.ai-tmp/workspace/packaging/phase6-release/`，对比 2026-12-02 WinUI 3 基线）**：
    - CLI zip：`48.85 MB` → **`48.40 MB`**（`-0.9%`）
    - 便携版 zip：`91.33 MB` → **`73.30 MB`**（**`-18.03 MB / -19.7%`**）
    - Inno Setup 安装包 exe：`69.07 MB` → **`57.66 MB`**（**`-11.41 MB / -16.5%`**）
    - Microsoft Store MSIX：`109.67 MB` → **`76.21 MB`**（**`-33.46 MB / -30.5%`**）
    - 归档合规审计：CLI / Portable / MSIX 全部 `0` `Magick*`、`0` `TestHarness`、`0` `Microsoft.UI.Xaml/WindowsAppRuntime`、`0` `libmpv`，均含 `THIRD-PARTY-NOTICES.md`，且 `LivePhotoBox.Native.dll` (`D6AAD8CCC08F`) 与 `LivePhotoBox.Video.Libav.dll` (`762C85DC7A86`) SHA-256 三端 100% 一致；
  - **Release 量化性能与无 Media Foundation 软解回退验真（详见 `.ai-tmp/workspace/avalonia-phase6/phase6-benchmark-report.md`）**：
    - 5 次冷启动中位数：**`2,235.4 ms`**（稳态 `2193~2312 ms`），空闲内存 Working Set **`303.1 MB`** / Private **`197.2 MB`**；
    - 无 Media Foundation 纯软解回退（`LPB_VIDEO_PLAYER_FORCE_SW=1`，PE 导入白名单仅 `advapi32/kernel32/ncrypt/ole32`）：`Apple MOV`（Open `407 ms` / Seek `98 ms`）与华为 `10-bit HDR`（Open `412 ms` / Seek `97 ms`）跨设备 D3D11 像素回读均 `PASS (1024 px)`、`DroppedFrames=0`；
    - 300 项混合 HEIC/JPG/MOV 虚拟化滚动（含 43 样本冷解）`3,700 ms`，100 次 1920px 灯箱快切内存 `318.0 → 清理回落 183.5 MB`、GDI `22 → 22` / USER `26 → 21` 零泄漏；纯视频首帧早退 **`75 ms`**，100 次时间轴拖动+裁剪预览 **`5 ms`（`0.05 ms/次`）**，4 渠道 `InstallChannelDetector` 全通过；
    - Release 全门禁：`Scope Build (Release/Debug)`、`Scope Fast (Release net10.0)`、`TimelineInteractionStateMachineTests (7/7, 31 ms)`、零 WinUI 审计（`0/0`）、Release `--smoke-ui` / `--verify-phase3` / `--verify-phase4` / `--verify-phase5`（15 次切样 124 次拖动提速至 `6.04 s`）与 `--ui-audit`（`DeadButtons=0 / Overlaps=0 / Clipped=0`）全绿。
- **2026-12-06 全站桌面级 UI/UX 四阶段精修与全链路回归闭环**：
  - **阶段 1（设计系统与排版底座清源）**：独立隔离 `LpbButtonControlTheme` / `LpbToggleButtonControlTheme` / `LpbRadioButtonControlTheme` / `LpbGridSplitterControlTheme`（根除 `FluentAvalonia` 隐式模板悬停灰底穿透），引入 `LpbRenderAssist` 在不透明卡片与弹窗开启 `SubpixelAntialias` 亚像素清晰文本渲染与基线对齐，清零全站 `.5px` 半像素字号与网页式 `Cursor="Hand"`，启用现代自动隐藏滚动条；
  - **阶段 2（窗口布局记忆与克制桌面动效）**：新建 `WindowLayoutMemoryService` + `DualModeSplitterPersistence`，清除遗留 `MainWindow_X/Y = -32000` 最小化污染，对齐原版启动居中、Win32 `WINDOWPLACEMENT` 还原态宽高/最大化记忆、`<1008px` 窄窗导航自动收起以及拆分/合成/编辑三页窗口态与全屏态双档分栏比例记忆，还原纯净无干扰标题栏与 `145ms` 切页微上浮过渡；
  - **阶段 3 & 阶段 4（核心工作台精修与外围页去工程化）**：编辑页修改态动态点亮「保存副本」、隐藏调试真机样张入口；修复页三层堆叠顶栏整合瘦身并与拆分/合成页拉齐；灯箱展示用户可读元数据（分辨率/格式/体积/LIVE）、`140ms` 开合微缩放过渡并支持点击画面四周空白处直接关闭；历史页过滤临时中转路径重塑为时间线卡片；对齐设置页全列图标轴线并升级 Markdown 弹窗阅读框与连续分割线去重；
  - **全门禁回归结果**：`verify.ps1 -Scope Build`（0 警告 0 错误）、`-Scope Fast`（Core `18/18`、CLI `5/5`）、`SourceInspectorRoutingRegressionTests + Thumbnail + TimelineInteractionStateMachineTests`（`13/13`）、`--smoke-ui`（含纯净标题栏 `WM_NCHITTEST`、窗口记忆、扫描主按钮与灯箱黑边点击关闭断言）、`--ui-audit`（覆盖浅/深色、窄窗、`100%/125%/150%` 三档 DPI 与 Markdown 弹窗，`DeadButtons=0 / Overlaps=0 / Clipped=0 / HoverBleeds=0 / StaticViolations=0`）以及 `--verify-phase3`（5/5 真机拆分）、`--verify-phase4`（合成+修复+Native 验真）、`--verify-phase5`（编辑页换封面/裁剪/旋转/镜像/静音/隐私抹除+124 次拖动压测）全部通过；
  - **2026-12-06 旧版目录彻底零耦合与最新四端 Release 重打包终验**：
    - **全链路零旧版耦合**：`CMakeLists.txt` 与 `scripts/native/native-build-state.ps1` 切换为直接读取 `Directory.Build.props`（彻底脱离 `LivePhotoBox/Package.appxmanifest`），`LivePhotoBox.Core.Tests` / `LivePhotoBox.CLI.Tests` 清零旧版 `LivePhotoBox/` 源码与 `Tools/` 链接并将 `SourceInspectorRoutingRegressionTests` 全面迁移守护 `LivePhotoBox.Avalonia`，`sync-i18n.ps1`（`1993` 键双语零差异）、`Generate-AppIcons.ps1` 与 `update-project-overview.ps1` 全部对齐新结构，`build-release.ps1` / `build-dev.ps1` 增加独立中间 `_gui_build_bin` 防本机运行锁冲突；
    - **最新四端 Release 成品（`.ai-tmp/workspace/packaging/phase6-release/`，含全部 2026-12-06 UI 精修）**：CLI zip **`50.10 MB`**、便携版 zip **`75.57 MB`**、Inno Setup 安装包 exe **`57.70 MB`**、Microsoft Store MSIX **`76.26 MB`**（`LengxiQwQ.58702A0DB398F v2.2.2.0`），全部 `0` `Magick*`、`0` `TestHarness`、`0` `Microsoft.UI.Xaml/WindowsAppRuntime`、`0` `libmpv`，均含 `THIRD-PARTY-NOTICES.md`，且 `LivePhotoBox.Native.dll` (`5F2DDBCA9FEE`) 与 `LivePhotoBox.Video.Libav.dll` (`DAA98FA3AE6F`) SHA-256 三端 100% 一致；
    - **独立解压最新 Release 便携包实测基准（`.ai-tmp/workspace/avalonia-phase6/phase6-benchmark-report.md`）**：5 次冷启动中位数 **`2,252.7 ms`**（`2238.6~2282.0 ms`）、空闲 Working Set **`295.6 MB`** / Private **`191.0 MB`**、300 项混合虚拟化滚动 **`2,791 ms`**、100 次 1920px 灯箱快切内存 `304.6 → 清理回落 178.9 MB`（GDI `22→22` / USER `25→21` 零泄漏）、纯视频首帧早退 **`72 ms`**、100 次时间轴拖动+裁剪 **`2 ms`（`0.02 ms/次`）**、无 Media Foundation 软解回退 `Apple MOV` 与华为 `10-bit HDR` 全部 PASS，Release `--smoke-ui` 与 `--ui-audit` 全绿。
- **当前状态**：**Phase 0 ~ Phase 6 + 全站桌面级 UI/UX 精修 + 旧版目录零耦合清源 + 最新四端 Release 重打包终验已 100% 完成**；仅剩不可逆动作（物理删除磁盘遗留 `LivePhotoBox/` 目录、输出至正式 `publish/` 或执行 Git 提交推送）待用户明确指令。
