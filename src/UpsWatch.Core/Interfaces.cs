namespace UpsWatch.Core;

/// <summary>Monotonic time source; faked in tests.</summary>
public interface IClock
{
    long NowMs { get; }          // monotonic milliseconds (TickCount64 semantics)
    DateTime UtcNow { get; }     // wall clock, only for persistence timestamps
}

/// <summary>
/// Merged power state produced by the arbiter (OS ground truth + HID, before
/// the engine sees it). Null fields mean "unknown/invalid", never 0.
/// </summary>
public sealed record PowerSnapshot
{
    public bool? OnBattery { get; init; }
    public int? BatteryPercent { get; init; }          // valid 0..100 only; invalid → null
    public bool? ShutdownImminent { get; init; }       // HID remapped status bit
    public bool? SystemCritical { get; init; }         // OS critical battery flag
    public bool? CommsLost { get; init; }              // HID link state
    public long TimestampMs { get; init; }
}

/// <summary>OS shutdown side. Implementations must be idempotent.</summary>
public interface IShutdownExecutor
{
    /// <summary>Arm the OS timer: shutdown in <paramref name="seconds"/>.</summary>
    void ArmShutdown(int seconds, string reason, bool force);
    void Abort();
}

/// <summary>Minimal persistence so an app restart mid-outage keeps the origin.</summary>
public interface IStateStore
{
    PersistedState? Load();
    void Save(PersistedState state);
}

public sealed record PersistedState
{
    public DateTime? BatteryOriginUtc { get; init; }   // null = episode over
    public int PostponeCount { get; init; }
    public string Mode { get; init; } = "";
    public DateTime SavedUtc { get; init; }
}
