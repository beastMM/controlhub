param(
    [string]$Version = "v1.0.0",
    [string]$OutputDir = ""
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $root "dist"
}

# Build & run self-tests first
& (Join-Path $PSScriptRoot "build.ps1")
if ($LASTEXITCODE -ne 0) { throw "Build failed" }

$stage = Join-Path $OutputDir "ControlHub-$Version-win-x64"
New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null
New-Item -ItemType Directory -Force -Path (Join-Path $stage "bin"), (Join-Path $stage "lib\lhm"), (Join-Path $stage "web"), (Join-Path $stage "scripts") | Out-Null

# Copy compiled app + config
Copy-Item (Join-Path $root "bin\ControlHub.exe") (Join-Path $stage "bin\") -Force
Copy-Item (Join-Path $root "bin\ControlHub.exe.config") (Join-Path $stage "bin\") -Force

# Copy only runtime DLLs from LibreHardwareMonitorLib (exclude LHM GUI exe/pdbs/xmls to keep zip lean)
Get-ChildItem (Join-Path $root "lib\lhm") -Filter "*.dll" | ForEach-Object {
    Copy-Item $_.FullName (Join-Path $stage "lib\lhm\") -Force
}

# Copy web assets, scripts, and docs
Copy-Item (Join-Path $root "web\*") (Join-Path $stage "web\") -Recurse -Force
Copy-Item (Join-Path $root "scripts\start_controlhub.bat") (Join-Path $stage "scripts\") -Force
Copy-Item (Join-Path $root "scripts\install_autostart.bat") (Join-Path $stage "scripts\") -Force
Copy-Item (Join-Path $root "scripts\uninstall_autostart.bat") (Join-Path $stage "scripts\") -Force
Copy-Item (Join-Path $root "README.md"), (Join-Path $root "LICENSE"), (Join-Path $root "SECURITY.md") $stage -Force

# Top-level 1-click launcher
$topBat = @"
@echo off
call "%~dp0scripts\start_controlhub.bat" %*
"@
Set-Content -Path (Join-Path $stage "Start-ControlHub.bat") -Value $topBat -Encoding ASCII

$zipPath = Join-Path $OutputDir "ControlHub-$Version-win-x64.zip"
Compress-Archive -Path "$stage\*" -DestinationPath $zipPath -Force

$hash = (Get-FileHash -Path $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
$zipName = Split-Path -Leaf $zipPath
$sumPath = Join-Path $OutputDir "SHA256SUMS.txt"
Set-Content -Path $sumPath -Value "$hash  $zipName" -Encoding ASCII

Write-Host "[OK] Packaged: $zipPath" -ForegroundColor Green
Write-Host "[OK] SHA256  : $hash" -ForegroundColor Green
