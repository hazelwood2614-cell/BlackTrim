using System.Drawing;
using System.Globalization;
using System.Windows.Forms;
using ReaVideoTrim.Timeline;

namespace ReaVideoTrim;

/// <summary>
/// The window. Import -> preview -> trim range -> export, with progress and error reporting.
/// Every operation is delegated to the same classes the command-line modes use.
/// </summary>
public sealed class MainForm : Form
{
    private readonly Button _btnImport = new() { Text = "Import Video...", AutoSize = true, Padding = new Padding(10, 6, 10, 6) };
    private readonly Button _btnPreviewProject = new() { Text = "Project preview...", AutoSize = true, Padding = new Padding(10, 6, 10, 6) };
    private readonly Button _btnWorkspace = new() { Text = "Editing workspace...", AutoSize = true, Padding = new Padding(10, 6, 10, 6) };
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
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 6,
            Padding = new Padding(10),
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 64));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 150));

        var toolbar = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = false };
        toolbar.Controls.Add(_btnImport);
        toolbar.Controls.Add(_btnPreviewProject);
        toolbar.Controls.Add(_btnWorkspace);
        toolbar.Controls.Add(_btnPlay);
        _lblSource.Width = 380;
        toolbar.Controls.Add(_lblSource);
        toolbar.Controls.Add(_lblPosition);

        root.Controls.Add(toolbar, 0, 0);
        root.Controls.Add(_preview, 0, 1);
        root.Controls.Add(_strip, 0, 2);

        var trim = new GroupBox { Text = "Trim", Dock = DockStyle.Fill, AutoSize = true, Padding = new Padding(10) };
        var trimRow = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true };
        trimRow.Controls.Add(new Label { Text = "Start (s):", AutoSize = true, Padding = new Padding(0, 6, 0, 0) });
        trimRow.Controls.Add(_numStart);
        trimRow.Controls.Add(_btnSetStart);
        trimRow.Controls.Add(new Label { Text = "  End (s):", AutoSize = true, Padding = new Padding(0, 6, 0, 0) });
        trimRow.Controls.Add(_numEnd);
        trimRow.Controls.Add(_btnSetEnd);
        trimRow.Controls.Add(_btnFullClip);
        trimRow.Controls.Add(_lblSelection);
        trim.Controls.Add(trimRow);
        root.Controls.Add(trim, 0, 3);

        var exportRow = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = false };
        exportRow.Controls.Add(_btnExport);
        exportRow.Controls.Add(_btnCancel);
        exportRow.Controls.Add(_progress);
        exportRow.Controls.Add(_lblStatus);
        root.Controls.Add(exportRow, 0, 4);

        var logBox = new GroupBox { Text = "Log and errors", Dock = DockStyle.Fill };
        logBox.Controls.Add(_log);
        root.Controls.Add(logBox, 0, 5);

        Controls.Add(root);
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
