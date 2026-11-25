using UpsWatch.Core;

namespace UpsWatch.App;

/// <summary>Merges OS power status (ground truth for AC/battery, since
/// battery.sys binds the UPS) with the direct HID telemetry. Invalid values
/// become null — never 0. Runs on the UI thread at 1 Hz.</summary>
internal sealed class Arbiter(IClock clock, HidPoller poller)
{
    public PowerSnapshot Build()
    {
        bool osOk = Win32.GetSystemPowerStatus(out var s);
        var (hid, _, lost) = poller.State;

        bool? onBattery = !osOk
            ? (hid != null ? !hid.AcPresent : (bool?)null)
            : s.ACLineStatus == 0 ? true
            : s.ACLineStatus == 1 ? false
            : (hid != null ? !hid.AcPresent : (bool?)null); // 255 = unknown

        poller.SetBatteryHint(onBattery == true);

        int? osPct = s.BatteryLifePercent is >= 0 and <= 100 ? s.BatteryLifePercent : null;
        int? pct = hid?.RemainingPctValid ?? osPct;   // prefer the direct UPS reading

        return new PowerSnapshot
        {
            OnBattery = onBattery,
            BatteryPercent = pct,
            ShutdownImminent = hid?.ShutdownImminent,
            SystemCritical = osOk ? (s.BatteryFlag & 8) != 0 : (bool?)null,
            CommsLost = lost,
            TimestampMs = clock.NowMs,
        };
    }
}

internal sealed class SystemClock : IClock
{
    public long NowMs => Environment.TickCount64;
    public DateTime UtcNow => DateTime.UtcNow;
}
