# Windows x64 构建与调试

正式构建入口是根目录的 Visual Studio 解决方案。解决方案和独立托管项目都由 Core 调用 CMake 准备 Native，避免并行构建重复争用 Native 锁。Native 工程保留在解决方案内供编辑、调试和单独构建。不要手工添加第三方库或维护另一份 C++ 编译清单。

GitHub Actions 在普通代码推送时检查 Release x64 解决方案构建并运行 CodeQL。需要较广的 Core/CLI 回归时，可手动运行 Build & Release 并选择 Full。正式版本标签执行 Release 验证，随后打包并创建草稿。仅修改普通文档会跳过构建工作流。

## CI 触发与提交标记

三个推送工作流各管一块：`build.yml`（软件构建验证；`v*` 标签时打包发布）、`codeql.yml`（安全扫描）、`deploy-web.yml`（官网构建并部署到 Cloudflare Pages / GitHub Pages）。

**第一层：路径过滤（自动生效）**
- 只改 `docs/**`、`*.md`、`screenshots/**`：三个都不跑。
- 只改 `web/**`：只跑网页部署，软件构建和 CodeQL 不会触发。
- 改了 `LivePhotoBox/Assets/Strings/**`、`Icons/AppIcon-full.png`、`Banners/**`：软件和网页都会触发，因为官网复用这些资源。

**第二层：提交信息标记（手动选择）**。写在本次推送的最后一个提交（head commit）里，不区分大小写：

| 标记 | 效果 |
|---|---|
| `[skip ci]` | GitHub 内置：本次推送不跑任何工作流 |
| `[web only]` 或 `[skip app]` | 跳过软件构建验证和 CodeQL；只对普通分支推送生效，`v*` 标签发版时忽略 |
| `[app only]` 或 `[skip web]` | 跳过官网构建与部署 |
| `[skip codeql]` | 只跳过 CodeQL |
| `[skip verify]` | 跳过构建验证门禁和 CodeQL（标签发版时直接打包） |

手动在 Actions 页面触发（workflow_dispatch）的运行不受标记影响。

**提交推送时怎么选**（Agent 必须遵守）：
1. 先用 `git diff --stat origin/master..HEAD` 看本次推送的全部改动，按实际改动选择，不按"这次主要在做什么"来猜。
2. 只改了 `web/**`（及文档）：路径过滤已经会跳过软件 CI，可以不加标记；如果同时改了上面那些共享资源，但这次只想更新官网，就加 `[web only]`。
3. 只改了软件代码（及文档），没有改网页：加 `[app only]`。
4. 软件代码（`LivePhotoBox*/`、`tests/`、`scripts/`、`build/`、`CMakeLists.txt`、`vcpkg.json` 等）有任何改动时，禁止加 `[web only]`、`[skip app]`、`[skip verify]` 或 `[skip ci]` 来跳过软件 CI。
5. 一次推送包含多个提交时，标记必须放在最后一个提交里；分组提交时，把决定标记的那个提交排在最后。
6. 提交信息里不要顺带写出带方括号的标记原文（比如在正文里解释用法），否则会被误判为开关。
7. 推送后用 `gh run list --limit 6` 确认触发的工作流与预期一致。

## 开发环境

- Visual Studio 2022/2026 的 .NET 桌面、Windows/WinUI 与 C++ x64 工作负载，以及项目声明的 Windows SDK。实际已验证的安装版本见本次构建报告，不能将工具选择兼容性当成每个 VS 版本均已实测。
- `global.json` 指定的 .NET SDK；目标运行时仍以各项目声明为准。
- Visual Studio 自带 CMake、vcpkg、MSVC；Release 视频依赖编译还使用 Python 3.9+、Git，以及由 vcpkg 恢复的 MSYS2/NASM。Python 仅参与构建，不随产品打包。
- 首次恢复第三方依赖需要联网并耗时较长；固定版本和源码哈希不随本机缓存改变。

## 使用

在 Visual Studio 打开 `Live Photo Box.sln`，选择 x64、Debug 或 Release，生成解决方案，以 GUI 为启动项目，选择 `Unpackaged` 配置按 F5 运行。该配置已启用 C#/Native 混合调试，不需要为普通本地运行部署 MSIX。已有 `.csproj.user` 可能记住旧的 Package 选择，需要在 VS 中改选一次。Native 调试加载当前配置的 PDB。

Debug 与 Release 的产品构建均带完整的现有视频运行库和许可证。视频依赖按固定的静态 Release 配方恢复，两种配置共用依赖缓存；视频 DLL 自身使用与该依赖一致的静态运行库，Debug 主 Native 仍保留自己的调试运行库和符号。测试专用 Native 与产品输出隔离。

命令行的等价入口是 Visual Studio 的 MSBuild：`MSBuild.exe "Live Photo Box.sln" /restore /t:Build /m /p:Configuration=Debug /p:Platform=x64`。改为 Release 构建发布配置；使用 `/t:Rebuild` 重新生成。

单独 `dotnet build` GUI 或 CLI 会自动准备 Native。`scripts/verify.ps1` 的五个 `-Scope` 口径与 [测试执行与保留规则](测试执行与保留规则.md) 保持一致：
- `Build`（默认）：用 Visual Studio MSBuild 恢复并构建公共解决方案（Native + GUI + CLI + 测试工程），不执行测试；
- `Fast`：不构建 GUI，仅对 `Core.Tests` / `CLI.Tests` 运行小范围冒烟子集（支持 `-NoBuild`）；
- `Targeted`：必选 `-TestFilter`，按 `-TestProject Core|CLI|Both` 定向运行（匹配 0 项即失败，支持 `-NoBuild`）；
- `Full`：先构建完整解决方案一次，再以 `--no-build` 运行 `Core.Tests` 与 `CLI.Tests` 较广回归（需显式 `-AllowBroadTests`；CI 自动排除 `RealSamples`/`DerivedRealSamples`/`Extended`）；
- `Release`：包含 `Full` 的全部构建与托管测试，并额外执行 `scripts/testing/run-cli-integration-test.py --phases split`（仅校验 split，不证明全部合成协议、编辑/修复或真机验收；CI 无私有样本时跳过该集成步，本地发版需带 `designs/各个机型测试/` 完整运行）。

日常完整单元验证优先只构建受影响项目，并用 `-Scope Targeted` 或正式 CLI 检查真实成品；测试 scope 须显式选择，已有 CI 显式选择不受默认值调整影响。

`SkipNativeBuild=true` 仅用于调用者已完成 Native 的流程，并核验本次源码、工具链、配置及产物身份；不是缺少运行库或跳过错误的开关。不要将它作为 IDE 构建必须手工设置的条件。

## 文件位置

- 正式规则和固定输入：根 CMake、`build/native/`、`scripts/native/`；源码包、补丁和许可证是版本化输入。
- 可恢复生成物：`artifacts/build/`（中间文件）、`artifacts/deps/`（依赖）、`artifacts/cache/`（缓存）。CMake 生成工程不跨 checkout 缓存。
- 产品 Native：`artifacts/native/<配置>/win-x64/`；测试 DLL 位于单独的 TestHarness 目录。
- AI 测试材料仍在 `.ai-tmp`；正常构建不读取它。不要把历史阶段目录、旧绝对路径或目录链接作为依赖修复方法。

编译失败即失败，不能用输出目录中已有 exe 判断成功。未提交或未推送的本地结果不代表远程 CI 已通过；编译通过也不代表协议、手机或整个产品验收完成。
