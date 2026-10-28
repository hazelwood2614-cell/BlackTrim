using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Windows.Forms;
using ReaVideoTrim.Timeline;

namespace ReaVideoTrim.Ui;

/// <summary>
/// The multitrack timeline: ruler, track headers, clips, trim handles, playhead, zoom and scrolling.
///
/// It performs no edit arithmetic of its own. Every gesture ends in one call to
/// <see cref="TimelineEditor"/> through the session, so the rules about overlap, clamping and
/// snapping live in exactly one place and the UI cannot drift from them. While a gesture is in
/// progress the control draws *pending* values without touching the document; only the drop commits.
/// </summary>
public sealed class TimelineCanvas : Control
{
    private const int GutterWidth = 148;
    private const int RulerHeight = 28;
    private const int TrackHeight = 58;
    private const int TrackSpacing = 3;
    private const int EdgeGrabPixels = 7;

    private readonly TimelineSession _session;

    private double _pixelsPerSecond = 90;
    private long _scrollUs;
    private long _playheadUs;
    private string? _selectedClipId;
    private string _selectedTrackId;

    private DragMode _mode = DragMode.None;
    private string? _dragClipId;
    private string _dragTrackId = string.Empty;
    private long _dragStartUs;
    private long _dragInUs;
    private long _dragDurationUs;
    private long _dragSourceInUs;
    private Point _dragOrigin;
    private bool _dragMoved;
    private string? _snapHint;

    public TimelineCanvas(TimelineSession session)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _selectedTrackId = session.Project.Tracks.FirstOrDefault()?.Id ?? string.Empty;

        DoubleBuffered = true;
        BackColor = UiTheme.PanelSunken;
        TabStop = true;
        // A custom-painted control reaches UI Automation as an unnamed pane, which leaves a screen
        // reader with nothing to announce and leaves automation guessing where the canvas is. The
        // name is what makes the control, and the ruler at the top of it, addressable.
        AccessibleName = "TIMELINE CANVAS";
        AccessibleDescription = "Multitrack timeline: time ruler across the top, one row per track";
        SetStyle(ControlStyles.ResizeRedraw | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.Selectable, true);
    }

    public event EventHandler? PlayheadChanged;

    public event EventHandler? SelectionChanged;

    /// <summary>Raised after an edit was applied, with a human label ("Move clip").</summary>
    public event Action<string>? EditApplied;

    /// <summary>Raised for transient feedback (snap target, rejected edit).</summary>
    public event Action<string>? StatusMessage;

    /// <summary>Raised when the zoom or the horizontal scroll changed, so a scrollbar can follow.</summary>
    public event EventHandler? ViewChanged;

    public long PlayheadUs
    {
        get => _playheadUs;
        set
        {
            var clamped = Math.Max(0, value);
            if (clamped == _playheadUs)
            {
                return;
            }

            _playheadUs = clamped;
            Invalidate();
            PlayheadChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public string? SelectedClipId => _selectedClipId;

    public string SelectedTrackId => _selectedTrackId;

    public double PixelsPerSecond => _pixelsPerSecond;

    public long ScrollUs => _scrollUs;

    public bool SnapEnabled { get; set; } = true;

    public TimelineSession Session => _session;

    private ProjectFile Project => _session.Project;

    public void SelectClip(string? clipId)
    {
        if (string.Equals(clipId, _selectedClipId, StringComparison.Ordinal))
        {
            return;
        }

        _selectedClipId = clipId;
        var found = clipId is null ? null : Project.FindClip(clipId);
        if (found is not null)
        {
            _selectedTrackId = found.Value.Track.Id;
        }

        Invalidate();
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SelectTrack(string trackId)
    {
        _selectedTrackId = trackId;
        Invalidate();
    }

    /// <summary>Validates selection against the current document (after undo, load or delete).</summary>
    public void RefreshState()
    {
        if (_selectedClipId is not null && Project.FindClip(_selectedClipId) is null)
        {
            _selectedClipId = null;
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }

        if (Project.FindTrack(_selectedTrackId) is null)
        {
            _selectedTrackId = Project.Tracks.FirstOrDefault()?.Id ?? string.Empty;
        }

        _playheadUs = Math.Min(_playheadUs, Math.Max(0, Project.DurationUs));
        Invalidate();
    }

    /// <summary>
    /// True while the view follows the sequence: it re-fits after each structural edit. A manual zoom
    /// or pan turns it off so the canvas stops moving the content under the user's hands.
    /// </summary>
    public bool AutoFit { get; private set; } = true;

    /// <summary>How much timeline the track area shows, in microseconds.</summary>
    public long ViewportUs => Math.Max(1,
        TimelineMath.PixelsToMicroseconds(Math.Max(1, Width - GutterWidth), _pixelsPerSecond, 0));

    /// <summary>The furthest the view can scroll: the end of the sequence at the right edge.</summary>
    public long MaxScrollUs => Math.Max(0, Project.DurationUs - ViewportUs);

    /// <summary>Fits the whole sequence (plus a second of headroom) into the visible width.</summary>
    public void FitToView()
    {
        var usable = Math.Max(160, Width - GutterWidth - 24);
        var durationUs = Math.Max(Project.DurationUs, 4_000_000);
        _pixelsPerSecond = TimelineMath.ClampPixelsPerSecond(usable / TimelineMath.ToSeconds(durationUs));
        _scrollUs = 0;
        AutoFit = true;
        Invalidate();
        ViewChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Re-fits only when the view is still following the sequence.</summary>
    public void FitIfFollowing()
    {
        if (AutoFit)
        {
            FitToView();
        }
        else
        {
            SetScroll(_scrollUs);
        }
    }

    /// <summary>
    /// Scrolls so the view starts at <paramref name="us"/>. Clamped to the sequence, so a scrollbar
    /// drag past either end cannot push the timeline out of reach.
    /// </summary>
    public void SetScroll(long us)
    {
        var clamped = Math.Clamp(us, 0, MaxScrollUs);
        if (clamped == _scrollUs)
        {
            return;
        }

        _scrollUs = clamped;
        Invalidate();
        ViewChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Scroll position as a fraction of the reachable range, for a scrollbar.</summary>
    public double ScrollFraction
    {
        get
        {
            var max = MaxScrollUs;
            return max <= 0 ? 0 : Math.Clamp(_scrollUs / (double)max, 0, 1);
        }
    }

    /// <summary>Share of the sequence that is on screen, for the scrollbar thumb.</summary>
    public double ViewportFraction
    {
        get
        {
            var duration = Math.Max(1, Project.DurationUs);
            return Math.Clamp(ViewportUs / (double)duration, 0, 1);
        }
    }

    /// <summary>
    /// Zooms by <paramref name="factor"/> while holding one timeline position still on screen. The
    /// pointer is the anchor for Ctrl+wheel, the playhead for the buttons and keys; a position that is
    /// off screen cannot be held still, so the view centres it instead.
    /// </summary>
    public void ZoomBy(double factor, long? anchorUs = null, int? anchorX = null)
    {
        var anchor = anchorUs ?? _playheadUs;
        var contentX = anchorX ?? XForTime(anchor);
        var onScreen = contentX >= GutterWidth && contentX <= Width;
        var targetX = onScreen ? contentX : GutterWidth + (Width - GutterWidth) / 2;

        var before = _pixelsPerSecond;
        _pixelsPerSecond = TimelineMath.ClampPixelsPerSecond(_pixelsPerSecond * factor);
        if (Math.Abs(_pixelsPerSecond - before) < 1e-9)
        {
            return;
        }

        AutoFit = false;
        var offsetUs = TimelineMath.PixelsToMicroseconds(targetX - GutterWidth, _pixelsPerSecond, 0);
        // The zoom changed the scale even when the scroll ends up where it was, so this updates the
        // scroll directly instead of going through SetScroll (which is a no-op for an unchanged value).
        _scrollUs = Math.Clamp(anchor - offsetUs, 0, Math.Max(0, Project.DurationUs - ViewportUs));
        Invalidate();
        ViewChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Centres the playhead, the "scroll to playhead" command.</summary>
    public void ScrollToPlayhead()
    {
        AutoFit = false;
        SetScroll(_playheadUs - ViewportUs / 2);
    }

    /// <summary>
    /// Keeps the playhead on screen during playback. It scrolls only when the playhead reaches the
    /// last 5 % of the view, and then puts it near the left edge so the next stretch plays continuously
    /// instead of the view nudging on every tick.
    /// </summary>
    public void EnsurePlayheadVisible()
    {
        if (AutoFit)
        {
            return;
        }

        var margin = Math.Max(1, ViewportUs / 20);
        if (_playheadUs >= _scrollUs + margin && _playheadUs <= _scrollUs + ViewportUs - margin)
        {
            return;
        }

        SetScroll(_playheadUs - ViewportUs / 10);
    }

    public long TimeAtX(int x) =>
        Math.Max(0, TimelineMath.PixelsToMicroseconds(x - GutterWidth, _pixelsPerSecond, _scrollUs));

    public int XForTime(long us) =>
        GutterWidth + (int)Math.Round(TimelineMath.MicrosecondsToPixels(us, _pixelsPerSecond, _scrollUs));

    // ------------------------------------------------------------------ geometry

    private List<(Track Track, Rectangle Row)> TrackRows()
    {
        var rows = new List<(Track, Rectangle)>();
        var ordered = Project.Tracks.OrderByDescending(t => t.Index).ToList();
        var y = RulerHeight + 4;
        foreach (var track in ordered)
        {
            rows.Add((track, new Rectangle(0, y, Width, TrackHeight)));
            y += TrackHeight + TrackSpacing;
        }

        return rows;
    }

    private Rectangle TrackBody(Rectangle row) =>
        new(GutterWidth, row.Y, Math.Max(0, Width - GutterWidth), row.Height);

    private static Rectangle MuteChip(Rectangle row) => new(12, row.Y + 30, 22, 17);

    private static Rectangle HiddenChip(Rectangle row) => new(38, row.Y + 30, 22, 17);

    private Rectangle ClipRect(TimelineClip clip, Rectangle row)
    {
        var x = XForTime(clip.TimelineStartUs);
        var w = Math.Max(3, (int)Math.Round(TimelineMath.MicrosecondsToPixels(clip.SourceDurationUs, _pixelsPerSecond)));
        var y = row.Y + 7;
        var h = row.Height - 14;
        return new Rectangle(x, y, Math.Max(3, w), h);
    }

    // ------------------------------------------------------------------ painting

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(BackColor);

        var rows = TrackRows();
        DrawTracksBackground(g, rows);
        DrawClips(g, rows);
        DrawRuler(g);
        DrawGutter(g, rows);
        DrawPlayhead(g, rows);
        DrawEmptyHint(g, rows);

        if (!string.IsNullOrEmpty(_snapHint))
        {
            using var hintFont = UiTheme.Body(8f);
            var size = g.MeasureString(_snapHint, hintFont);
            var box = new Rectangle(Width - (int)size.Width - 24, 4, (int)size.Width + 14, 20);
            using var back = new SolidBrush(Color.FromArgb(200, 40, 60, 92));
            g.FillRectangle(back, box);
            using var text = new SolidBrush(UiTheme.Text);
            g.DrawString(_snapHint, hintFont, text, box.X + 6, box.Y + 3);
        }
    }

    private void DrawTracksBackground(Graphics g, List<(Track Track, Rectangle Row)> rows)
    {
        using var rowBrush = new SolidBrush(UiTheme.Panel);
        using var alternateBrush = new SolidBrush(Color.FromArgb(27, 30, 35));

        foreach (var (track, row) in rows)
        {
            var body = TrackBody(row);
            g.FillRectangle(track.Index % 2 == 0 ? rowBrush : alternateBrush, body);

            using var line = new Pen(UiTheme.GridLine);
            g.DrawLine(line, GutterWidth, row.Bottom + 1, Width, row.Bottom + 1);

            // Faint centre guide reads as a lane without competing with the clips.
            using var guide = new Pen(Color.FromArgb(30, 34, 40));
            g.DrawLine(guide, GutterWidth, row.Y + row.Height / 2, Width, row.Y + row.Height / 2);
        }

        using var gutterBrush = new SolidBrush(UiTheme.Background);
        g.FillRectangle(gutterBrush, 0, RulerHeight, GutterWidth, Height - RulerHeight);
        using var edge = new Pen(UiTheme.Border);
        g.DrawLine(edge, GutterWidth - 1, 0, GutterWidth - 1, Height);
    }

    private void DrawClips(Graphics g, List<(Track Track, Rectangle Row)> rows)
    {
        foreach (var (track, row) in rows)
        {
            foreach (var clip in track.Clips)
            {
                var rect = ClipRect(clip, row);
                if (rect.Right < GutterWidth || rect.Left > Width)
                {
                    continue;
                }

                var dragging = _mode is DragMode.Move or DragMode.TrimIn or DragMode.TrimOut
                               && string.Equals(_dragClipId, clip.Id, StringComparison.Ordinal);
                if (dragging)
                {
                    rect = PendingRect(clip, track, row, rect);
                }

                var selected = string.Equals(clip.Id, _selectedClipId, StringComparison.Ordinal);
                var isAudio = track.KindValue == TrackKind.Audio;
                var top = isAudio ? UiTheme.ClipAudioTop : UiTheme.ClipVideoTop;
                var bottom = isAudio ? UiTheme.ClipAudio : UiTheme.ClipVideo;
                if (dragging)
                {
                    top = Blend(top, Color.White, 0.18f);
                    bottom = Blend(bottom, Color.White, 0.12f);
                }

                var visibleRect = Rectangle.Intersect(rect, TrackBody(row));
                if (visibleRect.Width <= 0 || visibleRect.Height <= 0)
                {
                    continue;
                }

                using (var path = UiTheme.RoundedRect(rect, 4f))
                {
                    using var fill = new LinearGradientBrush(rect, top, bottom, LinearGradientMode.Vertical);
                    g.FillPath(fill, path);

                    using var border = new Pen(selected ? UiTheme.Accent : Color.FromArgb(70, 78, 92), selected ? 2f : 1f);
                    g.DrawPath(border, path);
                }

                // Name and duration, clipped to the clip body so short clips do not bleed.
                var textArea = Rectangle.Inflate(rect, -8, 0);
                textArea.Height = rect.Height;
                g.SetClip(Rectangle.Intersect(visibleRect, new Rectangle(rect.X, rect.Y, rect.Width, rect.Height)));
                var durationText = TimelineMath.FormatTimecode(clip.SourceDurationUs);
                var durationLabel = track.KindValue == TrackKind.Audio ? "A " + durationText : durationText;
                var durationWidth = 0;
                using (var metaFont = UiTheme.Mono(7.5f))
                {
                    durationWidth = (int)g.MeasureString(durationLabel, metaFont).Width;
                }

                // The name gets the width the duration is not using, and is ellipsised inside it. It used
                // to be drawn from a point with no width, so on a narrow clip it ran under the duration
                // text instead of shortening.
                var showDuration = rect.Width > durationWidth + 26;
                var nameWidth = textArea.Width - (showDuration ? durationWidth + 14 : 0);
                if (nameWidth > 16)
                {
                    using var nameFont = UiTheme.Body(8.5f, FontStyle.Bold);
                    using var nameBrush = new SolidBrush(Color.FromArgb(236, 240, 246));
                    var label = string.IsNullOrWhiteSpace(clip.Name) ? clip.Id : clip.Name;
                    TextRenderer.DrawText(g, label, nameFont, new Rectangle(textArea.X, rect.Y + 7, nameWidth, 18), nameBrush.Color,
                        TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                }

                if (showDuration)
                {
                    using var metaFont = UiTheme.Mono(7.5f);
                    using var metaBrush = new SolidBrush(Color.FromArgb(198, 210, 226));
                    g.DrawString(durationLabel, metaFont, metaBrush, rect.Right - durationWidth - 6, rect.Y + 9);
                }

                if (selected)
                {
                    using var handle = new SolidBrush(Color.FromArgb(236, 240, 246));
                    g.FillRectangle(handle, rect.X + 2, rect.Y + rect.Height / 2 - 9, 3, 18);
                    g.FillRectangle(handle, rect.Right - 5, rect.Y + rect.Height / 2 - 9, 3, 18);
                }

                g.ResetClip();
            }
        }
    }

    private Rectangle PendingRect(TimelineClip clip, Track track, Rectangle row, Rectangle current)
    {
        var y = row.Y + 7;
        var h = row.Height - 14;

        if (_mode == DragMode.Move)
        {
            var targetRow = TrackRows().FirstOrDefault(r => string.Equals(r.Track.Id, _dragTrackId, StringComparison.Ordinal));
            if (targetRow.Row.Height > 0)
            {
                y = targetRow.Row.Y + 7;
                h = targetRow.Row.Height - 14;
            }

            var x = XForTime(_dragStartUs);
            return new Rectangle(x, y, Math.Max(3, (int)Math.Round(TimelineMath.MicrosecondsToPixels(_dragDurationUs, _pixelsPerSecond))), h);
        }

        var startX = XForTime(_dragStartUs);
        var width = Math.Max(3, (int)Math.Round(TimelineMath.MicrosecondsToPixels(_dragDurationUs, _pixelsPerSecond)));
        return new Rectangle(startX, y, width, Math.Max(6, h));
    }

    private void DrawRuler(Graphics g)
    {
        var ruler = new Rectangle(0, 0, Width, RulerHeight);
        using (var back = new SolidBrush(UiTheme.Background))
        {
            g.FillRectangle(back, ruler);
        }

        using var border = new Pen(UiTheme.Border);
        g.DrawLine(border, 0, RulerHeight - 1, Width, RulerHeight - 1);
        g.DrawLine(border, GutterWidth - 1, 0, GutterWidth - 1, RulerHeight);

        var step = TimelineMath.RulerStepUs(_pixelsPerSecond, 84);
        var first = _scrollUs / step * step;
        using var tick = new Pen(Color.FromArgb(64, 70, 82));
        using var labelFont = UiTheme.Mono(7.5f);
        using var labelBrush = new SolidBrush(UiTheme.TextDim);

        for (var t = first; ; t += step)
        {
            var x = XForTime(t);
            if (x > Width)
            {
                break;
            }

            if (x < GutterWidth)
            {
                continue;
            }

            g.DrawLine(tick, x, RulerHeight - 9, x, RulerHeight - 1);
            g.DrawString(TimelineMath.FormatTimecode(t), labelFont, labelBrush, x + 4, 5);

            // Minor ticks between labelled ones.
            for (var i = 1; i < 4; i++)
            {
                var mx = XForTime(t + step * i / 4);
                if (mx > GutterWidth && mx < Width)
                {
                    g.DrawLine(tick, mx, RulerHeight - 5, mx, RulerHeight - 1);
                }
            }
        }

        using var captionFont = UiTheme.Body(8f, FontStyle.Bold);
        g.DrawString("TIMELINE", captionFont, new SolidBrush(UiTheme.TextFaint), 12, 8);
    }

    private void DrawGutter(Graphics g, List<(Track Track, Rectangle Row)> rows)
    {
        using var nameFont = UiTheme.Body(8.5f, FontStyle.Bold);
        using var tagFont = UiTheme.Body(7.5f, FontStyle.Bold);
        using var dimFont = UiTheme.Mono(7.5f);

        foreach (var (track, row) in rows)
        {
            var selected = string.Equals(track.Id, _selectedTrackId, StringComparison.Ordinal);
            if (selected)
            {
                using var highlight = new SolidBrush(Color.FromArgb(34, 38, 46));
                g.FillRectangle(highlight, 0, row.Y, GutterWidth - 1, row.Height);
                using var stripe = new SolidBrush(UiTheme.Accent);
                g.FillRectangle(stripe, 0, row.Y, 3, row.Height);
            }

            var tag = track.KindValue == TrackKind.Audio ? "A" + (track.Index + 1) : "V" + (track.Index + 1);
            using var tagBrush = new SolidBrush(track.KindValue == TrackKind.Audio ? UiTheme.ClipAudioTop : UiTheme.Accent);
            TextRenderer.DrawText(g, tag, tagFont, new Point(14, row.Y + 9), tagBrush.Color, TextFormatFlags.NoPadding);

            using var nameBrush = new SolidBrush(selected ? UiTheme.Text : UiTheme.TextDim);
            TextRenderer.DrawText(g, string.IsNullOrWhiteSpace(track.Name) ? "Track" : track.Name, nameFont,
                new Rectangle(40, row.Y + 8, GutterWidth - 52, 18), nameBrush.Color,
                TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

            // Second line: the mute/hidden switches first, then the clip count beside them. The count
            // used to start at x=40 and was then painted over by the chips, which read as "lip(s)".
            DrawChip(g, MuteChip(row), "M", track.Muted, UiTheme.Warning);
            DrawChip(g, HiddenChip(row), "H", track.Hidden, UiTheme.Accent);

            using var countBrush = new SolidBrush(UiTheme.TextFaint);
            TextRenderer.DrawText(g, track.Clips.Count.ToString(CultureInfo.InvariantCulture) + " clip(s)", dimFont,
                new Rectangle(66, row.Y + 30, GutterWidth - 74, 16), countBrush.Color,
                TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }
    }

    private static void DrawChip(Graphics g, Rectangle rect, string label, bool active, Color activeColour)
    {
        using var path = UiTheme.RoundedRect(rect, 3f);
        using var back = new SolidBrush(active ? activeColour : Color.FromArgb(38, 42, 50));
        g.FillPath(back, path);
        using var font = UiTheme.Body(7f, FontStyle.Bold);
        var size = g.MeasureString(label, font);
        using var text = new SolidBrush(active ? Color.FromArgb(24, 26, 30) : UiTheme.TextDim);
        g.DrawString(label, font, text, rect.X + (rect.Width - size.Width) / 2, rect.Y + (rect.Height - size.Height) / 2 + 1);
    }

    private void DrawPlayhead(Graphics g, List<(Track Track, Rectangle Row)> rows)
    {
        var x = XForTime(_playheadUs);
        if (x < GutterWidth || x > Width)
        {
            return;
        }

        using var pen = new Pen(UiTheme.Playhead, 1.6f);
        g.DrawLine(pen, x, 0, x, Height);

        var marker = new[]
        {
            new PointF(x - 6, 0),
            new PointF(x + 6, 0),
            new PointF(x, 9),
        };
        using var brush = new SolidBrush(UiTheme.Playhead);
        g.FillPolygon(brush, marker);
    }

    private void DrawEmptyHint(Graphics g, List<(Track Track, Rectangle Row)> rows)
    {
        if (Project.AllClips.Any())
        {
            return;
        }

        var body = new Rectangle(GutterWidth, RulerHeight, Math.Max(1, Width - GutterWidth), Math.Max(1, Height - RulerHeight));
        using var font = UiTheme.Body(9f);
        using var brush = new SolidBrush(UiTheme.TextFaint);
        const string text = "Import media, then double-click a clip to place it at the playhead";
        var size = g.MeasureString(text, font);
        g.DrawString(text, font, brush, body.X + (body.Width - size.Width) / 2, body.Y + (body.Height - size.Height) / 2);
    }

    private static Color Blend(Color from, Color to, float amount) => Color.FromArgb(
        (int)(from.R + (to.R - from.R) * amount),
        (int)(from.G + (to.G - from.G) * amount),
        (int)(from.B + (to.B - from.B) * amount));

    // ------------------------------------------------------------------ interaction

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
        _dragOrigin = e.Location;
        _dragMoved = false;
        _snapHint = null;

        if (e.Button != MouseButtons.Left)
        {
            return;
        }

        var rows = TrackRows();

        if (e.Y < RulerHeight)
        {
            _mode = DragMode.Scrub;
            ScrubTo(e.X);
            return;
        }

        foreach (var (track, row) in rows)
        {
            if (e.Y < row.Y || e.Y > row.Bottom)
            {
                continue;
            }

            if (e.X < GutterWidth)
            {
                if (MuteChip(row).Contains(e.Location))
                {
                    ApplyEdit(track.Muted ? "Unmute track" : "Mute track",
                        p => TimelineEditor.SetTrackFlags(p, track.Id, muted: !track.Muted));
                    return;
                }

                if (HiddenChip(row).Contains(e.Location))
                {
                    ApplyEdit(track.Hidden ? "Show track" : "Hide track",
                        p => TimelineEditor.SetTrackFlags(p, track.Id, hidden: !track.Hidden));
                    return;
                }

                SelectTrack(track.Id);
                _mode = DragMode.None;
                return;
            }

            var hit = HitClip(track, row, e.Location);
            if (hit is null)
            {
                SelectClip(null);
                SelectTrack(track.Id);
                _mode = DragMode.Scrub;
                ScrubTo(e.X);
                return;
            }

            var (clip, rect) = hit.Value;
            _dragClipId = clip.Id;
            _dragTrackId = track.Id;
            _dragStartUs = clip.TimelineStartUs;
            _dragSourceInUs = clip.SourceInUs;
            _dragInUs = clip.SourceInUs;
            _dragDurationUs = clip.SourceDurationUs;
            SelectClip(clip.Id);
            SelectTrack(track.Id);

            if (e.X - rect.Left <= EdgeGrabPixels)
            {
                _mode = DragMode.TrimIn;
            }
            else if (rect.Right - e.X <= EdgeGrabPixels)
            {
                _mode = DragMode.TrimOut;
            }
            else
            {
                _mode = DragMode.Move;
            }

            return;
        }

        _mode = DragMode.Scrub;
        ScrubTo(e.X);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);

        if (Math.Abs(e.X - _dragOrigin.X) > 2 || Math.Abs(e.Y - _dragOrigin.Y) > 2)
        {
            _dragMoved = true;
        }

        switch (_mode)
        {
            case DragMode.Scrub:
                ScrubTo(e.X);
                break;

            case DragMode.Move when _dragClipId is not null:
            {
                var deltaUs = TimelineMath.PixelsToMicroseconds(e.X - _dragOrigin.X, _pixelsPerSecond, 0);
                var proposed = Math.Max(0, _dragStartUs + deltaUs);
                var row = TrackRows().FirstOrDefault(r => e.Y >= r.Row.Y && e.Y <= r.Row.Bottom);
                if (row.Track is not null && row.Track.KindValue == Project.FindTrack(_dragTrackId)?.KindValue)
                {
                    _dragTrackId = row.Track.Id;
                }

                var snapped = SnapStart(proposed, _dragDurationUs, _dragTrackId);
                _dragStartUs = snapped.Us;
                _snapHint = snapped.Snapped ? "snap: " + snapped.Target?.Describe() : null;
                Invalidate();
                break;
            }

            case DragMode.TrimIn when _dragClipId is not null:
            {
                var deltaUs = TimelineMath.PixelsToMicroseconds(e.X - _dragOrigin.X, _pixelsPerSecond, 0);
                var clip = Project.FindClip(_dragClipId)?.Clip;
                if (clip is null)
                {
                    break;
                }

                var minimum = clip.SourceInUs - Math.Min(clip.SourceInUs, clip.TimelineStartUs);
                var maximum = clip.SourceInUs + clip.SourceDurationUs - 1;
                var proposedIn = Math.Clamp(_dragSourceInUs + deltaUs, minimum, maximum);
                var snappedIn = SnapPoint(proposedIn, _dragTrackId, _dragClipId);
                var delta = snappedIn - _dragSourceInUs;
                _dragInUs = snappedIn;
                _dragStartUs = clip.TimelineStartUs + delta;
                _dragDurationUs = clip.SourceDurationUs - delta;
                _snapHint = snappedIn != proposedIn ? "snap: trim in" : null;
                Invalidate();
                break;
            }

            case DragMode.TrimOut when _dragClipId is not null:
            {
                var deltaUs = TimelineMath.PixelsToMicroseconds(e.X - _dragOrigin.X, _pixelsPerSecond, 0);
                var clip = Project.FindClip(_dragClipId)?.Clip;
                var asset = clip is null ? null : Project.FindAsset(clip.AssetId);
                if (clip is null || asset is null)
                {
                    break;
                }

                var proposedOut = Math.Clamp(clip.SourceOutUs + deltaUs, clip.SourceInUs + 1, asset.DurationUs);
                var snappedOut = SnapPoint(proposedOut, _dragTrackId, _dragClipId);
                _dragDurationUs = Math.Max(1, snappedOut - clip.SourceInUs);
                _dragStartUs = clip.TimelineStartUs;
                _snapHint = snappedOut != proposedOut ? "snap: trim out" : null;
                Invalidate();
                break;
            }
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        var mode = _mode;
        var clipId = _dragClipId;
        _mode = DragMode.None;
        _dragClipId = null;
        _snapHint = null;

        if (!_dragMoved || clipId is null)
        {
            Invalidate();
            return;
        }

        switch (mode)
        {
            case DragMode.Move:
                if (_dragStartUs != Project.FindClip(clipId)?.Clip.TimelineStartUs)
                {
                    ApplyEdit("Move clip", p => TimelineEditor.MoveClip(p, clipId, _dragStartUs));
                }

                if (!string.Equals(_dragTrackId, Project.FindClip(clipId)?.Clip.TrackId, StringComparison.Ordinal))
                {
                    ApplyEdit("Move clip to track", p => TimelineEditor.MoveClipToTrack(p, clipId, _dragTrackId));
                }

                break;

            // A trim that lands on the value the clip already has is not an edit. Committing it anyway
            // pushed a no-op onto the undo stack (the engine records every accepted result), which then
            // cost the user an extra Ctrl+Z per mis-drag and looked like nothing had happened.
            case DragMode.TrimIn when _dragInUs != Project.FindClip(clipId)?.Clip.SourceInUs:
                ApplyEdit("Trim clip in", p => TimelineEditor.TrimClipStart(p, clipId, _dragInUs));
                break;

            case DragMode.TrimOut when _dragInUs + _dragDurationUs != Project.FindClip(clipId)?.Clip.SourceOutUs:
                ApplyEdit("Trim clip out", p => TimelineEditor.TrimClipEnd(p, clipId, _dragInUs + _dragDurationUs));
                break;
        }

        Invalidate();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);

        // Any manual zoom or pan means the user is driving the view from now on.
        AutoFit = false;

        // Ctrl+wheel zooms around the pointer, a plain wheel scrolls horizontally (which is what a
        // timeline wants), and Shift accelerates that scroll for long sequences.
        if (ModifierKeys.HasFlag(Keys.Control))
        {
            ZoomBy(Math.Pow(1.25, e.Delta / 120.0), TimeAtX(e.X), e.X);
            return;
        }

        var deltaUs = (long)(-e.Delta / 3.0 / _pixelsPerSecond * TimelineMath.MicrosecondsPerSecond);
        if (ModifierKeys.HasFlag(Keys.Shift))
        {
            deltaUs *= 4;
        }

        SetScroll(_scrollUs + deltaUs);
    }

    private void ScrubTo(int x)
    {
        var time = TimeAtX(x);
        var limit = Math.Max(Project.DurationUs, 1_000_000);
        PlayheadUs = Math.Min(time, limit);
    }

    private (TimelineClip Clip, Rectangle Rect)? HitClip(Track track, Rectangle row, Point point)
    {
        TimelineClip? best = null;
        var bestRect = Rectangle.Empty;

        foreach (var clip in track.Clips)
        {
            // A rectangle excludes its right and bottom edges, so the last pixel column of a clip used
            // to be dead: pressing exactly on a clip's end - the natural place to grab a trim handle -
            // hit nothing and started a scrub instead of a trim.
            var rect = ClipRect(clip, row);
            var box = new Rectangle(rect.X, rect.Y, rect.Width + 1, rect.Height + 1);
            if (box.Contains(point) && (best is null || rect.Width < bestRect.Width))
            {
                best = clip;
                bestRect = rect;
            }
        }

        return best is null ? null : (best, bestRect);
    }

    private (long Us, bool Snapped, SnapCandidate? Target) SnapStart(long startUs, long durationUs, string trackId)
    {
        if (!SnapEnabled || ModifierKeys.HasFlag(Keys.Alt))
        {
            return (startUs, false, null);
        }

        var track = Project.FindTrack(trackId);
        if (track is null)
        {
            return (startUs, false, null);
        }

        var candidates = SnapEngine.Collect(Project, track.Index, _dragClipId, _playheadUs);
        var startSnap = SnapEngine.Snap(startUs, candidates, _pixelsPerSecond);
        var endSnap = SnapEngine.Snap(startUs + durationUs, candidates, _pixelsPerSecond);
        if (endSnap.Snapped && (!startSnap.Snapped || Math.Abs(endSnap.DeltaUs) < Math.Abs(startSnap.DeltaUs)))
        {
            return (Math.Max(0, startUs + endSnap.DeltaUs), true, endSnap.Target);
        }

        return startSnap.Snapped
            ? (Math.Max(0, startSnap.Us), true, startSnap.Target)
            : (startUs, false, null);
    }

    private long SnapPoint(long us, string trackId, string? clipId)
    {
        if (!SnapEnabled || ModifierKeys.HasFlag(Keys.Alt))
        {
            return us;
        }

        var track = Project.FindTrack(trackId);
        if (track is null)
        {
            return us;
        }

        var candidates = SnapEngine.Collect(Project, track.Index, clipId, _playheadUs);
        var snap = SnapEngine.Snap(us, candidates, _pixelsPerSecond);
        return snap.Snapped ? snap.Us : us;
    }

    private void ApplyEdit(string label, Func<ProjectFile, EditResult> operation)
    {
        var result = _session.Apply(label, operation);
        if (!result.Ok)
        {
            StatusMessage?.Invoke(result.Error?.Message ?? "the edit was refused");
            return;
        }

        _playheadUs = Math.Min(_playheadUs, Math.Max(0, Project.DurationUs));
        RefreshState();
        EditApplied?.Invoke(label);
    }

    protected override bool IsInputKey(Keys keyData) => true;

    /// <summary>What the button-down gesture turned out to be. Only the drop commits an edit.</summary>
    private enum DragMode
    {
        None = 0,
        Scrub,
        Move,
        TrimIn,
        TrimOut,
        Pan,
    }
}
