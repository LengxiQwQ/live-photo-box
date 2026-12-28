# Builds a Microsoft Store-compatible MSIX package for LivePhotoBox (x64)
# preserving the registered Store identity (LengxiQwQ.58702A0DB398F).
param(
    [Parameter(Mandatory)]
    [string]$PayloadDir,

    [Parameter(Mandatory)]
    [string]$OutputMsixPath,

    [string]$VersionFull
)

$ErrorActionPreference = 'Stop'

$projectRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$msixSourceDir = Join-Path $projectRoot 'packaging\msix'
$manifestTemplate = Join-Path $msixSourceDir 'AppxManifest.xml'

if (-not (Test-Path -LiteralPath $PayloadDir -PathType Container)) {
    throw "MSIX payload directory not found: $PayloadDir"
}
if (-not (Test-Path -LiteralPath $manifestTemplate -PathType Leaf)) {
    throw "MSIX manifest template not found: $manifestTemplate"
}

if ([string]::IsNullOrWhiteSpace($VersionFull)) {
    [xml]$propsXml = Get-Content (Join-Path $projectRoot 'Directory.Build.props') -Raw -Encoding UTF8
    $VersionFull = ($propsXml.Project.PropertyGroup.LivePhotoBoxVersion | Where-Object { $_ } | Select-Object -First 1)
    if ([string]::IsNullOrWhiteSpace($VersionFull)) { $VersionFull = '3.0.0.0' }
}

$makeappx = (Get-Command makeappx.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1).Source
if (-not $makeappx) {
    $kitRoot = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
    if (Test-Path -LiteralPath $kitRoot) {
        $makeappx = (Get-ChildItem -LiteralPath $kitRoot -Recurse -Filter 'makeappx.exe' -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -match '\\x64\\' } |
            Sort-Object FullName -Descending |
            Select-Object -First 1).FullName
    }
}
if (-not $makeappx) {
    throw 'Windows SDK makeappx.exe (x64) was not found. Install Windows 10/11 SDK to build MSIX packages.'
}

$stagingDir = Join-Path ([System.IO.Path]::GetTempPath()) ('lpb-msix-staging-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $stagingDir | Out-Null

try {
    # 1. Copy Release GUI + CLI payload (excluding portable-only PATH helper scripts)
    Copy-Item -Path (Join-Path $PayloadDir '*') -Destination $stagingDir -Recurse -Force
    Remove-Item -Force (Join-Path $stagingDir 'add-to-path.cmd') -ErrorAction SilentlyContinue
    Remove-Item -Force (Join-Path $stagingDir 'remove-from-path.cmd') -ErrorAction SilentlyContinue

    # 2. Copy MSIX Store visual assets
    $iconDest = Join-Path $stagingDir 'Assets\Icons'
    New-Item -ItemType Directory -Force -Path $iconDest | Out-Null
    Copy-Item -Path (Join-Path $msixSourceDir 'Assets\Icons\*') -Destination $iconDest -Force

    # 3. Stamp AppxManifest.xml <Identity Version="..."> with exact Directory.Build.props version
    $manifestContent = Get-Content -LiteralPath $manifestTemplate -Raw -Encoding UTF8
    $manifestContent = [regex]::Replace($manifestContent, '(<Identity\b[^>]*\bVersion=")[^"]+(")', "`${1}$VersionFull`${2}", 1)
    [System.IO.File]::WriteAllText((Join-Path $stagingDir 'AppxManifest.xml'), $manifestContent, [System.Text.UTF8Encoding]::new($false))

    # 4. Sanity-check required Store payload files
    foreach ($req in @('AppxManifest.xml', 'Live Photo Box.exe', 'LivePhotoBox.Native.dll', 'LivePhotoBox.Video.Libav.dll', 'THIRD-PARTY-NOTICES.md')) {
        if (-not (Test-Path -LiteralPath (Join-Path $stagingDir $req) -PathType Leaf)) {
            throw "MSIX staging directory missing required file: $req"
        }
    }

    # 5. Pack MSIX
    $outParent = Split-Path -Parent $OutputMsixPath
    if (-not [string]::IsNullOrWhiteSpace($outParent)) {
        New-Item -ItemType Directory -Force -Path $outParent | Out-Null
    }
    if (Test-Path -LiteralPath $OutputMsixPath -PathType Leaf) {
        Remove-Item -LiteralPath $OutputMsixPath -Force
    }

    & $makeappx pack /d $stagingDir /p $OutputMsixPath /o
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $OutputMsixPath -PathType Leaf)) {
        throw "makeappx pack failed with exit code $LASTEXITCODE."
    }

    $sizeMb = '{0:N2} MB' -f ((Get-Item -LiteralPath $OutputMsixPath).Length / 1MB)
    Write-Host "       MSIX created: $(Split-Path -Leaf $OutputMsixPath) ($sizeMb) [Identity=LengxiQwQ.58702A0DB398F v$VersionFull]" -ForegroundColor Green
}
finally {
    if (Test-Path -LiteralPath $stagingDir) {
        Remove-Item -LiteralPath $stagingDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
