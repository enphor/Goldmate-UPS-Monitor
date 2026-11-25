namespace UpsWatch.Core;

/// <summary>
/// Engine settings per product spec §4. FromJson-free: the UI layer maps JSON onto
/// this; Clamp() enforces ranges and cross-validation, logging adjusted values.
/// </summary>
public sealed class EngineSettings
{
    public int ShutdownDelayMin { get; set; } = 5;        // 1..240
    public bool TimeTriggerEnabled { get; set; } = true;
    public bool LowBatteryEnabled { get; set; } = true;
    public int LowBatteryPct { get; set; } = 40;          // 11..90, >= HardFloorPct+5
    public int HardFloorPct { get; set; } = 5;            // 5..20, cannot be disabled
    public int NotifyLeadS { get; set; } = 90;            // 15..900
    public int AcLossDebounceS { get; set; } = 10;        // 2..60
    public int AcRestoreResetS { get; set; } = 120;       // 10..900
    public int CommsLostGraceS { get; set; } = 60;        // 15..600
    public int PostponeStepMin { get; set; } = 5;         // 1..30
    public int PostponeMaxCount { get; set; } = 2;        // 0..5
    public int RestoreMaxGapMin { get; set; } = 15;       // 5..120: max save→startup gap for episode adoption
    public bool ForceCloseApps { get; set; } = true;
    public bool DryRun { get; set; } = false;

    public List<string> Clamp(Action<string>? warn = null)
    {
        var adjusted = new List<string>();
        ShutdownDelayMin = Math.Clamp(ShutdownDelayMin, 1, 240);
        LowBatteryPct = Math.Clamp(LowBatteryPct, 11, 90);
        HardFloorPct = Math.Clamp(HardFloorPct, 5, 20);
        if (LowBatteryPct < HardFloorPct + 5)
        {
            var orig = LowBatteryPct;
            LowBatteryPct = HardFloorPct + 5;
            adjusted.Add($"LowBatteryPct: {orig} → {LowBatteryPct} (must be ≥ HardFloorPct+5)");
            warn?.Invoke($"LowBatteryPct raised to HardFloorPct+5 ({LowBatteryPct})");
        }
        NotifyLeadS = Math.Clamp(NotifyLeadS, 15, 900);
        int leadMax = ShutdownDelayMin * 60 - 15;
        if (NotifyLeadS > leadMax)
        {
            var orig = NotifyLeadS;
            NotifyLeadS = Math.Max(15, leadMax);
            adjusted.Add($"NotifyLeadS: {orig} → {NotifyLeadS}");
            warn?.Invoke($"NotifyLeadS clamped to ShutdownDelayMin*60-15 ({NotifyLeadS})");
        }
        AcLossDebounceS = Math.Clamp(AcLossDebounceS, 2, 60);
        AcRestoreResetS = Math.Clamp(AcRestoreResetS, 10, 900);
        CommsLostGraceS = Math.Clamp(CommsLostGraceS, 15, 600);
        PostponeStepMin = Math.Clamp(PostponeStepMin, 1, 30);
        PostponeMaxCount = Math.Clamp(PostponeMaxCount, 0, 5);
        RestoreMaxGapMin = Math.Clamp(RestoreMaxGapMin, 5, 120);
        if (!TimeTriggerEnabled && !LowBatteryEnabled)
        {
            TimeTriggerEnabled = true;
            adjusted.Add("both triggers disabled → TimeTriggerEnabled=true");
            warn?.Invoke("Both triggers were disabled; time trigger re-enabled");
        }
        return adjusted;
    }
}
