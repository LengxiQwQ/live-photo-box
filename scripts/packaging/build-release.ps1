# LivePhotoBox Release Build — 编译 + 打包 4 个产物: 便携版 zip + CLI zip + 安装包 exe + Microsoft Store MSIX
# 用法: powershell -ExecutionPolicy Bypass -File scripts/packaging/build-release.ps1
#       powershell -ExecutionPolicy Bypass -File scripts/packaging/build-release.ps1 -CI  (GitHub Actions)
#       powershell -ExecutionPolicy Bypass -File scripts/packaging/build-release.ps1 -CI -OutputRoot .ai-tmp\workspace\packaging\phase6-release

param(
    [switch]$CI,
    [string]$OutputRoot = 'publish',
    [switch]$SkipMsix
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

[xml]$propsXml = Get-Content 'Directory.Build.props' -Raw -Encoding UTF8
$versionFull = ($propsXml.Project.PropertyGroup.LivePhotoBoxVersion | Where-Object { $_ } | Select-Object -First 1)
if ([string]::IsNullOrWhiteSpace($versionFull)) { $versionFull = '3.0.0.0' }
$version = $versionFull -replace '\.0$', ''
if ($env:LivePhotoBoxBetaTag) {
    $betaPattern = '^v' + [regex]::Escape($version) + '-beta\.[1-9][0-9]*$'
    if ($env:LivePhotoBoxBetaTag -cnotmatch $betaPattern) {
        throw "Beta tag must match v$version-beta.N (N starts at 1)."
    }
    $version = $env:LivePhotoBoxBetaTag.Substring(1)
}
if ($env:LPB_RELEASE_TAG -and $env:LPB_RELEASE_TAG -cne "v$version") {
    throw "Release tag does not match the package version v$version."
}


Write-Host '============================================' -ForegroundColor Cyan
Write-Host "  Live Photo Box (Avalonia) Release Build v$version" -ForegroundColor Cyan
Write-Host '============================================' -ForegroundColor Cyan
Write-Host ''

$publishRoot = if ([System.IO.Path]::IsPathRooted($OutputRoot)) { $OutputRoot } else { Join-Path $projectRoot $OutputRoot }
if (Test-Path -LiteralPath $publishRoot) { Remove-Item -Recurse -Force -LiteralPath $publishRoot }
New-Item -ItemType Directory -Force -Path $publishRoot | Out-Null
$publishRoot = (Resolve-Path -LiteralPath $publishRoot).Path

# ═══════════════════════════════════════════════════════════════
# [1/7] Build Avalonia GUI x64 (SelfContained, .NET 10 LTS)
# ═══════════════════════════════════════════════════════════════
Write-Host '[1/7] Building Avalonia GUI x64 (SelfContained)...' -ForegroundColor Yellow

$outDir = Join-Path $publishRoot 'portable_x64'
$guiBuildBin = Join-Path $publishRoot '_gui_build_bin'
$publishArgs = @(
    'publish', 'LivePhotoBox.Avalonia\LivePhotoBox.Avalonia.csproj',
    '-c', 'Release',
    '-r', 'win-x64',
    '--self-contained', 'true',
    '-p:Platform=x64',
    '-p:SkipNativeBuild=true',
    "-p:BaseOutputPath=$guiBuildBin\",
    '-o', $outDir
)
dotnet @publishArgs
$guiPublishExit = $LASTEXITCODE
Remove-Item -Recurse -Force $guiBuildBin -ErrorAction SilentlyContinue

if ($guiPublishExit -ne 0) {
    throw "GUI dotnet publish failed with exit code $guiPublishExit."
}

if (-not (Test-Path "$outDir\LivePhotoBox.Avalonia.exe")) {
    Write-Host 'BUILD FAILED - LivePhotoBox.Avalonia.exe not found in output' -ForegroundColor Red
    if (-not $CI) { pause }
    exit 1
}
if (-not (Test-Path "$outDir\LivePhotoBox.Native.dll")) {
    Write-Host 'BUILD FAILED - LivePhotoBox.Native.dll not found in GUI output' -ForegroundColor Red
    if (-not $CI) { pause }
    exit 1
}
if (-not (Test-Path "$outDir\LivePhotoBox.Video.Libav.dll")) {
    Write-Host 'BUILD FAILED - LivePhotoBox.Video.Libav.dll not found in GUI output' -ForegroundColor Red
    if (-not $CI) { pause }
    exit 1
}
Write-Host '       Avalonia GUI build OK' -ForegroundColor Green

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
    Copy-Item $cliSingleDir $cliDir -Recurse -Force

    foreach ($dir in (Get-ChildItem $cliDir -Directory -ErrorAction SilentlyContinue)) {
        if ($dir.Name -match '^[a-z]{2,3}(-[A-Za-z0-9]+)?$') {
            Remove-Item -Recurse -Force $dir.FullName -ErrorAction SilentlyContinue
        }
    }

    Remove-Item -Force "$cliDir\*.pdb" -ErrorAction SilentlyContinue
    Remove-Item -Force "$cliDir\*.xml" -ErrorAction SilentlyContinue
    Remove-Item -Force "$cliDir\appsettings.json" -ErrorAction SilentlyContinue

    Copy-Item 'README.md' "$cliDir\README.md" -Force
    Copy-Item 'README.en.md' "$cliDir\README.en.md" -Force
    Copy-Item 'LICENSE' "$cliDir\LICENSE" -Force
    Copy-Item 'THIRD-PARTY-NOTICES.md' "$cliDir\THIRD-PARTY-NOTICES.md" -Force
    Copy-Item 'docs\CLI-User-Guide.zh-CN.md' "$cliDir\CLI-User-Guide.zh-CN.md" -Force
    Copy-Item 'docs\CLI-User-Guide.en.md'    "$cliDir\CLI-User-Guide.en.md"    -Force
    Copy-Item 'docs\Insights-Privacy.md'    "$cliDir\Insights-Privacy.md"    -Force
    Copy-Item 'scripts\packaging\add-to-path.cmd'      "$cliDir\add-to-path.cmd"      -Force
    Copy-Item 'scripts\packaging\remove-from-path.cmd' "$cliDir\remove-from-path.cmd" -Force
    Write-Host '       Docs + licenses + PATH helper scripts copied' -ForegroundColor Green

    $cliZipName = "Live-Photo-Box-v$version-x64-cli.zip"
    $cliZipPath = Join-Path $publishRoot $cliZipName
    Invoke-ReliableZip -SourceDir $cliDir -ZipPath $cliZipPath -RequiredNames @('livephotobox-boot.exe','LivePhotoBox.Native.dll','LivePhotoBox.Video.Libav.dll','FFmpeg-COPYING.GPLv3','x264-copyright.txt','x265-copyright.txt','THIRD-PARTY-NOTICES.md','README.md','README.en.md','LICENSE','CLI-User-Guide.zh-CN.md','CLI-User-Guide.en.md','Insights-Privacy.md','add-to-path.cmd','remove-from-path.cmd') -CI:$CI
    $cliZipSize = '{0:N1} MB' -f ((Get-Item $cliZipPath).Length / 1MB)
    Write-Host "       $cliZipName  ($cliZipSize)" -ForegroundColor Green

    Remove-Item -Recurse -Force $cliDir -ErrorAction SilentlyContinue
    Remove-Item -Recurse -Force $cliSingleDir -ErrorAction SilentlyContinue
} else {
    throw 'CLI single-file publish is missing livephotobox-boot.exe.'
}

# ═══════════════════════════════════════════════════════════════
# [4/7] Clean GUI portable (zero legacy WinAppSDK/AI bloat)
# ═══════════════════════════════════════════════════════════════
Write-Host ''
Write-Host '[4/7] Cleaning debug symbols and unused satellite locales...' -ForegroundColor Yellow

$keepLocales = @('zh-Hans','zh-CN','en-US','en-us')
$count = 0
foreach ($dir in (Get-ChildItem $outDir -Directory -ErrorAction SilentlyContinue)) {
    if ($dir.Name -match '^[a-z]{2,3}(-[A-Za-z0-9]+)?$' -and $dir.Name -notin $keepLocales) {
        Remove-Item -Recurse -Force $dir.FullName -ErrorAction SilentlyContinue
        $count++
    }
}
Write-Host "       Removed $count unused satellite locale folders" -ForegroundColor Gray

$appSettings = Join-Path $outDir 'appsettings.json'
if (Test-Path $appSettings) { Remove-Item -Force $appSettings }

Remove-Item -Force "$outDir\*.pdb" -ErrorAction SilentlyContinue
Remove-Item -Force "$outDir\*.xml" -ErrorAction SilentlyContinue

# Copy docs & third-party notices into portable payload (shared by Portable zip, Installer, and MSIX)
Copy-Item 'README.md' "$outDir\README.md" -Force
Copy-Item 'README.en.md' "$outDir\README.en.md" -Force
Copy-Item 'LICENSE' "$outDir\LICENSE" -Force
Copy-Item 'THIRD-PARTY-NOTICES.md' "$outDir\THIRD-PARTY-NOTICES.md" -Force
Copy-Item 'docs\CLI-User-Guide.zh-CN.md' "$outDir\CLI-User-Guide.zh-CN.md" -Force
Copy-Item 'docs\CLI-User-Guide.en.md'    "$outDir\CLI-User-Guide.en.md"    -Force
Copy-Item 'docs\Insights-Privacy.md'    "$outDir\Insights-Privacy.md"    -Force
Copy-Item 'scripts\packaging\add-to-path.cmd'      "$outDir\add-to-path.cmd"      -Force
Copy-Item 'scripts\packaging\remove-from-path.cmd' "$outDir\remove-from-path.cmd" -Force

$kb = (Get-ChildItem $outDir -Recurse -ErrorAction SilentlyContinue | Measure-Object -Property Length -Sum).Sum / 1KB
Write-Host "       Payload size: $('{0:N0}' -f $kb) KB" -ForegroundColor Green

# ═══════════════════════════════════════════════════════════════
# [5/7] Create portable zip
# ═══════════════════════════════════════════════════════════════
Write-Host ''
Write-Host '[5/7] Creating portable zip...' -ForegroundColor Yellow

$zipName = "Live-Photo-Box-v$version-x64-portable.zip"
$zipPath = Join-Path $publishRoot $zipName
Invoke-ReliableZip -SourceDir $outDir -ZipPath $zipPath -RequiredNames @('LivePhotoBox.Avalonia.exe','livephotobox-boot.exe','LivePhotoBox.Native.dll','LivePhotoBox.Video.Libav.dll','FFmpeg-COPYING.GPLv3','x264-copyright.txt','x265-copyright.txt','THIRD-PARTY-NOTICES.md','README.md','README.en.md','LICENSE','CLI-User-Guide.zh-CN.md','CLI-User-Guide.en.md','Insights-Privacy.md','add-to-path.cmd','remove-from-path.cmd') -CI:$CI
$zipSize = '{0:N1} MB' -f ((Get-Item $zipPath).Length / 1MB)
Write-Host "       $zipName  ($zipSize)" -ForegroundColor Green

# ═══════════════════════════════════════════════════════════════
# [6/7] Create installer (Inno Setup)
# ═══════════════════════════════════════════════════════════════
Write-Host ''
Write-Host '[6/7] Creating Inno Setup installer...' -ForegroundColor Yellow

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

# ═══════════════════════════════════════════════════════════════
# [7/7] Create Microsoft Store MSIX package (LengxiQwQ.58702A0DB398F)
# ═══════════════════════════════════════════════════════════════
if (-not $SkipMsix) {
    Write-Host ''
    Write-Host '[7/7] Creating Microsoft Store MSIX package...' -ForegroundColor Yellow
    $msixName = "Live-Photo-Box-v$version-x64.msix"
    $msixPath = Join-Path $publishRoot $msixName
    & "$projectRoot\scripts\packaging\build-msix.ps1" -PayloadDir $outDir -OutputMsixPath $msixPath -VersionFull $versionFull
}

Remove-Item -Recurse -Force $outDir -ErrorAction SilentlyContinue

Write-Host ''
Write-Host '============================================' -ForegroundColor Cyan
Write-Host '  Build Complete!' -ForegroundColor Cyan
Write-Host '============================================' -ForegroundColor Cyan
Write-Host ''
Get-ChildItem $publishRoot | ForEach-Object {
    $s = '{0:N2} MB' -f ($_.Length / 1MB)
    Write-Host "  $($_.Name)  ($s)" -ForegroundColor White
}
Write-Host ''
Write-Host 'Upload to: https://github.com/LengxiQwQ/live-photo-box/releases' -ForegroundColor White
Write-Host ''

if (-not $CI) { pause }
