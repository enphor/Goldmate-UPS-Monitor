using System.ComponentModel;
using System.Drawing.Drawing2D;

namespace UpsWatch.App;

/// <summary>
/// Horizontal rounded-capsule battery gauge: fill = UPS pack percent
/// (green &gt;50, amber 20..50, red &lt;20), white bolt overlay while charging,
/// "NO DATA" when no valid percent has arrived from the HID link.
/// Display-only; the host pushes values from the 1 Hz refresh.
/// </summary>
internal sealed class BatteryGauge : Control
{
    private int? _percent;
    private bool _charging;

    /// <summary>UPS battery percent (null = no valid reading yet).</summary>
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int? Percent
    {
        get => _percent;
        set { if (_percent != value) { _percent = value; Invalidate(); } }
    }

    /// <summary>True while the pack reports charging → draws the bolt overlay.</summary>
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool Charging
    {
        get => _charging;
        set { if (_charging != value) { _charging = value; Invalidate(); } }
    }

    public BatteryGauge()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Size = new Size(260, 34);
        MinimumSize = new Size(80, 24);
        TabStop = false;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        // Gauges live inside CardPanels, which paint Theme.Surface as the card
        // face; clearing with Parent.BackColor (WindowBack) left a dark
        // rectangle around the capsule (v0.2.3 report).
        g.Clear(Theme.Surface);

        var cap = new Rectangle(0, 1, Width - 1, Height - 3);
        if (cap.Width < 40 || cap.Height < 12) return;

        // track + border (full capsule)
        using (var path = Theme.RoundRect(cap, cap.Height / 2))
        using (var track = new SolidBrush(Theme.Track))
        using (var border = new Pen(Theme.Border, 1.2f))
        {
            g.FillPath(track, path);
            g.DrawPath(border, path);
        }

        if (_percent is int p)
        {
            p = Math.Clamp(p, 0, 100);
            var inner = new Rectangle(cap.X + 3, cap.Y + 3, cap.Width - 6, cap.Height - 6);
            int fw = (int)Math.Round(inner.Width * p / 100f);
            if (fw >= 6)
            {
                var fr = new Rectangle(inner.X, inner.Y, fw, inner.Height);
                var c = Theme.BatteryLevelColor(p);
                var gradRect = new Rectangle(fr.X, fr.Y - 1, Math.Max(1, fr.Width), fr.Height + 2);
                using var lg = new LinearGradientBrush(gradRect,
                    Theme.Mix(c, Color.White, 0.32f), Theme.Mix(c, Color.Black, 0.20f),
                    LinearGradientMode.Vertical);
                using var fp = Theme.RoundRect(fr, inner.Height / 2);
                g.FillPath(lg, fp);
            }
        }
        else if (cap.Width > 100)
        {
            using var f = new Font("Segoe UI", 8f, FontStyle.Bold);
            TextRenderer.DrawText(g, "NO DATA", f, cap, Theme.TextSecondary,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                TextFormatFlags.NoPrefix);
        }

        if (_charging)
        {
            float h = cap.Height - 10f, w = h * 0.58f;
            float cx = cap.X + (cap.Width - w) / 2f, cy = cap.Y + (cap.Height - h) / 2f;
            BatteryGlyph.DrawBolt(g, cx, cy, w, h, Color.FromArgb(240, Color.White));
        }
    }
}
