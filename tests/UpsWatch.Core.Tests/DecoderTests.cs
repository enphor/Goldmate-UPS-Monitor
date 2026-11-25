using UpsWatch.Core;

namespace UpsWatch.Core.Tests;

/// <summary>
/// Decoder checks against REAL frames captured from the GoldenMate/iDowell UPS
/// (VID_075D PID_0300) by UpsProbe v7 on 2026-11-23 — source: the 'FEATURE 0x01:'
/// lines of UpsProbeReport_native-7.txt (mains capture + live on-battery pull).
/// Offsets include the leading report-id byte (f[0] == 0x01), 20-byte report.
/// </summary>
public class DecoderTests
{
    // [1.3s] on mains: pct=100, runtime placeholder 0x00092784=599940 s, status 0x31
    private const string MainsFrame = "0121010203040302646464842709007201DD0031";
    // [8.0s] on battery: pct=99,  bytes[11..14]=CC 24 00 00 → 0x000024CC = 9420 s = 157 min, status 0x34
    private const string Battery157Min = "0121010203040302646463CC2400007201DD0034";
    // [11.9s] on battery: pct=100, bytes[11..14]=1C 11 00 00 → 0x0000111C = 4380 s = 73 min, status 0x34
    private const string Battery73Min = "01210102030403026464641C1100007201DD0034";
    // [13.2s] on battery: pct=100, bytes[11..14]=94 11 00 00 → 0x00001194 = 4500 s = 75 min, status 0x34
    private const string Battery75Min = "0121010203040302646464941100007201DD0034";

    private static byte[] Hex(string s) => Convert.FromHexString(s);

    [Fact]
    public void Decode_Mains_CapturedFrame()
    {
        var snap = FeatureReport01.Decode(Hex(MainsFrame));
        Assert.NotNull(snap);
        Assert.Equal(0x31, snap!.StatusByte);
        Assert.True(snap.AcPresent);
        Assert.False(snap.Discharging);
        Assert.False(snap.Charging);
        Assert.False(snap.ShutdownImminent);
        Assert.True(snap.Good);                 // vendor bit4 remap
        Assert.True(snap.BatteryPresent);
        Assert.True(snap.Present);
        Assert.True(snap.Rechargeable);
        Assert.Equal(100, snap.RemainingPctValid);
        // On mains the vendor sends a runtime PLACEHOLDER (599940 s) — must be nulled,
        // only trustworthy while Discharging.
        Assert.Null(snap.RuntimeToEmptyWhileDischarging);
        Assert.Equal(599_940u, snap.RuntimeToEmptySec);
        Assert.Equal(370, snap.ConfigVoltageRaw);   // bytes[15..16] = 72 01 → 0x0172
        Assert.Equal(221, snap.VoltageRaw);          // bytes[17..18] = DD 00 → 0x00DD
    }

    [Theory]
    // expected runtime hand-computed from the little-endian u32 at bytes[11..14]
    [InlineData(Battery157Min, 9420u, 157, 99)]
    [InlineData(Battery73Min, 4380u, 73, 100)]
    [InlineData(Battery75Min, 4500u, 75, 100)]
    public void Decode_Battery_CapturedFrames(string hex, uint runtimeSec, int minutes, int pct)
    {
        var raw = Hex(hex);
        var snap = FeatureReport01.Decode(raw);
        Assert.NotNull(snap);
        Assert.Equal(0x34, snap!.StatusByte);
        Assert.True(snap.Discharging);
        Assert.False(snap.AcPresent);
        Assert.False(snap.ShutdownImminent);
        Assert.True(snap.BatteryPresent);

        // runtime == LE u32 at bytes[11..14], and == the whole minutes the probe logged
        Assert.Equal(runtimeSec, BitConverter.ToUInt32(raw, 11));
        Assert.Equal(runtimeSec, snap.RuntimeToEmptySec);
        Assert.Equal(runtimeSec, snap.RuntimeToEmptyWhileDischarging);
        Assert.Equal(runtimeSec, (uint)(minutes * 60));

        Assert.Equal(pct, snap.RemainingPctValid);
        Assert.InRange(snap.RemainingPctValid!.Value, 99, 100);
    }

    [Fact]
    public void Decode_Rejects_ShortFrame_Or_WrongReportId()
    {
        Assert.Null(FeatureReport01.Decode(Hex(MainsFrame)[..19]));   // 19 bytes < Size
        Assert.Null(FeatureReport01.Decode(ReadOnlySpan<byte>.Empty));
        var wrongId = Hex(MainsFrame);
        wrongId[0] = 0x02;                                            // not report 0x01
        Assert.Null(FeatureReport01.Decode(wrongId));
    }

    [Fact]
    public void DecodeDelay_Reads_LE_i32_After_ReportId()
    {
        // FEATURE 0x09 (DelayBeforeShutdown), 20-byte report carrying value 1
        var f09 = Hex("0901000000" + new string('0', 30));
        Assert.Equal(1, FeatureReport01.DecodeDelay(f09, 0x09));

        // FEATURE 0x0A (DelayBeforeStartup) carrying 0x00000101 = 257
        var f0A = Hex("0A01010000" + new string('0', 30));
        Assert.Equal(257, FeatureReport01.DecodeDelay(f0A, 0x0A));

        // zero is a valid delay
        Assert.Equal(0, FeatureReport01.DecodeDelay(Hex("0900000000"), 0x09));
    }

    [Fact]
    public void DecodeDelay_Rejects_WrongId_ShortFrame_Negative()
    {
        var f09 = Hex("0901000000" + new string('0', 30));
        Assert.Null(FeatureReport01.DecodeDelay(f09, 0x0A));              // wrong expected id
        Assert.Null(FeatureReport01.DecodeDelay(f09[..4], 0x09));         // < 5 bytes
        Assert.Null(FeatureReport01.DecodeDelay(Hex("09FFFFFFFF"), 0x09)); // -1 → null, never negative
    }
}
