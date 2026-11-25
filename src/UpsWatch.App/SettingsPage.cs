using System.ComponentModel;
using UpsWatch.Core;

namespace UpsWatch.App;

/// <summary>
/// Settings page toggled by the header gear: the shutdown-policy form (same
/// fields, ranges and save semantics as the classic fixed dialog) inside an
/// AutoScroll shell, so nothing can be clipped even at MinimumSize.
/// Save mutates the shared EngineSettings instance the engine reads every
/// tick (applies live), clamps, logs, persists settings.json, and raises
/// <see cref="Saved"/> so the host/tray can resync.
/// </summary>
internal sealed class SettingsPage : Panel
{
    private readonly AppSettings _cfg;
    private readonly ShutdownExecutor _exec;

    // ---- settings inputs (ranges identical to the classic dialog) ----
    private readonly NumericUpDown _nudDelay = Nud(1, 240);
    private readonly NumericUpDown _nudLead = Nud(15, 900, 15);
    private readonly NumericUpDown _nudDebounce = Nud(2, 60);
    private readonly NumericUpDown _nudHold = Nud(10, 900, 10);
    private readonly NumericUpDown _nudPostStep = Nud(1, 30);
    private readonly NumericUpDown _nudPostMax = Nud(0, 5);
    private readonly NumericUpDown _nudLowPct = Nud(11, 90);
    private readonly NumericUpDown _nudFloor = Nud(5, 20);
    private readonly CheckBox _chkTime = new() { Text = "Time countdown (shutdown after fixed delay)" };
    private readonly CheckBox _chkLow = new() { Text = "Low-battery fast countdown" };
    private readonly CheckBox _chkDry = new() { Text = "Dry run (test mode — never really shuts down)" };
    private readonly CheckBox _chkForce = new() { Text = "Force-close running apps at shutdown" };
    private readonly CheckBox _chkAuto = new() { Text = "Start with Windows" };

    /// <summary>Back-arrow button (host attaches the tooltip and page swap).</summary>
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public RoundedButton BackButton { get; }

    /// <summary>Back arrow clicked — host swaps to the monitor view.</summary>
    public event Action? BackRequested;

    /// <summary>Raised after Save so the host (and tray checkmarks) can resync.</summary>
    public event Action? Saved;

    public SettingsPage(AppSettings cfg, ShutdownExecutor exec)
    {
        _cfg = cfg; _exec = exec;
        Dock = DockStyle.Fill;
        BackColor = Theme.WindowBack;
        Visible = false;

        // ---------- page header: back + title ----------
        var header = new Panel { Dock = DockStyle.Top, Height = 52, BackColor = Theme.WindowBack };
        header.Paint += (_, e) =>
        {
            using var pen = new Pen(Theme.Border);
            e.Graphics.DrawLine(pen, 0, header.Height - 1, header.Width, header.Height - 1);
        };
        BackButton = HeaderBar.MakeIconButton(IconGlyph.Back, "Back");   // arrow
        BackButton.Location = new Point(10, 6);
        BackButton.Click += (_, _) => BackRequested?.Invoke();
        var title = new Label
        {
            Text = "Settings",
            AutoSize = true,
            Font = new Font("Segoe UI", 16f, FontStyle.Bold),
            ForeColor = Theme.TextPrimary,
            Location = new Point(60, 11),
        };
        header.Controls.AddRange(new Control[] { BackButton, title });

        // ---------- footer: version + Save / Revert ----------
        var footer = new TableLayoutPanel
        {
            Dock = DockStyle.Bottom,
            Height = 62,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = Theme.WindowBack,
        };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        footer.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var ver = new Label
        {
            AutoSize = true,
            ForeColor = Theme.TextSecondary,
            Font = new Font("Segoe UI", 8.5f),
            BackColor = Theme.WindowBack,
            Text = $"v{typeof(Program).Assembly.GetName().Version}  ·  settings: {AppPaths.Dir}",
            Anchor = AnchorStyles.Left,
            Margin = new Padding(14, 0, 0, 8),
        };
        var btnSave = new RoundedButton
        {
            Text = "Save & apply",
            Primary = true,
            Size = new Size(132, 36),
            Margin = new Padding(10, 2, 0, 0),
        };
        btnSave.Click += (_, _) => Save();
        var btnRevert = new RoundedButton
        {
            Text = "Revert to current",
            Size = new Size(150, 36),
            Margin = new Padding(0, 2, 0, 0),
        };
        btnRevert.Click += (_, _) => LoadInputs();
        var btns = new FlowLayoutPanel
        {
            AutoSize = true,
            FlowDirection = FlowDirection.RightToLeft,   // Save rightmost, Revert left of it
            WrapContents = false,
            BackColor = Theme.WindowBack,
            Anchor = AnchorStyles.Right,
            Margin = new Padding(0, 11, 14, 0),
        };
        btns.Controls.AddRange(new Control[] { btnSave, btnRevert });
        footer.Controls.Add(ver, 0, 0);
        footer.Controls.Add(btns, 1, 0);

        // ---------- scrollable body: two number cards + mode card ----------
        var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = Theme.WindowBack };
        var content = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 3,
            BackColor = Theme.WindowBack,
            Padding = new Padding(12, 12, 12, 2),
        };
        for (int i = 0; i < 3; i++) content.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        content.Controls.Add(NumbersCard("POWER & TIMING", new (string, NumericUpDown)[]
        {
            ("Shut down after (min on battery)", _nudDelay),
            ("Final warning lead (s)", _nudLead),
            ("AC-loss debounce (s)", _nudDebounce),
            ("Post-restore hold window (s)", _nudHold),
        }), 0, 0);
        content.Controls.Add(NumbersCard("BATTERY & POSTPONE", new (string, NumericUpDown)[]
        {
            ("Low battery triggers at %", _nudLowPct),
            ("Emergency floor %", _nudFloor),
            ("Postpone step (min)", _nudPostStep),
            ("Postpone max uses", _nudPostMax),
        }), 0, 1);
        content.Controls.Add(ModeCard(), 0, 2);
        scroll.Controls.Add(content);

        // Dock order: last added docks first → header top, footer bottom, scroll fills.
        Controls.Add(scroll);
        Controls.Add(footer);
        Controls.Add(header);

        LoadInputs();
    }

    private static NumericUpDown Nud(int min, int max, int inc = 1) => new()
    {
        Minimum = min,
        Maximum = max,
        Increment = inc,
        Width = 96,
        BackColor = Theme.Inset,
        ForeColor = Theme.TextPrimary,
        BorderStyle = BorderStyle.FixedSingle,
        Margin = new Padding(0, 9, 0, 9),
    };

    /// <summary>Label column is Absolute 260px with AutoSize labels — truncation-proof
    /// at MinimumSize; the whole page scrolls when vertical space runs out.</summary>
    private static CardPanel NumbersCard(string title, (string Label, NumericUpDown Input)[] rows)
    {
        var card = new CardPanel { CardTitle = title, Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 12) };
        var t = new TableLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            RowCount = rows.Length,
            Dock = DockStyle.Fill,
            BackColor = Theme.Surface,
            Margin = new Padding(0),
        };
        t.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 260));
        t.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 130));
        for (int i = 0; i < rows.Length; i++)
        {
            t.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            var l = new Label
            {
                Text = rows[i].Label,
                AutoSize = true,
                ForeColor = Theme.TextPrimary,
                BackColor = Theme.Surface,
                Anchor = AnchorStyles.Left,
                Margin = new Padding(0, 0, 10, 0),
            };
            rows[i].Input.Anchor = AnchorStyles.Left;
            t.Controls.Add(l, 0, i);
            t.Controls.Add(rows[i].Input, 1, i);
        }
        card.Controls.Add(t);
        return card;
    }

    private CardPanel ModeCard()
    {
        var card = new CardPanel { CardTitle = "MODE", Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 6) };
        var flow = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            BackColor = Theme.Surface,
            Dock = DockStyle.Fill,
            Margin = new Padding(0),
        };
        foreach (var c in new[] { _chkTime, _chkLow, _chkDry, _chkForce, _chkAuto })
        {
            c.AutoSize = true;
            c.FlatStyle = FlatStyle.Flat;
            c.BackColor = Theme.Surface;
            c.ForeColor = Theme.TextPrimary;
            c.Margin = new Padding(0, 5, 0, 5);
            flow.Controls.Add(c);
        }
        card.Controls.Add(flow);
        return card;
    }

    // ---------------- settings load/save (semantics unchanged) ----------------
    public void LoadInputs()
    {
        var e = _cfg.Engine;
        _nudDelay.Value = e.ShutdownDelayMin;
        _nudLead.Value = e.NotifyLeadS;
        _nudDebounce.Value = e.AcLossDebounceS;
        _nudHold.Value = e.AcRestoreResetS;
        _nudPostStep.Value = e.PostponeStepMin;
        _nudPostMax.Value = e.PostponeMaxCount;
        _nudLowPct.Value = e.LowBatteryPct;
        _nudFloor.Value = e.HardFloorPct;
        _chkTime.Checked = e.TimeTriggerEnabled;
        _chkLow.Checked = e.LowBatteryEnabled;
        _chkDry.Checked = e.DryRun;
        _chkForce.Checked = e.ForceCloseApps;
        _chkAuto.Checked = _cfg.Autostart;
    }

    private void Save()
    {
        var e = _cfg.Engine;   // the SAME instance the engine reads every tick → applies live
        e.ShutdownDelayMin = (int)_nudDelay.Value;
        e.NotifyLeadS = (int)_nudLead.Value;
        e.AcLossDebounceS = (int)_nudDebounce.Value;
        e.AcRestoreResetS = (int)_nudHold.Value;
        e.PostponeStepMin = (int)_nudPostStep.Value;
        e.PostponeMaxCount = (int)_nudPostMax.Value;
        e.LowBatteryPct = (int)_nudLowPct.Value;
        e.HardFloorPct = (int)_nudFloor.Value;
        e.TimeTriggerEnabled = _chkTime.Checked;
        e.LowBatteryEnabled = _chkLow.Checked;
        e.ForceCloseApps = _chkForce.Checked;
        bool dryWas = e.DryRun;
        e.DryRun = _chkDry.Checked;
        _cfg.Autostart = _chkAuto.Checked;
        TrayApp.SetAutostart(_cfg.Autostart);

        var adjusted = e.Clamp();
        AppLog.Line("settings saved from status window" +
            (adjusted.Count > 0 ? " (adjusted: " + string.Join("; ", adjusted) + ")" : ""));
        _cfg.Save();
        if (e.DryRun && !dryWas) { try { _exec.Abort(); } catch { } }  // clear any OS countdown we armed
        LoadInputs();                       // show clamped/adjusted values
        Saved?.Invoke();
        MessageBox.Show(FindForm(), "Settings saved and applied.", "UpsWatch",
            MessageBoxButtons.OK, MessageBoxIcon.Information);
    }
}