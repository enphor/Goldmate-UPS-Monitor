namespace UpsWatch.Core;

/// <summary>
/// Decoder for INPUT report 0x06 of the GoldenMate/iDowell BMS
/// (VID_075D PID_0300): 33 bytes = report ID + 32 ASCII decimal digits.
/// The descriptor flags this block "constant, usage-less" (NUT skips it as
/// padding) but it answers HidD_GetInputReport with LIVE analog telemetry.
/// Layout mapped and cross-verified against FEATURE 0x01 on real hardware
/// (DeepProbe v3.2, 2026-11-27, full unplug/replug cycle):
///   [0..3]   battery current ×10 A while discharging; 9999 = not discharging
///   [4..7]   constant "0900"
///   [8..11]  OUTPUT voltage ×10 VAC (simulated inverter output on battery,
///            line/bypass voltage on AC)
///   [12..15] battery % ×10 (matches Win32_Battery to 0.1 %)
///   [16..17] mode flag: "00" on-battery, "99" on-AC, "01" transition
///   [18..23] battery voltage ×10000 (matches FEATURE 0x01 centivolt raw)
///   [24..27] inverter: 1000 = running, 0000 = off
///   [28..31] constant "0000"
/// Offsets INCLUDE the leading report-ID byte (f[0] == 0x06).
/// </summary>
public static class InputReport06
{
    public const int Size = 33;
    public const byte ReportId = 0x06;

    public sealed record Snapshot(
        bool Present,
        double? BatteryCurrentA,   // null while not discharging (9999 sentinel)
        double OutputVoltsAc,
        double BatteryPct,         // 0.1 % resolution
        string ModeFlag,           // raw two digits: "00" / "99" / "01"
        double BatteryVolts,       // 0.0001 V resolution
        bool InverterRunning)
    {
        public bool OnBattery => ModeFlag == "00";
        public bool OnAc => ModeFlag == "99";

        /// <summary>DC-side power draw ≈ V × A; only meaningful on battery.</summary>
        public double? LoadWatts =>
            BatteryCurrentA is double a && a > 0 ? a * BatteryVolts : null;
    }

    /// <summary>Returns null unless the report is 33 bytes with ID 0x06 and
    /// all 32 payload bytes are ASCII digits (firmware always sends digits).</summary>
    public static Snapshot? Decode(ReadOnlySpan<byte> report)
    {
        if (report.Length < Size || report[0] != ReportId) return null;

        Span<char> c = stackalloc char[32];
        for (int i = 0; i < 32; i++)
        {
            byte b = report[1 + i];
            if (b is < (byte)'0' or > (byte)'9') return null;
            c[i] = (char)b;
        }

        if (!int.TryParse(c[..4], out int cur)) return null;
        if (!int.TryParse(c[8..12], out int outV)) return null;
        if (!int.TryParse(c[12..16], out int pct)) return null;
        string flag = new(c[16..18]);
        if (!int.TryParse(c[18..24], out int batt)) return null;
        if (!int.TryParse(c[24..28], out int inv)) return null;

        return new Snapshot(
            Present: true,
            BatteryCurrentA: cur is >= 0 and < 9999 ? cur / 10.0 : null,
            OutputVoltsAc: outV / 10.0,
            BatteryPct: pct / 10.0,
            ModeFlag: flag,
            BatteryVolts: batt / 10000.0,
            InverterRunning: inv >= 1000);
    }
}
