@echo off
chcp 65001 >nul
net session >nul 2>&1
if %errorlevel% neq 0 (
    powershell -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs"
    exit /b
)
set "EXE=%~dp0..\bin\ControlHub.exe"
if not exist "%EXE%" (
    echo ControlHub.exe not built yet. Running build.ps1...
    powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0build.ps1"
)
start "" "%EXE%" %*
