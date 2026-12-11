param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [Parameter(Mandatory)][version]$FileVersion,
    [Parameter(Mandatory)][string]$ProductVersion
)

$go = (Get-Command go -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1).Source
if (-not $go) {
    Write-Warning 'Go not found. Keeping the versioned .NET launchers, which do not support WinGet symlinks.'
    return
}

$source = Join-Path (Split-Path $PSScriptRoot) 'utils\alias-launcher.go'
$output = (Resolve-Path -LiteralPath $OutputDirectory).ProviderPath
$work = Join-Path $output ('.launchers-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work -ErrorAction Stop | Out-Null
Push-Location -LiteralPath $work
try {
    Copy-Item -LiteralPath $source -Destination 'main.go' -ErrorAction Stop
    'module livephotobox-launcher' | Set-Content -LiteralPath 'go.mod' -Encoding ASCII -ErrorAction Stop
    $resourceOptions = @(
        '--arch', 'amd64', '--manifest', 'none',
        '--file-description', 'Live Photo Box CLI launcher', '--product-name', 'Live Photo Box CLI',
        '--file-version', $FileVersion.ToString(4), '--product-version', $ProductVersion
    )
    & $go run github.com/tc-hib/go-winres@v0.3.3 simply @resourceOptions
    if ($LASTEXITCODE -ne 0) { throw 'Could not generate the CLI launcher version resource.' }
    & $go build -ldflags='-s -w' -o launcher.exe .
    if ($LASTEXITCODE -ne 0) { throw 'Could not build the CLI launchers.' }

    foreach ($alias in @('livephotobox', 'livebox', 'lpb', 'livephoto')) {
        Copy-Item -LiteralPath 'launcher.exe' -Destination (Join-Path $output "$alias.exe") -Force -ErrorAction Stop
        foreach ($extension in @('runtimeconfig.json', 'deps.json', 'pdb')) {
            $leftover = Join-Path $output "$alias.$extension"
            if (Test-Path -LiteralPath $leftover) { Remove-Item -LiteralPath $leftover -Force -ErrorAction Stop }
        }
    }
}
finally {
    Pop-Location
    # Only the unique child created by this invocation is removed.
    $resolvedWork = (Resolve-Path -LiteralPath $work).ProviderPath
    if ([IO.Path]::GetDirectoryName($resolvedWork) -eq $output) {
        Remove-Item -LiteralPath $resolvedWork -Recurse -Force
    }
}
