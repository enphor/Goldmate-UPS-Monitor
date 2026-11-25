using System.Diagnostics;
using Microsoft.Win32;
using UpsWatch.Core;

namespace UpsWatch.App;

/// <summary>
/// Hidden top-level window (real HWND — message-only windows do NOT receive
/// WM_POWERBROADCAST) hosting the tray icon and the 1-Hz engine loop.
/// All engine calls happen on this UI thread; the HID poller only publishes state.
/// </summary>
internal sealed class TrayApp : Form
{
    private readonly AppSettings _cfg;
    private readonly ShutdownEngine _engine;
    private readonly HidPoller _poller;
    private readonly Arbiter _arbiter;
    private readonly ShutdownExecutor _exec;
    private readonly NotifyIcon _ni;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };
    private readonly ToolStripMenuItem _statusItem, _postponeItem, _dryItem, _autoItem;
    private readonly uint _postponeMsg = Win32.RegisterWindowMessageW("UpsWatch_Postpone");
    private bool _allowVisible;
    private EngineMode _lastNotified = EngineMode.OnAc;
    private StatusWindow? _win;

    private StatusWindow EnsureWindow()
    {
        if (_win is { IsDisposed: true }) _win = null;
        if (_win == null)
        {
            _win = new StatusWindow(_cfg, _engine, _poller, _exec);
            _win.SettingsApplied += () =>
            {
                _dryItem.Checked = _cfg.Engine.DryRun;
                _autoItem.Checked = _cfg.Autostart;
            };
            _win.FormClosed += (_, _) => _win = null;
        }
        return _win;
    }

    private void ToggleStatusWindow()
    {
        var w = EnsureWindow();
        if (w.Visible) w.Hide();
        else { w.Show(); w.BringToFront(); w.Activate(); }
    }

    private void OpenSettingsWindow()
    {
        var w = EnsureWindow();
        w.Show();
        w.OpenSettings();
        w.Activate();
    }

    public TrayApp(AppSettings cfg, ShutdownEngine engine, HidPoller poller, Arbiter arbiter, ShutdownExecutor exec)
    {
        _cfg = cfg; _engine = engine; _poller = poller; _arbiter = arbiter; _exec = exec;
        Text = "UpsWatch";
        ShowInTaskbar = false;
        FormBorderStyle = FormBorderStyle.FixedToolWindow;
        Opacity = 0; MinimizeBox = false; MaximizeBox = false;
        Size = new Size(0, 0);

        _statusItem = new ToolStripMenuItem("—") { Enabled = false };
        _postponeItem = new ToolStripMenuItem($"Postpone (+{cfg.Engine.PostponeStepMin} min)", null, OnPostpone);
        _dryItem = new ToolStripMenuItem("Dry run (test mode, no real shutdown)") { CheckOnClick = true, Checked = cfg.Engine.DryRun };
        _dryItem.Click += (_, _) => { cfg.Engine.DryRun = _dryItem.Checked; cfg.Save(); if (cfg.Engine.DryRun) _exec.Abort(); AppLog.Line($"DryRun -> {cfg.Engine.DryRun}"); };
        _autoItem = new ToolStripMenuItem("Start with Windows") { CheckOnClick = true, Checked = cfg.Autostart };
        _autoItem.Click += (_, _) => { cfg.Autostart = _autoItem.Checked; SetAutostart(cfg.Autostart); cfg.Save(); };

        var menu = new ContextMenuStrip();
        menu.Items.Add(_statusItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Open status window", null, (_, _) => ToggleStatusWindow());
        menu.Items.Add("Settings…", null, (_, _) => OpenSettingsWindow());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_postponeItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_dryItem);
        menu.Items.Add(_autoItem);
        menu.Items.Add("Open log folder", null, (_, _) =>
            Process.Start("explorer.exe", AppPaths.Dir));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, OnExit);

        _ni = new NotifyIcon
        {
            Icon = BatteryIcon.Make(),
            Text = "UpsWatch",
            Visible = true,
            ContextMenuStrip = menu,
        };
        _ni.MouseUp += (_, e) => { if (e.Button == MouseButtons.Left) ToggleStatusWindow(); };

        _engine.Changed += OnEngineEvent;
        _timer.Tick += (_, _) => PumpOnce();
        _timer.Start();
        PumpOnce();
    }

    // Never actually show the window (hidden top-level HWND keeps power broadcasts).
    // CRITICAL: the handle MUST still be created — without an HWND the form can
    // never close (Exit left a live process behind, field bug v0.1.3) and
    // WM_POWERBROADCAST/WM_DEVICECHANGE never reach WndProc.
    protected override void SetVisibleCore(bool visible)
    {
        if (!_allowVisible)
        {
            visible = false;
            if (!IsHandleCreated) CreateHandle();
        }
        base.SetVisibleCore(visible);
    }

    /// <summary>One second of work: snapshot -> engine -> UI. Also called on
    /// WM_POWERBROADCAST so AC transitions react instantly, not up to 1 s later.</summary>
    private void PumpOnce()
    {
        try
        {
            var snap = _arbiter.Build();
            _engine.Feed(snap);
            _engine.Tick();
        }
        catch (Exception ex) { AppLog.Line("pump: " + ex); }
        UpdateUi();
    }

    private void UpdateUi()
    {
        var (hid, _, lost) = _poller.State;
        int? pct = hid?.RemainingPctValid;
        string head, tail;
        if (_engine.Mode == EngineMode.AcHold)
        {
            // AC is back; engine still HOLDS the old deadline for a credit window
            // (a new outage within it resumes the original countdown). Say "hold",
            // never "shutdown in" — on AC that wording alarmed users in the field.
            head = "AC restored — holding countdown";
            tail = _engine.HoldRemainingMs is long hr
                ? $" | hold ends in {Fmt(hr)}" : "";
        }
        else
        {
            bool onBattery = _engine.Mode is not EngineMode.OnAc;
            head = onBattery ? "ON BATTERY" : (lost ? "UPS link lost" : "Mains OK");
            tail = _engine.DueMs is long due ? $" | shutdown in {Fmt(Math.Max(0, due - Environment.TickCount64))}" : "";
        }
        string tip = $"UpsWatch — {head}" + (pct != null ? $" | UPS {pct}%" : "") + tail;
        if (tip.Length > 127) tip = tip[..127];
        _ni.Text = tip;
        _statusItem.Text = tip;
        _postponeItem.Enabled = _engine.CanPostpone;
        _postponeItem.Text = _engine.CanPostpone
            ? $"Postpone (+{_cfg.Engine.PostponeStepMin} min)"
            : _engine.PostponesUsed >= _cfg.Engine.PostponeMaxCount
                ? $"Postpone — limit reached ({_engine.PostponesUsed}/{_cfg.Engine.PostponeMaxCount})"
                : _engine.Mode is EngineMode.OnAc or EngineMode.AcHold
                    ? "Postpone — only during a battery countdown"
                    : "Postpone — emergency countdowns can't be postponed";
    }

    private static string Fmt(long ms)
    {
        var t = TimeSpan.FromMilliseconds(ms);
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes:D2}m" : $"{(int)t.TotalMinutes}:{t.Seconds:D2}";
    }

    // ---------------- engine events -> toasts ----------------
    private void OnEngineEvent(EngineEvent e)
    {
        string dry = _cfg.Engine.DryRun ? " [DRY RUN]" : "";
        AppLog.Line($"event {e.Kind} mode={e.Mode} reason='{e.Reason}'");
        (string, ToolTipIcon)? toast = e.Kind switch
        {
            "resume-restored" => ("Recovered UPS outage countdown from before restart.", ToolTipIcon.Info),
            "postpone" => ($"Shutdown postponed +{_cfg.Engine.PostponeStepMin} min.{dry}", ToolTipIcon.Info),
            "would-shutdown" => ($"Would shut down now — {e.Reason}.", ToolTipIcon.Error),
            "abort" when _lastNotified is EngineMode.Notice or EngineMode.Lead or EngineMode.FastPath
                or EngineMode.HardFloor or EngineMode.Committed
                => ("AC power restored — shutdown cancelled.", ToolTipIcon.Info),
            "mode" => ModeToast(e),
            _ => null,
        };
        if (e.Kind is "mode" or "abort") _lastNotified = _engine.Mode == EngineMode.AcHold ? _lastNotified : e.Mode;
        if (e.Kind == "abort" && _engine.Mode == EngineMode.OnAc) _lastNotified = EngineMode.OnAc;
        if (toast != null) _ni.ShowBalloonTip(5000, "UpsWatch", toast.Value.Item1 + dry, toast.Value.Item2);
    }

    private (string, ToolTipIcon)? ModeToast(EngineEvent e) => e.Mode switch
    {
        EngineMode.Debounce => ($"Power outage detected. Waiting {_cfg.Engine.AcLossDebounceS}s to confirm.", ToolTipIcon.Info),
        EngineMode.Notice => ($"On battery — shutting down in {_cfg.Engine.ShutdownDelayMin} min if power doesn't return.", ToolTipIcon.Info),
        EngineMode.Lead => ($"Shutting down in ~{_cfg.Engine.NotifyLeadS}s: {e.Reason}. Right-click tray icon to postpone.", ToolTipIcon.Warning),
        EngineMode.FastPath => ($"{e.Reason} — shutting down in 30s.", ToolTipIcon.Warning),
        EngineMode.HardFloor => ($"EMERGENCY: {e.Reason} — shutting down now.", ToolTipIcon.Error),
        EngineMode.Committed => ($"Shutting down: {e.Reason}", ToolTipIcon.Error),
        _ => null,
    };

    // ---------------- window messages ----------------
    protected override void WndProc(ref Message m)
    {
        switch (m.Msg)
        {
            case Win32.WM_POWERBROADCAST when m.WParam == Win32.PBT_APMPOWERSTATUSCHANGE:
                PumpOnce(); // AC↔battery edge: react now, not up to 1 s later
                break;
            case Win32.WM_DEVICECHANGE when m.WParam == Win32.DBT_DEVICEARRIVAL || m.WParam == Win32.DBT_DEVICEREMOVECOMPLETE:
                AppLog.Line($"device {(m.WParam == Win32.DBT_DEVICEARRIVAL ? "arrived" : "removed")} — HID rescan");
                _poller.Rescan();
                break;
            default:
                if (m.Msg == _postponeMsg) DoPostpone();
                break;
        }
        base.WndProc(ref m);
    }

    // ---------------- menu actions ----------------
    private void OnPostpone(object? s, EventArgs e) => DoPostpone();

    private void DoPostpone()
    {
        if (_engine.Postpone())
            _ni.ShowBalloonTip(4000, "UpsWatch",
                $"Shutdown postponed +{_cfg.Engine.PostponeStepMin} min. Postpones used: {_engine.PostponesUsed}/{_cfg.Engine.PostponeMaxCount}.",
                ToolTipIcon.Info);
        else
            _ni.ShowBalloonTip(3000, "UpsWatch", "Can't postpone right now (not in a postponable countdown).", ToolTipIcon.Info);
    }

    private void OnExit(object? s, EventArgs e)
    {
        bool armed = _engine.Armed && !_cfg.Engine.DryRun;
        if (armed)
        {
            var r = MessageBox.Show(
                "A shutdown countdown is currently armed in Windows.\n\n" +
                "Exit anyway? The OS countdown KEEPS RUNNING and the PC will still shut down.\n" +
                "(Choose No, then let AC return first, to cancel it safely.)",
                "UpsWatch", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
            if (r != DialogResult.Yes) return;
        }
        else
        {
            try { _exec.Abort(); } catch { } // clear any stale countdown when safe
        }
        _timer.Stop();
        AppLog.Line("exit requested from tray menu");
        _ni.Visible = false;
        _win?.Dispose();
        _allowVisible = true;
        Close();
        Application.Exit();
        // Watchdog: if the message loop refuses to drain for any reason, end the
        // process cleanly after 3 s so Exit always works (field bug v0.1.3).
        var watchdog = new Thread(() =>
        {
            if (!LoopDrained.Wait(3000)) Environment.Exit(0);
        })
        { IsBackground = false, Name = "ExitWatchdog" };
        watchdog.Start();
    }

    /// <summary>Set by Program once Application.Run has returned.</summary>
    public static readonly ManualResetEventSlim LoopDrained = new(false);

    internal static void SetAutostart(bool on)
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true);
            if (k == null) return;
            if (on) k.SetValue("UpsWatch", $"\"{Environment.ProcessPath}\"");
            else k.DeleteValue("UpsWatch", false);
        }
        catch (Exception ex) { AppLog.Line("autostart: " + ex.Message); }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _timer.Dispose(); _ni.Dispose(); }
        base.Dispose(disposing);
    }
}
