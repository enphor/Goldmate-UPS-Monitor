using UpsWatch.Core;

namespace UpsWatch.Core.Tests;

/// <summary>Fake monotonic clock. Start values are arbitrary but stable.</summary>
public sealed class FakeClock : IClock
{
    public FakeClock(long startMs = 0, DateTime? utc = null)
    {
        NowMs = startMs;
        UtcBase = utc ?? new DateTime(2026, 11, 23, 12, 0, 0, DateTimeKind.Utc);
        UtcNowMs = startMs; // UtcNow tracks NowMs 1:1 in tests
        BaseMs = startMs;
    }
    public long NowMs { get; private set; }
    public DateTime UtcNow => UtcBase.AddMilliseconds(UtcNowMs - BaseMs);
    private DateTime UtcBase; private long UtcNowMs; private long BaseMs;

    public void Advance(long ms) { NowMs += ms; UtcNowMs += ms; }

    /// <summary>Move wall clock independently (simulates process restart: monotonic
    /// clock resets to 0 but wall time has passed).</summary>
    public void RestartKeepWall(long newMonoStartMs, long elapsedWallMs)
    {
        NowMs = newMonoStartMs;
        UtcNowMs += elapsedWallMs;
    }
}

public sealed record ArmCall(long AtMs, int Seconds, string Reason, bool Force);

public sealed class RecordingExecutor : IShutdownExecutor
{
    public List<ArmCall> Arms { get; } = new();
    public int AbortCount { get; private set; }
    public IClock? Clock { get; set; }
    public void ArmShutdown(int seconds, string reason, bool force) =>
        Arms.Add(new ArmCall(Clock?.NowMs ?? 0, seconds, reason, force));
    public void Abort() => AbortCount++;
}

public sealed class MemStore : IStateStore
{
    public PersistedState? State { get; set; }
    public PersistedState? Load() => State;
    public void Save(PersistedState state) => State = state;
}

public static class Harness
{
    /// <summary>Drives the engine in 1-second steps: tick, then feed a benign
    /// snapshot. Returns a recorder + engine for assertions.</summary>
    public static (ShutdownEngine eng, RecordingExecutor exec, FakeClock clock, List<EngineEvent> events)
        New(EngineSettings? cfg = null)
    {
        cfg ??= new EngineSettings();
        var clock = new FakeClock();
        var exec = new RecordingExecutor { Clock = clock };
        var eng = new ShutdownEngine(cfg, clock, exec);
        var events = new List<EngineEvent>();
        eng.Changed += e => events.Add(e);
        return (eng, exec, clock, events);
    }

    public static PowerSnapshot Snap(bool onBattery, int? pct = null, bool? commsLost = false,
        bool? shutdownImminent = false, bool? critical = false) =>
        new PowerSnapshot
        {
            OnBattery = onBattery, BatteryPercent = pct, CommsLost = commsLost,
            ShutdownImminent = shutdownImminent, SystemCritical = critical,
        };

    /// <summary>Runs n simulated seconds: advance 1 s, tick, feed the snapshot.</summary>
    public static void Run(ShutdownEngine eng, FakeClock clock, PowerSnapshot snap, int seconds)
    {
        for (int i = 0; i < seconds; i++)
        {
            clock.Advance(1000);
            eng.Tick();
            eng.Feed(snap with { TimestampMs = clock.NowMs });
        }
    }
}
