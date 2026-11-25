# UpsWatch — Windows 11 USB UPS Monitor & Auto-Shutdown: PLAN v2

Consolidates: probe field data (v1–v6), NUT/firmware memo (`research/firmware-nut-memo.md`),
architecture review (`research/architecture-review.md`, 57 sources), product spec
(`research/product-spec.md`). Supersedes PLAN v1.

## 1. The hardware (settled)

`VID_075D PID_0300` "-BMS- Smart-Battery" = **GoldenMate/iDowell BMS firmware**, driven by
NUT's `usbhid-ups` **idowell-hid** subdriver. Our caps (FeatureReportByteLength 20,
InputReportByteLength 33) match the **270-byte-descriptor variant** exactly.

- **All live telemetry lives in FEATURE report `0x01` (20 bytes)**: battery %, remaining
  capacity, runtime-to-empty (u32 s), ConfigVoltage, Voltage, PresentStatus bits
  (ACPresent, Charging, Discharging, BelowRemainingCapacity, + 2 mislabeled Good/
  ShutdownImminent bits NUT remaps), DesignCapacity, FullChargeCapacity.
- Input `0x02` (7 B) = change-event report (RemainingCapacity + RunTimeToEmpty, ~1 Hz
  while discharging, near-silent on mains). Input `0x06` (33 B) = **constant block, no data**.
- Feature `0x09`/`0x0A` = DelayBeforeShutdown / DelayBeforeStartup (read once; never write).
- **Why our earlier GET_FEATURE failed**: byte 0 must be a *nonzero report ID*; ID 0 is
  invalid for this device. Not a firmware bug.
- **Not available on USB** (do not show): load %, input/output line voltage, frequency,
  temperature. WinPower-family features this hardware doesn't have.
- Known firmware quirks to design around: RuntimeToEmpty reads 0/placeholder on mains;
  Voltage field unreliable (2.21 V scale ≠ pack); chemistry string lies ("Lion");
  one owner reports AC/battery flapping + charge stuck at 99% (debounce 2 reads);
  Windows' battery driver rewrites the low-capacity limit → `BelowRemainingCapacityLimit`
  is not usable as a low-battery signal while battery.sys is attached.

## 2. Architecture (per architecture review verdicts)

**.NET 10 WinForms tray app** (self-contained single-file, cross-built on Linux with
`EnableWindowsTargeting`; .NET 8 hit EOL 2026-11-10). Publish **without compression**
(autostart cold start); use `Environment.ProcessPath` (Assembly.Location is "" in
single-file). Core logic in a platform-neutral lib: injected clock, `IPowerSource`,
`IShutdownExecutor` → unit-testable on Linux; ship `--dry-run` + `--simulate`.

**Data plane (3 sources, one arbiter):**
1. **OS ground truth (authoritative for shutdown decisions):**
   `RegisterPowerSettingNotification` for `GUID_ACDC_POWER_SOURCE` +
   `GUID_BATTERY_PERCENTAGE_REMAINING` on a **hidden top-level window**
   (message-only windows never receive broadcasts!). Treat **anything ≠ PoAc as
   on-battery** (PoHot=2 is the UPS case). Safety re-read of `GetSystemPowerStatus`
   every 2–5 s; sentinels (255/−1/flag 128) modeled as null, never 0.
2. **Raw HID (display + explicit AC bit):** shared-mode open (`GENERIC_READ`,
   `FILE_SHARE_READ|WRITE` — never share 0; battery.sys keeps its collection —
   0x84/0x04 is documented Shared). Two handles: one overlapped `ReadFile` loop for
   Input `0x02` events; feature snapshots via overlapped `DeviceIoControl
   (IOCTL_HID_GET_FEATURE)` on report ID `0x01` with own timeout + `CancelIoEx`.
   Poll every 2 s (NUT default cadence, no crash reports at that rate); circuit
   breaker disables polling after ~3 consecutive failures for the session. Never
   `HidD_SetFeature`/`WriteFile` (writing DelayBeforeShutdown=0 powers off the UPS).
   Field decode: from `HidP_GetValueCaps` where possible; hardcode the memo's
   270-byte layout as fallback map. `HIDP_STATUS_SUCCESS = 0x00110000`.
3. **WMI:** startup-only static info on a worker thread; dropped from live path.

**Device presence:** `CM_Register_Notification` for arrival/removal. Cable loss while
on battery ≠ "AC present": **comms-lost is its own state** and escalates (spec: 60 s
comms-lost on battery → final countdown). No "stale telemetry" alarms — this device
reports on change only; show per-field age instead, five field states (Unsupported /
Awaiting / Known / Invalid / Link-lost); never render missing as 0.

**Shutdown engine:**
- Monotonic time only (`Environment.TickCount64`); recompute `remaining = deadline − now`;
  re-evaluate on `PBT_APMRESUMEAUTOMATIC`; `SetThreadExecutionState(ES_SYSTEM_REQUIRED)`
  during final countdown.
- `InitiateShutdownW` with `SHUTDOWN_POWEROFF | SHUTDOWN_FORCE_SELF | SHUTDOWN_FORCE_OTHERS`
  (locked screen / other users / games won't hang it); reason
  `SHTDN_REASON_MAJOR_POWER | SHTDN_REASON_MINOR_ENVIRONMENT`.
- **Dead-man:** final countdown arms the *OS* timer (`dwTimeout` = remaining s); AC return
  or cancel calls `AbortSystemShutdownW`. App crash can't cancel the shutdown.
- Privilege pre-flight at startup: `AdjustTokenPrivileges` lies unless
  `GetLastError()==ERROR_NOT_ALL_ASSIGNED`; show "can't shut down" badge if denied.
- Answer `WM_QUERYENDSESSION` true; cancel FormClosing only for `CloseReason.UserClosing`.

**Trigger policy (per product spec):**
- Primary: shutdown after `shutdown_delay_min` (default 5, range 1–240) on battery,
  10 s debounce of the initial transfer.
- Secondary: `low_battery_pct` (default 40 — LiFePO4 cliff; range 11–90) → 30 s
  unpostponable countdown. **Cliff detector**: −15 pts in 60 s = hard floor.
- Hard floor (immediate, overrides all but dry-run): ≤5 %, HID `ShutdownImminent`,
  OS critical flag, or the cliff.
- AC return: cancel countdown + abort armed OS shutdown; timer keeps elapsed credit
  for 120 s of stable AC (mains flap can't silently re-drain).
- De-flap: require 2 consecutive matching reports from the HID side.
- Gaming: never modal; **audio is primary channel** (topmost window + sound; toasts
  can be DND-suppressed); postpone +5 min, max 2×, time trigger only.

**UI:** tray icon (state color) + on-demand dashboard + auto countdown window
(topmost, large, with sound; phases per spec: silent 10 s → toast/banner → lead 90 s
big countdown + audible; last 10 s beeps every second; locked screen: audio continues,
schedule holds). Autostart via **HKCU Run** (Task Scheduler defaults block on-battery
start). Single instance: `Global\` mutex. Config JSON in %APPDATA%; log with rotation
(90 d / 200 MB cap). Update via `File.Replace` pattern.

## 3. Milestones

- **M0 — probe v6 on UBERTRON11** (packaged, awaiting user): confirm caps enumeration
  survives (heartbeat trace), confirm `HidD_GetFeature(0x01)` returns live data on
  Windows beside battery.sys, capture Input 0x02 shape + AC-loss transition.
  *Blocking unknown until run.*
- **M1 — engine core**: neutral lib (arbiter, triggers, countdown state machine,
  feature-0x01 decoder) + xunit scenario tests runnable on Linux (fake clock/power).
  12 acceptance scenarios from product spec §6.
- **M2 — tray UI + live HID**: WinForms tray, dashboard, countdown window, real HID
  source with circuit breaker + device notifications.
- **M3 — polish/packaging**: autostart, privilege badge, dry-run/replay mode, outage
  log, installer zip, versioned release.

## 4. Open risks (tracked)

1. GET_FEATURE 0x01 under Windows beside battery.sys — strong Linux evidence, Windows
   evidence indirect → M0 settles it.
2. Control-endpoint polling wedging this firmware — mitigated (2 s cadence, circuit
   breaker, read-only); if it wedges, fall back to Input 0x02 interrupt stream +
   OS APIs only.
3. Per-handle input ring independence (our reads stealing battery.sys reports) —
   unverified; UpsTray reports coexistence works.
4. v5's silent death location — v6 heartbeats name it.
5. Unsigned exe → SmartScreen prompt on first run (informational).
