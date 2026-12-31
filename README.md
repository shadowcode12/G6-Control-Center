# G6 Control Center

A Windows-first, independent control center for the **GIGABYTE G6 KF** built with **C# / WPF on .NET 10**. The earlier PySide6 prototype remains in `app/` as historical work and is not the current Windows application.

> This project is independent and is not affiliated with GIGABYTE or CLEVO. OEM software is studied only for interoperability research; no OEM executable, vendor DLL, or proprietary implementation is copied into or loaded by this repository.

## Current Version: v3.5.1

Single-source-of-truth version metadata lives in `AppVersionInfo` (`v3.5.1 · G6 Control Center`) aligned with [`src/G6ControlCenter/G6ControlCenter.csproj`](src/G6ControlCenter/G6ControlCenter.csproj).

### Supported hardware lock (`HardwareModelGate`)

`CLV0001` hardware writes (fans, CPU power limits, battery charging, keyboard lighting, OEM power mode, and dGPU power toggle) are permitted only on this verified hardware combination:

| Manufacturer | Model | BIOS |
|---|---|---|
| Gigabyte | G6 KF | FD12 |

On any other model or BIOS version, `CLV0001` writes are refused. This hardware lock does not cover reversible Windows settings or NVIDIA NVML controls. Use hardware controls at your own risk.

---

## Features & Workspaces

| Shortcut | Workspace | What it covers |
|---|---|---|
| `Ctrl+1` | **Dashboard** | System overview, status badges, and 1-click **`dGPU: ON / OFF`** toggle |
| `Ctrl+2` | **Monitoring** | Live 60-sample native WPF sparklines and opt-in **Start with Windows (in the tray)** toggle |
| `Ctrl+3` | **Performance** | `CLV0001` fan modes/curves/presets, CPU PL1/PL2/PL4 limits, Windows CPU tuning, OEM power mode, Windows power plan, refresh-rate switch, and Smart Auto v2 |
| `Ctrl+4` | **Battery** | Battery health/wear telemetry and FlexiCharger charge limiting (`CLV0001 0x1E / 0x1F`) |
| `Ctrl+5` | **GPU** | 4-state RTX 4060 status, in-process NVML telemetry, 1-click **`dGPU: ON / OFF`**, GPU tuning presets/clock cap, and Intel UHD Graphics live PDH telemetry |
| `Ctrl+6` | **Keyboard** | Per-brightness/color/effect controls, 20-shade palette, sleep timer, boot effect, and software RGB effects engine |
| `Ctrl+7` | **Optimizer** | `Gaming Boost` toggle with active-state feedback and RAM cleanup |
| `Ctrl+8` | **Diagnostics** | Provider capabilities, `CLV0001` interface status, optional `driver-inventory.json` analysis, copyable summary, and log tails |
| `Ctrl+9` | **Help Center** | Built-in feature reference, safety notes, and troubleshooting |

### Telemetry (lightweight & read-only)

- **CLV0001 EC telemetry (`IOCTL 0x00322400`, `_DSM` function 12):** Read-only CPU/GPU temperatures, CPU/GPU fan RPM, and fan duty cycle via `cfgmgr32.dll` + `kernel32.dll` (no OEM vendor DLLs, zero `WinRing0`).
- **In-process NVIDIA NVML telemetry (`nvml.dll`):** Loaded strictly from `System32` / trusted driver directories (no 1-second `nvidia-smi.exe` polling loop). Includes verified G6 KF RTX 4060 Laptop (75 W) spike filtering (clamps ceiling using `nvmlDeviceGetPowerManagementLimit` up to `110 W` and rejects idle-clock power glitches). `NvidiaSmiService` remains only as a fallback when `nvml.dll` is unavailable.
- **4-state dGPU status & sleep guard:** Uses `cfgmgr32.dll` (`CM_POWER_DATA.PD_MostRecentPowerState` and `CM_Get_DevNode_Status` `CM_PROB_PHANTOM = 45`) to distinguish:
  1. `Active` (live telemetry)
  2. `Awake · NVML paused on DC` (battery, no matched game; uses valid EC GPU temp when available, ignoring Clevo `<= 20°C` placeholders)
  3. `AsleepD3` (dGPU in `D3` sleep)
  4. `HardwareGated` (PCIe node phantom / powered off)
  So telemetry polling never wakes a sleeping or hardware-gated RTX 4060.
- **Intel UHD Graphics telemetry:** Matches DXGI adapter LUID (`0x8086`) against Windows PDH counters for `3D`, `Video Decode`, and `Shared Usage` with zero child processes.
- **CPU, RAM, disk, battery & uptime:** `GetSystemTimes`, labeled effective CPU frequency estimate (CPUID leaf `0x16` / `Win32_Processor.MaxClockSpeed` × `% Processor Performance`), `GlobalMemoryStatusEx`, `DriveInfo`, `Environment.TickCount64`, `GetSystemPowerStatus`, `CallNtPowerInformation(SystemBatteryState)`, and best-effort `ROOT\WMI` `BatteryStaticData`.
- **Sparklines:** `RollingHistoryBuffer(60)` skips missing/non-finite samples (never coerces missing readings to `0`).

### Hardware & OS controls

- **Fan control (`CLV0001`):** Starts locked per session; supports Automatic/Maximum modes, increments, validated monotonic custom CPU/GPU fan curves, JSON presets, audit logging, and exit auto-revert.
- **Battery charge limiting — FlexiCharger (`CLV0001 cmd=4, SubCMD=0x1E / 0x1F`):**
  - Uses `0x1E` as the authoritative read (reports enabled state, current Start/Stop %, and EC-supported Start/Stop percentage tables; on G6 KF FD12: Start `40/50/60/70/80/95%`, Stop `60/70/80/90/100%`).
  - Writes `0x1F` strictly with `enable` = `0` (OFF / Full 100%) or `1` (ON / Limit active) and EC-supported thresholds: **80% Desk Cap** (`[0x01, 70, 80]`), **Custom FlexiCharger** (`[0x01, start, stop]` via EC-synced dropdowns), and **Full 100% / Reset Default** (`[0x00, 95, 100]`).
  - Immediately verifies every write via `0x1E` read-back and reports failure if the EC ignores a write.
  - Legacy `0x15` / `0x16` stays in the allowlist only as fallback if an EC reports `SupportedModesMask != 0`. Charge limits persist across app exit.
- **1-click `dGPU: ON / OFF` toggle (persistent across restarts & cold boots):** Available on Dashboard and GPU tab (requires Administrator elevation; independent of the CPU/Battery/Keyboard session lock). Executes verified `CLV0001 cmd=4, SubCMD=0x22` (`0` = OFF, `1` = ON) combined with pure Win32 `cfgmgr32.dll` `NVPCF` (`ACPI\NVDA0820\NPCF`) disable/enable and PCIe bus re-enumeration.
  - Pre-checks `HardwareModelGate` / write access *before* shutting down NVML or disabling `NVPCF`, and rolls back `EnableNvpcf()` on any failure.
  - Confirms only when `nvmlDeviceGetGraphics/ComputeRunningProcesses_v3` detects active apps on the RTX 4060 (stays instant 1-click when idle).
  - Turning `dGPU: OFF` pauses Smart Auto and persists across exit, restart, cold boot, and sleep (`dgpu-off-state.flag` + `startup-profile.json` under Admin-protected `%ProgramData%\G6ControlCenter\`). On boot/resume, `dGPU OFF` is re-applied automatically with cold-boot retries until the user explicitly turns `dGPU: ON` or runs **Emergency Reset**.
  - Allows a narrow recovery-only `0x22 [0x01]` (`dGPU ON`) path if a BIOS update triggers `HardwareModelGate` while `dgpu-off-state.flag` shows this app turned the dGPU off.
- **CPU power limits (`CLV0001 cmd=4, SubCMD=0x44`) & Windows CPU tuning:** Validated PL1/PL2/PL4 limits with in-flight write serialization and bounded (1500 ms) exit auto-revert to EC defaults, plus Windows `powrprof` Turbo Boost mode, EPP, and Max Processor State (saving and restoring original AC/DC values on exit).
- **OEM power mode (`CLV0001 cmd=4, SubCMD=0x36 / 0x37`):** Read and audited write of EC power modes.
- **NVIDIA GPU tuning:** Presets (`Stock Default`, `Cool & Efficient` at 0/0 offsets + `1800 MHz` clock cap, `Gaming OC`) using in-process NVML clock locking and best-effort NVAPI offset probing; resets requested while the dGPU is asleep/gated are queued (`_pendingHardwareReset`) and flushed on wake. Note: `GPU Hot Spot` and `Memory Junction` are honestly labeled `"Not exposed by NVML"` on RTX 4060 Laptop.
- **Optimizer (`Ctrl+7`):** Background single-pass process scanning (no UI-thread lag), `Clean RAM` excluding the active foreground window, tracked games, and matched game processes, and `Gaming Boost` never raising `Idle` / `BelowNormal` priorities.
- **Keyboard lighting:** Brightness, 20-shade palette, hardware effects, sleep timer, boot effect, and software `KeyboardLightingEngine` (`Breathing`, `Spectrum Cycle`, `Thermal Reactive`) with 100 ms cooldown and step-8 deduplication.
- **Smart Auto v2:** Pure deterministic evaluator (`ManualPause → SectionLocks → BatteryPolicy → AppRules → Borderless/Fullscreen + Active dGPU → LoadHeuristics → IdleEco`) with:
  - Independent AC + DC cooling-only thermal fan floor (`>= 85°C` CPU / `>= 80°C` GPU for `6s`, hysteresis cooldown before stepping down; never raises PL1/PL2 due to heat)
  - Stale-sensor fallback to `FirmwareAuto` (`EC Default`) without overwriting with `Silent`, plus preserving thermal fan floor when unlocking Fans
  - Borderless-windowed fullscreen game detection (style + DWM extended frame bounds + `>= 20%` dGPU load), alt-tab busy hold, paused-game idle guard, and media/display-awake idle-drop blocking
  - Merged pending-intent bounded apply queue (`SmartAutoApplyQueue`, OR-merging tier/fan/Hz flags so rapid updates never drop a tier transition) serialized through a shared `SemaphoreSlim`
  - Auto-retrying battery and OS/display polling (unknown `"N/A"` battery state preserves last known AC/DC state and fails conservatively to battery rather than assuming AC)
  - Structured tier-transition audit logging
- **Reversible OS-native settings:** Internal-panel `60 Hz / 165 Hz` refresh-rate switching (`CDS_TEST` pre-validation + 15-second confirmation/auto-revert), Windows power-plan switching (`PowerSetActiveScheme` + read-back verification), and Windows power overlay sync (`WindowsPowerOverlayService`).
- **Start with Windows & persistent profile safety:** Opt-in elevated scheduled task `G6ControlCenter` (queried asynchronously during startup; requires installation under `Program Files`), `<StartupHookSupport>false</StartupHookSupport>`, and `startup-profile.json` stored under Admin-only write-ACL'd `%ProgramData%\G6ControlCenter\` with `256 KB` / `MaxDepth = 8` / `ConfigValidator` clamping. Remembers last **dGPU OFF**, **Fans**, **CPU power limits**, **CPU tuning**, **GPU tuning**, and **OEM power mode** across restarts/cold boots (default-enabled on fresh installs; fail-safe `false` on corrupt/oversized JSON).
- **Safe shutdown & bounded queues:** `OnSessionEnding` runs a bounded (`2000 ms`) thread-pool-safe revert with `ShutdownBlockReasonCreate`/`Destroy`; `RunSerialized` hardware queues are capped at `32`; `control-audit.log` rotates at `5 MB × 2` backups with reverse-seek tail reading.

---

## Requirements

- Windows 10/11 x64
- **.NET 10 SDK** (to build from source; the default installer is **self-contained** and bundles the .NET 10 runtime)
- Official GIGABYTE/Insyde ACPI Bridge driver (`CLV0001` / `AcpiBridge.sys`) for EC telemetry and hardware controls
- NVIDIA driver for RTX 4060 NVML telemetry/tuning
- **Inno Setup 6** (only to compile the Windows setup installer; install via `winget install JRSoftware.InnoSetup`)

## Build, test, and run (PowerShell)

Run from the repository root:

```powershell
dotnet restore .\G6ControlCenter.sln
dotnet build .\G6ControlCenter.sln -c Release
dotnet test .\G6ControlCenter.sln -c Release --no-build --blame-hang-timeout 15s
dotnet run --no-build -c Release --project .\src\G6ControlCenter\G6ControlCenter.csproj
```

Current automated test suite: **437/437 unit tests passing** (hardware/OS tests use mocked backends and never mutate host hardware or Windows settings).

## Build the Windows Installer (`G6ControlCenter-Setup.exe`)

Run the one-command build script:

```powershell
.\scripts\build-installer.ps1
```

Optional flags:

- `-SelfContained:$false` — build a smaller framework-dependent installer (requires .NET 10 Desktop Runtime on the target PC; defaults to `$true` / self-contained).
- `-Configuration Debug|Release` — build configuration (defaults to `Release`).
- `-SkipTests` — skip `dotnet test` during packaging.

The script locates `ISCC.exe`, reads the version dynamically from source, runs build + tests, publishes `win-x64` to `publish\win-x64\`, compiles [`installer/G6ControlCenter.iss`](installer/G6ControlCenter.iss), and outputs:

```text
installer\Output\G6ControlCenter-Setup-3.5.1.exe
```

Installer behavior:
- Installs to `Program Files\G6ControlCenter` (required for the optional elevated `G6ControlCenter` startup task) with Administrator elevation and in-place upgrades via a stable `AppId`.
- Removes the `G6ControlCenter` scheduled task on uninstall (`schtasks.exe /Delete /TN "G6ControlCenter" /F`) and warns before uninstalling if `dgpu-off-state.flag` indicates the RTX 4060 is still turned OFF.
- Preserves `%LOCALAPPDATA%\G6ControlCenter` user presets and logs across upgrades/uninstalls.

---

## Diagnostics & Logs

Logs are stored under:

```text
%LOCALAPPDATA%\G6ControlCenter\Logs\
```

- `startup.log` — startup flow and unhandled exceptions
- `hardware-sensors.log` — hardware/provider discovery & state transitions
- `control-audit.log` — timestamped audit trail of hardware, OS-control, Smart Auto, and dGPU toggle actions

If the app exits without showing a window, check `startup.log` first. Some EC/driver operations require running as Administrator.

## Safety boundaries

- **Hardware lock:** `HardwareModelGate` enforces `Gigabyte / G6 KF / FD12` for `CLV0001` writes (with a narrow recovery-only exception for `0x22 [0x01]` `dGPU ON` when `dgpu-off-state.flag` shows this app turned the dGPU off).
- **Narrow allowlists:** `CLV0001 cmd=4` read allowlist (`0x15`, `0x1E`, `0x36`) and write allowlist (`0x16`, `0x1F` with `enable <= 1`, `0x22` with `0/1`, `0x37`, `0x44` with validated PL bounds); fan and keyboard builders enforce separate narrow allowlists.
- **Zero `WinRing0`, safe native loading & local file hardening:** `RenderMode.SoftwareOnly`, `<StartupHookSupport>false</StartupHookSupport>`, no `WinRing0`, no OEM executables/DLLs loaded, `System32`-locked / trusted-directory loading for native libraries (`nvml.dll`, `cfgmgr32.dll`, `powrprof.dll`), handle-based `FILE_FLAG_OPEN_REPARSE_POINT` verification via `SafeLocalFileGuard` (plus direct `explorer.exe` invocation with `UseShellExecute = false`), and Admin-only write ACLs on `%ProgramData%\G6ControlCenter\`.
- **Generic OEM bridge guard & pinned CI:** `OEM_BRIDGE_WRITES_ENABLED` remains `false`; unverified adapters (`InsydeDCHU`, `GetProductdll`, `AcpiBridge` stubs) remain status-only (`unverified_contract`), and GitHub Actions in `.github/workflows/windows-build.yml` are pinned to full commit SHAs.
- **Audit & safe defaults:** Per-section unlock toggles default to locked; volatile fan, CPU power, Windows CPU tuning, and GPU clock-cap overrides auto-revert on exit/shutdown (with bounded shutdown handshake). Missing or stale sensor readings are never coerced to `0°C` or `0%`.

## Repository layout

```text
G6ControlCenter.sln
installer/
  G6ControlCenter.iss                 # Inno Setup 6 installer script
scripts/
  build-installer.ps1                 # One-command build, test, publish & setup compiler
src/G6ControlCenter/
  core/                               # Core telemetry models, capabilities, config, safety guards
  providers/wmi_pdh/                  # WMI and PDH read-only telemetry
  providers/oem_bridge/               # Status-only unverified OEM adapters
  diagnostics/                        # Binary hash and driver-binding inventory
  Security/                           # HardwareModelGate and validation helpers
  Models/                             # Domain models & AppVersionInfo
  Services/                           # CLV0001, NVML, NVPCF, iGPU, Smart Auto v2, OS controls
  ViewModels/                         # MainViewModel, HelpCenter, Optimizer, GPU tuning
  ui/                                 # Workspace view models (SystemControls, Battery, Status)
tests/G6ControlCenter.Tests/          # 437 automated xUnit tests (mocked backends)
tools/                                # Read-only PowerShell driver/evidence inspection scripts
docs/                                 # Reverse-engineering notes & contracts
app/                                  # Earlier PySide6 prototype (preserved)
.github/workflows/windows-build.yml
```

## Development principles

- Prefer documented Windows APIs and verified, narrowly allowlisted protocols over undocumented arbitrary register writes.
- Keep telemetry lightweight, event-aware, and sleep-safe so idle battery draw and GPU clocks stay low.
- Display unavailable sensor readings as unavailable; never invent or silently substitute `0`.
- Preserve audit logging and reversible defaults for every hardware/OS control.
- Separate confirmed hardware observations from hypotheses in `docs/`.

## Third-party notices

- Current `src/G6ControlCenter` depends only on `System.Management` `10.0.2` (NuGet).
- Earlier milestones referenced `LibreHardwareMonitorLib` `0.9.6` (MPL-2.0); historical notice remains in [`THIRD-PARTY-NOTICES.txt`](THIRD-PARTY-NOTICES.txt) and [the upstream project](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor).

---

## OEM sensor investigation

Research notes live in [`docs/OEM-SENSOR-REVERSE-ENGINEERING.md`](docs/OEM-SENSOR-REVERSE-ENGINEERING.md) and [`docs/clv0001-readonly-contract.md`](docs/clv0001-readonly-contract.md). No vendor DLLs are committed to the repository.

### Check the CLV0001 device interface (no file upload required)

```powershell
powershell.exe -ExecutionPolicy Bypass -File .\tools\Test-InsydeBridgeDiscovery.ps1
```

Lists Windows-published paths for the Insyde interface GUID without opening the device or sending IOCTLs.

### Collect exact G6 KF OEM interface evidence

Keep GIGABYTE Control Center open, then run PowerShell as Administrator:

```powershell
powershell.exe -ExecutionPolicy Bypass -File .\tools\Collect-ClevoEvidence.ps1
```

Saves a local-only evidence bundle at `%USERPROFILE%\Desktop\G6-RE\OEM-Sensor-Evidence.zip` (never commit vendor binaries to GitHub). Does not invoke WMI methods, load vendor DLLs, call `DeviceIoControl`, or access ACPI/EC.

### CLV0001 driver metadata (no binary upload required)

```powershell
powershell.exe -ExecutionPolicy Bypass -File .\tools\Get-Clv0001DriverInfo.ps1
```

Prints the `CLV0001` service name, installed INF, resolved `AcpiBridge.sys` path, file version, SHA-256, and signature status without opening the device or sending hardware requests.
