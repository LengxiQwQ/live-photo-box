<#
.SYNOPSIS
    Runs `lpb merge --all-variants` (and optionally `lpb split --all-variants`) against every
    live photo sample in a directory, keeping the source directory strictly read-only, and
    organizes outputs with self-explanatory `SRC[...]__TO__[...]` filenames.

.DESCRIPTION
    1. Syncs source media files from -InputDir into a reusable ignored sample cache (-CacheDir)
       so the original sample directory (e.g. designs/各个机型测试) is never modified.
    2. Pairs matching image + video files (same folder and stem) as dual-file live photos and
       treats remaining images as single-file live photo sources.
    3. Invokes LivePhotoBox CLI (`lpb.exe`) with `--all-variants --json -y -w` into a temporary
       staging area (or reads existing logs when -ReorganizeOnly is specified).
    4. Detects source device & source container format (`PreparationSemantics` / extension fallback),
       applies `-ExcludeSameDevice` filtering if requested, renames outputs to:
       `<原样本名>__SRC[<源设备>-<源格式>]__TO__<目标设备>[<目标协议与版本>-<目标格式>][__WARN].<ext>`
       (ensuring dual-file image + companion video share the 100% identical stem), and archives into:
       - `TargetDevice` (default): `outputs/<TargetDevice>/` (1-level folders for direct phone import)
       - `Flat`: `outputs/` (all variants in one folder)
       - `Source`: `outputs/<SampleId>/` (grouped by source sample)
    5. Produces `results\summary.json` and `results\report.md` with per-sample, per-target-device,
       per-variant matrix, skipped same-device counts, and warning/failure diagnostics.

.EXAMPLE
    .\scripts\testing\export-all-variants-matrix.ps1 -GroupBy TargetDevice -ExcludeSameDevice
    # 按目标手机一级目录分类（Apple/OPPO/Samsung/vivo/Huawei/Honor/Google）并跳过转回自身设备，最适合直接拖进各手机相册验证。

.EXAMPLE
    .\scripts\testing\export-all-variants-matrix.ps1 -GroupBy Flat -ExcludeSameDevice
    # 不分类一锅炖平铺进 outputs/ 根目录并跳过同设备，打开文件夹一眼看完所有转换结果。

.EXAMPLE
    .\scripts\testing\export-all-variants-matrix.ps1 -GroupBy Source
    # 按原样本目录分类（兼容旧模式）；追加 -ReorganizeOnly 可直接基于已有日志/产物重排而无需重跑转码。
#>
[CmdletBinding()]
param(
    [string]$InputDir,
    [string]$OutputDir,
    [string]$CacheDir,
    [ValidateSet('TargetDevice', 'Flat', 'Source')]
    [string]$GroupBy = 'TargetDevice',
    [switch]$ExcludeSameDevice,
    [switch]$ReorganizeOnly,
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [string]$CliPath,
    [ValidateRange(1, 32)]
    [int]$Parallel = 4,
    [string]$Filter = '*',
    [switch]$IncludeSplitVariants,
    [switch]$Build,
    [switch]$DryRun,
    [switch]$NoCleanSampleOutput,
    [switch]$Resume
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
[Console]::OutputEncoding = $utf8NoBom

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
if ([string]::IsNullOrWhiteSpace($InputDir)) {
    $InputDir = Join-Path $repoRoot 'designs\各个机型测试'
}
if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $repoRoot '.ai-tmp\workspace\split-merge\all-variants-matrix'
}
if ([string]::IsNullOrWhiteSpace($CacheDir)) {
    $CacheDir = Join-Path $repoRoot '.ai-tmp\cache\samples\all-variants-matrix'
}

if (-not (Test-Path -LiteralPath $InputDir -PathType Container)) {
    throw "Input directory not found: $InputDir"
}

$inputRootFull = (Resolve-Path -LiteralPath $InputDir).Path
$outputRootFull = [System.IO.Path]::GetFullPath($OutputDir)
$cacheRootFull = [System.IO.Path]::GetFullPath($CacheDir)

# Guard: never allow output or cache inside the read-only input directory
if ($outputRootFull.StartsWith($inputRootFull, [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "OutputDir must not be inside InputDir: $outputRootFull"
}
if ($cacheRootFull.StartsWith($inputRootFull, [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "CacheDir must not be inside InputDir: $cacheRootFull"
}
if ($ReorganizeOnly -and $DryRun) {
    throw '-ReorganizeOnly and -DryRun cannot be combined.'
}

function Write-Utf8File {
    param(
        [Parameter(Mandatory)][string]$Path,
        [Parameter(Mandatory)][AllowEmptyString()][string]$Content
    )
    $parent = Split-Path -Path $Path -Parent
    if (-not [string]::IsNullOrEmpty($parent) -and -not (Test-Path -LiteralPath $parent)) {
        New-Item -ItemType Directory -Path $parent -Force | Out-Null
    }
    [System.IO.File]::WriteAllText($Path, $Content, $utf8NoBom)
}

function Escape-ProcessArg {
    param([Parameter(Mandatory)][string]$Arg)
    if ($Arg.Length -eq 0) { return '""' }
    if ($Arg -notmatch '[\s"]') { return $Arg }
    $sb = New-Object System.Text.StringBuilder
    [void]$sb.Append('"')
    $backslashes = 0
    foreach ($ch in $Arg.ToCharArray()) {
        if ($ch -eq '\') {
            $backslashes++
        }
        elseif ($ch -eq '"') {
            [void]$sb.Append('\', $backslashes * 2 + 1)
            [void]$sb.Append('"')
            $backslashes = 0
        }
        else {
            if ($backslashes -gt 0) {
                [void]$sb.Append('\', $backslashes)
                $backslashes = 0
            }
            [void]$sb.Append($ch)
        }
    }
    if ($backslashes -gt 0) {
        [void]$sb.Append('\', $backslashes * 2)
    }
    [void]$sb.Append('"')
    return $sb.ToString()
}

function Invoke-CliProcess {
    param(
        [Parameter(Mandatory)][string]$ExePath,
        [Parameter(Mandatory)][string[]]$Arguments,
        [Parameter(Mandatory)][string]$WorkingDirectory
    )
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $ExePath
    $psi.Arguments = (($Arguments | ForEach-Object { Escape-ProcessArg $_ }) -join ' ')
    $psi.WorkingDirectory = $WorkingDirectory
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.StandardOutputEncoding = [System.Text.Encoding]::UTF8
    $psi.StandardErrorEncoding = [System.Text.Encoding]::UTF8

    $proc = New-Object System.Diagnostics.Process
    $proc.StartInfo = $psi

    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    [void]$proc.Start()
    $stdoutTask = $proc.StandardOutput.ReadToEndAsync()
    $stderrTask = $proc.StandardError.ReadToEndAsync()
    $proc.WaitForExit()
    $sw.Stop()

    return [PSCustomObject]@{
        ExitCode   = $proc.ExitCode
        StdOut     = $stdoutTask.GetAwaiter().GetResult()
        StdErr     = $stderrTask.GetAwaiter().GetResult()
        DurationMs = [math]::Round($sw.Elapsed.TotalMilliseconds, 1)
        Command    = "`"$ExePath`" $($psi.Arguments)"
    }
}

function Resolve-CliExecutable {
    param(
        [string]$ExplicitPath,
        [string]$Config,
        [bool]$ShouldBuild
    )
    $selected = ''
    if (-not [string]::IsNullOrWhiteSpace($ExplicitPath)) {
        if (-not (Test-Path -LiteralPath $ExplicitPath -PathType Leaf)) {
            throw "Specified -CliPath does not exist: $ExplicitPath"
        }
        $selected = (Resolve-Path -LiteralPath $ExplicitPath).Path
    }
    else {
        $cliProj = Join-Path $repoRoot 'LivePhotoBox.CLI\LivePhotoBox.CLI.csproj'
        $x64Cand = Join-Path $repoRoot "LivePhotoBox.CLI\bin\x64\$Config\net9.0-windows10.0.19041.0\lpb.exe"
        $anyCand = Join-Path $repoRoot "LivePhotoBox.CLI\bin\$Config\net9.0-windows10.0.19041.0\lpb.exe"
        $candidates = @($x64Cand, $anyCand)

        if ($ShouldBuild) {
            Write-Host "==> Building LivePhotoBox.CLI ($Config x64)..." -ForegroundColor Cyan
            & dotnet build $cliProj -c $Config -p:Platform=x64 --nologo
            if ($LASTEXITCODE -ne 0) {
                throw "Failed to build LivePhotoBox.CLI ($Config x64)."
            }
            if (Test-Path -LiteralPath $x64Cand -PathType Leaf) {
                $selected = $x64Cand
            }
        }

        if ([string]::IsNullOrEmpty($selected)) {
            $existing = @($candidates | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | ForEach-Object { Get-Item -LiteralPath $_ } | Sort-Object LastWriteTimeUtc -Descending)
            if ($existing.Count -gt 0) {
                $selected = $existing[0].FullName
            }
        }

        if ([string]::IsNullOrEmpty($selected)) {
            Write-Host "==> Built lpb.exe not found; building LivePhotoBox.CLI ($Config x64)..." -ForegroundColor Yellow
            & dotnet build $cliProj -c $Config -p:Platform=x64 --nologo
            if ($LASTEXITCODE -ne 0) {
                throw "Failed to build LivePhotoBox.CLI ($Config x64)."
            }
            $existing = @($candidates | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | ForEach-Object { Get-Item -LiteralPath $_ } | Sort-Object LastWriteTimeUtc -Descending)
            if ($existing.Count -gt 0) {
                $selected = $existing[0].FullName
            }
        }
        if ([string]::IsNullOrEmpty($selected)) {
            throw "Could not locate built lpb.exe under LivePhotoBox.CLI\bin for configuration '$Config'."
        }
    }

    # Warn if selected CLI/Core or Native binaries appear older than their corresponding source files
    try {
        $binDir = Split-Path -Path $selected -Parent
        $managedBins = @($selected, (Join-Path $binDir 'LivePhotoBox.Core.dll')) |
            Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | ForEach-Object { Get-Item -LiteralPath $_ }
        if ($managedBins.Count -gt 0) {
            $oldestManaged = ($managedBins | Sort-Object LastWriteTimeUtc | Select-Object -First 1)
            $managedDirs = @('LivePhotoBox.Core', 'LivePhotoBox.CLI') |
                ForEach-Object { Join-Path $repoRoot $_ } | Where-Object { Test-Path -LiteralPath $_ -PathType Container }
            $newestManagedSrc = $managedDirs | ForEach-Object {
                Get-ChildItem -LiteralPath $_ -Recurse -File -Include '*.cs' -ErrorAction SilentlyContinue |
                    Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' }
            } | Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
            if ($null -ne $newestManagedSrc -and $oldestManaged.LastWriteTimeUtc -lt $newestManagedSrc.LastWriteTimeUtc.AddSeconds(-2)) {
                Write-Warning ("Selected managed binary '{0}' ({1:yyyy-MM-dd HH:mm:ss}) is older than source '{2}' ({3:yyyy-MM-dd HH:mm:ss}). Consider passing -Build to rebuild latest binaries." -f $oldestManaged.Name, $oldestManaged.LastWriteTime, $newestManagedSrc.Name, $newestManagedSrc.LastWriteTime)
            }
        }
        $nativeDllPath = Join-Path $binDir 'LivePhotoBox.Native.dll'
        if (Test-Path -LiteralPath $nativeDllPath -PathType Leaf) {
            $nativeBin = Get-Item -LiteralPath $nativeDllPath
            $nativeDirs = @('LivePhotoBox.Native\src', 'LivePhotoBox.Native\include') |
                ForEach-Object { Join-Path $repoRoot $_ } | Where-Object { Test-Path -LiteralPath $_ -PathType Container }
            $newestNativeSrc = $nativeDirs | ForEach-Object {
                Get-ChildItem -LiteralPath $_ -Recurse -File -Include '*.cpp','*.h','*.hpp' -ErrorAction SilentlyContinue
            } | Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
            if ($null -ne $newestNativeSrc -and $nativeBin.LastWriteTimeUtc -lt $newestNativeSrc.LastWriteTimeUtc.AddSeconds(-2)) {
                Write-Warning ("Selected Native binary '{0}' ({1:yyyy-MM-dd HH:mm:ss}) is older than source '{2}' ({3:yyyy-MM-dd HH:mm:ss}). Consider passing -Build to rebuild latest binaries." -f $nativeBin.Name, $nativeBin.LastWriteTime, $newestNativeSrc.Name, $newestNativeSrc.LastWriteTime)
            }
        }
    }
    catch {
    }
    return $selected
}

function Sync-SampleCache {
    param(
        [Parameter(Mandatory)][string]$SourceRoot,
        [Parameter(Mandatory)][string]$TargetRoot
    )
    $mediaExts = @('.jpg', '.jpeg', '.heic', '.heif', '.mp4', '.mov')
    if (-not (Test-Path -LiteralPath $TargetRoot)) {
        New-Item -ItemType Directory -Path $TargetRoot -Force | Out-Null
    }

    $srcFiles = @(Get-ChildItem -LiteralPath $SourceRoot -Recurse -File | Where-Object {
        if ($mediaExts -notcontains $_.Extension.ToLowerInvariant()) { return $false }
        $relPath = $_.FullName.Substring($SourceRoot.Length).TrimStart('\', '/')
        $relDir = Split-Path -Path $relPath -Parent
        if (-not [string]::IsNullOrEmpty($relDir)) {
            $segments = $relDir -split '[\\/]+'
            foreach ($seg in $segments) {
                if ($seg -match '^(输出_|Quarantine|_staging|_reorg_staging)' -or $seg -match '(_variants|_split|_repaired|_Quarantined)$') {
                    return $false
                }
            }
        }
        return $true
    })

    $expectedRelPaths = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    $copied = 0
    $reused = 0

    foreach ($sf in $srcFiles) {
        $rel = $sf.FullName.Substring($SourceRoot.Length).TrimStart('\', '/')
        [void]$expectedRelPaths.Add($rel)
        $dstPath = Join-Path $TargetRoot $rel
        $dstParent = Split-Path -Path $dstPath -Parent
        if (-not (Test-Path -LiteralPath $dstParent)) {
            New-Item -ItemType Directory -Path $dstParent -Force | Out-Null
        }
        $needCopy = $true
        if (Test-Path -LiteralPath $dstPath -PathType Leaf) {
            $df = Get-Item -LiteralPath $dstPath
            if ($df.Length -eq $sf.Length -and $df.LastWriteTimeUtc -eq $sf.LastWriteTimeUtc) {
                $needCopy = $false
            }
        }
        if ($needCopy) {
            Copy-Item -LiteralPath $sf.FullName -Destination $dstPath -Force
            [System.IO.File]::SetLastWriteTimeUtc($dstPath, $sf.LastWriteTimeUtc)
            $copied++
        }
        else {
            $reused++
        }
    }

    # Prune stale cached files that no longer exist in SourceRoot
    $removed = 0
    foreach ($existing in @(Get-ChildItem -LiteralPath $TargetRoot -Recurse -File)) {
        $rel = $existing.FullName.Substring($TargetRoot.Length).TrimStart('\', '/')
        if (-not $expectedRelPaths.Contains($rel)) {
            Remove-Item -LiteralPath $existing.FullName -Force
            $removed++
        }
    }

    return [PSCustomObject]@{
        TotalFiles = $srcFiles.Count
        Copied     = $copied
        Reused     = $reused
        Removed    = $removed
    }
}

function Discover-Samples {
    param([Parameter(Mandatory)][string]$CacheRoot)

    $imageExts = @('.jpg', '.jpeg', '.heic', '.heif')
    $videoExts = @('.mp4', '.mov')

    $allFiles = @(Get-ChildItem -LiteralPath $CacheRoot -Recurse -File | Sort-Object FullName)
    $images = @($allFiles | Where-Object { $imageExts -contains $_.Extension.ToLowerInvariant() })
    $videos = @($allFiles | Where-Object { $videoExts -contains $_.Extension.ToLowerInvariant() })

    # Map directory|stem -> list of videos
    $videoLookup = @{}
    foreach ($v in $videos) {
        $relDir = $v.DirectoryName.Substring($CacheRoot.Length).TrimStart('\', '/')
        $key = "$relDir|$([System.IO.Path]::GetFileNameWithoutExtension($v.Name))".ToLowerInvariant()
        if (-not $videoLookup.ContainsKey($key)) {
            $videoLookup[$key] = New-Object System.Collections.ArrayList
        }
        [void]$videoLookup[$key].Add($v)
    }

    # Track stems that have multiple images (e.g. 三星.heic & 三星.jpg)
    $stemCounts = @{}
    foreach ($img in $images) {
        $relDir = $img.DirectoryName.Substring($CacheRoot.Length).TrimStart('\', '/')
        $key = "$relDir|$([System.IO.Path]::GetFileNameWithoutExtension($img.Name))".ToLowerInvariant()
        if (-not $stemCounts.ContainsKey($key)) { $stemCounts[$key] = 0 }
        $stemCounts[$key]++
    }

    $usedVideos = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    $samples = New-Object System.Collections.ArrayList

    foreach ($img in $images) {
        $relDir = $img.DirectoryName.Substring($CacheRoot.Length).TrimStart('\', '/')
        $stem = [System.IO.Path]::GetFileNameWithoutExtension($img.Name)
        $imgExt = $img.Extension.TrimStart('.').ToLowerInvariant()
        $key = "$relDir|$stem".ToLowerInvariant()

        $pairedVideo = $null
        if ($videoLookup.ContainsKey($key) -and $videoLookup[$key].Count -eq 1 -and $stemCounts[$key] -eq 1) {
            $pairedVideo = $videoLookup[$key][0]
            [void]$usedVideos.Add($pairedVideo.FullName)
        }

        $safeRelPrefix = if ([string]::IsNullOrEmpty($relDir)) { '' } else { ($relDir -replace '[\\/]+', '__') + '__' }
        if ($null -ne $pairedVideo) {
            $vidExt = $pairedVideo.Extension.TrimStart('.').ToLowerInvariant()
            $sampleId = "${safeRelPrefix}${stem}_${imgExt}+${vidExt}"
            $displayName = if ([string]::IsNullOrEmpty($relDir)) {
                "$($img.Name) + $($pairedVideo.Name)"
            } else {
                "$relDir\$($img.Name) + $($pairedVideo.Name)"
            }
            $kind = 'dual-file'
        }
        else {
            $sampleId = "${safeRelPrefix}${stem}_${imgExt}"
            $displayName = if ([string]::IsNullOrEmpty($relDir)) {
                $img.Name
            } else {
                "$relDir\$($img.Name)"
            }
            $kind = 'single-file'
        }

        [void]$samples.Add([PSCustomObject]@{
            Id          = $sampleId
            DisplayName = $displayName
            BaseName    = $stem
            Kind        = $kind
            ImagePath   = $img.FullName
            VideoPath   = if ($null -ne $pairedVideo) { $pairedVideo.FullName } else { $null }
            ImageBytes  = $img.Length
            VideoBytes  = if ($null -ne $pairedVideo) { $pairedVideo.Length } else { 0L }
        })
    }

    $unmatchedVideos = @($videos | Where-Object { -not $usedVideos.Contains($_.FullName) } | ForEach-Object {
        $_.FullName.Substring($CacheRoot.Length).TrimStart('\', '/')
    })

    return [PSCustomObject]@{
        Samples         = @($samples.ToArray())
        UnmatchedVideos = $unmatchedVideos
    }
}

function Get-VariantKey {
    param(
        [string]$EntryName,
        [string]$BaseName
    )
    $prefix = "${BaseName}_"
    if (-not [string]::IsNullOrEmpty($EntryName) -and $EntryName.StartsWith($prefix, [System.StringComparison]::OrdinalIgnoreCase)) {
        return $EntryName.Substring($prefix.Length)
    }
    return $EntryName
}

function Classify-EntryLevel {
    param($Entry)
    $status = ''
    if ($null -ne $Entry.PSObject.Properties['Status'] -and $null -ne $Entry.Status) {
        $status = ([string]$Entry.Status).ToLowerInvariant()
    }
    if ($status -in @('merged', 'split', 'success', 'would-merge', 'would-split')) { return 'green' }
    if ($status -eq 'warning') { return 'yellow' }
    return 'red'
}

function Normalize-ContainerToken {
    param([string]$Raw)
    if ([string]::IsNullOrWhiteSpace($Raw)) { return '' }
    switch ($Raw.Trim().ToLowerInvariant()) {
        'jpeg' { return 'JPG' }
        'jpg'  { return 'JPG' }
        'heic' { return 'HEIC' }
        'heif' { return 'HEIF' }
        'mp4'  { return 'MP4' }
        'mov'  { return 'MOV' }
        'unknown' { return '' }
        default { return $Raw.Trim().ToUpperInvariant() }
    }
}

function Resolve-SourceDevice {
    param(
        [Parameter(Mandatory)]$Sample,
        [object[]]$Entries = @()
    )

    # Check if any CLI Outcome carries an explicit source protocol hint in the future
    foreach ($e in @($Entries)) {
        if ($null -ne $e -and $null -ne $e.PSObject.Properties['Outcome'] -and $null -ne $e.Outcome) {
            foreach ($propName in @('SourceProtocol', 'DetectedProtocol')) {
                if ($null -ne $e.Outcome.PSObject.Properties[$propName] -and -not [string]::IsNullOrWhiteSpace([string]$e.Outcome.$propName)) {
                    $sp = ([string]$e.Outcome.$propName).ToLowerInvariant()
                    if ($sp -match 'apple') { return 'Apple' }
                    if ($sp -match 'oppo|olive') { return 'OPPO' }
                    if ($sp -match 'samsung') { return 'Samsung' }
                    if ($sp -match 'vivo') { return 'vivo' }
                    if ($sp -match 'honor') { return 'Honor' }
                    if ($sp -match 'huawei') { return 'Huawei' }
                    if ($sp -match 'google|motionphoto|microvideo') { return 'Google' }
                }
            }
        }
    }

    $hint = "$($Sample.DisplayName) $($Sample.BaseName)".ToLowerInvariant()
    if ($hint -match 'oppo|一加|oneplus') { return 'OPPO' }
    if ($hint -match '三星|samsung') { return 'Samsung' }
    if ($hint -match '华为|huawei') { return 'Huawei' }
    if ($hint -match '荣耀|honor') { return 'Honor' }
    if ($hint -match '苹果|apple|iphone') { return 'Apple' }
    if ($hint -match 'vivo') { return 'vivo' }
    if ($hint -match '小米|红米|xiaomi|redmi|google|pixel') { return 'Google' }
    return 'Unknown'
}

function Resolve-SourceFormatLabel {
    param(
        [Parameter(Mandatory)]$Sample,
        [object[]]$Entries = @()
    )

    # Always trust the actual source file extension(s) first so HEIC/MOV sources are never
    # mislabeled by a target variant's converted PreparationSemantics container.
    $imgTok = Normalize-ContainerToken ([System.IO.Path]::GetExtension($Sample.ImagePath).TrimStart('.'))
    $vidTok = ''
    if ($null -ne $Sample.VideoPath) {
        $vidTok = Normalize-ContainerToken ([System.IO.Path]::GetExtension($Sample.VideoPath).TrimStart('.'))
    }

    if ([string]::IsNullOrWhiteSpace($imgTok) -or [string]::IsNullOrWhiteSpace($vidTok)) {
        foreach ($e in @($Entries)) {
            if ($null -eq $e -or $null -eq $e.PSObject.Properties['Outcome'] -or $null -eq $e.Outcome) { continue }
            $oc = $e.Outcome
            if ($null -ne $oc.PSObject.Properties['PreparationExecution'] -and $null -ne $oc.PreparationExecution) {
                $pe = $oc.PreparationExecution
                if ([string]::IsNullOrWhiteSpace($imgTok) -and $null -ne $pe.PSObject.Properties['Image'] -and $null -ne $pe.Image -and $null -ne $pe.Image.PSObject.Properties['InputContainer']) {
                    $imgTok = Normalize-ContainerToken ([string]$pe.Image.InputContainer)
                }
                if ([string]::IsNullOrWhiteSpace($vidTok) -and $null -ne $pe.PSObject.Properties['Videos'] -and @($pe.Videos).Count -gt 0 -and $null -ne $pe.Videos[0].PSObject.Properties['InputContainer']) {
                    $vidTok = Normalize-ContainerToken ([string]$pe.Videos[0].InputContainer)
                }
            }
            if ([string]::IsNullOrWhiteSpace($vidTok) -and $null -ne $oc.PSObject.Properties['PreparationSemantics'] -and $null -ne $oc.PreparationSemantics) {
                $ps = $oc.PreparationSemantics
                if ($null -ne $ps.PSObject.Properties['MotionVideo'] -and $null -ne $ps.MotionVideo -and $null -ne $ps.MotionVideo.PSObject.Properties['VideoContainer']) {
                    $mv = $ps.MotionVideo
                    if ($null -ne $mv.PSObject.Properties['PreservationOutcome'] -and [string]$mv.PreservationOutcome -eq 'Preserved') {
                        $vidTok = Normalize-ContainerToken ([string]$mv.VideoContainer)
                    }
                }
            }
            if (-not [string]::IsNullOrWhiteSpace($imgTok) -and -not [string]::IsNullOrWhiteSpace($vidTok)) { break }
        }
    }

    if ([string]::IsNullOrWhiteSpace($vidTok) -and $Sample.Kind -eq 'single-file') {
        $vidTok = 'MP4'
    }

    if (-not [string]::IsNullOrWhiteSpace($imgTok) -and -not [string]::IsNullOrWhiteSpace($vidTok)) {
        return "$imgTok+$vidTok"
    }
    return $imgTok
}

$script:TargetVariantMap = @{
    'Apple_LivePhoto_HEIC+MOV'                       = @{ Device = 'Apple';   Tag = 'Apple[LivePhoto-HEIC+MOV]' }
    'Apple_LivePhoto_JPEG+MOV'                       = @{ Device = 'Apple';   Tag = 'Apple[LivePhoto-JPG+MOV]' }
    'HUAWEI_MovingPhoto_HEIC+MP4 (H.265)'            = @{ Device = 'Huawei';  Tag = 'Huawei[MovingPhoto-HEIC+MP4-H265]' }
    'HUAWEI_MovingPhoto_HEIC+MP4'                    = @{ Device = 'Huawei';  Tag = 'Huawei[MovingPhoto-HEIC+MP4-H264]' }
    'HUAWEI_MovingPhoto_JPEG+MP4'                    = @{ Device = 'Huawei';  Tag = 'Huawei[MovingPhoto-JPG+MP4]' }
    'HUAWEI_MovingPhoto_honor-v2_HEIC+MP4 (H.265)'   = @{ Device = 'Honor';   Tag = 'Honor[MovingPhotoV2-HEIC+MP4-H265]' }
    'HUAWEI_MovingPhoto_honor-v2_HEIC+MP4'           = @{ Device = 'Honor';   Tag = 'Honor[MovingPhotoV2-HEIC+MP4-H264]' }
    'HUAWEI_MovingPhoto_honor-v2_JPEG+MP4'           = @{ Device = 'Honor';   Tag = 'Honor[MovingPhotoV2-JPG+MP4]' }
    'MicroVideo_JPEG+MP4'                            = @{ Device = 'Google';  Tag = 'Google[MicroVideoV1-JPG+MP4]' }
    'MicroVideo_JPEG+MOV'                            = @{ Device = 'Google';  Tag = 'Google[MicroVideoV1-JPG+MOV]' }
    'MotionPhoto_JPEG+MP4'                           = @{ Device = 'Google';  Tag = 'Google[MotionPhotoV2-JPG+MP4]' }
    'MotionPhoto_JPEG+MOV'                           = @{ Device = 'Google';  Tag = 'Google[MotionPhotoV2-JPG+MOV]' }
    'MotionPhoto_HEIC+MOV'                           = @{ Device = 'Google';  Tag = 'Google[MotionPhotoV2-HEIC+MOV]' }
    'OPPO_OLive_JPEG+MP4'                            = @{ Device = 'OPPO';    Tag = 'OPPO[OLive-JPG+MP4]' }
    'Samsung_MotionPhoto_JPEG+MP4'                   = @{ Device = 'Samsung'; Tag = 'Samsung[MotionPhotoV1-JPG+MP4]' }
    'Samsung_MotionPhoto_HEIC+MP4'                   = @{ Device = 'Samsung'; Tag = 'Samsung[MotionPhotoV1-HEIC+MP4]' }
    'Samsung_MotionPhoto_mpv2_JPEG+MP4'              = @{ Device = 'Samsung'; Tag = 'Samsung[MotionPhotoV2-JPG+MP4]' }
    'Samsung_MotionPhoto_mpv2_HEIC+MP4'              = @{ Device = 'Samsung'; Tag = 'Samsung[MotionPhotoV2-HEIC+MP4]' }
    'vivo_LivePhoto_JPEG+MP4'                        = @{ Device = 'vivo';    Tag = 'vivo[LivePhoto-JPG+MP4]' }
    'vivo_LegacyLivePhoto_JPEG+MP4'                  = @{ Device = 'vivo';    Tag = 'vivo[Legacy-JPG+MP4]' }
}

function Resolve-TargetVariantSpec {
    param([Parameter(Mandatory)][string]$VariantKey)

    if ($script:TargetVariantMap.ContainsKey($VariantKey)) {
        $m = $script:TargetVariantMap[$VariantKey]
        return [PSCustomObject]@{
            TargetDevice = [string]$m.Device
            TargetTag    = [string]$m.Tag
        }
    }

    $device = if ($VariantKey -like 'Apple_LivePhoto_*') { 'Apple' }
              elseif ($VariantKey -like 'OPPO_OLive_*') { 'OPPO' }
              elseif ($VariantKey -like 'Samsung_MotionPhoto_*') { 'Samsung' }
              elseif ($VariantKey -like 'vivo_LivePhoto_*' -or $VariantKey -like 'vivo_LegacyLivePhoto_*') { 'vivo' }
              elseif ($VariantKey -like 'HUAWEI_MovingPhoto_honor-v2_*') { 'Honor' }
              elseif ($VariantKey -like 'HUAWEI_MovingPhoto_*') { 'Huawei' }
              elseif ($VariantKey -like 'MotionPhoto_*' -or $VariantKey -like 'MicroVideo_*') { 'Google' }
              else { 'Other' }

    $safeDetail = (($VariantKey -replace 'JPEG', 'JPG') -replace '\s*\(H\.265\)', '-H265') -replace '[^A-Za-z0-9+\-_]', '-'
    $safeDetail = ($safeDetail -replace '-{2,}', '-').Trim('-')
    return [PSCustomObject]@{
        TargetDevice = $device
        TargetTag    = "$device[$safeDetail]"
    }
}

function Resolve-VariantDestinationDir {
    param(
        [Parameter(Mandatory)][string]$OutputsRoot,
        [Parameter(Mandatory)][string]$Mode,
        [Parameter(Mandatory)][string]$TargetDevice,
        [Parameter(Mandatory)][string]$SampleId
    )
    switch ($Mode) {
        'TargetDevice' { return (Join-Path $OutputsRoot $TargetDevice) }
        'Flat'         { return $OutputsRoot }
        'Source'       { return (Join-Path $OutputsRoot $SampleId) }
        default        { return (Join-Path $OutputsRoot $TargetDevice) }
    }
}

function Build-SelfExplainingStem {
    param(
        [Parameter(Mandatory)][string]$SampleBaseName,
        [Parameter(Mandatory)][string]$SourceDevice,
        [Parameter(Mandatory)][string]$SourceFormat,
        [Parameter(Mandatory)][string]$TargetTag,
        [bool]$IsWarning
    )
    $warnSuffix = if ($IsWarning) { '__WARN' } else { '' }
    return "${SampleBaseName}__SRC[${SourceDevice}-${SourceFormat}]__TO__${TargetTag}${warnSuffix}"
}

function Resolve-UniqueStemForPair {
    param(
        [Parameter(Mandatory)][string]$DestinationDir,
        [Parameter(Mandatory)][string]$BaseStem,
        [Parameter(Mandatory)][string[]]$Extensions
    )
    $candidate = $BaseStem
    $n = 2
    while ($true) {
        $collision = $false
        foreach ($ext in $Extensions) {
            $p = Join-Path $DestinationDir ($candidate + $ext)
            if (Test-Path -LiteralPath $p) {
                $collision = $true
                break
            }
        }
        if (-not $collision) { return $candidate }
        $candidate = "${BaseStem} ($n)"
        $n++
    }
}

function Collect-EntrySourceFiles {
    param(
        [Parameter(Mandatory)]$Entry,
        [string[]]$SearchRoots = @(),
        [hashtable]$PreviousArchivedMap = @{},
        [string]$SampleId = '',
        [string]$VariantKey = ''
    )
    $found = New-Object 'System.Collections.Generic.List[string]'
    $seen = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)

    $candidates = New-Object 'System.Collections.Generic.List[string]'
    if ($null -ne $Entry.PSObject.Properties['Outcome'] -and $null -ne $Entry.Outcome -and
        $null -ne $Entry.Outcome.PSObject.Properties['CommittedOutputs'] -and $null -ne $Entry.Outcome.CommittedOutputs) {
        foreach ($co in @($Entry.Outcome.CommittedOutputs)) {
            if ($null -ne $co -and $null -ne $co.PSObject.Properties['Path'] -and -not [string]::IsNullOrWhiteSpace([string]$co.Path)) {
                [void]$candidates.Add([string]$co.Path)
            }
        }
    }
    foreach ($pProp in @('Output', 'ImageOutput', 'VideoOutput')) {
        if ($null -ne $Entry.PSObject.Properties[$pProp] -and -not [string]::IsNullOrWhiteSpace([string]$Entry.$pProp)) {
            [void]$candidates.Add([string]$Entry.$pProp)
        }
    }
    if (-not [string]::IsNullOrWhiteSpace($SampleId) -and -not [string]::IsNullOrWhiteSpace($VariantKey)) {
        $prevKey = "$SampleId|$VariantKey"
        if ($PreviousArchivedMap.ContainsKey($prevKey)) {
            foreach ($ap in @($PreviousArchivedMap[$prevKey])) {
                [void]$candidates.Add([string]$ap)
            }
        }
    }

    foreach ($c in $candidates) {
        if ((Test-Path -LiteralPath $c -PathType Leaf) -and $seen.Add($c)) {
            [void]$found.Add($c)
        }
    }

    # Fallback lookup in SearchRoots (e.g. after previous reorganization moved files)
    if ($found.Count -eq 0 -and $candidates.Count -gt 0 -and $SearchRoots.Count -gt 0) {
        $targetNames = @($candidates | ForEach-Object { [System.IO.Path]::GetFileName($_) } | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | Select-Object -Unique)
        foreach ($sr in $SearchRoots) {
            if (-not (Test-Path -LiteralPath $sr -PathType Container)) { continue }
            foreach ($tn in $targetNames) {
                $hit = Get-ChildItem -LiteralPath $sr -Recurse -File -Filter $tn -ErrorAction SilentlyContinue | Select-Object -First 1
                if ($null -ne $hit -and $seen.Add($hit.FullName)) {
                    [void]$found.Add($hit.FullName)
                }
            }
        }
    }

    return $found.ToArray()
}

function Format-MarkdownCell {
    param([string]$Text)
    if ([string]::IsNullOrEmpty($Text)) { return '' }
    return (($Text -replace '\r?\n', ' ') -replace '\|', '\|').Trim()
}

function Format-SizeMB {
    param([long]$Bytes)
    return [math]::Round($Bytes / 1MB, 2)
}

# ── Main execution ────────────────────────────────────────────────────────────

$overallSw = [System.Diagnostics.Stopwatch]::StartNew()
$cliExe = if ($ReorganizeOnly) { '' } else { Resolve-CliExecutable -ExplicitPath $CliPath -Config $Configuration -ShouldBuild ([bool]$Build) }

Write-Host "=== Live Photo Box: All-Variants Real-Sample Matrix ===" -ForegroundColor Cyan
if (-not [string]::IsNullOrEmpty($cliExe)) {
    Write-Host "CLI:       $cliExe" -ForegroundColor Gray
}
Write-Host "InputDir:  $inputRootFull (read-only)" -ForegroundColor Gray
Write-Host "CacheDir:  $cacheRootFull" -ForegroundColor Gray
Write-Host "OutputDir: $outputRootFull" -ForegroundColor Gray
Write-Host "Layout:    GroupBy=$GroupBy | ExcludeSameDevice=$([bool]$ExcludeSameDevice) | ReorganizeOnly=$([bool]$ReorganizeOnly)" -ForegroundColor Gray
Write-Host "Options:   Parallel=$Parallel | IncludeSplitVariants=$([bool]$IncludeSplitVariants) | DryRun=$([bool]$DryRun)" -ForegroundColor Gray

$outputsRoot = Join-Path $outputRootFull 'outputs'
$logsRoot    = Join-Path $outputRootFull 'logs'
$resultsRoot = Join-Path $outputRootFull 'results'
$stagingRoot = Join-Path $outputRootFull '_staging'

if (-not $DryRun) {
    foreach ($dir in @($outputRootFull, $outputsRoot, $logsRoot, $resultsRoot)) {
        if (-not (Test-Path -LiteralPath $dir)) {
            New-Item -ItemType Directory -Path $dir -Force | Out-Null
        }
    }
}

if (-not $ReorganizeOnly) {
    $infoRun = Invoke-CliProcess -ExePath $cliExe -Arguments @('--info') -WorkingDirectory $repoRoot
    if ($infoRun.ExitCode -ne 0) {
        throw "CLI --info failed (exit $($infoRun.ExitCode)): $($infoRun.StdErr)"
    }
    Write-Utf8File -Path (Join-Path $logsRoot 'cli-info.txt') -Content $infoRun.StdOut
}

$syncStats = Sync-SampleCache -SourceRoot $inputRootFull -TargetRoot $cacheRootFull
Write-Host "Cache:     $($syncStats.TotalFiles) files ($($syncStats.Copied) copied, $($syncStats.Reused) reused, $($syncStats.Removed) pruned)" -ForegroundColor Gray

$discovered = Discover-Samples -CacheRoot $cacheRootFull
$selectedSamples = @($discovered.Samples | Where-Object {
    ($_.Id -like $Filter) -or ($_.DisplayName -like $Filter) -or ($_.BaseName -like $Filter)
})

if ($selectedSamples.Count -eq 0) {
    throw "No samples matched filter '$Filter' in '$inputRootFull'."
}

Write-Host "Samples:   $($selectedSamples.Count) selected (out of $($discovered.Samples.Count) discovered; $($discovered.UnmatchedVideos.Count) unmatched videos)" -ForegroundColor Cyan

# Load previous archived path map (helpful when -ReorganizeOnly runs multiple times across layouts)
$previousArchivedMap = @{}
$prevSummaryPath = Join-Path $resultsRoot 'summary.json'
if ($ReorganizeOnly -and (Test-Path -LiteralPath $prevSummaryPath -PathType Leaf)) {
    try {
        $prevSum = Get-Content -LiteralPath $prevSummaryPath -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($null -ne $prevSum -and $null -ne $prevSum.PSObject.Properties['Samples']) {
            foreach ($ps in @($prevSum.Samples)) {
                if ($null -ne $ps.PSObject.Properties['Variants']) {
                    foreach ($pv in @($ps.Variants)) {
                        if ($null -ne $pv.PSObject.Properties['ArchivedOutputs'] -and @($pv.ArchivedOutputs).Count -gt 0) {
                            $previousArchivedMap["$($ps.SampleId)|$($pv.VariantKey)"] = @($pv.ArchivedOutputs)
                        }
                    }
                }
                if ($null -ne $ps.PSObject.Properties['Split'] -and $null -ne $ps.Split -and $null -ne $ps.Split.PSObject.Properties['Entries']) {
                    foreach ($pse in @($ps.Split.Entries)) {
                        if ($null -ne $pse.PSObject.Properties['ArchivedOutputs'] -and @($pse.ArchivedOutputs).Count -gt 0) {
                            $previousArchivedMap["$($ps.SampleId)|split|$($pse.Name)"] = @($pse.ArchivedOutputs)
                        }
                    }
                }
            }
        }
    }
    catch {
    }
}

# Prepare staging directory for real runs or reorganization
$reorgStagingDir = Join-Path $outputRootFull '_reorg_staging'
if ($ReorganizeOnly) {
    if (Test-Path -LiteralPath $reorgStagingDir) { Remove-Item -LiteralPath $reorgStagingDir -Recurse -Force }
    if (Test-Path -LiteralPath $outputsRoot) {
        Move-Item -LiteralPath $outputsRoot -Destination $reorgStagingDir -Force
    }
    New-Item -ItemType Directory -Path $outputsRoot -Force | Out-Null
}
elseif (-not $DryRun) {
    if (Test-Path -LiteralPath $stagingRoot) { Remove-Item -LiteralPath $stagingRoot -Recurse -Force }
    New-Item -ItemType Directory -Path $stagingRoot -Force | Out-Null
    if (-not $NoCleanSampleOutput -and -not $Resume -and $Filter -eq '*' -and (Test-Path -LiteralPath $outputsRoot)) {
        Remove-Item -LiteralPath $outputsRoot -Recurse -Force
        New-Item -ItemType Directory -Path $outputsRoot -Force | Out-Null
    }
}

$sampleResults = New-Object System.Collections.ArrayList
$variantKeysOrdered = New-Object System.Collections.ArrayList
$variantKeySet = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::Ordinal)

$idx = 0
foreach ($sample in $selectedSamples) {
    $idx++
    $sampleStageParent = if ($ReorganizeOnly) { $reorgStagingDir } else { Join-Path $stagingRoot $sample.Id }
    $mergeLogPath = Join-Path $logsRoot "$($sample.Id).merge.json"

    $reusedFromLog = $false
    $mergeRun = $null
    $parsedMerge = $null
    $parseError = $null

    if ($ReorganizeOnly) {
        if (-not (Test-Path -LiteralPath $mergeLogPath -PathType Leaf)) {
            throw "-ReorganizeOnly requires existing merge log for sample '$($sample.Id)': $mergeLogPath"
        }
        $cachedJson = Get-Content -LiteralPath $mergeLogPath -Raw -Encoding UTF8 | ConvertFrom-Json
        $parsedMerge = $cachedJson
        $reusedFromLog = $true
        $mergeRun = [PSCustomObject]@{
            ExitCode   = if ($null -ne $cachedJson.files -and @($cachedJson.files | Where-Object { (Classify-EntryLevel $_) -eq 'red' }).Count -gt 0) { 1 }
                         elseif ($null -ne $cachedJson.files -and @($cachedJson.files | Where-Object { (Classify-EntryLevel $_) -eq 'yellow' }).Count -gt 0) { 2 }
                         else { 0 }
            DurationMs = 0.0
        }
        Write-Host ("`n[{0}/{1}] {2} ({3}) [REORGANIZE from existing log]" -f $idx, $selectedSamples.Count, $sample.DisplayName, $sample.Kind) -ForegroundColor DarkCyan
    }
    elseif ($Resume -and -not $DryRun -and (Test-Path -LiteralPath $mergeLogPath -PathType Leaf)) {
        try {
            $cachedJson = Get-Content -LiteralPath $mergeLogPath -Raw -Encoding UTF8 | ConvertFrom-Json
            if ($null -ne $cachedJson -and $cachedJson.status -eq 'completed' -and $null -ne $cachedJson.files -and @($cachedJson.files).Count -gt 0) {
                $parsedMerge = $cachedJson
                $reusedFromLog = $true
                $mergeRun = [PSCustomObject]@{
                    ExitCode   = if (@($cachedJson.files | Where-Object { (Classify-EntryLevel $_) -eq 'red' }).Count -gt 0) { 1 }
                                 elseif (@($cachedJson.files | Where-Object { (Classify-EntryLevel $_) -eq 'yellow' }).Count -gt 0) { 2 }
                                 else { 0 }
                    DurationMs = 0.0
                }
            }
        }
        catch {
            $parsedMerge = $null
        }
    }

    if (-not $reusedFromLog) {
        if (-not $DryRun) {
            if (Test-Path -LiteralPath $sampleStageParent) {
                Remove-Item -LiteralPath $sampleStageParent -Recurse -Force
            }
            New-Item -ItemType Directory -Path $sampleStageParent -Force | Out-Null
        }

        Write-Host ("`n[{0}/{1}] {2} ({3}) ..." -f $idx, $selectedSamples.Count, $sample.DisplayName, $sample.Kind) -ForegroundColor Yellow

        $mergeArgs = New-Object System.Collections.ArrayList
        [void]$mergeArgs.Add('merge')
        [void]$mergeArgs.Add($sample.ImagePath)
        if ($null -ne $sample.VideoPath) {
            [void]$mergeArgs.Add($sample.VideoPath)
        }
        [void]$mergeArgs.Add('--all-variants')
        [void]$mergeArgs.Add('-o')
        [void]$mergeArgs.Add($sampleStageParent)
        [void]$mergeArgs.Add('-j')
        [void]$mergeArgs.Add([string]$Parallel)
        [void]$mergeArgs.Add('-y')
        [void]$mergeArgs.Add('-w')
        [void]$mergeArgs.Add('--json')
        if ($DryRun) {
            [void]$mergeArgs.Add('--dry-run')
        }

        $mergeRun = Invoke-CliProcess -ExePath $cliExe -Arguments @($mergeArgs.ToArray()) -WorkingDirectory $repoRoot
        Write-Utf8File -Path $mergeLogPath -Content $mergeRun.StdOut
        if (-not [string]::IsNullOrWhiteSpace($mergeRun.StdErr)) {
            Write-Utf8File -Path (Join-Path $logsRoot "$($sample.Id).merge.stderr.txt") -Content $mergeRun.StdErr
        }

        try {
            $parsedMerge = $mergeRun.StdOut | ConvertFrom-Json
        }
        catch {
            $parseError = $_.Exception.Message
        }
    }

    $mergeEntries = if ($null -ne $parsedMerge -and $null -ne $parsedMerge.files) { @($parsedMerge.files) } else { @() }
    $sourceDevice = Resolve-SourceDevice -Sample $sample -Entries $mergeEntries
    $sourceFormat = Resolve-SourceFormatLabel -Sample $sample -Entries $mergeEntries

    $variantRecords = New-Object System.Collections.ArrayList
    $greenCount   = 0
    $yellowCount  = 0
    $redCount     = 0
    $skippedCount = 0
    $sampleArchivedFiles = 0
    $sampleArchivedBytes = 0L

    if ($mergeEntries.Count -gt 0) {
        foreach ($entry in $mergeEntries) {
            $vKey = Get-VariantKey -EntryName ([string]$entry.Name) -BaseName $sample.BaseName
            if ($variantKeySet.Add($vKey)) {
                [void]$variantKeysOrdered.Add($vKey)
            }

            $spec = Resolve-TargetVariantSpec -VariantKey $vKey
            $skipSame = [bool]$ExcludeSameDevice -and ($sourceDevice -ne 'Unknown') -and ($spec.TargetDevice -ceq $sourceDevice)

            $level = if ($skipSame) { 'skipped' } else { Classify-EntryLevel -Entry $entry }
            switch ($level) {
                'green'   { $greenCount++ }
                'yellow'  { $yellowCount++ }
                'skipped' { $skippedCount++ }
                default   { $redCount++ }
            }

            $diagStage = ''
            $diagCategory = ''
            $isolationDir = ''
            $committedPaths = @()
            $finalPreservation = ''
            if ($null -ne $entry.PSObject.Properties['Outcome'] -and $null -ne $entry.Outcome) {
                $oc = $entry.Outcome
                if ($null -ne $oc.PSObject.Properties['Diagnostic'] -and $null -ne $oc.Diagnostic) {
                    $diagStage = [string]$oc.Diagnostic.Stage
                    $diagCategory = [string]$oc.Diagnostic.Category
                }
                if ($null -ne $oc.PSObject.Properties['IsolationDirectory'] -and $null -ne $oc.IsolationDirectory) {
                    $isolationDir = [string]$oc.IsolationDirectory
                }
                if ($null -ne $oc.PSObject.Properties['FinalTargetPreservation'] -and $null -ne $oc.FinalTargetPreservation) {
                    $finalPreservation = [string]$oc.FinalTargetPreservation
                }
                if ($null -ne $oc.PSObject.Properties['CommittedOutputs'] -and $null -ne $oc.CommittedOutputs) {
                    $committedPaths = @($oc.CommittedOutputs | ForEach-Object { [string]$_.Path } | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
                }
            }

            $notCarriedSummary = @()
            if ($null -ne $entry.PSObject.Properties['NotCarried'] -and $null -ne $entry.NotCarried) {
                $notCarriedSummary = @($entry.NotCarried | ForEach-Object {
                    if ($_ -is [string]) { $_ }
                    elseif ($null -ne $_.PSObject.Properties['Name'] -and $null -ne $_.PSObject.Properties['Reason']) { "$($_.Name): $($_.Reason)" }
                    else { ($_ | ConvertTo-Json -Compress) }
                })
            }

            $destDir = Resolve-VariantDestinationDir -OutputsRoot $outputsRoot -Mode $GroupBy -TargetDevice $spec.TargetDevice -SampleId $sample.Id
            $stemBase = Build-SelfExplainingStem -SampleBaseName $sample.BaseName -SourceDevice $sourceDevice -SourceFormat $sourceFormat -TargetTag $spec.TargetTag -IsWarning ($level -eq 'yellow')
            $archivedOutputs = @()
            $plannedStem = $stemBase

            if ($skipSame) {
                # Do not archive same-device variant when -ExcludeSameDevice is active
            }
            elseif ($DryRun) {
                $plannedOutputs = @()
                if ($spec.TargetTag -match '-(HEIC\+MOV|JPG\+MOV)\]$') {
                    $extImg = if ($Matches[1].StartsWith('HEIC')) { '.heic' } else { '.jpg' }
                    $plannedOutputs = @((Join-Path $destDir "${stemBase}${extImg}"), (Join-Path $destDir "${stemBase}.MOV"))
                }
                elseif ($spec.TargetTag -match '^vivo\[Legacy-JPG\+MP4\]$') {
                    $plannedOutputs = @((Join-Path $destDir "${stemBase}.jpg"), (Join-Path $destDir "${stemBase}.MP4"))
                }
                elseif ($spec.TargetTag -match 'HEIC') {
                    $plannedOutputs = @((Join-Path $destDir "${stemBase}.heic"))
                }
                else {
                    $plannedOutputs = @((Join-Path $destDir "${stemBase}.jpg"))
                }
                $archivedOutputs = $plannedOutputs
            }
            elseif ($level -in @('green', 'yellow')) {
                $searchRoots = @($sampleStageParent, $outputsRoot)
                $sourceFiles = @(Collect-EntrySourceFiles -Entry $entry -SearchRoots $searchRoots -PreviousArchivedMap $previousArchivedMap -SampleId $sample.Id -VariantKey $vKey)
                if ($sourceFiles.Count -gt 0) {
                    if (-not (Test-Path -LiteralPath $destDir)) {
                        New-Item -ItemType Directory -Path $destDir -Force | Out-Null
                    }
                    $exts = @($sourceFiles | ForEach-Object { [System.IO.Path]::GetExtension($_) })
                    $uniqueStem = Resolve-UniqueStemForPair -DestinationDir $destDir -BaseStem $stemBase -Extensions $exts
                    $plannedStem = $uniqueStem
                    $archivedList = New-Object 'System.Collections.Generic.List[string]'
                    foreach ($sf in $sourceFiles) {
                        $ext = [System.IO.Path]::GetExtension($sf)
                        $dstFile = Join-Path $destDir "${uniqueStem}${ext}"
                        if ($ReorganizeOnly) {
                            Move-Item -LiteralPath $sf -Destination $dstFile -Force
                        }
                        else {
                            Move-Item -LiteralPath $sf -Destination $dstFile -Force
                        }
                        $fi = Get-Item -LiteralPath $dstFile
                        $sampleArchivedFiles++
                        $sampleArchivedBytes += $fi.Length
                        [void]$archivedList.Add($dstFile)
                    }
                    $archivedOutputs = @($archivedList.ToArray())
                }
            }

            [void]$variantRecords.Add([PSCustomObject]@{
                VariantKey        = $vKey
                EntryName         = [string]$entry.Name
                TargetVersion     = [string]$entry.TargetVersion
                SourceDevice      = $sourceDevice
                SourceFormat      = $sourceFormat
                TargetDevice      = $spec.TargetDevice
                TargetTag         = $spec.TargetTag
                SkippedSameDevice = $skipSame
                Status            = if ($skipSame) { 'skipped-same-device' } else { [string]$entry.Status }
                Level             = $level
                Reason            = if ($skipSame) { "Excluded by -ExcludeSameDevice (Source=$sourceDevice, Target=$($spec.TargetDevice))" } else { [string]$entry.Reason }
                Output            = [string]$entry.Output
                ArchivedOutputs   = $archivedOutputs
                PlannedStem       = $plannedStem
                CommittedOutputs  = $committedPaths
                IsolationDir      = $isolationDir
                DiagnosticStage   = $diagStage
                DiagnosticCat     = $diagCategory
                Preservation      = $finalPreservation
                NotCarried        = $notCarriedSummary
            })
        }
    }
    else {
        $redCount = 1
    }

    # Optional split --all-variants
    $splitSummary = $null
    if ($IncludeSplitVariants) {
        $splitLogPath = Join-Path $logsRoot "$($sample.Id).split.json"
        $splitRun = $null
        $parsedSplit = $null

        if ($ReorganizeOnly) {
            if (Test-Path -LiteralPath $splitLogPath -PathType Leaf) {
                try { $parsedSplit = Get-Content -LiteralPath $splitLogPath -Raw -Encoding UTF8 | ConvertFrom-Json } catch { }
            }
            $splitRun = [PSCustomObject]@{ ExitCode = 0; DurationMs = 0.0 }
        }
        else {
            $splitArgs = New-Object System.Collections.ArrayList
            [void]$splitArgs.Add('split')
            [void]$splitArgs.Add($sample.ImagePath)
            if ($null -ne $sample.VideoPath) {
                [void]$splitArgs.Add('--companion')
                [void]$splitArgs.Add($sample.VideoPath)
            }
            [void]$splitArgs.Add('--all-variants')
            [void]$splitArgs.Add('-o')
            [void]$splitArgs.Add($sampleStageParent)
            [void]$splitArgs.Add('-j')
            [void]$splitArgs.Add([string]$Parallel)
            [void]$splitArgs.Add('-y')
            [void]$splitArgs.Add('-w')
            [void]$splitArgs.Add('--json')
            if ($DryRun) {
                [void]$splitArgs.Add('--dry-run')
            }

            $splitRun = Invoke-CliProcess -ExePath $cliExe -Arguments @($splitArgs.ToArray()) -WorkingDirectory $repoRoot
            Write-Utf8File -Path $splitLogPath -Content $splitRun.StdOut
            if (-not [string]::IsNullOrWhiteSpace($splitRun.StdErr)) {
                Write-Utf8File -Path (Join-Path $logsRoot "$($sample.Id).split.stderr.txt") -Content $splitRun.StdErr
            }
            try { $parsedSplit = $splitRun.StdOut | ConvertFrom-Json } catch { }
        }

        $sGreen = 0; $sYellow = 0; $sRed = 0
        $splitEntries = @()
        if ($null -ne $parsedSplit -and $null -ne $parsedSplit.files) {
            foreach ($se in @($parsedSplit.files)) {
                $lvl = Classify-EntryLevel -Entry $se
                if ($lvl -eq 'green') { $sGreen++ } elseif ($lvl -eq 'yellow') { $sYellow++ } else { $sRed++ }

                $splitTag = "Split[$([string]$se.Name)]"
                $splitDestDir = Resolve-VariantDestinationDir -OutputsRoot $outputsRoot -Mode $GroupBy -TargetDevice 'Split' -SampleId $sample.Id
                $splitBaseStem = Build-SelfExplainingStem -SampleBaseName $sample.BaseName -SourceDevice $sourceDevice -SourceFormat $sourceFormat -TargetTag $splitTag -IsWarning ($lvl -eq 'yellow')
                $splitArchived = @()
                if (-not $DryRun -and $lvl -in @('green', 'yellow')) {
                    $splitSources = @(Collect-EntrySourceFiles -Entry $se -SearchRoots @($sampleStageParent, $outputsRoot) -PreviousArchivedMap $previousArchivedMap -SampleId $sample.Id -VariantKey "split|$([string]$se.Name)")
                    if ($splitSources.Count -gt 0) {
                        if (-not (Test-Path -LiteralPath $splitDestDir)) {
                            New-Item -ItemType Directory -Path $splitDestDir -Force | Out-Null
                        }
                        $exts = @($splitSources | ForEach-Object { [System.IO.Path]::GetExtension($_) })
                        $uStem = Resolve-UniqueStemForPair -DestinationDir $splitDestDir -BaseStem $splitBaseStem -Extensions $exts
                        foreach ($ssf in $splitSources) {
                            $dst = Join-Path $splitDestDir ($uStem + [System.IO.Path]::GetExtension($ssf))
                            Move-Item -LiteralPath $ssf -Destination $dst -Force
                            $fi = Get-Item -LiteralPath $dst
                            $sampleArchivedFiles++
                            $sampleArchivedBytes += $fi.Length
                            $splitArchived += $dst
                        }
                    }
                }

                $splitEntries += [PSCustomObject]@{
                    Name            = [string]$se.Name
                    Status          = [string]$se.Status
                    Level           = $lvl
                    Reason          = [string]$se.Reason
                    ImageOutput     = [string]$se.ImageOutput
                    VideoOutput     = [string]$se.VideoOutput
                    ArchivedOutputs = $splitArchived
                }
            }
        }
        $splitSummary = [PSCustomObject]@{
            ExitCode   = $splitRun.ExitCode
            DurationMs = $splitRun.DurationMs
            Green      = $sGreen
            Yellow     = $sYellow
            Red        = $sRed
            Entries    = $splitEntries
        }
    }

    # Clean per-sample staging immediately to avoid double disk usage during large batch runs
    if (-not $DryRun -and -not $ReorganizeOnly -and (Test-Path -LiteralPath $sampleStageParent)) {
        Remove-Item -LiteralPath $sampleStageParent -Recurse -Force -ErrorAction SilentlyContinue
    }

    $color = if ($redCount -gt 0) { 'Red' } elseif ($yellowCount -gt 0) { 'Yellow' } else { 'Green' }
    Write-Host ("    Done in {0}s | src={1}/{2} | green={3}, yellow={4}, red={5}, skipped={6} | archived={7} ({8} MB)" -f `
        [math]::Round($mergeRun.DurationMs / 1000.0, 1), $sourceDevice, $sourceFormat, $greenCount, $yellowCount, $redCount, $skippedCount, $sampleArchivedFiles, (Format-SizeMB $sampleArchivedBytes)) -ForegroundColor $color

    if ($null -ne $parseError) {
        Write-Host "    JSON parse error: $parseError" -ForegroundColor Red
    }

    [void]$sampleResults.Add([PSCustomObject]@{
        SampleId       = $sample.Id
        DisplayName    = $sample.DisplayName
        BaseName       = $sample.BaseName
        Kind           = $sample.Kind
        SourceDevice   = $sourceDevice
        SourceFormat   = $sourceFormat
        ImageBytes     = $sample.ImageBytes
        VideoBytes     = $sample.VideoBytes
        MergeExitCode  = $mergeRun.ExitCode
        MergeDurationS = [math]::Round($mergeRun.DurationMs / 1000.0, 2)
        MergeParseErr  = $parseError
        Green          = $greenCount
        Yellow         = $yellowCount
        Red            = $redCount
        Skipped        = $skippedCount
        TotalVariants  = $variantRecords.Count
        ProducedFiles  = $sampleArchivedFiles
        ProducedBytes  = $sampleArchivedBytes
        Variants       = @($variantRecords.ToArray())
        Split          = $splitSummary
    })
}

# Remove temporary staging roots
if (-not $DryRun) {
    foreach ($tmpDir in @($stagingRoot, $reorgStagingDir)) {
        if (Test-Path -LiteralPath $tmpDir) {
            Remove-Item -LiteralPath $tmpDir -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}

$overallSw.Stop()

$totalGreen   = 0
$totalYellow  = 0
$totalRed     = 0
$totalSkipped = 0
$totalCases   = 0
$totalFiles   = 0
$totalBytes   = 0L
foreach ($sr in $sampleResults) {
    $totalGreen   += [int]$sr.Green
    $totalYellow  += [int]$sr.Yellow
    $totalRed     += [int]$sr.Red
    $totalSkipped += [int]$sr.Skipped
    $totalCases   += [int]$sr.TotalVariants
    $totalFiles   += [int]$sr.ProducedFiles
    $totalBytes   += [long]$sr.ProducedBytes
}

# Aggregate per target variant
$variantSummary = foreach ($vk in $variantKeysOrdered) {
    $vg = 0; $vy = 0; $vr = 0; $vs = 0
    foreach ($sr in $sampleResults) {
        $match = $sr.Variants | Where-Object { $_.VariantKey -eq $vk } | Select-Object -First 1
        if ($null -ne $match) {
            switch ($match.Level) {
                'green'   { $vg++ }
                'yellow'  { $vy++ }
                'skipped' { $vs++ }
                default   { $vr++ }
            }
        }
    }
    $spec = Resolve-TargetVariantSpec -VariantKey $vk
    [PSCustomObject]@{
        VariantKey   = $vk
        TargetDevice = $spec.TargetDevice
        TargetTag    = $spec.TargetTag
        Green        = $vg
        Yellow       = $vy
        Red          = $vr
        Skipped      = $vs
        Total        = $vg + $vy + $vr + $vs
    }
}

# Aggregate per target device folder
$deviceOrder = @('Apple', 'OPPO', 'Samsung', 'vivo', 'Huawei', 'Honor', 'Google', 'Other')
$discoveredDevices = @($sampleResults | ForEach-Object { $_.Variants } | ForEach-Object { $_.TargetDevice } | Select-Object -Unique)
$orderedDevices = @($deviceOrder | Where-Object { $discoveredDevices -contains $_ }) + @($discoveredDevices | Where-Object { $deviceOrder -notcontains $_ })

$targetDeviceSummary = foreach ($dev in $orderedDevices) {
    $dg = 0; $dy = 0; $dr = 0; $ds = 0; $df = 0; $db = 0L
    foreach ($sr in $sampleResults) {
        foreach ($v in @($sr.Variants | Where-Object { $_.TargetDevice -eq $dev })) {
            switch ($v.Level) {
                'green'   { $dg++ }
                'yellow'  { $dy++ }
                'skipped' { $ds++ }
                default   { $dr++ }
            }
            if (-not $DryRun) {
                foreach ($ao in @($v.ArchivedOutputs)) {
                    if (Test-Path -LiteralPath $ao -PathType Leaf) {
                        $df++
                        $db += (Get-Item -LiteralPath $ao).Length
                    }
                }
            }
        }
    }
    $devOutDir = switch ($GroupBy) {
        'TargetDevice' { "outputs/$dev" }
        'Flat'         { 'outputs/' }
        'Source'       { 'outputs/<SampleId>' }
    }
    [PSCustomObject]@{
        TargetDevice  = $dev
        Cases         = $dg + $dy + $dr + $ds
        Green         = $dg
        Yellow        = $dy
        Red           = $dr
        Skipped       = $ds
        ArchivedFiles = $df
        ArchivedMB    = Format-SizeMB $db
        OutputDir     = $devOutDir
    }
}

if ($IncludeSplitVariants) {
    $sg = 0; $sy = 0; $srCount = 0; $sf = 0; $sb = 0L
    foreach ($sr in $sampleResults) {
        if ($null -ne $sr.Split -and $null -ne $sr.Split.Entries) {
            foreach ($se in @($sr.Split.Entries)) {
                if ($se.Level -eq 'green') { $sg++ } elseif ($se.Level -eq 'yellow') { $sy++ } else { $srCount++ }
                if (-not $DryRun) {
                    foreach ($ao in @($se.ArchivedOutputs)) {
                        if (Test-Path -LiteralPath $ao -PathType Leaf) {
                            $sf++
                            $sb += (Get-Item -LiteralPath $ao).Length
                        }
                    }
                }
            }
        }
    }
    $splitOutDir = switch ($GroupBy) {
        'TargetDevice' { 'outputs/Split' }
        'Flat'         { 'outputs/' }
        'Source'       { 'outputs/<SampleId>' }
    }
    $targetDeviceSummary = @($targetDeviceSummary) + @([PSCustomObject]@{
        TargetDevice  = 'Split'
        Cases         = $sg + $sy + $srCount
        Green         = $sg
        Yellow        = $sy
        Red           = $srCount
        Skipped       = 0
        ArchivedFiles = $sf
        ArchivedMB    = Format-SizeMB $sb
        OutputDir     = $splitOutDir
    })
}

$summaryObj = [PSCustomObject]@{
    GeneratedAtUtc    = [DateTime]::UtcNow.ToString('o')
    CliPath           = $cliExe
    InputDir          = $inputRootFull
    CacheDir          = $cacheRootFull
    OutputDir         = $outputRootFull
    GroupBy           = $GroupBy
    ExcludeSameDevice = [bool]$ExcludeSameDevice
    ReorganizeOnly    = [bool]$ReorganizeOnly
    Configuration     = $Configuration
    Parallel          = $Parallel
    DryRun            = [bool]$DryRun
    IncludeSplit      = [bool]$IncludeSplitVariants
    TotalDurationS    = [math]::Round($overallSw.Elapsed.TotalSeconds, 2)
    SampleCount       = $sampleResults.Count
    UnmatchedVideos   = $discovered.UnmatchedVideos
    Totals            = [PSCustomObject]@{
        Cases         = $totalCases
        Green         = $totalGreen
        Yellow        = $totalYellow
        Red           = $totalRed
        Skipped       = $totalSkipped
        ArchivedFiles = $totalFiles
        ArchivedMB    = Format-SizeMB $totalBytes
        ProducedFiles = $totalFiles
        ProducedMB    = Format-SizeMB $totalBytes
    }
    ByTargetDevice    = @($targetDeviceSummary)
    ByVariant         = @($variantSummary)
    Samples           = @($sampleResults.ToArray())
}

$summaryJsonPath = Join-Path $resultsRoot 'summary.json'
Write-Utf8File -Path $summaryJsonPath -Content ($summaryObj | ConvertTo-Json -Depth 10)

# ── Build Markdown report ─────────────────────────────────────────────────────

$md = New-Object System.Text.StringBuilder
[void]$md.AppendLine('# All-Variants 全机型实况导出矩阵报告')
[void]$md.AppendLine()
[void]$md.AppendLine("- **生成时间 (UTC)**：$($summaryObj.GeneratedAtUtc)")
if (-not [string]::IsNullOrEmpty($cliExe)) {
    [void]$md.AppendLine("- **CLI 路径**：``$cliExe``")
    $binDirForReport = Split-Path -Path $cliExe -Parent
    $binMeta = @('lpb.exe', 'LivePhotoBox.Core.dll', 'LivePhotoBox.Native.dll') | ForEach-Object {
        $bp = Join-Path $binDirForReport $_
        if (Test-Path -LiteralPath $bp -PathType Leaf) {
            $bi = Get-Item -LiteralPath $bp
            "{0}={1:yyyy-MM-dd HH:mm:ss}" -f $_, $bi.LastWriteTime
        }
    }
    if ($binMeta.Count -gt 0) {
        [void]$md.AppendLine("- **二进制构建时间**：``$($binMeta -join ' | ')``")
    }
}
[void]$md.AppendLine("- **原始样本目录（只读）**：``$inputRootFull``")
[void]$md.AppendLine("- **导出成品根目录**：``$outputsRoot``")
[void]$md.AppendLine("- **归档模式**：``GroupBy=$GroupBy`` | ``ExcludeSameDevice=$([bool]$ExcludeSameDevice)`` | ``ReorganizeOnly=$([bool]$ReorganizeOnly)`` | ``DryRun=$([bool]$DryRun)``")
[void]$md.AppendLine("- **总耗时**：$($summaryObj.TotalDurationS) s（并发 ``-j $Parallel``）")
[void]$md.AppendLine("- **总计**：**$($sampleResults.Count)** 组样本 × **$($variantKeysOrdered.Count)** 变体 = **$totalCases** 个用例 → ✅ 绿灯 **$totalGreen** | 🟡 黄灯隔离 **$totalYellow** | ❌ 红灯失败 **$totalRed** | ⏭️ 跳过同设备 **$totalSkipped** | 归档文件 **$totalFiles** 个（$(Format-SizeMB $totalBytes) MB）")
if ($discovered.UnmatchedVideos.Count -gt 0) {
    [void]$md.AppendLine("- **未配对孤立视频**：$($discovered.UnmatchedVideos -join ', ')")
}
[void]$md.AppendLine()

[void]$md.AppendLine('## 1. 按目标手机目录汇总')
[void]$md.AppendLine()
[void]$md.AppendLine('| 目标目录/设备 | ✅ 绿 | 🟡 黄 | ❌ 红 | ⏭️ 跳过同设备 | 用例总数 | 归档文件数 | 体积(MB) | 输出路径 |')
[void]$md.AppendLine('|---|---:|---:|---:|---:|---:|---:|---:|---|')
foreach ($tds in @($targetDeviceSummary)) {
    [void]$md.AppendLine("| **$($tds.TargetDevice)** | $($tds.Green) | $($tds.Yellow) | $($tds.Red) | $($tds.Skipped) | $($tds.Cases) | $($tds.ArchivedFiles) | $($tds.ArchivedMB) | ``$($tds.OutputDir)`` |")
}
[void]$md.AppendLine()

[void]$md.AppendLine('## 2. 按源样本汇总')
[void]$md.AppendLine()
[void]$md.AppendLine('| # | 源样本 | 识别源设备/格式 | 类型 | 耗时(s) | ✅ 绿 | 🟡 黄 | ❌ 红 | ⏭️ 跳过 | 归档文件 | 体积(MB) |')
[void]$md.AppendLine('|---:|---|---|---|---:|---:|---:|---:|---:|---:|---:|')
$rowNum = 0
foreach ($sr in $sampleResults) {
    $rowNum++
    [void]$md.AppendLine("| $rowNum | $(Format-MarkdownCell $sr.DisplayName) | ``$($sr.SourceDevice)-$($sr.SourceFormat)`` | $($sr.Kind) | $($sr.MergeDurationS) | $($sr.Green) | $($sr.Yellow) | $($sr.Red) | $($sr.Skipped) | $($sr.ProducedFiles) | $(Format-SizeMB $sr.ProducedBytes) |")
}
[void]$md.AppendLine()

[void]$md.AppendLine('## 3. 按目标协议变体汇总（跨全部样本）')
[void]$md.AppendLine()
[void]$md.AppendLine('| 目标协议变体 | 简称标签 | ✅ 绿 | 🟡 黄 | ❌ 红 | ⏭️ 跳过 | 总样本 | 状态概览 |')
[void]$md.AppendLine('|---|---|---:|---:|---:|---:|---:|---|')
foreach ($vs in $variantSummary) {
    $badge = if ($vs.Red -eq 0 -and $vs.Yellow -eq 0 -and $vs.Green -gt 0) { '✅ 全通' }
             elseif ($vs.Red -eq 0 -and ($vs.Green + $vs.Yellow) -gt 0) { '🟡 全可用(含隔离)' }
             elseif ($vs.Green -eq 0 -and $vs.Yellow -eq 0 -and $vs.Red -eq 0) { '⏭️ 全跳过' }
             elseif ($vs.Green -eq 0 -and $vs.Yellow -eq 0) { '❌ 全失败' }
             else { '⚠️ 部分失败' }
    [void]$md.AppendLine("| ``$($vs.VariantKey)`` | ``$($vs.TargetTag)`` | $($vs.Green) | $($vs.Yellow) | $($vs.Red) | $($vs.Skipped) | $($vs.Total) | $badge |")
}
[void]$md.AppendLine()

[void]$md.AppendLine('## 4. 全矩阵总览（目标变体 × 源样本）')
[void]$md.AppendLine()
[void]$md.AppendLine('> 图例：`✅` 通过 | `🟡` 黄灯隔离（文件名含 `__WARN`） | `❌` 失败 | `⏭️` 跳过同设备 | `—` 无记录')
[void]$md.AppendLine()
$headerCols = @('目标协议变体') + @($sampleResults | ForEach-Object { Format-MarkdownCell $_.SampleId })
[void]$md.AppendLine('| ' + ($headerCols -join ' | ') + ' |')
[void]$md.AppendLine('|' + ((@('---') * $headerCols.Count) -join '|') + '|')
foreach ($vk in $variantKeysOrdered) {
    $cells = New-Object System.Collections.ArrayList
    [void]$cells.Add("``$vk``")
    foreach ($sr in $sampleResults) {
        $m = $sr.Variants | Where-Object { $_.VariantKey -eq $vk } | Select-Object -First 1
        if ($null -eq $m) {
            [void]$cells.Add('—')
        }
        elseif ($m.Level -eq 'green') {
            [void]$cells.Add('✅')
        }
        elseif ($m.Level -eq 'yellow') {
            [void]$cells.Add('🟡')
        }
        elseif ($m.Level -eq 'skipped') {
            [void]$cells.Add('⏭️')
        }
        else {
            [void]$cells.Add('❌')
        }
    }
    [void]$md.AppendLine('| ' + ($cells -join ' | ') + ' |')
}
[void]$md.AppendLine()

# Warnings & Failures details (exclude skipped-same-device)
$nonGreen = New-Object System.Collections.ArrayList
foreach ($sr in $sampleResults) {
    if ($null -ne $sr.MergeParseErr) {
        [void]$nonGreen.Add([PSCustomObject]@{
            Sample   = $sr.DisplayName
            Variant  = '(CLI JSON Parse)'
            Level    = 'red'
            Status   = "exit=$($sr.MergeExitCode)"
            Diag     = 'CliParseError'
            Reason   = $sr.MergeParseErr
            Isolated = ''
        })
    }
    foreach ($v in $sr.Variants) {
        if ($v.Level -in @('yellow', 'red')) {
            $diag = if (-not [string]::IsNullOrWhiteSpace($v.DiagnosticStage) -or -not [string]::IsNullOrWhiteSpace($v.DiagnosticCat)) {
                "$($v.DiagnosticStage)/$($v.DiagnosticCat)"
            } else { '' }
            [void]$nonGreen.Add([PSCustomObject]@{
                Sample   = $sr.DisplayName
                Variant  = $v.VariantKey
                Level    = $v.Level
                Status   = $v.Status
                Diag     = $diag
                Reason   = $v.Reason
                Isolated = $v.IsolationDir
            })
        }
    }
}

[void]$md.AppendLine("## 5. 黄灯隔离与红灯失败明细（共 $($nonGreen.Count) 项）")
[void]$md.AppendLine()
if ($nonGreen.Count -eq 0) {
    [void]$md.AppendLine('全部已执行变体均为 ✅ 绿灯通过，无黄灯或失败项。')
}
else {
    [void]$md.AppendLine('### 5.1 按原因归类')
    [void]$md.AppendLine()
    [void]$md.AppendLine('| 级别 | 诊断分类 | 次数 | 典型原因 |')
    [void]$md.AppendLine('|---|---|---:|---|')
    $groups = @($nonGreen | Group-Object -Property { "$($_.Level)|$($_.Diag)|$($_.Reason)" } | Sort-Object Count -Descending)
    foreach ($g in $groups) {
        $first = $g.Group[0]
        $icon = if ($first.Level -eq 'yellow') { '🟡' } else { '❌' }
        [void]$md.AppendLine("| $icon $($first.Status) | $(Format-MarkdownCell $first.Diag) | $($g.Count) | $(Format-MarkdownCell $first.Reason) |")
    }
    [void]$md.AppendLine()

    [void]$md.AppendLine('### 5.2 逐项清单')
    [void]$md.AppendLine()
    [void]$md.AppendLine('| 级别 | 源样本 | 目标变体 | 诊断分类 | 原因 | 隔离目录 |')
    [void]$md.AppendLine('|---|---|---|---|---|---|')
    foreach ($ng in $nonGreen) {
        $icon = if ($ng.Level -eq 'yellow') { '🟡' } else { '❌' }
        $iso = if ([string]::IsNullOrWhiteSpace($ng.Isolated)) { '' } else { "``$($ng.Isolated)``" }
        [void]$md.AppendLine("| $icon $($ng.Status) | $(Format-MarkdownCell $ng.Sample) | ``$($ng.Variant)`` | $(Format-MarkdownCell $ng.Diag) | $(Format-MarkdownCell $ng.Reason) | $iso |")
    }
}

$reportMdPath = Join-Path $resultsRoot 'report.md'
Write-Utf8File -Path $reportMdPath -Content $md.ToString()

Write-Host "`n=== SUMMARY ===" -ForegroundColor Cyan
Write-Host ("Total: {0} cases | Green={1} | Yellow={2} | Red={3} | Skipped={4} | Archived={5} ({6} MB) | Time={7}s" -f `
    $totalCases, $totalGreen, $totalYellow, $totalRed, $totalSkipped, $totalFiles, (Format-SizeMB $totalBytes), $summaryObj.TotalDurationS) -ForegroundColor White
Write-Host "Report:  $reportMdPath" -ForegroundColor Green
Write-Host "Summary: $summaryJsonPath" -ForegroundColor Green
Write-Host "Outputs: $outputsRoot" -ForegroundColor Green
