using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Windows.Forms;

namespace ReaVideoTrim;

/// <summary>
/// The timeline: the whole source duration as a bar, the trim selection drawn on top of it, and a
/// playhead. Dragging near either end of the selection moves that boundary; clicking elsewhere
/// seeks. It is deliberately a plain control so it has no designer dependency.
/// </summary>
public sealed class TimelineStrip : Control
{
    private const int HandleGrabPixels = 9;

    private double _duration = 1;
    private TrimRange _selection = new(0, 1);
    private double _playhead;
    private DragMode _drag = DragMode.None;

    public TimelineStrip()
    {
        DoubleBuffered = true;
        Height = 64;
        BackColor = Color.FromArgb(32, 34, 38);
        SetStyle(ControlStyles.ResizeRedraw | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
    }

    public event EventHandler? SelectionChanged;

    public event EventHandler<double>? SeekRequested;

    public double DurationSeconds
    {
        get => _duration;
        set
        {
            _duration = value > 0.001 ? value : 1;
            Invalidate();
        }
    }

    public TrimRange Selection
    {
        get => _selection;
        set
        {
            _selection = value;
            Invalidate();
        }
    }

    public double Playhead
    {
        get => _playhead;
        set
        {
            _playhead = value;
            Invalidate();
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(BackColor);

        var bar = new Rectangle(8, 26, Math.Max(1, Width - 16), 14);

        using (var back = new SolidBrush(Color.FromArgb(58, 62, 70)))
        {
            g.FillRectangle(back, bar);
        }

        var x1 = TimeToX(_selection.StartSeconds);
        var x2 = TimeToX(_selection.EndSeconds);

        using (var fill = new SolidBrush(Color.FromArgb(64, 132, 224)))
        {
            g.FillRectangle(fill, x1, bar.Top, Math.Max(2, x2 - x1), bar.Height);
        }

        using (var handle = new SolidBrush(Color.FromArgb(220, 228, 240)))
        {
            g.FillRectangle(handle, x1 - 2, bar.Top - 6, 4, bar.Height + 12);
            g.FillRectangle(handle, x2 - 2, bar.Top - 6, 4, bar.Height + 12);
        }

        var px = TimeToX(_playhead);
        using (var pen = new Pen(Color.FromArgb(240, 96, 96), 2))
        {
            g.DrawLine(pen, px, bar.Top - 10, px, bar.Bottom + 10);
        }

        using var font = new Font(FontFamily.GenericSansSerif, 8f);
        using var text = new SolidBrush(Color.FromArgb(200, 206, 214));
        var label = string.Format(CultureInfo.InvariantCulture, "{0:0.000} s", _duration);
        g.DrawString(label, font, text, 8, 6);
        var sel = string.Format(CultureInfo.InvariantCulture, "selection {0:0.000} – {1:0.000} s  ({2:0.000} s)",
            _selection.StartSeconds, _selection.EndSeconds, _selection.DurationSeconds);
        var size = g.MeasureString(sel, font);
        g.DrawString(sel, font, text, Width - size.Width - 8, 6);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (_duration <= 0)
        {
            return;
        }

        var time = XToTime(e.X);
        var x1 = TimeToX(_selection.StartSeconds);
        var x2 = TimeToX(_selection.EndSeconds);

        if (Math.Abs(e.X - x1) <= HandleGrabPixels)
        {
            _drag = DragMode.Start;
        }
        else if (Math.Abs(e.X - x2) <= HandleGrabPixels)
        {
            _drag = DragMode.End;
        }
        else if (e.X > x1 && e.X < x2)
        {
            _drag = DragMode.Playhead;
            SeekTo(time);
        }
        else
        {
            _drag = DragMode.Playhead;
            SeekTo(time);
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_drag == DragMode.None || _duration <= 0)
        {
            return;
        }

        var time = XToTime(e.X);
        switch (_drag)
        {
            case DragMode.Start:
                var start = Math.Clamp(time, 0, _selection.EndSeconds - 0.01);
                _selection = new TrimRange(start, _selection.EndSeconds);
                SelectionChanged?.Invoke(this, EventArgs.Empty);
                break;
            case DragMode.End:
                var end = Math.Clamp(time, _selection.StartSeconds + 0.01, _duration);
                _selection = new TrimRange(_selection.StartSeconds, end);
                SelectionChanged?.Invoke(this, EventArgs.Empty);
                break;
            case DragMode.Playhead:
                SeekTo(time);
                break;
        }

        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        _drag = DragMode.None;
    }

    private void SeekTo(double time)
    {
        _playhead = Math.Clamp(time, 0, _duration);
        SeekRequested?.Invoke(this, _playhead);
        Invalidate();
    }

    private int TimeToX(double seconds) =>
        (int)Math.Round(8 + (Width - 16) * Math.Clamp(seconds / _duration, 0, 1));

    private double XToTime(int x) =>
        (x - 8) / (double)Math.Max(1, Width - 16) * _duration;

    private enum DragMode
    {
        None,
        Start,
        End,
        Playhead,
    }
}
