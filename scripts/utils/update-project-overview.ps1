# update-project-overview.ps1
#
# Auto-update the numeric parts of docs/项目总览.md (project overview):
#   1. Recompute the "项目统计" (project stats) numbers from real file counts.
#   2. Update the "最后更新" (last updated) date at the bottom.
#
# Usage (run after creating/moving/deleting files):
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts/utils/update-project-overview.ps1

$ErrorActionPreference = "Stop"
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$overview = Join-Path $repoRoot "docs\项目总览.md"
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)

if (-not (Test-Path $overview)) { throw "Overview not found: $overview" }

$syncNative = Join-Path $repoRoot 'scripts\native\sync-native-project.ps1'
if (Test-Path $syncNative) {
    & powershell -NoProfile -ExecutionPolicy Bypass -File $syncNative -Quiet
}

# ---- 1. Compute stats -------------------------------------------------------
function Count-Cs([string]$dir) {
    if (-not (Test-Path $dir)) { return 0 }
    (Get-ChildItem $dir -Recurse -Filter *.cs | Where-Object { $_.FullName -notmatch '\\(obj|bin)\\' }).Count
}
function Count-Xaml([string]$dir) {
    if (-not (Test-Path $dir)) { return 0 }
    (Get-ChildItem $dir -Recurse -Include *.axaml,*.xaml | Where-Object { $_.FullName -notmatch '\\(obj|bin)\\' }).Count
}
function Count-Files([string]$dir) {
    if (-not (Test-Path $dir)) { return 0 }
    (Get-ChildItem $dir -Recurse -Filter *.cs | Where-Object { $_.FullName -notmatch '\\(obj|bin)\\' }).Count
}

$coreCs     = Count-Cs (Join-Path $repoRoot "LivePhotoBox.Core")
$guiCs      = Count-Cs (Join-Path $repoRoot "LivePhotoBox.Avalonia")
$cliCs      = Count-Cs (Join-Path $repoRoot "LivePhotoBox.CLI")
$totalCs    = $coreCs + $guiCs + $cliCs
$xaml       = Count-Xaml (Join-Path $repoRoot "LivePhotoBox.Avalonia")
$viewModels = Count-Files (Join-Path $repoRoot "LivePhotoBox.Avalonia\ViewModels")
$views      = Count-Files (Join-Path $repoRoot "LivePhotoBox.Avalonia\Views")
$controls   = Count-Files (Join-Path $repoRoot "LivePhotoBox.Avalonia\Controls")
$converters = Count-Files (Join-Path $repoRoot "LivePhotoBox.Avalonia\Converters")
$helpers    = Count-Files (Join-Path $repoRoot "LivePhotoBox.Avalonia\Helpers")
$guiSvc     = Count-Files (Join-Path $repoRoot "LivePhotoBox.Avalonia\Services")
$guiModels  = Count-Files (Join-Path $repoRoot "LivePhotoBox.Avalonia\Models")
$coreSvc    = Count-Files (Join-Path $repoRoot "LivePhotoBox.Core\Services")
$coreModels = Count-Files (Join-Path $repoRoot "LivePhotoBox.Core\Models")
$protocols  = Count-Files (Join-Path $repoRoot "LivePhotoBox.Core\Services\Protocols")

$today = Get-Date -Format "yyyy-MM-dd"

# ---- 2. Read original text and apply replacements ---------------------------
$text = [System.IO.File]::ReadAllText($overview)
$orig = $text

$stats = @{
    "C# 源文件 \(\.cs\)"        = "~$totalCs（Core $coreCs + GUI $guiCs + CLI $cliCs）"
    "XAML 页面/控件 \(\.xaml\)" = "$xaml"
    "ViewModels"                = "$viewModels"
    "Views \(页面\)"            = "$views"
    "Controls \(自定义控件\)"   = "$controls"
    "Converters"                = "$converters"
    "Helpers"                   = "~$($helpers + 1)（GUI $helpers + Core 1）"
    "Services"                  = "~$($coreSvc + $guiSvc)（Core $coreSvc + GUI $guiSvc）"
    "Models"                    = "~$($guiModels + $coreModels)（GUI $guiModels + Core $coreModels）"
    "Protocols"                 = "$protocols 个 .cs（1 抽象基类 + 7 注册实现 + Apple/HDR 辅助）"
    "RESW 资源文件"             = "2 (zh-Hans + en-US)"
}
foreach ($k in $stats.Keys) {
    $text = [regex]::Replace($text, "(?m)^(\|\s*$k\s*\|\s*)[^|\r\n]+\|\r?$", "`${1}$($stats[$k]) |")
}

$text = [regex]::Replace($text, "(?m)^(> 最后更新: ).*$", "`${1}$today")

if ($text -eq $orig) {
    Write-Host "Overview is already up to date (no changes)."
} else {
    [System.IO.File]::WriteAllText($overview, $text, $utf8NoBom)
    Write-Host "Updated docs/项目总览.md (stats + date)."
}
