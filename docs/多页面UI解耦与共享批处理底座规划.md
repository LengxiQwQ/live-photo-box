# 多页面 UI 解耦与共享批处理底座规划（Campaign 2）

## 1. 背景与目标

在完成 `EditPage` 模块化与 Win2D 重构（Campaign 1）后，其余 4 个核心页面仍存在单文件过长与跨页重复样式问题：

| 页面 | 当前 XAML 行数 | 当前 Code-Behind 行数 | 主要痛点 |
| :--- | ---: | ---: | :--- |
| `MergePage` | 1521 | 2122 | 内联 4 份重复样式（含 180 行滚动条）、顶部/左侧配置预览/右侧队列/底部状态全堆一处 |
| `SplitPage` | 1463 | 2081 | 与 `MergePage` 同构，重复样式与底部状态栏完全复制 |
| `RepairPage` | 770 | 1369 | 头部目录配置/统计栏/任务队列/底部状态/诊断提示耦合在一页 |
| `SettingsPage` | 1076 | 1131 | 8 个大区设置与调试工具全部平铺在单一 XAML 与 CS 中 |

Campaign 2 目标：
1. **先抽底座，消除重复**：把公共样式沉淀至 `Styles/CommonControls.xaml`，创建 `Controls/Batch/` 共享控件；
2. **四路零冲突并行拆解**：按功能区域将 4 个页面拆成清晰可维护的 `UserControl`，保持全部 `ViewModel` 契约、业务行为、`x:Uid` 和 `AutomationProperties.AutomationId` 100% 兼容；
3. **沉淀 WinUI 3 原生规范（衔接 Campaign 3 视觉精修）**：
   - 使用 `TextLineBounds="Tight"` 与光学居中，避免中文胶囊/徽标视觉下移；
   - 动态数字使用 `Typography.NumeralAlignment="Tabular"`，防止控件状态变化引起横向位移；
   - 全站精修（编辑页细节、时间轴封面标点防遮挡、WinUI 3 控件紧致度微调）统一安排在 Campaign 3 基于真机运行截图收口。

## 2. 分波执行方案

### Wave 0：共享批处理底座（串行）
- `LivePhotoBox/Styles/CommonControls.xaml`：沉淀 `SurfaceCardStyle`、`IconButtonStyle`、`TaskQueueItemStyle`、`StudioBadgeTextStyle`、`StudioTabularCounterTextStyle`（与已有 `AlwaysThickScrollBarStyle` 统一全局复用）。
- `LivePhotoBox/Controls/Batch/BatchStatusFooter.xaml/.cs`：替换三页重复的 105 行底部进度与统计面板。
- `LivePhotoBox/Controls/Batch/BatchDragOverlay.xaml/.cs`：替换三页重复的拖拽反馈覆盖层。

### Wave 1：四路并行拆解（严格文件隔离）
1. **MergePage** (`Views/MergePage.*` + `Controls/Merge/`):
   - `MergeTopBar`（顶部操作栏）
   - `MergeConfigPanel`（左侧配置与实时预览）
   - `MergeTaskQueuePanel`（右侧搜索/筛选/排序与任务队列）
2. **SplitPage** (`Views/SplitPage.*` + `Controls/Split/`):
   - `SplitTopBar`（顶部操作栏）
   - `SplitConfigPanel`（左侧配置与实时预览）
   - `SplitTaskQueuePanel`（右侧搜索/筛选/排序与任务队列）
3. **RepairPage** (`Views/RepairPage.*` + `Controls/Repair/`):
   - `RepairHeaderPanel`（目录配置折叠卡 + 统计栏与输出模式/扫描控制）
   - `RepairTaskQueuePanel`（工具栏筛选 + 配对双行任务列表 + 回到顶部 + 拖拽覆盖）
4. **SettingsPage** (`Views/SettingsPage.*` + `Controls/Settings/`):
   - `SettingsAppearanceSection`（外观与个性化、主页背景预览）
   - `SettingsWorkflowSection`（通用、视频转码、编辑、合成、显示修复）
   - `SettingsSystemSection`（通知与声音、示例内容、更新与版本）
   - `SettingsDebugSection`（应用日志、GitHub API Token、调试警示开关与并发设置）

### Wave 2：统一集成与验收（串行）
- `dotnet build LivePhotoBox/LivePhotoBox.csproj -p:Platform=x64 -v minimal` 零错误验证；
- UTF-8 静态扫描全部新增与修改 XAML 的 `x:Uid` 映射、`AutomationId` 保留与资源键引用；
- 运行官方 `scripts/verify.ps1` 验证套件确认无回归。
