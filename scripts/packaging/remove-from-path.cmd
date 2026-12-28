@echo off
setlocal EnableExtensions
title Live Photo Box - Remove from PATH

set "LIVEPHOTO_DIR=%~dp0"

powershell -NoProfile -ExecutionPolicy Bypass -Command ^
  "$ErrorActionPreference = 'Stop';" ^
  "try {" ^
  "$dir = $env:LIVEPHOTO_DIR; if ($dir.Length -gt 3) { $dir = $dir.TrimEnd('\') };" ^
  "$regKey = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Environment', $true);" ^
  "if ($null -eq $regKey) { Write-Host 'Not found in user PATH - nothing to remove.' -ForegroundColor Yellow; exit 0 };" ^
  "try {" ^
  "  $p = [string]$regKey.GetValue('Path', '', [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames);" ^
  "  $parts = @();" ^
  "  if ($p) { $parts = @($p -split ';' | Where-Object { $_ -ne '' }) };" ^
  "  $norm = $dir.ToLowerInvariant(); if ($norm.Length -gt 3) { $norm = $norm.TrimEnd('\') };" ^
  "  $removed = @($parts | Where-Object { $e = $_.ToLowerInvariant(); if ($e.Length -gt 3) { $e = $e.TrimEnd('\') }; $e -eq $norm });" ^
  "  if ($removed.Count -eq 0) { Write-Host 'Not found in user PATH - nothing to remove.' -ForegroundColor Yellow; exit 0 };" ^
  "  $kept = @($parts | Where-Object { $e = $_.ToLowerInvariant(); if ($e.Length -gt 3) { $e = $e.TrimEnd('\') }; $e -ne $norm });" ^
  "  $new = $kept -join ';';" ^
  "  $regKey.SetValue('Path', $new, [Microsoft.Win32.RegistryValueKind]::ExpandString);" ^
  "} finally { $regKey.Close() };" ^
  "Add-Type -Namespace Win32 -Name Native -MemberDefinition '[DllImport(\"user32.dll\", SetLastError=true, CharSet=CharSet.Auto)] public static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint Msg, UIntPtr wParam, string lParam, uint fuFlags, uint uTimeout, out UIntPtr lpdwResult);';" ^
  "$res = [UIntPtr]::Zero; [void][Win32.Native]::SendMessageTimeout([IntPtr]0xffff, 0x001A, [UIntPtr]::Zero, 'Environment', 2, 5000, [ref]$res);" ^
  "Write-Host ('REMOVED from user PATH (' + $removed.Count + ' entry):') -ForegroundColor Green;" ^
  "Write-Host ('  ' + $dir) -ForegroundColor White;" ^
  "Write-Host 'Restart your terminal for it to take effect.' -ForegroundColor Cyan" ^
  "} catch { Write-Host ('ERROR: ' + $_.Exception.Message) -ForegroundColor Red; exit 1 }"

set "RC=%ERRORLEVEL%"
echo.
echo Finished. Press any key to close this window...
pause >nul
endlocal & exit /b %RC%
