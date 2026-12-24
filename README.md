# RyzenPulse

**Safe User-Space AMD Ryzen Thermal & Power Controller for Windows 10/11 (x64)** — built with **.NET 8 WinForms + Microsoft Edge WebView2**, Windows `powercfg.exe`, and optional **HVCI-safe signed PawnIO** (`RyzenSMU`).

---

## Core Safety & Architecture

- **HVCI-Safe Signed Driver Boundary (`PawnIoSmuBridge.cs`):** Reads telemetry via Windows WMI (`HP BIOS WMI` / `MSAcpi_ThermalZoneTemperature`) and communicates exclusively with the official Microsoft-signed `PawnIO` kernel driver (`C:\Program Files\PawnIO\RyzenSMU.bin`, verified by SHA-256) — never uses unsigned drivers (`WinRing0` blocked).
- **Strict Clamped Limits (`SafePowerCli.cs`):** Enforces safe bounds (`TctlTemp` `70–95°C`, STAPM / Fast / Slow power limits `15–45W`), with **Dry-Run enabled by default** (`DRY_RUN_DEFAULT = true`) until explicitly switched to live mode.
- **Anti-Cheat Isolation Guard:** Detects active anti-cheat processes (e.g., Vanguard `vgc`, FACEIT) and automatically blocks PawnIO SMU writes while keeping read-only WMI telemetry active.
- **Deterministic Teardown & Baseline Restoration (`Program.cs`):** Captures original Windows `powercfg` settings at startup and restores them synchronously on normal exit, crash, console control signals, or Windows logoff/shutdown.
- **Power-Source Scenarios & Tray Daemon (`ScenarioManager.cs`):** Supports automatic presets on launch, AC plug-in, battery switch, and session resume, plus minimize-to-tray and single-instance activation.
- **Optional DriveGuard Telemetry (`DriveGuardTelemetryReader.cs`):** Strictly read-only subscriber for `%LOCALAPPDATA%\DriveGuard\telemetry\status.json` (64 KB size cap and reparse-point safety verification).

---

## Project Structure

```text
RyzenPulse/
├── RyzenPulse.sln            # Solution containing app & test projects
├── RyzenPulse/               # .NET 8 WinForms + WebView2 application
│   ├── Backend/              # SafePowerCli, PawnIoSmuBridge, RyzenSmuService,
│   │                         # ScenarioManager, SettingsManager, DriveGuardTelemetryReader
│   ├── WebUI/                # HTML/CSS/JS dashboard rendered in WebView2
│   ├── MainForm.cs           # Tray host, WebView2 RPC bridge & timers
│   ├── Program.cs            # Single-instance guard & teardown hooks
│   └── app.manifest          # Elevation & PerMonitorV2 DPI manifest
└── RyzenPulse.Tests/         # 68 xUnit unit, fuzz, race, soak & teardown tests
```

---

## Download (Windows 10/11 x64)

1. Download `RyzenPulse-v1.1.0-win-x64.zip` from [GitHub Releases](https://github.com/pwrsonunknown/RyzenPulse/releases).
2. Extract the archive and launch `RyzenPulse.exe` *(Administrator elevation is requested for `powercfg` / PawnIO control)*.
3. **Prerequisites:** Windows 10/11 WebView2 Runtime (built into Windows 11). For live SMU register tuning beyond Windows `powercfg` & WMI telemetry, install the official signed [PawnIO driver](https://pawnio.eu/).

---

## Building & Testing from Source

**Prerequisites:** [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) on Windows x64

```powershell
# Restore & run full 68-test verification suite
dotnet test RyzenPulse.Tests/RyzenPulse.Tests.csproj -c Release

# Build standalone portable Windows x64 bundle
dotnet publish RyzenPulse/RyzenPulse.csproj -c Release -r win-x64 --self-contained true -o dist/RyzenPulse
```
