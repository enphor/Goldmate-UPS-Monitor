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
- LCARS-inspired status window (v0.4.0): near-black field, orange /
  lavender / sky color-coded cards with spines and title rails, pill
  buttons, segmented header strip, Bahnschrift technical type (falls back
  to Segoe UI). Live power/battery cards, event log tail and a full
  settings page -- layout adapts to any display scaling.
- Animated battery bar: 25 segments, level eases to the new value (0.1 %
  resolution from the analog frame), a scanner sweep while charging, a
  breathing leading segment while discharging, red pulse under 20 %.
  The animation timer only runs while the window is visible.
- Output-voltage trend graph: scrolling line of UPS output VAC with a
  nominal band, min/avg/max readout, sky = mains / orange = on battery,
  pulsing newest-sample marker, and 5 min / 30 min / 2 h range chips.
  History (up to 2 h) is kept in memory while the app runs, even while
  the window is hidden.

## Status window

| Area | Content |
|------|---------|
| POWER  | mains/battery state, trigger reason, live countdown, postpone budget |
| BATTERY| animated segmented gauge, remaining %, runtime-to-empty, charge state, battery V, output VAC, load A/W, inverter state |
| TREND  | output-voltage graph, 5 min / 30 min / 2 h |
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
so the whole shutdown policy is covered by 42 unit tests on any platform.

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

## v0.3.0 - live analog telemetry (the hidden INPUT 0x06 frame)

The firmware answers `HidD_GetInputReport` for report ID 0x06 with 33 bytes
that its own HID descriptor declares "constant" padding - NUT's usbhid-ups
driver skips the block entirely. It is in fact a **live analog telemetry
frame**: 32 ASCII decimal digits that update at least once per second,
reverse-engineered from raw captures (DeepProbe v3.x, full unplug/replug
cycles) and cross-verified against FEATURE 0x01 and `Win32_Battery`:

| Digits | Field                  | Resolution / meaning                                |
|--------|------------------------|-----------------------------------------------------|
| 0-3    | battery current x10    | 0.1 A while discharging; `9999` = not discharging   |
| 4-7    | constant `0900`        |                                                     |
| 8-11   | output voltage x10     | 0.1 VAC - inverter output on battery, line/bypass on mains |
| 12-15  | battery percent x10    | 0.1 % - matches the OS battery reading exactly      |
| 16-17  | mode flag              | `00` on-battery / `99` on-mains / `01` transitioning |
| 18-23  | battery voltage x10000 | 0.0001 V - matches the FEATURE 0x01 centivolt reading |
| 24-27  | inverter               | `1000` running / `0000` off                         |
| 28-31  | constant `0000`        |                                                     |

UpsWatch polls the frame every cycle right after the FEATURE 0x01 poll and
shows **BATTERY** (pack volts), **OUTPUT** (VAC, tagged `(inverter)` while
running) and **LOAD** (amps + estimated watts, V x A) on the battery card:

```
BATTERY  21.93 V
OUTPUT   119.6 V AC (inverter)
LOAD     6.8 A ~ 149 W
```

The frame is treated as supplementary: if it ever stops answering, these
fields go n/a without any effect on link health or the shutdown policy.
The decoder (`src/UpsWatch.Core/InputReport06.cs`) has unit tests built
from the real captured frames.

What the UPS still does NOT expose over USB: input line voltage during an
outage, true wattage (estimated as V x A), output frequency, and battery
temperature - those stay on the internal LCD bus.

Note: INPUT 0x02 likewise answers despite the descriptor's claim; its byte 1
is a per-poll sequence counter, not a status bitmask.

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

- `DeepProbe_<timestamp>.txt`          - full human-readable analysis
- `DeepProbe_<timestamp>_raw.csv`      - every polled frame, hex, with timestamps
- `DeepProbe_<timestamp>_fieldmap.json` - parsed descriptor field map + samples

The analysis table flags each telemetry channel (input/output/bypass voltage,
input/output current, frequency, apparent/active power, battery voltage,
remaining capacity, runtime, load percent, temperature, fault flags) with
min/max/last values and a CHANGES marker for anything that varied during the
window - use it to see what the UPS actually reports versus what the app shows.

Build: `dotnet publish probe/deep -c Release -r win-x64 --self-contained -p:PublishSingleFile=true`
