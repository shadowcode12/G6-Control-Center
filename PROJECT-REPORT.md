# G6 Control Center Project Report

**Report date:** 2026-12-24  
**Repository:** shadowcode12/G6-Control-Center  
**Current development version:** 0.5.0  
**Current branch:** main  
**Project state:** Read-only monitoring application implemented; hardware control remains disabled.

## 1. Executive Summary

G6 Control Center is an independent, Windows-first monitoring application developed for the GIGABYTE G6 KF. The project has progressed from the earlier PySide6 prototype to a C# / WPF application targeting .NET 10.

The current application provides a dashboard for system utilization, memory, storage, uptime, NVIDIA GPU telemetry, CPU-related sensor discovery, and CLV0001 Insyde bridge detection. The application does not perform hardware writes. Fan control, EC/SMBus/ACPI writes, CPU power limits, GPU switching, and battery-charge controls remain intentionally disabled until the exact G6 KF hardware contract is validated.

The Windows solution builds successfully with zero warnings and zero errors.

## 2. Objectives Completed

### 2.1 Windows Application

- Created a WPF desktop application using an MVVM-style structure.
- Added a dashboard with system overview, GPU, processor, cooling, and hardware-control status cards.
- Established startup and unhandled-exception logging in `%LOCALAPPDATA%\G6ControlCenter\Logs\startup.log`.
- Added one-time and ongoing hardware-sensor diagnostics.
- Added an x64 build configuration for Windows.

### 2.2 System Telemetry

- CPU utilization through the Windows `GetSystemTimes` API.
- Physical-memory usage and capacity through `GlobalMemoryStatusEx`.
- System-drive usage and capacity through `DriveInfo`.
- System uptime through `Environment.TickCount64`.
- Effective CPU-frequency estimation from:
  - Windows Processor Information `% Processor Performance` PDH counter.
  - CPUID nominal/base frequency.
- Explicit UI/status distinction that the frequency value is an estimate rather than a direct per-core hardware clock reading.

### 2.3 NVIDIA GPU Telemetry

- NVIDIA GPU name and driver version.
- GPU utilization.
- GPU temperature.
- Board power.
- Dedicated VRAM usage.
- Graphics and memory clock values.
- Polling through `nvidia-smi` every three seconds.
- N/A or unavailable states when telemetry is missing or inaccessible.

### 2.4 Hardware Sensor Discovery

- Integration of `LibreHardwareMonitorLib` 0.9.6.
- Read-only sensor discovery for supported CPU, GPU, motherboard, and controller providers.
- Hardware sensor polling every five seconds.
- CPU temperature, reported core clock, CPU package power, and fan RPM discovery where exposed.
- N/A presentation for invalid or missing readings.
- Filtering of invalid, zero, or non-positive CPU package-power values.
- One-time hardware inventory written to `%LOCALAPPDATA%\G6ControlCenter\Logs\hardware-sensors.log`.
- Inventory details include hardware nodes, sensor names, types, values, elevation state, and diagnostic status.

### 2.5 OEM Interface Discovery

- Read-only discovery of the CLV0001 Insyde bridge interface.
- Detection of Windows-published CLV0001 interface paths.
- In-app CLV0001 status reporting.
- PowerShell tools for:
  - CLV0001 interface discovery.
  - Installed CLV0001 driver metadata collection.
  - Static PE inspection of the installed AcpiBridge.sys image.
- OEM research notes and an evidence collection bundle workflow.
- Explicit separation of confirmed observations, candidate findings, and unsupported assumptions.

### 2.6 Repository and CI

- .NET solution with a dedicated WPF project.
- Windows build workflow for pull requests and pushes to `main`.
- README, startup diagnostics documentation, OEM reverse-engineering notes, static binary analysis notes, third-party notices, and a research log.
- Preserved earlier PySide6 prototype code under `app/` for historical reference.

## 3. Technology Stack

| Area | Technology |
|---|---|
| UI | C# / WPF |
| Runtime | .NET 10 |
| Architecture | MVVM-style view models and services |
| Hardware sensor library | LibreHardwareMonitorLib 0.9.6 |
| GPU telemetry | NVIDIA `nvidia-smi` |
| System APIs | Windows APIs, PDH, CPUID, .NET framework services |
| OEM discovery | Windows Configuration Manager APIs and PowerShell diagnostics |
| CI | GitHub Actions on `windows-latest` |
| Legacy prototype | Python / PySide6 |

## 4. Repository Structure

```text
G6ControlCenter.sln
src/G6ControlCenter/
  Infrastructure/
  Models/
  Services/
  ViewModels/
  App.xaml
  MainWindow.xaml
.github/workflows/windows-build.yml
docs/
tools/
app/                  Earlier PySide6 prototype
README.md
RESEARCH-LOG.md
PROJECT-REPORT.md
THIRD-PARTY-NOTICES.txt
pyproject.toml
```

## 5. Research Completed

### 5.1 Exact G6 KF Inventory

The research documents the following verified environment details:

- GIGABYTE/CLEVO AppX package: `CLEVOCO.FnhotkeysandOSD`.
- Intel Core i7-13620H processor.
- NVIDIA GPU telemetry available through `nvidia-smi`.
- Windows-published CLV0001 and CLV0002 devices.
- CLV0001 implemented through Insyde AcpiBridge components.
- CLV0002 implemented through a separate CLEVO/DCHU package.
- No live WMI `CLEVO_GET` class was found in the collected inventory.
- No OEM executable or proprietary implementation was copied into the application.

### 5.2 Static OEM Binary Findings

Static inspection identified OEM components and possible communication routes, including:

- `GetCurrentCpuSpeed.dll`, with Windows PDH and WMI frequency-related exports.
- `InsydeDCHU.dll`, with CLV0001 interface enumeration and private DeviceIoControl `_DSM` behavior.
- `DCHUService.exe`, with fan, temperature, GPU, and hardware-setting string names.
- `AcpiBridge.sys` and `AcpiBridge1.sys` as separate CLV0001/CLV0002 package drivers.
- The exact installed CLV0001 AcpiBridge.sys image was identified as version 1.0.0.7 and Authenticode-valid.
- Candidate external Clevo findings were recorded as model-specific leads, not G6 KF specifications.

### 5.3 Confirmed Safety Boundary

The application currently:

- Does not open the CLV0001 device.
- Does not send IOCTL requests.
- Does not invoke OEM DLL exports.
- Does not invoke WMI methods or setters.
- Does not issue ACPI `_DSM`, EC, or SMBus operations.
- Does not change fan curves or hardware power settings.
- Does not load OEM DLLs or proprietary binaries.
- Does not automatically elevate the process.

## 6. Build and Validation Status

A solution build was run on 2026-12-24:

```text
dotnet build .\G6ControlCenter.sln -c Debug
```

Result:

- Build succeeded.
- 0 warnings.
- 0 errors.
- `G6ControlCenter.dll` was produced for `net10.0-windows`.

The repository also contains a GitHub Actions workflow that restores and builds the solution in Release configuration on `windows-latest`.

No automated C# unit-test project or test suite is currently present in the repository.

## 7. Known Limitations

- Sensor availability varies by laptop firmware, embedded-controller support, drivers, and process privileges.
- CPU temperature, core clock, package power, and fan RPM are not guaranteed to be exposed by LibreHardwareMonitor.
- Missing readings are intentionally shown as N/A rather than estimated.
- NVIDIA telemetry depends on an installed NVIDIA driver and accessible `nvidia-smi`.
- The effective CPU-frequency reading is derived telemetry, not a direct per-core sensor.
- The exact OEM firmware commands and side effects are not yet validated for the G6 KF.
- The CLV0001 interface can be detected, but CreateFile/IOCTL behavior remains unapproved.
- Version labels across `G6ControlCenter.csproj`, UI (`AppVersionInfo.BuildLabel`), `README.md`, and this report are now aligned at `v0.5.0`.

## 8. Remaining Work

1. Validate CPU temperature, package power, and fan RPM on the exact G6 KF.
2. Compare LibreHardwareMonitor readings against independent trusted sensor tools.
3. Determine whether elevated diagnostics expose additional read-only sensors.
4. Expand the initial read-only capability model as exact G6 KF sensors are validated.
5. Expand automated unit tests beyond telemetry parsing, N/A handling, CPU package-power filtering, and capability invariants.
6. Add automated application startup and UI smoke testing.
7. Continue static and dynamic OEM protocol analysis only under explicit safety approval.
8. Implement controls only after confirmed command IDs, bounds, rollback behavior, and firmware compatibility are established.
9. Add release packaging and an installer.
10. Keep project-version labels standardized across documentation and application UI (aligned at v0.5.0).

## 9. Safety and Governance

- Read-only behavior is the default and the project’s present operational requirement.
- Hardware-control features must remain gated until exact G6 KF protocols are verified.
- Any future control implementation should include:
  - Explicit capability detection.
  - Model-specific validation.
  - Safe minimum and maximum bounds.
  - Confirmation for state-changing actions.
  - Rollback behavior.
  - Audit logging.
  - Signed or independently verified protocol implementations.
- OEM binaries should remain external evidence artifacts and must not be committed to the public repository.

## 10. Final Assessment

The G6 Control Center project has completed the initial Windows application, telemetry dashboard, read-only sensor integration, diagnostics, CI build setup, and early OEM communication-path research milestones.

It is in a stable discovery and monitoring phase. The project should not be considered ready for hardware control until model-specific firmware behavior is safely validated. The current implementation is suitable for continued read-only development and user-side telemetry validation.
