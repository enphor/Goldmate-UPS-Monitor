# Architecture review — UPS monitor + auto-shutdown tray app (Windows 11 x64)

*Reviewed 2026-11-23 for target PC UBERTRON11 (gaming rig, HID UPS on usage page 0x84, in-box battery driver stack attached).*

**How to read this**

- `[n]` — backed by a fetched source (list at the end; a verbatim evidence quote per source is stored in `architecture-review.ledger.json` beside this file).
- `[unverified]` — a factual claim about Windows/.NET behaviour from reviewer experience that I could not back with a fetched page; treat as a hypothesis.
- Unmarked sentences are the reviewer's recommendations or reasoning, or facts about this project's workspace.
- **TEST** — must be confirmed on the target PC before relying on it.
- Limits: web search was unavailable in this session, so sources were fetched from known URLs (mostly learn.microsoft.com, read through the `r.jina.ai` proxy); nothing here was executed on Windows.

## 0. Bottom line

The outline is sound (shared HID access, OS power APIs as ground truth, unelevated shutdown), but seven points fail or mislead as written:

1. **Message-only window + `WM_POWERBROADCAST` does not work.** Message-only windows do not receive broadcast messages, and `PBT_APMPOWERSTATUSCHANGE` is a broadcast.[17][12]
2. **.NET 8 is not an option any more.** Its support ended November 10, 2026; .NET 10 is the LTS, supported to November 14, 2028.[39]
3. **Periodic `HidD_GetInputReport` polling is the riskiest data-plane choice.** Microsoft says to use it only for current state and warns that some devices become unresponsive when it is used.[4][7] This UPS has already shown one GET_FEATURE timeout (possibly a malformed request, section 1.5).
4. **A successful shutdown call is not a shutdown.** The API return only means the request was accepted, and an unforced shutdown can hang on an app with unsaved changes.[22]
5. **"UPS cable gone" probably looks like "on AC, no battery"** to the OS APIs (unverified, **TEST**), so comms loss needs its own state in the rule engine (section 1.17).
6. **Nothing protects the PC when nobody is signed in** (HKCU Run only starts at logon); the Windows critical-battery action is the free backstop.[46][32]
7. **Toasts are the wrong warning channel on a gaming PC.** Do Not Disturb can switch on automatically while a game or full-screen app runs.[37]

## 1. Pitfalls and fixes per design decision

### 1.1 .NET 10 (or .NET 8) WinForms, self-contained single-file, cross-built on Linux

- **Version.** .NET 8 reached end of support on November 10, 2026, so only .NET 10 (LTS, to November 14, 2028) qualifies.[39] The M0 probe in this workspace already targets `net10.0-windows`.
- **Patching.** A self-contained app carries its own runtime, which "can only be upgraded by releasing a new version of the app".[41] Fix: plan a rebuild per .NET servicing release, or accept the exposure for a local-only tool that parses no network input.
- **Size cannot be trimmed away.** Trimming is disabled for Windows Forms in the SDK, and Native AOT has no built-in COM, which WinForms depends on.[42][43] Local data point: the console probe (self-contained single-file, plus System.Management) is a 37.8 MB exe / 32.3 MB zip; expect the WinForms build to be larger.[unverified]
- **Cold start.** `EnableCompressionInSingleFile` makes the runtime decompress assemblies into memory at every start, and Microsoft recommends measuring that cost.[40] `IncludeNativeLibrariesForSelfExtract` extracts native files to `%TEMP%/.net` before the app starts.[40] Fix: for an autostart app, publish without compression, keep the native self-extract (needed for a true single file), and measure logon-time start on the target (**TEST**).
- **Single-file API traps.** `Assembly.Location` returns an empty string in a single-file app.[40] Fix: build the autostart command line from `Environment.ProcessPath` / `AppContext.BaseDirectory`.
- **Cross-build.** `EnableWindowsTargeting=true` is the documented way to build a Windows-targeted project on Linux.[44] Pitfalls: the Linux host cannot run WinForms, HID or power code, and the exe is unsigned, so expect a SmartScreen prompt on first run.[unverified] Fix: keep rule engine, countdown state machine and report decoding in a platform-neutral library with unit tests that run on Linux; put Win32 behind interfaces; ship a `--simulate` power source and a `--dry-run` shutdown so the user can rehearse without pulling the plug.

### 1.2 Opening the UPS HID collection (share flags, battery driver interplay)

- **Access mode.** Windows lists usage page 0x0084 / usage 0x0004 "HID UPS battery" as a *Shared* collection, unlike keyboards and mice, which are opened exclusively.[1] The target's empirics agree: a read/write shared open succeeds with the battery driver attached.
- **Never pass share mode 0.** With `dwShareMode = 0` the device "cannot be opened again until the handle … is closed", and a conflicting request fails with `ERROR_SHARING_VIOLATION`.[2] Fix: always `FILE_SHARE_READ | FILE_SHARE_WRITE`, as hidapi does.[3]
- **Ask for the least access.** The power-device class defines writable controls such as `DelayBeforeShutdown`, where writing 0 turns the UPS output off immediately.[10] Fix: open `GENERIC_READ` only and never call `HidD_SetFeature` or `WriteFile`; a telemetry app has no business near those controls. If a read open is ever denied, an access-0 open still allows the `HidD_Get…`/`HidP_…` capability calls.[1]
- **One blocked read must not block everything.** Without `FILE_FLAG_OVERLAPPED`, I/O operations on a handle are serialized.[2] A `HidD_Get…` call would therefore wait behind a read that may not complete for hours on this change-only device. Fix: two handles — one `FILE_FLAG_OVERLAPPED` handle for the read loop, one for snapshot requests issued as overlapped `DeviceIoControl` calls, the way hidapi issues `IOCTL_HID_GET_FEATURE` / `IOCTL_HID_GET_INPUT_REPORT`.[3] Add your own timeout and `CancelIoEx`; hidapi waits indefinitely.
- **Identify the device by VID/PID + usage,** not by a stored interface path.

### 1.3 `HidD_GetPreparsedData` + `HidP_GetValueCaps` field enumeration

- **Status codes.** `HidP_GetValueCaps` returns `HIDP_STATUS_SUCCESS` on success.[9] The project's field notes record that constant as `0x00110000`, so a comparison against 0 silently fails.
- **Usage pages.** The USB-IF power class defines the Power Device page (0x84) and the Battery System page (0x85).[10] Telemetry usually spans both, so do not filter value caps to 0x84 only.
- **Scaling.** Take unit and exponent from each value cap instead of hard-coding factors, fall back to the raw value when scaled conversion fails, and render sentinel values as "n/a".
- **Lifetime.** Free preparsed data with `HidD_FreePreparsedData`, re-read it after every reconnect, and bounds-check every device-supplied length.

### 1.4 (a) Overlapped `ReadFile` for interrupt reports

- **`HidD_SetNumInputBuffers` is not a prerequisite.** HIDClass queues input reports in a ring buffer (default 32, minimum 2, maximum 512), so a read does not even need to be overlapped.[4][5] For a device that reports only on state change, overflow is not the risk; staleness is. Fix: leave the default, and after resume or reconnect discard queued reports before trusting values.
- **Buffer rules.** The read buffer must stay valid and untouched until the operation completes.[6] In .NET that means pinned memory or `FileStream(handle, isAsync: true).ReadAsync`; a GC-moved buffer under a pending read is silent corruption.[unverified] Size report buffers to `InputReportByteLength` from `HIDP_CAPS`; byte 0 carries the report ID.[7]
- **Completion codes.** `ERROR_IO_PENDING` is not a failure, and cancelled I/O completes with `ERROR_OPERATION_ABORTED`.[6] Fix: treat abort as normal shutdown of the loop and every other error as "device gone" (section 1.17).
- **No reports ≠ no device.** With change-only firmware a silent read loop is normal, so do not build a "stale telemetry" alarm on read timeouts; show the age of each value instead.

### 1.5 (b) Periodic `HidD_GetInputReport` polling as backup

- **Microsoft's warning.** The routine is for obtaining current state only; continuous use can lose reports, and "some devices don't support HidD_GetInputReport and become unresponsive".[4][7] A device that stops answering would also starve the Windows battery driver, which is this design's fallback data source.[unverified]
- **The observed GET_FEATURE id 0 timeout** is probably a malformed request, not proof that polling is impossible: when a collection uses report IDs, byte 0 must be a nonzero report ID.[8] **TEST** with the IDs returned by `HidP_GetValueCaps`.
- **Fix.** Use GET_INPUT_REPORT as a *snapshot*, not a poll: once at start, after reconnect and after resume, per report ID, sequentially, each with a timeout. If the user enables periodic refresh, keep it slow (30–60 s) behind a circuit breaker that disables it for the session after a few consecutive failures. Never run it on the UI thread.

### 1.6 (c) `GetSystemPowerStatus` + WMI `Win32_Battery` cross-checks

- **Sentinels.** `ACLineStatus` 255 and `BatteryLifePercent` 255 mean unknown, `BatteryFlag` 128 means no system battery, and `BatteryLifeTime` is –1 when unknown or on AC.[11] Fix: model each as `null`, never as 0 or 100.
- **Granularity.** The OS raises the power-status event on AC transitions and when battery life changes by about 3 percent, so that event is a coarse signal.[12] Read the actual percent from `GetSystemPowerStatus` on a timer.
- **WMI adds little and costs a lot.** `Win32_Battery` duplicates charge, status and run-time estimates.[13] It also drags in COM, the WMI service and `System.Management`, with first-query delays of hundreds of milliseconds or more.[unverified] Fix: drop WMI from the live path; if kept, query once at startup on a worker thread with a timeout, for static data only.
- **Better cross-check.** Open the battery device interface and issue `IOCTL_BATTERY_QUERY_STATUS`: it returns power state, capacity, rate and terminal voltage in millivolts (`BATTERY_UNKNOWN_VOLTAGE` when absent).[14][15] That delivers "battery voltage where available" even if the raw HID path fails.
- **Decide who wins.** Shutdown decisions should follow the OS power state, because it is what Windows itself acts on; raw HID is for display and for an explicit, tested "AC present" bit. Log disagreements that persist for more than a few seconds and show a "degraded" badge.

### 1.7 `WM_POWERBROADCAST` via a message-only window

- **Blocker.** A message-only window "does not receive broadcast messages", and the system *broadcasts* `PBT_APMPOWERSTATUSCHANGE`.[17][12] Fix: use a hidden top-level window (a never-shown `Form` whose handle is force-created, or `NativeWindow.CreateHandle` with no parent).
- **Naming.** `PBT_POWERSTATUSCHANGE` is not a documented event; the list is `PBT_APMPOWERSTATUSCHANGE` (0xA), `PBT_APMSUSPEND`, `PBT_APMRESUMEAUTOMATIC`, `PBT_APMRESUMESUSPEND` and `PBT_POWERSETTINGCHANGE` (0x8013).[16]
- **Add targeted notifications.** `RegisterPowerSettingNotification` delivers `PBT_POWERSETTINGCHANGE` to the registered window, and `PowerSettingRegisterNotification` can call back with no window at all, firing once immediately with the current value.[18][19] Subscribe to `GUID_ACDC_POWER_SOURCE` and `GUID_BATTERY_PERCENTAGE_REMAINING`.[20]
- **Trap in the payload.** `GUID_ACDC_POWER_SOURCE` has three values, and `PoHot` (2) is "a short-term power source such as a UPS device".[20] Fix: treat anything other than `PoAc` as on-battery; never test `== PoDc`.
- **Message pump.** The window must live on the thread running `Application.Run`, and that thread must never block on HID, WMI or file I/O; .NET's `SystemEvents` has the same message-loop requirement.[21]
- **Be level-triggered.** On every event, and on a 2–5 s safety timer, re-read `GetSystemPowerStatus` and recompute state; evaluate once at startup too, since the app may start while already on battery.

### 1.8 Shutdown: `InitiateSystemShutdownExW` + `SeShutdownPrivilege`, unelevated

- **Privilege without admin.** Users can by default enable `SE_SHUTDOWN_NAME` on the computer they are logged onto, and the client default for "Shut down the system" includes the Users group.[22][23] The same policy can be tightened by Group Policy, so this is a default and not a guarantee.[23]
- **`AdjustTokenPrivileges` lies by omission.** It returns nonzero even when nothing was adjusted; only `GetLastError() == ERROR_NOT_ALL_ASSIGNED` reveals that the token lacks the privilege.[24] Fix: run a privilege pre-flight at startup and show "this account cannot shut down the PC" in the UI, rather than discovering it during an outage.
- **Acceptance is not completion.** A nonzero return "does not mean the logoff was or will be successful"; shutdown is asynchronous and may happen late or not at all.[22] Fix: after the call, expect `WM_ENDSESSION`; if the process is still alive after a deadline, retry, treat `ERROR_SHUTDOWN_IN_PROGRESS` as success and `ERROR_NOT_READY` as retryable, then fall back to `shutdown.exe /s /f /t 0`.[22]
- **Force is mandatory for unattended use.** Without it, an app with unsaved changes keeps the shutdown pending until the console user acts.[22] Fix: default `force = true`; the countdown is the user's chance to save.
- **Lock screen and other sessions.** The documented `ERROR_MACHINE_LOCKED` failure applies to Windows XP/Server 2003 with force off.[22] Other signed-in users make `InitiateShutdown` fail with `ERROR_SHUTDOWN_USERS_LOGGED_ON` unless `SHUTDOWN_FORCE_OTHERS` is set.[25] A locked session also hides the countdown, so the rule must be "no answer means shut down". **TEST**: locked PC, and a second user signed in.
- **Prefer `InitiateShutdownW`.** Its flags state the intent: `SHUTDOWN_POWEROFF | SHUTDOWN_FORCE_SELF | SHUTDOWN_FORCE_OTHERS`, and without `SHUTDOWN_HYBRID` it always performs a full shutdown on Windows 8 and later.[25] A grace period above zero requires `SHUTDOWN_FORCE_SELF`.[25]
- **Reason code.** Zero is logged as an undefined, unplanned shutdown and Microsoft says not to use it.[22] Use `SHTDN_REASON_MAJOR_POWER | SHTDN_REASON_MINOR_ENVIRONMENT`; a state-data file is written only when that policy is enabled.[27]
- **Do not block your own shutdown.** Windowed apps should answer `WM_QUERYENDSESSION` with TRUE and clean up in `WM_ENDSESSION`.[28] The classic tray-app bug is cancelling `FormClosing` for every close reason; cancel only for `CloseReason.UserClosing`, never for `WindowsShutDown`.[57]

### 1.9 User-configurable delay on battery, countdown window with cancel

- **Clock.** Measure with `Stopwatch` (QPC) or `Environment.TickCount64`, never with `DateTime` differences: QPC is independent of system time, time zones and administrator clock changes, and does not go backward.[29][30]
- **Sleep.** QPC keeps counting through standby and hibernate, so a deadline can already be in the past on resume.[29] Fix: re-evaluate on `PBT_APMRESUMEAUTOMATIC`, which is sent on every resume.[16] Hold `ES_SYSTEM_REQUIRED | ES_CONTINUOUS` during the final countdown so a battery-plan idle timer cannot put the PC to sleep mid-countdown.[31]
- **Timer mechanics.** Recompute `remaining = deadline − now` on each tick instead of decrementing a counter, and keep the deadline on a non-UI timer so a stalled UI thread cannot postpone shutdown.
- **Dead-man's switch.** If only the app holds the countdown, an app crash during the outage means no shutdown. Fix: when the final countdown starts, arm the OS timer (`dwTimeout` / `dwGracePeriod` = remaining seconds) and call `AbortSystemShutdown` on cancel or AC return; a timeout of zero cannot be aborted.[22][26] Aborting needs the same shutdown privilege.[26] The abort is documented for the `InitiateSystemShutdown[Ex]` time-out; confirm it also cancels an `InitiateShutdownW` grace period (**TEST**).
- **Flapping mains.** Require AC to be stable for 30–60 s before resetting the on-battery timer or auto-cancelling, and make a user cancel a snooze that the percent floor (1.10) can still override.
- **Focus.** Show the countdown top-most without activation and with no default button; a keypress meant for the game must not cancel or confirm it.

### 1.10 Optional battery-percent trigger

- **Unknown is not zero.** Skip the rule when percent is 255 or the battery flag says no battery.[11]
- **Noise.** A lead-acid UPS's reported charge sags under a gaming load and recovers afterwards.[unverified] Fix: require the threshold to hold for 10–20 s, add hysteresis, and never let estimated run time be the only trigger; this UPS reports it as unknown.
- **Backstop outside the app.** Windows executes the Critical Battery Action when the battery reaches the critical state, and that action can be set to Shut Down (`BATACTIONCRIT` = 3).[32][33] Fix: document a one-time `powercfg` setup, because it keeps working when the app is not running, has crashed, or nobody is signed in.

### 1.11 WinForms tray app on Windows 11

- **There is no newer tray API to adopt.** `NotifyIcon` wraps `Shell_NotifyIcon`, which is still what Windows 11 uses; WinForms is the right-sized choice.[unverified]
- **The icon starts hidden.** New icons go to the overflow area and only the user can promote them; Windows 11 exposes this under *Other system tray icons*.[34][35] Fix: say so in first-run UI.
- **Not a channel for urgent information.** Microsoft's guidance: the notification area "is not for critical information that must be acted on immediately".[34] `ShowBalloonTip`'s timeout is deprecated and display is governed by system settings.[36] Do Not Disturb can turn on automatically "when playing a game" or in a full-screen app.[37] Fix: countdown = real top-most window plus sound; toast only as a courtesy.
- **Exclusive full-screen games may hide even a top-most window.**[unverified] The audible alarm and the forced shutdown are the only guarantees.
- **Stable identity.** For GUID-identified icons Microsoft documents that settings survive an upgrade only if file path and GUID are unchanged.[38] `NotifyIcon` registers without a GUID, and the user's show/hide choice is then tied to the exe path as well.[unverified] Fix: install to one fixed path and never version the file name.
- **Long-running hygiene.** Destroy every dynamically generated icon handle (GDI leak after days of tray updates), dispose the `NotifyIcon` on exit, and re-add it if Explorer restarts.[unverified]

### 1.12 Config: JSON in `%APPDATA%`

- **Power loss is this app's normal operating condition.** Fix: write a temp file, flush to disk, then swap with `File.Replace`, which also keeps a backup of the replaced file.[45]
- **Never crash-loop on bad config.** Missing, empty or corrupt JSON must fall back to safe defaults and keep the broken file for inspection; an autostart app that dies at logon is silent loss of protection.
- **Validate and clamp** delay, percent and intervals, and carry a schema version for upgrades.
- **Placement.** Settings may roam in `%APPDATA%`; logs and history belong in `%LOCALAPPDATA%`.
- **Scope creep risk.** A "pre-shutdown command" read from a user-writable file is harmless unelevated, but becomes a privilege-escalation path the day a service or elevated mode reads the same file.

### 1.13 Autostart via HKCU `Run`

- **Limits.** The `Run` key starts the program when the user logs on, the command line is capped at 260 characters, and the keys are ignored in Safe Mode.[46] Quote the exe path.
- **Pre-logon gap.** After a reboot (for example an overnight update) the PC waits at the sign-in screen with no monitor running. Fix: the OS critical-battery action from 1.10 now; a Windows service later only if this proves to matter.
- **Respect the user's toggle.** Programs started from these keys should not write to the key during execution.[46] Fix: write it only when the user flips the setting; detect and display "autostart disabled or stale path" instead of silently repairing it.
- **If Task Scheduler is used instead** (PLAN.md proposes it), its defaults are hostile to a UPS monitor: `DisallowStartIfOnBatteries` defaults to True.[47] The `StopIfGoingOnBatteries` page contradicts itself about its default, so set both explicitly to false.[48] The UPS *is* the system battery, so these battery conditions apply to this desktop.

### 1.14 Single-instance mutex

- **Scope.** An unprefixed name is `Local\`, one per session, so fast user switching yields one instance per signed-in user, each polling the UPS.[49] Fix: keep a per-session mutex for the UI and add a `Global\` mutex that elects the single instance allowed to touch HID and shut down; standard users can create it, since the global-namespace privilege check covers only file-mapping and symbolic-link objects.[50]
- **Lifetime.** Keep the `Mutex` in a static field for the whole process; a collected mutex silently permits a second instance.[unverified]
- **Crash recovery.** A mutex left by a dead instance surfaces as `AbandonedMutexException` on the next acquire; catch it and continue.[49] Simplest: use `createdNew` from the constructor and never wait.
- **Second launch** should signal the first instance to show its window (and offer `--exit` for updates) rather than exit silently.

### 1.15 Log file with rotation

- **Durability.** Flush after every state-change line (AC lost, countdown start, shutdown issued) because buffered text is lost on hard power-off; log transitions, not samples.
- **Rotation failure must be non-fatal.** Renaming fails while a viewer or scanner holds the file; open with read/write/delete sharing, catch, and keep appending; cap total size.[unverified]
- **Timestamps.** Write local time with UTC offset plus a monotonic millisecond counter so durations survive clock corrections.[29]
- **Last words.** Write and flush "session ending" from `WM_ENDSESSION`, quickly.[28]

### 1.16 Updating the exe (file lock)

- **A running exe cannot be overwritten, but it can be renamed.**[unverified] Fix (manual, recommended for v1): tray → Exit (or `UpsWatch.exe --exit`), replace the file, start it again; publish the sha256 with each build.
- **Self-update, if ever.** Download next to the exe, verify the hash, rename running exe to `.old`, move the new one into place, relaunch, delete `.old` on next start. `MOVEFILE_DELAY_UNTIL_REBOOT` is not available to an unelevated process.[51]
- **Never update while on battery,** and keep the path stable so the autostart entry and the tray-icon preference (1.11) stay valid.
- **Residue.** Native files are extracted under `%TEMP%/.net`.[40] Each build gets its own directory there and old ones are not cleaned up.[unverified]

### 1.17 HID device unplugged at runtime (`CM_Register_Notification`)

- **Mechanism.** `CM_Register_Notification` is the current API (Windows 8+) and needs no window.[52] Its callback must return quickly, with blocking work moved to another thread.[52] Fix: the callback only posts a message to the app's own queue.
- **Deadlock.** Never call `CM_Unregister_Notification` inside the callback; it waits for pending callbacks to finish.[53]
- **.NET lifetime.** If a callback delegate is collected while native code still holds its pointer, the application crashes; Microsoft recommends function pointers with `UnmanagedCallersOnly` for callbacks.[56] Fix: use that, or root the delegate in a static field.
- **Microsoft's sequence.** Register for interface arrival first, then enumerate existing interfaces (an interface can appear twice), open the handle, then register a handle notification and close the handle on query-remove, or the open handle blocks removal.[54] Fix: key opens by device path so duplicates are idempotent.
- **Simpler equivalent.** The app already needs a hidden top-level window, so `RegisterDeviceNotification` with that window handle delivers the same events on the UI thread without callback-lifetime hazards.[55]
- **Belt and braces.** Treat any read/IOCTL error as removal, close promptly, re-enumerate with backoff, and reopen after resume.
- **What "gone" means for shutdown — the important part.** `SYSTEM_POWER_STATUS` has a "no system battery" flag (128).[11] With the UPS unplugged a desktop presumably reports exactly that, with AC online, so naive logic concludes "all good" (**TEST**).[unverified] Fix: a third state, *comms lost*. If it starts while on battery, keep the on-battery timer running; if it starts on AC, warn and optionally shut down after a configurable time. Debounce 5–10 s for USB glitches at transfer.[unverified]
- **Physical advice.** Plug the UPS USB cable into a motherboard port, not a hub that loses power in the outage.

### 1.18 Gaps the design does not mention

- **App crash or hang** means no protection: install global exception handlers that log, and rely on the OS-armed countdown (1.9) and the critical-battery action (1.10).
- **Battery power plan.** On UPS power Windows applies its on-battery plan settings, including sleep idle timers; review them on the target.[unverified]
- **Hibernate as an alternative action** preserves the session but must write memory to disk on a short battery; offer it only as an opt-in.
- **Runtime budget.** A gaming load can drain a small UPS in minutes, so the UI should show load next to the configured delay and default the delay low.[unverified]

## 2. Verdict table

| # | Decision | Verdict | One-line justification | References |
|---|---|---|---|---|
| 1 | .NET 10 **or** .NET 8 | **Change** → .NET 10 only | .NET 8 support ended 2026-11-10; .NET 10 LTS runs to 2028-11-14 | [.NET support policy](https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core) |
| 2 | WinForms tray app | **Keep** | Right-sized; no newer tray API; but icon starts in overflow | [Notification area](https://learn.microsoft.com/en-us/windows/win32/shell/notification-area), [Win11 tray settings](https://support.microsoft.com/en-us/windows/customize-the-taskbar-notification-area-e159e8d2-9ac5-b2bd-61c5-bb63c1d437c3), [NOTIFYICONDATA](https://learn.microsoft.com/en-us/windows/win32/api/shellapi/ns-shellapi-notifyicondataw) |
| 3 | Self-contained single-file exe | **Keep, tune** | No trimming/AOT for WinForms; drop compression, measure cold start, plan runtime patch rebuilds | [Single-file](https://learn.microsoft.com/en-us/dotnet/core/deploying/single-file/overview), [Trimming](https://learn.microsoft.com/en-us/dotnet/core/deploying/trimming/incompatibilities), [Publishing](https://learn.microsoft.com/en-us/dotnet/core/deploying/) |
| 4 | Cross-build on Linux (`EnableWindowsTargeting`) | **Keep, add** | Supported; add platform-neutral core + tests + simulate/dry-run because nothing can be exercised on the build host | [NETSDK1100](https://learn.microsoft.com/en-us/dotnet/core/tools/sdk-errors/netsdk1100) |
| 5 | P/Invoke hid.dll/setupapi, shared open | **Keep, tighten** | UPS collection is Shared; always share R+W, open read-only, two handles | [HID architecture](https://learn.microsoft.com/en-us/windows-hardware/drivers/hid/hid-architecture), [CreateFileW](https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-createfilew) |
| 6 | `HidD_GetPreparsedData` + `HidP_GetValueCaps` | **Keep** | Correct way to map fields; cover pages 0x84 and 0x85, check `HIDP_STATUS_SUCCESS` | [HidP_GetValueCaps](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/hidpi/nf-hidpi-hidp_getvaluecaps), [USB-IF power class](https://www.usb.org/sites/default/files/pdcv11.pdf) |
| 7 | (a) Overlapped `ReadFile` for input reports | **Keep** | Primary live path; `HidD_SetNumInputBuffers` unnecessary (ring buffer, default 32) | [Obtaining HID reports](https://learn.microsoft.com/en-us/windows-hardware/drivers/hid/obtaining-hid-reports), [SetNumInputBuffers](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/hidsdi/nf-hidsdi-hidd_setnuminputbuffers) |
| 8 | (b) Periodic `HidD_GetInputReport` polling | **Change** → snapshot + circuit breaker | Documented as current-state only; can make devices unresponsive | [HidD_GetInputReport](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/hidsdi/nf-hidsdi-hidd_getinputreport), [Obtaining HID reports](https://learn.microsoft.com/en-us/windows-hardware/drivers/hid/obtaining-hid-reports) |
| 9 | (c) `GetSystemPowerStatus` cross-check | **Keep** → promote to decision authority | Cheap, unprivileged, same data Windows acts on; handle 255/128/–1 sentinels | [SYSTEM_POWER_STATUS](https://learn.microsoft.com/en-us/windows/win32/api/winbase/ns-winbase-system_power_status) |
| 10 | (c) WMI `Win32_Battery` cross-check | **Change** → battery IOCTL (or startup-only WMI) | Redundant and heavy; `IOCTL_BATTERY_QUERY_STATUS` gives voltage in mV | [Enumerating batteries](https://learn.microsoft.com/en-us/windows/win32/power/enumerating-battery-devices), [BATTERY_STATUS](https://learn.microsoft.com/en-us/windows/win32/power/battery-status-str) |
| 11 | `WM_POWERBROADCAST` on a message-only window | **Change** → hidden top-level window + power-setting registration | Message-only windows get no broadcasts; `PBT_POWERSTATUSCHANGE` does not exist; handle `PoHot` | [Message-only windows](https://learn.microsoft.com/en-us/windows/win32/winmsg/window-features), [RegisterPowerSettingNotification](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-registerpowersettingnotification), [Power setting GUIDs](https://learn.microsoft.com/en-us/windows/win32/power/power-setting-guids) |
| 12 | `InitiateSystemShutdownExW` | **Change** → `InitiateShutdownW` (+ `shutdown.exe` fallback) | Explicit force-self/force-others/full-shutdown flags; verify and escalate | [InitiateShutdownW](https://learn.microsoft.com/en-us/windows/win32/api/winreg/nf-winreg-initiateshutdownw), [InitiateSystemShutdownExW](https://learn.microsoft.com/en-us/windows/win32/api/winreg/nf-winreg-initiatesystemshutdownexw) |
| 13 | `SeShutdownPrivilege` via `AdjustTokenPrivileges`, no admin | **Keep, harden** | Users hold it by default on clients; check `ERROR_NOT_ALL_ASSIGNED`, pre-flight at start | [Shut down the system](https://learn.microsoft.com/en-us/previous-versions/windows/it-pro/windows-10/security/threat-protection/security-policy-settings/shut-down-the-system), [AdjustTokenPrivileges](https://learn.microsoft.com/en-us/windows/win32/api/securitybaseapi/nf-securitybaseapi-adjusttokenprivileges) |
| 14 | App-owned countdown with cancel | **Change** → app UI + OS-armed deadline | Survives app crash; abortable; monotonic clock; no focus stealing | [AbortSystemShutdownW](https://learn.microsoft.com/en-us/windows/win32/api/winreg/nf-winreg-abortsystemshutdownw), [QPC](https://learn.microsoft.com/en-us/windows/win32/sysinfo/acquiring-high-resolution-time-stamps) |
| 15 | Battery-percent trigger | **Keep, add** | Debounce + hysteresis; add Windows critical-battery action as backstop | [Battery settings](https://learn.microsoft.com/en-us/windows-hardware/customize/power-settings/battery-settings), [Critical battery action](https://learn.microsoft.com/en-us/windows-hardware/customize/power-settings/battery-settings-critical-battery-action) |
| 16 | JSON config in `%APPDATA%` | **Keep, harden** | Atomic replace with backup; tolerate corrupt file; logs to `%LOCALAPPDATA%` | [File.Replace](https://learn.microsoft.com/en-us/dotnet/api/system.io.file.replace) |
| 17 | Autostart via HKCU `Run` | **Keep** (not Task Scheduler defaults) | Simple and unelevated; covers logon only; scheduler defaults block start on battery | [Run keys](https://learn.microsoft.com/en-us/windows/win32/setupapi/run-and-runonce-registry-keys), [DisallowStartIfOnBatteries](https://learn.microsoft.com/en-us/windows/win32/taskschd/taskschedulerschema-disallowstartifonbatteries-settingstype-element) |
| 18 | Single-instance mutex | **Keep, refine** | Default scope is per session; add `Global\` controller mutex; hold for process life | [Mutex](https://learn.microsoft.com/en-us/dotnet/api/system.threading.mutex), [Kernel object namespaces](https://learn.microsoft.com/en-us/windows/win32/termserv/kernel-object-namespaces) |
| 19 | Log file with rotation | **Keep, harden** | Flush on state changes; rotation failure non-fatal; monotonic stamps | [Shutting down](https://learn.microsoft.com/en-us/windows/win32/shutdown/shutting-down) |
| 20 | Update by replacing the exe | **Change** → documented exit-replace-start; rename trick only if self-updating | Running image is locked; delayed-move needs admin; stable path matters | [MoveFileExW](https://learn.microsoft.com/en-us/windows/win32/api/winbase/nf-winbase-movefileexw) |
| 21 | Device removal via `CM_Register_Notification` | **Keep** (or `RegisterDeviceNotification` on the hidden window) | Both work; mind callback rules; add explicit *comms-lost* state | [CM_Register_Notification](https://learn.microsoft.com/en-us/windows/win32/api/cfgmgr32/nf-cfgmgr32-cm_register_notification), [CM_Unregister_Notification](https://learn.microsoft.com/en-us/windows/win32/api/cfgmgr32/nf-cfgmgr32-cm_unregister_notification), [Arrival/removal recipe](https://learn.microsoft.com/en-us/windows-hardware/drivers/install/registering-for-notification-of-device-interface-arrival-and-device-removal) |
| 22 | Toast/balloon as outage warning | **Change** → top-most window + sound | Not for urgent information; suppressed by Do Not Disturb while gaming | [Notification area](https://learn.microsoft.com/en-us/windows/win32/shell/notification-area), [Do Not Disturb](https://support.microsoft.com/en-us/windows/notifications-and-do-not-disturb-in-windows-feeca47f-0baf-5680-16f0-8801db1a8466) |

## 3. On-box test list (UBERTRON11)

1. GET_INPUT_REPORT / GET_FEATURE with each real report ID and a 2 s timeout; confirm the Windows battery icon keeps updating afterwards.
2. Pull mains: confirm `PBT_APMPOWERSTATUSCHANGE` and `GUID_ACDC_POWER_SOURCE` both arrive on the hidden top-level window, and record whether the value is `PoDc` or `PoHot`.
3. Pull the UPS USB cable on AC and on battery: record `ACLineStatus` / `BatteryFlag`, the read-loop error code, and the re-arrival notification.
4. Dry-run then real shutdown in four situations: desktop idle, full-screen game running, workstation locked, second user signed in.
5. Kill the app during the final countdown: the OS-armed shutdown must still fire; then repeat and confirm AC return aborts it.
6. Change the system clock and sleep/resume during the on-battery delay: the deadline must not move.
7. Cold-start time at logon with and without single-file compression.
8. Set the critical-battery action to Shut Down and confirm it fires with the app not running.

## Sources

[1] https://learn.microsoft.com/en-us/windows-hardware/drivers/hid/hid-architecture — HID Architecture (top-level collection access modes) - Windows drivers
[2] https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-createfilew — CreateFileW function (fileapi.h)
[3] https://raw.githubusercontent.com/libusb/hidapi/master/windows/hid.c — libusb/hidapi windows/hid.c (reference HID client implementation)
[4] https://learn.microsoft.com/en-us/windows-hardware/drivers/hid/obtaining-hid-reports — Obtaining HID Reports - Windows drivers
[5] https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/hidsdi/nf-hidsdi-hidd_setnuminputbuffers — HidD_SetNumInputBuffers function (hidsdi.h)
[6] https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-readfile — ReadFile function (fileapi.h)
[7] https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/hidsdi/nf-hidsdi-hidd_getinputreport — HidD_GetInputReport function (hidsdi.h)
[8] https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/hidsdi/nf-hidsdi-hidd_getfeature — HidD_GetFeature function (hidsdi.h)
[9] https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/hidpi/nf-hidpi-hidp_getvaluecaps — HidP_GetValueCaps function (hidpi.h)
[10] https://www.usb.org/sites/default/files/pdcv11.pdf — USB-IF Usage Tables for HID Power Devices 1.1 (pdcv11.pdf)
[11] https://learn.microsoft.com/en-us/windows/win32/api/winbase/ns-winbase-system_power_status — SYSTEM_POWER_STATUS structure (winbase.h)
[12] https://learn.microsoft.com/en-us/windows/win32/power/pbt-apmpowerstatuschange — PBT_APMPOWERSTATUSCHANGE event
[13] https://learn.microsoft.com/en-us/windows/win32/cimwin32prov/win32-battery — Win32_Battery class
[14] https://learn.microsoft.com/en-us/windows/win32/power/enumerating-battery-devices — Enumerating Battery Devices
[15] https://learn.microsoft.com/en-us/windows/win32/power/battery-status-str — BATTERY_STATUS structure
[16] https://learn.microsoft.com/en-us/windows/win32/power/wm-powerbroadcast — WM_POWERBROADCAST message
[17] https://learn.microsoft.com/en-us/windows/win32/winmsg/window-features — Window Features (message-only windows)
[18] https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-registerpowersettingnotification — RegisterPowerSettingNotification function (winuser.h)
[19] https://learn.microsoft.com/en-us/windows/win32/api/powersetting/nf-powersetting-powersettingregisternotification — PowerSettingRegisterNotification function (powersetting.h)
[20] https://learn.microsoft.com/en-us/windows/win32/power/power-setting-guids — Power Setting GUIDs
[21] https://learn.microsoft.com/en-us/dotnet/api/microsoft.win32.systemevents — SystemEvents class (Microsoft.Win32)
[22] https://learn.microsoft.com/en-us/windows/win32/api/winreg/nf-winreg-initiatesystemshutdownexw — InitiateSystemShutdownExW function (winreg.h)
[23] https://learn.microsoft.com/en-us/previous-versions/windows/it-pro/windows-10/security/threat-protection/security-policy-settings/shut-down-the-system — Shut down the system - security policy setting
[24] https://learn.microsoft.com/en-us/windows/win32/api/securitybaseapi/nf-securitybaseapi-adjusttokenprivileges — AdjustTokenPrivileges function (securitybaseapi.h)
[25] https://learn.microsoft.com/en-us/windows/win32/api/winreg/nf-winreg-initiateshutdownw — InitiateShutdownW function (winreg.h)
[26] https://learn.microsoft.com/en-us/windows/win32/api/winreg/nf-winreg-abortsystemshutdownw — AbortSystemShutdownW function (winreg.h)
[27] https://learn.microsoft.com/en-us/windows/win32/shutdown/system-shutdown-reason-codes — System Shutdown Reason Codes
[28] https://learn.microsoft.com/en-us/windows/win32/shutdown/shutting-down — Shutting Down (shutdown notifications)
[29] https://learn.microsoft.com/en-us/windows/win32/sysinfo/acquiring-high-resolution-time-stamps — Acquiring high-resolution time stamps (QPC)
[30] https://learn.microsoft.com/en-us/dotnet/api/system.environment.tickcount64 — Environment.TickCount64 property
[31] https://learn.microsoft.com/en-us/windows/win32/api/winbase/nf-winbase-setthreadexecutionstate — SetThreadExecutionState function (winbase.h)
[32] https://learn.microsoft.com/en-us/windows-hardware/customize/power-settings/battery-settings — Battery settings (power settings subgroup)
[33] https://learn.microsoft.com/en-us/windows-hardware/customize/power-settings/battery-settings-critical-battery-action — Critical battery action (BATACTIONCRIT)
[34] https://learn.microsoft.com/en-us/windows/win32/shell/notification-area — Notifications and the Notification Area (Win32 shell)
[35] https://support.microsoft.com/en-us/windows/customize-the-taskbar-notification-area-e159e8d2-9ac5-b2bd-61c5-bb63c1d437c3 — Customize the taskbar in Windows (system tray / overflow) - Microsoft Support
[36] https://learn.microsoft.com/en-us/dotnet/api/system.windows.forms.notifyicon.showballoontip — NotifyIcon.ShowBalloonTip method
[37] https://support.microsoft.com/en-us/windows/notifications-and-do-not-disturb-in-windows-feeca47f-0baf-5680-16f0-8801db1a8466 — Notifications and Do Not Disturb in Windows - Microsoft Support
[38] https://learn.microsoft.com/en-us/windows/win32/api/shellapi/ns-shellapi-notifyicondataw — NOTIFYICONDATAW structure (shellapi.h)
[39] https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core — .NET and .NET Core official support policy
[40] https://learn.microsoft.com/en-us/dotnet/core/deploying/single-file/overview — Single-file deployment overview (.NET)
[41] https://learn.microsoft.com/en-us/dotnet/core/deploying — .NET application publishing overview
[42] https://learn.microsoft.com/en-us/dotnet/core/deploying/trimming/incompatibilities — Known trimming incompatibilities (.NET)
[43] https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot — Native AOT deployment overview (.NET)
[44] https://learn.microsoft.com/en-us/dotnet/core/tools/sdk-errors/netsdk1100 — NETSDK1100: Set the EnableWindowsTargeting property to true
[45] https://learn.microsoft.com/en-us/dotnet/api/system.io.file.replace — File.Replace method (System.IO)
[46] https://learn.microsoft.com/en-us/windows/win32/setupapi/run-and-runonce-registry-keys — Run and RunOnce Registry Keys
[47] https://learn.microsoft.com/en-us/windows/win32/taskschd/taskschedulerschema-disallowstartifonbatteries-settingstype-element — DisallowStartIfOnBatteries (settingsType) element - Task Scheduler schema
[48] https://learn.microsoft.com/en-us/windows/win32/taskschd/taskschedulerschema-stopifgoingonbatteries-settingstype-element — StopIfGoingOnBatteries (settingsType) element - Task Scheduler schema
[49] https://learn.microsoft.com/en-us/dotnet/api/system.threading.mutex — Mutex class (System.Threading)
[50] https://learn.microsoft.com/en-us/windows/win32/termserv/kernel-object-namespaces — Kernel object namespaces
[51] https://learn.microsoft.com/en-us/windows/win32/api/winbase/nf-winbase-movefileexw — MoveFileExW function (winbase.h)
[52] https://learn.microsoft.com/en-us/windows/win32/api/cfgmgr32/nf-cfgmgr32-cm_register_notification — CM_Register_Notification function (cfgmgr32.h)
[53] https://learn.microsoft.com/en-us/windows/win32/api/cfgmgr32/nf-cfgmgr32-cm_unregister_notification — CM_Unregister_Notification function (cfgmgr32.h)
[54] https://learn.microsoft.com/en-us/windows-hardware/drivers/install/registering-for-notification-of-device-interface-arrival-and-device-removal — Registering for Notification of Device Interface Arrival and Device Removal
[55] https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-registerdevicenotificationw — RegisterDeviceNotificationW function (winuser.h)
[56] https://learn.microsoft.com/en-us/dotnet/standard/native-interop/best-practices — Native interoperability best practices (.NET)
[57] https://learn.microsoft.com/en-us/dotnet/api/system.windows.forms.closereason — CloseReason enum (System.Windows.Forms)
