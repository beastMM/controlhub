@echo off
chcp 65001 >nul
net session >nul 2>&1
if %errorlevel% neq 0 (
    echo Requesting Administrator privileges to remove auto-start task...
    powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    exit /b
)
schtasks /Delete /F /TN "ControlHub"
if %errorlevel% equ 0 (
    echo [OK] ControlHub auto-start task removed.
) else (
    echo [INFO] Scheduled task ControlHub was not found.
)
pause
