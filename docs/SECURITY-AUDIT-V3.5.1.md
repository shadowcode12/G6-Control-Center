# G6 Control Center — Security, Bug & Loophole Audit (`v3.5.1`)

**Date:** `2026-12-31`  
**Branch / Commit:** `feat/gpu-mode-switch-and-cleanup` (`70cf2c8`)  
**Automated Test Baseline:** `437/437` passed (`0` failed, `0` skipped, `0` warnings, `0` errors)  
**Scope:** Deep read-only source audit covering security boundaries, allowlists, file/IPC handling, concurrency, recovery logic, installer, and `tools/*.ps1` scripts. Zero code was modified.

---

## Executive Summary

The core hardware safety locks (`HardwareModelGate`), `LOAD_LIBRARY_SEARCH_SYSTEM32` bootstrap, HTTPS URL allowlist, FlexiCharger (`0x1E / 0x1F`) validation, and `tools/*.ps1` read-only scripts checked out clean. However, this audit found:

- **3 High** security issues (raw config file writes bypassing reparse-point checks, `%TEMP%` startup XML pre-lock window, and auto-elevated `.NET` host env-var surface)
- **7 Medium** bugs / loopholes / races (unbounded `0x37` OEM power mode byte, fail-open `HasReparsePoint`, stale `dgpu-off-state.flag` after Emergency Reset, unguarded `WriteRecoveryDgpuOn`, `KeyboardLightingEngine` CTS disposal race + ignored errors, uncapped CPU power queue, and unnecessary `GenericWrite` open on blocked models)
- **6 Low** hygiene / defense-in-depth items

---

## High Severity (Security)

| # | Issue | Location | Risk & Recommended Fix |
|---|---|---|---|
| **H1** | **4 user-config services still perform raw `File.WriteAllText` / `File.Move` / `File.ReadAllText` (reparse-point bypass)** | `src/G6ControlCenter/Services/JsonFanPresetService.cs:480-487`<br>`src/G6ControlCenter/Services/SmartAutoConfigService.cs:100`<br>`src/G6ControlCenter/Services/OptimizerConfigService.cs:95`<br>`src/G6ControlCenter/Services/UserPreferencesService.cs:103-104`<br>`src/G6ControlCenter/Security/ConfigValidator.cs:53,68` | Although `StartupProfileService` and logs use `SafeLocalFileGuard`, these 4 services still write/overwrite in user-writable `%LOCALAPPDATA%\G6ControlCenter\` without `FILE_FLAG_OPEN_REPARSE_POINT`, and `ConfigValidator.TryReadSafeJsonText*` uses raw `File.ReadAllText*`. A symlink/junction planted by a same-user process can redirect elevated reads/writes. **Fix:** Route all reads/writes/atomic moves through `SafeLocalFileGuard`. |
| **H2** | **Startup task XML is written in `%TEMP%` before taking a read-share lock** | `src/G6ControlCenter/Services/WindowsStartupRegistration.cs:31-41` | `File.WriteAllText` writes into user-writable `Path.GetTempPath()` without reparse-point protection before reopening with `FileShare.Read`. Content is re-verified after the lock (preventing content swaps), but not a symlink planted before `WriteAllText`. **Fix:** Write via `SafeLocalFileGuard.SafeWriteAllTextAtomic` inside Admin-ACL'd `%ProgramData%\G6ControlCenter\`. |
| **H3** | **Auto-elevated logon task (`HighestAvailable`) has no native env-scrubbing launcher** *(deferred to separate architecture PR)* | `src/G6ControlCenter/Services/WindowsStartupRegistration.cs:71-84` | `<StartupHookSupport>false</StartupHookSupport>` and self-contained packaging (`v3.5.1`) remove the main hook surface, but `hostfxr`/`coreclr` still process other `.NET` environment variables (e.g., `DOTNET_ADDITIONAL_DEPS`, `DOTNET_SHARED_STORE`) before managed code runs. **Fix (architecture choice):** Add a tiny native C/C++ launcher in `Program Files` that clears `DOTNET_*` / `CORECLR_*` / `COMPlus_*` before spawning `G6ControlCenter.exe`, or switch to non-elevated tray startup. *(Not runtime-tested here.)* |

---

## Medium Severity (Bugs, Loopholes & Races)

| # | Issue | Location | Risk & Recommended Fix |
|---|---|---|---|
| **M1** | **`SetPowerModeSubCommand` (`0x37`) has no upper bound in `IsAllowedWriteInput`** | `src/G6ControlCenter/Services/Clv0001SystemControlPacketBuilder.cs:301-302` | Unlike `0x16` (`<= 3`), `0x1F` (`enable <= 1`), and `0x22` (`<= 1`), `0x37` accepts any byte `0x00..0xFF` (`payload[1]` is unchecked). `Clv0001OemPowerModeService.SetModeCore` validates against `SupportedModes` only when `_currentState is not null`. **Fix:** Enforce `payload[1] <= 3` in both `BuildSetPowerModeInput` and `IsAllowedWriteInput`. |
| **M2** | **`SafeLocalFileGuard.HasReparsePoint` fails open + `File.Move` check-then-move race** | `src/G6ControlCenter/Services/SafeLocalFileGuard.cs:121-124`<br>`src/G6ControlCenter/Services/SafeLocalFileGuard.cs:182-188`<br>`src/G6ControlCenter/Services/ControlAuditLog.cs:108` | Catching `IOException` / `UnauthorizedAccessException` returns `false` ("safe") instead of failing closed (`true`). Also `File.Move(..., overwrite: true)` runs after checking attributes in `%LOCALAPPDATA%`. **Fix:** Fail closed on attribute errors (except missing file/directory); keep sensitive state in Admin-ACL'd `%ProgramData%\G6ControlCenter\`. |
| **M3** | **`Emergency Reset` can leave `dgpu-off-state.flag` stale** | `src/G6ControlCenter/ViewModels/MainViewModel.cs:391,402-409,2610-2620` | `ClearAllSavedOverrides()` clears `startup-profile.json`, **not** `dgpu-off-state.flag`. If `SetDgpuEnabledAsync(true)` fails or runs unelevated during Emergency Reset, `RestoreStartupProfileAsync` evaluates `saved.DgpuDisabled \|\| IsDisabledByApp` and will re-disable the dGPU on next boot. Also the cold-boot retry loop matches `"Unsupported"` / `"BIOS"` strings instead of checking `WriteBlockReason`. **Fix:** Reconcile `dgpu-off-state.flag` policy on reset and break retries using channel `WriteBlockReason`. |
| **M4** | **`WriteRecoveryDgpuOn()` trusts callers without checking `dgpu-off-state.flag` inside the channel** | `src/G6ControlCenter/Services/Clv0001ReadOnlyTelemetryProvider.cs:193-194` | Only `Clv0001DgpuPowerControlService` checks `IsDisabledByApp`; any future caller of `IClv0001SystemControlChannel.WriteRecoveryDgpuOn()` bypasses `HardwareModelGate` for `0x22 [0x01]`. **Fix:** Verify `FileDgpuOffStateStore.IsDisabledByApp` directly inside `WriteRecoveryDgpuOn()`. |
| **M5** | **`KeyboardLightingEngine` CTS disposal race & ignored EC write errors** | `src/G6ControlCenter/Services/KeyboardLightingEngine.cs:245,301,518-524,595,671-679` | 1. `CancelQuietly(oldCts)` disposes `cts` without awaiting `_loopTask`; at line 595, `RunLoopAsync` calls `StopEffect()` and disposes its own active `cts`.<br>2. `TrySendFrameColor` ignores `WriteKeyboardInput`'s return value — repeated EC errors or access-denied failures never log or back off. **Fix:** Avoid self-disposing inside `RunLoopAsync`, let `CancellationTokenSource` be disposed after loop exit, and log/back off on failed EC writes. |
| **M6** | **`Clv0001CpuPowerTuningService.RunSerializedWrite` has no queue cap** | `src/G6ControlCenter/Services/Clv0001CpuPowerTuningService.cs:212-220` | The other 4 hardware services (`NvmlGpuTuning`, `OemPowerMode`, `KeyboardLighting`, `BatteryCharge`) cap pending operations at `32`; CPU power tuning still allows unbounded queued tasks in a tight programmatic loop. **Fix:** Apply the same `MaxQueuedOperations = 32` cap. |
| **M7** | **Least-privilege gap: `EnsureDeviceOpen` requests `GenericWrite` even when model is blocked** | `src/G6ControlCenter/Services/Clv0001ReadOnlyTelemetryProvider.cs:366-374` | On unsupported laptops/BIOS (`_writeBlockReason != null`), read-only telemetry still tries `GenericRead \| GenericWrite` first. **Fix:** Open `GenericRead`-only whenever `_writeBlockReason is not null` (except during explicit authorized `WriteRecoveryDgpuOn()`). |

---

## Low Severity / Hygiene

| # | Issue | Location | Notes |
|---|---|---|---|
| **L1** | Dead fan allowlist subcommands *(false positive — retained in v3.5.2)* | `src/G6ControlCenter/Services/Clv0001FanControlPacketBuilder.cs:117-118` | `SetFanCommandId (121)` shares `SystemWmiCommandId (0x79)`. Subcommands `0x18` (Keyboard Sleep Timer) and `0x1E` (Keyboard Boot Effect) are actively emitted by `Clv0001KeyboardPacketBuilder` and explicitly asserted in `tests/G6ControlCenter.Tests/KeyboardAndCpuPowerTests.cs:55,67`. Retained with an explanatory comment. |
| **L2** | `%ProgramData%\G6ControlCenter` pre-creation | `installer/G6ControlCenter.iss` | Pre-create `C:\ProgramData\G6ControlCenter` with Admin-only write ACL during elevated installation to eliminate any first-run pre-creation race. |
| **L3** | `NvmlGpuTuningService` DLL lookup mismatch | `src/G6ControlCenter/Services/NvmlGpuTuningService.cs:596-623` | Uses bare `[DllImport("nvml.dll")]` (safe under `LOAD_LIBRARY_SEARCH_SYSTEM32`), but misses `Program Files\NVIDIA Corporation\NVSMI\nvml.dll` if a driver installs it only there (unlike `NvmlTelemetryService`). |
| **L4** | Elevated `explorer.exe` / browser launches *(deferred to separate architecture PR)* | `src/G6ControlCenter/ViewModels/MainViewModel.cs:2530-2538`<br>`src/G6ControlCenter/ViewModels/HelpCenterViewModel.cs:58,188-192` | Launched from the elevated process (URLs *are* strictly allowlisted to `https://github.com/shadowcode12/G6-Control-Center/...`). Long-term hardening: de-elevate via desktop shell token. |
| **L5** | Slow PID dictionary retention | `src/G6ControlCenter/Services/ForegroundAppMonitor.cs:29` | `_cpuSamples` only removes PIDs when queried for that exact PID (negligible memory in normal sessions). |
| **L6** | Minor PowerShell quoting | `tools/Collect-ClevoEvidence.ps1:465` | Uses `Test-Path` / `Remove-Item` without `-LiteralPath`. |

---

## Verified Clean

- **`HardwareModelGate`** (`src/G6ControlCenter/Security/HardwareModelGate.cs`): Strictly fails closed (`Gigabyte / G6 KF / FD12`, trims whitespace, unreadable registry returns blocked).
- **`NativeSecurityBootstrap`** (`src/G6ControlCenter/Security/NativeSecurityBootstrap.cs`): Calls `SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_SYSTEM32)` in `static App()` before `MainWindow`; `IsAllowedHttpsUrl` blocks non-HTTPS, non-GitHub hosts, `..`, userinfo, non-default ports, and shell metacharacters.
- **Packet builders**: `Clv0001CpuPowerPacketBuilder`, `Clv0001KeyboardPacketBuilder`, and `Clv0001SystemControlPacketBuilder` (`0x16`, `0x1F` with `enable <= 1`, `0x22` with `0/1`, `0x44`) enforce strict bounds, zero-padded tails, and exact `_DSM` headers.
- **`tools/*.ps1`**: Read-only discovery/evidence scripts (no `Invoke-Expression`, no downloads, no `DeviceIoControl` calls).

---

## Status After `v3.5.2` Hardening Pass

- **Implemented in `v3.5.2`:** **H1, H2, M1–M7, L2, L3, L5, and L6** (with targeted unit tests in `tests/G6ControlCenter.Tests/SecurityHardeningV352Tests.cs`).
- **False positive retained:** **L1** (`0x18` and `0x1E` on shared cmd `0x79` are used by Keyboard Sleep Timer / Boot Effect and asserted in `KeyboardAndCpuPowerTests.cs:55,67`).
- **Deferred (separate PR):** **H3** (native env-scrubbing launcher stub vs. non-elevated tray startup) and **L4** (desktop shell token de-elevation).
