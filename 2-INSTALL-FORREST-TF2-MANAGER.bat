@echo off
setlocal
cd /d "%~dp0"
net session >nul 2>&1
if %errorlevel% neq 0 (
    echo Requesting administrator access...
    powershell.exe -NoProfile -ExecutionPolicy Bypass -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    exit /b
)

echo Installing Forrest TF2 Manager...
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0install-service.ps1"
echo.
if errorlevel 1 (
    echo INSTALLATION FAILED. Review the error above.
) else (
    echo INSTALLATION FINISHED.
)
echo.
pause
