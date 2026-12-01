<#
.SYNOPSIS
    Runs `lpb merge --all-variants` (and optionally `lpb split --all-variants`) against every
    live photo sample in a directory, keeping the source directory strictly read-only.

.DESCRIPTION
    1. Syncs source media files from -InputDir into a reusable ignored sample cache (-CacheDir)
       so the original sample directory (e.g. designs/各个机型测试) is never modified.
    2. Pairs matching image + video files (same folder and stem) as dual-file live photos and
       treats remaining images as single-file live photo sources.
    3. Assigns every sample a collision-free output folder (including extension suffix when
       stems collide, e.g. 三星.heic vs 三星.jpg) under -OutputDir\outputs\.
    4. Invokes LivePhotoBox CLI (`lpb.exe`) with `--all-variants --json -y -w` for every sample.
    5. Produces machine-readable `results\summary.json` and human-readable `results\report.md`
       with sample summaries, per-protocol pass rates, full matrix, and warning/failure diagnostics.

.EXAMPLE
    .\scripts\testing\export-all-variants-matrix.ps1

.EXAMPLE
    .\scripts\testing\export-all-variants-matrix.ps1 -Filter "*三星*" -Parallel 2

.EXAMPLE
    .\scripts\testing\export-all-variants-matrix.ps1 -IncludeSplitVariants -Configuration Release -Build
#>
[CmdletBinding()]
param(
    [string]$InputDir,
    [string]$OutputDir,
    [string]$CacheDir,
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

function Write-Utf8File {
    param(
        [Parameter(Mandatory)][string]$Path,
        [Parameter(Mandatory)][string]$Content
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
    if (-not [string]::IsNullOrWhiteSpace($ExplicitPath)) {
        if (-not (Test-Path -LiteralPath $ExplicitPath -PathType Leaf)) {
            throw "Specified -CliPath does not exist: $ExplicitPath"
        }
        return (Resolve-Path -LiteralPath $ExplicitPath).Path
    }

    $cliProj = Join-Path $repoRoot 'LivePhotoBox.CLI\LivePhotoBox.CLI.csproj'
    if ($ShouldBuild) {
        Write-Host "==> Building LivePhotoBox.CLI ($Config x64)..." -ForegroundColor Cyan
        & dotnet build $cliProj -c $Config -p:Platform=x64 --nologo
        if ($LASTEXITCODE -ne 0) {
            throw "Failed to build LivePhotoBox.CLI ($Config x64)."
        }
    }

    $candidates = @(
        (Join-Path $repoRoot "LivePhotoBox.CLI\bin\x64\$Config\net9.0-windows10.0.19041.0\lpb.exe"),
        (Join-Path $repoRoot "LivePhotoBox.CLI\bin\$Config\net9.0-windows10.0.19041.0\lpb.exe")
    )
    foreach ($cand in $candidates) {
        if (Test-Path -LiteralPath $cand -PathType Leaf) {
            return $cand
        }
    }

    Write-Host "==> Built lpb.exe not found; building LivePhotoBox.CLI ($Config x64)..." -ForegroundColor Yellow
    & dotnet build $cliProj -c $Config -p:Platform=x64 --nologo
    if ($LASTEXITCODE -ne 0) {
        throw "Failed to build LivePhotoBox.CLI ($Config x64)."
    }
    foreach ($cand in $candidates) {
        if (Test-Path -LiteralPath $cand -PathType Leaf) {
            return $cand
        }
    }
    throw "Could not locate built lpb.exe under LivePhotoBox.CLI\bin for configuration '$Config'."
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
        $mediaExts -contains $_.Extension.ToLowerInvariant()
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
$cliExe = Resolve-CliExecutable -ExplicitPath $CliPath -Config $Configuration -ShouldBuild ([bool]$Build)

Write-Host "=== Live Photo Box: All-Variants Real-Sample Matrix ===" -ForegroundColor Cyan
Write-Host "CLI:       $cliExe" -ForegroundColor Gray
Write-Host "InputDir:  $inputRootFull (read-only)" -ForegroundColor Gray
Write-Host "CacheDir:  $cacheRootFull" -ForegroundColor Gray
Write-Host "OutputDir: $outputRootFull" -ForegroundColor Gray
Write-Host "Parallel:  $Parallel | IncludeSplitVariants: $([bool]$IncludeSplitVariants) | DryRun: $([bool]$DryRun)" -ForegroundColor Gray

$infoRun = Invoke-CliProcess -ExePath $cliExe -Arguments @('--info') -WorkingDirectory $repoRoot
if ($infoRun.ExitCode -ne 0) {
    throw "CLI --info failed (exit $($infoRun.ExitCode)): $($infoRun.StdErr)"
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

$outputsRoot = Join-Path $outputRootFull 'outputs'
$logsRoot    = Join-Path $outputRootFull 'logs'
$resultsRoot = Join-Path $outputRootFull 'results'
foreach ($dir in @($outputRootFull, $outputsRoot, $logsRoot, $resultsRoot)) {
    if (-not (Test-Path -LiteralPath $dir)) {
        New-Item -ItemType Directory -Path $dir -Force | Out-Null
    }
}
Write-Utf8File -Path (Join-Path $logsRoot 'cli-info.txt') -Content $infoRun.StdOut

$sampleResults = New-Object System.Collections.ArrayList
$variantKeysOrdered = New-Object System.Collections.ArrayList
$variantKeySet = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::Ordinal)

$idx = 0
foreach ($sample in $selectedSamples) {
    $idx++
    $sampleOutParent = Join-Path $outputsRoot $sample.Id
    $mergeLogPath = Join-Path $logsRoot "$($sample.Id).merge.json"

    $reusedFromResume = $false
    $mergeRun = $null
    $parsedMerge = $null
    $parseError = $null

    if ($Resume -and -not $DryRun -and (Test-Path -LiteralPath $mergeLogPath -PathType Leaf)) {
        try {
            $cachedJson = Get-Content -LiteralPath $mergeLogPath -Raw -Encoding UTF8 | ConvertFrom-Json
            if ($null -ne $cachedJson -and $cachedJson.status -eq 'completed' -and $null -ne $cachedJson.files -and @($cachedJson.files).Count -gt 0) {
                $parsedMerge = $cachedJson
                $reusedFromResume = $true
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

    if ($reusedFromResume) {
        Write-Host ("`n[{0}/{1}] {2} ({3}) [RESUMED from existing completed log]" -f $idx, $selectedSamples.Count, $sample.DisplayName, $sample.Kind) -ForegroundColor DarkCyan
    }
    else {
        if (-not $DryRun -and -not $NoCleanSampleOutput -and (Test-Path -LiteralPath $sampleOutParent)) {
            Remove-Item -LiteralPath $sampleOutParent -Recurse -Force
        }
        if (-not (Test-Path -LiteralPath $sampleOutParent)) {
            New-Item -ItemType Directory -Path $sampleOutParent -Force | Out-Null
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
        [void]$mergeArgs.Add($sampleOutParent)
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

    $variantRecords = New-Object System.Collections.ArrayList
    $greenCount = 0
    $yellowCount = 0
    $redCount = 0

    if ($null -ne $parsedMerge -and $null -ne $parsedMerge.files) {
        foreach ($entry in @($parsedMerge.files)) {
            $vKey = Get-VariantKey -EntryName ([string]$entry.Name) -BaseName $sample.BaseName
            if ($variantKeySet.Add($vKey)) {
                [void]$variantKeysOrdered.Add($vKey)
            }

            $level = Classify-EntryLevel -Entry $entry
            switch ($level) {
                'green'  { $greenCount++ }
                'yellow' { $yellowCount++ }
                default  { $redCount++ }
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

            [void]$variantRecords.Add([PSCustomObject]@{
                VariantKey        = $vKey
                EntryName         = [string]$entry.Name
                TargetVersion     = [string]$entry.TargetVersion
                Status            = [string]$entry.Status
                Level             = $level
                Reason            = [string]$entry.Reason
                Output            = [string]$entry.Output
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
        $splitArgs = New-Object System.Collections.ArrayList
        [void]$splitArgs.Add('split')
        [void]$splitArgs.Add($sample.ImagePath)
        if ($null -ne $sample.VideoPath) {
            [void]$splitArgs.Add('--companion')
            [void]$splitArgs.Add($sample.VideoPath)
        }
        [void]$splitArgs.Add('--all-variants')
        [void]$splitArgs.Add('-o')
        [void]$splitArgs.Add($sampleOutParent)
        [void]$splitArgs.Add('-j')
        [void]$splitArgs.Add([string]$Parallel)
        [void]$splitArgs.Add('-y')
        [void]$splitArgs.Add('-w')
        [void]$splitArgs.Add('--json')
        if ($DryRun) {
            [void]$splitArgs.Add('--dry-run')
        }

        $splitRun = Invoke-CliProcess -ExePath $cliExe -Arguments @($splitArgs.ToArray()) -WorkingDirectory $repoRoot
        Write-Utf8File -Path (Join-Path $logsRoot "$($sample.Id).split.json") -Content $splitRun.StdOut
        if (-not [string]::IsNullOrWhiteSpace($splitRun.StdErr)) {
            Write-Utf8File -Path (Join-Path $logsRoot "$($sample.Id).split.stderr.txt") -Content $splitRun.StdErr
        }

        $parsedSplit = $null
        try { $parsedSplit = $splitRun.StdOut | ConvertFrom-Json } catch { }
        $sGreen = 0; $sYellow = 0; $sRed = 0
        $splitEntries = @()
        if ($null -ne $parsedSplit -and $null -ne $parsedSplit.files) {
            foreach ($se in @($parsedSplit.files)) {
                $lvl = Classify-EntryLevel -Entry $se
                if ($lvl -eq 'green') { $sGreen++ } elseif ($lvl -eq 'yellow') { $sYellow++ } else { $sRed++ }
                $splitEntries += [PSCustomObject]@{
                    Name        = [string]$se.Name
                    Status      = [string]$se.Status
                    Level       = $lvl
                    Reason      = [string]$se.Reason
                    ImageOutput = [string]$se.ImageOutput
                    VideoOutput = [string]$se.VideoOutput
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

    $producedFiles = @(Get-ChildItem -LiteralPath $sampleOutParent -Recurse -File -ErrorAction SilentlyContinue)
    $producedBytes = 0L
    if ($producedFiles.Count -gt 0) {
        $measured = $producedFiles | Measure-Object -Property Length -Sum
        if ($null -ne $measured -and $null -ne $measured.PSObject.Properties['Sum'] -and $null -ne $measured.Sum) {
            $producedBytes = [long]$measured.Sum
        }
    }

    $color = if ($redCount -gt 0) { 'Red' } elseif ($yellowCount -gt 0) { 'Yellow' } else { 'Green' }
    Write-Host ("    Merge done in {0}s | exit={1} | green={2}, yellow={3}, red={4} | files={5} ({6} MB)" -f `
        [math]::Round($mergeRun.DurationMs / 1000.0, 1), $mergeRun.ExitCode, $greenCount, $yellowCount, $redCount, $producedFiles.Count, (Format-SizeMB $producedBytes)) -ForegroundColor $color

    if ($null -ne $parseError) {
        Write-Host "    JSON parse error: $parseError" -ForegroundColor Red
    }

    [void]$sampleResults.Add([PSCustomObject]@{
        SampleId       = $sample.Id
        DisplayName    = $sample.DisplayName
        BaseName       = $sample.BaseName
        Kind           = $sample.Kind
        ImageBytes     = $sample.ImageBytes
        VideoBytes     = $sample.VideoBytes
        OutputFolder   = $sampleOutParent
        MergeExitCode  = $mergeRun.ExitCode
        MergeDurationS = [math]::Round($mergeRun.DurationMs / 1000.0, 2)
        MergeParseErr  = $parseError
        Green          = $greenCount
        Yellow         = $yellowCount
        Red            = $redCount
        TotalVariants  = $variantRecords.Count
        ProducedFiles  = $producedFiles.Count
        ProducedBytes  = $producedBytes
        Variants       = @($variantRecords.ToArray())
        Split          = $splitSummary
    })
}

$overallSw.Stop()

$totalGreen  = 0
$totalYellow = 0
$totalRed    = 0
$totalCases  = 0
$totalFiles  = 0
$totalBytes  = 0L
foreach ($sr in $sampleResults) {
    $totalGreen  += [int]$sr.Green
    $totalYellow += [int]$sr.Yellow
    $totalRed    += [int]$sr.Red
    $totalCases  += [int]$sr.TotalVariants
    $totalFiles  += [int]$sr.ProducedFiles
    $totalBytes  += [long]$sr.ProducedBytes
}

# Aggregate per target variant
$variantSummary = foreach ($vk in $variantKeysOrdered) {
    $vg = 0; $vy = 0; $vr = 0
    foreach ($sr in $sampleResults) {
        $match = $sr.Variants | Where-Object { $_.VariantKey -eq $vk } | Select-Object -First 1
        if ($null -ne $match) {
            if ($match.Level -eq 'green') { $vg++ }
            elseif ($match.Level -eq 'yellow') { $vy++ }
            else { $vr++ }
        }
    }
    [PSCustomObject]@{
        VariantKey = $vk
        Green      = $vg
        Yellow     = $vy
        Red        = $vr
        Total      = $vg + $vy + $vr
    }
}

$summaryObj = [PSCustomObject]@{
    GeneratedAtUtc  = [DateTime]::UtcNow.ToString('o')
    CliPath         = $cliExe
    InputDir        = $inputRootFull
    CacheDir        = $cacheRootFull
    OutputDir       = $outputRootFull
    Configuration   = $Configuration
    Parallel        = $Parallel
    DryRun          = [bool]$DryRun
    IncludeSplit    = [bool]$IncludeSplitVariants
    TotalDurationS  = [math]::Round($overallSw.Elapsed.TotalSeconds, 2)
    SampleCount     = $sampleResults.Count
    UnmatchedVideos = $discovered.UnmatchedVideos
    Totals          = [PSCustomObject]@{
        Cases         = $totalCases
        Green         = $totalGreen
        Yellow        = $totalYellow
        Red           = $totalRed
        ProducedFiles = $totalFiles
        ProducedMB    = Format-SizeMB $totalBytes
    }
    ByVariant       = @($variantSummary)
    Samples         = @($sampleResults.ToArray())
}

$summaryJsonPath = Join-Path $resultsRoot 'summary.json'
Write-Utf8File -Path $summaryJsonPath -Content ($summaryObj | ConvertTo-Json -Depth 10)

# ── Build Markdown report ─────────────────────────────────────────────────────

$md = New-Object System.Text.StringBuilder
[void]$md.AppendLine('# All-Variants 全机型实况导出矩阵报告')
[void]$md.AppendLine()
[void]$md.AppendLine("- **生成时间 (UTC)**：$($summaryObj.GeneratedAtUtc)")
[void]$md.AppendLine("- **CLI 路径**：``$cliExe``")
[void]$md.AppendLine("- **原始样本目录（只读）**：``$inputRootFull``")
[void]$md.AppendLine("- **导出成品根目录**：``$outputsRoot``")
[void]$md.AppendLine("- **总耗时**：$($summaryObj.TotalDurationS) s（并发 ``-j $Parallel``）")
[void]$md.AppendLine("- **总计**：**$($sampleResults.Count)** 组样本 × **$($variantKeysOrdered.Count)** 变体 = **$totalCases** 个导出用例 → ✅ 绿灯 **$totalGreen** | 🟡 黄灯隔离 **$totalYellow** | ❌ 红灯失败 **$totalRed** | 生成文件 **$totalFiles** 个（$(Format-SizeMB $totalBytes) MB）")
if ($discovered.UnmatchedVideos.Count -gt 0) {
    [void]$md.AppendLine("- **未配对孤立视频**：$($discovered.UnmatchedVideos -join ', ')")
}
[void]$md.AppendLine()

[void]$md.AppendLine('## 1. 按源样本汇总')
[void]$md.AppendLine()
[void]$md.AppendLine('| # | 源样本 | 类型 | 耗时(s) | ✅ 绿 | 🟡 黄 | ❌ 红 | 生成文件 | 体积(MB) | 输出目录 |')
[void]$md.AppendLine('|---:|---|---|---:|---:|---:|---:|---:|---:|---|')
$rowNum = 0
foreach ($sr in $sampleResults) {
    $rowNum++
    [void]$md.AppendLine("| $rowNum | $(Format-MarkdownCell $sr.DisplayName) | $($sr.Kind) | $($sr.MergeDurationS) | $($sr.Green) | $($sr.Yellow) | $($sr.Red) | $($sr.ProducedFiles) | $(Format-SizeMB $sr.ProducedBytes) | ``outputs/$($sr.SampleId)`` |")
}
[void]$md.AppendLine()

[void]$md.AppendLine('## 2. 按目标协议变体汇总（跨全部样本）')
[void]$md.AppendLine()
[void]$md.AppendLine('| 目标协议变体 | ✅ 绿 | 🟡 黄 | ❌ 红 | 总样本 | 状态概览 |')
[void]$md.AppendLine('|---|---:|---:|---:|---:|---|')
foreach ($vs in $variantSummary) {
    $badge = if ($vs.Red -eq 0 -and $vs.Yellow -eq 0) { '✅ 全通' }
             elseif ($vs.Red -eq 0) { '🟡 全可用(含隔离)' }
             elseif ($vs.Green -eq 0 -and $vs.Yellow -eq 0) { '❌ 全失败' }
             else { '⚠️ 部分失败' }
    [void]$md.AppendLine("| ``$($vs.VariantKey)`` | $($vs.Green) | $($vs.Yellow) | $($vs.Red) | $($vs.Total) | $badge |")
}
[void]$md.AppendLine()

[void]$md.AppendLine('## 3. 全矩阵总览（目标变体 × 源样本）')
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
        else {
            [void]$cells.Add('❌')
        }
    }
    [void]$md.AppendLine('| ' + ($cells -join ' | ') + ' |')
}
[void]$md.AppendLine()

# Warnings & Failures details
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
        if ($v.Level -ne 'green') {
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

[void]$md.AppendLine("## 4. 黄灯隔离与红灯失败明细（共 $($nonGreen.Count) 项）")
[void]$md.AppendLine()
if ($nonGreen.Count -eq 0) {
    [void]$md.AppendLine('全部变体均为 ✅ 绿灯通过，无黄灯或失败项。')
}
else {
    # Grouped root-cause summary first
    [void]$md.AppendLine('### 4.1 按原因归类')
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

    [void]$md.AppendLine('### 4.2 逐项清单')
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
Write-Host ("Total: {0} cases | Green={1} | Yellow={2} | Red={3} | Files={4} ({5} MB) | Time={6}s" -f `
    $totalCases, $totalGreen, $totalYellow, $totalRed, $totalFiles, (Format-SizeMB $totalBytes), $summaryObj.TotalDurationS) -ForegroundColor White
Write-Host "Report:  $reportMdPath" -ForegroundColor Green
Write-Host "Summary: $summaryJsonPath" -ForegroundColor Green
Write-Host "Outputs: $outputsRoot" -ForegroundColor Green
