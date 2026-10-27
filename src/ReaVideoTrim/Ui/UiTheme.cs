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
/// </summary>
public static class UiTheme
{
    public static readonly Color Background = Color.FromArgb(16, 17, 20);
    public static readonly Color Panel = Color.FromArgb(24, 26, 31);
    public static readonly Color PanelRaised = Color.FromArgb(31, 34, 40);
    public static readonly Color PanelSunken = Color.FromArgb(20, 22, 26);
    public static readonly Color Border = Color.FromArgb(44, 48, 57);
    public static readonly Color GridLine = Color.FromArgb(35, 38, 45);
    public static readonly Color Text = Color.FromArgb(228, 232, 238);
    public static readonly Color TextDim = Color.FromArgb(147, 154, 166);
    public static readonly Color TextFaint = Color.FromArgb(104, 111, 122);
    public static readonly Color Accent = Color.FromArgb(72, 138, 224);
    public static readonly Color AccentDim = Color.FromArgb(42, 74, 118);
    public static readonly Color ClipVideo = Color.FromArgb(52, 88, 132);
    public static readonly Color ClipVideoTop = Color.FromArgb(64, 106, 156);
    public static readonly Color ClipAudio = Color.FromArgb(46, 112, 92);
    public static readonly Color ClipAudioTop = Color.FromArgb(56, 132, 108);
    public static readonly Color Playhead = Color.FromArgb(232, 92, 92);
    public static readonly Color Warning = Color.FromArgb(226, 172, 84);
    public static readonly Color Error = Color.FromArgb(228, 100, 100);
    public static readonly Color Ok = Color.FromArgb(110, 196, 138);

    public static Font Body(float size = 9f, FontStyle style = FontStyle.Regular) =>
        new(FontFamily.GenericSansSerif, size, style);

    public static Font Mono(float size = 8.5f, FontStyle style = FontStyle.Regular) =>
        new(FontFamily.GenericMonospace, size);

    /// <summary>
    /// A flat toolbar button in the editor palette (WinForms buttons are otherwise white).
    ///
    /// Sizing is always content-driven: an explicit <paramref name="minWidth"/> becomes a minimum, not
    /// a fixed width, because a fixed width minus the 20 px of padding silently clipped labels
    /// ("Fit" rendered as "F", "Add to timeline" as "Add to").
    /// </summary>
    public static Button ToolButton(string text, string tooltip, int minWidth = 0)
    {
        var button = new Button
        {
            Text = text,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(minWidth, 28),
            Height = 28,
            FlatStyle = FlatStyle.Flat,
            BackColor = PanelRaised,
            ForeColor = Text,
            Font = Body(9f),
            Margin = new Padding(0, 0, 6, 0),
            Padding = new Padding(10, 0, 10, 0),
            TabStop = false,
        };

        button.FlatAppearance.BorderColor = Border;
        button.FlatAppearance.MouseOverBackColor = Color.FromArgb(44, 49, 58);
        button.FlatAppearance.MouseDownBackColor = Color.FromArgb(38, 43, 51);

        if (!string.IsNullOrEmpty(tooltip))
        {
            new ToolTip { InitialDelay = 350 }.SetToolTip(button, tooltip);
        }

        return button;
    }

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
}
