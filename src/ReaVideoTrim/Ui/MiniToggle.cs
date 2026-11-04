using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace ReaVideoTrim.Ui;

/// <summary>
/// A small labelled switch for the inspector.
///
/// WinForms draws CheckBox with the system theme, which put two bright white squares in the middle of
/// the dark panel. This control paints its own pill and keeps a normal Checked/CheckedChanged surface,
/// so the inspector stays consistent with the timeline's hand-drawn track chips.
/// </summary>
public sealed class MiniToggle : Control
{
    private int PillWidth => LogicalToDeviceUnits(30);
    private int PillHeight => LogicalToDeviceUnits(16);

    private bool _checked;
    private bool _hover;

    public MiniToggle(string text)
    {
        Text = text;
        Height = 22;
        Width = 180;
        DoubleBuffered = true;
        Font = UiTheme.Body(8.5f);
        ForeColor = UiTheme.TextDim;
        BackColor = UiTheme.Panel;
        Cursor = Cursors.Hand;
        TabStop = true;
        SetStyle(ControlStyles.ResizeRedraw | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint
                 | ControlStyles.AllPaintingInWmPaint | ControlStyles.Selectable, true);
    }

    public event EventHandler? CheckedChanged;

    public bool Checked
    {
        get => _checked;
        set
        {
            if (_checked == value)
            {
                return;
            }

            _checked = value;
            Invalidate();
            CheckedChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    protected override void OnClick(EventArgs e)
    {
        if (Enabled)
        {
            Checked = !Checked;
        }

        base.OnClick(e);
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        _hover = true;
        Invalidate();
        base.OnMouseEnter(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        _hover = false;
        Invalidate();
        base.OnMouseLeave(e);
    }

    protected override void OnEnabledChanged(EventArgs e)
    {
        Invalidate();
        base.OnEnabledChanged(e);
    }

    protected override bool IsInputKey(Keys keyData) => keyData is Keys.Space or Keys.Enter || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode is Keys.Space or Keys.Enter && Enabled)
        {
            Checked = !Checked;
            e.Handled = true;
        }

        base.OnKeyDown(e);
    }

    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }

    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(BackColor);

        var track = new RectangleF(1, (Height - PillHeight) / 2f, PillWidth, PillHeight);
        var on = _checked && Enabled;
        var trackColour = on ? UiTheme.Accent : _hover && Enabled ? UiTheme.PanelRaised : UiTheme.PanelSunken;
        using (var path = UiTheme.RoundedRect(track, PillHeight / 2f))
        using (var brush = new SolidBrush(trackColour))
        {
            g.FillPath(brush, path);
        }

        using (var border = new Pen(on ? UiTheme.Accent : UiTheme.Border))
        using (var path = UiTheme.RoundedRect(track, PillHeight / 2f))
        {
            g.DrawPath(border, path);
        }

        var knob = new RectangleF(on ? track.Right - PillHeight + 2 : track.Left + 2, track.Top + 2, PillHeight - 4, PillHeight - 4);
        using (var knobBrush = new SolidBrush(Enabled ? (on ? Color.White : UiTheme.TextDim) : UiTheme.TextFaint))
        {
            g.FillEllipse(knobBrush, knob);
        }

        var textColour = Enabled ? (on ? UiTheme.Text : UiTheme.TextDim) : UiTheme.TextFaint;
        TextRenderer.DrawText(g, Text, Font, new Point(PillWidth + 10, (Height - Font.Height) / 2), textColour,
            TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        if (Focused && ShowFocusCues)
            ControlPaint.DrawFocusRectangle(g, ClientRectangle, UiTheme.AccentHot, BackColor);
    }
}
