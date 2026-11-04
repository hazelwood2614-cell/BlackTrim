using System.Drawing;
using System.Globalization;
using System.Windows.Forms;
using ReaVideoTrim.Timeline;
using ReaVideoTrim.Ui;

namespace ReaVideoTrim;

/// <summary>
/// The window. Import -> preview -> trim range -> export, with progress and error reporting.
/// Every operation is delegated to the same classes the command-line modes use.
/// </summary>
public sealed class MainForm : Form
{
    private readonly Button _btnImport = UiTheme.ToolButton("Import video", "Import a video for a quick trim", 112);
    private readonly Button _btnPreviewProject = UiTheme.ToolButton("Project preview", "Preview an existing .reatl project", 128);
    private readonly Button _btnWorkspace = UiTheme.ToolButton("Create project", "Open a new editing workspace", 128);
    private readonly Button _btnPlay = new() { Text = "Play", AutoSize = true, Padding = new Padding(10, 6, 10, 6), Enabled = false };
    private readonly Label _lblSource = new() { AutoSize = false, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, Text = "No video imported yet.", AutoEllipsis = true };
    private readonly Label _lblPosition = new() { AutoSize = false, Width = 190, TextAlign = ContentAlignment.MiddleLeft, Text = "position: --" };
    private readonly PictureBox _preview = new() { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom, BackColor = Color.Black };
    private readonly TimelineStrip _strip = new() { Dock = DockStyle.Fill };
    private readonly NumericUpDown _numStart = new() { DecimalPlaces = 3, Increment = 0.1m, Maximum = 1000000, Width = 100 };
    private readonly NumericUpDown _numEnd = new() { DecimalPlaces = 3, Increment = 0.1m, Maximum = 1000000, Width = 100 };
    private readonly Button _btnSetStart = new() { Text = "Set start = playhead", AutoSize = true };
    private readonly Button _btnSetEnd = new() { Text = "Set end = playhead", AutoSize = true };
    private readonly Button _btnFullClip = new() { Text = "Whole clip", AutoSize = true };
    private readonly Label _lblSelection = new() { AutoSize = false, Width = 260, TextAlign = ContentAlignment.MiddleLeft, Text = "selection: --" };
    private readonly Button _btnExport = new() { Text = "Export...", AutoSize = true, Padding = new Padding(10, 6, 10, 6), Enabled = false };
    private readonly Button _btnCancel = new() { Text = "Cancel", AutoSize = true, Enabled = false };
    private readonly ProgressBar _progress = new() { Width = 320, Height = 18 };
    private readonly Label _lblStatus = new() { AutoSize = false, Width = 340, TextAlign = ContentAlignment.MiddleLeft, Text = "idle" };
    private readonly Label _lblHomeStatus = new();
    private readonly TextBox _log = new()
    {
        Multiline = true,
        ReadOnly = true,
        ScrollBars = ScrollBars.Vertical,
        Dock = DockStyle.Fill,
        BackColor = Color.FromArgb(24, 24, 28),
        ForeColor = Color.FromArgb(200, 205, 212),
        Font = new Font(FontFamily.GenericMonospace, 8.5f),
    };

    private readonly System.Windows.Forms.Timer _playClock = new() { Interval = 15 };

    private MediaInfo? _info;
    private double _playhead;
    private bool _syncingValues;

    private FrameSource? _player;
    private Thread? _playThread;
    private volatile bool _playing;
    private double _playbackOrigin;
    private long _framesRead;
    private Bitmap? _latestFrame;
    private readonly object _frameGate = new();

    private CancellationTokenSource? _exportCts;

    public MainForm()
    {
        Text = "REA Video Trim — Mission 001 proof of concept";
        MinimumSize = new Size(940, 660);
        Size = new Size(1120, 760);
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font(FontFamily.GenericSansSerif, 9f);

        BuildLayout();

        _btnImport.Click += (_, _) => ImportVideo();
        _btnPreviewProject.Click += (_, _) => OpenProjectPreview();
        _btnWorkspace.Click += (_, _) => OpenWorkspace();
        _btnPlay.Click += (_, _) => TogglePlayback();
        _btnSetStart.Click += (_, _) => SetBoundary(fromPlayhead: true);
        _btnSetEnd.Click += (_, _) => SetBoundary(fromPlayhead: false);
        _btnFullClip.Click += (_, _) => ApplySelection(new TrimRange(0, _info?.Duration ?? 0), fromTimeline: true);
        _btnExport.Click += (_, _) => StartExport();
        _btnCancel.Click += (_, _) => _exportCts?.Cancel();
        _numStart.ValueChanged += (_, _) => SelectionFromNumbers();
        _numEnd.ValueChanged += (_, _) => SelectionFromNumbers();
        _strip.SelectionChanged += (_, _) => ApplySelection(_strip.Selection, fromTimeline: false);
        _strip.SeekRequested += (_, t) => SetPlayhead(t, renderFrame: true, pause: true);
        _playClock.Tick += (_, _) => PumpPlayback();
        FormClosing += (_, _) => Shutdown();

        FfmpegLocator.Resolve();
        AppendLog("ffmpeg : " + FfmpegLocator.FfmpegVersion);
        AppendLog("ffprobe: " + FfmpegLocator.FfprobeVersion);
        AppendLog("Ready. Import a video to begin. Nothing is downloaded or installed.");
    }

    private void BuildLayout()
    {
        Text = "REA Video Trim — Home";
        BackColor = UiTheme.Background;
        ForeColor = UiTheme.Text;
        Font = UiTheme.Body(9f);
        MinimumSize = new Size(1120, 700);
        Size = new Size(1460, 860);
        StartPosition = FormStartPosition.CenterScreen;
        DoubleBuffered = true;

        Controls.Add(BuildHomeContent());
        Controls.Add(BuildHomeRail());
    }

    private Control BuildHomeRail()
    {
        var rail = new Panel
        {
            Dock = DockStyle.Left,
            Width = 232,
            BackColor = UiTheme.PanelSunken,
            Padding = new Padding(18, 20, 16, 18),
        };

        var stack = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoScroll = true,
            BackColor = UiTheme.PanelSunken,
        };

        var brand = new Label
        {
            Text = "REA / STUDIO",
            AutoSize = false,
            Width = 190,
            Height = 32,
            ForeColor = UiTheme.Accent,
            Font = UiTheme.Body(15f, FontStyle.Bold),
            TextAlign = ContentAlignment.MiddleLeft,
        };
        stack.Controls.Add(brand);
        stack.Controls.Add(new Label
        {
            Text = "LOCAL VIDEO WORKSPACE",
            AutoSize = false,
            Width = 190,
            Height = 20,
            ForeColor = UiTheme.TextFaint,
            Font = UiTheme.Body(7.5f, FontStyle.Bold),
        });

        var profile = new Panel
        {
            Width = 198,
            Height = 78,
            BackColor = UiTheme.Surface,
            Padding = new Padding(12, 10, 12, 8),
            Margin = new Padding(0, 12, 0, 14),
        };
        profile.Controls.Add(new Label
        {
            Text = "Offline workspace",
            AutoSize = false,
            Dock = DockStyle.Top,
            Height = 24,
            ForeColor = UiTheme.Text,
            Font = UiTheme.Body(10f, FontStyle.Bold),
        });
        profile.Controls.Add(new Label
        {
            Text = "Projects stay on this PC",
            AutoSize = false,
            Dock = DockStyle.Fill,
            ForeColor = UiTheme.TextDim,
            Font = UiTheme.Body(8.5f),
        });
        stack.Controls.Add(profile);

        stack.Controls.Add(RailLabel("START"));
        stack.Controls.Add(RailButton("⌂  Home", "Show the home dashboard", () => SetHomeStatus("Ready to create or open a project.")));
        stack.Controls.Add(RailButton("＋  New project", "Open a new editing workspace", () => _btnWorkspace.PerformClick()));
        stack.Controls.Add(RailButton("□  Open project", "Open an existing .reatl project", OpenProjectInWorkspace));

        stack.Controls.Add(RailLabel("MEDIA"));
        stack.Controls.Add(RailButton("＋  Import video", "Import a video for a quick trim", () => _btnImport.PerformClick()));
        stack.Controls.Add(RailButton("▣  Project preview", "Preview an existing project", () => _btnPreviewProject.PerformClick()));

        var footer = new Label
        {
            Text = "PRIVATE BY DEFAULT\nNo cloud account required",
            AutoSize = false,
            Width = 198,
            Height = 44,
            ForeColor = UiTheme.TextFaint,
            Font = UiTheme.Body(8f),
            Margin = new Padding(0, 22, 0, 0),
        };
        stack.Controls.Add(footer);
        rail.Controls.Add(stack);
        return rail;
    }

    private static Label RailLabel(string text) => new()
    {
        Text = text,
        AutoSize = false,
        Width = 198,
        Height = 24,
        ForeColor = UiTheme.TextFaint,
        Font = UiTheme.Body(7.5f, FontStyle.Bold),
        Margin = new Padding(0, 8, 0, 2),
    };

    private static Button RailButton(string text, string tooltip, Action action)
    {
        var button = UiTheme.ToolButton(text, tooltip, 198);
        button.TextAlign = ContentAlignment.MiddleLeft;
        button.Padding = new Padding(12, 0, 8, 0);
        button.Margin = new Padding(0, 0, 0, 6);
        button.Click += (_, _) => action();
        return button;
    }

    private Control BuildHomeContent()
    {
        var scroll = new Panel
        {
            Dock = DockStyle.Fill,
            AutoScroll = true,
            BackColor = UiTheme.Background,
            Padding = new Padding(34, 28, 34, 28),
        };
        var stack = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
            ColumnCount = 1,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = UiTheme.Background,
        };
        stack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        stack.Controls.Add(BuildCreateHero(), 0, 0);
        stack.Controls.Add(HomeSectionLabel("QUICK START"), 0, 1);

        var cards = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 212,
            WrapContents = false,
            AutoScroll = true,
            BackColor = UiTheme.Background,
            Padding = new Padding(0, 0, 0, 10),
            Margin = new Padding(0, 0, 0, 20),
        };
        cards.Controls.Add(HomeCard("＋", "Import video", "Bring a clip into a quick trim session.", UiTheme.ClipVideoTop, () => _btnImport.PerformClick()));
        cards.Controls.Add(HomeCard("□", "Open project", "Continue editing a saved .reatl project.", UiTheme.Accent, OpenProjectInWorkspace));
        cards.Controls.Add(HomeCard("▣", "Preview project", "Review a finished sequence before export.", UiTheme.ClipAudioTop, () => _btnPreviewProject.PerformClick()));
        cards.Controls.Add(HomeCard("↗", "Editing workspace", "Open the full multitrack editor.", UiTheme.Playhead, () => _btnWorkspace.PerformClick()));
        stack.Controls.Add(cards, 0, 2);

        stack.Controls.Add(HomeSectionLabel("YOUR PROJECTS"), 0, 3);
        stack.Controls.Add(BuildProjectsPanel(), 0, 4);
        _lblHomeStatus.AutoSize = false;
        _lblHomeStatus.Height = 28;
        _lblHomeStatus.Dock = DockStyle.Top;
        _lblHomeStatus.ForeColor = UiTheme.TextDim;
        _lblHomeStatus.Font = UiTheme.Body(9f);
        _lblHomeStatus.Text = "Ready to create or open a project.";
        _lblHomeStatus.Margin = new Padding(0, 12, 0, 0);
        stack.Controls.Add(_lblHomeStatus, 0, 5);

        scroll.Resize += (_, _) => stack.Width = Math.Max(400, scroll.ClientSize.Width - scroll.Padding.Horizontal);
        scroll.Controls.Add(stack);
        return scroll;
    }

    private Control BuildCreateHero()
    {
        var hero = new Panel
        {
            Height = 160,
            Dock = DockStyle.Top,
            BackColor = Color.FromArgb(42, 162, 191),
            Padding = new Padding(28, 22, 28, 22),
            Margin = new Padding(0, 0, 0, 24),
        };
        var eyebrow = new Label
        {
            Text = "CREATE PROJECT",
            AutoSize = false,
            Location = new Point(28, 18),
            Size = new Size(420, 22),
            Height = 22,
            ForeColor = Color.FromArgb(4, 35, 45),
            Font = UiTheme.Body(8f, FontStyle.Bold),
        };
        var title = new Label
        {
            Text = "Start with a clean editing canvas",
            AutoSize = false,
            Location = new Point(28, 40),
            Size = new Size(620, 42),
            ForeColor = Color.FromArgb(5, 20, 26),
            Font = UiTheme.Body(19f, FontStyle.Bold),
        };
        var subtitle = new Label
        {
            Text = "Import footage, arrange tracks, and shape the story in one focused workspace.",
            AutoSize = false,
            Location = new Point(28, 84),
            Size = new Size(680, 28),
            ForeColor = Color.FromArgb(6, 45, 54),
            Font = UiTheme.Body(9.5f),
        };
        _btnWorkspace.AutoSize = false;
        _btnWorkspace.Size = new Size(154, 32);
        _btnWorkspace.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        _btnWorkspace.Location = new Point(hero.ClientSize.Width - _btnWorkspace.Width - 28, 94);
        hero.Resize += (_, _) => _btnWorkspace.Location = new Point(hero.ClientSize.Width - _btnWorkspace.Width - 28, 94);
        hero.Controls.Add(eyebrow);
        hero.Controls.Add(title);
        hero.Controls.Add(subtitle);
        hero.Controls.Add(_btnWorkspace);
        return hero;
    }

    private static Label HomeSectionLabel(string text) => new()
    {
        Text = text,
        AutoSize = false,
        Height = 28,
        Dock = DockStyle.Top,
        ForeColor = UiTheme.TextHeading,
        Font = UiTheme.Body(9f, FontStyle.Bold),
        Margin = new Padding(0, 0, 0, 8),
    };

    private static Panel HomeCard(string icon, string title, string description, Color accent, Action action)
    {
        var card = new Panel
        {
            Width = 218,
            Height = 190,
            BackColor = UiTheme.Panel,
            Margin = new Padding(0, 0, 12, 0),
        };
        var iconLabel = new Label
        {
            Text = icon,
            AutoSize = false,
            Width = 34,
            Height = 30,
            BackColor = UiTheme.Surface,
            ForeColor = accent,
            Font = UiTheme.Body(16f, FontStyle.Bold),
            TextAlign = ContentAlignment.MiddleCenter,
            Location = new Point(14, 12),
            Size = new Size(190, 32),
        };
        var titleLabel = new Label
        {
            Text = title,
            AutoSize = false,
            Location = new Point(14, 50),
            Size = new Size(190, 28),
            ForeColor = UiTheme.Text,
            Font = UiTheme.Body(10.5f, FontStyle.Bold),
        };
        var descriptionLabel = new Label
        {
            Text = description,
            AutoSize = false,
            Location = new Point(14, 82),
            Size = new Size(190, 94),
            ForeColor = UiTheme.TextDim,
            Font = UiTheme.Body(9.5f),
            AutoEllipsis = false,
        };
        card.Controls.Add(iconLabel);
        card.Controls.Add(titleLabel);
        card.Controls.Add(descriptionLabel);
        card.Click += (_, _) => action();
        iconLabel.Click += (_, _) => action();
        titleLabel.Click += (_, _) => action();
        descriptionLabel.Click += (_, _) => action();
        return card;
    }

    private Control BuildProjectsPanel()
    {
        var panel = new Panel
        {
            Height = 178,
            Dock = DockStyle.Top,
            BackColor = UiTheme.PanelSunken,
            Padding = new Padding(24, 20, 24, 20),
            Margin = new Padding(0, 0, 0, 8),
        };
        var title = new Label
        {
            Text = "No recent projects",
            AutoSize = false,
            Location = new Point(24, 18),
            Size = new Size(500, 32),
            ForeColor = UiTheme.Text,
            Font = UiTheme.Body(13f, FontStyle.Bold),
        };
        var description = new Label
        {
            Text = "Open a .reatl project to continue where you left off. Your project files remain local.",
            AutoSize = false,
            Location = new Point(24, 54),
            Size = new Size(720, 32),
            ForeColor = UiTheme.TextDim,
            Font = UiTheme.Body(9f),
        };
        var open = UiTheme.ToolButton("Open project", "Open an existing .reatl project", 116);
        open.Click += (_, _) => OpenProjectInWorkspace();
        open.AutoSize = false;
        open.Size = new Size(132, 30);
        open.Location = new Point(24, 104);
        panel.Controls.Add(title);
        panel.Controls.Add(description);
        panel.Controls.Add(open);
        return panel;
    }

    private void ImportVideo()
    {
        using var dlg = new OpenFileDialog
        {
            Title = "Import a video",
            Filter = "Video files|*.mp4;*.mov;*.mkv;*.avi;*.webm;*.m4v;*.wmv|All files (*.*)|*.*",
            CheckFileExists = true,
        };

        if (dlg.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        try
        {
            StopPlayback();
            _info = MediaProbe.Inspect(dlg.FileName);
            _lblSource.Text = _info.Summary;
            _numStart.Maximum = (decimal)Math.Max(0.05, _info.Duration);
            _numEnd.Maximum = (decimal)Math.Max(0.05, _info.Duration);
            _strip.DurationSeconds = _info.Duration;
            ApplySelection(new TrimRange(0, _info.Duration), fromTimeline: true);
            SetPlayhead(0, renderFrame: true, pause: false);

            _btnPlay.Enabled = true;
            _btnExport.Enabled = true;
            _btnCancel.Enabled = false;
            _progress.Value = 0;
            _lblStatus.Text = "imported";

            AppendLog("imported: " + _info.Path);
            AppendLog("  duration " + _info.Duration.ToString("0.000", CultureInfo.InvariantCulture) + " s, "
                + _info.Width + "x" + _info.Height + ", "
                + _info.FrameRate.ToString("0.###", CultureInfo.InvariantCulture) + " fps, "
                + _info.VideoFrameCount + " frames, audio " + (_info.HasAudio ? _info.AudioCodec : "none")
                + ", sha256 " + Hashing.Sha256File(_info.Path));
        }
        catch (Exception ex)
        {
            Fail("Import failed", ex);
        }
    }

    private void TogglePlayback()
    {
        if (_info is null)
        {
            return;
        }

        if (_playing)
        {
            StopPlayback();
            return;
        }

        try
        {
            if (_playhead >= _info.Duration - _info.FrameDuration)
            {
                SetPlayhead(0, renderFrame: true, pause: false);
            }

            _playbackOrigin = _playhead;
            _framesRead = 0;
            _player = FrameSource.Start(_info, _playhead);
            _playing = true;
            _playThread = new Thread(ReadLoop) { IsBackground = true, Name = "preview-decode" };
            _playThread.Start();
            _btnPlay.Text = "Pause";
            _playClock.Start();
        }
        catch (Exception ex)
        {
            Fail("Preview failed", ex);
        }
    }

    private void ReadLoop()
    {
        while (_playing)
        {
            var frame = _player?.TryReadFrame();
            if (frame is null)
            {
                break;
            }

            lock (_frameGate)
            {
                _latestFrame?.Dispose();
                _latestFrame = frame;
            }

            _framesRead++;
        }

        OnUi(() =>
        {
            if (_playing)
            {
                StopPlayback();
            }
        });
    }

    private void PumpPlayback()
    {
        Bitmap? frame;
        long frames;
        lock (_frameGate)
        {
            frame = _latestFrame;
            _latestFrame = null;
            frames = _framesRead;
        }

        if (frame is not null)
        {
            var previous = _preview.Image;
            _preview.Image = frame;
            previous?.Dispose();
        }

        if (_info is not null && _info.FrameRate > 0.001)
        {
            _playhead = Math.Min(_info.Duration, _playbackOrigin + frames / _info.FrameRate);
            _strip.Playhead = _playhead;
            _lblPosition.Text = PositionText();

            if (_playhead >= _info.Duration - _info.FrameDuration)
            {
                StopPlayback();
            }
        }
    }

    private void StopPlayback()
    {
        _playing = false;
        _playClock.Stop();

        var player = _player;
        _player = null;
        player?.Stop();
        player?.Dispose();

        if (_playThread is { IsAlive: true } thread)
        {
            thread.Join(300);
        }

        _playThread = null;

        lock (_frameGate)
        {
            _latestFrame?.Dispose();
            _latestFrame = null;
        }

        if (!IsDisposed)
        {
            _btnPlay.Text = "Play";
        }
    }

    /// <summary>Shows the frame at the given timeline time. Used by scrubbing and boundary setting.</summary>
    private void SetPlayhead(double seconds, bool renderFrame, bool pause)
    {
        if (_info is null)
        {
            return;
        }

        if (pause && _playing)
        {
            StopPlayback();
        }

        _playhead = Math.Clamp(seconds, 0, _info.Duration);
        _strip.Playhead = _playhead;
        _lblPosition.Text = PositionText();

        if (!renderFrame)
        {
            return;
        }

        var info = _info;
        var at = _playhead;
        Task.Run(() =>
        {
            var frame = FrameSource.GrabFrame(info, at);
            OnUi(() =>
            {
                if (frame is null)
                {
                    AppendLog($"preview: no frame decoded at {at:0.000} s");
                    return;
                }

                var previous = _preview.Image;
                _preview.Image = frame;
                previous?.Dispose();
            });
        });
    }

    private string PositionText() =>
        _info is null
            ? "position: --"
            : string.Format(CultureInfo.InvariantCulture, "playhead {0:0.000} s / {1:0.000} s", _playhead, _info.Duration);

    private void SetBoundary(bool fromPlayhead)
    {
        if (_info is null)
        {
            return;
        }

        if (fromPlayhead)
        {
            _numStart.Value = ClampToRange((decimal)_playhead);
        }
        else
        {
            _numEnd.Value = ClampToRange((decimal)_playhead);
        }
    }

    private decimal ClampToRange(decimal value)
    {
        if (_info is null)
        {
            return 0;
        }

        var max = (decimal)Math.Max(0.02, _info.Duration);
        return Math.Clamp(value, 0, max);
    }

    private void SelectionFromNumbers()
    {
        if (_syncingValues || _info is null)
        {
            return;
        }

        var range = new TrimRange((double)_numStart.Value, (double)_numEnd.Value);
        ApplySelection(range, fromTimeline: false);
    }

    private void ApplySelection(TrimRange range, bool fromTimeline)
    {
        if (_info is null)
        {
            return;
        }

        var minimum = Math.Max(0.02, _info.FrameDuration);
        var clamped = range.Clamp(_info.Duration, minimum);

        _syncingValues = true;
        _numStart.Value = ClampToRange((decimal)clamped.StartSeconds);
        _numEnd.Value = ClampToRange((decimal)clamped.EndSeconds);
        _syncingValues = false;

        _strip.Selection = clamped;
        _lblSelection.Text = string.Format(CultureInfo.InvariantCulture,
            "selection: {0:0.000} – {1:0.000} s  ({2:0.000} s)", clamped.StartSeconds, clamped.EndSeconds, clamped.DurationSeconds);
    }

    private TrimRange CurrentSelection()
    {
        if (_info is null)
        {
            return new TrimRange(0, 0);
        }

        var minimum = Math.Max(0.02, _info.FrameDuration);
        return new TrimRange((double)_numStart.Value, (double)_numEnd.Value).Clamp(_info.Duration, minimum);
    }

    private async void StartExport()
    {
        if (_info is null)
        {
            return;
        }

        var range = CurrentSelection();
        if (!range.IsValid || range.DurationSeconds < 0.02)
        {
            MessageBox.Show(this, "Select a trim range of at least one frame before exporting.",
                "Nothing to export", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        StopPlayback();

        var suggested = Path.GetFileNameWithoutExtension(_info.Path)
            + $"_trim_{range.StartSeconds:0.000}-{range.EndSeconds:0.000}.mp4";
        using var dlg = new SaveFileDialog
        {
            Title = "Export the trimmed clip",
            Filter = "MP4 video (*.mp4)|*.mp4",
            FileName = suggested,
            OverwritePrompt = true,
        };

        if (dlg.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        var outputPath = dlg.FileName;
        var logDirectory = Path.Combine(AppContext.BaseDirectory, "logs");
        var logPath = Path.Combine(logDirectory, "export-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".log");

        _exportCts = new CancellationTokenSource();
        SetBusy(true);
        _lblStatus.Text = "exporting…";
        AppendLog("export: " + range.StartSeconds.ToString("0.000") + " -> " + range.EndSeconds.ToString("0.000") + " s => " + outputPath);

        var exporter = new TrimExporter();
        exporter.ProgressChanged += fraction => OnUi(() =>
        {
            _progress.Value = (int)Math.Round(Math.Clamp(fraction, 0, 1) * 100);
            _lblStatus.Text = "exporting… " + (int)Math.Round(fraction * 100) + "%";
        });
        exporter.LogLine += line => OnUi(() => AppendLog("ffmpeg: " + line));

        var settings = new ExportSettings();
        var token = _exportCts.Token;

        ExportResult result;
        try
        {
            result = await Task.Run(() => exporter.Export(_info, range, outputPath, settings, logPath, token));
        }
        catch (Exception ex)
        {
            SetBusy(false);
            Fail("Export failed", ex);
            return;
        }

        SetBusy(false);

        if (result.Success)
        {
            _progress.Value = 100;
            _lblStatus.Text = "exported";
            AppendLog(result.ToJson());
            MessageBox.Show(this,
                $"Exported successfully.\n\nOutput: {result.OutputPath}\n"
                + $"Duration: {result.ActualDuration:0.000} s (requested {result.RequestedDuration:0.000} s)\n"
                + $"Video: {result.VideoCodec} {result.ActualWidth}x{result.ActualHeight}\n"
                + $"Audio: {(string.IsNullOrEmpty(result.AudioCodec) ? "none" : result.AudioCodec)}\n"
                + $"Size: {result.OutputBytes / 1024.0 / 1024.0:0.00} MiB in {result.ElapsedMs / 1000.0:0.0} s\n"
                + $"ffmpeg log: {logPath}",
                "Export complete", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        else
        {
            _progress.Value = 0;
            _lblStatus.Text = "export failed";
            AppendLog("EXPORT FAILED: " + result.Error);
            MessageBox.Show(this, "Export failed.\n\n" + result.Error + "\n\nffmpeg log: " + logPath,
                "Export failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }

        foreach (var warning in result.Warnings)
        {
            AppendLog("WARNING: " + warning);
        }
    }

    /// <summary>
    /// Opens the project preview. It is a separate window on purpose: Milestone B adds the ability to
    /// *see* a sequence, not the editing workspace that Milestone C will build around it.
    /// </summary>
    private void OpenProjectPreview()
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

        using var preview = new ProjectPreviewForm(load.Project, load.Path);
        preview.ShowDialog(this);
    }

    private void OpenProjectInWorkspace()
    {
        using var dialog = new OpenFileDialog
        {
            Title = "Open a project",
            Filter = "REA timeline projects|*.reatl|All files (*.*)|*.*",
            CheckFileExists = true,
        };

        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        using var workspace = new ReaVideoTrim.Ui.WorkspaceForm(dialog.FileName, Array.Empty<string>());
        workspace.ShowDialog(this);
    }

    private void SetHomeStatus(string message)
    {
        _lblHomeStatus.Text = message;
    }

    /// <summary>
    /// Opens the Milestone C editing workspace. It starts on a new project (the workspace imports
    /// media, edits, previews and exports on its own) and is modal so the single-clip window and the
    /// workspace cannot both drive one export at a time.
    /// </summary>
    private void OpenWorkspace()
    {
        using var workspace = new ReaVideoTrim.Ui.WorkspaceForm(null, Array.Empty<string>());
        workspace.ShowDialog(this);
    }

    private void SetBusy(bool busy)
    {
        _btnExport.Enabled = !busy && _info is not null;
        _btnImport.Enabled = !busy;
        _btnPreviewProject.Enabled = !busy;
        _btnCancel.Enabled = busy;
        _btnPlay.Enabled = !busy && _info is not null;
        UseWaitCursor = busy;
    }

    private void Shutdown()
    {
        _exportCts?.Cancel();
        StopPlayback();
    }

    private void OnUi(Action action)
    {
        if (IsDisposed || !IsHandleCreated)
        {
            return;
        }

        try
        {
            BeginInvoke(action);
        }
        catch (InvalidOperationException)
        {
            // The window is going away (or its handle is gone); the update is no longer useful.
        }
    }

    private void Fail(string title, Exception ex)
    {
        _lblStatus.Text = "error";
        AppendLog(title.ToUpperInvariant() + ": " + ex);
        MessageBox.Show(this, ex.Message, title, MessageBoxButtons.OK, MessageBoxIcon.Error);
    }

    private void AppendLog(string line)
    {
        if (_log.IsDisposed)
        {
            return;
        }

        var stamped = DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + "  " + line;
        _log.AppendText(stamped + Environment.NewLine);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Shutdown();
            _playClock.Dispose();
            _preview.Image?.Dispose();
            _exportCts?.Dispose();
        }

        base.Dispose(disposing);
    }
}
