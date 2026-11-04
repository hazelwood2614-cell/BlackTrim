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
    public static readonly Color Background  = Color.FromArgb(14, 15, 18);   // deepest: window chrome
    public static readonly Color Panel       = Color.FromArgb(22, 24, 29);   // pane background
    public static readonly Color PanelRaised = Color.FromArgb(30, 33, 39);   // buttons, inputs
    public static readonly Color PanelSunken = Color.FromArgb(17, 19, 23);   // monitor, list, timeline
    public static readonly Color Surface     = Color.FromArgb(26, 29, 35);   // card / section
    public static readonly Color SurfaceHot  = Color.FromArgb(36, 40, 48);   // hover overlay

    // ------------------------------------------------------------------ borders / lines
    public static readonly Color Border      = Color.FromArgb(42, 46, 56);
    public static readonly Color BorderDim   = Color.FromArgb(32, 35, 43);
    public static readonly Color GridLine    = Color.FromArgb(30, 33, 40);
    public static readonly Color Separator   = Color.FromArgb(36, 39, 48);   // section divider

    // ------------------------------------------------------------------ text
    public static readonly Color Text        = Color.FromArgb(224, 229, 238);
    public static readonly Color TextDim     = Color.FromArgb(148, 155, 168);
    public static readonly Color TextFaint   = Color.FromArgb(130, 139, 154);
    public static readonly Color TextHeading = Color.FromArgb(180, 188, 200); // panel section labels

    // ------------------------------------------------------------------ accent / state
    public static readonly Color Accent      = Color.FromArgb(72,  140, 226);
    public static readonly Color AccentDim   = Color.FromArgb(40,  72,  118);
    public static readonly Color AccentHot   = Color.FromArgb(92,  160, 244);

    // ------------------------------------------------------------------ clip colours
    public static readonly Color ClipVideo    = Color.FromArgb(48,  84,  128);
    public static readonly Color ClipVideoTop = Color.FromArgb(62,  104, 154);
    public static readonly Color ClipVideoSel = Color.FromArgb(72,  122, 178);
    public static readonly Color ClipAudio    = Color.FromArgb(42,  108, 88);
    public static readonly Color ClipAudioTop = Color.FromArgb(54,  130, 106);
    public static readonly Color ClipAudioSel = Color.FromArgb(60,  148, 120);
    public static readonly Color Waveform = Color.FromArgb(170, 232, 196);

    // ------------------------------------------------------------------ status
    public static readonly Color Playhead    = Color.FromArgb(232, 88,  88);
    public static readonly Color PlayheadDim = Color.FromArgb(180, 60,  60);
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
    protected override void OnPaint(PaintEventArgs e)
    {
        if (Enabled) { base.OnPaint(e); return; }
        e.Graphics.Clear(UiTheme.Panel);
        using var border = new Pen(UiTheme.BorderDim);
        e.Graphics.DrawRectangle(border, 0, 0, Width - 1, Height - 1);
        TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, UiTheme.TextFaint,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
    }
}
