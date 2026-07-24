@echo off
setlocal
cd /d "%~dp0"
PowerShell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0PUBLISH-TO-GITHUB.ps1"
if errorlevel 1 (
  echo.
  echo GitHub publishing failed. Review the error above.
  pause
  exit /b 1
)
