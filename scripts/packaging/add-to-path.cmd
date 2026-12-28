@echo off
setlocal EnableExtensions
title Live Photo Box - Add folder to PATH

set "LIVEPHOTO_DIR=%~dp0"

powershell -NoProfile -ExecutionPolicy Bypass -Command ^
  "$ErrorActionPreference = 'Stop';" ^
  "try {" ^
  "$dir = $env:LIVEPHOTO_DIR; if ($dir.Length -gt 3) { $dir = $dir.TrimEnd('\') };" ^
  "$marker = Join-Path $dir 'livephotobox-boot.exe';" ^
  "if (-not (Test-Path -LiteralPath $marker)) { Write-Host 'ERROR: livephotobox-boot.exe not found next to this script.' -ForegroundColor Red; Write-Host 'Run this script from the Live Photo Box folder.' -ForegroundColor Red; exit 1 };" ^
  "$regKey = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey('Environment');" ^
  "if ($null -eq $regKey) { throw 'Cannot open HKCU\Environment.' };" ^
  "try {" ^
  "  $p = [string]$regKey.GetValue('Path', '', [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames);" ^
  "  $parts = @();" ^
  "  if ($p) { $parts = @($p -split ';' | Where-Object { $_ -ne '' }) };" ^
  "  $norm = $dir.ToLowerInvariant(); if ($norm.Length -gt 3) { $norm = $norm.TrimEnd('\') };" ^
  "  $hit = @($parts | Where-Object { $e = $_.ToLowerInvariant(); if ($e.Length -gt 3) { $e = $e.TrimEnd('\') }; $e -eq $norm });" ^
  "  if ($hit.Count -gt 0) { Write-Host 'Already in user PATH:' -ForegroundColor Yellow; Write-Host ('  ' + $dir); exit 0 };" ^
  "  if ($parts.Count -eq 0) { $new = $dir } else { $new = $dir + ';' + ($parts -join ';') };" ^
  "  $regKey.SetValue('Path', $new, [Microsoft.Win32.RegistryValueKind]::ExpandString);" ^
  "} finally { $regKey.Close() };" ^
  "Add-Type -Namespace Win32 -Name Native -MemberDefinition '[DllImport(\"user32.dll\", SetLastError=true, CharSet=CharSet.Auto)] public static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint Msg, UIntPtr wParam, string lParam, uint fuFlags, uint uTimeout, out UIntPtr lpdwResult);';" ^
  "$res = [UIntPtr]::Zero; [void][Win32.Native]::SendMessageTimeout([IntPtr]0xffff, 0x001A, [UIntPtr]::Zero, 'Environment', 2, 5000, [ref]$res);" ^
  "Write-Host 'ADDED to user PATH (no admin needed):' -ForegroundColor Green;" ^
  "Write-Host ('  ' + $dir) -ForegroundColor White;" ^
  "Write-Host 'Restart your terminal, then run:  lpb --version' -ForegroundColor Cyan" ^
  "} catch { Write-Host ('ERROR: ' + $_.Exception.Message) -ForegroundColor Red; exit 1 }"

set "RC=%ERRORLEVEL%"
echo.
echo Finished. Press any key to close this window...
pause >nul
endlocal & exit /b %RC%
