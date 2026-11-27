using UpsWatch.Core;

namespace UpsWatch.Core.Tests;

/// <summary>
/// INPUT 0x06 ASCII-frame decoder checks against REAL captures from the
/// GoldenMate/iDowell UPS made by DeepProbe v3.1 on 2026-11-27 (run 153909).
/// Each frame is the 32-digit ASCII payload; the leading report-ID byte (0x06)
/// is prepended by Frame(). All values cross-verified against FEATURE 0x01 /
/// Win32_Battery in the capture analysis.
/// </summary>
public class InputReport06Tests
{
    private static byte[] Frame(string digits)
    {
        Assert.Equal(32, digits.Length);
        var b = new byte[33];
        b[0] = InputReport06.ReportId;
        for (int i = 0; i < 32; i++) b[1 + i] = (byte)digits[i];
        return b;
    }

    // On battery ~60 s: 6.7 A discharge, inverter output 119.3 VAC, 98.0 %,
    // mode 00 (on-battery), pack 21.9320 V, inverter running.
    private const string OnBattery = "00670900119309800021932010000000";
    // On mains: current sentinel 9999, line/bypass output 121.6 VAC, 98.5 %,
    // mode 99 (on-AC), pack 21.9320 V, inverter off.
    private const string OnMains = "99990900121609859921932000000000";
    // Transition sample right after the plug event: mode flag 01.
    private const string Transition = "00580900121109860121932000000000";

    [Fact]
    public void Decode_OnBattery_CapturedFrame()
    {
        var s = InputReport06.Decode(Frame(OnBattery));
        Assert.NotNull(s);
        Assert.Equal(6.7, s!.BatteryCurrentA!.Value, 1);
        Assert.Equal(119.3, s.OutputVoltsAc, 1);
        Assert.Equal(98.0, s.BatteryPct, 1);
        Assert.Equal("00", s.ModeFlag);
        Assert.True(s.OnBattery);
        Assert.Equal(21.9320, s.BatteryVolts, 4);
        Assert.True(s.InverterRunning);
        // load ≈ 6.7 A × 21.932 V ≈ 147 W (matches ~150 W bench load)
        Assert.NotNull(s.LoadWatts);
        Assert.InRange(s.LoadWatts!.Value, 140, 155);
    }

    [Fact]
    public void Decode_OnMains_CurrentSentinelNulled()
    {
        var s = InputReport06.Decode(Frame(OnMains));
        Assert.NotNull(s);
        Assert.Null(s!.BatteryCurrentA);     // 9999 = not discharging
        Assert.Null(s.LoadWatts);
        Assert.Equal(121.6, s.OutputVoltsAc, 1);
        Assert.Equal(98.5, s.BatteryPct, 1);
        Assert.True(s.OnAc);
        Assert.Equal(21.9320, s.BatteryVolts, 4);
        Assert.False(s.InverterRunning);
    }

    [Fact]
    public void Decode_TransitionFlag()
    {
        var s = InputReport06.Decode(Frame(Transition));
        Assert.NotNull(s);
        Assert.Equal("01", s!.ModeFlag);
        Assert.False(s.OnBattery);
        Assert.False(s.OnAc);
        Assert.Equal(5.8, s.BatteryCurrentA!.Value, 1);
    }

    [Fact]
    public void Decode_RejectsNonDigitsAndWrongId()
    {
        Assert.Null(InputReport06.Decode(Frame("00670900 19309800021932010000000"))); // space at [8]
        var bad = Frame(OnBattery);
        bad[0] = 0x02;
        Assert.Null(InputReport06.Decode(bad));
        Assert.Null(InputReport06.Decode(bad[..20]));    // short report
    }
}
