@echo off
setlocal
REM web-dev.cmd - One-click launcher for Live Photo Box Web showcase
REM Double-click in File Explorer or run: web-dev [options]
REM Examples:
REM   web-dev
REM   web-dev -Port 4410 -NoOpen
REM   web-dev -Mode Preview

where pwsh >nul 2>nul
if %ERRORLEVEL% EQU 0 (
    pwsh -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\web-dev.ps1" %*
) else (
    powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\web-dev.ps1" %*
)
set "EXIT_CODE=%ERRORLEVEL%"
if %EXIT_CODE% NEQ 0 (
    echo.
    echo [web-dev] Exited with error code %EXIT_CODE%.
    pause
)
exit /b %EXIT_CODE%
