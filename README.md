# Goldmate UPS Monitor (UpsWatch)

Lightweight Windows 11 tray app that monitors a USB-connected GoldenMate
(line-interactive LiFePO4) UPS and shuts the PC down safely before the
battery runs out.

Target hardware: any HID UPS Battery, developed and field-tested against
the GoldenMate / iDowell BMS firmware (`VID_075D PID_0300`,
"-BMS- Smart-Battery") on a stock Windows 11 PC. No vendor software, no
runtime install required -- the release is a single self-contained
`UpsWatch.exe`.

## What it does

- Reads UPS telemetry over raw HID (concurrently with the Windows
  battery driver, so the OS battery icon keeps working): input/battery
  state, remaining %, runtime-to-empty, charging, UPS shutdown-imminent.
- Live analog telemetry from the firmware's hidden ASCII frame
  (INPUT 0x06, undocumented - NUT treats it as padding): battery pack
  voltage (0.01 V), UPS output voltage in VAC (inverter output on
  battery, line/bypass on mains), discharge current (0.1 A) with
  estimated load watts, and inverter running state.
- Debounced shutdown policy: on-battery duration, low battery level,
  capacity cliff, UPS's own emergency command, and UPS-link-lost are
  separate triggers with hysteresis; a live countdown (default 60 s)
  warns before shutdown and auto-cancels when AC returns.
- Postpone (step-extend) a postponable countdown from the tray or the
  status window, with a per-outage cap.
- Dead-man shutdown: the final countdown is armed in the Windows
  shutdown timer itself, so an app crash cannot cancel it.
- Modern dark status window: live power/battery cards, capsule gauge,
  colored event log tail, and a full settings page -- layout adapts to
  any display scaling.

## Status window

| Area | Content |
|------|---------|
| POWER  | mains/battery state, trigger reason, live countdown, postpone budget |
| BATTERY| capsule gauge, remaining %, runtime-to-empty, charge state, battery V, output VAC, load A/W, inverter state |
| TILES  | USB link health, raw UPS flags |
| LOG    | live tail of `upswatch.log` with per-event coloring |

Settings (gear icon or tray menu) control trigger thresholds, countdown,
lead times, postpone policy and startup, and apply live.

## Layout

```
src/UpsWatch.Core/   OS-free shutdown-policy state machine + HID report decoder
src/UpsWatch.App/    WinForms tray app: HID poller, arbiter, UI, shutdown executor
tests/               xunit acceptance suite for the engine (runs anywhere)
probe/               M0 hardware recon tool (HID report dumper)
research/            firmware notes, product spec, architecture review
```

The engine is deliberately OS-free (injected clock/executor/state store),
so the whole shutdown policy is covered by 38 unit tests on any platform.

## Build

Requires the .NET 10 SDK. From the repo root:

```
dotnet build -c Release
dotnet test tests/UpsWatch.Core.Tests -c Release
dotnet publish src/UpsWatch.App -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true
```

Linux note for cross-builds: set `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1`.

## Install / use

Grab the latest release zip, extract, run `UpsWatch.exe`. It lives in the
system tray; left-click opens the status window. First run: enable
**Dry run** in settings and unplug the UPS to watch the policy react
before trusting it with a real shutdown.

Settings and state persist under `%APPDATA%\UpsWatch\`.

## Credits

Firmware behavior cross-checked against NUT's `usbhid-ups` driver
(idowell subdriver). Design prior art: NUT + upssched, apcupsd Win32 port.

## DeepProbe - full USB data analysis

`probe/deep/` contains **DeepProbe**, a standalone diagnostic tool that analyzes
everything the UPS outputs over USB. It parses the raw HID report descriptor
field-by-field (bit offsets, sizes, logical/physical ranges, engineering units),
reads every feature report, captures asynchronous input reports, and samples
telemetry over a time window, then prints a per-field analysis:

```
DeepProbe.exe                 # default: 30-second sample window
DeepProbe.exe 60              # 60-second window
DeepProbe.exe 0               # one-shot: descriptors + feature reports only
```

Output files (written next to the exe):

- `deepprobe_<timestamp>.log`   - full human-readable analysis
- `deepprobe_<timestamp>.json`  - field map + raw samples for offline analysis

The analysis table flags each telemetry channel (input/output/bypass voltage,
input/output current, frequency, apparent/active power, battery voltage,
remaining capacity, runtime, load percent, temperature, fault flags) with
min/max/last values and a CHANGES marker for anything that varied during the
window - use it to see what the UPS actually reports versus what the app shows.

Build: `dotnet publish probe/deep -c Release -r win-x64 --self-contained -p:PublishSingleFile=true`
