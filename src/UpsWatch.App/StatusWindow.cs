using UpsWatch.Core;

namespace UpsWatch.App;

/// <summary>
/// Left-click status window: a modern, resizable Windows 11 dark app.
///   • Header bar — battery glyph, product name, Postpone (clock) and
///     Settings (gear) icon buttons; the gear swaps the content area
///     between the monitor HUD and <see cref="SettingsPage"/>.
///   • Monitor — POWER hero (state, reason, big countdown, postpone status),
///     BATTERY hero (capsule gauge, %, runtime), USB-link / UPS-flags tiles,
///     and a live event-log tail (2 Hz, colored, auto-follow).
///   • Settings — applies live (the engine reads the shared EngineSettings
///     instance every tick) and persists to settings.json on Save.
/// The monitor page uses one deterministic manual layout pass
/// (<see cref="ArrangeMonitor"/>) instead of nested AutoSize/
/// TableLayoutPanel stacks — those repeatedly produced clipped or
/// overlapping cards (v0.2.1/v0.2.2 regressions). Every element's bounds
/// are computed here; nothing is left to the docking engine except the
/// header strip. Refresh/save/load semantics and the tray contract (ctor,
/// SettingsApplied, hide-on-close) are unchanged.
/// </summary>
internal sealed class StatusWindow : Form
{
    private const int MinClientW = 760, MinClientH = 700;
    private const int Pad = 12, Gap = 10;

    private readonly AppSettings _cfg;
    private readonly ShutdownEngine _engine;
    private readonly HidPoller _poller;
    private readonly System.Windows.Forms.Timer _refresh = new() { Interval = 1000 };
    private readonly System.Windows.Forms.Timer _logRefresh = new() { Interval = 2000 };
    private readonly ToolTip _tips = new();

    private readonly HeaderBar _header = new();
    private readonly Panel _content = new();
    private readonly Panel _monitor = new();
    private readonly SettingsPage _settings;
    private bool _settingsOpen;

    // ---- cards (manual bounds via ArrangeMonitor) ----
    private readonly CardPanel _powerCard = new();
    private readonly CardPanel _batteryCard = new();
    private readonly CardPanel _linkCard = new();
    private readonly CardPanel _flagsCard = new();
    private readonly CardPanel _logCard = new();
    private readonly CardPanel _trendCard = new();
    private readonly TrendGraph _trend = new();
    private readonly TrendSeries _outV = new();
    private readonly Label _lTrendNow = new();

    // ---- live labels ----
    private readonly Label _lPower = new();
    private readonly Label _lMode = new();
    private readonly Label _lDueCaption = new();
    private readonly Label _lDue = new();
    private readonly Label _lPost = new();
    private readonly Label _lPct = new();
    private readonly Label _lBattState = new();
    private readonly Label _lRuntimeCaption = new();
    private readonly Label _lRuntime = new();
    private readonly Label _lBattVCaption = new();
    private readonly Label _lBattV = new();
    private readonly Label _lOutVCaption = new();
    private readonly Label _lOutV = new();
    private readonly Label _lLoadCaption = new();
    private readonly Label _lLoad = new();
    private readonly Label _lFlags = new();
    private readonly Label _lLink = new();
    private readonly Label _logHint = new();
    private readonly RoundedButton _btnLogOpen = new();
    private readonly BatteryGauge _gauge = new();
    private readonly LogTailView _logView = new();

    /// <summary>Raised after Save so the tray can resync its checkmarks.</summary>
    public event Action? SettingsApplied;

    public StatusWindow(AppSettings cfg, ShutdownEngine engine, HidPoller poller, ShutdownExecutor exec)
    {
        _cfg = cfg; _engine = engine; _poller = poller;

        Text = "UpsWatch - UPS monitor";
        FormBorderStyle = FormBorderStyle.Sizable;
        MaximizeBox = true;
        MinimizeBox = true;
        ShowInTaskbar = true;
        StartPosition = FormStartPosition.CenterScreen;
        TopMost = true;
        // The layout below is pixel-deterministic at 96 DPI; let WinForms
        // re-scale nothing (mixed scaled/unscaled bounds were a clipping source).
        AutoScaleMode = AutoScaleMode.None;
        ClientSize = new Size(980, 780);
        Font = new Font("Segoe UI", 9f);
        BackColor = Theme.WindowBack;
        ForeColor = Theme.TextPrimary;

        // ---- content area: header strip is the only docked control. ----
        // Manual bounds + anchors beat two docked siblings: dock precedence
        // between Top and Fill repeatedly drew content under the header.
        _header.Dock = DockStyle.Top;
        Controls.Add(_header);

        _content.BackColor = Theme.WindowBack;
        _content.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
        Controls.Add(_content);
        PlaceContent();
        _header.SizeChanged += (_, _) => PlaceContent();   // header grows with font/DPI scaling

        _monitor.Dock = DockStyle.Fill;
        _monitor.BackColor = Theme.WindowBack;
        BuildMonitorPage();
        _monitor.Resize += (_, _) => ArrangeMonitor();

        _settings = new SettingsPage(cfg, exec) { Dock = DockStyle.Fill, Visible = false };
        _settings.Saved += () => SettingsApplied?.Invoke();
        _settings.BackRequested += () => ShowSettings(false);
        _tips.SetToolTip(_settings.BackButton, "Back to the monitor view");

        _content.Controls.Add(_monitor);
        _content.Controls.Add(_settings);

        _header.GearButton.Click += (_, _) => ShowSettings(!_settingsOpen);
        _header.PostponeButton.Click += (_, _) => { _engine.Postpone(); RefreshLive(); };
        _tips.SetToolTip(_header.GearButton, "Settings — shutdown policy");

        ArrangeMonitor();
        RefreshLive();
        _logView.RefreshFrom(AppPaths.Log);
        _refresh.Tick += (_, _) => RefreshLive();
        _logRefresh.Tick += (_, _) => _logView.RefreshFrom(AppPaths.Log);
        _refresh.Start();
        _logRefresh.Start();
    }

    /// <summary>Content area always starts exactly at the header's bottom edge (header height is measured, not fixed).</summary>
    private void PlaceContent()
    {
        _content.Bounds = new Rectangle(0, _header.Height, ClientSize.Width, Math.Max(0, ClientSize.Height - _header.Height));
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Theme.DarkTitleBar(this);   // Win11 dark title bar; harmless no-op elsewhere
        // Guarantee a 760x520 CLIENT minimum regardless of frame/DPI metrics.
        var frame = Size - ClientSize;
        MinimumSize = new Size(MinClientW + frame.Width, MinClientH + frame.Height);
    }

    /// <summary>Show the window directly on the settings page (used by the tray menu).</summary>
    public void OpenSettings()
    {
        Show();
        WindowState = FormWindowState.Normal;
        BringToFront();
        ShowSettings(true);
    }

    private void ShowSettings(bool open)
    {
        if (_settingsOpen == open) return;
        _settingsOpen = open;
        if (open) _settings.LoadInputs();       // fresh values on every open
        _settings.Visible = open;
        _monitor.Visible = !open;
        _header.GearButton.Active = open;
        if (open) _settings.BringToFront(); else _monitor.BringToFront();
    }

    // ---------------- monitor page ----------------
    private void BuildMonitorPage()
    {
        InitCard(_powerCard, "POWER");
        InitCard(_batteryCard, "BATTERY");
        InitCard(_linkCard, "USB LINK");
        InitCard(_flagsCard, "UPS FLAGS");
        InitCard(_logCard, "EVENT LOG");
        InitCard(_trendCard, "OUTPUT VOLTAGE TREND");
        _powerCard.CardColor = Theme.Accent;
        _batteryCard.CardColor = Theme.Sky;
        _trendCard.CardColor = Theme.Lavender;
        _linkCard.CardColor = Theme.Peach;
        _flagsCard.CardColor = Theme.Peach;
        _logCard.CardColor = Theme.Lavender;
        _trend.Series = _outV;
        _trendCard.Controls.Add(_trend);

        // POWER
        StyleLabel(_lPower, Theme.Tech(22f, true), Theme.TextPrimary);
        _lPower.Location = new Point(16, 34);
        StyleLabel(_lMode, new Font("Segoe UI", 9f), Theme.TextSecondary);
        _lMode.Location = new Point(18, 84);
        StyleLabel(_lDueCaption, Theme.Tech(8.5f, true), Theme.Lavender);
        _lDueCaption.Text = "SHUTDOWN IN";
        _lDueCaption.Location = new Point(18, 108);
        StyleLabel(_lDue, Theme.Tech(30f, true), Theme.TextSecondary);
        _lDue.Text = "—";
        _lDue.Location = new Point(16, 124);
        StyleLabel(_lPost, new Font("Segoe UI", 9f), Theme.TextSecondary);
        _lPost.Location = new Point(18, 186);
        _powerCard.Controls.AddRange(new Control[] { _lPower, _lMode, _lDueCaption, _lDue, _lPost });

        // BATTERY
        _gauge.MinimumSize = new Size(120, 30);   // manual width; no autosize pressure
        _gauge.SetBounds(16, 36, 420, 34);
        StyleLabel(_lPct, Theme.Tech(24f, true), Theme.TextSecondary);
        _lPct.Location = new Point(16, 78);
        StyleLabel(_lBattState, new Font("Segoe UI", 9f), Theme.TextSecondary);
        _lBattState.Location = new Point(120, 94);
        StyleLabel(_lRuntimeCaption, Theme.Tech(8.5f, true), Theme.Lavender);
        _lRuntimeCaption.Text = "RUNTIME LEFT";
        _lRuntimeCaption.Location = new Point(18, 152);
        StyleLabel(_lRuntime, new Font("Segoe UI", 9f), Theme.TextPrimary);
        _lRuntime.Location = new Point(120, 148);
        StyleLabel(_lBattVCaption, Theme.Tech(8.5f, true), Theme.Lavender);
        _lBattVCaption.Text = "BATTERY";
        StyleLabel(_lBattV, new Font("Segoe UI", 9f), Theme.TextPrimary);
        _lBattV.Text = "n/a";
        StyleLabel(_lOutVCaption, Theme.Tech(8.5f, true), Theme.Lavender);
        _lOutVCaption.Text = "OUTPUT";
        StyleLabel(_lOutV, new Font("Segoe UI", 9f), Theme.TextPrimary);
        _lOutV.Text = "n/a";
        StyleLabel(_lLoadCaption, Theme.Tech(8.5f, true), Theme.Lavender);
        _lLoadCaption.Text = "LOAD";
        StyleLabel(_lLoad, new Font("Segoe UI", 9f), Theme.TextPrimary);
        _lLoad.Text = "n/a";
        _batteryCard.Controls.AddRange(new Control[] { _gauge, _lPct, _lBattState, _lRuntimeCaption, _lRuntime,
            _lBattVCaption, _lBattV, _lOutVCaption, _lOutV, _lLoadCaption, _lLoad });

        // tiles
        StyleLabel(_lLink, new Font("Segoe UI", 9f), Theme.Success);
        _lLink.Location = new Point(18, 44);
        StyleLabel(_lFlags, new Font("Segoe UI", 9f), Theme.Success);
        _lFlags.Location = new Point(18, 44);
        _linkCard.Controls.Add(_lLink);
        _flagsCard.Controls.Add(_lFlags);

        // log
        StyleLabel(_logHint, new Font("Segoe UI", 8f), Theme.TextSecondary);
        _logHint.Text = "tail of upswatch.log — refreshes every 2 s";
        _logHint.Location = new Point(18, 42);
        _btnLogOpen.Text = "Open log file";
        _btnLogOpen.AutoSize = true;
        _btnLogOpen.Padding = new Padding(10, 3, 10, 3);
        _btnLogOpen.Font = new Font("Segoe UI", 8.25f);
        _btnLogOpen.Click += (_, _) => OpenLogFile();
        _tips.SetToolTip(_btnLogOpen, "Open upswatch.log in the default editor");
        _logCard.Controls.Add(_logHint);
        _logCard.Controls.Add(_btnLogOpen);
        _logCard.Controls.Add(_logView);

        _monitor.Controls.AddRange(new Control[]
            { _powerCard, _batteryCard, _trendCard, _linkCard, _flagsCard, _logCard });
    }

    private static void InitCard(CardPanel c, string title)
    {
        c.CardTitle = title;
        c.AutoSize = false;                 // manual bounds only
        c.BackColor = Theme.WindowBack;
    }

    private static void StyleLabel(Label l, Font font, Color color)
    {
        l.AutoSize = true;
        l.Font = font;
        l.ForeColor = color;
        l.BackColor = Theme.Surface;
    }

    /// <summary>
    /// One deterministic layout pass for the whole monitor page. All vertical
    /// positions are stacked from MEASURED label heights (AutoSize), never
    /// fixed 96-DPI guesses: at 125/150% display scaling the point-size fonts
    /// grow while raw coordinates do not, which is what collided every hero
    /// card in v0.2.3 on the user's screen.
    /// </summary>
    private void ArrangeMonitor()
    {
        if (_monitor.ClientSize.Width < 20) return;
        int w = _monitor.ClientSize.Width, h = _monitor.ClientSize.Height;
        int halfW = Math.Max(240, (w - 2 * Pad - Gap) / 2);
        int rightW = Math.Max(240, w - 2 * Pad - Gap - halfW);

        // Wrap-prone labels first: their measured (wrapped) heights feed the stacking.
        _lMode.MaximumSize = new Size(Math.Max(140, halfW - 40), 0);
        _lFlags.MaximumSize = new Size(Math.Max(140, rightW - 40), 0);

        // Card interiors are stacked top-down from the painted title; the
        // returns are the heights each hero/tile card actually needs.
        int needPower = LayoutPowerInterior();
        int needBattery = LayoutBatteryInterior(rightW);
        int heroH = Math.Clamp(Math.Max(needPower, needBattery), 200, 380);

        int needLink = LayoutTileInterior(_lLink);
        int needFlags = LayoutTileInterior(_lFlags);
        int tilesH = Math.Clamp(Math.Max(needLink, needFlags), 64, 150);

        _powerCard.SetBounds(Pad, Pad, halfW, heroH);
        _batteryCard.SetBounds(Pad + halfW + Gap, Pad, rightW, heroH);
        int trendY = Pad + heroH + Gap;
        int trendH = Math.Clamp((h - trendY - Pad) / 3, 150, 230);
        _trendCard.SetBounds(Pad, trendY, Math.Max(240, w - 2 * Pad), trendH);
        int gTop = CardContentTop();
        _trend.SetBounds(26, gTop, Math.Max(120, _trendCard.ClientSize.Width - 26 - 18),
                         Math.Max(90, trendH - gTop - 14));
        int ty = trendY + trendH + Gap;
        _linkCard.SetBounds(Pad, ty, halfW, tilesH);
        _flagsCard.SetBounds(Pad + halfW + Gap, ty, rightW, tilesH);
        int ly = ty + tilesH + Gap;
        _logCard.SetBounds(Pad, ly, Math.Max(240, w - 2 * Pad), Math.Max(110, h - ly - Pad));
        LayoutLogInterior();
    }

    /// <summary>First content row below the painted card title (CardPanel draws it at y=12, 9.5pt bold).</summary>
    private static int CardContentTop()
    {
        using var f = new Font("Segoe UI", 9.5f, FontStyle.Bold);
        return 12 + TextRenderer.MeasureText("POWER", f, new Size(int.MaxValue, int.MaxValue),
            TextFormatFlags.NoPadding).Height + 8;
    }

    /// <returns>Card height the POWER stack needs.</returns>
    private int LayoutPowerInterior()
    {
        int y = CardContentTop();
        _lPower.Location = new Point(18, y); y = _lPower.Bottom + 6;
        _lMode.Location = new Point(18, y); y = _lMode.Bottom + 10;
        _lDueCaption.Location = new Point(18, y); y += _lDueCaption.Height;
        _lDue.Location = new Point(18, y); y = _lDue.Bottom + 6;
        _lPost.Location = new Point(18, y);
        return _lPost.Bottom + 16;
    }

    /// <returns>Card height the BATTERY stack needs.</returns>
    private int LayoutBatteryInterior(int cardW)
    {
        int y = CardContentTop();
        _gauge.SetBounds(18, y, Math.Max(80, cardW - 36), 30); y = _gauge.Bottom + 10;
        _lPct.Location = new Point(18, y);
        _lBattState.Left = _lPct.Right + 12;   // beside the variable-width percent,
        _lBattState.Top = _lPct.Top + (_lPct.Height - _lBattState.Height) / 2;  // centred on it
        y = _lPct.Bottom + 8;
        _lRuntimeCaption.Location = new Point(18, y);
        _lRuntime.Location = new Point(_lRuntimeCaption.Right + 8,
                                       _lRuntimeCaption.Bottom - _lRuntime.Height);  // baseline-aligned
        y = Math.Max(_lRuntimeCaption.Bottom, _lRuntime.Bottom) + 6;
        _lBattVCaption.Location = new Point(18, y);
        _lBattV.Location = new Point(_lBattVCaption.Right + 8,
                                     _lBattVCaption.Bottom - _lBattV.Height);
        y = Math.Max(_lBattVCaption.Bottom, _lBattV.Bottom) + 6;
        _lOutVCaption.Location = new Point(18, y);
        _lOutV.Location = new Point(_lOutVCaption.Right + 8,
                                    _lOutVCaption.Bottom - _lOutV.Height);
        y = Math.Max(_lOutVCaption.Bottom, _lOutV.Bottom) + 6;
        _lLoadCaption.Location = new Point(18, y);
        _lLoad.Location = new Point(_lLoadCaption.Right + 8,
                                    _lLoadCaption.Bottom - _lLoad.Height);
        return Math.Max(_lLoadCaption.Bottom, _lLoad.Bottom) + 16;
    }

    /// <returns>Tile height the single label needs.</returns>
    private static int LayoutTileInterior(Label l)
    {
        l.Location = new Point(18, CardContentTop());
        return l.Bottom + 16;
    }

    private void LayoutLogInterior()
    {
        int top = CardContentTop();
        _logHint.Location = new Point(18, top);
        int cw = _logCard.ClientSize.Width;
        _btnLogOpen.Location = new Point(Math.Max(16, cw - _btnLogOpen.Width - 16),
            Math.Max(top, _logHint.Top + (_logHint.Height - _btnLogOpen.Height) / 2));
        int viewTop = Math.Max(_logHint.Bottom, _btnLogOpen.Bottom) + 8;
        _logView.SetBounds(18, viewTop, Math.Max(80, cw - 36),
                           Math.Max(40, _logCard.ClientSize.Height - viewTop - 16));
    }

    // ---------------- live refresh (1 Hz) ----------------
    private void RefreshLive()
    {
        var (hid, lastOk, lost) = _poller.State;
        var m = _engine.Mode;

        // ---- hero: huge power state + reason line ----
        if (m == EngineMode.AcHold)
        {
            _lPower.Text = "AC RESTORED — HOLDING";
            _lPower.ForeColor = Theme.Warning;
        }
        else if (m == EngineMode.OnAc)
        {
            _lPower.Text = lost ? "AC — UPS LINK LOST" : "MAINS OK";
            _lPower.ForeColor = lost ? Theme.Warning : Theme.Success;
        }
        else
        {
            _lPower.Text = _engine.Armed ? "ON BATTERY — ARMED" : "ON BATTERY";
            _lPower.ForeColor = Theme.Danger;
        }
        _lMode.Text = $"{m} — {_engine.LastReason}";

        // ---- big countdown (hold window wording preserved) ----
        if (m == EngineMode.AcHold && _engine.HoldRemainingMs is long hr)
        {
            _lDueCaption.Text = "HOLD ENDS IN";
            _lDue.Text = Fmt(hr);
            _lDue.ForeColor = Theme.Warning;
        }
        else if (_engine.DueMs is long due)
        {
            long rem = Math.Max(0, due - Environment.TickCount64);
            _lDueCaption.Text = "SHUTDOWN IN";
            _lDue.Text = Fmt(rem);
            _lDue.ForeColor = rem < 60_000 ? Theme.Danger : rem < 120_000 ? Theme.Warning : Theme.Success;
        }
        else
        {
            _lDueCaption.Text = "SHUTDOWN IN";
            _lDue.Text = "—";
            _lDue.ForeColor = Theme.TextSecondary;
        }

        _lPost.Text = $"Postpones used: {_engine.PostponesUsed}/{_cfg.Engine.PostponeMaxCount}" +
                      (_engine.CanPostpone ? "  ·  postpone available" : "");
        _header.PostponeButton.Enabled = _engine.CanPostpone;
        _tips.SetToolTip(_header.PostponeButton,
            $"Postpone now (+{_cfg.Engine.PostponeStepMin} min) — only during a postponable battery countdown");

        // ---- battery gauge + percent + state ----
        int? pct = hid?.RemainingPctValid;
        var an0 = _poller.Analog;
        _gauge.Level = an0 is not null && hid?.RemainingPctValid is not null ? an0.BatteryPct : pct;   // 0.1 % when analog is live
        _gauge.Charging = hid?.Charging == true;
        _gauge.Discharging = hid?.Discharging == true;
        _lPct.Text = pct is int p ? $"{p} %" : "n/a";
        _lPct.ForeColor = Theme.BatteryLevelColor(pct);
        _lBattState.Text = hid is null ? "no report yet"
            : !hid.BatteryPresent ? "NO BATTERY"
            : hid.Charging ? "charging"
            : hid.Discharging ? "discharging"
            : hid.AcPresent ? "on mains" : "standby";
        _lBattState.ForeColor = hid is { BatteryPresent: false } ? Theme.Danger : Theme.TextSecondary;
        _lRuntime.Text = hid?.RuntimeToEmptyWhileDischarging is uint s
            ? Fmt(s * 1000L) + " (discharging)" : "— (on mains: unreliable)";

        // ---- analog telemetry (INPUT 0x06): battery V / output VAC / load ----
        var an = _poller.Analog;
        _lBattV.Text = an is not null ? $"{an.BatteryVolts:F2} V" : "n/a";
        _lOutV.Text = an is not null
            ? $"{an.OutputVoltsAc:F1} V AC" + (an.InverterRunning ? " (inverter)" : "")
            : "n/a";
        _lLoad.Text = an?.LoadWatts is double w && an.BatteryCurrentA is double a
            ? $"{a:F1} A · ≈{w:F0} W"
            : "— (not discharging)";
        _lBattV.ForeColor = an is null ? Theme.TextSecondary : Theme.TextPrimary;
        if (an is not null && !lost)
            _outV.Add(Environment.TickCount64, an.OutputVoltsAc, an.OnBattery || hid?.Discharging == true);

        // ---- flags + link tiles (coloring logic unchanged) ----
        if (hid is { } h)
        {
            var flags = new List<string>();
            flags.Add(h.AcPresent ? "input OK" : "no input");
            if (h.Charging) flags.Add("charging");
            if (h.Discharging) flags.Add("discharging");
            flags.Add(h.BatteryPresent ? "battery OK" : "NO BATTERY");
            if (h.ShutdownImminent) flags.Add("UPS SHUTDOWN IMMINENT");
            if (h.BelowRemainingCapacityLimit) flags.Add("below cap limit");
            _lFlags.Text = string.Join(" · ", flags);
            _lFlags.ForeColor = h.ShutdownImminent ? Theme.Danger : Theme.Success;
        }
        else
        {
            _lFlags.Text = "no report yet";
            _lFlags.ForeColor = Theme.TextSecondary;
        }

        _lLink.Text = lost ? $"LOST (last OK {lastOk.ToLocalTime():HH:mm:ss})"
                           : $"OK (last read {lastOk.ToLocalTime():HH:mm:ss})";
        _lLink.ForeColor = lost ? Theme.Danger : Theme.Success;

        _header.SetBatteryState(pct, hid?.Charging == true, lost);

        // Text changes change measured label sizes; re-stack (no-op when
        // bounds are unchanged, which is the steady state).
        ArrangeMonitor();
    }

    private static string Fmt(long ms)
    {
        var t = TimeSpan.FromMilliseconds(ms);
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes:D2}m" : $"{(int)t.TotalMinutes}:{t.Seconds:D2}";
    }

    private static void OpenLogFile()
    {
        try
        {
            System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo(AppPaths.Log) { UseShellExecute = true });
        }
        catch (Exception ex) { AppLog.Line("open log file failed: " + ex.Message); }
    }

    // ---------------- lifetime ----------------
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;    // hide, don't destroy — tray can reopen instantly
            Hide();
        }
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _refresh.Dispose(); _logRefresh.Dispose(); _tips.Dispose(); }
        base.Dispose(disposing);
    }
}
