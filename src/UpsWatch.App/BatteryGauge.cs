using System.ComponentModel;
using System.Drawing.Drawing2D;

namespace UpsWatch.App;

/// <summary>
/// Animated LCARS-style segmented battery bar.
///   - 25 rounded segments; the displayed level EASES toward the target (no jumps).
///   - Charging: a bright "scanner" sweep runs through the lit segments.
///   - Discharging: the leading partial segment breathes.
///   - Critical (&lt;20 %): whole bar pulses red.
///   - No data: dim segments + "NO DATA".
/// The animation timer only runs while the control is visible, so a hidden /
/// minimised window costs nothing. Display-only; the host pushes values.
/// </summary>
internal sealed class BatteryGauge : Control
{
    private const int Segments = 25;

    private double? _target;           // percent (0.1 resolution when analog is available)
    private double _shown;             // eased display value
    private bool _charging, _discharging;
    private readonly System.Windows.Forms.Timer _anim = new() { Interval = 33 };
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();

    /// <summary>Battery percent (null = no valid reading yet). Eased on screen.</summary>
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public double? Level
    {
        get => _target;
        set
        {
            bool first = _target is null && value is not null;
            _target = value;
            if (first && value is double v) _shown = Math.Max(0, v - 25);   // first reading: sweep up into place
        }
    }

    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool Charging { get => _charging; set => _charging = value; }

    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool Discharging { get => _discharging; set => _discharging = value; }

    public BatteryGauge()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Size = new Size(260, 34);
        MinimumSize = new Size(80, 24);
        TabStop = false;
        _anim.Tick += (_, _) => Step();
        VisibleChanged += (_, _) => _anim.Enabled = Visible && IsHandleCreated;
        HandleCreated += (_, _) => _anim.Enabled = Visible;
    }

    private void Step()
    {
        if (_target is double t)
        {
            double d = t - _shown;      // close ~12 % of the gap per frame, small minimum crawl so it settles
            if (Math.Abs(d) < 0.05) _shown = t; else _shown += d * 0.12 + Math.Sign(d) * 0.02;
        }
        if (IsHandleCreated && Visible) Invalidate();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _anim.Dispose();
        base.Dispose(disposing);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Theme.Surface);          // cards paint Surface as their face (v0.2.3 dark-rectangle bug)
        double now = _clock.Elapsed.TotalSeconds;

        var frame = new Rectangle(0, 1, Width - 1, Height - 3);
        if (frame.Width < 60 || frame.Height < 12) return;

        using (var tr = new SolidBrush(Theme.Track))
        using (var path = Theme.RoundRect(frame, frame.Height / 2))
        using (var pen = new Pen(Theme.Border, 1.2f))
        {
            g.FillPath(tr, path);
            g.DrawPath(pen, path);
        }

        var inner = new Rectangle(frame.X + 6, frame.Y + 5, frame.Width - 12, frame.Height - 10);
        float gap = 3f;
        float segW = (inner.Width - gap * (Segments - 1)) / Segments;
        if (segW < 2f) return;

        double level = _target is null ? 0 : Math.Clamp(_shown, 0, 100);
        double lit = level / 100.0 * Segments;            // fractional segment count
        Color baseC = _target is null ? Theme.TextSecondary : LevelColor(level);

        float pulse = 1f;                                  // critical pulse
        if (_target is double tv && tv < 20) pulse = 0.65f + 0.35f * (float)(0.5 + 0.5 * Math.Sin(now * 6.0));

        double scan = _charging && lit > 1 ? (now * 14.0) % (lit + 6) : -99;     // charging scanner (segments)
        float breathe = (float)(0.55 + 0.45 * Math.Sin(now * 3.2));              // discharge breathing

        Color off = Color.FromArgb(0x16, 0x1A, 0x2E);
        for (int i = 0; i < Segments; i++)
        {
            float x = inner.X + i * (segW + gap);
            var r = new RectangleF(x, inner.Y, segW, inner.Height);
            double fill = Math.Clamp(lit - i, 0, 1);
            using var sp = Theme.RoundRect(Rectangle.Round(r), 3);
            using (var offB = new SolidBrush(off)) g.FillPath(offB, sp);
            if (_target is null || fill <= 0) continue;

            Color c = Theme.Mix(Theme.Track, baseC, pulse);
            if (fill < 1)
            {
                float k = (float)fill * (_discharging ? 0.55f + 0.45f * breathe : 1f);
                c = Theme.Mix(off, c, Math.Clamp(k, 0.25f, 1f));
            }
            else if (Math.Abs(scan - i) < 2.2)
            {
                float k = (float)(1 - Math.Abs(scan - i) / 2.2);
                c = Theme.Mix(c, Color.White, 0.65f * k);
            }
            using var lg = new LinearGradientBrush(
                new RectangleF(r.X, r.Y - 1, r.Width, r.Height + 2),
                Theme.Mix(c, Color.White, 0.22f), Theme.Mix(c, Color.Black, 0.28f),
                LinearGradientMode.Vertical);
            g.FillPath(lg, sp);
        }

        if (_target is null && frame.Width > 100)
        {
            using var f = Theme.Tech(8.5f, true);
            TextRenderer.DrawText(g, "NO DATA", f, frame, Theme.TextSecondary,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        }
        else if (_charging)
        {
            float h = frame.Height - 12f, w = h * 0.58f;
            BatteryGlyph.DrawBolt(g, frame.X + (frame.Width - w) / 2f, frame.Y + (frame.Height - h) / 2f, w, h,
                Color.FromArgb(235, Color.White));
        }
    }

    /// <summary>Same thresholds as <see cref="Theme.BatteryLevelColor"/>, on a double.</summary>
    private static Color LevelColor(double p) => p > 50 ? Theme.Success : p >= 20 ? Theme.Warning : Theme.Danger;
}
