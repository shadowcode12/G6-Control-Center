# CLV0001 Telemetry and Fan-Control Contract (v0.9.0)

This contract records the verified G6 KF telemetry and narrowly scoped fan-control requests. The
read-only telemetry path remains available while fan writes are opt-in, volatile, locked by default,
and restricted to the exact commands below.

## Transport

- Device interface class GUID: `86994c74-ad43-4812-b7e7-0c420b5c5fd7`
- Device path family: `\\?\ACPI#CLV0001#...`
- User-mode IOCTL: `0x00322400` (`METHOD_BUFFERED`)
- `_DSM` UUID: `93f224e4-fbdc-4bbf-add6-db71bdc0afad`
- Revision: `0`; method: `_DSM`
- The read-only allowlist accepts command IDs `12` (live telemetry) and `13` (factory fan table).
- The separate fan-write allowlist accepts command `121` with subcommand `0x01` or `0x0E`, and
  command `14` with a validated custom-curve payload.
- Interface discovery uses `cfgmgr32.dll`; `kernel32.dll` provides `CreateFileW` and
  `DeviceIoControl`. A `SafeFileHandle` owns the device handle. No vendor DLL is loaded.

The 0x420-byte input is zero-initialized. The UUID is at `0x00..0x0F` in
`Guid.ToByteArray()` layout; revision is a little-endian `uint32` at `0x10`; ASCII `_DSM` is at
`0x14..0x17`; function index is a little-endian `int32` at `0x18`; argument size is `0x0104` at
`0x1C`; argument type is `2` (`ACPI_METHOD_ARGUMENT_BUFFER`) at `0x1E`; data length is `0x0100` at
`0x20`; and the 256-byte argument data is at `0x22..0x121`.

The output allocation is 0x40C bytes. The standard `ACPI_EVAL_OUTPUT_BUFFER` argument count is
read at `+0x08`; arguments begin at `+0x0C`. Each argument has a 16-bit type and 16-bit data length.
The parser returns the first type-2 buffer argument containing at least 256 bytes.

## Live telemetry (`cmd = 12`, read-only)

The 256-byte payload uses these verified offsets:

| Metric | Payload offset(s) | Conversion |
| --- | --- | --- |
| CPU fan 1 raw tach | `2..3` | Big-endian `uint16` |
| GPU fan 2 raw tach | `4..5` | Big-endian `uint16` |
| Optional fan 3 raw tach | `6..7` | Big-endian `uint16` |
| CPU fan duty | `16` | `round(raw / 255 * 100)`, clamped to 0–100% |
| CPU EC temperature | `18` | Celsius byte; valid only from 1 through 125 |
| GPU fan duty | `19` | `round(raw / 255 * 100)`, clamped to 0–100% |
| GPU EC temperature | `21` | Celsius byte; valid only from 1 through 125 |
| Optional fan 3 duty | `22` | Raw duty byte |
| Optional fan 4 raw tach | `36..37` | Big-endian `uint16` |
| Optional fan 4 duty | `38` | Raw duty byte |

For each nonzero tachometer, RPM is
`round((60 / (5.56521739130435E-05 * rawTach)) * 2)`. A zero raw tach is reported as zero RPM
without division. Optional fan metadata is displayed only when raw tach or raw duty is nonzero.
Every parsed snapshot carries its UTC sample timestamp.

The CPU temperature source priority is CLV0001 EC temperature, then LibreHardwareMonitor CPU
Package temperature. WMI ACPI thermal-zone values are diagnostics only; `TZ0__0` is a static ACPI
stub and is explicitly excluded from live CPU temperature.

## Factory fan table (`cmd = 13`, read-only)

The request uses the same zeroed `_DSM` input and output extraction as command 12. The factory
payload has `fanCount` at byte `12` and 8-byte point tables at `[16..23]` (CPU) and `[24..31]`
(GPU). For each table, bytes `0/1`, `2/3`, and `4/5` are the `(T0,D0)`, `(T1,D1)`, and `(T2,D2)`
pairs. Each duty byte converts with `round(raw / 255 * 100)`. The final point is fixed at
`100°C / 100%`. The parser rejects tables with fewer than two fans or unsafe anchors.

The supplied G6 KF capture prefix verifies:

| Fan | Factory anchors |
| --- | --- |
| CPU | `(45°C, 28%) → (60°C, 50%) → (80°C, 66%) → (100°C, 100%)` |
| GPU | `(45°C, 28%) → (60°C, 58%) → (80°C, 66%) → (100°C, 100%)` |

The v0.9 regression fixture uses the supplied 32-byte prefix padded to 48 bytes and then to the
256-byte payload size; bytes hidden by the source prompt's ellipsis are not represented as captured
data.

## Fan write allowlist (v0.9.0)

All requests use IOCTL `0x00322400`, the `_DSM` header above, a 0x420-byte input, and a 0x40C-byte
output allocation. Only these volatile operations are supported:

| Function index | Input data | Permitted values |
| --- | --- | --- |
| `121` (`0x79`) | `[0] = mode`, `[1..2] = 0`, `[3] = 0x01` | Mode `0` Automatic, `1` Maximum, or `6` Custom; `[4..255] = 0` |
| `121` (`0x79`) | `[0] = round(255 * percent / 100)`, `[1..2] = 0`, `[3] = 0x0E` | Percent `0..100`; `[4..255] = 0` |
| `14` (`0x0E`) | 256-byte custom curve described below | Two safe CPU/GPU point pairs; Fan 3 and remaining padding are zero |

Automatic sends mode `0`, followed by the current increment. Maximum sends mode `1`. Custom sends
the curve packet and immediately activates mode `6`.

The custom payload layout is:

| InputData offsets | Meaning |
| --- | --- |
| `[0..1]` | Zero |
| `[2..5]` | CPU `(T1, round(D1/100*255), T2, round(D2/100*255))` |
| `[6..9]` | GPU `(T1, round(D1/100*255), T2, round(D2/100*255))` |
| `[10..13]` | Fan 3 points, zero |
| `[14..19]` | CPU `S0`, `S1`, `S2` as big-endian `uint16` |
| `[20..25]` | GPU `S0`, `S1`, `S2` as big-endian `uint16` |
| `[26..255]` | Fan 3 slopes and padding, zero |

Each slope is `round(((Dnext - Dprevious) / (Tnext - Tprevious)) * 2.55 * 16)`. The three segments
are `(T0,D0)→(T1,D1)`, `(T1,D1)→(T2,D2)`, and `(T2,D2)→(100,100)`.

Before building a custom packet, both curves must satisfy:

- `T0 + 5 <= T1 <= T2 - 5` and `T2 <= 90°C`.
- `max(25,D0) <= D1 <= D2 <= 100%` and `D2 >= 40%`.
- The final anchor is exactly `100°C / 100%`; no segment may have a zero temperature span.

If `cmd = 13` does not return a valid table, editor anchors fall back to the verified `45°C / 28%`
start and `100°C / 100%` final point. Every curve still passes the same validation.

## Session safety and recovery

- `OEM_BRIDGE_WRITES_ENABLED` remains `false`; the dedicated fan feature does not enable generic OEM
  writes. No vendor DLLs, `WriteAppSettings`, or persisted NVRAM/AppSettings commands are used.
- Fan control starts locked on every launch. Unlocking changes only session state; startup, polling,
  navigation, and factory-table reads never issue a write.
- The telemetry poller, factory-table read, and fan operations share the provider's single IOCTL lock.
  Fan commands require the read/write `SafeFileHandle`; the read-only fallback handle is never used
  for writes.
- Audit logging writes a `Requested` record before each hardware write. If that audit write fails,
  the IOCTL is not sent. Each result is then recorded as `Applied`, `Reverted`, `AutoReverted`, or
  `Failed`. A failed write attempt still marks the session as overridden so recovery is attempted.
- `Restore Automatic` is available while locked whenever a session write was attempted. It sends
  mode `0` and increment `0`. Auto-revert on exit defaults to enabled and performs the same two
  commands; a failed shutdown revert is surfaced and prevents normal window close.
- Disabling auto-revert is an explicit user choice and can leave a volatile override active after
  exit. No fan setting is persisted by this app.
- Generic WMI, EC, ACPI, and other OEM writes remain blocked. No `WriteAppSettings` or NVRAM path is
  implemented.

## Failure behavior

- The read-only packet builder accepts only commands `12` and `13`; other IDs are rejected before
  input-buffer construction. The write path uses a separate typed builder and only admits the three
  fan operations above.
- Device opening requests read/write access first and falls back to read access for telemetry. The
  provider refuses fan writes unless its current handle has write access. All IOCTLs use an
  overlapped 1.5-second timeout.
- Access denied is reported as `Access Denied (Elevate)`. Missing devices, malformed packets, and
  I/O failures report an unavailable provider state without blocking the UI thread.
- Provider initialization and status transitions are logged once per state change, not once per
  sample.
