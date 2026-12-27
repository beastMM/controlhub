# ControlHub

**Unified, open-source thermal telemetry & fan/AIO cooling controller for high-end Windows desktops.**

ControlHub auto-discovers your motherboard Super I/O chip (Nuvoton, ITE, Winbond, Fintek, EC), USB/AIO controllers, CPU (Intel/AMD), GPU (NVIDIA/AMD/Intel), RAM, and NVMe/SATA storage using **LibreHardwareMonitorLib (v0.9.6+)** and the signed **PawnIO** kernel driver—paired with a hardened localhost web dashboard protected by a **256-bit cryptographic session token**.

## Key Features

- **Universal Hardware Auto-Discovery:** Works on any supported Windows 10/11 desktop without hardcoded motherboard or GPU profiles. Newly discovered headers always start safely in `BIOS Auto`.
- **AIO Pump & Fan Safety Engine:**
  - Hard minimum floor (`>= 50%`, customizable per channel) plus **Active Pump Stall Guard** (instantly boosts to `100%` and auto-raises `Min%` by `+10%` if a tach-monitored pump drops below 300 RPM for 2 consecutive ticks, preventing stall loops).
  - Optional tachometer RPM divisor (`÷1`, `÷2`, `÷3`) for multi-pulse AIO pumps.
  - Asymmetric hysteresis, moving-average smoothing, and smooth ramp-rate limiting to stop fan revving.
  - **Thermal Emergency Override:** Exceeding configurable CPU, Board/VRM, or GPU thresholds overrides all curves and drives controllable headers to `100%`.
  - **Clean Exit & Sleep Resume:** Exiting from the system tray or shutting down Windows automatically calls `SetDefault()` to return control to BIOS. Resuming from S3 sleep re-applies active curves.
- **Hardened Local Web UI (`127.0.0.1` only):**
  - Ephemeral **256-bit session token** generated in RAM on launch (`RNGCryptoServiceProvider`), never stored in config files.
  - Constant-time token verification, `HttpOnly; SameSite=Strict` session cookies, brute-force lockout (5 failed attempts / 60s), instant token rotation (revokes all sessions), DNS-rebinding `Host` checks, `Origin` + custom-header CSRF protection, and strict CSP.
  - 100% offline zero-CDN UI with live 5-minute charts, 8-second channel identification tester, and **EN / ES** toggle.
- **System Integrations:**
  - **MSI Afterburner Bridge:** Auto-detects Afterburner profile slots 1–5 for the active GPU and respects Afterburner by leaving GPU fan control disabled unless explicitly toggled on.
  - **Windows Power Plans:** Language-independent enumeration and 1-click switching from the dashboard or tray menu.
- **Lightweight System Tray App:** Zero console windows, live color-coded thermal badge (`CH`: green / amber / red), single-instance liveness check, and optional Task Scheduler auto-start without UAC prompts.

## Prerequisites

1. **Windows 10 / 11 (x64)** with .NET Framework 4.7.2+ (built into Windows).
2. **[PawnIO](https://github.com/namazso/PawnIO)** signed kernel driver (replaces legacy blocked `WinRing0`):
   ```powershell
   winget install namazso.PawnIO
   ```
3. **Visual Studio Build Tools / Roslyn** (for building from source via `scripts\build.ps1`).

## Quick Start

### Option 1: Download Prebuilt Release (Recommended — No Compiler Needed)

1. Install the signed **PawnIO** driver (once):
   ```powershell
   winget install namazso.PawnIO
   ```
2. Download `ControlHub-vX.Y.Z-win-x64.zip` from the [**Releases**](https://github.com/beastMM/controlhub/releases) page (built transparently via GitHub Actions, with `SHA256SUMS.txt`).
3. Extract the ZIP and double-click **`Start-ControlHub.bat`** (accept UAC).

### Option 2: Build from Source

```powershell
# 1. Clone the repository
git clone https://github.com/beastMM/controlhub.git
cd controlhub

# 2. Download official LibreHardwareMonitorLib v0.9.6, compile bin\ControlHub.exe, and run self-tests
powershell -ExecutionPolicy Bypass -File .\scripts\build.ps1

# 3. Launch elevated (UAC) into the system tray
.\scripts\start_controlhub.bat
```

On startup:
1. A native **Session Token** window displays your freshly generated `ch_...` 256-bit token (click **Copy Token**).
2. Paste the token into `http://127.0.0.1:5099/` to unlock your session.
3. Use **Test (8s)** on each discovered channel to identify your AIO pump and fans, assign roles/curves, and click **Save Configuration** (stored per-PC in `%LOCALAPPDATA%\ControlHub\config.json`).

## Optional Auto-Start (Windows Logon, No UAC Prompt)

- Enable: run `scripts\install_autostart.bat` (creates Task Scheduler entry `ControlHub` with `--minimized`).
- Disable: run `scripts\uninstall_autostart.bat`.

## Security

See [SECURITY.md](SECURITY.md) for the full threat model, authentication flow, and HTTP hardening details.

## Credits & License

- ControlHub source code is released under the [MIT License](LICENSE).
- Hardware sensor & Super I/O access is powered by [LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor) (MPL-2.0) and [PawnIO](https://github.com/namazso/PawnIO).
