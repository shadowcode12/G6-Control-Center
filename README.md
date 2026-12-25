# G6 Control Center

A Windows-first, independent control center for the GIGABYTE G6 KF. The active Windows application is built with **C# / WPF on .NET 10**. The earlier PySide6 prototype remains in `app/` as historical work and is not the current Windows application.

> This project is independent and is not affiliated with GIGABYTE or CLEVO. OEM software is studied only for interoperability research; no OEM executable or proprietary implementation is copied into this repository.

## Windows application

### Current milestone: v0.7.0 — OS-native controls and control audit log

- WPF application using an MVVM-style structure.
- Native WPF Monitoring sparklines keep up to 60 valid samples for CPU load, GPU utilization/temperature, and signed battery power rate. Missing/non-finite readings are skipped and never converted to zero; series show `N/A` or `Collecting samples...` until enough real samples exist.
- Dedicated Diagnostics workspace (`Ctrl+7`) for WMI/PDH/ACPI thermal/CLEVO_GET and OEM adapter availability, CLV0001 interface discovery, optional driver-inventory findings, and read-only tails of `hardware-sensors.log`, `startup.log`, and `control-audit.log`.
- Diagnostics utilities copy a plain-text telemetry/provider summary and open the existing logs folder; absent logs and inventories are reported without creating placeholder files.
- The optional driver inventory is read from `%LOCALAPPDATA%\\G6ControlCenter\\Logs\\driver-inventory.json` and analyzed with the existing schema/loader. It is never collected from hardware by the Diagnostics workspace.
- CPU utilization through Windows `GetSystemTimes`.
- A labelled effective CPU-frequency estimate from CPUID leaf `0x16` and the Windows Processor Information `% Processor Performance` PDH counter, with `Win32_Processor.MaxClockSpeed` × PDH fallback when CPUID nominal MHz is unavailable; both are derived values, not direct per-core clock sensors.
- Read-only battery telemetry through `GetSystemPowerStatus`, `CallNtPowerInformation(SystemBatteryState)`, and best-effort `ROOT\\WMI` `BatteryStaticData` designed-capacity data.
- Battery charge, source, saver, time remaining, mWh capacities, signed rate, and wear are shown only when reported; denied or missing designed-capacity data is `N/A (requires elevation or not exposed)`.
- Read-only active power-plan friendly name and primary display resolution/refresh rate through documented Windows APIs.
- Primary-display refresh-rate selection dynamically enumerates and filters modes for the current width, height, and bits-per-pel. Each requested rate must pass `ChangeDisplaySettingsExW` with `CDS_TEST` before it is applied with `CDS_UPDATEREGISTRY`; unconfirmed changes revert after a mandatory 15-second countdown. Kept changes can be manually reverted during the current session.
- Windows power plans are enumerated by `PowerEnumerate(ACCESS_SCHEME)` and `PowerReadFriendlyName`; switching uses `PowerSetActiveScheme` and verifies the active GUID with `PowerGetActiveScheme`. The previous plan is available for one-click restoration.
- OS-native settings are labeled **OS-native · reversible** and are separate from OEM hardware capabilities. Display and power-plan controls invoke documented Windows settings APIs only after explicit user actions.
- Timestamped OS-control audit entries are appended to `%LOCALAPPDATA%\\G6ControlCenter\\Logs\\control-audit.log` and are available as a third Diagnostics log tab.
- Fan curve, thermal profile, battery charge limit, GPU mode and keyboard RGB remain visibly **Blocked · Safe Mode (hardware writes disabled)**. `OEM_BRIDGE_WRITES_ENABLED=false`; no OEM DLLs, CLV0001/AcpiBridge handles, IOCTLs, WMI methods, EC/SMBus/ACPI/HID writes are used.
- Workspace navigation with keyboard shortcuts, active styling, workspace scroll reset, OS-native Performance controls, and status-only Battery/Keyboard views.
- CLV0001 Insyde bridge presence discovery through Windows Configuration Manager's device-interface list API. This confirms published-path discovery only; the app does not open the device or send IOCTL/ACPI/EC requests.
- Explicit capability model (`HardwareCapabilitySnapshot`) separating read-only telemetry, discovery-only interfaces, reversible OS-native controls, and blocked hardware-control writes.
- Single-source-of-truth version metadata (`AppVersionInfo.BuildLabel` = `v0.7.0 · OS-Native Controls & Audit Log`) aligned with `G6ControlCenter.csproj`.
- Physical memory through `GlobalMemoryStatusEx`.
- System drive capacity and usage through `DriveInfo`.
- System uptime through `Environment.TickCount64`.
- NVIDIA GPU name, utilization, temperature, power draw, VRAM usage, graphics clock, memory clock and driver version through `nvidia-smi`.
- CPU temperature, reported core clock, CPU package power and fan RPM discovery through `LibreHardwareMonitorLib` 0.9.6.
- A one-time hardware inventory is written to `%LOCALAPPDATA%\\G6ControlCenter\\Logs\\hardware-sensors.log`, including the detected hardware nodes, sensor names, types, values and whether the process was elevated.
- Zero/invalid CPU package-power placeholders are shown as N/A rather than as a real 0.0 W reading.
- Hardware sensor polling runs on a background task every 5 seconds; NVIDIA polling runs every 3 seconds.
- Missing or inaccessible sensors are displayed as N/A/not exposed. No temperature or fan values are estimated.
- Startup and unhandled-exception logging to `%LOCALAPPDATA%\G6ControlCenter\Logs\startup.log`.

### Requirements

- Windows 10/11 x64
- .NET 10 SDK
- NVIDIA driver and `nvidia-smi.exe` for NVIDIA telemetry
- Internet access on first restore to download NuGet packages
- Visual Studio with the .NET desktop development workload (optional; VS Code + SDK is sufficient)

### Build and run (PowerShell)

Run these commands from the repository root:

```powershell
dotnet restore .\G6ControlCenter.sln
dotnet build .\G6ControlCenter.sln -c Debug
dotnet test .\G6ControlCenter.sln -c Debug --no-build
dotnet run --no-build --project .\src\G6ControlCenter\G6ControlCenter.csproj
```

### Sensor access and permissions

The hardware sensor library supports Intel CPUs, NVIDIA/AMD/Intel GPUs, motherboards and controllers. Actual sensor availability depends on the laptop's embedded controller, motherboard support and driver access. Some sensors require Administrator privileges. The application does not automatically elevate itself; first test it normally. If the library reports that sensor access is denied, an Administrator-only diagnostic run can be considered separately.

### Diagnostics

If the application exits without showing a window, inspect:

```text
%LOCALAPPDATA%\G6ControlCenter\Logs\startup.log
```

The hardware sensor panel also displays the sensor library's current availability status. The first sensor scan writes a complete inventory to `%LOCALAPPDATA%\\G6ControlCenter\\Logs\\hardware-sensors.log`; this report helps distinguish a missing sensor from a permission or hardware-provider issue.

## Safety boundaries

The application allows explicit, reversible changes to Windows display refresh rate and Windows power plan through documented OS-native APIs. Display modes are pre-tested, require confirmation within 15 seconds, and automatically revert if unconfirmed; power-plan changes are verified and the previous plan can be restored. OS-control tests use mocked backends and never change the test host's settings. The app does **not** write to EC/SMBus/ACPI/HID, change fan curves or thermal profiles, set CPU power limits, switch OEM GPU modes, or alter battery charge thresholds. It does not load OEM DLLs, open CLV0001/AcpiBridge device handles, invoke WMI methods, or issue IOCTLs. `OEM_BRIDGE_WRITES_ENABLED` remains false. LibreHardwareMonitor is used only for sensor discovery and read-only values. Some sensor providers may require elevated access; the application does not request Administrator privileges by default. Missing readings remain unavailable instead of being fabricated.

### v0.1 read-only foundation

The v0.1 foundation separates core telemetry models/configuration/safety guards, WMI/PDH providers, OEM bridge placeholders, diagnostics, and the WPF status view. It reads `Win32_Processor.MaxClockSpeed` from `ROOT\CIMV2`, samples `\Processor Information(_Total)\% Processor Performance` through PDH, and probes the documented ACPI thermal-zone WMI class when available. `CLEVO_GET` is checked only as class metadata; no method or instance is invoked. Missing WMI classes and unavailable counters are surfaced as unsupported/unavailable rather than guessed.

OEM bridge adapters (`InsydeDCHU`, `GetProductdll`, and `AcpiBridge`) are status-only and report `unverified_contract`. `OEM_BRIDGE_WRITES_ENABLED` is false by default; there is no device handle, raw IOCTL, undocumented request structure, ACPI write, or EC write in this foundation. Exact AcpiBridge device handle/path, IOCTL codes, and DCHU request structures remain unknown and must be confirmed from device-specific evidence before any write implementation.

Driver inventory diagnostics accept JSON matching [the inventory schema](./src/G6ControlCenter/diagnostics/driver-inventory.schema.json), with SHA-256 binary entries and driver-to-image bindings. Findings flag expected-vs-bound filename mismatches (including `AcpiBridge.sys` vs `AcpiBridge1.sys`), missing binary hashes, and whether `DCHU`/`LegacyDCHU` hashes match. To attach future reverse-engineering dumps, keep original dumps and binaries in a local, access-controlled evidence bundle (not in source control), record each file's SHA-256 and collection context, and add a sanitized JSON inventory plus evidence references to the review. Put interpretation and verified offsets/symbols in `docs/OEM-SENSOR-REVERSE-ENGINEERING.md`; label hypotheses separately and do not include unverified IOCTL values or request layouts as executable code.

## Repository layout

```text
G6ControlCenter.sln
src/G6ControlCenter/
  core/                               # Models, capabilities, config, safety guards
  providers/wmi_pdh/                  # WMI and PDH read-only telemetry
  providers/oem_bridge/               # Status-only unverified OEM adapters
  diagnostics/                        # Binary hash and driver-binding inventory
  ui/                                 # v0.1 read-only status view model
  Infrastructure/
  Models/
  Services/
  ViewModels/
app/                                  # Earlier PySide6 prototype (preserved)
docs/
.github/workflows/windows-build.yml
```

## Roadmap

1. Reliable app startup and Windows read-only telemetry.
2. CPU and NVIDIA GPU telemetry.
3. Validate CPU temperature, package power and fan RPM sensor sources on the exact G6 KF; the current CPU frequency value is an explicitly labelled Windows performance-counter estimate.
4. Exact hardware inventory and read-only device capability discovery.
5. Hardware abstraction layer with per-feature capability gates.
6. Carefully scoped controls with bounds, confirmation, rollback and audit logs.
7. Packaging, diagnostics and background resource profiling.

## Development principles

- Prefer documented Windows APIs and read-only sensor interfaces over undocumented register writes.
- Keep telemetry lightweight and rate-limited.
- Hardware writes remain disabled until device-specific protocols are verified.
- Display unavailable sensor readings as unavailable; never invent or silently substitute values.
- Separate confirmed observations from hypotheses in research notes.
- Preserve the ability to revert every control change.

## Third-party notices

- LibreHardwareMonitorLib is distributed under the Mozilla Public License 2.0. See [the upstream project](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor) and [LICENSE](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor/blob/master/LICENSE).


## OEM sensor investigation

The repository includes OEM communication-path research notes in docs/OEM-SENSOR-REVERSE-ENGINEERING.md. The notes distinguish evidence from the user's own CC40 package from candidate findings published for a different Clevo model. No vendor DLLs are committed, no WMI methods are invoked by the app, and no ACPI/EC writes are performed.

### Check the CLV0001 device interface (no file upload required)

Run this from PowerShell:

```powershell
powershell.exe -ExecutionPolicy Bypass -File .\\tools\\Test-InsydeBridgeDiscovery.ps1
```

It lists Windows-published paths for the Insyde interface GUID found in the installed oem30.inf. The script does not open the device or send IOCTLs. Paste the console output when reporting the result.
### Collect exact G6 KF OEM interface evidence

Keep GIGABYTE Control Center open, then run PowerShell as Administrator for the fullest process-module inventory. From the repository root:

```powershell
powershell.exe -ExecutionPolicy Bypass -File .\\tools\\Collect-ClevoEvidence.ps1
```

The collector inventories CLV0001, CLV0002 and PNP0C14 device properties, root\\WMI class/method metadata, services, loaded modules, driver INF files and candidate DLL metadata. It does not invoke WMI methods, load vendor DLLs, call DeviceIoControl, or access ACPI/EC.

It saves an evidence bundle at:

```text
%USERPROFILE%\\Desktop\\G6-RE\\OEM-Sensor-Evidence.zip
```

Vendor binaries and driver files are copied to the local bundle for static analysis only. They are not committed to the public GitHub repository.

### CLV0001 driver metadata (no binary upload required)

Run this from PowerShell:

```powershell
powershell.exe -ExecutionPolicy Bypass -File .\tools\Get-Clv0001DriverInfo.ps1
```

It prints the CLV0001 service name, installed INF, resolved AcpiBridge.sys path, file version, SHA-256 and signature status. Paste the output; no ZIP or binary upload is needed. It does not open the device or send any hardware request.
