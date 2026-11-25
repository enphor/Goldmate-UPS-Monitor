# USB HID UPS telemetry memo: VID_075D PID_0300 "-BMS- / Smart-Battery"

Research date: 2026-11-23. NUT facts are pinned to NUT master commit `89fca35`.
Labels: **UNVERIFIED** = thin or no evidence; **DERIVED** = my own computation from cited raw data; **NOT FOUND** = looked, found nothing.
Method limit: the web-search backend was unavailable, so evidence comes from the NUT source tree, GitHub issues/PRs/repos, Microsoft Learn, and directly fetched pages. No general web search was run for forum posts.

## Bottom line

- The device is the "-BMS- / Smart-Battery" BMS firmware shipped in GoldenMate LiFePO4 UPSes. NUT drives `075d:0300` with **`usbhid-ups`, subdriver `idowell-hid`**, not blazer, nutdrv_qx or powercom.[1][2]
- **`HidD_GetFeature` with report ID 0 is expected to fail.** The device uses numbered reports: Feature `0x01`, `0x09`, `0x0A`; Input `0x02`, `0x06`.[3][6] Microsoft requires the first buffer byte to be a nonzero report ID when the collection uses report IDs.[25]
- **Our caps match the 270-byte-descriptor firmware variant exactly** (DERIVED): Feature `0x01` is 20 bytes with ID, and the 33-byte input report is ID `0x06`, a constant block with no usages.[3] Live data is in Feature `0x01` (20 bytes) and Input `0x02` (7 bytes), so there is nothing to parse in the 33-byte report.
- **Telemetry is thin**: charge %, runtime-to-empty, battery voltage, status bits, shutdown/startup delays. There is no load, input/output voltage or frequency on USB.[6][2]
- **Windows opens usage 0x84/0x04 in Shared mode**, and open-source tools poll feature reports about once a second beside the "HID UPS Battery" driver.[22][28][30]

## 1. Firmware / chip family and NUT driver

**Identity**
- NUT defines `IDOWELL_VENDORID 0x075d` ("iDowell, Goldenmate") and lists `{0x075d, 0x0300}` in `idowell-hid.c`.[1] The HCL source lists "GoldenMate UPS 1000VA Pro (USB ID 075d:0300)" under `usbhid-ups`.[8]
- The same firmware also ships as `06da:ffff` (Phoenixtec VID). NUT claims that ID only when the strings contain `BMS` or `Smart-Battery`.[1][5]
- `075d:0300` was first used by a different product, the 2011 iDowell iBox (strings `iDowell`/`iBox`, 412-byte descriptor).[39] MicroDowell uses the same VID with PID `0201`.[12]
- Vendor `075d` has no entry in the public `usb.ids` list.[38]
- Linux has no kernel HID quirk for `075d`; `hid-quirks.c` only lists other UPS vendors such as Powercom.[37] NUT ships a UPower hwdb entry for `075D:0300` as type `ups`.[40]
- GoldenMate support told a user the UPS "only supports Windows and Apple", and I found no vendor Windows telemetry app.[2]

**Chip**
- A community teardown of a GoldenMate BMS board identifies the MCU as Fudan Micro **FM33LC026N** (Cortex-M0), the BMS ASIC as **SH367309U**, and the EEPROM as BL24C512A.[34]
- **UNVERIFIED**: that this MCU serves the USB HID endpoint, and that the teardown board matches our model.
- **NOT FOUND**: any link to `WT1500` or `MC68HC908`; neither string occurs in the NUT tree. `KStar`, `PowerCom`, `Mustek` and `Powercool` appear in NUT only for other VIDs and drivers.
- I found nothing supporting the earlier working assumption "generic WT4500-protocol family". NUT treats this as a standard HID Power Device, not a Megatec/Q1 device.[1]

**USB facts** (from the `06da:ffff` sibling; **UNVERIFIED** for our unit): full speed, `bMaxPacketSize0` 8, one interrupt IN endpoint `0x81`, `wMaxPacketSize` 16, `bInterval` 33.[4]

**Two descriptor variants exist for 075d:0300**

| | 270-byte variant (1500VA/1000W log) | 291-byte variant (1000VA/600W log, also `06da:ffff`) |
|---|---|---|
| Feature `0x01` length incl. ID | 20 [3] | 21 [2] |
| Input `0x02` length incl. ID | 7 [3] | 9 [2] |
| Extra fields | none | `WarningCapacityLimit` in Feature `0x01`; `Voltage` in Input `0x02` [2] |
| `PowerSummary.Voltage` reading | 2.21 [3] | 13.2 [2] |

- DERIVED match to our unit: Feature 20 / Input 33 equals the 270-byte variant. The 2.21 V reading equals the `DesignVoltage 2210` our earlier probe got from `Win32_Battery`.
- So the earlier note "22.10 V = 2×12 V SLA" is probably wrong. NUT scales that field to 2.21 V, and `ConfigVoltage` reads 3.7 V (a per-cell nominal).[3][4] Treat voltage on this variant as unreliable. **UNVERIFIED** what it measures.

**Field layout NUT assumes** (270-byte variant; DERIVED by decoding the descriptor in [3], offsets include the report-ID byte)

Feature `0x01`, 20 bytes. Sample: `01 21 01 02 03 04 03 02 64 64 64 00 00 00 00 72 01 dd 00 31`.[3]

| Byte | Field (usage page:id) | Sample |
|---|---|---|
| 0 | Report ID | `01` |
| 1 | PowerSummaryID (low nibble), FlowID (high nibble) | 1, 2 |
| 2–5 | iManufacturer, iProduct, iSerialNumber, iDeviceChemistry (string indexes) | 1, 2, 3, 4 |
| 6 | bit0 BatteryPresent (85:D1), bit1 Rechargeable (85:8B) | `03` |
| 7 | CapacityMode (85:2C) | 2 = percent |
| 8 | DesignCapacity (85:83) | 100 |
| 9 | FullChargeCapacity (85:67) | 100 |
| 10 | RemainingCapacity (85:66) | 100 |
| 11–14 | RunTimeToEmpty (85:68), u32 LE, seconds | 0 |
| 15–16 | ConfigVoltage (84:40), u16 LE, 0.01 V | 370 |
| 17–18 | Voltage (84:30), u16 LE, 0.01 V | 221 |
| 19 | PresentStatus bits: b0 ACPresent (85:D0), b1 Charging (85:44), b2 Discharging (85:45), b3 BelowRemainingCapacityLimit (85:42), b4 85:61, b5 BatteryPresent (85:D1), b6 85:69, b7 pad | `31` |

- Bits b4 and b6 are a firmware bug. They are declared on page 0x85 but mean `Good` and `ShutdownImminent` from page 0x84; NUT remaps them.[7][1]
- Feature `0x09` is DelayBeforeShutdown and `0x0A` is DelayBeforeStartup, each ID + i32 LE. Samples: `09 01 00 00 00`, `0a 01 01 00 00`.[3]
- Input `0x02` is 7 bytes: ID, one constant byte with no usage, RemainingCapacity, RunTimeToEmpty u32 LE. Sample: `02 c0 64 00 00 00 00`.[3]
- DERIVED: the unlabeled byte looks like a roughly 1 Hz rolling counter (`c0` then `c1` 1.09 s later).[3] **UNVERIFIED** as to meaning.
- Input `0x06` is 32 constant bytes with no usages. A tester on the sibling device reports it is never sent.[6]

**Known firmware defects**
- `RunTimeToEmpty` is 0 on mains on our variant, or a placeholder (125040 / 599940) on the 291-byte variant. A real estimate appears only while discharging.[2][4]
- Chemistry string reads `Lion` although the pack is LiFePO4.[4]
- The 291-byte variant byte-reverses a Logical Maximum in Input `0x02`, which made NUT's Windows build (32-bit `long`) report nonsense runtime and voltage.[6] Our variant declares `7FFFFFFF` there instead (DERIVED from [3]).
- One user saw `OB DISCHRG` on mains whenever the UPS output was switched off.[2]
- One user of the 1000VA/800W Pro reports flapping between battery and AC several times an hour, and charge sticking at 99%. He debounces by requiring two consecutive matching reports.[33]

**Input-report cadence**
- A NUT log on `075d:0300` shows two interrupt reports 1.09 s apart with a timeout between them.[3]
- Captures on a GoldenMate show gaps from 2 s to over 11 minutes while on mains, and about one report per second while discharging.[33]
- NUT's man page says `06da:ffff` units never send interrupt reports and need `pollonly`.[9]
- These agree with our 16 s of silence: reports arrive on change only, and may not arrive at all.

## 2. NUT quirks around control-endpoint polling

**The named quirks**
- **NOT FOUND**: `QUIRK_POLL_STATUS`, `EATON_Q03` and `no_dump` do not occur anywhere in NUT master (full-tree grep at `89fca35`). They are not NUT identifiers.
- No blazer or nutdrv_qx device table lists `075d`; those drivers do not apply here.

**Real NUT knobs and reports of misbehaving devices**
- `pollonly`: skip interrupt transfers when they are broken.[9]
- `interruptonly` / `interruptsize`: never poll; some Powercom units need this.[9]
- `maxreport`: workaround for firmware returning a wrong report length (some APC Back-UPS).[9]
- `interrupt_pipe_no_events_tolerance`: reconnect after N empty interrupt reads, added for a "frozen controller" on APC BXnnnnMI.[9]
- Some models go unresponsive at the default polling frequency; the fix given is raising `pollinterval` to about 10 s.[9]
- The opposite also exists: CPS controllers "fall asleep" when not contacted, so NUT keeps polling short for them.[9]
- CyberPower firmware returns random I/O errors on some reports; NUT now skips the failing report instead of reconnecting.[15]
- MicroDowell `075d:0201` returns zeroes unless the host asks for more bytes than the descriptor declares.[12]
- nutdrv_qx `norating` / `novendor`: "Some UPSes will lock up if you attempt to read rating information from them", and the same wording for vendor information.[11]

**Intervals NUT uses**
- `pollinterval` defaults to 2 s (status refresh).[10]
- `pollfreq` defaults to 30 s for the full update, 12 s for CPS.[9][14] nutdrv_qx also defaults `pollfreq` to 30 s.[11]
- NUT recommends `pollfreq` be several times `pollinterval`.[9]

**What NUT does to this device**
- The quick-poll flags (ACPresent, Charging, Discharging, BelowRemainingCapacityLimit) are marked `HU_FLAG_QUICK_POLL`.[1] All sit in Feature `0x01`, and NUT re-reads a buffered report once it is older than the poll interval.[41][42]
- DERIVED: NUT therefore sends GET_REPORT for Feature `0x01` about every 2 s. Users in the thread ran these defaults (`pollinterval 2`, `pollfreq 30`).[2]
- The thread (59 comments) contains no report of the device hanging or crashing under that polling.[2] Absence of reports is weak evidence, and all of it is on Linux.
- NUT's libusb path always requests report type Feature, even for input report IDs.[13] The firmware answers that for ID `0x02` (`Report[get]: (7 bytes) => 02 c0 64 …`).[3]
- **UNVERIFIED**: whether the firmware answers a GET_REPORT of type Input, which is what `HidD_GetInputReport` sends.

## 3. Windows: second handle beside "HID UPS Battery"

**Documented behaviour**
- Microsoft lists usage page 0x0084, usage 0x0004 "HID UPS battery" as opened by Windows in **Shared** access mode.[22]
- "Sharing mode allows multiple applications to access a device."[23] Exclusive mode is reserved for keyboard, mouse, pen and touch collections.[23]
- `HidD_GetFeature`: buffer length is `FeatureReportByteLength`; byte 0 must be a nonzero report ID when the collection uses IDs.[25]
- `HidD_GetInputReport` is only for reading current state, not continuous reads.[26] Microsoft warns that "some devices don't support HidD_GetInputReport and become unresponsive if this routine is used."[24]
- The HID class ring buffer holds 32 input reports by default; `HidD_SetNumInputBuffers` changes it.[27]
- **UNVERIFIED**: that each open handle gets its own ring buffer, so our reads cannot steal reports from the battery driver. The pages I fetched do not say so.

**Field experience**
- libusb could not take the device from the built-in driver in a NUT maintainer's Windows 10 test. Windows attached its own driver and reported charge and on-battery state, while `usbhid-ups` over libusb got only names until Zadig swapped in WinUSB.[21][20]
- NUT's `winhid` backend was written to avoid that. It opens with `GENERIC_READ|GENERIC_WRITE`, share read+write, overlapped, falling back to read-only.[16][17]
- It calls `HidD_GetFeature` with the report ID in byte 0, and falls back to `HidD_GetInputReport` when an overlapped read times out.[16]
- It is in use on Windows 11 with an APC Back-UPS.[18]
- UpsTray states that Windows' "HID UPS Battery" driver and PowerChute "both keep working" while it reads feature reports.[28] It opens with access 0 and share read+write, which it says is enough for `IOCTL_HID_GET_FEATURE`.[29]
- UpsTray also reports that Windows' battery driver rewrites the UPS's low-capacity limit to just below the current charge.[28] Community claim; so `BelowRemainingCapacityLimit` is not a usable low-battery signal while that driver is attached.
- UPS-BMC polls five feature reports every 1 s, about 44 ms each on an Eaton 5E.[30]
- ups-status-widget and gmy77/ups-monitor both open with share read+write and call `HidD_GetFeature`; the former polls every 1 s.[32][31]
- The older approach replaces the driver. apcupsd installs a libusb-win32 driver and says you should **not** see "HID UPS Battery" afterwards.[36] UPS-BMC warns that Eaton UPS Companion does the same swap.[30]

**Interference**
- **NOT FOUND**: any report of battery.sys / `Win32_Battery` being disturbed by a second handle polling feature reports. The only explicit statement found is UpsTray's positive one.[28]
- Device-side risk is real in general (Microsoft's warning, NUT's notes above) but undocumented for this firmware.[24][9]
- **UNVERIFIED**: `HidD_GetFeature` succeeding on this firmware under Windows. PR #3555 tested the sibling `06da:ffff` on Windows 11 with NUT 2.8.5, but does not say whether through libusb/WinUSB or `winhid`.[6]

## 4. Windows software that reads more than Win32_Battery

- **NUT for Windows, libusb path**: needs Zadig/WinUSB, which detaches the Windows battery driver.[20][21]
- **NUT for Windows, `winhid` flag** (2026, experimental): native `hid.dll`, no driver swap.[9][17] Same loop as elsewhere: 2 s quick poll, 30 s full poll.[10][9] The first version required `pollonly`.[17]
- `winhid` lesson: it rebuilds a descriptor from `HidP` caps, and Windows does not guarantee caps are enumerated in bit order. That produced swapped boolean values on an APC unit.[18] It was fixed with a selectable `winhid_layout`.[19][9]
- **UpsTray, UPS-BMC, ups-status-widget, gmy77/ups-monitor**: direct feature-report polling, as described in section 3.[28][30]
- **apcupsd** (Linux, generic USB HID driver) reads this device: charge, `TIMELEFT 143.0 Minutes`, `MBATTCHG 5 Percent`.[2] On Windows it needs its own driver.[36]
- **WinPower**: NUT's HCL maps "WinPower software" devices to `blazer_usb` / `blazer_ser`, the Megatec/Q1 family, not the HID Power Device page.[8] **UNVERIFIED**: how WinPower itself polls; no source found.
- **"belup"**: **NOT FOUND**; a GitHub repository search returned no UPS project by that name.
- **For this device there is little extra to get.** The sibling exposes only 25 usages, all under `UPS.PowerSummary`, with no `PercentLoad`, `Current`, `PowerConverter` or `Flow`.[6]
- Beyond `Win32_Battery`, USB offers the Charging/Discharging/Good/ShutdownImminent bits, Design/FullChargeCapacity, raw RunTimeToEmpty, Voltage, and the two delay timers.[3][1]
- People who want watts or line voltage tap the front-panel display bus with an ESP32, or put an Arduino between UPS and PC.[35][33]

## Implications for our app

1. Call `HidD_GetFeature` with the first buffer byte set to `0x01`, length 20. That one report holds everything live. Read `0x09` / `0x0A` once at start.
2. Decode by usage, not by reconstructed layout: `HidP_GetUsageValue` for values, `HidP_GetUsages` for the 1-bit flags. `BatteryPresent` (85:D1) occurs in two link collections, so pass the link collection (DERIVED from [3]).
3. Map 85:61 to Good and 85:69 to ShutdownImminent.[7]
4. Fallback: fixed offsets from the table above. Almost every field is flagged Constant in the descriptor (DERIVED from [3]). **UNVERIFIED** that `HidP_GetValueCaps` lists them all, though `Win32_Battery` returning charge suggests Windows does expose them.
5. Use raw values, not `HidP_GetScaledUsageValue`. The descriptor has broken logical ranges (`CapacityMode` max parses as −1).[3] This is a precaution; **UNVERIFIED** that the scaled call actually fails.
6. Poll Feature `0x01` every 2 s (NUT's cadence on this firmware), or 5 s to be conservative. Back off on failure rather than retrying fast.[10][9]
7. Keep the passive overlapped read for on-change Input `0x02`. Avoid `HidD_GetInputReport` until tested on the unit.[24]
8. Treat `RunTimeToEmpty` of 0 or ≥125040 as "unknown".[2] Debounce AC state over two samples and treat 99% as full.[33] Ignore `BelowRemainingCapacityLimit` as a low-battery trigger.[28]
9. Do not write features. `0x09` / `0x0A` are the shutdown/startup timers.[1]

## Appendix: 270-byte report descriptor (075d:0300)

From the debug log in [3]:

```
05 84 09 04 a1 01 09 24 a1 00 05 84 85 01 09 25 09 1f 75 04 95 02 15 00 25 0f b1 03 09 fd 79 01
75 08 95 01 15 00 26 ff 00 b1 03 09 fe 79 02 b1 23 09 ff 79 02 b1 23 05 85 09 89 b1 22 05 85 09
d1 09 8b 25 01 75 01 95 02 b1 a2 95 06 b1 83 05 85 09 2c 75 08 25 ff 95 01 b1 83 09 83 25 64 b1
82 09 67 b1 82 09 66 b1 83 09 68 75 20 55 00 15 00 27 ff ff ff 75 66 01 10 95 01 b1 83 05 84 09
40 67 21 d1 f0 00 55 05 75 10 95 01 27 ff ff 00 00 b1 83 09 30 95 01 b1 83 05 84 09 02 a1 02 05
85 09 d0 09 44 09 45 09 42 09 61 09 d1 09 69 65 00 55 00 25 01 75 01 95 07 b1 83 95 01 b1 a3 c0
05 84 09 57 85 09 75 20 15 ff 27 ff ff ff 7f 66 01 10 b1 82 09 56 85 0a b1 82 85 02 75 08 95 01
81 83 05 85 09 66 15 00 25 64 75 08 95 01 81 a3 09 68 66 01 10 55 00 75 20 95 01 15 00 27 ff ff
ff 7f 81 83 85 06 75 08 95 20 81 83 c0 c0
```

## Sources

[1] https://github.com/networkupstools/nut/blob/89fca354f3dcbe99c9180e1ddb3ba1c3fea83dd5/drivers/idowell-hid.c — NUT drivers/idowell-hid.c (iDowell HID 0.24)
[2] https://github.com/networkupstools/nut/issues/3015 — NUT issue #3015: GoldenMate LiFePO4 UPS, 075d:0300
[3] https://github.com/user-attachments/files/22890401/usbhid-git-debug-full.log — usbhid-ups -DDDDDD debug log, GoldenMate 1500VA 075d:0300 (270-byte descriptor)
[4] https://github.com/networkupstools/nut/issues/3501 — NUT issue #3501: GoldenMate 06da:ffff (lsusb, HID objects)
[5] https://github.com/networkupstools/nut/pull/3502 — NUT PR #3502: idowell-hid add 06da:ffff
[6] https://github.com/networkupstools/nut/pull/3555 — NUT PR #3555: idowell-hid LogMax fix, Windows 11 test, raw report decode
[7] https://github.com/networkupstools/nut/pull/3726 — NUT PR #3726: fix Usage Page of Good/ShutdownImminent flags
[8] https://github.com/networkupstools/nut/blob/89fca354f3dcbe99c9180e1ddb3ba1c3fea83dd5/data/driver.list.in — NUT data/driver.list.in (HCL source)
[9] https://github.com/networkupstools/nut/blob/89fca354f3dcbe99c9180e1ddb3ba1c3fea83dd5/docs/man/usbhid-ups.txt — NUT usbhid-ups(8) man page source
[10] https://github.com/networkupstools/nut/blob/89fca354f3dcbe99c9180e1ddb3ba1c3fea83dd5/docs/man/ups.conf.txt — NUT ups.conf(5) man page source
[11] https://github.com/networkupstools/nut/blob/89fca354f3dcbe99c9180e1ddb3ba1c3fea83dd5/docs/man/nutdrv_qx.txt — NUT nutdrv_qx(8) man page source
[12] https://github.com/networkupstools/nut/blob/89fca354f3dcbe99c9180e1ddb3ba1c3fea83dd5/drivers/microdowell-hid.c — NUT drivers/microdowell-hid.c (075d:0201)
[13] https://github.com/networkupstools/nut/blob/89fca354f3dcbe99c9180e1ddb3ba1c3fea83dd5/drivers/libusb1.c — NUT drivers/libusb1.c (GET_REPORT implementation)
[14] https://github.com/networkupstools/nut/blob/89fca354f3dcbe99c9180e1ddb3ba1c3fea83dd5/drivers/usbhid-ups.h — NUT drivers/usbhid-ups.h (DEFAULT_POLLFREQ)
[15] https://github.com/networkupstools/nut/blob/89fca354f3dcbe99c9180e1ddb3ba1c3fea83dd5/NEWS.adoc — NUT NEWS.adoc
[16] https://github.com/networkupstools/nut/blob/89fca354f3dcbe99c9180e1ddb3ba1c3fea83dd5/drivers/libwinhid.c — NUT drivers/libwinhid.c (native Windows HID backend)
[17] https://github.com/networkupstools/nut/pull/3335 — NUT PR #3335: experimental libwinhid backend
[18] https://github.com/networkupstools/nut/issues/3717 — NUT issue #3717: winhid wrong boolean values, APC on Windows 11
[19] https://github.com/networkupstools/nut/pull/3723 — NUT PR #3723: winhid layout selection + feature writes
[20] https://github.com/networkupstools/nut/wiki/NUT-for-Windows — NUT wiki: NUT for Windows
[21] https://github.com/networkupstools/nut/issues/1690 — NUT #1690 comment: Windows built-in HID battery driver vs libusb, Zadig
[22] https://learn.microsoft.com/en-us/windows-hardware/drivers/hid/top-level-collections-opened-by-windows-for-system-use — Microsoft: Top-level collections opened by Windows for system use
[23] https://learn.microsoft.com/en-us/windows-hardware/drivers/hid/hid-architecture — Microsoft: HID architecture
[24] https://learn.microsoft.com/en-us/windows-hardware/drivers/hid/obtaining-hid-reports — Microsoft: Obtaining HID reports
[25] https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/hidsdi/nf-hidsdi-hidd_getfeature — Microsoft: HidD_GetFeature
[26] https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/hidsdi/nf-hidsdi-hidd_getinputreport — Microsoft: HidD_GetInputReport
[27] https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/hidsdi/nf-hidsdi-hidd_setnuminputbuffers — Microsoft: HidD_SetNumInputBuffers
[28] https://github.com/n3rd-bugs/UpsTray/blob/2d0535a9c4eaf1b7b6005400483507f53a779c94/README.md — UpsTray README
[29] https://github.com/n3rd-bugs/UpsTray/blob/2d0535a9c4eaf1b7b6005400483507f53a779c94/src/upstray/winhid.py — UpsTray winhid.py
[30] https://github.com/Alexxfromgit/UPS-BMC/blob/946ecb0eb23a44b3d01969b77a91e58baedfdfae/README.md — UPS-BMC README
[31] https://github.com/gmy77/ups-monitor/blob/23386c554cca3b27707c35ad048022449aa15e68/src/hid.rs — gmy77/ups-monitor hid.rs
[32] https://github.com/Vikquick/ups-status-widget/blob/babc0455b837052f64ee505b0a1e73caca52ffbd/src/Program.cs — Vikquick/ups-status-widget Program.cs
[33] https://github.com/davidacampos/goldenmate-ups-interface — davidacampos/goldenmate-ups-interface
[34] https://github.com/seschis/goldenmate-re-work — seschis/goldenmate-re-work (BMS reverse engineering)
[35] https://github.com/CuriousTech/GoldenChute — CuriousTech/GoldenChute
[36] https://sourceforge.net/p/apcupsd/svn/HEAD/tree/trunk/doc/manual/manual.rst?format=raw — apcupsd manual source (Windows USB Configuration)
[37] https://raw.githubusercontent.com/torvalds/linux/master/drivers/hid/hid-quirks.c — Linux drivers/hid/hid-quirks.c
[38] http://www.linux-usb.org/usb.ids — linux-usb.org usb.ids
[39] https://alioth-lists.debian.net/pipermail/nut-upsuser/2011-January/006544.html — nut-upsuser 2011-01: iDowell iBox 075d:0300
[40] https://github.com/networkupstools/nut/blob/89fca354f3dcbe99c9180e1ddb3ba1c3fea83dd5/scripts/upower/95-upower-hid.hwdb — NUT scripts/upower/95-upower-hid.hwdb
[41] https://github.com/networkupstools/nut/blob/89fca354f3dcbe99c9180e1ddb3ba1c3fea83dd5/drivers/libhid.c — NUT drivers/libhid.c (report buffer ageing)
[42] https://github.com/networkupstools/nut/blob/89fca354f3dcbe99c9180e1ddb3ba1c3fea83dd5/drivers/usbhid-ups.c — NUT drivers/usbhid-ups.c (poll loop)
