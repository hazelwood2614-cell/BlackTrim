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
    private int GutterWidth => LogicalToDeviceUnits(148);
    private int RulerHeight => LogicalToDeviceUnits(28);
    private int TrackHeight => LogicalToDeviceUnits(58);
    private int TrackSpacing => LogicalToDeviceUnits(3);
    private int EdgeGrabPixels => LogicalToDeviceUnits(7);

    private readonly TimelineSession _session;
    private readonly TimelineThumbnailCache _thumbnailCache = new();
    private readonly TimelineWaveformCache _waveformCache = new();
    private TimelineClip? _clipboardClip;
    private ContextMenuStrip? _timelineContextMenu;

    private double _pixelsPerSecond = 90;
    private long _scrollUs;
    private long _playheadUs;
    private int _verticalScrollOffset;
    private readonly TimelineSelection _selection = new();
    private string _selectedTrackId;

    private DragMode _mode = DragMode.None;
    private string? _dragClipId;
    private string _dragTrackId = string.Empty;
    private long _dragOriginStartUs;
    private long _dragStartUs;
    private long _dragInUs;
    private long _dragDurationUs;
    private long _dragSourceInUs;
    private long _dragFadeInUs;
    private long _dragFadeOutUs;
    private readonly HashSet<string> _dragClipIds = new(StringComparer.Ordinal);
    private long _dragGroupDeltaUs;
    private int _dragOriginTrackIndex;
    private int _dragTrackIndexDelta;
    private Point _dragOrigin;
    private bool _dragMoved;
    private Rectangle _marqueeRect;
    private string? _snapHint;
    private SnapCandidate? _snapGuideTarget;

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
        _thumbnailCache.ThumbnailReady += OnThumbnailReady;
        _waveformCache.WaveformReady += OnThumbnailReady;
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

    public string? SelectedClipId => _selection.PrimaryId;

    /// <summary>All selected clips, in transient session state rather than project serialization.</summary>
    public IReadOnlyCollection<string> SelectedClipIds => _selection.ClipIds;

    public string SelectedTrackId => _selectedTrackId;

    public double PixelsPerSecond => _pixelsPerSecond;

    public long ScrollUs => _scrollUs;

    /// <summary>Restores persisted view state after the canvas has been sized and loaded.</summary>
    public void RestoreView(double pixelsPerSecond, long scrollUs)
    {
        _pixelsPerSecond = TimelineMath.ClampPixelsPerSecond(pixelsPerSecond);
        AutoFit = false;
        _scrollUs = Math.Clamp(scrollUs, 0, MaxScrollUs);
        Invalidate();
        ViewChanged?.Invoke(this, EventArgs.Empty);
    }

    public bool SnapEnabled { get; set; } = true;

    public TimelineSession Session => _session;

    private ProjectFile Project => _session.Project;

    public void SelectClip(string? clipId)
    {
        var changed = _selection.SelectSingle(clipId);
        var found = clipId is null ? null : Project.FindClip(clipId);
        if (found is not null)
        {
            _selectedTrackId = found.Value.Track.Id;
        }

        if (!changed) return;
        Invalidate();
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SelectClips(IEnumerable<string> clipIds, string? primaryId = null)
    {
        if (!_selection.Replace(clipIds, primaryId)) return;
        var found = _selection.PrimaryId is null ? null : Project.FindClip(_selection.PrimaryId);
        if (found is not null) _selectedTrackId = found.Value.Track.Id;
        Invalidate();
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ToggleClip(string clipId)
    {
        if (!_selection.Toggle(clipId)) return;
        var found = Project.FindClip(_selection.PrimaryId ?? clipId);
        if (found is not null) _selectedTrackId = found.Value.Track.Id;
        Invalidate();
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    private void SelectRangeTo(string clipId)
    {
        var ordered = Project.Tracks.OrderBy(track => track.Index)
            .SelectMany(track => track.Clips.OrderBy(clip => clip.TimelineStartUs).ThenBy(clip => clip.Id, StringComparer.Ordinal))
            .Select(clip => clip.Id).ToArray();
        if (!_selection.SelectRange(ordered, clipId)) return;
        var found = Project.FindClip(_selection.PrimaryId ?? clipId);
        if (found is not null) _selectedTrackId = found.Value.Track.Id;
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
        var selectionChanged = _selection.Prune(Project);

        if (Project.FindTrack(_selectedTrackId) is null)
        {
            _selectedTrackId = Project.Tracks.FirstOrDefault()?.Id ?? string.Empty;
        }

        _playheadUs = Math.Min(_playheadUs, Math.Max(0, Project.DurationUs));
        _verticalScrollOffset = Math.Clamp(_verticalScrollOffset, 0, MaxVerticalScroll);
        Invalidate();
        if (selectionChanged) SelectionChanged?.Invoke(this, EventArgs.Empty);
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

    /// <summary>Total painted height needed for the current set of tracks.</summary>
    public int ContentHeight => RulerHeight + 8 + Project.Tracks.Count * (TrackHeight + TrackSpacing);

    /// <summary>Current vertical scroll position in device pixels.</summary>
    public int VerticalScrollOffset => _verticalScrollOffset;

    /// <summary>Furthest the track stack can scroll below the fixed ruler.</summary>
    public int MaxVerticalScroll => Math.Max(0, ContentHeight - Height);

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

    /// <summary>Scrolls the track stack while keeping the time ruler pinned to the top.</summary>
    public void SetVerticalScroll(int pixels)
    {
        var clamped = Math.Clamp(pixels, 0, MaxVerticalScroll);
        if (clamped == _verticalScrollOffset)
        {
            return;
        }

        _verticalScrollOffset = clamped;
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
        var y = RulerHeight + 4 - _verticalScrollOffset;
        foreach (var track in ordered)
        {
            rows.Add((track, new Rectangle(0, y, Width, TrackHeight)));
            y += TrackHeight + TrackSpacing;
        }

        return rows;
    }

    private Rectangle TrackBody(Rectangle row) =>
        new(GutterWidth, row.Y, Math.Max(0, Width - GutterWidth), row.Height);

    private Rectangle MuteChip(Rectangle row) => new(LogicalToDeviceUnits(12), row.Y + LogicalToDeviceUnits(30), LogicalToDeviceUnits(22), LogicalToDeviceUnits(17));

    private Rectangle HiddenChip(Rectangle row) => new(LogicalToDeviceUnits(38), row.Y + LogicalToDeviceUnits(30), LogicalToDeviceUnits(22), LogicalToDeviceUnits(17));

    private Rectangle ClipRect(TimelineClip clip, Rectangle row)
    {
        var x = XForTime(clip.TimelineStartUs);
        var w = Math.Max(3, (int)Math.Round(TimelineMath.MicrosecondsToPixels(clip.TimelineDurationUs, _pixelsPerSecond)));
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
        DrawMarquee(g);
        DrawRuler(g);
        DrawGutter(g, rows);
        DrawSnapGuide(g, rows);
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

                var dragging = _mode == DragMode.Move
                    ? _dragClipIds.Contains(clip.Id)
                    : _mode is DragMode.TrimIn or DragMode.TrimOut && string.Equals(_dragClipId, clip.Id, StringComparison.Ordinal);
                if (dragging)
                {
                    rect = PendingRect(clip, track, row, rect);
                }

                var selected = _selection.Contains(clip.Id);
                var primary = string.Equals(clip.Id, _selection.PrimaryId, StringComparison.Ordinal);
                var isAudio = track.KindValue == TrackKind.Audio;
                Color top, bottom;
                if (selected)
                {
                    top    = isAudio ? UiTheme.ClipAudioSel : UiTheme.ClipVideoSel;
                    bottom = isAudio ? UiTheme.ClipAudio    : UiTheme.ClipVideo;
                }
                else if (dragging)
                {
                    top    = Blend(isAudio ? UiTheme.ClipAudioTop : UiTheme.ClipVideoTop, Color.White, 0.14f);
                    bottom = Blend(isAudio ? UiTheme.ClipAudio    : UiTheme.ClipVideo,    Color.White, 0.08f);
                }
                else
                {
                    top    = isAudio ? UiTheme.ClipAudioTop : UiTheme.ClipVideoTop;
                    bottom = isAudio ? UiTheme.ClipAudio    : UiTheme.ClipVideo;
                }

                var displayRow = row;
                if (dragging && _mode == DragMode.Move)
                {
                    var targetRow = rows.FirstOrDefault(candidate => candidate.Track.Index == track.Index + _dragTrackIndexDelta);
                    if (targetRow.Row.Height > 0) displayRow = targetRow.Row;
                }

                var visibleRect = Rectangle.Intersect(rect, TrackBody(displayRow));
                if (visibleRect.Width <= 0 || visibleRect.Height <= 0)
                {
                    continue;
                }

                using (var path = UiTheme.RoundedRect(rect, 4f))
                {
                    using var fill = new LinearGradientBrush(rect, top, bottom, LinearGradientMode.Vertical);
                    g.FillPath(fill, path);

                    // Selected clips get a brighter border; unselected get a 1 px dim outline.
                    var borderColor = primary
                        ? UiTheme.Playhead
                        : selected ? UiTheme.AccentHot
                        : Color.FromArgb(60, 68, 82);
                    using var border = new Pen(borderColor, primary ? 2.5f : selected ? 1.5f : 1f);
                    g.DrawPath(border, path);
                }

                if (primary)
                {
                    using var anchor = new SolidBrush(UiTheme.Playhead);
                    g.FillEllipse(anchor, rect.X + 5, rect.Y + 5, 6, 6);
                }

                if (!isAudio)
                {
                    DrawVideoFilmstrip(g, rect, visibleRect, clip);
                }
                else
                {
                    DrawAudioWaveform(g, rect, visibleRect, clip);
                }

                if (Project.FindAsset(clip.AssetId)?.HasAudio == true)
                {
                    DrawFadeOverlays(g, rect, visibleRect, clip);
                }

                // Name and duration, clipped to the clip body so short clips do not bleed.
                var textArea = Rectangle.Inflate(rect, -8, 0);
                textArea.Height = rect.Height;
                g.SetClip(Rectangle.Intersect(visibleRect, new Rectangle(rect.X, rect.Y, rect.Width, rect.Height)));
                var durationText = TimelineMath.FormatTimecode(clip.TimelineDurationUs);
                // Audio clips show a small "A" prefix so the type is readable without waveforms.
                var durationLabel = isAudio ? "♪ " + durationText : durationText;
                var durationWidth = 0;
                using (var metaFont = UiTheme.Mono(8f))
                {
                    durationWidth = (int)g.MeasureString(durationLabel, metaFont).Width;
                }

                // The name gets the width the duration is not using, and is ellipsised inside it.
                var showDuration = rect.Width > durationWidth + 26;
                var nameWidth = textArea.Width - (showDuration ? durationWidth + 12 : 0);
                if (nameWidth > 16)
                {
                    using var nameFont = UiTheme.Body(8.5f, FontStyle.Bold);
                    using var nameBrush = new SolidBrush(Color.FromArgb(230, 236, 244));
                    var label = string.IsNullOrWhiteSpace(clip.Name) ? clip.Id : clip.Name;
                    TextRenderer.DrawText(g, label, nameFont,
                        new Rectangle(textArea.X, rect.Y + LogicalToDeviceUnits(8), nameWidth, LogicalToDeviceUnits(18)),
                        nameBrush.Color,
                        TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                }

                if (showDuration)
                {
                    using var metaFont = UiTheme.Mono(7f);
                    using var metaBrush = new SolidBrush(Color.FromArgb(180, 200, 220));
                    g.DrawString(durationLabel, metaFont, metaBrush, rect.Right - durationWidth - 5, rect.Y + 10);
                }

                if (selected)
                {
                    // Trim grab handles — bright vertical bars at each end.
                    using var handle = new SolidBrush(Color.FromArgb(220, 228, 240));
                    g.FillRectangle(handle, rect.X + 2, rect.Y + rect.Height / 2 - 9, 3, 18);
                    g.FillRectangle(handle, rect.Right - 5, rect.Y + rect.Height / 2 - 9, 3, 18);
                }

                g.ResetClip();
            }
        }
    }

    private void DrawVideoFilmstrip(Graphics g, Rectangle rect, Rectangle visibleRect, TimelineClip clip)
    {
        var asset = Project.FindAsset(clip.AssetId);
        if (asset is null || asset.Width <= 0 || asset.Height <= 0)
        {
            return;
        }

        var tileWidth = LogicalToDeviceUnits(72);
        var tileCount = Math.Clamp((int)Math.Ceiling(rect.Width / (double)tileWidth), 1, 12);
        tileWidth = Math.Max(1, rect.Width / tileCount);
        var tileHeight = Math.Max(LogicalToDeviceUnits(24), rect.Height - LogicalToDeviceUnits(4));
        var oldInterpolation = g.InterpolationMode;
        var oldCompositing = g.CompositingMode;
        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
        g.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceOver;
        g.SetClip(visibleRect);

        for (var index = 0; index < tileCount; index++)
        {
            var sourceTime = clip.SourceInUs + (long)Math.Round(
                clip.SourceDurationUs * ((index + 0.5) / tileCount));
            var thumbnail = _thumbnailCache.TryGet(asset, sourceTime, tileWidth, tileHeight);
            var tile = new Rectangle(rect.X + index * tileWidth, rect.Y + 2, tileWidth + 1, tileHeight);
            if (thumbnail is not null)
            {
                using (thumbnail)
                using (var shade = new SolidBrush(Color.FromArgb(72, 0, 0, 0)))
                {
                    g.DrawImage(thumbnail, tile);
                    g.FillRectangle(shade, tile);
                }
            }
            else
            {
                using var placeholder = new SolidBrush(Color.FromArgb(22, 255, 255, 255));
                g.FillRectangle(placeholder, tile);
            }
        }

        g.ResetClip();
        g.InterpolationMode = oldInterpolation;
        g.CompositingMode = oldCompositing;
    }

    private void DrawAudioWaveform(Graphics g, Rectangle rect, Rectangle visibleRect, TimelineClip clip)
    {
        var asset = Project.FindAsset(clip.AssetId);
        if (asset is null)
        {
            return;
        }

        var waveform = _waveformCache.TryGet(asset);
        g.SetClip(visibleRect);
        if (waveform is null)
        {
            using var pending = new Pen(Color.FromArgb(92, UiTheme.Waveform.R, UiTheme.Waveform.G, UiTheme.Waveform.B), 1f);
            g.DrawLine(pending, rect.X, rect.Y + rect.Height / 2, rect.Right, rect.Y + rect.Height / 2);
            g.ResetClip();
            return;
        }

        using var wave = new Pen(Color.FromArgb(184, UiTheme.Waveform.R, UiTheme.Waveform.G, UiTheme.Waveform.B), 1f);
        var halfHeight = Math.Max(2, rect.Height / 2 - LogicalToDeviceUnits(5));
        var durationUs = Math.Max(1L, clip.SourceDurationUs);
        for (var x = Math.Max(rect.Left, visibleRect.Left); x < Math.Min(rect.Right, visibleRect.Right); x += 2)
        {
            // Query the entire source span covered by this screen column. A single sampled bin can
            // miss a transient when zoomed out; each clip's in-point keeps trims and splits aligned.
            var startFraction = Math.Clamp((x - rect.Left) / (double)Math.Max(1, rect.Width), 0, 1);
            var endFraction = Math.Clamp((x + 2 - rect.Left) / (double)Math.Max(1, rect.Width), 0, 1);
            var sourceStartUs = clip.SourceInUs + (long)Math.Round(durationUs * startFraction);
            var sourceEndUs = clip.SourceInUs + (long)Math.Round(durationUs * endFraction);
            var amplitude = Math.Clamp(waveform.PeakBetween(sourceStartUs, sourceEndUs), 0.04f, 1f);
            var height = (int)Math.Round(halfHeight * amplitude);
            var centre = rect.Y + rect.Height / 2;
            g.DrawLine(wave, x, centre - height, x, centre + height);
        }

        g.ResetClip();
    }

    private void DrawFadeOverlays(Graphics g, Rectangle rect, Rectangle visibleRect, TimelineClip clip)
    {
        var fadeIn = _mode == DragMode.FadeIn && string.Equals(_dragClipId, clip.Id, StringComparison.Ordinal)
            ? _dragFadeInUs : clip.FadeInDurationUs;
        var fadeOut = _mode == DragMode.FadeOut && string.Equals(_dragClipId, clip.Id, StringComparison.Ordinal)
            ? _dragFadeOutUs : clip.FadeOutDurationUs;
        var duration = Math.Max(1L, clip.TimelineDurationUs);
        var inWidth = (int)Math.Round(rect.Width * (fadeIn / (double)duration));
        var outWidth = (int)Math.Round(rect.Width * (fadeOut / (double)duration));
        using var shade = new SolidBrush(Color.FromArgb(52, 240, 246, 255));
        using var line = new Pen(Color.FromArgb(205, 138, 230, 255), 1.2f);
        g.SetClip(visibleRect);
        if (inWidth > 0)
        {
            g.FillPolygon(shade, new[] { new Point(rect.Left, rect.Bottom), new Point(rect.Left + inWidth, rect.Bottom), new Point(rect.Left + inWidth, rect.Top) });
            g.DrawLine(line, rect.Left, rect.Bottom - 1, rect.Left + inWidth, rect.Top + 1);
        }

        if (outWidth > 0)
        {
            g.FillPolygon(shade, new[] { new Point(rect.Right, rect.Bottom), new Point(rect.Right - outWidth, rect.Bottom), new Point(rect.Right - outWidth, rect.Top) });
            g.DrawLine(line, rect.Right - 1, rect.Bottom - 1, rect.Right - outWidth, rect.Top + 1);
        }

        using var handle = new SolidBrush(Color.FromArgb(235, 182, 238, 255));
        g.FillRectangle(handle, rect.Left + Math.Max(2, inWidth) - 2, rect.Bottom - 6, 4, 5);
        g.FillRectangle(handle, rect.Right - Math.Max(2, outWidth) - 2, rect.Bottom - 6, 4, 5);
        g.ResetClip();
    }

    private (Rectangle FadeIn, Rectangle FadeOut) FadeHandleRects(Rectangle clipRect)
    {
        var handleWidth = LogicalToDeviceUnits(12);
        var handleHeight = LogicalToDeviceUnits(12);
        return (new Rectangle(clipRect.Left, clipRect.Bottom - handleHeight, handleWidth, handleHeight),
            new Rectangle(clipRect.Right - handleWidth, clipRect.Bottom - handleHeight, handleWidth, handleHeight));
    }

    private void OnThumbnailReady()
    {
        if (IsDisposed || !IsHandleCreated)
        {
            return;
        }

        try
        {
            BeginInvoke((MethodInvoker)Invalidate);
        }
        catch (InvalidOperationException)
        {
            // The form can close between the handle check and BeginInvoke.
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timelineContextMenu?.Dispose();
            _timelineContextMenu = null;
            _thumbnailCache.ThumbnailReady -= OnThumbnailReady;
            _thumbnailCache.Dispose();
            _waveformCache.WaveformReady -= OnThumbnailReady;
            _waveformCache.Dispose();
        }

        base.Dispose(disposing);
    }

    private Rectangle PendingRect(TimelineClip clip, Track track, Rectangle row, Rectangle current)
    {
        var y = row.Y + 7;
        var h = row.Height - 14;

        if (_mode == DragMode.Move)
        {
            var targetIndex = track.Index + _dragTrackIndexDelta;
            var targetRow = TrackRows().FirstOrDefault(r => r.Track.Index == targetIndex);
            if (targetRow.Row.Height > 0)
            {
                y = targetRow.Row.Y + 7;
                h = targetRow.Row.Height - 14;
            }

            var start = _dragClipIds.Contains(clip.Id) ? clip.TimelineStartUs + _dragGroupDeltaUs : _dragStartUs;
            var x = XForTime(start);
            return new Rectangle(x, y, Math.Max(3, (int)Math.Round(TimelineMath.MicrosecondsToPixels(clip.TimelineDurationUs, _pixelsPerSecond))), h);
        }

        var startX = XForTime(_dragStartUs);
        var timelineDuration = TimelineMath.TimelineDurationUs(_dragDurationUs, clip.SpeedRatio);
        var width = Math.Max(3, (int)Math.Round(TimelineMath.MicrosecondsToPixels(timelineDuration, _pixelsPerSecond)));
        return new Rectangle(startX, y, width, Math.Max(6, h));
    }

    private void DrawRuler(Graphics g)
    {
        // The ruler spans the full width. The gutter portion has the same background but no ticks.
        using (var back = new SolidBrush(UiTheme.Background))
        {
            g.FillRectangle(back, 0, 0, Width, RulerHeight);
        }

        // Subtle bottom border across the full width; gutter edge handled in DrawTracksBackground.
        using var border = new Pen(UiTheme.Border);
        g.DrawLine(border, 0, RulerHeight - 1, Width, RulerHeight - 1);

        var step = TimelineMath.RulerStepUs(_pixelsPerSecond, 84);
        var first = _scrollUs / step * step;
        using var tickMajor = new Pen(Color.FromArgb(58, 65, 78));
        using var tickMinor = new Pen(Color.FromArgb(42, 47, 58));
        using var labelFont = UiTheme.Mono(7.5f);
        using var labelBrush = new SolidBrush(UiTheme.TextDim);

        for (var t = first; ; t += step)
        {
            var x = XForTime(t);
            if (x > Width) break;
            if (x < GutterWidth) continue;

            // Major tick — full height of tick zone
            g.DrawLine(tickMajor, x, RulerHeight - 10, x, RulerHeight - 1);
            g.DrawString(TimelineMath.FormatTimecode(t), labelFont, labelBrush, x + 4, 5);

            // Minor ticks between labelled ones.
            for (var i = 1; i < 4; i++)
            {
                var mx = XForTime(t + step * i / 4);
                if (mx > GutterWidth && mx < Width)
                {
                    g.DrawLine(tickMinor, mx, RulerHeight - 5, mx, RulerHeight - 1);
                }
            }
        }
    }

    private void DrawGutter(Graphics g, List<(Track Track, Rectangle Row)> rows)
    {
        using var nameFont   = UiTheme.Body(8.5f, FontStyle.Bold);
        using var badgeFont  = UiTheme.Body(7f,   FontStyle.Bold);
        using var dimFont    = UiTheme.Mono(7f);

        foreach (var (track, row) in rows)
        {
            var selected = string.Equals(track.Id, _selectedTrackId, StringComparison.Ordinal);
            if (selected)
            {
                using var highlight = new SolidBrush(Color.FromArgb(30, 34, 42));
                g.FillRectangle(highlight, 0, row.Y, GutterWidth - 1, row.Height);
                // Left accent stripe for the active track.
                using var stripe = new SolidBrush(UiTheme.Accent);
                g.FillRectangle(stripe, 0, row.Y, 3, row.Height);
            }

            // Kind badge: a small coloured pill ("V1", "V2", "A1" …) in the top-left of the gutter.
            // Kept visually separate from the track name so they cannot be read as one string.
            var tag = track.KindValue == TrackKind.Audio
                ? "A" + (track.Index + 1)
                : "V" + (track.Index + 1);
            var tagColor = track.KindValue == TrackKind.Audio ? UiTheme.ClipAudioTop : UiTheme.Accent;

            var badgeRect = new Rectangle(LogicalToDeviceUnits(10), row.Y + LogicalToDeviceUnits(8), LogicalToDeviceUnits(26), LogicalToDeviceUnits(16));
            using (var badgePath = UiTheme.RoundedRect(badgeRect, 3f))
            using (var badgeFill = new SolidBrush(Color.FromArgb(selected ? 52 : 38, tagColor.R, tagColor.G, tagColor.B)))
            {
                g.FillPath(badgeFill, badgePath);
            }
            using (var tagBrush = new SolidBrush(tagColor))
            {
                TextRenderer.DrawText(g, tag, badgeFont,
                    new Rectangle(badgeRect.X, badgeRect.Y, badgeRect.Width, badgeRect.Height),
                    tagBrush.Color,
                    TextFormatFlags.NoPadding | TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            }

            // Track name — right of the badge, one line only with ellipsis.
            using var nameBrush = new SolidBrush(selected ? UiTheme.Text : UiTheme.TextDim);
            TextRenderer.DrawText(g, string.IsNullOrWhiteSpace(track.Name) || string.Equals(track.Name, tag, StringComparison.OrdinalIgnoreCase)
                    ? (track.KindValue == TrackKind.Audio ? "Audio" : "Video") : track.Name,
                nameFont,
                new Rectangle(LogicalToDeviceUnits(42), row.Y + LogicalToDeviceUnits(8), GutterWidth - LogicalToDeviceUnits(50), LogicalToDeviceUnits(19)),
                nameBrush.Color,
                TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

            // Second line: M / H chips then clip count.
            DrawChip(g, MuteChip(row), "M", track.Muted,   UiTheme.Warning);
            DrawChip(g, HiddenChip(row), "H", track.Hidden, UiTheme.Accent);

            using var countBrush = new SolidBrush(UiTheme.TextFaint);
            TextRenderer.DrawText(g,
                track.Clips.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) + " clip(s)",
                dimFont,
                new Rectangle(LogicalToDeviceUnits(66), row.Y + LogicalToDeviceUnits(31), GutterWidth - LogicalToDeviceUnits(74), LogicalToDeviceUnits(17)),
                countBrush.Color,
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

        // Semi-transparent column tint over the track area.
        if (rows.Count > 0)
        {
            var lastRow = rows[^1];
            using var tint = new SolidBrush(Color.FromArgb(18, UiTheme.Playhead.R, UiTheme.Playhead.G, UiTheme.Playhead.B));
            g.FillRectangle(tint, x, RulerHeight, 1, lastRow.Row.Bottom - RulerHeight);
        }

        using var pen = new Pen(UiTheme.Playhead, 1.5f);
        g.DrawLine(pen, x, 0, x, Height);

        // Downward-pointing arrowhead in the ruler.
        var marker = new[]
        {
            new PointF(x - 5.5f, 1),
            new PointF(x + 5.5f, 1),
            new PointF(x,         10),
        };
        using var brush = new SolidBrush(UiTheme.Playhead);
        g.FillPolygon(brush, marker);
        using var headBorder = new Pen(Color.FromArgb(180, 60, 60), 1f);
        g.DrawPolygon(headBorder, marker);
    }

    /// <summary>Shows the target currently attracting a drag without replacing the playhead itself.</summary>
    private void DrawSnapGuide(Graphics g, List<(Track Track, Rectangle Row)> rows)
    {
        if (_snapGuideTarget is null)
        {
            return;
        }

        var x = XForTime(_snapGuideTarget.Us);
        if (x < GutterWidth || x > Width)
        {
            return;
        }

        var bottom = rows.Count > 0 ? rows[^1].Row.Bottom : Height;
        using var line = new Pen(UiTheme.AccentHot, 1.5f) { DashStyle = DashStyle.Dash };
        g.DrawLine(line, x, 0, x, Math.Max(RulerHeight, bottom));
        using var marker = new SolidBrush(UiTheme.AccentHot);
        g.FillEllipse(marker, x - 3, RulerHeight - 3, 6, 6);
    }

    private void DrawMarquee(Graphics g)
    {
        if (_mode != DragMode.Marquee || _marqueeRect.Width < 2 || _marqueeRect.Height < 2)
        {
            return;
        }

        using var fill = new SolidBrush(Color.FromArgb(38, UiTheme.Accent.R, UiTheme.Accent.G, UiTheme.Accent.B));
        using var border = new Pen(UiTheme.AccentHot, 1f) { DashStyle = DashStyle.Dash };
        g.FillRectangle(fill, _marqueeRect);
        g.DrawRectangle(border, _marqueeRect);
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
        ClearSnapFeedback();

        if (e.Button == MouseButtons.Right)
        {
            _mode = DragMode.None;
            ShowTimelineContextMenu(e.Location);
            return;
        }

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
                SelectTrack(track.Id);
                _mode = DragMode.Marquee;
                _marqueeRect = Rectangle.Empty;
                return;
            }

            var (clip, rect) = hit.Value;
            if (ModifierKeys.HasFlag(Keys.Control))
            {
                ToggleClip(clip.Id);
                SelectTrack(track.Id);
                _mode = DragMode.None;
                return;
            }

            if (ModifierKeys.HasFlag(Keys.Shift))
            {
                SelectRangeTo(clip.Id);
                SelectTrack(track.Id);
                _mode = DragMode.None;
                return;
            }

            if (!_selection.Contains(clip.Id))
            {
                SelectClip(clip.Id);
            }

            _dragClipId = clip.Id;
            _dragTrackId = track.Id;
            _dragOriginStartUs = clip.TimelineStartUs;
            _dragStartUs = clip.TimelineStartUs;
            _dragSourceInUs = clip.SourceInUs;
            _dragInUs = clip.SourceInUs;
            _dragDurationUs = clip.SourceDurationUs;
            _dragFadeInUs = clip.FadeInDurationUs;
            _dragFadeOutUs = clip.FadeOutDurationUs;
            SelectTrack(track.Id);

            _dragClipIds.Clear();
            _dragClipIds.UnionWith(_selection.ClipIds);
            _dragGroupDeltaUs = 0;
            _dragOriginTrackIndex = track.Index;
            _dragTrackIndexDelta = 0;

            var fadeHandles = FadeHandleRects(rect);
            if (_dragClipIds.Count == 1 && Project.FindAsset(clip.AssetId)?.HasAudio == true && fadeHandles.FadeIn.Contains(e.Location))
            {
                _mode = DragMode.FadeIn;
            }
            else if (_dragClipIds.Count == 1 && Project.FindAsset(clip.AssetId)?.HasAudio == true && fadeHandles.FadeOut.Contains(e.Location))
            {
                _mode = DragMode.FadeOut;
            }
            else if (_dragClipIds.Count == 1 && e.X - rect.Left <= EdgeGrabPixels)
            {
                _mode = DragMode.TrimIn;
            }
            else if (_dragClipIds.Count == 1 && rect.Right - e.X <= EdgeGrabPixels)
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
            case DragMode.Marquee:
                _marqueeRect = Rectangle.FromLTRB(
                    Math.Min(_dragOrigin.X, e.X), Math.Min(_dragOrigin.Y, e.Y),
                    Math.Max(_dragOrigin.X, e.X), Math.Max(_dragOrigin.Y, e.Y));
                Invalidate();
                break;

            case DragMode.Scrub:
                ScrubTo(e.X);
                break;

            case DragMode.Move when _dragClipId is not null:
            {
                var proposedDelta = TimelineMath.PixelsToMicroseconds(e.X - _dragOrigin.X, _pixelsPerSecond, 0);
                var earliest = _dragClipIds.Select(id => Project.FindClip(id)?.Clip.TimelineStartUs ?? 0).DefaultIfEmpty(0).Min();
                proposedDelta = Math.Max(-earliest, proposedDelta);
                var row = TrackRows().FirstOrDefault(r => e.Y >= r.Row.Y && e.Y <= r.Row.Bottom);
                var sourceTrack = Project.Tracks.FirstOrDefault(track => track.Index == _dragOriginTrackIndex);
                if (row.Track is not null && sourceTrack is not null && row.Track.KindValue == sourceTrack.KindValue)
                {
                    _dragTrackId = row.Track.Id;
                    _dragTrackIndexDelta = row.Track.Index - sourceTrack.Index;
                }

                var snapped = SnapGroup(proposedDelta, _dragTrackIndexDelta);
                _dragGroupDeltaUs = snapped.DeltaUs;
                _dragStartUs = _dragOriginStartUs + _dragGroupDeltaUs;
                SetSnapFeedback(snapped.Target);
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

                var minimum = 0L;
                var maximum = clip.SourceInUs + clip.SourceDurationUs - 1;
                var proposedStart = Math.Clamp(clip.TimelineStartUs + deltaUs, 0, clip.TimelineEndUs - 1);
                var snapped = SnapPoint(proposedStart, _dragTrackId, _dragClipId);
                var timelineDuration = Math.Max(1, clip.TimelineEndUs - snapped.Us);
                var snappedIn = Math.Clamp(clip.SourceOutUs - TimelineMath.SourceDurationForTimelineUs(timelineDuration, clip.SpeedRatio), minimum, maximum);
                var sourceDuration = clip.SourceOutUs - snappedIn;
                _dragInUs = snappedIn;
                _dragStartUs = clip.TimelineEndUs - TimelineMath.TimelineDurationUs(sourceDuration, clip.SpeedRatio);
                _dragDurationUs = sourceDuration;
                SetSnapFeedback(_dragStartUs == snapped.Us ? snapped.Target : null, "trim in");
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

                var proposedEnd = Math.Max(clip.TimelineStartUs + 1, clip.TimelineEndUs + deltaUs);
                var snapped = SnapPoint(proposedEnd, _dragTrackId, _dragClipId);
                var timelineDuration = Math.Max(1, snapped.Us - clip.TimelineStartUs);
                var snappedOut = Math.Clamp(clip.SourceInUs + TimelineMath.SourceDurationForTimelineUs(timelineDuration, clip.SpeedRatio),
                    clip.SourceInUs + 1, asset.DurationUs);
                _dragDurationUs = Math.Max(1, snappedOut - clip.SourceInUs);
                _dragStartUs = clip.TimelineStartUs;
                SetSnapFeedback(clip.TimelineStartUs + TimelineMath.TimelineDurationUs(_dragDurationUs, clip.SpeedRatio) == snapped.Us
                    ? snapped.Target : null, "trim out");
                Invalidate();
                break;
            }

            case DragMode.FadeIn when _dragClipId is not null:
            case DragMode.FadeOut when _dragClipId is not null:
            {
                var clip = Project.FindClip(_dragClipId)?.Clip;
                if (clip is null) break;
                var pointerUs = Math.Clamp(TimeAtX(e.X), clip.TimelineStartUs, clip.TimelineEndUs);
                if (_mode == DragMode.FadeIn)
                {
                    _dragFadeInUs = Math.Clamp(pointerUs - clip.TimelineStartUs, 0, clip.TimelineDurationUs);
                }
                else
                {
                    _dragFadeOutUs = Math.Clamp(clip.TimelineEndUs - pointerUs, 0, clip.TimelineDurationUs);
                }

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
        var draggedIds = _dragClipIds.ToArray();
        _mode = DragMode.None;
        _dragClipId = null;
        _dragClipIds.Clear();
        ClearSnapFeedback();

        if (mode == DragMode.Marquee)
        {
            if (_dragMoved)
            {
                var selected = new List<string>();
                foreach (var (track, row) in TrackRows())
                {
                    foreach (var clip in track.Clips)
                    {
                        if (ClipRect(clip, row).IntersectsWith(_marqueeRect)) selected.Add(clip.Id);
                    }
                }

                SelectClips(selected, selected.FirstOrDefault());
            }
            else
            {
                SelectClip(null);
                ScrubTo(e.X);
            }

            _marqueeRect = Rectangle.Empty;
            Invalidate();
            return;
        }

        if (!_dragMoved || clipId is null)
        {
            Invalidate();
            return;
        }

        switch (mode)
        {
            case DragMode.Move:
                if (_dragGroupDeltaUs != 0 || _dragTrackIndexDelta != 0)
                {
                    ApplyEdit(draggedIds.Length > 1 ? "Move clips" : "Move clip",
                        p => TimelineEditor.MoveClips(p, draggedIds, _dragGroupDeltaUs, _dragTrackIndexDelta));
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

            case DragMode.FadeIn or DragMode.FadeOut:
            {
                var clip = Project.FindClip(clipId)?.Clip;
                if (clip is not null && (clip.FadeInDurationUs != _dragFadeInUs || clip.FadeOutDurationUs != _dragFadeOutUs))
                {
                    ApplyEdit("Set clip fades", p => TimelineEditor.SetClipAudio(p, clipId, clip.Volume, clip.Pan, _dragFadeInUs, _dragFadeOutUs));
                }

                break;
            }
        }

        Invalidate();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);

        // Ctrl+wheel zooms around the pointer. When added tracks extend below the viewport, the plain
        // wheel moves through those rows; Shift keeps the existing horizontal timeline pan.
        if (ModifierKeys.HasFlag(Keys.Control))
        {
            AutoFit = false;
            ZoomBy(Math.Pow(1.25, e.Delta / 120.0), TimeAtX(e.X), e.X);
            return;
        }

        if (!ModifierKeys.HasFlag(Keys.Shift) && MaxVerticalScroll > 0)
        {
            SetVerticalScroll(_verticalScrollOffset - e.Delta / 2);
            return;
        }

        AutoFit = false;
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
        var proposed = Math.Min(time, limit);
        if (!SnapEnabled || ModifierKeys.HasFlag(Keys.Alt))
        {
            ClearSnapFeedback();
            PlayheadUs = proposed;
            return;
        }

        var snap = SnapEngine.Snap(proposed, SnapEngine.CollectForScrub(Project), _pixelsPerSecond);
        SetSnapFeedback(snap.Target, "playhead");
        PlayheadUs = snap.Us;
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

    private (Track? Track, TimelineClip? Clip) HitTest(Point point)
    {
        foreach (var (track, row) in TrackRows())
        {
            if (point.Y < row.Y || point.Y > row.Bottom)
            {
                continue;
            }

            return point.X >= GutterWidth
                ? (track, HitClip(track, row, point)?.Clip)
                : (track, null);
        }

        return (null, null);
    }

    /// <summary>
    /// Builds the timeline menu from the same hit test used by pointer editing. Only operations that
    /// have a real TimelineEditor implementation are offered; unsupported future features are not
    /// represented by dead controls.
    /// </summary>
    private void ShowTimelineContextMenu(Point location)
    {
        _timelineContextMenu?.Dispose();
        _timelineContextMenu = null;

        var hit = HitTest(location);
        var track = hit.Track;
        var clip = hit.Clip;
        if (clip is not null)
        {
            SelectClip(clip.Id);
            if (track is not null)
            {
                SelectTrack(track.Id);
            }
        }
        else if (track is not null)
        {
            SelectClip(null);
            SelectTrack(track.Id);
        }

        var menu = new ContextMenuStrip
        {
            BackColor = UiTheme.PanelRaised,
            ForeColor = UiTheme.Text,
            Font = UiTheme.Body(9f),
            ShowImageMargin = false,
            ShowCheckMargin = false,
        };
        _timelineContextMenu = menu;

        ToolStripMenuItem AddItem(string text, bool enabled, EventHandler? action = null)
        {
            var item = new ToolStripMenuItem(text)
            {
                Enabled = enabled,
                ForeColor = enabled ? UiTheme.Text : UiTheme.TextFaint,
            };
            if (action is not null)
            {
                item.Click += action;
            }

            menu.Items.Add(item);
            return item;
        }

        void AddSection(string title)
        {
            if (menu.Items.Count > 0)
            {
                menu.Items.Add(new ToolStripSeparator());
            }

            menu.Items.Add(new ToolStripMenuItem(title)
            {
                Enabled = false,
                ForeColor = UiTheme.TextHeading,
                Font = UiTheme.Body(8f, FontStyle.Bold),
            });
        }

        var hasClip = clip is not null;
        var trackId = track?.Id ?? _selectedTrackId;
        var playheadInside = clip is not null &&
            _playheadUs > clip.TimelineStartUs && _playheadUs < clip.TimelineEndUs;

        AddSection("Editing");
        AddItem("Cut", hasClip, (_, _) =>
        {
            if (clip is null) return;
            _clipboardClip = clip.Copy();
            ApplyEdit("Cut clip", p => TimelineEditor.DeleteClip(p, clip.Id));
        });
        AddItem("Copy", hasClip, (_, _) =>
        {
            if (clip is null) return;
            _clipboardClip = clip.Copy();
            StatusMessage?.Invoke("clip copied");
        });
        var pasteTrack = Project.FindTrack(trackId) ?? Project.Tracks.FirstOrDefault();
        var canPaste = _clipboardClip is not null && pasteTrack is not null &&
            Project.FindTrack(_clipboardClip.TrackId)?.KindValue == pasteTrack.KindValue;
        AddItem("Paste at playhead", canPaste, (_, _) =>
        {
            if (_clipboardClip is null || pasteTrack is null) return;
            var pasted = _clipboardClip with
            {
                Id = "clip-" + Guid.NewGuid().ToString("N")[..8],
                TrackId = pasteTrack.Id,
                TimelineStartUs = _playheadUs,
            };
            ApplyEdit("Paste clip", p => TimelineEditor.AddClip(p, pasted));
            if (Project.FindClip(pasted.Id) is not null)
            {
                SelectClip(pasted.Id);
            }
        });
        AddItem("Duplicate", hasClip, (_, _) =>
        {
            if (clip is null) return;
            var duplicate = clip with
            {
                Id = "clip-" + Guid.NewGuid().ToString("N")[..8],
                TimelineStartUs = clip.TimelineEndUs,
            };
            ApplyEdit("Duplicate clip", p => TimelineEditor.AddClip(p, duplicate));
            if (Project.FindClip(duplicate.Id) is not null)
            {
                SelectClip(duplicate.Id);
            }
        });
        AddItem("Delete", hasClip, (_, _) =>
        {
            if (clip is null) return;
            ApplyEdit("Delete clip", p => TimelineEditor.DeleteClip(p, clip.Id));
            SelectClip(null);
        });
        AddItem("Ripple delete", hasClip, (_, _) =>
        {
            if (clip is null) return;
            ApplyEdit("Ripple delete", p => TimelineEditor.RippleDeleteClip(p, clip.Id));
            SelectClip(null);
        });

        AddSection("Timeline controls");
        AddItem("Split at playhead", playheadInside, (_, _) =>
        {
            if (clip is null) return;
            var result = _session.Apply("Split clip", p => TimelineEditor.SplitClip(p, clip.Id, _playheadUs));
            if (!result.Ok)
            {
                StatusMessage?.Invoke(result.Error?.Message ?? "split refused");
                return;
            }

            RefreshState();
            SelectClip(result.CreatedClipId ?? clip.Id);
            EditApplied?.Invoke("Split clip");
        });
        AddItem("Trim start to playhead", playheadInside, (_, _) =>
        {
            if (clip is null) return;
            var targetIn = clip.SourceInUs + (_playheadUs - clip.TimelineStartUs);
            ApplyEdit("Trim clip start", p => TimelineEditor.TrimClipStart(p, clip.Id, targetIn));
        });
        AddItem("Trim end to playhead", playheadInside, (_, _) =>
        {
            if (clip is null) return;
            var targetOut = clip.SourceInUs + (_playheadUs - clip.TimelineStartUs);
            ApplyEdit("Trim clip end", p => TimelineEditor.TrimClipEnd(p, clip.Id, targetOut));
        });

        // Speed, transitions, filters, templates and audio detachment are intentionally absent:
        // this project has no corresponding model operations yet, and a disabled-looking control
        // would falsely imply that the action is supported.
        menu.Show(this, location);
    }

    /// <summary>
    /// Finds the closest magnetic correction for any selected clip edge. The same correction is
    /// applied to every selected clip, preserving the group rather than snapping members apart.
    /// </summary>
    private (long DeltaUs, SnapCandidate? Target) SnapGroup(long proposedDeltaUs, int trackIndexDelta)
    {
        if (!SnapEnabled || ModifierKeys.HasFlag(Keys.Alt)) return (proposedDeltaUs, null);

        SnapResult? best = null;
        foreach (var clipId in _dragClipIds)
        {
            var found = Project.FindClip(clipId);
            if (found is null) continue;
            var targetIndex = found.Value.Track.Index + trackIndexDelta;
            var target = Project.Tracks.FirstOrDefault(track => track.Index == targetIndex);
            if (target is null || target.KindValue != found.Value.Track.KindValue) continue;

            var candidates = SnapEngine.Collect(Project, target.Index, null, _playheadUs)
                .Where(candidate => candidate.ClipId is null || !_dragClipIds.Contains(candidate.ClipId));
            var start = SnapEngine.Snap(found.Value.Clip.TimelineStartUs + proposedDeltaUs, candidates, _pixelsPerSecond);
            var end = SnapEngine.Snap(found.Value.Clip.TimelineEndUs + proposedDeltaUs, candidates, _pixelsPerSecond);
            foreach (var candidate in new[] { start, end })
            {
                if (!candidate.Snapped) continue;
                if (best is null || Math.Abs(candidate.DeltaUs) < Math.Abs(best.DeltaUs)) best = candidate;
            }
        }

        if (best is null) return (proposedDeltaUs, null);
        var earliest = _dragClipIds.Select(id => Project.FindClip(id)?.Clip.TimelineStartUs ?? 0).DefaultIfEmpty(0).Min();
        return (Math.Max(-earliest, proposedDeltaUs + best.DeltaUs), best.Target);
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

    private SnapResult SnapPoint(long us, string trackId, string? clipId)
    {
        if (!SnapEnabled || ModifierKeys.HasFlag(Keys.Alt))
        {
            return new SnapResult(us, false, null, 0, 0);
        }

        var track = Project.FindTrack(trackId);
        if (track is null)
        {
            return new SnapResult(us, false, null, 0, 0);
        }

        var candidates = SnapEngine.Collect(Project, track.Index, clipId, _playheadUs);
        return SnapEngine.Snap(us, candidates, _pixelsPerSecond);
    }

    private void SetSnapFeedback(SnapCandidate? target, string? gesture = null)
    {
        _snapGuideTarget = target;
        _snapHint = target is null ? null : "snap: " + (gesture ?? target.Describe()) + " → " + target.Describe();
    }

    private void ClearSnapFeedback()
    {
        _snapGuideTarget = null;
        _snapHint = null;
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
        FadeIn,
        FadeOut,
        Pan,
        Marquee,
    }
}
