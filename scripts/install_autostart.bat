@echo off
chcp 65001 >nul
net session >nul 2>&1
if %errorlevel% neq 0 (
    echo Requesting Administrator privileges to register auto-start task...
    powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    exit /b
)
for %%I in ("%~dp0..") do set "ROOT=%%~fI"
schtasks /Create /F /TN "ControlHub" /TR "\"%ROOT%\bin\ControlHub.exe\" --minimized" /SC ONLOGON /RL HIGHEST
if %errorlevel% equ 0 (
    echo [OK] ControlHub will start minimized in the system tray at Windows logon.
) else (
    echo [ERROR] Could not create scheduled task.
)
pause
