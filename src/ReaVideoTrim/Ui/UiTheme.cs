using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace ReaVideoTrim.Ui;

/// <summary>
/// One place for the editor's dark palette, fonts and small drawing helpers.
///
/// The workspace is owner-drawn: there is no theme engine here, so every colour is stated once and
/// reused. Values were chosen for a video-editing context - near-black panels so footage is judged
/// against a neutral surround, one blue accent for selection, one red for the playhead.
///
/// Mission 004B Phase 1: refined hierarchy. The original four greys (Background → Panel → PanelRaised
/// → PanelSunken) retain their public names so all existing callers continue to compile. The additions below
/// fill in gaps that produced visual inconsistency: a visible separator colour, a stronger heading
/// accent, and tighter button sizing for the timeline sub-toolbar.
/// </summary>
public static class UiTheme
{
    // ------------------------------------------------------------------ surfaces
    public static readonly Color Background  = Color.FromArgb(9, 11, 16);    // deepest: window chrome
    public static readonly Color Panel       = Color.FromArgb(16, 19, 27);   // pane background
    public static readonly Color PanelRaised = Color.FromArgb(27, 32, 43);   // buttons, inputs
    public static readonly Color PanelSunken = Color.FromArgb(11, 14, 20);   // monitor, list, timeline
    public static readonly Color Surface     = Color.FromArgb(22, 27, 37);   // card / section
    public static readonly Color SurfaceHot  = Color.FromArgb(37, 47, 63);   // hover overlay

    // ------------------------------------------------------------------ borders / lines
    public static readonly Color Border      = Color.FromArgb(43, 54, 72);
    public static readonly Color BorderDim   = Color.FromArgb(28, 35, 47);
    public static readonly Color GridLine    = Color.FromArgb(24, 30, 41);
    public static readonly Color Separator   = Color.FromArgb(30, 39, 53);   // section divider

    // ------------------------------------------------------------------ text
    public static readonly Color Text        = Color.FromArgb(235, 241, 248);
    public static readonly Color TextDim     = Color.FromArgb(155, 166, 183);
    public static readonly Color TextFaint   = Color.FromArgb(116, 130, 150);
    public static readonly Color TextHeading = Color.FromArgb(194, 210, 228); // panel section labels

    // ------------------------------------------------------------------ accent / state
    public static readonly Color Accent      = Color.FromArgb(103, 214, 255);
    public static readonly Color AccentDim   = Color.FromArgb(37,  85, 116);
    public static readonly Color AccentHot   = Color.FromArgb(160, 232, 255);

    // ------------------------------------------------------------------ clip colours
    public static readonly Color ClipVideo    = Color.FromArgb(34,  83, 124);
    public static readonly Color ClipVideoTop = Color.FromArgb(48,  119, 164);
    public static readonly Color ClipVideoSel = Color.FromArgb(57,  142, 190);
    public static readonly Color ClipAudio    = Color.FromArgb(32,  106, 103);
    public static readonly Color ClipAudioTop = Color.FromArgb(48,  145, 137);
    public static readonly Color ClipAudioSel = Color.FromArgb(65,  174, 157);
    public static readonly Color Waveform = Color.FromArgb(163, 246, 225);

    // ------------------------------------------------------------------ status
    public static readonly Color Playhead    = Color.FromArgb(255, 113, 107);
    public static readonly Color PlayheadDim = Color.FromArgb(184, 69,  76);
    public static readonly Color Warning     = Color.FromArgb(226, 172, 84);
    public static readonly Color Error       = Color.FromArgb(228, 100, 100);
    public static readonly Color Ok          = Color.FromArgb(110, 196, 138);

    // ------------------------------------------------------------------ typography
    public static Font Body(float size = 9f, FontStyle style = FontStyle.Regular) =>
        new("Segoe UI", size, style);

    public static Font Mono(float size = 8.5f, FontStyle style = FontStyle.Regular) =>
        new("Consolas", size, style);

    // ------------------------------------------------------------------ helpers

    /// <summary>
    /// A flat toolbar button sized for the main application toolbar (height 28).
    ///
    /// Sizing is always content-driven: an explicit <paramref name="minWidth"/> is a minimum, not
    /// a fixed width, because a fixed width minus padding silently clips labels.
    /// </summary>
    public static Button ToolButton(string text, string tooltip, int minWidth = 0) =>
        MakeButton(text, tooltip, minWidth, height: 28, fontSize: 9f, hPad: 10);

    /// <summary>
    /// A compact flat button for the timeline sub-toolbar (height 24, less horizontal padding).
    /// </summary>
    public static Button SmallButton(string text, string tooltip, int minWidth = 0) =>
        MakeButton(text, tooltip, minWidth, height: 24, fontSize: 8.5f, hPad: 8);

    private static Button MakeButton(string text, string tooltip, int minWidth, int height, float fontSize, int hPad)
    {
        var button = new ThemedButton
        {
            Text = text,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(minWidth, height),
            Height = height,
            FlatStyle = FlatStyle.Flat,
            BackColor = PanelRaised,
            ForeColor = Text,
            Font = Body(fontSize),
            Margin = new Padding(0, 0, 4, 0),
            Padding = new Padding(hPad, 0, hPad, 0),
            TabStop = true,
        };

        button.FlatAppearance.BorderColor = Border;
        button.FlatAppearance.MouseOverBackColor = SurfaceHot;
        button.FlatAppearance.MouseDownBackColor = AccentDim;
        button.GotFocus += (_, _) => button.FlatAppearance.BorderColor = AccentHot;
        button.LostFocus += (_, _) => button.FlatAppearance.BorderColor = Border;

        if (!string.IsNullOrEmpty(tooltip))
        {
            var tip = new ToolTip { InitialDelay = 350 };
            tip.SetToolTip(button, tooltip);
            button.Disposed += (_, _) => tip.Dispose();
        }

        return button;
    }

    /// <summary>Draws a section-header label inside a panel (e.g. "MEDIA LIBRARY").</summary>
    public static Label SectionHeader(string text) => new()
    {
        Text = text,
        AutoSize = false,
        Height = 20,
        Dock = DockStyle.Top,
        ForeColor = TextHeading,
        Font = Body(7.5f, FontStyle.Bold),
        TextAlign = ContentAlignment.MiddleLeft,
        Margin = new Padding(0, 0, 0, 8),
    };

    /// <summary>A 1-pixel horizontal separator bar.</summary>
    public static Panel HRule(int topMargin = 8, int bottomMargin = 8) => new()
    {
        Height = 1,
        Dock = DockStyle.Top,
        BackColor = Separator,
        Margin = new Padding(0, topMargin, 0, bottomMargin),
    };

    public static Label Caption(string text, float size = 8f, Color? colour = null) => new()
    {
        Text = text.ToUpperInvariant(),
        AutoSize = true,
        ForeColor = colour ?? TextFaint,
        Font = Body(size, FontStyle.Bold),
        Margin = new Padding(0, 0, 0, 6),
    };

    public static GraphicsPath RoundedRect(RectangleF rect, float radius)
    {
        var path = new GraphicsPath();
        var d = Math.Max(1f, radius * 2);
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public static void DrawLabel(Graphics g, string text, Font font, Color colour, Point location) =>
        TextRenderer.DrawText(g, text, font, location, colour, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);

    /// <summary>Vertical pipe separator for flow toolbars.</summary>
    public static Panel VSep() => new()
    {
        Width = 1,
        Height = 20,
        BackColor = Separator,
        Margin = new Padding(6, 4, 6, 0),
    };
}

/// <summary>Keeps disabled labels readable against the dark button surface.</summary>
internal sealed class ThemedButton : Button
{
    private bool _hot;
    private bool _pressed;

    public ThemedButton()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        _hot = true;
        Invalidate();
        base.OnMouseEnter(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        _hot = false;
        _pressed = false;
        Invalidate();
        base.OnMouseLeave(e);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left) _pressed = true;
        Invalidate();
        base.OnMouseDown(e);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        _pressed = false;
        Invalidate();
        base.OnMouseUp(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        e.Graphics.Clear(Parent?.BackColor ?? UiTheme.Panel);

        var rect = new RectangleF(0.5f, 0.5f, Math.Max(1, Width - 1), Math.Max(1, Height - 1));
        var fill = !Enabled ? UiTheme.Panel : _pressed ? UiTheme.AccentDim : _hot ? UiTheme.SurfaceHot : BackColor;
        var stroke = !Enabled ? UiTheme.BorderDim : Focused ? UiTheme.AccentHot : UiTheme.Border;
        using (var path = UiTheme.RoundedRect(rect, 6f))
        using (var brush = new SolidBrush(fill))
        using (var border = new Pen(stroke, Focused ? 1.4f : 1f))
        {
            e.Graphics.FillPath(brush, path);
            e.Graphics.DrawPath(border, path);
        }

        TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, Enabled ? UiTheme.Text : UiTheme.TextFaint,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
    }
}
