# LivePhotoBox Release Build — 编译 + 打包 3 个产物: 便携版 zip + CLI zip + 安装包
# 用法: powershell -ExecutionPolicy Bypass -File scripts/packaging/build-release.ps1
#       powershell -ExecutionPolicy Bypass -File scripts/packaging/build-release.ps1 -CI  (GitHub Actions)
#       powershell -ExecutionPolicy Bypass -File scripts/packaging/build-release.ps1 -CI -OutputRoot .ai-tmp\workspace\packaging\wave5c-release-check

param(
    [switch]$CI,
    [string]$OutputRoot = 'publish'
)

# ── zip 完整性辅助函数 ──────────────────────────────────────────
# 注意：Windows PowerShell 5.1 的 Compress-Archive 对「刚写入 / 仍被杀软扫描」的文件
# 会静默丢弃（不报错、无警告）。打包后校验必需文件都在，缺失则自动重试，仍失败则报错退出。
function Invoke-ReliableZip {
    param(
        [string]$SourceDir,
        [string]$ZipPath,
        [string[]]$RequiredNames,
        [switch]$CI
    )
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zipDirectory = Split-Path -Parent $ZipPath
    $zipBaseName = [System.IO.Path]::GetFileNameWithoutExtension($ZipPath)
    $temporaryZipPath = Join-Path $zipDirectory ('.{0}.{1}.{2}.tmp.zip' -f $zipBaseName, $PID, [guid]::NewGuid().ToString('N'))
    try {
        $attempts = 0
        do {
            $attempts++
            Compress-Archive -Path "$SourceDir\*" -DestinationPath $temporaryZipPath -Force -ErrorAction Stop
            if (-not (Test-Path -LiteralPath $temporaryZipPath -PathType Leaf)) {
                throw "Compress-Archive did not produce the temporary ZIP: $temporaryZipPath"
            }
            $z = [System.IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $temporaryZipPath).Path)
            try {
                $names = @($z.Entries | ForEach-Object { $_.Name })
            }
            finally {
                $z.Dispose()
            }
            $missing = @($RequiredNames | Where-Object { $_ -notin $names })
            if ($missing.Count -eq 0) {
                Move-Item -LiteralPath $temporaryZipPath -Destination $ZipPath -Force -ErrorAction Stop
                if (-not (Test-Path -LiteralPath $ZipPath -PathType Leaf)) {
                    throw "Verified ZIP was not installed at the requested path: $ZipPath"
                }
                return
            }
            Write-Host "       WARN: zip 缺失必需文件 ($($missing -join ', '))，第 $attempts 次重试..." -ForegroundColor DarkYellow
            Start-Sleep -Milliseconds 500
        } while ($attempts -lt 3)
        throw "BUILD FAILED - 重试 3 次后 zip 仍缺失: $($missing -join ', ')"
    }
    catch {
        if (-not $CI) { pause }
        throw
    }
    finally {
        if (Test-Path -LiteralPath $temporaryZipPath -PathType Leaf) {
            Remove-Item -LiteralPath $temporaryZipPath -Force -ErrorAction SilentlyContinue
        }
    }
}

$projectRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
Set-Location $projectRoot

$iscc = (Get-Command ISCC.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1).Source
if (-not $iscc) {
    $iscc = @(
        "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
        (Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Inno Setup 6\ISCC.exe')
        "$env:LOCALAPPDATA\Programs\Inno Setup 7\ISCC.exe"
        (Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'Inno Setup 7\ISCC.exe')
    ) | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
}
if (-not $iscc) {
    throw 'Inno Setup compiler (ISCC.exe) was not found. Install Inno Setup 6 or add ISCC.exe to PATH.'
}

[Console]::OutputEncoding = [Text.Encoding]::UTF8
chcp 65001 > $null

try {
    & "$projectRoot\scripts\native\build-native.ps1" -Configuration Release -Architecture x64
}
catch {
    Write-Host "NATIVE BUILD FAILED - $($_.Exception.Message)" -ForegroundColor Red
    if (-not $CI) { pause }
    exit 1
}

$manifest = Get-Content 'LivePhotoBox\Package.appxmanifest' -Raw -Encoding UTF8
$versionFull = if ($manifest -match 'Identity.*Version\s*=\s*"([^"]+)"') { $Matches[1] } else { '0.0.0.0' }
$version = $versionFull -replace '\.0$', ''

Write-Host '============================================' -ForegroundColor Cyan
Write-Host "  Live Photo Box Release Build v$version" -ForegroundColor Cyan
Write-Host '============================================' -ForegroundColor Cyan
Write-Host ''

$publishRoot = if ([System.IO.Path]::IsPathRooted($OutputRoot)) { $OutputRoot } else { Join-Path $projectRoot $OutputRoot }
if (Test-Path -LiteralPath $publishRoot) { Remove-Item -Recurse -Force -LiteralPath $publishRoot }
New-Item -ItemType Directory -Force -Path $publishRoot | Out-Null
$publishRoot = (Resolve-Path -LiteralPath $publishRoot).Path

# ═══════════════════════════════════════════════════════════════
# [1/7] Build GUI x64 (SelfContained)
# ═══════════════════════════════════════════════════════════════
Write-Host '[1/7] Building GUI x64 (SelfContained)...' -ForegroundColor Yellow

$outDir = Join-Path $publishRoot 'portable_x64'
$publishArgs = @(
    'publish', 'LivePhotoBox\LivePhotoBox.csproj',
    '-c', 'Release',
    '-r', 'win-x64',
    '--self-contained', 'true',
    '-p:Platform=x64',
    '-p:WindowsAppSDKSelfContained=true',
    '-p:EnableMsixTooling=false',
    '-p:SkipNativeBuild=true',
    '-o', $outDir
)
dotnet @publishArgs

if ($LASTEXITCODE -ne 0) {
    throw "GUI dotnet publish failed with exit code $LASTEXITCODE."
}

if (-not (Test-Path "$outDir\Live Photo Box.exe")) {
    Write-Host 'BUILD FAILED - GUI exe not found in output' -ForegroundColor Red
    if (-not $CI) { pause }
    exit 1
}
if (-not (Test-Path "$outDir\LivePhotoBox.Native.dll")) {
    Write-Host 'BUILD FAILED - LivePhotoBox.Native.dll not found in GUI output' -ForegroundColor Red
    if (-not $CI) { pause }
    exit 1
}
Write-Host '       GUI build OK' -ForegroundColor Green

# ═══════════════════════════════════════════════════════════════
# [2/7] Build CLI（多文件）→ merge into portable dir
# ═══════════════════════════════════════════════════════════════
Write-Host ''
Write-Host '[2/7] Building CLI x64 (SelfContained, multi-file)...' -ForegroundColor Yellow

$cliMultiDir = Join-Path $publishRoot 'cli_multi'
dotnet publish 'LivePhotoBox.CLI\LivePhotoBox.CLI.csproj' -c Release -r win-x64 --self-contained true -p:Platform=x64 -p:SkipNativeBuild=true -o $cliMultiDir

if ($LASTEXITCODE -ne 0) {
    throw "CLI multi-file dotnet publish failed with exit code $LASTEXITCODE."
}

if (Test-Path (Join-Path $cliMultiDir 'livephotobox-boot.exe')) {
    # 只复制 GUI 目录中不存在的文件，避免 CLI 的 SDK 投影 DLL 覆盖 GUI 版本
    $cliMultiFullLength = (Get-Item $cliMultiDir).FullName.Length + 1
    Get-ChildItem $cliMultiDir -Recurse | ForEach-Object {
        $target = Join-Path $outDir $_.FullName.Substring($cliMultiFullLength)
        if ($_.PSIsContainer) {
            if (-not (Test-Path $target)) { New-Item -ItemType Directory -Path $target -Force | Out-Null }
        } else {
            if (-not (Test-Path $target)) { Copy-Item $_.FullName $target }
        }
    }
    if (-not (Test-Path "$outDir\livephotobox-boot.exe")) {
        throw 'Portable output is missing livephotobox-boot.exe after the CLI merge.'
    }
    Write-Host '       CLI merged into portable' -ForegroundColor Green
    Remove-Item -Recurse -Force $cliMultiDir -ErrorAction SilentlyContinue
} else {
    throw 'CLI multi-file publish is missing livephotobox-boot.exe.'
}

# ═══════════════════════════════════════════════════════════════
# [3/7] CLI single-file + Go shims → standalone zip（winget 用）
# ═══════════════════════════════════════════════════════════════
Write-Host ''
Write-Host '[3/7] Building CLI single-file & packaging standalone...' -ForegroundColor Yellow

$cliSingleDir = Join-Path $publishRoot 'cli_single'
dotnet publish 'LivePhotoBox.CLI\LivePhotoBox.CLI.csproj' -c Release -r win-x64 --self-contained true -p:Platform=x64 -p:PublishSingleFile=true -p:SkipNativeBuild=true -o $cliSingleDir

if ($LASTEXITCODE -ne 0) {
    throw "CLI single-file dotnet publish failed with exit code $LASTEXITCODE."
}

if (Test-Path (Join-Path $cliSingleDir 'livephotobox-boot.exe')) {
    if (-not (Test-Path (Join-Path $cliSingleDir 'LivePhotoBox.Native.dll'))) {
        throw 'CLI single-file publish is missing LivePhotoBox.Native.dll.'
    }
    # Replace alias copies with Go symlink-safe launchers
    $goCmd = (Get-Command go -ErrorAction SilentlyContinue).Source
    $shimSrc = Join-Path $projectRoot 'scripts\utils\alias-launcher.go'

    if ($goCmd -and (Test-Path $shimSrc)) {
        $cliAliases = @('livephotobox', 'livebox', 'lpb', 'livephoto')
        foreach ($alias in $cliAliases) {
            $outExe = Join-Path $cliSingleDir "$alias.exe"
            & $goCmd build -ldflags="-s -w" -o $outExe $shimSrc 2>&1 | Out-Null
            if ($LASTEXITCODE -eq 0 -and (Test-Path $outExe)) {
                $shimSize = '{0:N1} KB' -f ((Get-Item $outExe).Length / 1KB)
                Write-Host "       $alias.exe  ($shimSize)" -ForegroundColor Green
                # Remove apphost-copy leftovers (Go shim doesn't need these)
                Remove-Item -Force (Join-Path $cliSingleDir "$alias.runtimeconfig.json") -ErrorAction SilentlyContinue
                Remove-Item -Force (Join-Path $cliSingleDir "$alias.deps.json") -ErrorAction SilentlyContinue
                Remove-Item -Force (Join-Path $cliSingleDir "$alias.pdb") -ErrorAction SilentlyContinue
            } else {
                Write-Host "       $alias.exe  BUILD FAILED - keeping apphost copy" -ForegroundColor DarkYellow
            }
        }
    } else {
        if (-not $goCmd) { Write-Host '       Go not found - keeping apphost copies (winget symlinks will NOT work!)' -ForegroundColor DarkYellow }
        if (-not (Test-Path $shimSrc)) { Write-Host "       $shimSrc not found" -ForegroundColor DarkYellow }
    }

    $cliDir = Join-Path $publishRoot 'cli_standalone'

    # 复制 CLI 发布输出
    Copy-Item $cliSingleDir $cliDir -Recurse -Force

    # Strip all locale satellite dirs (CLI is English-only, resw embedded in Core.dll)
    foreach ($dir in (Get-ChildItem $cliDir -Directory -ErrorAction SilentlyContinue)) {
        if ($dir.Name -match '^[a-z]{2,3}(-[A-Za-z0-9]+)?$') {
            Remove-Item -Recurse -Force $dir.FullName -ErrorAction SilentlyContinue
        }
    }

    # 删除调试符号 / XML / 残留
    Remove-Item -Force "$cliDir\*.pdb" -ErrorAction SilentlyContinue
    Remove-Item -Force "$cliDir\*.xml" -ErrorAction SilentlyContinue
    Remove-Item -Force "$cliDir\appsettings.json" -ErrorAction SilentlyContinue

    # 复制文档（README + LICENSE + 使用指南）
    Copy-Item 'README.md' "$cliDir\README.md" -Force
    Copy-Item 'README.en.md' "$cliDir\README.en.md" -Force
    Copy-Item 'LICENSE' "$cliDir\LICENSE" -Force
    Copy-Item 'docs\CLI-User-Guide.zh-CN.md' "$cliDir\CLI-User-Guide.zh-CN.md" -Force
    Copy-Item 'docs\CLI-User-Guide.en.md'    "$cliDir\CLI-User-Guide.en.md"    -Force
    Copy-Item 'scripts\packaging\add-to-path.cmd'      "$cliDir\add-to-path.cmd"      -Force
    Copy-Item 'scripts\packaging\remove-from-path.cmd' "$cliDir\remove-from-path.cmd" -Force
    Write-Host '       Docs + PATH helper scripts copied' -ForegroundColor Green

    # 打包 CLI zip
    $cliZipName = "Live-Photo-Box-v$version-x64-cli.zip"
    $cliZipPath = Join-Path $publishRoot $cliZipName
    Invoke-ReliableZip -SourceDir $cliDir -ZipPath $cliZipPath -RequiredNames @('livephotobox-boot.exe','LivePhotoBox.Native.dll','LivePhotoBox.Video.Libav.dll','FFmpeg-COPYING.GPLv3','x264-copyright.txt','x265-copyright.txt','README.md','README.en.md','LICENSE','CLI-User-Guide.zh-CN.md','CLI-User-Guide.en.md','add-to-path.cmd','remove-from-path.cmd') -CI:$CI
    $cliZipSize = '{0:N1} MB' -f ((Get-Item $cliZipPath).Length / 1MB)
    Write-Host "       $cliZipName  ($cliZipSize)" -ForegroundColor Green

    Remove-Item -Recurse -Force $cliDir -ErrorAction SilentlyContinue
    Remove-Item -Recurse -Force $cliSingleDir -ErrorAction SilentlyContinue
} else {
    throw 'CLI single-file publish is missing livephotobox-boot.exe.'
}

# ═══════════════════════════════════════════════════════════════
# [4/7] Clean GUI portable
# ═══════════════════════════════════════════════════════════════
Write-Host ''
Write-Host '[4/7] Cleaning unnecessary files...' -ForegroundColor Yellow

$keepLocales = @('zh-CN','en-us')

# 删除多余语言文件夹
$count = 0
foreach ($dir in (Get-ChildItem $outDir -Directory -ErrorAction SilentlyContinue)) {
    if ($dir.Name -match '^[a-z]{2,3}(-[A-Za-z0-9]+)+$' -and $dir.Name -notin $keepLocales) {
        Remove-Item -Recurse -Force $dir.FullName -ErrorAction SilentlyContinue
        $count++
    }
}
Write-Host "       Removed $count locale folders (kept zh-CN, en-us)" -ForegroundColor Gray

# 删除运行时生成的配置文件（开发机残留）
$appSettings = Join-Path $outDir 'appsettings.json'
if ($appSettings -and (Test-Path $appSettings)) { Remove-Item -Force $appSettings; Write-Host '       Removed appsettings.json' -ForegroundColor Gray }

# 删除 AI/ML 无用文件
foreach ($f in @('DirectML.dll','onnxruntime.dll','onnxruntime_providers_shared.dll','Microsoft.ML.OnnxRuntime.dll')) {
    $p = Join-Path $outDir $f
    if (Test-Path $p) { Remove-Item -Force $p }
}
if (Test-Path "$outDir\NpuDetect") { Remove-Item -Recurse -Force "$outDir\NpuDetect" }

# 删除 Microsoft.Windows.AI.*
Get-ChildItem $outDir -Filter 'Microsoft.Windows.AI*' -ErrorAction SilentlyContinue | Remove-Item -Force
Get-ChildItem $outDir -Filter 'Microsoft.Windows.AI*' -Directory -ErrorAction SilentlyContinue | Remove-Item -Recurse -Force

# 删除 AI 负载配置和杂项
Remove-Item -Force "$outDir\workloads.json" -ErrorAction SilentlyContinue
Remove-Item -Force "$outDir\WindowsAppRuntime.png" -ErrorAction SilentlyContinue

# 删除调试符号
Remove-Item -Force "$outDir\Live Photo Box.pdb" -ErrorAction SilentlyContinue
Remove-Item -Force "$outDir\livephotobox-boot.pdb" -ErrorAction SilentlyContinue
foreach ($a in @('livebox','lpb','livephoto')) {
    Remove-Item -Force "$outDir\$a.pdb" -ErrorAction SilentlyContinue
}
Remove-Item -Force "$outDir\LivePhotoBox.Core.pdb" -ErrorAction SilentlyContinue

# 删除 XML 文档
Remove-Item -Force "$outDir\*.xml" -ErrorAction SilentlyContinue

$kb = (Get-ChildItem $outDir -Recurse -ErrorAction SilentlyContinue | Measure-Object -Property Length -Sum).Sum / 1KB
Write-Host "       Final size: $('{0:N0}' -f $kb) KB" -ForegroundColor Green

# ═══════════════════════════════════════════════════════════════
# [5/7] Clean MUI locale folders（从 csproj 读取允许的语言列表）
# ═══════════════════════════════════════════════════════════════
[xml]$csprojXml = Get-Content 'LivePhotoBox\LivePhotoBox.csproj'
$keepLocales = ($csprojXml.Project.PropertyGroup.AppSupportedNativeLocales | Where-Object { $_ }) -split ';'

Write-Host '[5/7] Cleaning locale folders...' -ForegroundColor Yellow
$removed = 0
Get-ChildItem -Path $outDir -Recurse -Filter '*.mui' -ErrorAction SilentlyContinue | ForEach-Object {
    if ($_.Directory.Name -notin $keepLocales) {
        Remove-Item -Recurse -Force $_.Directory.FullName -ErrorAction SilentlyContinue
        $removed++
    }
}
Write-Host "       Removed $removed locale folders (kept $($keepLocales -join ', '))" -ForegroundColor Gray

# ═══════════════════════════════════════════════════════════════
# [6/7] Create portable zip
# ═══════════════════════════════════════════════════════════════
Write-Host ''
Write-Host '[6/7] Creating portable zip...' -ForegroundColor Yellow

# 复制文档（README + LICENSE + 使用指南）
Copy-Item 'README.md' "$outDir\README.md" -Force
Copy-Item 'README.en.md' "$outDir\README.en.md" -Force
Copy-Item 'LICENSE' "$outDir\LICENSE" -Force
Copy-Item 'docs\CLI-User-Guide.zh-CN.md' "$outDir\CLI-User-Guide.zh-CN.md" -Force
Copy-Item 'docs\CLI-User-Guide.en.md'    "$outDir\CLI-User-Guide.en.md"    -Force
Copy-Item 'scripts\packaging\add-to-path.cmd'      "$outDir\add-to-path.cmd"      -Force
Copy-Item 'scripts\packaging\remove-from-path.cmd' "$outDir\remove-from-path.cmd" -Force

$zipName = "Live-Photo-Box-v$version-x64-portable.zip"
$zipPath = Join-Path $publishRoot $zipName
Invoke-ReliableZip -SourceDir $outDir -ZipPath $zipPath -RequiredNames @('Live Photo Box.exe','livephotobox-boot.exe','LivePhotoBox.Native.dll','LivePhotoBox.Video.Libav.dll','FFmpeg-COPYING.GPLv3','x264-copyright.txt','x265-copyright.txt','README.md','README.en.md','LICENSE','CLI-User-Guide.zh-CN.md','CLI-User-Guide.en.md','add-to-path.cmd','remove-from-path.cmd') -CI:$CI
$zipSize = '{0:N1} MB' -f ((Get-Item $zipPath).Length / 1MB)
Write-Host "       $zipName  ($zipSize)" -ForegroundColor Green

# ═══════════════════════════════════════════════════════════════
# [7/7] Create installer (Inno Setup)
# ═══════════════════════════════════════════════════════════════
Write-Host ''
Write-Host '[7/7] Creating installer...' -ForegroundColor Yellow

& $iscc /Qp "/dVERSION=$versionFull" "/dVERSION_SHORT=$version" "/dSOURCE_DIR=$outDir" "/dOUTPUT_DIR=$publishRoot" 'scripts\packaging\setup.iss'
if ($LASTEXITCODE -ne 0) {
    throw "Inno Setup failed with exit code $LASTEXITCODE."
}
$setupName = "Live-Photo-Box-v$version-x64-setup.exe"
$setupPath = Join-Path $publishRoot $setupName
if (-not (Test-Path -LiteralPath $setupPath -PathType Leaf)) {
    throw "Inno Setup completed without producing the declared installer: $setupPath"
}
$setupSize = '{0:N1} MB' -f ((Get-Item $setupPath).Length / 1MB)
Write-Host "       $setupName  ($setupSize)" -ForegroundColor Green

Remove-Item -Recurse -Force $outDir -ErrorAction SilentlyContinue

Write-Host ''
Write-Host '============================================' -ForegroundColor Cyan
Write-Host '  Build Complete!' -ForegroundColor Cyan
Write-Host '============================================' -ForegroundColor Cyan
Write-Host ''
Get-ChildItem $publishRoot | ForEach-Object {
    $s = '{0:N1} MB' -f ($_.Length / 1MB)
    Write-Host "  $($_.Name)  ($s)" -ForegroundColor White
}
Write-Host ''
Write-Host 'Upload to: https://github.com/LengxiQwQ/live-photo-box/releases' -ForegroundColor White
Write-Host ''

if (-not $CI) { pause }
