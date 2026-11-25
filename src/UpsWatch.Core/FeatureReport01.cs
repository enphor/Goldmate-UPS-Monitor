namespace UpsWatch.Core;

/// <summary>
/// Decoder for FEATURE report 0x01 (20 bytes) of the GoldenMate/iDowell BMS
/// (VID_075D PID_0300, NUT idowell-hid 270-byte-descriptor variant).
/// Layout verified on real hardware 2026-11-23 (probe v7/v8: on-battery status
/// 0x31→0x34 transition, runtime 157→73 min while discharging, HidP caps match).
/// Offsets INCLUDE the leading report-ID byte (f[0] == 0x01).
/// </summary>
public static class FeatureReport01
{
    public const int Size = 20;
    public const byte ReportId = 0x01;

    public sealed record Snapshot(
        bool Present, bool Rechargeable, int CapacityMode,
        int DesignCapacity, int FullChargeCapacity, int RemainingPct,
        uint RuntimeToEmptySec, ushort ConfigVoltageRaw, ushort VoltageRaw,
        byte StatusByte)
    {
        public bool AcPresent => (StatusByte & 0x01) != 0;
        public bool Charging => (StatusByte & 0x02) != 0;
        public bool Discharging => (StatusByte & 0x04) != 0;
        public bool BelowRemainingCapacityLimit => (StatusByte & 0x08) != 0;
        /// <summary>NUT idowell remap: vendor reuses bit4 as 'Good' (0x84:0x61).</summary>
        public bool Good => (StatusByte & 0x10) != 0;
        public bool BatteryPresent => (StatusByte & 0x20) != 0;
        /// <summary>NUT idowell remap: bit6 'ShutdownImminent' (0x84:0x69).</summary>
        public bool ShutdownImminent => (StatusByte & 0x40) != 0;

        /// <summary>Runtime is a placeholder (e.g. 599940) while on mains —
        /// only trust it when Discharging. Verified on hardware.</summary>
        public uint? RuntimeToEmptyWhileDischarging => Discharging ? RuntimeToEmptySec : null;

        /// <summary>Percent is only meaningful with a present battery; sentinels nulled.</summary>
        public int? RemainingPctValid => BatteryPresent && RemainingPct is >= 0 and <= 100 ? RemainingPct : null;
    }

    public static Snapshot? Decode(ReadOnlySpan<byte> report)
    {
        if (report.Length < Size || report[0] != ReportId) return null;
        return new Snapshot(
            Present: (report[6] & 0x01) != 0,
            Rechargeable: (report[6] & 0x02) != 0,
            CapacityMode: report[7],
            DesignCapacity: report[8],
            FullChargeCapacity: report[9],
            RemainingPct: report[10],
            RuntimeToEmptySec: BitConverter.ToUInt32(report.Slice(11, 4)),
            ConfigVoltageRaw: BitConverter.ToUInt16(report.Slice(15, 2)),
            VoltageRaw: BitConverter.ToUInt16(report.Slice(17, 2)),
            StatusByte: report[19]);
    }

    /// <summary>DelayBeforeShutdown (FEATURE 0x09) / DelayBeforeStartup (0x0A):
    /// i32 LE seconds after the report-id byte. Read-only — NEVER write these
    /// (writing 0 to 0x09 powers off the UPS).</summary>
    public static int? DecodeDelay(ReadOnlySpan<byte> report, byte expectedId)
    {
        if (report.Length < 5 || report[0] != expectedId) return null;
        int v = BitConverter.ToInt32(report.Slice(1, 4));
        return v < 0 ? null : v;
    }
}
