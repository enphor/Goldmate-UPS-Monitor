using System.ComponentModel;
using System.Drawing.Drawing2D;
using UpsWatch.Core;

namespace UpsWatch.App;

/// <summary>
/// Scrolling trend graph (used for UPS output voltage). Draws a glowing line over
/// a faint grid, shades the nominal band, colors on-battery spans differently,
/// pulses a marker on the newest sample, and shows min/avg/max for the visible
/// window. Click a range chip (5 m / 30 m / 2 h) to change the window.
/// The y-range auto-fits with a minimum span so a flat 120 V line doesn't zoom
/// into noise. Display-only; the host feeds the shared TrendSeries.
/// </summary>
internal sealed class TrendGraph : Control
{
    private static readonly (string Label, long Ms)[] Ranges =
        { ("5 MIN", 5 * 60_000L), ("30 MIN", 30 * 60_000L), ("2 HR", 2 * 3_600_000L) };

    private readonly System.Windows.Forms.Timer _anim = new() { Interval = 66 };
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    private readonly Rectangle[] _chips = new Rectangle[3];
    private int _range = 1;

    /// <summary>Series to plot (set once by the host).</summary>
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public TrendSeries? Series { get; set; }

    /// <summary>Unit suffix for labels.</summary>
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string Unit { get; set; } = "V";

    /// <summary>Nominal operating band (shaded). 120 V mains: 108..132 (±10 %).</summary>
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public (double Lo, double Hi) Nominal { get; set; } = (108, 132);

    public TrendGraph()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Size = new Size(400, 160);
        MinimumSize = new Size(160, 90);
        Cursor = Cursors.Default;
        TabStop = false;
        _anim.Tick += (_, _) => { if (IsHandleCreated && Visible) Invalidate(); };
        VisibleChanged += (_, _) => _anim.Enabled = Visible && IsHandleCreated;
        HandleCreated += (_, _) => _anim.Enabled = Visible;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _anim.Dispose();
        base.Dispose(disposing);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        Cursor = Array.Exists(_chips, c => c.Contains(e.Location)) ? Cursors.Hand : Cursors.Default;
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        for (int i = 0; i < _chips.Length; i++)
            if (_chips[i].Contains(e.Location)) { _range = i; Invalidate(); return; }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Theme.Surface);
        double secs = _clock.Elapsed.TotalSeconds;

        using var small = Theme.Tech(8f, true);
        using var tiny = Theme.Tech(7.5f);

        // ---- range chips (top-left) ----
        int cx = 0;
        for (int i = 0; i < Ranges.Length; i++)
        {
            var sz = TextRenderer.MeasureText(Ranges[i].Label, small, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding);
            _chips[i] = new Rectangle(cx, 0, sz.Width + 18, sz.Height + 6);
            bool on = i == _range;
            using (var p = Theme.RoundRect(_chips[i], _chips[i].Height / 2))
            using (var b = new SolidBrush(on ? Theme.Sky : Theme.BtnSecondary))
                g.FillPath(b, p);
            TextRenderer.DrawText(g, Ranges[i].Label, small, _chips[i], on ? Color.FromArgb(0x05, 0x10, 0x1A) : Theme.TextSecondary,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            cx += _chips[i].Width + 6;
        }
        int topPad = _chips[0].Height + 8;

        var win = Ranges[_range].Ms;
        long nowMs = Environment.TickCount64;
        var pts = Series?.Window(nowMs, win) ?? new List<TrendSample>();
        var stats = TrendSeries.Stats(pts);

        // ---- min/avg/max readout (top-right) ----
        if (stats is { } st)
        {
            string txt = $"MIN {st.Min:F1}   AVG {st.Avg:F1}   MAX {st.Max:F1} {Unit}";
            TextRenderer.DrawText(g, txt, small, new Rectangle(cx, 0, Width - cx, _chips[0].Height), Theme.TextSecondary,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }

        // ---- plot area ----
        var flagsNP = TextFormatFlags.NoPadding;
        var big = new Size(int.MaxValue, int.MaxValue);
        int tinyH = TextRenderer.MeasureText("0", tiny, big, flagsNP).Height;
        int left = TextRenderer.MeasureText("000", tiny, big, flagsNP).Width + 14;   // y-label gutter
        int right = TextRenderer.MeasureText("NOW", tiny, big, flagsNP).Width / 2 + 6; // room for half of the "NOW" label
        int bottom = tinyH + 8;                                                       // x-label row
        var plot = new Rectangle(left, topPad, Width - left - right, Height - topPad - bottom);
        if (plot.Width < 40 || plot.Height < 30) return;

        // y-range with a minimum span
        double lo, hi;
        if (stats is { } s2)
        {
            double mid = (s2.Min + s2.Max) / 2, span = Math.Max(6.0, (s2.Max - s2.Min) * 1.4);
            lo = mid - span / 2; hi = mid + span / 2;
        }
        else { lo = 112; hi = 128; }

        float Y(double v) => plot.Bottom - (float)((v - lo) / (hi - lo) * plot.Height);
        float X(long t) => plot.Right - (float)((nowMs - t) / (double)win * plot.Width);

        // nominal band
        float yHi = Math.Clamp(Y(Nominal.Hi), plot.Top, plot.Bottom), yLo = Math.Clamp(Y(Nominal.Lo), plot.Top, plot.Bottom);
        if (yLo > yHi)
            using (var band = new SolidBrush(Color.FromArgb(22, Theme.Success)))
                g.FillRectangle(band, plot.Left, yHi, plot.Width, yLo - yHi);

        // grid + y labels
        using (var grid = new Pen(Color.FromArgb(48, Theme.Border), 1f) { DashStyle = DashStyle.Dot })
        {
            double step = NiceStep((hi - lo) / 4);
            for (double v = Math.Ceiling(lo / step) * step; v <= hi; v += step)
            {
                float y = Y(v);
                g.DrawLine(grid, plot.Left, y, plot.Right, y);
                var yl = v.ToString("F0");
                var ysz = TextRenderer.MeasureText(yl, tiny, big, flagsNP);
                int yy = (int)Math.Clamp(y - ysz.Height / 2f, 0, Height - ysz.Height);
                TextRenderer.DrawText(g, yl, tiny, new Point(left - 6 - ysz.Width, yy), Theme.TextSecondary, flagsNP);
            }
            // time ticks
            for (int k = 0; k <= 4; k++)
            {
                float x = plot.Left + plot.Width * k / 4f;
                g.DrawLine(grid, x, plot.Top, x, plot.Bottom);
                long ago = win - win * k / 4;
                string lbl = k == 4 ? "NOW" : ago >= 3_600_000 ? $"-{ago / 3_600_000.0:0.#}h" : ago >= 60_000 ? $"-{ago / 60_000}m" : $"-{ago / 1000}s";
                var lsz = TextRenderer.MeasureText(lbl, tiny, big, flagsNP);
                int lx0 = (int)Math.Clamp(x - lsz.Width / 2f, 0, Width - lsz.Width);   // never past the control edge
                TextRenderer.DrawText(g, lbl, tiny, new Point(lx0, plot.Bottom + 4), Theme.TextSecondary, flagsNP);
            }
        }
        using (var frame = new Pen(Theme.Border, 1f))
            g.DrawRectangle(frame, plot);

        if (pts.Count < 2)
        {
            TextRenderer.DrawText(g, pts.Count == 0 ? "AWAITING TELEMETRY" : "COLLECTING…", small, plot, Theme.TextSecondary,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            return;
        }

        // ---- line: split into runs of equal OnBattery so mains = sky, battery = orange ----
        g.SetClip(plot);
        int i0 = 0;
        for (int i = 1; i <= pts.Count; i++)
        {
            if (i < pts.Count && pts[i].OnBattery == pts[i0].OnBattery) continue;
            int iEnd = Math.Min(i, pts.Count - 1);              // include the joining point
            var run = new List<PointF>();
            for (int k = i0; k <= iEnd; k++) run.Add(new PointF(X(pts[k].TMs), Y(pts[k].Value)));
            if (run.Count >= 2)
            {
                Color c = pts[i0].OnBattery ? Theme.Accent : Theme.Sky;
                using (var glow = new Pen(Color.FromArgb(46, c), 7f) { LineJoin = LineJoin.Round })
                    g.DrawLines(glow, run.ToArray());
                using (var line = new Pen(c, 2f) { LineJoin = LineJoin.Round })
                    g.DrawLines(line, run.ToArray());
                // area fill under run
                var poly = new List<PointF>(run) { new(run[^1].X, plot.Bottom), new(run[0].X, plot.Bottom) };
                using var fillB = new LinearGradientBrush(plot, Color.FromArgb(54, c), Color.FromArgb(0, c), LinearGradientMode.Vertical);
                g.FillPolygon(fillB, poly.ToArray());
            }
            i0 = i;
        }
        g.ResetClip();

        // ---- newest-sample marker with expanding pulse ring ----
        var last = pts[^1];
        float lx = X(last.TMs), ly = Y(last.Value);
        Color lc = last.OnBattery ? Theme.Accent : Theme.Sky;
        float ph = (float)(secs % 1.6 / 1.6);
        using (var ring = new Pen(Color.FromArgb((int)(150 * (1 - ph)), lc), 1.6f))
            g.DrawEllipse(ring, lx - 4 - ph * 10, ly - 4 - ph * 10, 8 + ph * 20, 8 + ph * 20);
        using (var dot = new SolidBrush(Color.White)) g.FillEllipse(dot, lx - 3, ly - 3, 6, 6);
        using (var dotRing = new Pen(lc, 2f)) g.DrawEllipse(dotRing, lx - 4, ly - 4, 8, 8);

        string cur = $"{last.Value:F1} {Unit}";
        var cs = TextRenderer.MeasureText(cur, small, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding);
        int tx = (int)Math.Min(lx - cs.Width - 10, plot.Right - cs.Width - 6);
        int ty = (int)Math.Clamp(ly - cs.Height - 8, plot.Top + 2, plot.Bottom - cs.Height - 2);
        TextRenderer.DrawText(g, cur, small, new Point(Math.Max(plot.Left + 4, tx), ty), Theme.TextPrimary, TextFormatFlags.NoPadding);
    }

    private static double NiceStep(double raw)
    {
        double p = Math.Pow(10, Math.Floor(Math.Log10(Math.Max(raw, 1e-6))));
        double f = raw / p;
        return (f < 1.5 ? 1 : f < 3.5 ? 2 : f < 7.5 ? 5 : 10) * p;
    }
}
