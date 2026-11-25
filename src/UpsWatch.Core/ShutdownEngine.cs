namespace UpsWatch.Core;

public enum EngineMode { OnAc = 0, AcHold = 1, Debounce = 2, Notice = 3, Lead = 4, FastPath = 5, HardFloor = 6, Committed = 7 }

public sealed record EngineEvent(string Kind, EngineMode Mode, string Reason, long TimestampMs);

/// <summary>
/// Shutdown policy state machine: OnAc → Debounce → Notice → Lead → FastPath →
/// HardFloor → Committed, plus AcHold (restore window). All timing via injected
/// monotonic IClock; every §1 product rule lives here. Feed() takes arbiter
/// snapshots (invalid values pre-nulled); Tick() drives time-based transitions.
/// </summary>
public sealed class ShutdownEngine
{
    private readonly EngineSettings _cfg;
    private readonly IClock _clock;
    private readonly IShutdownExecutor _exec;
    private readonly IStateStore? _store;

    private long? _originMs;          // battery episode start (monotonic)
    private long? _debounceAt;
    private long? _acHoldAt;
    private long? _timeDeadlineMs;    // time-trigger deadline incl. postpones
    private long? _fastDeadlineMs;    // FastPath/HardFloor due time
    private long? _commsLostSince;
    private int _postponeCount;
    private int _lowStreak;
    private bool _onBattery;
    private bool _armed;              // OS timer currently armed (or would-be if dry-run)
    private readonly List<(long ts, int pct)> _pctHist = new();
    private PersistedState? _restored;

    public EngineMode Mode { get; private set; } = EngineMode.OnAc;
    public string LastReason { get; private set; } = "";
    public bool Armed => _armed;
    public int PostponesUsed => _postponeCount;
    public event Action<EngineEvent>? Changed;

    public ShutdownEngine(EngineSettings cfg, IClock clock, IShutdownExecutor exec, IStateStore? store = null)
    {
        _cfg = cfg; _clock = clock; _exec = exec; _store = store;
        _restored = store?.Load();
        if (_restored != null) _postponeCount = _restored.PostponeCount;
    }

    public bool CanPostpone =>
        !string.IsNullOrEmpty(LastReason) && Mode is EngineMode.Notice or EngineMode.Lead
        && _timeDeadlineMs.HasValue && _postponeCount < _cfg.PostponeMaxCount;

    public long? DueMs => _fastDeadlineMs ?? _timeDeadlineMs;

    /// <summary>AcHold only: ms left in the credit window during which a new
    /// outage resumes the ORIGINAL deadline. Null in every other mode.</summary>
    public long? HoldRemainingMs => Mode == EngineMode.AcHold && _acHoldAt is long ah
        ? Math.Max(0, _cfg.AcRestoreResetS * 1000L - (_clock.NowMs - ah))
        : null;

    /// <summary>Postpone the TIME trigger by PostponeStepMin. Rejected during
    /// FastPath/HardFloor (level-based countdowns are unpostponable).</summary>
    public bool Postpone()
    {
        if (!CanPostpone || _timeDeadlineMs == null) return false;
        _postponeOffsetMs += _cfg.PostponeStepMin * 60_000; // must move with the deadline —
        _timeDeadlineMs += _cfg.PostponeStepMin * 60_000L;  // RecomputeTimeDeadline rebuilds from the offset
        _postponeCount++;
        if (Mode == EngineMode.Lead && _armed)
            Arm((int)Math.Max(1, (_timeDeadlineMs.Value - _clock.NowMs) / 1000), LastReason); // re-arm
        Emit("postpone");
        Persist();
        return true;
    }

    /// <summary>Arbiter input. Null fields are 'unknown/invalid' and never act as 0.</summary>
    public void Feed(PowerSnapshot s)
    {
        bool wasOnBattery = _onBattery;

        if (s.CommsLost == true) _commsLostSince ??= s.TimestampMs;
        else if (s.CommsLost == false) _commsLostSince = null;

        if (s.OnBattery.HasValue) OnBatteryEdge(s.OnBattery.Value, wasOnBattery, s.TimestampMs);

        if (s.ShutdownImminent == true) HardFloor("UPS shutdown imminent", s.TimestampMs);
        // battery.sys LATCHES the critical flag after discharge and keeps it set
        // on AC for a long time: only trust it while actually on battery.
        if (s.SystemCritical == true && _onBattery && Mode < EngineMode.HardFloor)
            HardFloor("OS critical battery", s.TimestampMs);

        if (s.BatteryPercent is int pct) PercentSample(pct, s.TimestampMs, _onBattery);

        if (_onBattery) EvaluateBattery(s.TimestampMs);
        Persist();
    }

    private void OnBatteryEdge(bool onBattery, bool was, long now)
    {
        _onBattery = onBattery;
        if (!onBattery)
        {
            if (was && Mode >= EngineMode.Debounce && Mode < EngineMode.Committed)
            {
                // blip test must use elapsed-since-origin, NOT Mode == Debounce:
                // EvaluateBattery already promotes Debounce→Notice within the same Feed.
                if (_debounceAt != null && now - _debounceAt.Value < _cfg.AcLossDebounceS * 1000L)
                {
                    // blip inside the debounce window: no episode, no events beyond mode
                    _originMs = null; _timeDeadlineMs = null; _postponeCount = 0; _postponeOffsetMs = 0;
                    _debounceAt = null;
                    SetMode(EngineMode.OnAc, "ac restored (blip)", now);
                }
                else
                {
                    if (_armed) { if (!_cfg.DryRun) _exec.Abort(); _armed = false; Emit("abort"); }
                    _acHoldAt = now;
                    _fastDeadlineMs = null; _lowStreak = 0;
                    SetMode(EngineMode.AcHold, "ac restored", now);
                }
            }
            return;
        }

        // on battery now
        if (was) return;
        _fastDeadlineMs = null;

        // restart-mid-outage: adopt the persisted origin instead of starting a new episode
        if (_restored?.BatteryOriginUtc is DateTime ro)
        {
            double ageMs = (_clock.UtcNow - ro).TotalMilliseconds;
            double gapMs = Math.Abs((_clock.UtcNow - _restored.SavedUtc).TotalMilliseconds);
            // Adoption is only trustworthy right after a RESTART: the persisted snapshot
            // must be fresh. A saved AcHold episode keeps its continuation right only
            // within AcRestoreResetS of its save. (Field bug: 37-min-old Committed state
            // from a closed episode forced instant shutdown on the next battery blip.)
            double gapLimitS = _restored.Mode == nameof(EngineMode.AcHold)
                ? _cfg.AcRestoreResetS : _cfg.RestoreMaxGapMin * 60L;
            _restored = null;
            if (ageMs >= 0 && gapMs <= gapLimitS * 1000L)
            {
                _originMs = now - (long)ageMs;
                _postponeOffsetApply();
                RecomputeTimeDeadline(now);
                EvaluateBattery(now);
                Emit("resume-restored");
                return;
            }
        }

        if (_originMs == null) // fresh episode (or AC returned > reset window)
        {
            _originMs = now;
            _postponeCount = _restored == null ? _postponeCount : 0;
            _acHoldAt = null;
            _debounceAt = now;
            SetMode(EngineMode.Debounce, "on battery", now);
            return;
        }
        // return within the AcHold credit window → resume, no re-debounce
        _acHoldAt = null;
        RecomputeTimeDeadline(now);
        EvaluateBattery(now);
        Emit("resume");
    }

    private int _postponeOffsetMs;
    private void _postponeOffsetApply() => _postponeOffsetMs = _postponeCount * _cfg.PostponeStepMin * 60_000;

    private void PercentSample(int pct, long now, bool onBattery)
    {
        _pctHist.Add((now, pct));
        _pctHist.RemoveAll(r => now - r.ts > 90_000);

        // Level triggers (low/floor/cliff) apply only while on battery: a charging
        // pack legitimately reads low right after AC returns and jitters while topping up.
        if (!onBattery) { _lowStreak = 0; return; }

        if (_cfg.LowBatteryEnabled)
            _lowStreak = pct <= _cfg.LowBatteryPct ? _lowStreak + 1 : 0;
        else _lowStreak = 0;

        if (pct <= _cfg.HardFloorPct && Mode < EngineMode.HardFloor)
            HardFloor($"battery at hard floor ({pct}%)", now);

        // Cliff: ≥15 pts lost across ≥3 consecutive non-increasing valid readings within 60 s.
        var win = _pctHist.Where(r => now - r.ts <= 60_000).ToList();
        if (win.Count >= 3 && win[0].pct - pct >= 15)
        {
            bool monotone = true;
            for (int i = 1; i < win.Count; i++)
                if (win[i].pct - win[i - 1].pct > 2) { monotone = false; break; }
            if (monotone && Mode < EngineMode.HardFloor)
                HardFloor($"battery cliff ({win[0].pct}%→{pct}% in 60 s)", now);
        }
    }

    private void HardFloor(string reason, long now)
    {
        if (Mode >= EngineMode.HardFloor) return;
        LastReason = reason;
        _fastDeadlineMs = now + 10_000;
        SetMode(EngineMode.HardFloor, reason, now);
        Arm(10, reason);
    }

    private void RecomputeTimeDeadline(long now)
    {
        if (!_cfg.TimeTriggerEnabled || _originMs == null) { _timeDeadlineMs = null; return; }
        _timeDeadlineMs = _originMs.Value + _cfg.ShutdownDelayMin * 60_000L + _postponeOffsetMs;
    }

    private void EvaluateBattery(long now)
    {
        if (Mode >= EngineMode.Committed) return;

        // comms-lost on battery → FastPath after grace (time trigger can't be trusted? no —
        // OS keeps counting regardless; this only fires when the OS/HID link is gone too)
        if (_commsLostSince is long lost && Mode < EngineMode.FastPath &&
            now - lost >= _cfg.CommsLostGraceS * 1000L)
        {
            LastReason = "UPS link lost while on battery";
            _fastDeadlineMs = now + 30_000;
            SetMode(EngineMode.FastPath, LastReason, now);
            Arm(30, LastReason);
        }

        // level trigger → FastPath (unpostponable), 30 s countdown
        if (_cfg.LowBatteryEnabled && _lowStreak >= 2 && Mode < EngineMode.FastPath)
        {
            LastReason = $"low battery (≤{_cfg.LowBatteryPct}%)";
            _fastDeadlineMs = now + 30_000;
            SetMode(EngineMode.FastPath, LastReason, now);
            Arm(30, LastReason);
        }

        if (Mode >= EngineMode.FastPath) return; // HardFloor/FastPath keep their own deadlines

        RecomputeTimeDeadline(now);
        if (_timeDeadlineMs is long dl)
        {
            if (now >= dl)
            {
                LastReason = $"on battery ≥{_cfg.ShutdownDelayMin} min";
                SetMode(EngineMode.Committed, LastReason, now);
                if (!_armed) Arm(1, LastReason);
            }
            else if (dl - now <= _cfg.NotifyLeadS * 1000L)
            {
                if (Mode < EngineMode.Lead)
                {
                    LastReason = $"on battery ≥{_cfg.ShutdownDelayMin} min";
                    SetMode(EngineMode.Lead, LastReason, now);
                    Arm((int)Math.Max(1, (dl - now) / 1000), LastReason);
                }
            }
            else if (Mode < EngineMode.Notice)
                SetMode(EngineMode.Notice, LastReason = $"on battery ≥{_cfg.ShutdownDelayMin} min", now);
            else Mode = EngineMode.Notice;
        }
        else if (Mode == EngineMode.Debounce || Mode == EngineMode.Lead)
            SetMode(EngineMode.Notice, "on battery (time trigger off)", now);
    }

    /// <summary>Time-based transitions; call at least once per second.</summary>
    public void Tick()
    {
        long now = _clock.NowMs;

        if (Mode == EngineMode.Debounce && _debounceAt is long db && now - db >= _cfg.AcLossDebounceS * 1000L)
        {
            _debounceAt = null;
            RecomputeTimeDeadline(now);
            EvaluateBattery(now);
            if (Mode == EngineMode.Debounce) SetMode(EngineMode.Notice, LastReason = "on battery", now);
        }
        else if (Mode == EngineMode.AcHold && _acHoldAt is long ah && now - ah >= _cfg.AcRestoreResetS * 1000L)
        {
            // stable AC: episode credit expires
            _originMs = null; _timeDeadlineMs = null; _postponeCount = 0; _postponeOffsetMs = 0;
            _acHoldAt = null;
            SetMode(EngineMode.OnAc, "ac stable, episode closed", now);
        }
        else if (_onBattery) EvaluateBattery(now);

        // due?
        if (_fastDeadlineMs is long fd && now >= fd && Mode < EngineMode.Committed)
        {
            SetMode(EngineMode.Committed, LastReason, now);
        }
        else if (_timeDeadlineMs is long td && now >= td && Mode is EngineMode.Notice or EngineMode.Lead)
        {
            SetMode(EngineMode.Committed, LastReason, now);
            if (!_armed) Arm(1, LastReason);
        }
        Persist();
    }

    private void Arm(int seconds, string reason)
    {
        if (_cfg.DryRun) { Emit("would-shutdown"); _armed = true; return; }
        _exec.ArmShutdown(Math.Max(1, seconds), reason, _cfg.ForceCloseApps);
        _armed = true;
        Emit("armed");
    }

    private void SetMode(EngineMode m, string reason, long now)
    {
        if (Mode == m) return;
        Mode = m; LastReason = reason;
        Emit("mode");
    }

    private void Emit(string kind) =>
        Changed?.Invoke(new EngineEvent(kind, Mode, LastReason, _clock.NowMs));

    private void Persist()
    {
        if (_store == null) return;
        DateTime? originUtc = _originMs == null || Mode == EngineMode.OnAc
            ? null
            : _clock.UtcNow.AddMilliseconds(_originMs.Value - _clock.NowMs);
        _store.Save(new PersistedState
        {
            BatteryOriginUtc = originUtc,
            PostponeCount = _postponeCount,
            Mode = Mode.ToString(),
            SavedUtc = _clock.UtcNow,
        });
    }
}
