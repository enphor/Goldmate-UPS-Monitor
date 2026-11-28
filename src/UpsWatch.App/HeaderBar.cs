using System.ComponentModel;
using System.Drawing.Drawing2D;

namespace UpsWatch.App;

/// <summary>
/// Small owner-drawn battery glyph for the header bar: fill fraction follows
/// the UPS pack percent, color follows charge level, a white bolt overlays
/// while charging, and the outline turns red when the USB link is lost.
/// Purely cosmetic — no behavior lives here.
/// </summary>
internal sealed class BatteryGlyph : Control
{
    private int? _pct;
    private bool _charging, _lost;

    public BatteryGlyph()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Size = new Size(28, 28);
        TabStop = false;
    }

    public void SetState(int? pct, bool charging, bool lost)
    {
        if (_pct == pct && _charging == charging && _lost == lost) return;
        _pct = pct; _charging = charging; _lost = lost;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Parent?.BackColor ?? Theme.HeaderBack);

        var body = new Rectangle(1, Height / 2 - 7, Width - 9, 14);
        if (body.Width < 6) return;
        Color outline = _lost ? Theme.Danger : Theme.TextSecondary;

        using (var pen = new Pen(outline, 1.6f))
        using (var path = Theme.RoundRect(body, 3))
        {
            g.DrawPath(pen, path);
        }
        using (var nub = new SolidBrush(outline))
        {
            g.FillRectangle(nub, body.Right + 2, Height / 2 - 3, 3, 6);   // terminal cap
        }

        if (!_lost && _pct is int p)
        {
            int fw = (int)Math.Round((body.Width - 6) * Math.Clamp(p, 0, 100) / 100f);
            if (fw >= 2)
            {
                var fill = new Rectangle(body.X + 3, body.Y + 3, fw, body.Height - 6);
                using var brush = new SolidBrush(Theme.BatteryLevelColor(p));
                using var fp = Theme.RoundRect(fill, 2);
                g.FillPath(brush, fp);
            }
        }

        if (_charging) DrawBolt(g, body.X + 3, body.Y + 2, body.Width - 6, body.Height - 4, Color.White);
    }

    /// <summary>Classic 6-point lightning polygon inside the given box.</summary>
    internal static void DrawBolt(Graphics g, float x, float y, float w, float h, Color color)
    {
        PointF[] pts =
        {
            new(x + w * 0.64f, y),          new(x,              y + h * 0.60f),
            new(x + w * 0.43f, y + h * 0.60f), new(x + w * 0.36f, y + h),
            new(x + w,         y + h * 0.40f), new(x + w * 0.57f, y + h * 0.40f),
        };
        using var brush = new SolidBrush(color);
        g.FillPolygon(brush, pts);
    }
}

/// <summary>
/// Top-of-window header bar: battery glyph + product name at the left,
/// postpone (clock) and settings (gear) icon buttons at the right, 1px
/// bottom border. Icon buttons degrade to text buttons when no Segoe
/// symbol font is installed (see <see cref="MakeIconButton"/>).
/// </summary>
internal sealed class HeaderBar : Panel
{
    private readonly BatteryGlyph _glyph = new();
    private readonly Label _title = new();
    private readonly Label _sub = new();

    /// <summary>Clock-glyph "Postpone now" button (host wires Click/Enabled).</summary>
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public RoundedButton PostponeButton { get; }

    /// <summary>Gear-glyph settings toggle (host wires Click; Active = settings open).</summary>
    [Browsable(false)]
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public RoundedButton GearButton { get; }

    public HeaderBar()
    {
        // NOTE: create child controls BEFORE any size change — setting Height
        // fires OnResize, which must never see null buttons (v0.2.0 crash).
        _glyph.Location = new Point(14, 14);

        _title.Text = "UPSWATCH";
        _title.Font = Theme.Tech(15f, true);
        _title.ForeColor = Theme.Accent;
        _title.AutoSize = true;
        _title.Location = new Point(48, 4);

        _sub.Text = "POWER SYSTEMS MONITOR";
        _sub.Font = Theme.Tech(8f, true);
        _sub.ForeColor = Theme.Lavender;
        _sub.AutoSize = true;
        _sub.Location = new Point(50, 32);

        PostponeButton = MakeIconButton(IconGlyph.Clock, "Postpone");   // clock + hands
        GearButton = MakeIconButton(IconGlyph.Gear, "Settings");        // cog

        Controls.AddRange(new Control[] { _glyph, _title, _sub, PostponeButton, GearButton });

        DoubleBuffered = true;
        BackColor = Theme.HeaderBack;
        Height = NeededHeight();   // now safe: OnResize sees fully-built children
        LayoutBrand();
    }

    /// <summary>
    /// Glyph + two-line brand block, vertically centred using MEASURED text
    /// heights — fixed offsets collided once display scaling enlarged the
    /// fonts (v0.2.3: "UpsWatch" ran into "UPS monitor").
    /// </summary>
    /// <summary>Header height that fits the MEASURED brand block + 4px color strip (never below 56).</summary>
    internal int NeededHeight() =>
        Math.Max(56, _title.Height + 2 + _sub.Height + 2 * 9 + 5);

    private void LayoutBrand()
    {
        int blockH = _title.Height + 2 + _sub.Height;
        int top = Math.Max(2, (Height - 5 - blockH) / 2);   // centre above the 4px strip
        _glyph.Location = new Point(14, (Height - _glyph.Height) / 2);
        _title.Location = new Point(48, top);
        _sub.Location = new Point(50, _title.Bottom + 2);
    }

    /// <summary>
    /// Square 40x40 glyph button using the first available Segoe symbol font;
    /// falls back to a wider plain-text button when no icon font exists.
    /// </summary>
    internal static RoundedButton MakeIconButton(IconGlyph icon, string fallbackText)
    {
        // Vector icons are always available — no icon-font probe anymore.
        var b = new RoundedButton { Glyph = icon, IconOnly = true, Size = new Size(40, 40) };
        if (icon == IconGlyph.None)
        {
            b.Text = fallbackText;
            b.Size = new Size(88, 36);
        }
        return b;
    }

    /// <summary>Update the header battery glyph (called from the 1 Hz refresh).</summary>
    public void SetBatteryState(int? pct, bool charging, bool lost) =>
        _glyph.SetState(pct, charging, lost);

    protected override void OnResize(EventArgs eventargs)
    {
        base.OnResize(eventargs);
        if (GearButton is null || PostponeButton is null) return;  // belt & braces during ctor
        int need = NeededHeight();
        if (Height < need) { Height = need; return; }           // re-enters OnResize with the right height
        LayoutBrand();
        int y = Math.Max(4, (Height - 5 - GearButton.Height) / 2);
        GearButton.Location = new Point(Width - 12 - GearButton.Width, y);
        PostponeButton.Location = new Point(GearButton.Left - 8 - PostponeButton.Width, y);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        // LCARS elbow strip along the bottom: orange | lavender | sky segments
        int y = Height - 5;
        int w = Width;
        using (var o = new SolidBrush(Theme.Accent)) g.FillRectangle(o, 0, y, 180, 4);
        using (var l = new SolidBrush(Theme.Lavender)) g.FillRectangle(l, 184, y, 90, 4);
        using (var k = new SolidBrush(Theme.Sky)) g.FillRectangle(k, 278, y, 40, 4);
        using (var d = new SolidBrush(Color.FromArgb(0x2A, 0x2F, 0x52))) g.FillRectangle(d, 322, y, Math.Max(0, w - 322), 4);
    }
}
