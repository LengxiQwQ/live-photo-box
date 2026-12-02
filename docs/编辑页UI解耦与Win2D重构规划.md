# Live Photo Box 编辑页 UI 解耦与 Win2D 重构规划

> **状态**：已获用户授权执行（Campaign 1：全站样式底座 + `EditPage` 彻底重构）。
> **架构约束**：遵循 [`.ai/bootstrap.md`](../.ai/bootstrap.md) 全部红线——保留原生 WinUI 3 + Mica 质感（不引入 WebView）、`Source → Neutral → Target` 唯一主线不动、绝不覆写原文件、左侧主窗口 `NavigationView` 保持用户手动控制（不自动折叠/展开）。

---

## 1. 改造目标与核心决策

1. **彻底定位为「单张实况照片桌面精修工作台」**：
   - 从前后端彻底剥离左侧目录扫描、文件列表队列、排序筛选与批量缩略图调度器（`EditFileItem`、`ThumbnailScheduler` 及 `EditViewModel` 中全部队列代码）。
   - 保留单文件与双文件（`JPG/HEIC + MOV/MP4`）直接打开、任意位置拖放打开（有未保存草稿时弹确认）及一键关闭。
2. **统一全站轻量化 WinUI 3 样式底座**：
   - 新增 `LivePhotoBox/Styles/DesignTokens.xaml` 与 `LivePhotoBox/Styles/CommonControls.xaml` 并挂入 `App.xaml`。
   - 收敛字号阶梯（11px / 12px）、等宽数字时间码、透明悬停 Ghost 按钮、1px 极淡分割线、暗房中性画布底色、静默诊断徽标与 Flyout 样式，同时将重复拷贝的 `AlwaysThickScrollBarStyle` 抽至全局复用。
3. **统一诊断提示语言（告别大黄条）**：
   - 移除压在画布正上方的大号黄色 `DiagnosticInfoBar`。
   - 改为顶栏文件名旁的**静默状态小徽标**（琥珀色/绿色/红色），点击弹出原生 WinUI `Flyout` 查看详细原因与一键「快速修复」。
4. **纯原生桌面端高精度时间轴（Win2D）**：
   - 彻底移除旧版「胶片/经典」双模式及 4 层叠加 `Slider`/`Canvas`；同步清理设置页中已废弃的「时间轴模式」设置项。
   - 基于项目已引用的 `Microsoft.Graphics.Win2D` (`CanvasControl`) 实现单坐标系自绘时间轴：顶部时间刻度尺 + 封面菱形/圆点定位针 + 连续无缝胶片缩略图带 + 桌面纤细 `[ ]` 裁剪柄 + 底部音频波形轨 + 鼠标悬停预览虚线 + 贯穿全高细针播放头 + 滚轮/按钮缩放 + 右键原生 `MenuFlyout` 帧菜单 + 完整桌面快捷键。
5. **无框 3 Tab 检查器**：
   - 右栏宽度收敛为 `284px`，彻底移除“卡片套卡片”和 `HyperlinkButton` 堆砌，拆为 `剪辑` / `信息` / `输出` 3 个一屏不滚屏的轻量 Tab；拍摄日期与时间改为紧凑单行触发器点击弹出 `Flyout` 修改。

---

## 2. 分波次实施与多子代理分工矩阵

### Wave 0：串行打地基 & 冻结契约（主代理执行）
- **删除/清理队列与废弃项**：
  - 提取 `DisplayFileNameFormatter` 至 `LivePhotoBox/Helpers/DisplayFileNameFormatter.cs`。
  - 删除 `LivePhotoBox/Models/EditFileItem.cs`、`LivePhotoBox/Services/ThumbnailScheduler.cs`。
  - 更新 `LivePhotoBox/Services/ApplicationShutdown.cs` 移除 `ThumbnailScheduler.StopAsync()`。
  - 清理 `LivePhotoBox/Views/SettingsPage.xaml` / `SettingsPage.xaml.cs` / `SettingsViewModel.cs` 中废弃的时间轴双模式切换项。
  - 重构 `LivePhotoBox/ViewModels/EditViewModel.cs` 与 `EditViewModel.Draft.cs`：移除队列/双模式/旧底栏 Tab 遗留代码；新增 `OpenFilesAsync(IReadOnlyList<string>)`、3 Tab 状态属性、静默诊断小徽标属性、紧凑裁剪时长与日期时间摘要属性。
- **新建公共底座与时间轴纯数学层**：
  - `LivePhotoBox/Styles/DesignTokens.xaml`
  - `LivePhotoBox/Styles/CommonControls.xaml`
  - `LivePhotoBox/App.xaml`（合并上述两份字典）
  - `LivePhotoBox.Core/Models/DesktopTimelineMath.cs`（时间轴坐标映射、裁剪柄命中检测、刻度步长与缩放纯函数，供 Win2D 控件与 Core 单测共用）
- **Wave 0 退出门禁**：`dotnet build` 与 `Core` 单元测试通过，契约冻结。

### Wave 1：4 路零冲突并行开发（按难度分配子代理模型）

| 子代理 | 模型级别 | 独占文件边界（严禁越界修改） | 核心交付 |
|---|---|---|---|
| **Subagent A：时间轴工程师** | `pro` | `LivePhotoBox/Controls/Editor/EditTimelineControl.xaml`<br>`LivePhotoBox/Controls/Editor/EditTimelineControl.xaml.cs`<br>`tests/LivePhotoBox.Core.Tests/Editor/DesktopTimelineMathTests.cs` | Win2D 单坐标系桌面时间轴（刻度尺、连续胶片带、纤细 `[ ]` 裁剪柄、波形轨、悬停虚线、细针播放头、缩放、右键帧菜单）+ 纯逻辑单测 |
| **Subagent B：检查器工程师** | `inherit` | `LivePhotoBox/Controls/Editor/EditInspectorPanel.xaml`<br>`LivePhotoBox/Controls/Editor/EditInspectorPanel.xaml.cs` | 284px 无框 3 Tab 检查器（剪辑/信息/输出）、去卡片套卡片、Ghost 图标按钮、外部编辑监听胶囊、日期时间紧凑 Flyout |
| **Subagent C：画布舞台工程师** | `inherit` | `LivePhotoBox/Controls/Editor/EditStageCanvas.xaml`<br>`LivePhotoBox/Controls/Editor/EditStageCanvas.xaml.cs` | 无边框中性暗房画布、整合 `PhotoViewer`/`PureMediaViewer`/`CanvasTransformHost`、悬浮对比原图/缩放/最大化胶囊、单文件空态与拖放遮罩 |
| **Subagent D：顶栏与文案工程师** | `flash` | `LivePhotoBox/Controls/Editor/EditTopBar.xaml`<br>`LivePhotoBox/Controls/Editor/EditTopBar.xaml.cs`<br>`LivePhotoBox/Strings/zh-Hans/Resources.resw`<br>`LivePhotoBox/Strings/en-US/Resources.resw` | 44px 防撞车 3 列顶栏（打开文件、文件名与协议标签、静默诊断徽标+修复 Flyout、草稿计数、导出进度胶囊、撤销/重做、导出菜单、保存副本、关闭、面板开关）+ 增量中英文资源 |

### Wave 2：总装、联调与验证（主代理收口）
- 重写精简版 `LivePhotoBox/Views/EditPage.xaml`（目标 ~120 行）与 `LivePhotoBox/Views/EditPage.xaml.cs`（目标 ~400 行），组装 4 大子控件，接通草稿未保存确认、播放同步、纯视频模式与全套桌面快捷键（`Space` / `←` `→` / `Home` `End` / `I` `O` / `K` / `\` / `M` / `+` `-` `0` / `F11` `Esc` / `Ctrl+O` / `Ctrl+S` / `Ctrl+Shift+S` / `Ctrl+Z` / `Ctrl+Y` / `Ctrl+I`）。
- 执行 `dotnet build`（x64）与 `scripts/verify.ps1 -Scope Targeted -TestProject Core`，逐项代码审查并确认零死代码、零大黄条回流、零主导航栏干涉。

---

## 3. 后续展望（Campaign 2，待 Campaign 1 真机验收满意后启动）

- 抽离 `WorkViewModelBase` 批量页共用 UI 壳与共享滚动条样式替换；
- 并行派出 4 个子代理分别解耦瘦身 `MergePage`、`SplitPage`、`RepairPage`、`SettingsPage`。
