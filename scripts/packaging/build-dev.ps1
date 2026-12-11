# LivePhotoBox Dev Build — 编译并发布（未打包），含 GUI + CLI
# 用法: powershell -ExecutionPolicy Bypass -File scripts/packaging/build-dev.ps1
#       powershell -ExecutionPolicy Bypass -File scripts/packaging/build-dev.ps1 -CI

param([switch]$CI)

$projectRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
Set-Location $projectRoot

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
$version = ($propsXml.Project.PropertyGroup.LivePhotoBoxVersion | Where-Object { $_ } | Select-Object -First 1)
if ([string]::IsNullOrWhiteSpace($version)) { $version = '3.0.0.0' }

Write-Host '============================================' -ForegroundColor Cyan
Write-Host "  Live Photo Box Dev Build v$version" -ForegroundColor Cyan
Write-Host '============================================' -ForegroundColor Cyan
Write-Host ''

if (Test-Path publish) { Remove-Item -Recurse -Force publish }
New-Item -ItemType Directory publish | Out-Null

Write-Host 'Building Release x64 (SelfContained)...' -ForegroundColor Yellow

$outDir = 'publish\portable_x64'
$guiBuildBin = Join-Path (Resolve-Path 'publish').Path '_gui_build_bin'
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
    Write-Host "BUILD FAILED - LivePhotoBox.Avalonia.exe not found in $outDir" -ForegroundColor Red
    if (-not $CI) { pause }
    exit 1
}
if (-not (Test-Path "$outDir\LivePhotoBox.Native.dll")) {
    Write-Host 'BUILD FAILED - LivePhotoBox.Native.dll not found in GUI output' -ForegroundColor Red
    if (-not $CI) { pause }
    exit 1
}

# CLI publish + merge
Write-Host 'Building CLI...' -ForegroundColor Yellow
$cliPublishArgs = @(
    'publish', 'LivePhotoBox.CLI\LivePhotoBox.CLI.csproj',
    '-c', 'Release',
    '-r', 'win-x64',
    '--self-contained', 'true',
    '-p:Platform=x64',
    '-p:SkipNativeBuild=true',
    '-o', 'publish\cli_multi'
)
dotnet @cliPublishArgs

if ($LASTEXITCODE -ne 0) {
    throw "CLI dotnet publish failed with exit code $LASTEXITCODE."
}

if (-not (Test-Path 'publish\cli_multi\livephotobox-boot.exe')) {
    throw 'CLI build failed: livephotobox-boot.exe was not produced.'
} else {
    if (-not (Test-Path 'publish\cli_multi\LivePhotoBox.Native.dll')) {
        throw 'CLI build failed: LivePhotoBox.Native.dll was not produced.'
    }
    # 只复制 GUI 目录中不存在的文件，避免 CLI 的 SDK 投影 DLL 覆盖 GUI 版本
    Get-ChildItem 'publish\cli_multi' -Recurse | ForEach-Object {
        $target = Join-Path $outDir $_.FullName.Substring((Get-Item 'publish\cli_multi').FullName.Length + 1)
        if ($_.PSIsContainer) {
            if (-not (Test-Path $target)) { New-Item -ItemType Directory -Path $target -Force | Out-Null }
        } else {
            if (-not (Test-Path $target)) { Copy-Item $_.FullName $target }
        }
    }
    Write-Host '       CLI merged into portable' -ForegroundColor Green

    # Build Go alias shims (symlink-safe) — 与 build-release.ps1 的 step 3 一致
    $goCmd = (Get-Command go -ErrorAction SilentlyContinue).Source
    $shimSrc = Join-Path $projectRoot 'scripts\utils\alias-launcher.go'
    if ($goCmd -and (Test-Path $shimSrc)) {
        $cliAliases = @('livephotobox', 'livebox', 'lpb', 'livephoto')
        foreach ($alias in $cliAliases) {
            $outExe = "publish\cli_multi\$alias.exe"
            & $goCmd build -ldflags="-s -w" -o $outExe $shimSrc 2>&1 | Out-Null
            if ($LASTEXITCODE -eq 0 -and (Test-Path $outExe)) {
                Remove-Item -Force "publish\cli_multi\$alias.runtimeconfig.json" -ErrorAction SilentlyContinue
                Remove-Item -Force "publish\cli_multi\$alias.deps.json" -ErrorAction SilentlyContinue
                Remove-Item -Force "publish\cli_multi\$alias.pdb" -ErrorAction SilentlyContinue
            } else {
                Write-Host "       $alias.exe  BUILD FAILED - keeping apphost copy" -ForegroundColor DarkYellow
            }
        }
    } else {
        if (-not $goCmd) { Write-Host '       Go not found - keeping apphost copies (winget symlinks will NOT work!)' -ForegroundColor DarkYellow }
        if (-not (Test-Path $shimSrc)) { Write-Host "       $shimSrc not found" -ForegroundColor DarkYellow }
    }

    # CLI standalone (dev, unzipped)
    $cliDir = 'publish\cli_standalone'
    if (Test-Path $cliDir) { Remove-Item -Recurse -Force $cliDir }
    Copy-Item 'publish\cli_multi' $cliDir -Recurse -Force
    if (-not (Test-Path "$cliDir\livephotobox-boot.exe")) {
        throw 'CLI standalone output is missing livephotobox-boot.exe.'
    }

    # Strip all locale satellite dirs (CLI English-only)
    foreach ($dir in (Get-ChildItem $cliDir -Directory -ErrorAction SilentlyContinue)) {
        if ($dir.Name -match '^[a-z]{2,3}(-[A-Za-z0-9]+)?$') {
            Remove-Item -Recurse -Force $dir.FullName -ErrorAction SilentlyContinue
        }
    }

    Write-Host '       CLI standalone ready' -ForegroundColor Green
}
Remove-Item -Recurse -Force 'publish\cli_multi' -ErrorAction SilentlyContinue

Write-Host '       Build OK' -ForegroundColor Green

Write-Host 'Cleaning unused satellite locale folders...' -ForegroundColor Yellow

$keepLocales = @('zh-Hans', 'zh-CN', 'en-US', 'en-us')
$removed = 0
foreach ($dir in (Get-ChildItem -Path $outDir -Directory -ErrorAction SilentlyContinue)) {
    if ($dir.Name -match '^[a-z]{2,3}(-[A-Za-z0-9]+)?$' -and $dir.Name -notin $keepLocales) {
        Remove-Item -Recurse -Force $dir.FullName -ErrorAction SilentlyContinue
        $removed++
    }
}
Write-Host "       Removed $removed locale folders" -ForegroundColor Gray

Write-Host ''
Write-Host "Output:" -ForegroundColor Green
Write-Host "  GUI + CLI : $outDir\LivePhotoBox.Avalonia.exe" -ForegroundColor Green
Write-Host "  CLI only  : publish\cli_standalone\livephotobox-boot.exe  (aliases: livebox, lpb, livephoto, livephotobox)" -ForegroundColor Green
Write-Host ''
if (-not $CI) { pause }
