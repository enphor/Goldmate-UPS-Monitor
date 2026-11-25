using UpsWatch.Core;

namespace UpsWatch.Core.Tests;

/// <summary>
/// M1 acceptance scenarios (product spec §M1) for <see cref="ShutdownEngine"/>.
/// Each episode is seeded by feeding the first snapshot directly at clock t=0 so
/// the origin is exactly 0 and deadline math is exact (Harness.Run's first feed
/// would land at t=1 s). Defaults: ShutdownDelayMin=5 (300 s), debounce 10 s,
/// AcRestoreResetS=120, NotifyLeadS=90, CommsLostGraceS=60, LowBatteryPct=40,
/// HardFloorPct=5, PostponeStepMin=5, PostponeMaxCount=2.
/// </summary>
public class EngineScenarios
{
    private static PowerSnapshot Battery(int? pct = 100, bool? commsLost = false, bool? imminent = false)
        => Harness.Snap(true, pct, commsLost, imminent);

    private static PowerSnapshot Ac(int? pct = 100) => Harness.Snap(false, pct);

    // ---------- Scenario 1: plain loss → Committed at t=300 s, one Lead arm at t≈210 ----------

    [Fact]
    public void S01_TimeLoss_Commits_At300s_With_Single_LeadArm_At210s()
    {
        var (eng, exec, clock, events) = Harness.New();
        eng.Feed(Battery() with { TimestampMs = 0 });           // origin = 0

        Harness.Run(eng, clock, Battery(), 299);                // t = 299 s
        Assert.Equal(EngineMode.Lead, eng.Mode);                // not committed before due
        Assert.DoesNotContain(events, e => e.Mode == EngineMode.Committed);

        Harness.Run(eng, clock, Battery(), 1);                  // t = 300 s
        Assert.Equal(EngineMode.Committed, eng.Mode);
        var commit = events.First(e => e.Mode == EngineMode.Committed);
        Assert.InRange(commit.TimestampMs, 299_000, 301_000);   // ±1 s

        var arm = Assert.Single(exec.Arms);                     // armed exactly once, no earlier arm
        Assert.Equal(90, arm.Seconds);                          // dead-man: deadline − now at lead entry
        Assert.InRange(arm.AtMs, 208_000, 212_000);             // t ≈ 210 s (300 − 90)
        Assert.Equal(0, exec.AbortCount);
    }

    // ---------- Scenario 2: 8 s blip → back on AC, zero executor calls, never committed ----------

    [Fact]
    public void S02_Blip_8s_NoArms_NoCommit_OnAc_After_400s_Total()
    {
        var (eng, exec, clock, events) = Harness.New();
        eng.Feed(Battery() with { TimestampMs = 0 });
        Harness.Run(eng, clock, Battery(), 8);                  // 8 s on battery (< 10 s debounce)
        eng.Feed(Ac() with { TimestampMs = clock.NowMs });      // AC back at t=8 s

        // Fixed 2026-11-23 (Core bug #2): the blip branch previously keyed off
        // Mode == Debounce, which was unreachable because EvaluateBattery promotes
        // out of Debounce within the same Feed. Blips < AcLossDebounceS now return
        // straight to OnAc with the origin cleared (spec behavior).
        Assert.Equal(EngineMode.OnAc, eng.Mode);
        Assert.Null(eng.DueMs); // blip leaves no episode credit behind

        Harness.Run(eng, clock, Ac(), 392);                     // 400 s total
        Assert.Equal(EngineMode.OnAc, eng.Mode);
        Assert.Empty(exec.Arms);                                // never armed at any point
        Assert.Equal(0, exec.AbortCount);
        Assert.Null(eng.DueMs);                                 // origin/deadline cleared
        Assert.DoesNotContain(events, e => e.Mode == EngineMode.Committed);
    }

    // ---------- Scenario 3: AC return at 60 / 250 / 295 s → abort when armed, never committed ----------

    [Theory]
    [InlineData(60)]    // Notice, not armed yet
    [InlineData(250)]   // Lead, armed since t=210
    [InlineData(295)]   // inside the OS shutdown window (deadline t=300), armed
    public void S03_AcReturn_Aborts_WhenArmed_AcHold_And_Never_Commits(int tAcS)
    {
        var (eng, exec, clock, events) = Harness.New();
        eng.Feed(Battery() with { TimestampMs = 0 });
        Harness.Run(eng, clock, Battery(), tAcS);

        bool wasArmed = tAcS > 210;                             // lead entry at t=210
        Assert.Equal(wasArmed ? EngineMode.Lead : EngineMode.Notice, eng.Mode);
        if (wasArmed)
        {
            var arm = Assert.Single(exec.Arms);
            Assert.Equal(90, arm.Seconds);
        }
        else Assert.Empty(exec.Arms);

        eng.Feed(Ac() with { TimestampMs = clock.NowMs });
        Assert.Equal(EngineMode.AcHold, eng.Mode);              // origin+deadline credit kept
        if (wasArmed) Assert.True(exec.AbortCount >= 1);        // OS timer aborted
        else Assert.Equal(0, exec.AbortCount);                  // nothing was armed to abort

        Harness.Run(eng, clock, Ac(), 700);                     // battery never returns
        Assert.Equal(EngineMode.OnAc, eng.Mode);                // episode closed after 120 s stable AC
        Assert.NotEqual(EngineMode.Committed, eng.Mode);
        Assert.DoesNotContain(events, e => e.Mode == EngineMode.Committed);
    }

    // ---------- Scenario 4: AC 120→180 within reset window → resumes ORIGINAL deadline ----------

    [Fact]
    public void S04_AcAt120_BatteryAt180_Resumes_OriginalDeadline_Commits_At300s()
    {
        var (eng, exec, clock, events) = Harness.New();
        eng.Feed(Battery() with { TimestampMs = 0 });
        Harness.Run(eng, clock, Battery(), 120);

        eng.Feed(Ac() with { TimestampMs = clock.NowMs });      // AC at t=120 (Notice, unarmed)
        Assert.Equal(EngineMode.AcHold, eng.Mode);
        Assert.Equal(0, exec.AbortCount);

        Harness.Run(eng, clock, Ac(), 60);                      // AC for 60 s (< 120 s reset window)
        Assert.Equal(EngineMode.AcHold, eng.Mode);              // credit still alive at t=180
        Assert.Equal(300_000L, eng.DueMs!.Value);               // deadline preserved through AcHold

        eng.Feed(Battery() with { TimestampMs = clock.NowMs }); // battery again at t=180
        Assert.Contains(events, e => e.Kind == "resume");
        Assert.Equal(EngineMode.Notice, eng.Mode);              // 120 s remaining > 90 s lead
        Assert.Equal(300_000L, eng.DueMs!.Value);               // resumed WITHOUT re-debounce

        Harness.Run(eng, clock, Battery(), 119);                // t = 299
        Assert.NotEqual(EngineMode.Committed, eng.Mode);
        Harness.Run(eng, clock, Battery(), 1);                  // t = 300
        Assert.Equal(EngineMode.Committed, eng.Mode);

        var arm = Assert.Single(exec.Arms);                     // lead re-entry armed as usual
        Assert.Equal(90, arm.Seconds);
        Assert.InRange(arm.AtMs, 208_000, 212_000);
    }

    // ---------- Scenario 5: AC stable > reset window → episode closed, NEW origin on next loss ----------

    [Fact]
    public void S05_AcStable200s_ClosesEpisode_NewLoss_Commits_At560s()
    {
        var (eng, exec, clock, events) = Harness.New();
        eng.Feed(Battery() with { TimestampMs = 0 });
        Harness.Run(eng, clock, Battery(), 60);

        eng.Feed(Ac() with { TimestampMs = clock.NowMs });      // AC at t=60 ...
        Harness.Run(eng, clock, Ac(), 200);                     // ... stable 200 s (> 120 s reset)
        Assert.Equal(EngineMode.OnAc, eng.Mode);                // episode closed at t=180
        Assert.Null(eng.DueMs);                                 // origin cleared

        eng.Feed(Battery() with { TimestampMs = clock.NowMs }); // NEW loss at t=260
        Assert.Equal(560_000L, eng.DueMs!.Value);               // fresh origin: 260 s + 300 s

        Harness.Run(eng, clock, Battery(), 299);                // t = 559
        Assert.Equal(EngineMode.Lead, eng.Mode);
        Harness.Run(eng, clock, Battery(), 1);                  // t = 560
        Assert.Equal(EngineMode.Committed, eng.Mode);

        var firstCommit = events.First(e => e.Mode == EngineMode.Committed);
        Assert.InRange(firstCommit.TimestampMs, 558_000, 562_000);

        var arm = Assert.Single(exec.Arms);
        Assert.Equal(90, arm.Seconds);
        Assert.InRange(arm.AtMs, 468_000, 472_000);             // lead at t=470 (560 − 90)
    }

    // ---------- Scenario 6: level trigger (2 consecutive ≤40 samples), null pct inert, lone 38 inert ----------

    [Fact]
    public void S06a_LowBattery_TwoConsecutive_38_FastPath_Arm30_Commits_Plus30s()
    {
        var (eng, exec, clock, events) = Harness.New();
        eng.Feed(Battery() with { TimestampMs = 0 });
        Harness.Run(eng, clock, Battery(), 10);                 // pct=100 through t=10
        Harness.Run(eng, clock, Battery(null), 110);            // invalid-pct gap → t=120 (also ages out the cliff window)

        eng.Feed(Battery(38) with { TimestampMs = clock.NowMs }); // first 38 at t=120: streak=1 → nothing
        Assert.Equal(EngineMode.Notice, eng.Mode);
        Assert.Empty(exec.Arms);

        Harness.Run(eng, clock, Battery(38), 1);                // second consecutive 38 at t=121
        Assert.Equal(EngineMode.FastPath, eng.Mode);
        Assert.Contains(events, e => e.Mode == EngineMode.FastPath);
        var arm = Assert.Single(exec.Arms);
        Assert.Equal(30, arm.Seconds);                          // level trigger arms 30 s
        Assert.Equal(151_000L, eng.DueMs!.Value);               // due = trigger + 30 s
        Assert.Contains("low battery", eng.LastReason);

        Harness.Run(eng, clock, Battery(38), 29);               // t = 150
        Assert.Equal(EngineMode.FastPath, eng.Mode);
        Harness.Run(eng, clock, Battery(38), 1);                // t = 151
        Assert.Equal(EngineMode.Committed, eng.Mode);           // committed 30 s after FastPath
        Assert.Single(exec.Arms);                               // no re-arm
    }

    [Fact]
    public void S06b_NullPercent_400s_NeverTriggers_AnyArm()
    {
        // Time trigger off so the level path is the ONLY possible trigger source;
        // pct=null means "unknown" and must never act as 0/low.
        var (eng, exec, clock, events) = Harness.New(new EngineSettings { TimeTriggerEnabled = false });
        eng.Feed(Battery(null) with { TimestampMs = 0 });
        Harness.Run(eng, clock, Battery(null), 400);

        Assert.Empty(exec.Arms);
        Assert.Equal(0, exec.AbortCount);
        Assert.DoesNotContain(events, e => e.Mode >= EngineMode.FastPath);
        Assert.Equal(EngineMode.Notice, eng.Mode);              // "on battery (time trigger off)"
        Assert.Null(eng.DueMs);
    }

    [Fact]
    public void S06c_Lone38_SurroundedBy100s_DoesNotTrigger_StreakRule()
    {
        var (eng, exec, clock, events) = Harness.New(new EngineSettings { TimeTriggerEnabled = false });
        eng.Feed(Battery() with { TimestampMs = 0 });
        Harness.Run(eng, clock, Battery(), 10);                 // 100s through t=10
        Harness.Run(eng, clock, Battery(null), 110);            // gap → t=120 (lone 38 outside any 100-sample cliff window)

        eng.Feed(Battery(38) with { TimestampMs = clock.NowMs }); // ONE low sample at t=120
        Assert.Equal(EngineMode.Notice, eng.Mode);              // streak=1 < 2 → no FastPath
        Assert.Empty(exec.Arms);

        Harness.Run(eng, clock, Battery(), 280);                // back to 100 through t=400
        Assert.Empty(exec.Arms);
        Assert.DoesNotContain(events, e => e.Mode >= EngineMode.FastPath);
        Assert.Equal(EngineMode.Notice, eng.Mode);
    }

    // ---------- Scenario 7: cliff (≥15 pts over ≥3 readings in 60 s) → HardFloor + Arm(10) ----------

    [Fact]
    public void S07_Cliff_HardFloor_NotFastPath_Arm10_Commits_By66s_ReasonHasCliff()
    {
        var (eng, exec, clock, events) = Harness.New();
        eng.Feed(Battery(100) with { TimestampMs = 0 });        // 100 @ t=0

        Harness.Run(eng, clock, Battery(null), 20);
        eng.Feed(Battery(80) with { TimestampMs = clock.NowMs }); // 80 @ t=20 (2 readings: not yet)
        Assert.Equal(EngineMode.Notice, eng.Mode);

        Harness.Run(eng, clock, Battery(null), 20);
        eng.Feed(Battery(60) with { TimestampMs = clock.NowMs }); // 60 @ t=40: 3rd reading, 100→60 = 40 pts
        Assert.Equal(EngineMode.HardFloor, eng.Mode);           // HardFloor, NOT FastPath
        Assert.DoesNotContain(events, e => e.Mode == EngineMode.FastPath);
        var arm = Assert.Single(exec.Arms);
        Assert.Equal(10, arm.Seconds);                          // cliff arms 10 s
        Assert.Equal(50_000L, eng.DueMs!.Value);                // due = trigger + 10 s
        Assert.Contains("cliff", eng.LastReason);

        Harness.Run(eng, clock, Battery(null), 15);             // → t=55 (commits at t=50 en route)
        eng.Feed(Battery(40) with { TimestampMs = clock.NowMs }); // 40 @ t=55 completes the spec schedule
        Assert.Equal(EngineMode.Committed, eng.Mode);
        Assert.True(clock.NowMs <= 66_000, $"committed at {clock.NowMs}, expected ≤ +66 s");
        Assert.Contains("cliff", eng.LastReason);
        Assert.Single(exec.Arms);                               // no re-arm at the 40% sample
    }

    // ---------- Scenario 8: ShutdownImminent on battery → HardFloor immediately ----------

    [Fact]
    public void S08_ShutdownImminent_OnBattery_Immediate_HardFloor_Arm10()
    {
        var (eng, exec, clock, events) = Harness.New();
        eng.Feed(Harness.Snap(true, 100, shutdownImminent: true) with { TimestampMs = 0 });

        Assert.Equal(EngineMode.HardFloor, eng.Mode);           // same feed, no debounce
        var arm = Assert.Single(exec.Arms);
        Assert.Equal(10, arm.Seconds);
        Assert.Equal(0L, arm.AtMs);
        Assert.Equal(10_000L, eng.DueMs!.Value);                // due +10 s
        Assert.Contains("imminent", eng.LastReason);

        Harness.Run(eng, clock, Battery(), 10);                 // bit clears; countdown runs out
        Assert.Equal(EngineMode.Committed, eng.Mode);
        Assert.Single(exec.Arms);
    }

    // ---------- Scenario 9: comms lost from t=10 on battery → FastPath only after 60 s grace ----------

    [Fact]
    public void S09_CommsLost_OnBattery_FastPath_After_60s_Grace_Commits_By105s()
    {
        var (eng, exec, clock, events) = Harness.New();
        eng.Feed(Battery() with { TimestampMs = 0 });
        Harness.Run(eng, clock, Battery(), 9);                  // healthy through t=9

        var lost = Battery(100, commsLost: true);
        Harness.Run(eng, clock, lost, 56);                      // lost from t=10 → t=65 (55 s lost)
        Assert.NotEqual(EngineMode.FastPath, eng.Mode);         // t=65: no FastPath yet

        Harness.Run(eng, clock, lost, 4);                       // t=69: 59 s lost
        Assert.NotEqual(EngineMode.FastPath, eng.Mode);         // 59 s < 60 s grace → still no

        Harness.Run(eng, clock, lost, 2);                       // t=71: 61 s lost (fires at t=70)
        Assert.Equal(EngineMode.FastPath, eng.Mode);
        var arm = Assert.Single(exec.Arms);
        Assert.Equal(30, arm.Seconds);
        Assert.InRange(arm.AtMs, 69_000, 71_000);
        Assert.Contains("link lost", eng.LastReason);

        Harness.Run(eng, clock, lost, 29);                      // t=100: due 70+30
        Assert.Equal(EngineMode.Committed, eng.Mode);
        Assert.True(clock.NowMs <= 105_000, $"committed at {clock.NowMs}, expected ≈105 s");
    }

    // ---------- Scenario 10: postpone rules ----------

    [Fact]
    public void S10a_Postpone_Twice_InLead_Adds10min_Third_False_Commits_At900s()
    {
        var (eng, exec, clock, events) = Harness.New();
        eng.Feed(Battery() with { TimestampMs = 0 });
        Harness.Run(eng, clock, Battery(), 215);                // Lead since t=210, armed 90 s
        Assert.Equal(EngineMode.Lead, eng.Mode);
        Assert.Equal(300_000L, eng.DueMs!.Value);
        Assert.True(eng.CanPostpone);

        Assert.True(eng.Postpone());                            // +5 min
        Assert.Equal(600_000L, eng.DueMs!.Value);
        Assert.True(eng.Postpone());                            // +5 min → +10 min total
        Assert.Equal(900_000L, eng.DueMs!.Value);
        Assert.False(eng.Postpone());                           // 3rd rejected (max 2)
        Assert.False(eng.CanPostpone);
        Assert.Equal(900_000L, eng.DueMs!.Value);
        Assert.Equal(2, events.Count(e => e.Kind == "postpone"));

        // dead-man re-arm on each postpone while Lead+armed: (600000−215000)/1000, (900000−215000)/1000
        Assert.Equal(new[] { 90, 385, 685 }, exec.Arms.Take(3).Select(a => a.Seconds).ToArray());

        // Spec: commit at the POSTPONED deadline (t=900 s), not the original t=300 s.
        Harness.Run(eng, clock, Battery(), 86);                 // t = 301 (just past the ORIGINAL deadline)
        Assert.True(eng.Mode != EngineMode.Committed,
            "CORE BUG (postpone wipe): committed at t≈300 s despite the +10 min postpone. " +
            "Postpone() bumps _timeDeadlineMs only (ShutdownEngine.cs:55); the next battery tick runs " +
            "EvaluateBattery→RecomputeTimeDeadline (lines 210→181) which rebuilds it as " +
            "origin+delay+_postponeOffsetMs, and _postponeOffsetMs is never updated outside the " +
            "restart-restore path (lines 119, 142-143) — the postponement is erased one tick later.");
        Assert.Equal(900_000L, eng.DueMs!.Value);               // deadline must still be the postponed one

        Harness.Run(eng, clock, Battery(), 598);                // t = 899
        Assert.NotEqual(EngineMode.Committed, eng.Mode);
        Harness.Run(eng, clock, Battery(), 1);                  // t = 900
        Assert.Equal(EngineMode.Committed, eng.Mode);

        Assert.Equal(4, exec.Arms.Count);                       // + 90 s re-arm at lead re-entry t=810
        Assert.Equal(90, exec.Arms[3].Seconds);
        Assert.InRange(exec.Arms[3].AtMs, 808_000, 812_000);
    }

    [Fact]
    public void S10b_Postpone_Step1min_Commits_At420s()
    {
        // Acceptance number "Committed at ≈420 s" = 300 s + 2 × 60 s with PostponeStepMin=1.
        var (eng, exec, clock, events) = Harness.New(new EngineSettings { PostponeStepMin = 1 });
        eng.Feed(Battery() with { TimestampMs = 0 });
        Harness.Run(eng, clock, Battery(), 215);                // Lead, armed

        Assert.True(eng.Postpone());
        Assert.True(eng.Postpone());
        Assert.False(eng.Postpone());
        Assert.False(eng.CanPostpone);
        Assert.Equal(420_000L, eng.DueMs!.Value);

        Harness.Run(eng, clock, Battery(), 86);                 // t = 301 (past the ORIGINAL deadline)
        Assert.True(eng.Mode != EngineMode.Committed,
            "CORE BUG (postpone wipe): committed at t≈300 s despite 2×1 min postpone — " +
            "see S10a for the ShutdownEngine.cs:55/181/210 wipe mechanism.");

        Harness.Run(eng, clock, Battery(), 118);                // t = 419
        Assert.NotEqual(EngineMode.Committed, eng.Mode);
        Harness.Run(eng, clock, Battery(), 1);                  // t = 420
        Assert.Equal(EngineMode.Committed, eng.Mode);
    }

    [Fact]
    public void S10c_Postpone_Rejected_In_FastPath_And_HardFloor()
    {
        // FastPath via low battery: unpostponable
        var (eng, exec, clock, events) = Harness.New();
        eng.Feed(Battery() with { TimestampMs = 0 });
        Harness.Run(eng, clock, Battery(), 10);
        Harness.Run(eng, clock, Battery(null), 110);            // → t=120, cliff window aged out
        eng.Feed(Battery(38) with { TimestampMs = clock.NowMs });
        Harness.Run(eng, clock, Battery(38), 1);                // streak=2 → FastPath at t=121
        Assert.Equal(EngineMode.FastPath, eng.Mode);
        Assert.False(eng.CanPostpone);
        Assert.False(eng.Postpone());                           // rejected, returns false

        // HardFloor via shutdown-imminent: unpostponable
        var (eng2, exec2, clock2, events2) = Harness.New();
        eng2.Feed(Harness.Snap(true, 100, shutdownImminent: true) with { TimestampMs = 0 });
        Assert.Equal(EngineMode.HardFloor, eng2.Mode);
        Assert.False(eng2.CanPostpone);
        Assert.False(eng2.Postpone());
    }

    // ---------- Scenario 11: restart mid-outage adopts origin + postpone count ----------

    [Fact]
    public void S11_Restart_MidOutage_Adopts_Origin_And_PostponeCount()
    {
        var cfg = new EngineSettings();
        var clock = new FakeClock();                            // SAME clock across the restart
        var store = new MemStore();                             // SAME store across the restart
        var exec1 = new RecordingExecutor { Clock = clock };
        var eng1 = new ShutdownEngine(cfg, clock, exec1, store);

        eng1.Feed(Battery() with { TimestampMs = 0 });          // origin = 0
        Harness.Run(eng1, clock, Battery(), 120);               // on battery t=0..120
        Assert.Equal(300_000L, eng1.DueMs!.Value);
        Assert.True(eng1.Postpone());                           // count=1 → deadline 600 s; Persist() runs inside Postpone()
        Assert.Equal(600_000L, eng1.DueMs!.Value);
        // NOTE: no eng1 tick after Postpone() — with the current Core the next battery tick
        // wipes the LIVE postponed deadline (RecomputeTimeDeadline uses _postponeOffsetMs==0;
        // see the S10a CORE BUG note). The persisted PostponeCount is unaffected, and that is
        // what this restart scenario validates.

        // "process restart": new engine over the same clock+store, fresh executor
        var exec2 = new RecordingExecutor { Clock = clock };
        var eng2 = new ShutdownEngine(cfg, clock, exec2, store);
        var ev2 = new List<EngineEvent>();
        eng2.Changed += e => ev2.Add(e);
        eng2.Feed(Battery() with { TimestampMs = clock.NowMs }); // first on-battery feed post-restart

        Assert.Contains(ev2, e => e.Kind == "resume-restored");
        Assert.Equal(EngineMode.Notice, eng2.Mode);             // 480 s remaining > 90 s lead
        Assert.NotNull(eng2.DueMs);
        Assert.True(Math.Abs(eng2.DueMs!.Value - eng1.DueMs!.Value) <= 2_000,
            $"eng2 deadline {eng2.DueMs} should match eng1 deadline {eng1.DueMs} within 2 s");
        Assert.Equal(600_000L, eng2.DueMs!.Value);              // original origin + 300 s + 5 min postpone
        Assert.True(eng2.DueMs!.Value - clock.NowMs > 400_000); // NOT a fresh 300 s from now (that would leave 300 s)

        // PostponeCount restored: exactly one postpone left of max 2
        Assert.True(eng2.CanPostpone);
        Assert.True(eng2.Postpone());
        Assert.Equal(900_000L, eng2.DueMs!.Value);
        Assert.False(eng2.CanPostpone);
        Assert.False(eng2.Postpone());
        Assert.Empty(exec2.Arms);                               // Notice postpone doesn't arm
    }

    // ---------- Scenario 12: DryRun never touches the executor but still commits ----------

    [Fact]
    public void S12a_DryRun_Scenario1_Feed_NoExecutorCalls_Commits_WithWouldShutdown()
    {
        var (eng, exec, clock, events) = Harness.New(new EngineSettings { DryRun = true });
        eng.Feed(Battery() with { TimestampMs = 0 });
        Harness.Run(eng, clock, Battery(), 300);                // scenario-1 feed through t=300

        Assert.Equal(EngineMode.Committed, eng.Mode);
        Assert.Empty(exec.Arms);                                // ZERO executor calls
        Assert.Equal(0, exec.AbortCount);
        Assert.Contains(events, e => e.Kind == "would-shutdown");
    }

    [Fact]
    public void S12b_DryRun_Scenario6_Feed_NoExecutorCalls_Commits_WithWouldShutdown()
    {
        var (eng, exec, clock, events) = Harness.New(new EngineSettings { DryRun = true });
        eng.Feed(Battery() with { TimestampMs = 0 });
        Harness.Run(eng, clock, Battery(), 10);
        Harness.Run(eng, clock, Battery(null), 110);            // → t=120
        eng.Feed(Battery(38) with { TimestampMs = clock.NowMs });
        Harness.Run(eng, clock, Battery(38), 31);               // scenario-6 feed: FastPath t=121, commit t=151

        Assert.Equal(EngineMode.Committed, eng.Mode);
        Assert.Empty(exec.Arms);
        Assert.Equal(0, exec.AbortCount);
        Assert.Contains(events, e => e.Kind == "would-shutdown");
    }

    // ---------- S13–S16: field bug 2026-11-24 — battery.sys latches the critical
    // flag and packs read low/cliffy while charging; level/emergency triggers
    // must be gated on actually-on-battery (AC restore must NEVER shut down). ----------

    [Fact]
    public void S13_CriticalFlagLatchedAfterAcRestore_MustNotShutDown()
    {
        var (eng, exec, clock, events) = Harness.New();
        eng.Feed(Battery() with { TimestampMs = 0 });          // outage starts t=0
        Harness.Run(eng, clock, Battery(), 20);                // Notice
        Assert.Equal(EngineMode.Notice, eng.Mode);

        // AC returns, but OS critical flag stays latched for a full minute.
        var latched = Ac(99) with { SystemCritical = true };
        Harness.Run(eng, clock, latched, 60);

        Assert.True(eng.Mode is EngineMode.AcHold or EngineMode.OnAc, $"got {eng.Mode}");
        Assert.DoesNotContain(events, e => e.Mode >= EngineMode.FastPath);
        Assert.Empty(exec.Arms);                               // emergency never armed
    }

    [Fact]
    public void S14_LowPctAndCliff_WhileChargingOnAc_MustNotFire()
    {
        var (eng, exec, clock, events) = Harness.New();
        eng.Feed(Ac(4) with { TimestampMs = 0 });              // charging from an empty pack
        Harness.Run(eng, clock, Ac(4), 30);
        Assert.Equal(EngineMode.OnAc, eng.Mode);               // floor 5% ignored on AC

        // charging jitter: monotone-ish 20-point wobble within 60 s
        foreach (var p in new[] { 90, 85, 80, 75, 70 })
        {
            clock.Advance(2000);
            eng.Feed(Ac(p) with { TimestampMs = clock.NowMs });
        }
        Assert.Equal(EngineMode.OnAc, eng.Mode);               // cliff ignored on AC
        Assert.Empty(exec.Arms);
    }

    [Fact]
    public void S15_CriticalFlag_WhileOnBattery_StillFiresHardFloor()
    {
        var (eng, exec, clock, events) = Harness.New();
        eng.Feed(Battery() with { TimestampMs = 0 });
        Harness.Run(eng, clock, Battery() with { SystemCritical = true }, 5);
        Assert.Equal(EngineMode.HardFloor, eng.Mode);
        var arm = Assert.Single(exec.Arms);
        Assert.Equal("OS critical battery", arm.Reason);
        Assert.Equal(10, arm.Seconds);
    }

    [Fact]
    public void S16_UpsShutdownImminent_OnAc_StillFires()  // UPS's own command outranks AC
    {
        var (eng, exec, clock, events) = Harness.New();
        eng.Feed(Ac(100) with { ShutdownImminent = true, TimestampMs = 0 });
        Harness.Run(eng, clock, Ac(100) with { ShutdownImminent = true }, 5);
        Assert.Equal(EngineMode.HardFloor, eng.Mode);
        Assert.Contains(exec.Arms, a => a.Reason == "UPS shutdown imminent");
    }

    // ---------- S17–S19: field bug 2026-11-24 #2 — a 37-min-old persisted Committed
    // episode (closed long ago) was adopted on the next battery feed and forced an
    // instant shutdown. Adoption must require a FRESH snapshot (restart window), and
    // a saved AcHold episode may only continue within AcRestoreResetS. ----------

    private static ShutdownEngine StaleEngine(MemStore store, FakeClock clock, RecordingExecutor exec,
        out List<EngineEvent> ev)
    {
        var eng = new ShutdownEngine(new EngineSettings(), clock, exec, store);
        var l = new List<EngineEvent>();
        eng.Changed += e => l.Add(e);
        ev = l;
        return eng;
    }

    [Fact]
    public void S17_StaleSavedEpisode_Must_StartFresh_Not_Immediate_Commit()
    {
        var clock = new FakeClock();
        var store = new MemStore
        {
            State = new PersistedState
            {
                BatteryOriginUtc = clock.UtcNow.AddMinutes(-37),   // field log: 10:19 episode
                PostponeCount = 0, Mode = "Committed",
                SavedUtc = clock.UtcNow.AddMinutes(-37),           // saved when app exited
            },
        };
        var exec = new RecordingExecutor { Clock = clock };
        var eng = StaleEngine(store, clock, exec, out var ev);

        eng.Feed(Battery() with { TimestampMs = 0 });              // new outage at t=0
        // fresh episode ⇒ full 300 s deadline from now (stale adoption would commit instantly)
        Assert.True(eng.Mode is EngineMode.Debounce or EngineMode.Notice);
        Assert.NotNull(eng.DueMs);
        Assert.InRange(eng.DueMs!.Value - clock.NowMs, 297_000, 303_000);
        Assert.DoesNotContain(ev, e => e.Kind == "resume-restored");
        Harness.Run(eng, clock, Battery(), 5);
        Assert.True(eng.Mode < EngineMode.Lead);                   // nowhere near committed
        Assert.Empty(exec.Arms);
    }

    [Fact]
    public void S18_FreshReboot_MidOutage_Still_Adopts_Original_Deadline()
    {
        var clock = new FakeClock();
        // reboot at outage t=240s (deadline 300s, 60s left); state saved during reboot
        var store = new MemStore
        {
            State = new PersistedState
            {
                BatteryOriginUtc = clock.UtcNow.AddSeconds(-240),
                PostponeCount = 0, Mode = "Notice",
                SavedUtc = clock.UtcNow.AddSeconds(-5),            // fresh: reboot in progress
            },
        };
        var exec = new RecordingExecutor { Clock = clock };
        var eng = StaleEngine(store, clock, exec, out var ev);

        eng.Feed(Battery() with { TimestampMs = 0 });
        Assert.Contains(ev, e => e.Kind == "resume-restored");
        Assert.Equal(EngineMode.Lead, eng.Mode);                   // 60s remaining < 90s lead
        Assert.NotNull(eng.DueMs);
        Assert.InRange(eng.DueMs!.Value - clock.NowMs, 58_000, 62_000);
        Assert.Contains(exec.Arms, a => a.Seconds is > 50 and < 70);  // armed for the remaining time
    }

    [Fact]
    public void S19_SavedAcHoldEpisode_Continues_Only_Within_Credit_Window()
    {
        // within 120 s credit of the AC-restore save → adopt
        var clock1 = new FakeClock();
        var store1 = new MemStore
        {
            State = new PersistedState
            {
                BatteryOriginUtc = clock1.UtcNow.AddSeconds(-240),
                PostponeCount = 0, Mode = "AcHold",
                SavedUtc = clock1.UtcNow.AddSeconds(-60),
            },
        };
        var e1 = new RecordingExecutor { Clock = clock1 };
        var eng1 = StaleEngine(store1, clock1, e1, out var ev1);
        eng1.Feed(Battery() with { TimestampMs = 0 });
        Assert.Contains(ev1, e => e.Kind == "resume-restored");    // same episode resumed

        // saved 180 s ago (> AcRestoreResetS) → the old episode expired; fresh one
        var clock2 = new FakeClock();
        var store2 = new MemStore
        {
            State = new PersistedState
            {
                BatteryOriginUtc = clock2.UtcNow.AddSeconds(-240),
                PostponeCount = 0, Mode = "AcHold",
                SavedUtc = clock2.UtcNow.AddSeconds(-180),
            },
        };
        var e2 = new RecordingExecutor { Clock = clock2 };
        var eng2 = StaleEngine(store2, clock2, e2, out var ev2);
        eng2.Feed(Battery() with { TimestampMs = 0 });
        Assert.DoesNotContain(ev2, e => e.Kind == "resume-restored");
        Assert.NotNull(eng2.DueMs);
        Assert.InRange(eng2.DueMs!.Value - clock2.NowMs, 297_000, 303_000);  // fresh 300 s, not 60 s
    }

    [Fact]
    public void S20_AcHold_Exposes_Hold_Window_And_Clears_Deadline_On_Close()
    {
        // field UX bug: on AC restore the tooltip said "Mains OK | shutdown in 4:28"
        // because DueMs stayed set through AcHold. HoldRemainingMs is the correct
        // thing to show; after the credit window DueMs must be null again.
        var (eng, exec, clock, events) = Harness.New();
        Harness.Run(eng, clock, Battery(), 20);            // 20 s episode
        eng.Feed(Ac(95) with { TimestampMs = clock.NowMs });
        Assert.Equal(EngineMode.AcHold, eng.Mode);
        Assert.NotNull(eng.DueMs);                          // deadline held (by design)
        Assert.NotNull(eng.HoldRemainingMs);
        Assert.InRange(eng.HoldRemainingMs!.Value, 119_000, 121_000);  // full credit, starts at restore
        Harness.Run(eng, clock, Ac(95), 130);               // > 120 s credit window
        Assert.Equal(EngineMode.OnAc, eng.Mode);
        Assert.Null(eng.DueMs);                             // no phantom shutdown timer
        Assert.Null(eng.HoldRemainingMs);
        Assert.Contains(events, e => e.Reason == "ac stable, episode closed");
        Assert.Empty(exec.Arms);
    }
}

