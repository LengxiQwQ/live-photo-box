<#
.SYNOPSIS
    One-click local launcher for the Live Photo Box web showcase (web/).

.DESCRIPTION
    1. Ensures pnpm dependencies are installed in web/node_modules.
    2. Builds showcase sample media via ffmpeg if web/public/media/manifest.json is missing.
    3. Syncs tracked desktop app strings, icons, and banners (scripts/sync-app.mjs).
    4. Starts the Astro HMR dev server (default port 4400, auto-replacing stale dev locks)
       or builds & serves the production static preview (-Mode Preview, default port 4401).

.EXAMPLE
    .\scripts\web-dev.ps1
    .\scripts\web-dev.ps1 -Port 4410 -NoOpen
    .\scripts\web-dev.ps1 -Mode Preview
#>
[CmdletBinding()]
param(
    [ValidateSet('Dev', 'Preview')]
    [string]$Mode = 'Dev',

    [ValidateRange(0, 65535)]
    [int]$Port = 0,

    [switch]$NoOpen,
    [switch]$IgnoreLock,
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'

# Ensure common Windows Node/pnpm/WinGet locations are on PATH when launched by double-click
$extraPaths = @(
    "$env:LOCALAPPDATA\pnpm",
    "$env:APPDATA\npm",
    "$env:LOCALAPPDATA\Microsoft\WinGet\Links",
    "$env:ProgramFiles\nodejs"
)
foreach ($p in $extraPaths) {
    if ((Test-Path $p) -and ($env:PATH -notlike "*$p*")) {
        $env:PATH = "$p;$env:PATH"
    }
}

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$webDir = Join-Path $repoRoot 'web'
if (-not (Test-Path (Join-Path $webDir 'package.json'))) {
    throw "Cannot find web/package.json at: $webDir"
}

if (-not (Get-Command node -ErrorAction SilentlyContinue)) {
    throw 'Node.js was not found in PATH. Please install Node.js 20+ first.'
}
if (-not (Get-Command pnpm -ErrorAction SilentlyContinue)) {
    throw 'pnpm was not found in PATH. Run `corepack enable` or `npm i -g pnpm` first.'
}

$targetPort = if ($Port -gt 0) { $Port } elseif ($Mode -eq 'Preview') { 4401 } else { 4400 }

Push-Location $webDir
try {
    if (-not (Test-Path (Join-Path $webDir 'node_modules'))) {
        Write-Host '[web-dev] Installing web dependencies (pnpm install)...' -ForegroundColor Cyan
        if (-not $DryRun) {
            & pnpm install
            if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
        }
    }

    $mediaManifest = Join-Path $webDir 'public\media\manifest.json'
    if (-not (Test-Path $mediaManifest)) {
        if (Get-Command ffmpeg -ErrorAction SilentlyContinue) {
            Write-Host '[web-dev] Building showcase sample media (pnpm media)...' -ForegroundColor Cyan
            if (-not $DryRun) {
                & node scripts/build-media.mjs
                if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
            }
        } else {
            Write-Warning '[web-dev] web/public/media/manifest.json is missing and ffmpeg is not in PATH.'
        }
    }

    Write-Host '[web-dev] Syncing app strings & assets...' -ForegroundColor Cyan
    if (-not $DryRun) {
        & node scripts/sync-app.mjs --check-media
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }

    Write-Host ''
    Write-Host "  Live Photo Box Web ($Mode)" -ForegroundColor Green
    Write-Host "  Main (ZH) : http://localhost:$targetPort/" -ForegroundColor White
    Write-Host "  Main (EN) : http://localhost:$targetPort/en/" -ForegroundColor Gray
    Write-Host "  Demo (ZH) : http://localhost:$targetPort/demo" -ForegroundColor Gray
    Write-Host "  Demo (EN) : http://localhost:$targetPort/en/demo" -ForegroundColor Gray
    Write-Host ''

    if ($Mode -eq 'Preview') {
        Write-Host '[web-dev] Building production static site (astro build)...' -ForegroundColor Cyan
        if (-not $DryRun) {
            & pnpm exec astro build
            if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
        }
        $previewArgs = @('exec', 'astro', 'preview', '--port', "$targetPort")
        if (-not $NoOpen) { $previewArgs += '--open' }
        if ($DryRun) {
            Write-Host "[web-dev] DryRun command: pnpm $($previewArgs -join ' ')"
            exit 0
        }
        & pnpm @previewArgs
        exit $LASTEXITCODE
    }

    $devArgs = @('exec', 'astro', 'dev', '--port', "$targetPort")
    if ($IgnoreLock) {
        $devArgs += '--ignore-lock'
    } else {
        # Automatically replace any stale/hung astro dev lock on this workspace
        $devArgs += '--force'
    }
    if (-not $NoOpen) {
        $devArgs += '--open'
    }

    if ($DryRun) {
        Write-Host "[web-dev] DryRun command: pnpm $($devArgs -join ' ')"
        exit 0
    }

    & pnpm @devArgs
    exit $LASTEXITCODE
} finally {
    Pop-Location
}
