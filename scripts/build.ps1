param(
    [switch]$SkipSelfTest
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$libDir = Join-Path $root "lib\lhm"
$binDir = Join-Path $root "bin"
$lhmDll = Join-Path $libDir "LibreHardwareMonitorLib.dll"

New-Item -ItemType Directory -Force -Path $libDir, $binDir | Out-Null

# 1. Fetch official LibreHardwareMonitor v0.9.6 if not already present locally
if (-not (Test-Path $lhmDll)) {
    Write-Host "[1/3] Downloading official LibreHardwareMonitor v0.9.6..." -ForegroundColor Cyan
    $zip = Join-Path $root "lib\LibreHardwareMonitor-0.9.6.zip"
    $url = "https://github.com/LibreHardwareMonitor/LibreHardwareMonitor/releases/download/v0.9.6/LibreHardwareMonitor.zip"
    Invoke-WebRequest -Uri $url -OutFile $zip -UseBasicParsing
    Expand-Archive -Path $zip -DestinationPath $libDir -Force
}

if (-not (Test-Path $lhmDll)) {
    throw "LibreHardwareMonitorLib.dll not found at $lhmDll"
}

# 2. Locate C# compiler (prefer Visual Studio Roslyn csc.exe)
$csc = $null
$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
if (Test-Path $vswhere) {
    $found = & $vswhere -latest -products * -find "MSBuild\**\Bin\Roslyn\csc.exe" 2>$null | Select-Object -First 1
    if ($found -and (Test-Path $found)) { $csc = $found }
}
if (-not $csc) {
    $fallback = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
    if (Test-Path $fallback) { $csc = $fallback }
}
if (-not $csc) {
    throw "No C# compiler found. Install Visual Studio Build Tools."
}

Write-Host "[2/3] Compiling bin\ControlHub.exe using $csc..." -ForegroundColor Cyan
$fw = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319"
$outExe = Join-Path $binDir "ControlHub.exe"

& $csc /nologo /platform:x64 /optimize+ /target:winexe /out:$outExe `
    /r:$lhmDll `
    /r:"$fw\System.dll" `
    /r:"$fw\System.Core.dll" `
    /r:"$fw\System.Drawing.dll" `
    /r:"$fw\System.Windows.Forms.dll" `
    /r:"$fw\System.Web.Extensions.dll" `
    (Join-Path $root "src\Models.cs") `
    (Join-Path $root "src\AuthManager.cs") `
    (Join-Path $root "src\CurveEngine.cs") `
    (Join-Path $root "src\SystemIntegrations.cs") `
    (Join-Path $root "src\HardwareBridge.cs") `
    (Join-Path $root "src\WebServer.cs") `
    (Join-Path $root "src\TrayApp.cs")

if ($LASTEXITCODE -ne 0) { throw "Compilation failed with exit code $LASTEXITCODE" }

Copy-Item (Join-Path $root "src\ControlHub.exe.config") (Join-Path $binDir "ControlHub.exe.config") -Force
Write-Host "[OK] Built $outExe" -ForegroundColor Green

# 3. Run security & thermal control self-tests
if (-not $SkipSelfTest) {
    Write-Host "[3/3] Running --self-test suite..." -ForegroundColor Cyan
    $p = Start-Process -FilePath $outExe -ArgumentList "--self-test" -Wait -PassThru
    $report = Join-Path $binDir "selftest_last.txt"
    if (Test-Path $report) { Get-Content $report }
    if ($p.ExitCode -ne 0) { throw "Self-tests failed with exit code $($p.ExitCode)" }
    Write-Host "[OK] All self-tests passed." -ForegroundColor Green
}
