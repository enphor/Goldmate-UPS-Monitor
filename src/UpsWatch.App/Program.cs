using UpsWatch.Core;

namespace UpsWatch.App;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        // UpsWatch.exe --postpone  ->  tell the running tray instance to postpone, then exit.
        if (args.Contains("--postpone", StringComparer.OrdinalIgnoreCase))
        {
            uint msg = Win32.RegisterWindowMessageW("UpsWatch_Postpone");
            Win32.SendMessageTimeoutW((nint)0xffff /*HWND_BROADCAST*/, msg, 0, 0, 0 /*SMTO_NORMAL*/, 2000, out _);
            return;
        }

        using var mutex = new Mutex(true, @"Local\UpsWatch.SingleInstance", out bool fresh);
        if (!fresh)
        {
            MessageBox.Show("UpsWatch is already running in the system tray.", "UpsWatch",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        ApplicationConfiguration.Initialize();

        var cfg = AppSettings.Load();
        AppLog.Line($"=== UpsWatch {typeof(Program).Assembly.GetName().Version} starting (pid {Environment.ProcessId}) ===");
        AppLog.Line($"config: delay={cfg.Engine.ShutdownDelayMin}m low={cfg.Engine.LowBatteryPct}% floor={cfg.Engine.HardFloorPct}% " +
                    $"lead={cfg.Engine.NotifyLeadS}s debounce={cfg.Engine.AcLossDebounceS}s dryRun={cfg.Engine.DryRun}");

        var clock = new SystemClock();
        var poller = new HidPoller(cfg.VendorId, cfg.ProductId);
        var exec = new ShutdownExecutor();
        var engine = new ShutdownEngine(cfg.Engine, clock, exec, new JsonStateStore());
        var arbiter = new Arbiter(clock, poller);

        if (cfg.Autostart) SetAutostart(true);

        poller.Start();
        using var tray = new TrayApp(cfg, engine, poller, arbiter, exec);
        Application.Run(tray);
        TrayApp.LoopDrained.Set();
        poller.Dispose();
        AppLog.Line("=== UpsWatch exited ===");
    }

    private static void SetAutostart(bool on)
    {
        try
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Run", true);
            if (on) k?.SetValue("UpsWatch", $"\"{Environment.ProcessPath}\"");
        }
        catch (Exception ex) { AppLog.Line("autostart: " + ex.Message); }
    }
}

/// <summary>Tray icon drawn in code (battery outline + charge bar) — no asset files.</summary>
internal static class BatteryIcon
{
    public static Icon Make()
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var outline = new Pen(Color.FromArgb(30, 30, 30), 2.5f);
            using var fill = new SolidBrush(Color.FromArgb(40, 170, 70));
            g.RoundedRectFill(fill, 5, 9, 19, 14, 3);       // charge level (full)
            g.RoundedRect(outline, 4, 8, 21, 16, 4);         // battery body
            g.FillRectangle(fill, 26, 13, 3, 6);             // terminal nub
        }
        nint hIcon = bmp.GetHicon();
        return Icon.FromHandle(hIcon);
    }

    private static void RoundedRectFill(this Graphics g, Brush b, int x, int y, int w, int h, int r)
    {
        using var p = Round(x, y, w, h, r);
        g.FillPath(b, p);
    }
    private static void RoundedRect(this Graphics g, Pen p, int x, int y, int w, int h, int r)
    {
        using var path = Round(x, y, w, h, r);
        g.DrawPath(p, path);
    }
    private static System.Drawing.Drawing2D.GraphicsPath Round(int x, int y, int w, int h, int r)
    {
        var p = new System.Drawing.Drawing2D.GraphicsPath();
        p.AddArc(x, y, r * 2, r * 2, 180, 90);
        p.AddArc(x + w - r * 2, y, r * 2, r * 2, 270, 90);
        p.AddArc(x + w - r * 2, y + h - r * 2, r * 2, r * 2, 0, 90);
        p.AddArc(x, y + h - r * 2, r * 2, r * 2, 90, 90);
        p.CloseFigure();
        return p;
    }
}
