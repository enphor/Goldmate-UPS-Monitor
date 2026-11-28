using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace UpsWatch.App;

/// <summary>
/// Visual-only theming helpers for the "futuristic Windows 11 dark" look:
/// palette, rounded-rectangle geometry, card panels, owner-drawn flat buttons
/// and the DWM dark-title-bar switch. No application behavior lives here.
/// </summary>
internal static class Theme
{
    // ---- palette: LCARS-inspired (near-black field, orange / lavender / sky accents) ----
    public static readonly Color WindowBack = Color.FromArgb(0x05, 0x06, 0x0D);
    public static readonly Color Surface = Color.FromArgb(0x0D, 0x10, 0x1E);
    public static readonly Color Border = Color.FromArgb(0x2A, 0x2F, 0x52);
    public static readonly Color TextPrimary = Color.FromArgb(0xEE, 0xF1, 0xFF);
    public static readonly Color TextSecondary = Color.FromArgb(0x9A, 0xA6, 0xC8);
    public static readonly Color Accent = Color.FromArgb(0xFF, 0x99, 0x33);        // LCARS orange
    public static readonly Color AccentHover = Color.FromArgb(0xFF, 0xB3, 0x66);
    public static readonly Color Lavender = Color.FromArgb(0xCC, 0x99, 0xCC);
    public static readonly Color Sky = Color.FromArgb(0x7F, 0xC4, 0xFF);
    public static readonly Color Peach = Color.FromArgb(0xFF, 0xCC, 0x99);
    public static readonly Color Success = Color.FromArgb(0x7F, 0xE0, 0xA8);
    public static readonly Color Warning = Color.FromArgb(0xFF, 0xCC, 0x55);
    public static readonly Color Danger = Color.FromArgb(0xFF, 0x5C, 0x5C);
    public static readonly Color BtnSecondary = Color.FromArgb(0x1A, 0x1E, 0x36);
    public static readonly Color BtnSecondaryHover = Color.FromArgb(0x27, 0x2D, 0x4E);
    public static readonly Color HeaderBack = Color.FromArgb(0x08, 0x09, 0x14);   // app header bar
    public static readonly Color Inset = Color.FromArgb(0x08, 0x0A, 0x16);        // sunken wells: log view, inputs
    public static readonly Color Track = Color.FromArgb(0x04, 0x05, 0x0B);        // gauge track (darkest)
    public static readonly Color LogText = Color.FromArgb(0xC4, 0xCC, 0xEB);      // default log line

    /// <summary>Linear blend of two colors (t=0 → a, t=1 → b).</summary>
    public static Color Mix(Color a, Color b, float t) => Color.FromArgb(
        a.A + (int)((b.A - a.A) * t),
        a.R + (int)((b.R - a.R) * t),
        a.G + (int)((b.G - a.G) * t),
        a.B + (int)((b.B - a.B) * t));

    /// <summary>Display-level battery color: green &gt;50, amber 20..50, red &lt;20, gray unknown.</summary>
    public static Color BatteryLevelColor(int? pct) =>
        pct is not int p ? TextSecondary : p > 50 ? Success : p >= 20 ? Warning : Danger;

    // ---- icon fonts (Segoe Fluent Icons on Win11, Segoe MDL2 Assets on Win10) ----
    private static readonly Lazy<string?> IconFamily = new(() =>
    {
        foreach (var name in new[] { "Segoe Fluent Icons", "Segoe MDL2 Assets" })
        {
            try
            {
                // GDI+ silently substitutes a missing family — detect via the created font's real name.
                using var probe = new Font(name, 9f);
                if (string.Equals(probe.Name, name, StringComparison.OrdinalIgnoreCase)) return name;
            }
            catch { /* GDI+ not ready or family missing — try the next one */ }
        }
        return null;
    });

    /// <summary>True when a Segoe symbol font is available (callers fall back to text labels otherwise).</summary>
    public static bool HasIcons => IconFamily.Value != null;

    /// <summary>Symbol font at the given size, or null when no icon font exists.</summary>
    public static Font? IconFont(float size) =>
        IconFamily.Value is string name ? new Font(name, size) : null;

    private static readonly Lazy<string> TechFamily = new(() =>
    {
        foreach (var name in new[] { "Bahnschrift", "Segoe UI Semibold", "Segoe UI" })
        {
            try
            {
                using var probe = new Font(name, 9f);
                if (string.Equals(probe.Name, name, StringComparison.OrdinalIgnoreCase)) return name;
            }
            catch { /* try next */ }
        }
        return "Segoe UI";
    });

    /// <summary>Technical display face (Bahnschrift, DIN-like) with Segoe fallback; caller disposes.</summary>
    public static Font Tech(float size, bool bold = false) =>
        new(TechFamily.Value, size, bold ? FontStyle.Bold : FontStyle.Regular);

    /// <summary>"Segoe UI Semibold" when installed; bold Segoe UI otherwise.</summary>
    public static Font UiSemibold(float size)
    {
        try
        {
            using var probe = new Font("Segoe UI Semibold", size);
            if (string.Equals(probe.Name, "Segoe UI Semibold", StringComparison.OrdinalIgnoreCase))
                return new Font("Segoe UI Semibold", size);
        }
        catch { /* family missing — fall through */ }
        return new Font("Segoe UI", size, FontStyle.Bold);
    }

    /// <summary>GraphicsPath for a rounded rectangle (degrades to a plain rect when too small).</summary>
    public static GraphicsPath RoundRect(Rectangle r, int radius)
    {
        var path = new GraphicsPath();
        int d = radius * 2;
        if (d <= 0 || r.Width <= d || r.Height <= d)
        {
            if (r.Width > 0 && r.Height > 0) path.AddRectangle(r);
            return path;
        }
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int attributeSize);

    /// <summary>
    /// DWMWA_USE_IMMERSIVE_DARK_MODE (20): dark title bar on Windows 11 (build 22000+).
    /// Fails harmlessly (nonzero HRESULT / missing entry point) on older systems.
    /// </summary>
    public static void DarkTitleBar(IWin32Window window)
    {
        try
        {
            int useDark = 1;
            DwmSetWindowAttribute(window.Handle, 20, ref useDark, sizeof(int));
        }
        catch
        {
            // pre-Win11 or DWM disabled: the title bar simply stays light. Cosmetic only.
        }
    }
}

/// <summary>
/// A dark "card": rounded surface fill with a 1px border and a bold uppercase
/// section title preceded by a small accent bar. Children should set their
/// BackColor to <see cref="Theme.Surface"/> so they blend into the card.
/// </summary>
internal sealed class CardPanel : Panel
{
    /// <summary>Section title, drawn bold at the top-left of the card (pass it pre-uppercased).</summary>
    [System.ComponentModel.Browsable(false)]
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public string CardTitle { get; set; } = string.Empty;

    public CardPanel()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        BackColor = Theme.WindowBack;
        ForeColor = Theme.TextPrimary;
        Padding = new Padding(22, 38, 16, 14);
    }

    /// <summary>Spine / title accent color (LCARS color-coding per card).</summary>
    [System.ComponentModel.Browsable(false)]
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Color CardColor { get; set; } = Theme.Accent;

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Theme.WindowBack);

        var rect = new Rectangle(0, 0, Width - 1, Height - 1);
        using (var path = Theme.RoundRect(rect, 14))
        {
            using (var fill = new SolidBrush(Theme.Surface)) g.FillPath(fill, path);
            // colored spine on the left edge, clipped to the card's rounded outline
            var state = g.Save();
            g.SetClip(path, CombineMode.Replace);
            using (var spine = new SolidBrush(CardColor))
                g.FillRectangle(spine, 0, 0, 9, Height);
            g.Restore(state);
            using var pen = new Pen(Theme.Border);
            g.DrawPath(pen, path);
        }

        if (CardTitle.Length > 0)
        {
            using var titleFont = Theme.Tech(10f, true);
            var sz = TextRenderer.MeasureText(g, CardTitle, titleFont, new Size(int.MaxValue, int.MaxValue),
                TextFormatFlags.NoPadding);
            TextRenderer.DrawText(g, CardTitle, titleFont, new Point(22, 12),
                CardColor, TextFormatFlags.NoPadding | TextFormatFlags.Left);
            // title rail: thin line running out to a small end pill (LCARS header strip)
            int ry = 12 + sz.Height / 2;
            int x0 = 22 + sz.Width + 10, x1 = Width - 18;
            if (x1 - x0 > 30)
            {
                using var rail = new Pen(Color.FromArgb(110, CardColor), 2f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                g.DrawLine(rail, x0, ry, x1 - 34, ry);
                using var capB = new SolidBrush(Color.FromArgb(200, CardColor));
                using var capP = Theme.RoundRect(new Rectangle(x1 - 28, ry - 3, 28, 6), 3);
                g.FillPath(capB, capP);
            }
        }

        base.OnPaint(e);
    }
}

/// <summary>
/// Owner-drawn flat button with rounded corners (radius 6, radius 8 when IconOnly).
/// Primary = accent-blue fill with white text; secondary = dark fill with
/// light text, slightly lighter on hover; disabled = gray text.
/// IconOnly = square glyph button; Active = toggled-on accent ring (e.g. the
/// settings gear while the settings page is open).
/// </summary>
/// <summary>Vector glyph a <see cref="RoundedButton"/> draws instead of text.</summary>
internal enum IconGlyph { None, Clock, Gear, Back }

internal sealed class RoundedButton : Button
{
    /// <summary>Accent-filled primary action style.</summary>
    [System.ComponentModel.Browsable(false)]
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool Primary { get; set; }

    /// <summary>Square glyph-button style (radius 8).</summary>
    [System.ComponentModel.Browsable(false)]
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool IconOnly { get; set; }

    /// <summary>
    /// Icon drawn as anti-aliased GDI+ vectors (no icon font — the MDL2 text
    /// glyphs looked plain and depended on font fallback, v0.2.4 UI pass).
    /// </summary>
    [System.ComponentModel.Browsable(false)]
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public IconGlyph Glyph { get; set; } = IconGlyph.None;

    /// <summary>Toggled-on state: accent ring + accent-tinted fill.</summary>
    [System.ComponentModel.Browsable(false)]
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool Active { get; set; }

    private bool _hot;
    private bool _pressed;

    public RoundedButton()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        BackColor = Theme.Surface;
        ForeColor = Theme.TextPrimary;
        Cursor = Cursors.Hand;
        MouseEnter += (_, _) => { _hot = true; Invalidate(); };
        MouseLeave += (_, _) => { _hot = false; _pressed = false; Invalidate(); };
    }

    protected override void OnMouseDown(MouseEventArgs e)
    { base.OnMouseDown(e); _pressed = true; Invalidate(); }
    protected override void OnMouseUp(MouseEventArgs e)
    { base.OnMouseUp(e); _pressed = false; Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Parent?.BackColor ?? Theme.WindowBack);
        Color fill = Primary
            ? (Enabled ? (_hot ? Theme.AccentHover : Theme.Accent) : Theme.BtnSecondary)
            : Active
                ? Theme.Mix(Theme.BtnSecondary, Theme.Accent, _hot ? 0.34f : 0.22f)
                : (Enabled && _hot ? Theme.BtnSecondaryHover : Theme.BtnSecondary);
        if (_pressed && Enabled) fill = Theme.Mix(fill, Color.Black, 0.16f);
        Color border = Active || (Primary && Enabled) ? Theme.Accent : Theme.Border;
        Color ink = Primary
            ? (Enabled ? Color.FromArgb(0x10, 0x0A, 0x00) : Theme.TextSecondary)
            : Active
                ? Theme.AccentHover
                : (Enabled ? Theme.TextPrimary : Theme.TextSecondary);

        var rect = new Rectangle(0, 0, Width - 1, Height - 1);
        using (var path = Theme.RoundRect(rect, Math.Max(6, rect.Height / 2)))
        using (var brush = new SolidBrush(fill))
        using (var pen = new Pen(border, Active ? 1.6f : 1f))
        {
            g.FillPath(brush, path);
            g.DrawPath(pen, path);
        }

        if (Glyph != IconGlyph.None)
            DrawGlyph(g, fill, ink);
        else
            TextRenderer.DrawText(g, Text, Font, ClientRectangle, ink,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        // base.OnPaint intentionally not called: the button chrome is fully owner-drawn.
    }

    /// <summary>
    /// Crisp line-art icons sized from the button box so they scale with DPI
    /// and stay optically centred (icons are nudged 1 px down — GDI circles
    /// read top-heavy in square buttons).
    /// </summary>
    private void DrawGlyph(Graphics g, Color fill, Color ink)
    {
        float s = Math.Min(Width, Height) * 0.55f;
        float cx = Width / 2f, cy = Height / 2f + 1f;
        using var pen = new Pen(ink, Math.Max(1.8f, s * 0.10f))
        { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };

        switch (Glyph)
        {
            case IconGlyph.Clock:
            {
                float r = s / 2f;
                g.DrawEllipse(pen, cx - r, cy - r, 2 * r, 2 * r);
                // Hands at 10 o'clock (hour → 10, minute → 12). Deliberately
                // NOT tick-marked and NOT symmetric: symmetric hands read as a
                // checkmark and quarter ticks read as smiley eyes (icon QA pass).
                foreach (var (degA, lenF) in new[] { (300.0, 0.45), (0.0, 0.72) })
                {
                    double a = degA * Math.PI / 180.0;
                    g.DrawLine(pen, cx, cy,
                        cx + (float)Math.Sin(a) * r * (float)lenF,
                        cy - (float)Math.Cos(a) * r * (float)lenF);
                }
                using (var dot = new SolidBrush(ink))
                    g.FillEllipse(dot, cx - s * 0.06f, cy - s * 0.06f, s * 0.12f, s * 0.12f);
                break;
            }
            case IconGlyph.Gear:
            {
                float R = s * 0.62f, rIn = R * 0.74f;
                var pts = new List<PointF>();
                for (int k = 0; k < 8; k++)
                {
                    float a0 = k * 45f;
                    Polar(pts, cx, cy, R, a0 - 11f);  Polar(pts, cx, cy, R, a0 + 11f);
                    Polar(pts, cx, cy, rIn, a0 + 15f); Polar(pts, cx, cy, rIn, a0 + 30f);
                }
                using var gear = new GraphicsPath();
                gear.AddPolygon(pts.ToArray());
                using (var b = new SolidBrush(ink)) g.FillPath(b, gear);
                // hub: punched hole ringed in ink
                float h = R * 0.32f;
                using (var hole = new SolidBrush(fill))
                    g.FillEllipse(hole, cx - h, cy - h, 2 * h, 2 * h);
                using var hub = new Pen(ink, Math.Max(1.4f, s * 0.07f));
                g.DrawEllipse(hub, cx - h, cy - h, 2 * h, 2 * h);
                break;
            }
            case IconGlyph.Back:
            {
                using var shaft = new Pen(ink, Math.Max(1.8f, s * 0.10f))
                { StartCap = LineCap.Round, EndCap = LineCap.Round };
                g.DrawLine(shaft, cx - s * 0.36f, cy, cx + s * 0.40f, cy);
                g.DrawLines(pen, new[]
                {
                    new PointF(cx - s * 0.10f, cy - s * 0.28f),
                    new PointF(cx - s * 0.38f, cy),
                    new PointF(cx - s * 0.10f, cy + s * 0.28f),
                });
                break;
            }
        }
    }

    /// <summary>Point on a circle; angle measured from 12 o'clock, clockwise, in degrees.</summary>
    private static void Polar(List<PointF> pts, float cx, float cy, float r, float deg)
    {
        double a = deg * Math.PI / 180.0;
        pts.Add(new PointF(cx + (float)Math.Sin(a) * r, cy - (float)Math.Cos(a) * r));
    }
}
