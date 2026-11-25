# UpsWatch — Product Spec (v1)

Single Win11 gaming PC · one USB HID UPS (line-interactive, LiFePO4, ~22.1 V nominal) · tray app that shows UPS telemetry and powers the PC off after a definable time on battery.

## 0. Design stance (read first)

1. **Time-on-battery is the primary trigger.** The device cannot give a trustworthy "runtime remaining": it reports only on state change, GET_FEATURE is unreliable, and runtime is probably absent. The user-defined timer is the only thing we can honestly promise.
2. **LiFePO4 makes percent a late, cliff-edge signal.** The BMS holds ~100% through most of the discharge, then drops fast. Percent is a **backstop**, never the plan. The thresholds are set high and a slope detector is added (see §1.4).
3. **OS state is authoritative for "on battery"; HID enriches it.** `WM_POWERBROADCAST` and `GetSystemPowerStatus` are event-driven and always work. HID values are decoration plus extra safety signals (`ShutdownImminent`, percent).
4. **Never block the user, never ask permission to protect the hardware.** No modal ack. Warnings are loud but non-focus-stealing. The only user powers are Postpone (time trigger only) and Cancel when AC is back.
5. **Honest UI.** An unknown value is shown as unknown, never as 0.

Scope limits v1: runs in the user session (autostart at logon). It does not protect a logged-out or at-logon-screen PC. A Windows service mode is a post-v1 item. No remote or network shutdown, no multi-UPS support.

---

## 1. Trigger policy

### 1.1 Inputs and derived state

| Signal | Source | Use |
|---|---|---|
| `OnBattery` (tri-state: Yes/No/Unknown) | OS: `ACLineStatus` via `WM_POWERBROADCAST` + 1 s `GetSystemPowerStatus`. HID: `0x85/0xD0 ACPresent` (inverted) if declared; `0x85/0x45 Discharging` as corroboration. | **Timer origin.** |
| `Percent` (nullable) | HID `0x85/0x66 RemainingCapacity` (if capacity-mode %), else `Win32_Battery.EstimatedChargeRemaining` / `BatteryLifePercent` | Percent trigger, hard floor, slope detector |
| `ShutdownImminent` (nullable bool) | HID `0x84/0x69` | Hard floor |
| `BelowRemainingCapacityLimit` (nullable bool) | HID `0x85/0x42` | Treated as an extra percent-trigger signal |
| `CommsLost` | HID `0x84/0x73` set, or HID handle gone | §1.5 |

**On-battery rule:** `OnBattery = OS says offline OR HID says !ACPresent`. This is the fail-safe direction. A false positive costs a cancelable warning. A false negative can cost an unclean power-off.
**AC-present rule:** every available source must say AC. Sources that are Unknown are ignored.

### 1.2 Primary trigger — time on battery

- **`shutdown_delay_min`, default 5, range 1–240.**
- Origin = the moment of the first `OnBattery=Yes` event (timestamp of the event, not of debounce expiry).
- Shutdown is **initiated** at `origin + N`. Windows needs a further 15–60 s to power off. The UI says "Shutdown starts in…".

**Why 5 min:** the battery capacity and the PC's load are unknown (a gaming rig draws 300–600 W under load). A short delay is the only value that can't hurt, and the user can raise it after seeing a real outage log. The M3 outage report ("on battery 7:12, % went 100→100→61→0") gives the data to tune it.

**Debounce / blip filter:**
- `ac_loss_debounce_s` = 10. The timer runs from t=0, but nothing is shown or sounded until 10 s have passed on battery.
- If AC returns before 10 s, log "transfer blip" and show nothing. This covers brownouts and UPS self-tests.

**Timeline (N=5 min, lead=90 s):**
```
t=0:00  AC lost, timer starts, tray icon -> amber (silent)
t=0:10  first notice: balloon/toast + chime + non-focus banner
t=1:00… soft reminder every 60 s (banner text refresh + soft chime; mutable by "Got it")
t=3:30  ESCALATE (N - lead): countdown window, TTS+alarm
t=4:50  last-10 s: beep each second (not mutable)
t=5:00  InitiateSystemShutdownEx (OS timeout 10 s, force) -> power off ~t=5:30–6:00
```

### 1.3 Postpone (time trigger only)

- A "Postpone +5 min" button is on the banner and the countdown window. `postpone_step_min` = 5, `postpone_max_count` = 2 per outage. After that the button disappears.
- Postpone moves only the time trigger. The percent trigger, hard floor and slope detector stay armed.
- Postpone is not offered once the percent fast path or hard floor has fired.
- Rationale: it lets a player finish a match or reach a save point without letting them defeat the protection.

### 1.4 Secondary trigger — battery level

- **`low_battery_pct`, default 40, range 11–90.** Enabled by default (`low_battery_enabled`).
- Fires when `Percent ≤ threshold` for **2 consecutive samples or 5 s** (whichever is longer), while `OnBattery=Yes`. Needs a valid percent (0–100; sentinel values ignored).
- Action = **fast path**: a 30 s countdown window (fixed, independent of `notify_lead_s`), no Postpone, then shutdown.

**Why 40 and not 20 on LiFePO4:**
- Percent is flat then falls off a cliff. By the time a "20%" reading arrives the BMS may already be seconds from cutoff, and the report arrives only on change.
- Shutdown plus a forced app close takes about 30–60 s, so the threshold has to leave margin for the cliff.
- The cost of a too-high threshold is small. The time trigger will usually fire first in a normal outage, and the percent trigger is dormant while the UPS stays at 100%.

**Cliff detector (hard-coded, not a user setting):** on battery, if `Percent` drops **≥ 15 points within ≤ 60 s** (any start value), treat it as a hard-floor event (§1.6). The BMS may never report 5%, so this is the real safety net for LiFePO4.

**Percent semantics:** percent is **never** used to cancel or extend the timer. A UPS sitting at "100%" says nothing about remaining time.

### 1.5 Stale, absent or inconsistent telemetry

The device reports **only on change**, so "no new report for X minutes" does **not** mean stale. On LiFePO4 at 100% it is expected. We therefore track **age** but do not treat age as invalidity.

| Situation | Behavior |
|---|---|
| HID values old, OS state fine | Normal. UI shows "last changed 4 min ago" (see §3). Time trigger works. Percent trigger uses the last value. |
| No percent available at all (descriptor lacks it, or value invalid) | Percent trigger and slope detector are **disabled**. The UI says "Level trigger inactive: UPS reports no battery %". Time trigger plus OS critical-battery flag remain. |
| HID device disappears (`CommsLost` set or handle gone) while **on AC** | Log + persistent tray warning "UPS link lost". No shutdown. Retry open with backoff (1, 2, 5, 10, 30 s, then every 30 s) and on `WM_DEVICECHANGE`/resume. |
| HID device disappears or `CommsLost` while **on battery** | Time trigger continues unchanged. If the link is still missing after `comms_lost_grace_s` (default 60), jump to the **fast-path 30 s countdown** (an unobservable UPS on battery is the worst case). If the link returns in time, resume normal policy. |
| OS says AC but HID says on battery (or vice versa) | OR rule. Log the disagreement once. |
| `OnBattery=Unknown` from all sources (no battery device at all) | State "No UPS detected". No automatic actions. Persistent red tray badge. |
| App started or resumed from sleep while already on battery | Origin = now. The percent trigger and hard floor apply immediately. |
| App crashes or restarts mid-outage | The engine persists `battery_since` to `state.json` every 10 s. On restart, if the outage's last heartbeat is < 60 s old, the original origin is kept. |
| Engine thread stalled > 2 min | Watchdog marks the tray "monitor stalled". |

### 1.6 Hard floor — overrides all settings

Fires **immediately** (no lead, no postpone, no ack; the only setting it obeys is `dry_run`), when `OnBattery=Yes` and any of:
- `Percent ≤ hard_floor_pct` (**default 5, range 5–20**, can be raised, never lowered below 5),
- HID `ShutdownImminent` set,
- Cliff detector fired (§1.4),
- OS `BatteryFlag` Critical.

Action: `InitiateSystemShutdownEx` with a 10 s OS timeout, force-close apps, plus an alarm and TTS "Battery critical. Shutting down now." A single sample is enough. There is no debounce, but the value must be valid (an unavailable value is not 0%).
The only abort path is AC returning within the 10 s OS window, and only if the hard floor was not `ShutdownImminent`. This abort is allowed because the UPS is not about to cut power if AC is back.
`dry_run=true` still suppresses the actual OS call (see §4); the log shows `WOULD SHUTDOWN (hard floor)`.

### 1.7 AC returns

| When AC returns… | Behavior |
|---|---|
| During quiet period (< 10 s) | Silent, log blip. |
| During countdown or warning, any trigger except hard floor | **Cancel shutdown** (`AbortSystemShutdown` if the OS call was already made). Show "Power restored — shutdown canceled". Play the restore chime. |
| During hard floor | Aborts only if still inside the 10 s OS window and not `ShutdownImminent`. After that, it cannot be cancelled. |
| Timer reset | **The timer is not reset immediately.** It keeps its elapsed time for `ac_restore_reset_s` (default 120, range 10–900). If AC is lost again within that window, the timer **resumes** from its elapsed value. After a full stable window, it resets to zero. This prevents flapping mains from silently draining the battery while resetting a naive timer each time. |
| Percent after AC returns | If the UPS reported a level below threshold, the percent trigger stays armed. The UPS is not full yet, and a second loss will trip it immediately. |

### 1.8 User presence and gaming

- **No blocking or modal acknowledgement, ever.** Modal windows steal focus and can crash or minimize a fullscreen game, which is worse than the warning.
- **Not exclusive-fullscreen safe:** topmost windows and toasts are not visible over an exclusive-fullscreen D3D game (and toasts are suppressed by Focus Assist/Game Mode). Therefore the **audio channel is primary**, and the visual channel is a supplement. Detect the state with `SHQueryUserNotificationState` (`QUNS_RUNNING_D3D_FULL_SCREEN`/`BUSY`/`PRESENTATION_MODE`) and, in those states, additionally flash the taskbar button and double the reminder cadence.
- "Got it" on the banner = mutes soft reminders only. It does not stop the timer or the lead-phase alarm.
- **Locked or disconnected session** (`WTS_SESSION_LOCK`, `WTS_REMOTE_DISCONNECT`): the user is away, so skip visual warnings, keep audio, and **do not extend** anything. Shutdown proceeds on schedule. On unlock during an active countdown, the window reappears immediately.
- There is no "shorten when idle" in v1 (post-v1 idea).
- Shutdown uses `force_close_apps=true` by default. A game with an "unsaved changes" or "exit?" prompt would otherwise **hang the shutdown** and drain the UPS to cutoff, which defeats the product. It is a visible setting with a warning when turned off.

---

## 2. Notification UX

### 2.1 Channels by phase

| Phase | Visual | Audio |
|---|---|---|
| Quiet (0–10 s) | Tray icon turns amber only | none |
| **Notice** (10 s → lead) | Toast/balloon once ("Power lost. PC shuts down in N min.", buttons: Postpone / Details), plus a small **non-activating topmost banner** (bottom-right, ~320×90, shows countdown, Postpone, Got it) | One chime at t=10 s, then a soft chime every 60 s (every 30 s in fullscreen-game state) |
| **Lead phase** (`notify_lead_s` before shutdown) | Banner grows into a **countdown window** (large digits, red, topmost, `WS_EX_NOACTIVATE`, buttons Postpone (if allowed) / Shutdown now). It does not steal focus. Tray icon pulses red. Taskbar flash. | Alarm tone + **TTS** (built-in speech synth) at lead, 60 s, 30 s, 10 s: "Power failure. Shutting down in N seconds." Beep every second in the last 10 s |
| Fast path (percent/comms) | Countdown window immediately, 30 s, no Postpone | Alarm + TTS "Battery low. Shutting down in 30 seconds." |
| Hard floor | Countdown window "Shutting down now" | Alarm + TTS "Battery critical." |
| AC restored | Toast + banner "Power restored. Shutdown canceled." (auto-closes in 10 s) | Single rising chime |

### 2.2 Decisions

- **Tray balloon only:** rejected. It is invisible in games, disappears in seconds, and is suppressed by Focus Assist.
- **Persistent window only:** rejected for the notice phase. It would be intrusive for a 1-minute blip, so the banner is small and non-activating.
- **Always-on-top (`HWND_TOPMOST` + `SWP_NOACTIVATE`)** is used only for the banner and countdown window, never for the main window.
- **Sound** plays through the default audio device (headset included), and uses its own volume floor (`alarm_volume_pct`, default 70, range 20–100, applied to the app's audio session, never the system master). Respects Windows "Do not disturb" for **toasts only**. The alarm during the lead phase and later plays regardless.
- **Screen locked:** audio and TTS continue, the countdown continues, shutdown proceeds. The windows reappear on unlock.
- **Re-notify cadence:** 60 s soft chime in Notice phase (30 s if fullscreen game; mutable via "Got it"), the fixed lead-phase marks above (not mutable), and the last-10 s beeps (not mutable). One toast per transition (power lost, escalation, restored), never a repeating toast.
- **Postpone interaction:** pressing it re-enters the Notice phase, restarts reminder cadence, and shows "Postponed 1/2".
- **TTS fallback:** if TTS init fails or `sound_enabled=false`, the visuals alone are used (and logged).

---

## 3. Telemetry dashboard

### 3.1 Field list (usage page `0x84` unless noted; **verify IDs against the M0 probe dump**, `0x85` IDs ≥ 0x80 vary by vendor)

| Field | Usage | Unit / scaling | Notes |
|---|---|---|---|
| Input voltage | `0x84/0x30 Voltage` in collection `Input (0x1A)` | V, apply `UnitExponent`/Physical min-max | |
| Output voltage | `0x30` in `Output (0x1C)` | V | |
| Battery voltage | `0x30` in `Battery (0x12)` / `BatterySystem (0x10)` | V (expect ~20–29 V on a ~22 V pack) | Useful for LiFePO4 where percent is flat. Plot it. |
| Output frequency / Input freq | `0x32 Frequency` in Output/Input | Hz | |
| Load % | `0x35 PercentLoad` | % | Also `0x34 ActivePower` / `0x33 ApparentPower` (W/VA) if present |
| Temperature | `0x36 Temperature` | °C (Kelvin if unit says so, convert) | |
| Battery % | `0x85/0x66 RemainingCapacity` (or `0x85/0x64`) | % | |
| **Runtime estimate** | `0x85/0x68 RunTimeToEmpty`, `0x85/0x69 AverageTimeToEmpty` | seconds | **Probably absent.** See §3.2 |
| Config / nominal voltage, frequency, VA | `0x40 ConfigVoltage`, `0x42 ConfigFrequency`, `0x43 ConfigApparentPower` | | Shown once in a "Device" card (static) |
| Identity | `0xFD/0xFE/0xFF` strings, VID/PID | | Device card |
| **Status flags** (`0x02 PresentStatus` children) | `0x6E Boost`, `0x6F Buck`, `0x65 Overload`, `0x73 CommunicationLost`, `0x69 ShutdownImminent`, `0x68 ShutdownRequested`, `0x62 InternalFailure`, `0x63 VoltageOutOfRange`, `0x64 FrequencyOutOfRange`, `0x67 OverTemperature`, `0x61 Good`, `0x72 AwaitingPower`; `0x85/0xD0 ACPresent`, `0x85/0x44 Charging`, `0x85/0x45 Discharging`, `0x85/0x46 FullyCharged`, `0x85/0x4B NeedReplacement` | bool | Chips |
| Time on battery | app-computed | mm:ss | Always available (needs only OS state) |
| **Shutdown in** | app-computed | mm:ss | Always shown on battery. This is the product's real "runtime". |

### 3.2 Rendering unavailable fields honestly

Every field has a **per-field state**, rendered distinctly. Never show `0`, `—` without a reason, or a flat zero chart.

| State | Meaning | Render |
|---|---|---|
| **Unsupported** | Usage not in this device's report descriptor | Card is **hidden** from the main grid and listed under "Not reported by this UPS" (collapsed). For runtime, it is stated explicitly instead: *"Runtime estimate: not provided by this UPS. Shutdown is based on time on battery."* |
| **Awaiting** | Declared, but no report received since the app started (the device reports only on change) | Gray "Waiting for first report" + a "Read now" action (one GET_FEATURE attempt; may fail, and we say so) |
| **Fresh/Known** | Value received | Value + unit + subdued **"changed 4 min ago"**. Not dimmed on age alone, since unchanged is normal |
| **Invalid** | Sentinel (`0xFFFF`, `-1`, `0xFFFFFFFF`, Win32 `71582788`), out of Logical Min/Max, or implausible (e.g. battery V outside 0–40) | `n/a` + tooltip with the raw value; excluded from charts and triggers |
| **Link lost** | HID handle gone / `CommsLost` | Everything turns gray with a banner "UPS link lost at 14:02 — last values shown for reference". Values keep the last number but in gray with an age |

Other rules:
- **Flags:** a `false` flag and a never-declared flag are different. Chips are drawn only for declared flags. Lit chips are colored (BOOST/BUCK blue, OVERLOAD/COMMS LOST/INTERNAL FAILURE red). Undeclared flags are **not** drawn as green "OK". The header reads "Status: 9 of 14 flags reported".
- **Charts:** step-plot (not line-interpolated), because data arrive on change. Gaps appear for link loss. No smoothing. Battery V and percent share a time axis.
- **Source badge:** each card has a tiny `HID` / `OS` badge. If HID and OS disagree on percent by > 5 points, show both.
- **Header tile** (always): AC/Battery state, on-battery elapsed, "Shutdown in" countdown (or "Armed — N min after power loss" when on AC), trigger status (Time ✓, Level ✓/inactive, Hard floor ✓), and a **DRY-RUN** badge when applicable.

---

## 4. Settings

Storage: `%APPDATA%\UpsWatch\settings.json`. Invalid values are clamped to the range on load, and a warning is logged.

| Name | Default | Range / values | Notes |
|---|---|---|---|
| `shutdown_delay_min` | **5** | 1–240 (int) | §1.2 |
| `time_trigger_enabled` | true | bool | Disabling shows a warning and requires the level trigger to be on |
| `low_battery_enabled` | true | bool | |
| `low_battery_pct` | **40** | 11–90 (int); must be ≥ `hard_floor_pct`+5 | §1.4 |
| `hard_floor_pct` | **5** | 5–20 (cannot go below 5) | Not disable-able |
| `notify_lead_s` | **90** | 15–900; clamped to ≤ `shutdown_delay_min`×60 − 15 | Escalation lead |
| `ac_loss_debounce_s` | 10 | 2–60 | Quiet period |
| `ac_restore_reset_s` | 120 | 10–900 | §1.7 |
| `comms_lost_grace_s` | 60 | 15–600 | §1.5 |
| `postpone_step_min` | 5 | 1–30 | |
| `postpone_max_count` | 2 | 0–5 (0 = off) | |
| `force_close_apps` | **true** | bool | Warn on disable |
| `shutdown_action` | `shutdown` | `shutdown` \| `hibernate` | Hibernate falls back to shutdown if hibernation is off |
| `pre_shutdown_command` | empty | path + args; timeout fixed 20 s | Optional hook (e.g. save-state script). Never runs on hard floor |
| `sound_enabled` | true | bool | |
| `tts_enabled` | true | bool | |
| `alarm_volume_pct` | 70 | 20–100 | App audio session only |
| `log_retention_days` | **90** | 7–3650 | Plus a hard cap `log_max_mb` = 200 (range 10–2000) |
| `autostart` | **true** (first-run checkbox, on) | bool | Task Scheduler logon task, standard rights, no UAC prompt each launch |
| `start_minimized` | true | bool | Tray only |
| `hid_feature_poll_s` | 10 | 2–60 | Opportunistic only, since GET_FEATURE is unreliable |
| `dry_run` | **false** | bool | §below |

**Dry-run mode:** the engine runs every timer, window and sound exactly as normal and writes `WOULD SHUTDOWN (<trigger>)` to the log, but never calls the shutdown API. Visible permanently: orange "DRY-RUN — no shutdown will occur" in the tray tooltip, a badge in the header, and a line in every notification. It does **not** auto-expire, but the app asks on each start while on ("Dry-run is on. Keep it?"). Default is false because a protection tool that silently doesn't protect is worse than one that is armed. The first-run wizard offers a "Simulate outage (30 s)" button, which implies dry-run for that test only.

**Cross-validation:** `low_battery_pct > hard_floor_pct + 5`, `notify_lead_s ≤ shutdown_delay_min·60 − 15`, and at least one of the two triggers is enabled.

---

## 5. Milestones

### M1 — Shutdown engine core (headless, no UI)

Deliverable: `UpsWatch.Core` class library plus a console harness. 100% unit-testable with an injected clock (`IClock`), `IPowerSource` (fake feed of `PowerSnapshot{ts, OnBattery?, Percent?, ShutdownImminent?, CommsLost?}`), `IShutdownExecutor` (`Initiate(reason, timeoutS, force)`, `Abort()`), `IStateStore`, `ISettings`.
- State machine: `OnAC → Debounce → Notice → Lead → FastPath → Committed(Shutdown)`, plus `ACHold` (the 120 s reset window).
- All §1 rules: time trigger, percent trigger, cliff detector, hard floor, postpone, comms-lost, AC-return cancel, resume-in-window, state persistence.
- Tier-1 source: `GetSystemPowerStatus` + WMI `Win32_Battery` + `WM_POWERBROADCAST` (via a hidden message-only window).
- Real `InitiateSystemShutdownEx`/`AbortSystemShutdown` executor, plus a `DryRunExecutor`.
- Settings load/validate/clamp.
- Emits an event stream (state changes, trigger fired, countdown tick) consumed later by the UI and logger.

**Acceptance (all automated):** a scenario test table, each run in simulated time:
1. Loss → shutdown at exactly N (and not before).
2. Blip < 10 s → no events.
3. AC returns in Notice, Lead and the OS window → cancel/abort.
4. AC lost, back for 60 s, lost again → timer **resumes**.
5. AC back > 120 s → timer reset.
6. Percent 100 → 38 → trigger fast path; percent invalid → trigger inactive.
7. 100 → 80 → 60 → 40 within 60 s → cliff = hard floor.
8. `ShutdownImminent` → immediate.
9. Comms lost on battery 60 s → fast path.
10. Postpone ×2 then button unavailable; postpone doesn't affect the percent trigger.
11. Restart mid-outage keeps the origin.
12. `dry_run` never calls the executor.

### M2 — Tray UI + telemetry

- NotifyIcon with state icons (green AC / amber battery / red pulse / gray no-link / DRY-RUN overlay).
- Banner and countdown windows (non-activating topmost), sound and TTS, fullscreen-state detection, session lock handling.
- Tier-2 HID collector: enumerate `0x84`/`0x85`, parse report descriptors with `HidP_*`, event-driven input-report reading, opportunistic `GET_FEATURE`, per-field state model (§3.2).
- Main window: header tile, field cards, flag chips, step charts (last 1 h / 24 h), "Not reported" section, settings page with validation.
- Pins `0x85` usage IDs from the M0 probe output of the real UPS.

**Acceptance:** with the real UPS (pull the plug), the banner appears at 10 s and the countdown at N−lead, with a dry-run shutdown at N. Unsupported and awaiting fields are visibly distinct. Replaying a recorded HID capture file reproduces the same dashboard offline.

### M3 — Polish

- Autostart (Task Scheduler logon task), first-run wizard (autostart checkbox, delay, "Simulate outage" test).
- Persistent logs: SQLite event log + CSV history, retention/cap enforcement, outage report (duration, percent and battery-V curve, trigger that fired) and CSV export.
- **Test mode:** "Simulate outage" (virtual power source, 30 s accelerated, dry-run) and "Replay HID capture".
- Hibernate option, pre-shutdown command hook, stall watchdog badge.
- Packaging: self-contained single-file `win-x64` exe, SHA-256, zip.

**Acceptance:** reboot → app auto-starts minimized; a real pull-the-plug test produces a log entry and outage report; retention prunes old rows; installing and uninstalling leaves no scheduled task behind.

---

## 6. Open items to confirm with the user (non-blocking; defaults above stand)

1. Typical PC load and the UPS's rated capacity. This lets us suggest N after the first real outage.
2. Whether the user prefers **hibernate** to preserve a gaming session (the default stays shutdown, as requested).
3. Whether the UPS actually exposes percent and runtime (M0 probe output will answer this and prune §3).
