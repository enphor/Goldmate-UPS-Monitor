UpsWatch v0.2.0 - USB UPS monitor & auto-shutdown for Windows 11
==================================================================

NEW in v0.2.0 - FULL UI REDESIGN (left-click the tray icon)
-----------------------------------------------------------
- RESIZABLE window (min 760x520), no more clipped text.
- Header bar: drawn battery glyph (reflects level/charging/link),
  Postpone and SETTINGS GEAR icon buttons (tooltips on all).
- MONITOR page:
    * POWER card: big state readout (MAINS OK / ON BATTERY /
      AC RESTORED - HOLDING), reason line, huge monospace
      SHUTDOWN-IN countdown (green >2 min, amber <2 min, red <60 s),
      postpone status.
    * BATTERY card: capsule gauge (green/amber/red by level, charge
      bolt while charging), battery %, runtime left (while
      discharging).
    * USB link health + UPS flags tiles (wrap on resize, never cut).
    * EVENT LOG: live tail of upswatch.log (last 300 lines, colored:
      red = shutdown/emergency, green = restored/cancelled),
      auto-scrolls, 'Open log file' button. The log card grows and
      shrinks with the window.
- SETTINGS page (gear icon or back arrow):
    * POWER & TIMING card: shutdown delay, warning lead, AC-loss
      debounce, post-restore hold window.
    * BATTERY & POSTPONE card: low-battery %, emergency floor %,
      postpone step, postpone max uses.
    * MODE card: time countdown, low-battery fast countdown, dry run,
      force-close apps, start with Windows.
    * 'Save & apply' takes effect IMMEDIATELY and persists;
      'Revert to current' discards unsaved edits. Values are
      range-checked and corrected (never silently dropped).

PREVIOUS
--------
v0.1.6  First dark-theme pass of the status window.
v0.1.5  Status window added (left-click tray icon), postpone
        gray-out reasons, tray 'Open status window' menu item.
v0.1.4  Exit now truly terminates (was leaving a background process).
        AC transitions react instantly (power broadcasts now received).
v0.1.3  Post-restore tooltip reads "AC restored - holding countdown".
v0.1.2  Stale saved countdowns can no longer force instant shutdown.
v0.1.1  Latched Windows critical-battery flag can no longer trigger
        shutdown while on AC. "UPS shutdown imminent" fires always.

Monitors your GoldenMate/iDowell UPS (VID_075D PID_0300) over USB HID.
Protocol verified against YOUR unit (Feature Report 0x01).

INSTALL
-------
1. Tray -> Exit, replace UpsWatch.exe (settings/log in %APPDATA%\UpsWatch
   are kept).
2. Double-click UpsWatch.exe -> battery icon in the tray.

HOW THE SHUTDOWN LOGIC WORKS (real mode)
----------------------------------------
- AC loss: 10 s blip immunity, then a 5-min countdown (configurable).
- Postpone (+5 min, up to 2x) while the time countdown is running.
  NOT available on AC (nothing pending) and NOT for level-based
  emergency countdowns (battery already low - time is not yours to buy).
- 90 s before deadline: warning + Windows OS-owned shutdown timer ARMED
  (dead-man: even if UpsWatch crashes the PC still shuts down).
- Battery <= 40 % (2 samples): 30 s. Battery <= 5 %: 10 s. Battery only.
- UPS says "shutdown imminent": 10 s emergency (any power state).
- AC restored before commit -> cancelled (incl. the OS timer). Then a
  2-min hold window: another outage resumes the original countdown.
- Reboot during an outage: countdown re-adopted (saved state < 15 min).
- USB link lost on battery: 60 s grace, then fallback + time shutdown.

STATUS LINE MEANINGS (tray tooltip)
-----------------------------------
- "Mains OK"                                   ... normal.
- "AC restored - holding countdown | hold ends in 1:52"
      ... power returned; 2-min memory of the outage; NO shutdown can
          happen on AC; expires back to plain "Mains OK".
- "ON BATTERY | shutdown in 4:12"              ... countdown is live.

SETTINGS: in-app gear icon, or %APPDATA%\UpsWatch\settings.json
LOG:      %APPDATA%\UpsWatch\upswatch.log (also in-app EVENT LOG)
UNINSTALL: uncheck "Start with Windows", Exit, delete app folder +
%APPDATA%\UpsWatch.
