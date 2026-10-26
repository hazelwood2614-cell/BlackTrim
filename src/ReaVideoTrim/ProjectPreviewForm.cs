using System.Drawing;
using System.Globalization;
using System.Windows.Forms;
using ReaVideoTrim.Rendering;
using ReaVideoTrim.Timeline;

namespace ReaVideoTrim;

/// <summary>
/// A deliberately small project preview: open a .reatl, scrub, play the whole timeline, read the
/// timecode. Milestone C replaces this with the real editing workspace; nothing here is meant to be
/// the final interface, which is why it stays on one screen and adds no editing controls.
///
/// The frames come from a rendered proxy (see <see cref="SequencePreview"/>), so what is shown is the
/// exporter's own composition rather than a second, hand-written renderer that could disagree.
/// </summary>
public sealed class ProjectPreviewForm : Form
{
    private readonly Label _lblProject = new() { AutoSize = false, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };
    private readonly Label _lblTimecode = new() { AutoSize = false, Width = 320, TextAlign = ContentAlignment.MiddleLeft, Text = "timecode: --" };
    private readonly Label _lblStatus = new() { AutoSize = false, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, Text = "preparing preview..." };
    private readonly PictureBox _picture = new() { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom, BackColor = Color.Black };
    private readonly TrackBar _seek = new() { Dock = DockStyle.Fill, Minimum = 0, Maximum = 1000, TickStyle = TickStyle.None };
    private readonly Button _btnOpen = new() { Text = "Open project...", AutoSize = true, Padding = new Padding(10, 6, 10, 6) };
    private readonly Button _btnPlay = new() { Text = "Play", AutoSize = true, Padding = new Padding(10, 6, 10, 6), Enabled = false };
    private readonly Button _btnPause = new() { Text = "Pause", AutoSize = true, Padding = new Padding(10, 6, 10, 6), Enabled = false };
    private readonly System.Windows.Forms.Timer _clock = new() { Interval = 20 };
    private readonly System.Windows.Forms.Timer _seekDebounce = new() { Interval = 120 };

    private ProjectFile? _project;
    private string? _projectPath;
    private SequencePreview? _preview;
    private SequencePlayer? _player;
    private double _position;
    private bool _playing;
    private Bitmap? _frame;
    private CancellationTokenSource? _prepareCts;

    // Playback is driven by the wall clock, not by the timer's tick count: the decoder delivers
    // frames in bursts (and always faster than real time at the start), so a tick-counter clock ran
    // the sequence at whatever speed the timer happened to fire. Each tick now works out which frame
    // should be on screen at this instant and drops everything older than that.
    private readonly System.Diagnostics.Stopwatch _playClock = new();
    private double _playStartSeconds;
    private long _playFrameIndex;
    private long _playStartFrameIndex;

    public ProjectPreviewForm(ProjectFile? project = null, string? projectPath = null)
    {
        Text = "Project preview";
        MinimumSize = new Size(720, 520);
        Size = new Size(980, 700);
        StartPosition = FormStartPosition.CenterParent;
        Font = new Font(FontFamily.GenericSansSerif, 9f);

        BuildLayout();

        _btnOpen.Click += (_, _) => OpenProject();
        _btnPlay.Click += (_, _) => StartPlayback();
        _btnPause.Click += (_, _) => StopPlayback();
        // Scrubbing spawns a decoder per frame, so a drag is debounced instead of decoded 40 times.
        // While playing, the slider follows the playhead, so its own changes must not seek back.
        _seek.Scroll += (_, _) => { _seekDebounce.Stop(); _seekDebounce.Start(); };
        _seek.ValueChanged += (_, _) =>
        {
            if (_preview is null || _playing)
            {
                return;
            }

            _seekDebounce.Stop();
            _seekDebounce.Start();
        };
        _seekDebounce.Tick += (_, _) => { _seekDebounce.Stop(); SeekToSlider(); };
        _clock.Tick += (_, _) => PumpPlayback();

        FormClosing += (_, _) => Shutdown();
        Shown += (_, _) =>
        {
            if (project is not null)
            {
                LoadProject(project, projectPath);
            }
        };
    }

    private void BuildLayout()
    {
        var toolbar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 44, Padding = new Padding(8, 6, 8, 6), WrapContents = false };
        toolbar.Controls.Add(_btnOpen);
        toolbar.Controls.Add(_btnPlay);
        toolbar.Controls.Add(_btnPause);
        toolbar.Controls.Add(_lblProject);
        _lblProject.Width = 420;

        var header = new Panel { Dock = DockStyle.Top, Height = 28 };
        var headerLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2 };
        headerLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        headerLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 330));
        headerLayout.Controls.Add(_lblStatus, 0, 0);
        headerLayout.Controls.Add(_lblTimecode, 1, 0);
        header.Controls.Add(headerLayout);

        var seekRow = new Panel { Dock = DockStyle.Top, Height = 34, Padding = new Padding(8, 2, 8, 2) };
        seekRow.Controls.Add(_seek);

        var centre = new Panel { Dock = DockStyle.Fill, Padding = new Padding(8) };
        centre.Controls.Add(_picture);

        Controls.Add(centre);
        Controls.Add(seekRow);
        Controls.Add(header);
        Controls.Add(toolbar);
    }

    private void OpenProject()
    {
        using var dialog = new OpenFileDialog
        {
            Title = "Open a timeline project",
            Filter = "Timeline project (*.reatl)|*.reatl|All files (*.*)|*.*",
        };

        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        var load = ProjectStore.Load(dialog.FileName);
        if (!load.Ok || load.Project is null)
        {
            MessageBox.Show(this, load.Message ?? "The project could not be opened.",
                "Cannot open project", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        LoadProject(load.Project, load.Path);
    }

    private void LoadProject(ProjectFile project, string? path)
    {
        StopPlayback();
        _prepareCts?.Cancel();
        _preview?.Dispose();
        _preview = null;
        _project = project;
        _projectPath = path;
        _position = 0;
        _playFrameIndex = 0;

        Text = "Project preview — " + project.Name;
        _lblProject.Text = string.Format(CultureInfo.InvariantCulture,
            "{0}  |  {1}x{2} @ {3:0.###} fps  |  {4:N2} s  |  {5} frames",
            Path.GetFileName(path ?? project.Name), project.Canvas.Width, project.Canvas.Height,
            project.Canvas.Fps, project.DurationUs / 1_000_000.0, SequenceEvaluator.TotalFrames(project));

        var missing = SequenceEvaluator.MissingMedia(project);
        if (missing.Count > 0)
        {
            _lblStatus.Text = "cannot preview: " + missing[0].Message;
            return;
        }

        _lblStatus.Text = "preparing preview...";
        _seek.Value = 0;
        _btnPlay.Enabled = false;
        _btnPause.Enabled = false;
        UpdateTimecode();

        _prepareCts = new CancellationTokenSource();
        var token = _prepareCts.Token;
        var current = project;

        Task.Run(() =>
        {
            try
            {
                var preview = SequencePreview.Prepare(current, maxWidth: 960);
                if (token.IsCancellationRequested)
                {
                    preview.Dispose();
                    return;
                }

                BeginInvoke(() => AttachPreview(preview));
            }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested)
                {
                    BeginInvoke(() => _lblStatus.Text = "preview failed: " + ex.Message);
                }
            }
        }, token);
    }

    private void AttachPreview(SequencePreview preview)
    {
        if (_project is null || IsDisposed)
        {
            preview.Dispose();
            return;
        }

        _preview?.Dispose();
        _preview = preview;
        _seek.Maximum = Math.Max(1, (int)Math.Round(preview.Duration * 1000));
        _seek.Value = 0;
        _btnPlay.Enabled = true;
        _btnPause.Enabled = false;
        _lblStatus.Text = "ready  |  proxy " + preview.ProxyInfo.Width + "x" + preview.ProxyInfo.Height;
        _position = 0;
        _playFrameIndex = 0;
        RenderAt(_position, "ready");
    }

    private void SeekToSlider()
    {
        if (_preview is null)
        {
            return;
        }

        StopPlayback();
        _position = _seek.Value / 1000.0;
        RenderAt(_position, "paused");
    }

    private void StartPlayback()
    {
        if (_preview is null)
        {
            return;
        }

        if (_position >= _preview.Duration - 0.01)
        {
            _position = 0;
        }

        StopPlayback();
        _playStartSeconds = _position;
        _playFrameIndex = SequenceEvaluator.FrameIndexAt(
            (long)Math.Round(_position * 1_000_000), _project!.Canvas);
        _playStartFrameIndex = _playFrameIndex;
        _player = new SequencePlayer(_preview.ProxyInfo, _position, _preview.Fps, _playFrameIndex);
        _playClock.Restart();
        _playing = true;
        _btnPlay.Enabled = false;
        _btnPause.Enabled = true;
        _clock.Start();
    }

    private void PumpPlayback()
    {
        if (!_playing || _preview is null || _player is null)
        {
            return;
        }

        var target = _playStartSeconds + _playClock.Elapsed.TotalSeconds;

        // The player drops anything the clock has already passed, so the picture follows the clock
        // instead of running at whatever rate the decoder happens to deliver frames.
        var shown = _player.TakeDue(target, out var shownIndex);

        if (shown is not null)
        {
            _playFrameIndex = shownIndex + 1;
            _position = Math.Min(_preview.Duration,
                SequenceEvaluator.FrameStartUs(shownIndex, _project!.Canvas) / 1_000_000.0);
            ShowFrame(shown, _position, "playing");
            SyncSlider(_position);
        }

        // The sequence is over when the decoder has produced everything and the clock has also run
        // past the last frame: either condition alone just means the picture is ahead of the sound
        // of the clock, which is normal for a frame or two.
        var atEnd = target >= _preview.Duration - 1.0 / Math.Max(1.0, _preview.Fps);
        if (_player.Finished && atEnd)
        {
            StopPlayback();
            _position = _preview.Duration;
            _lblStatus.Text = "end of sequence";
            _lblTimecode.Text = string.Format(CultureInfo.InvariantCulture,
                "timecode: {0} / {0}   frame {1}/{1}",
                TimelineMath.FormatTimecode(_project!.DurationUs),
                SequenceEvaluator.TotalFrames(_project));
        }
    }

    private void StopPlayback()
    {
        _playing = false;
        _clock.Stop();
        _playClock.Stop();
        _player?.Dispose();
        _player = null;
        _playFrameIndex = _playStartFrameIndex;
        _btnPlay.Enabled = _preview is not null;
        _btnPause.Enabled = false;
    }

    private void RenderAt(double seconds, string state)
    {
        if (_preview is null)
        {
            return;
        }

        // The last instant of the sequence has no frame of its own; asking for it would fail and
        // report "no frame" where the frame the user wants is the final one.
        var frame = _preview.GrabFrame(Math.Min(seconds, Math.Max(0, _preview.Duration - 1.0 / Math.Max(1, _preview.Fps))));
        if (frame is null)
        {
            _lblStatus.Text = "no frame at " + seconds.ToString("0.000", CultureInfo.InvariantCulture) + " s";
            return;
        }

        ShowFrame(frame, seconds, state);
    }

    private void ShowFrame(Bitmap frame, double seconds, string state)
    {
        var previous = _frame;
        _frame = frame;
        _picture.Image = frame;
        previous?.Dispose();

        var total = SequenceEvaluator.TotalFrames(_project!);
        var index = Math.Min(total, SequenceEvaluator.FrameIndexAt((long)Math.Round(seconds * 1_000_000), _project!.Canvas));
        if (!state.StartsWith("end of sequence", StringComparison.Ordinal))
        {
            _lblStatus.Text = string.Format(CultureInfo.InvariantCulture, "{0}  |  frame-based preview", state);
        }
        _lblTimecode.Text = string.Format(CultureInfo.InvariantCulture,
            "timecode: {0} / {1}   frame {2}/{3}",
            TimelineMath.FormatTimecode((long)Math.Round(seconds * 1_000_000)),
            TimelineMath.FormatTimecode((long)Math.Round((_preview?.Duration ?? 0) * 1_000_000)),
            index, total);
    }

    private void SyncSlider(double seconds)
    {
        var value = Math.Clamp((int)Math.Round(seconds * 1000), _seek.Minimum, _seek.Maximum);
        if (value != _seek.Value)
        {
            _seek.Value = value;
        }
    }

    private void UpdateTimecode()
    {
        if (_project is null)
        {
            return;
        }

        _lblTimecode.Text = string.Format(CultureInfo.InvariantCulture,
            "timecode: {0} / {1}   frame 0/{2}",
            TimelineMath.FormatTimecode(0),
            TimelineMath.FormatTimecode(_project.DurationUs),
            SequenceEvaluator.TotalFrames(_project));
    }

    private void Shutdown()
    {
        _prepareCts?.Cancel();
        StopPlayback();
        _preview?.Dispose();
        _preview = null;
        var frame = _frame;
        _frame = null;
        _picture.Image = null;
        frame?.Dispose();
    }
}
