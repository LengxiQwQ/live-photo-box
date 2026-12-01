# 真机测试样本与复现规范（RealSample Corpus）

## 1. 样本边界与定位

- **真机源库**：`designs/各个机型测试/` 为项目唯一的只读真机测试样本库，收录各品牌手机实拍动图（Apple、Google/Redmi、Xiaomi、OPPO、一加、vivo、Samsung、HUAWEI、Honor 等）；媒体二进制因未授予公开再分发权限而不纳入 Git 源码控制。
- **测试夹具目录**：`tests/fixtures/realsamples/` 供 `Category=RealSamples` 的托管测试与 Native CTest 读取，文件清单与 SHA-256 校验基准由 [realsamples-manifest.json](../../tests/fixtures/realsamples-manifest.json) 定义（亦可由本地缓存通过 `scripts/testing/setup-test-fixtures.ps1` 校验）。
- **合成夹具**：`tests/fixtures/synthetic/谷歌自己合成的.heic` 随仓库跟踪，仅用于 `Category=SyntheticFixture` 测试。
- **只读铁律**：任何脚本、测试或人工验证均**禁止直接写入或修改** `designs/各个机型测试/`；所有运行中产生的副本或中间缓存必须落盘至 `.ai-tmp/cache/samples/`。

---

## 2. 本地测试夹具校验（`Category=RealSamples`）

从 `designs/各个机型测试/` 准备或校验 `tests/fixtures/realsamples/` 时，使用仓库内的 [setup-test-fixtures.ps1](../../scripts/testing/setup-test-fixtures.ps1)：

```powershell
# 从只读真机库校验并补齐本地 tests/fixtures/realsamples/
.\scripts\testing\setup-test-fixtures.ps1 -SourceDirectory .\designs\各个机型测试

# 仅核对现有 tests/fixtures/realsamples/ 完整性（文件数量、大小与 SHA-256）
.\scripts\testing\setup-test-fixtures.ps1 -VerifyOnly
```

若测试样本位于自定义路径，可设置 `LIVEPHOTOBOX_TEST_SAMPLES_DIR` 环境变量指向已校验目录，随后运行定向测试：

```powershell
dotnet test .\tests\LivePhotoBox.Core.Tests\LivePhotoBox.Core.Tests.csproj -c Release -p:Platform=x64 -p:SkipNativeBuild=true --filter 'Category=RealSamples'
dotnet test .\tests\LivePhotoBox.Core.Tests\LivePhotoBox.Core.Tests.csproj -c Release -p:Platform=x64 -p:SkipNativeBuild=true --filter 'Category=SyntheticFixture'
```

`Category=RealSamples` 用例禁止在缺样本时静默退回合成夹具或跳过。

---

## 3. 全机型全变体导出矩阵复现（Merge & Split）

使用 [export-all-variants-matrix.ps1](../../scripts/testing/export-all-variants-matrix.ps1) 对 `designs/各个机型测试/` 全部真机样本执行全目标协议导出与闭环校验：

```powershell
# 仅跑全部样本 × 全协议 merge --all-variants
.\scripts\testing\export-all-variants-matrix.ps1 -Configuration Release

# 同时跑 merge + split --all-variants 双向矩阵（先构建 Release CLI）
.\scripts\testing\export-all-variants-matrix.ps1 -IncludeSplitVariants -Configuration Release -Build
```

脚本执行行为：
1. 将 `designs/各个机型测试/` 只读同步至 `.ai-tmp/cache/samples/all-variants-matrix/`；
2. 自动配对双文件样本（如苹果 `.JPG/.HEIC + .MOV`、vivo 双文件 `.jpg + .mp4`）与单文件样本；
3. 按样本调用 `lpb.exe`（`--all-variants --json -y -w`），输出产物至 `.ai-tmp/workspace/split-merge/all-variants-matrix/outputs/`；
4. 生成机器可读 `results/summary.json` 与可视化矩阵报告 `results/report.md`（均位于 `.ai-tmp/` 下，不提交 Git）。
