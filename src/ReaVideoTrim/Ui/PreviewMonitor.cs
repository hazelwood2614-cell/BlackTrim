using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Windows.Forms;
using ReaVideoTrim.Timeline;

namespace ReaVideoTrim.Ui;

/// <summary>
/// The program monitor: one composited frame, letterboxed to the project canvas, with a timecode and
/// a state badge drawn over it. It owns the bitmap it is given and disposes the previous one, so the
/// decode loop cannot leak frames.
/// </summary>
public sealed class PreviewMonitor : Control
{
    private Bitmap? _frame;
    private double _canvasAspect = 16.0 / 9.0;

    public PreviewMonitor()
    {
        DoubleBuffered = true;
        BackColor = UiTheme.PanelSunken;
        SetStyle(ControlStyles.ResizeRedraw | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint, true);
    }

    /// <summary>Overlay text, e.g. the timecode and the active clip.</summary>
    public string Overlay { get; set; } = "no project";

    /// <summary>Upper-right badge, e.g. GAP / PLAYING.</summary>
    public string Badge { get; set; } = string.Empty;

    public Color BadgeColour { get; set; } = UiTheme.TextDim;

    public double CanvasAspect
    {
        get => _canvasAspect;
        set
        {
            _canvasAspect = value <= 0 ? 16.0 / 9.0 : value;
            Invalidate();
        }
    }

    /// <summary>
    /// The size this monitor will draw a frame at. Decoding at the canvas resolution to then shrink it
    /// into a ~700-pixel pane spends most of the decode on pixels nobody sees; the composition is
    /// identical either way because every rectangle is scaled with the same layout.
    /// </summary>
    public (int Width, int Height) SuggestedFrameSize(int canvasWidth, int canvasHeight)
    {
        var target = FrameRectangle();
        if (target.Width <= 0 || target.Height <= 0 || canvasWidth <= 0 || canvasHeight <= 0)
        {
            return (Math.Max(2, canvasWidth), Math.Max(2, canvasHeight));
        }

        // A little headroom above the drawn size keeps the picture sharp on a resize without decoding
        // the full canvas.
        return (Math.Min(canvasWidth, target.Width + 64), Math.Min(canvasHeight, target.Height + 64));
    }

    public void SetFrame(Bitmap? frame)
    {
        var previous = _frame;
        _frame = frame;
        previous?.Dispose();
        Invalidate();
    }

    public Rectangle FrameRectangle()
    {
        const int pad = 14;
        var available = new Rectangle(pad, pad, Math.Max(1, Width - pad * 2), Math.Max(1, Height - pad * 2));
        var width = available.Width;
        var height = (int)Math.Round(width / _canvasAspect);
        if (height > available.Height)
        {
            height = available.Height;
            width = (int)Math.Round(height * _canvasAspect);
        }

        return new Rectangle(
            available.X + (available.Width - width) / 2,
            available.Y + (available.Height - height) / 2,
            Math.Max(2, width),
            Math.Max(2, height));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);

        var target = FrameRectangle();

        using (var shadow = new SolidBrush(Color.FromArgb(10, 10, 12)))
        {
            g.FillRectangle(shadow, new Rectangle(target.X - 3, target.Y - 3, target.Width + 6, target.Height + 6));
        }

        if (_frame is not null)
        {
            // The frame keeps its own aspect inside the canvas rectangle. Stretching it to the canvas
            // would hide exactly what the exporter does with a 480x640 source on a 1920x1080 canvas:
            // scale to fit and letterbox with black.
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            using (var letterbox = new SolidBrush(Color.Black))
            {
                g.FillRectangle(letterbox, target);
            }

            g.DrawImage(_frame, FitInside(target, _frame.Width, _frame.Height));
        }
        else
        {
            using var fill = new SolidBrush(Color.Black);
            g.FillRectangle(fill, target);
            var text = "drop a clip on the timeline";
            using var font = UiTheme.Body(9f);
            var size = g.MeasureString(text, font);
            using var dim = new SolidBrush(UiTheme.TextFaint);
            g.DrawString(text, font, dim, target.X + (target.Width - size.Width) / 2, target.Y + (target.Height - size.Height) / 2);
        }

        using (var border = new Pen(Color.FromArgb(52, 57, 66)))
        {
            g.DrawRectangle(border, target);
        }

        if (!string.IsNullOrEmpty(Badge))
        {
            using var badgeFont = UiTheme.Body(7.5f, FontStyle.Bold);
            var measure = g.MeasureString(Badge, badgeFont);
            var box = new Rectangle(target.Right - (int)measure.Width - 22, target.Y + 8, (int)measure.Width + 14, 20);
            using var path = UiTheme.RoundedRect(box, 4f);
            using var back = new SolidBrush(Color.FromArgb(170, 18, 20, 24));
            g.FillPath(back, path);
            using var textBrush = new SolidBrush(BadgeColour);
            g.DrawString(Badge, badgeFont, textBrush, box.X + 7, box.Y + 4);
        }

        if (!string.IsNullOrEmpty(Overlay))
        {
            using var font = UiTheme.Mono(8.5f);
            var measure = g.MeasureString(Overlay, font);
            var box = new Rectangle(target.X + 8, target.Bottom - (int)measure.Height - 12, (int)measure.Width + 14, (int)measure.Height + 6);
            using var back = new SolidBrush(Color.FromArgb(170, 18, 20, 24));
            g.FillRectangle(back, box);
            using var textBrush = new SolidBrush(UiTheme.Text);
            g.DrawString(Overlay, font, textBrush, box.X + 7, box.Y + 3);
        }
    }

    /// <summary>The largest rectangle of the given aspect that fits inside <paramref name="bounds"/>.</summary>
    private static Rectangle FitInside(Rectangle bounds, int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            return bounds;
        }

        var scale = Math.Min(bounds.Width / (double)width, bounds.Height / (double)height);
        var w = Math.Max(2, (int)Math.Round(width * scale));
        var h = Math.Max(2, (int)Math.Round(height * scale));
        return new Rectangle(bounds.X + (bounds.Width - w) / 2, bounds.Y + (bounds.Height - h) / 2, w, h);
    }

    public static string Timecode(long microseconds, CanvasSpec canvas)
    {
        // Use the same containing-frame rule as the timeline and decoder. Rounding a floating-point
        // time to the nearest frame made the transport advance before the picture did.
        var frames = SequenceEvaluator.FrameIndexAt(microseconds, canvas);
        var fpsInt = (int)Math.Round(canvas.Fps);
        var totalSeconds = frames / Math.Max(1, fpsInt);
        var frame = frames % Math.Max(1, fpsInt);
        return string.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00}:{2:00}:{3:00}",
            totalSeconds / 3600, totalSeconds / 60 % 60, totalSeconds % 60, frame);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _frame?.Dispose();
            _frame = null;
        }

        base.Dispose(disposing);
    }
}
